using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Audiomack;
using DeezSpoTag.Integrations;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Integrations.YouTube;
using DeezSpoTag.Integrations.Tidal;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class WatchlistRunCoordinatorHardeningTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private TestConfigRootScope _configScope = default!;
    private LibraryRepository _repository = default!;
    private LibraryConfigStore _configStore = default!;
    private PlaylistVisualService _playlistVisualService = default!;
    private DeezSpoTagSettingsService _settingsService = default!;
    private DownloadQueueRepository _queueRepository = default!;
    private ServiceProvider _provider = default!;
    private long _destinationFolderId;
    private readonly ListLogger<WatchlistEngine> _engineLogger = new();
    private readonly StubHttpClientFactory _snapshotHttp = new();
    private readonly StubAudiomackIdentityResolver _audiomackIdentity = new();
    internal ServiceProvider MeasurementTestServices => _provider;
    internal void SetHeadResponse(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
        => _snapshotHttp.AsyncResponse = response;

    [Fact]
    public async Task AudiomackPlaylist_ReconcilesMembersAndDeezerQueueIdentities()
    {
        const string id = "30682744";
        var playlist = await _repository.AddPlaylistWatchlistAsync("audiomack", id,
            new PlaylistWatchlistMetadataInput("Gengetone Gold", null, null, 3));
        await ConfigurePlaylistDestinationAsync("audiomack", id);
        // A prior run persisted the playlist title as a fake album. A fresh
        // snapshot must clear it rather than preserving an oversized group.
        await _repository.UpsertPlaylistWatchMissingTracksAsync("audiomack", id,
            [new PlaylistWatchMissingTrackUpsert("101", "USAAA2600001", 1, "One", "Artist",
                "Gengetone Gold", 180000, null, "900101", null, "old", "old", "old")]);
        var playlistFetches = 0;
        _snapshotHttp.Response = request =>
        {
            if (request.RequestUri is not null
                && request.RequestUri.AbsolutePath.Contains("playlist/30682744", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref playlistFetches);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"results":{"id":30682744,"type":"playlist","title":"Gengetone Gold","image":"https://i.audiomack.com/gold.webp",
                    "tracks":[
                      {"id":101,"title":"One","artist":"Artist","album":"Debut","isrc":"USAAA2600001","duration":180,"url_slug":"one","uploader":{"url_slug":"artist"}},
                      {"id":102,"title":"Two","artist":"Artist","isrc":"USAAA2600002","duration":190,"url_slug":"two","uploader":{"url_slug":"artist"}},
                      {"id":103,"title":"Three","artist":"Artist","isrc":"USAAA2600003","duration":200,"url_slug":"three","uploader":{"url_slug":"artist"}}
                    ]}}
                    """)
            };
        };

        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var head = await engine.FetchPlaylistHeadAsync("audiomack", id, CancellationToken.None);
        Assert.Equal(3, head.TrackCount);
        var prepared = await engine.PreparePlaylistSnapshotAsync(playlist!, head, CancellationToken.None);
        Assert.True(prepared.IsComplete);
        Assert.Equal(new[] { "101", "102", "103" }, prepared.Candidates.Select(track => track.TrackSourceId));
        Assert.Equal(new[] { "900101", "900102", null }, prepared.Candidates.Select(track => track.DeezerId));
        // Audiomack's own album is kept; tracks without one stay blank — never the playlist title.
        Assert.Equal(new[] { "Debut", string.Empty, string.Empty }, prepared.Candidates.Select(track => track.Album));
        Assert.Equal("https://audiomack.com/artist/song/one", prepared.Candidates[0].SourceUrl);
        var intent = WatchlistEngine.BuildWatchDownloadIntentFromCandidate("audiomack", prepared.Candidates[0]);
        Assert.Equal("900101", intent?.DeezerId);
        Assert.Equal("deezer", intent?.SourceService);
        Assert.Null(WatchlistEngine.BuildWatchDownloadIntentFromCandidate("audiomack", prepared.Candidates[2]));

        var result = await engine.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
        Assert.NotEqual("source_failure", (await _repository.GetPlaylistWatchStateAsync("audiomack", id))?.LastRunStatus);
        Assert.Equal(2, (await _repository.GetPlaylistWatchMissingTracksAsync("audiomack", id)).Count);
        var missingRows = await _repository.GetPlaylistWatchMissingTracksAsync("audiomack", id);
        Assert.Equal(new[] { "Debut", string.Empty }, missingRows.Select(row => row.Album));
        Assert.DoesNotContain(missingRows, row => row.Album == "Gengetone Gold");

        // A Watchlist run fetches the current tracks again even when the head marker matches;
        // the marker alone never substitutes for verifying the stored candidates.
        var head2 = await engine.FetchPlaylistHeadAsync("audiomack", id, CancellationToken.None);
        var fetchesAfterHead = playlistFetches;
        var prepared2 = await engine.PreparePlaylistSnapshotAsync(playlist!, head2, CancellationToken.None);
        Assert.True(prepared2.WasExpanded);
        Assert.Equal(fetchesAfterHead + 1, playlistFetches);
        Assert.Equal(new[] { "101", "102", "103" }, prepared2.Candidates.Select(track => track.TrackSourceId));
    }

    [Fact]
    public async Task AudiomackAdd_ByUrl_ResolvesNumericIdAndPreservesSourceUrl()
    {
        _snapshotHttp.Response = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"results":{"id":30682744,"type":"playlist","title":"Gengetone Gold","url_slug":"gengetone-gold","image":"https://i.audiomack.com/gold.webp","artist":{"name":"michael","url_slug":"michael"},"tracks":[]}}
                """)
        };
        var controller = CreatePlaylistWatchlistController(_provider.GetRequiredService<WatchlistEngine>());

        var result = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "audiomack",
                SourceId: "https://audiomack.com/michael/playlist/gengetone-gold",
                Name: "Gengetone Gold",
                ImageUrl: null,
                Description: null,
                TrackCount: 0),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var added = (await _repository.GetPlaylistWatchlistAsync())
            .Single(playlist => playlist.Source == "audiomack");
        Assert.Equal("30682744", added.SourceId);
        Assert.Equal("https://audiomack.com/michael/playlist/gengetone-gold", added.SourceUrl);
    }

    [Fact]
    public async Task AudiomackHomeTrending_ReconcilesChartSongsForPersistedMarket()
    {
        const string id = "home-trending-songs";
        var playlist = await _repository.AddPlaylistWatchlistAsync("audiomack", id,
            new PlaylistWatchlistMetadataInput("Trending songs", null, null, 2, SourceStorefront: "KE"));
        await ConfigurePlaylistDestinationAsync("audiomack", id);
        string? chartQuery = null;
        _snapshotHttp.Response = request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("chart/songs/weekly", StringComparison.Ordinal))
            {
                chartQuery = request.RequestUri?.Query;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"results":[
                          {"id":201,"title":"Chart One","artist":"Artist","album":"Debut","isrc":"USAAA2600201","duration":180,"url_slug":"one","image":"https://i.audiomack.com/one.webp","uploader":{"name":"Artist","url_slug":"artist"}},
                          {"id":202,"title":"Chart Two","artist":"Artist","isrc":"USAAA2600202","duration":190,"url_slug":"two","image":"https://i.audiomack.com/two.webp","uploader":{"name":"Artist","url_slug":"artist"}}
                        ],"total_count":2}
                        """)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"results":{"id":30682744,"type":"playlist","title":"Gengetone Gold","image":"https://i.audiomack.com/gold.webp","tracks":[]}}
                    """)
            };
        };

        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var head = await engine.FetchPlaylistHeadAsync("audiomack", id, CancellationToken.None);
        Assert.Equal("Trending songs", head.Name);
        Assert.Equal(2, head.TrackCount);
        Assert.False(string.IsNullOrWhiteSpace(head.SnapshotId));
        Assert.Null(head.FailureCode);
        Assert.Contains("KE", chartQuery);

        var prepared = await engine.PreparePlaylistSnapshotAsync(playlist!, head, CancellationToken.None);
        Assert.True(prepared.IsComplete);
        Assert.Equal(new[] { "201", "202" }, prepared.Candidates.Select(track => track.TrackSourceId));
        Assert.Equal(new[] { "900101", "900102" }, prepared.Candidates.Select(track => track.DeezerId));

        var result = await engine.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
        Assert.NotEqual("source_failure", (await _repository.GetPlaylistWatchStateAsync("audiomack", id))?.LastRunStatus);
        Assert.Equal(2, (await _repository.GetPlaylistWatchMissingTracksAsync("audiomack", id)).Count);
        Assert.NotNull(await _repository.GetPlaylistTrackCandidateCacheAsync("audiomack", id));
    }

    [Fact]
    public async Task AppleHomeTrending_HeadAndPreparedUseTrendingSection()
    {
        const string id = "home-trending-songs";
        var playlist = await _repository.AddPlaylistWatchlistAsync("apple", id,
            new PlaylistWatchlistMetadataInput("Trending songs", null, null, 2, SourceStorefront: "ke"));
        await ConfigurePlaylistDestinationAsync("apple", id);
        _snapshotHttp.Response = request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/songs/", StringComparison.Ordinal))
            {
                var songId = path[(path.LastIndexOf('/') + 1)..];
                var songJson = """
                    {"data":[{"id":"SONGID","type":"songs","attributes":{"name":"Song SONGID","artistName":"Artist","albumName":"Album SONGID","isrc":"USXXXSONGID","durationInMillis":180000,"url":"https://music.apple.com/ke/song/test/SONGID","releaseDate":"2026-01-01","genreNames":["Hip-Hop"],"artwork":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music/SONGID/{w}x{h}bb.jpg","width":600,"height":600}},"relationships":{"albums":{"data":[{"id":"albumSONGID","type":"albums"}]}}}]}
                    """.Replace("SONGID", songId);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(songJson)
                };
            }

            if (path.Contains("/new", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        <html><script id="serialized-server-data">{"data":[{"data":{"sections":[{"itemKind":"trackLockup","header":{"item":{"titleLink":{"title":"Trending Songs"}}},"items":[{"title":"Song 123","artistName":"Artist","albumName":"Album 123","durationInMillis":180000,"contentDescriptor":{"kind":"song","url":"https://music.apple.com/ke/song/test/123","identifiers":{"storeAdamID":"123"}},"artwork":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music/123/600x600bb.jpg","width":600,"height":600}},{"title":"Song 456","artistName":"Artist","albumName":"Album 456","durationInMillis":180000,"contentDescriptor":{"kind":"song","url":"https://music.apple.com/ke/song/test/456","identifiers":{"storeAdamID":"456"}},"artwork":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music/456/600x600bb.jpg","width":600,"height":600}}]}]}}]}</script></html>
                        """)
                };
            }

            if (path.Contains("/browse", StringComparison.Ordinal) || path.Contains("/home", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>\"eyJhbGciOiJIUzI1NiJ9.eyJ1c2VyIjoic2NyYXBlZC0xIn0.c2lnbmF0dXJlMQ\"</html>")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var head = await engine.FetchPlaylistHeadAsync("apple", id, CancellationToken.None);
        Assert.Equal("Trending songs", head.Name);
        Assert.Equal(2, head.TrackCount);
        Assert.False(string.IsNullOrWhiteSpace(head.SnapshotId));
        Assert.Null(head.FailureCode);

        var prepared = await engine.PreparePlaylistSnapshotAsync(playlist!, head, CancellationToken.None);
        Assert.True(prepared.IsComplete);
        Assert.Equal(new[] { "123", "456" }, prepared.Candidates.Select(track => track.TrackSourceId));
        Assert.Equal(new[] { "Album 123", "Album 456" }, prepared.Candidates.Select(track => track.Album));
        Assert.Equal(new[] { "USXXX123", "USXXX456" }, prepared.Candidates.Select(track => track.Isrc));

        var result = await engine.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
        Assert.NotEqual("source_failure", (await _repository.GetPlaylistWatchStateAsync("apple", id))?.LastRunStatus);
        Assert.Equal(2, (await _repository.GetPlaylistWatchMissingTracksAsync("apple", id)).Count);
        Assert.NotNull(await _repository.GetPlaylistTrackCandidateCacheAsync("apple", id));
    }

    [Fact]
    public async Task YouTubeHomeTrending_HeadAndPreparedResolveTrendingPlaylist()
    {
        const string id = "home-trending-songs";
        var settings = _settingsService.LoadSettings();
        settings.YouTubeMusicCountry = "KE";
        settings.DeezerLanguage = "en";
        _settingsService.SaveSettings(settings);
        var playlist = await _repository.AddPlaylistWatchlistAsync("ytmusic", id,
            new PlaylistWatchlistMetadataInput("Trending songs", null, null, 2));
        await ConfigurePlaylistDestinationAsync("ytmusic", id);
        var chartKey = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("explore_charts_country_menu_123KE "));
        _snapshotHttp.Response = request =>
        {
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            if (body.Contains("FEmusic_charts", StringComparison.Ordinal))
            {
                var chartsJson = """
                    {"contents":{"sectionListRenderer":{"contents":[{"musicCarouselShelfRenderer":{"header":{"musicCarouselShelfBasicHeaderRenderer":{"title":{"runs":[{"text":"Charts"}]}}},"contents":[{"musicTwoRowItemRenderer":{"title":{"runs":[{"text":"Trending 20 Kenya"}]},"navigationEndpoint":{"browseEndpoint":{"browseId":"VL1234567890abc"}},"thumbnailRenderer":{"musicThumbnailRenderer":{"thumbnail":{"thumbnails":[{"url":"https://images.test/large"}]}}}}}]}}]}},"menu":{"musicMultiSelectMenuItemRenderer":{"title":{"runs":[{"text":"Kenya"}]},"formItemEntityKey":"CHARTKEY"}}}
                    """.Replace("CHARTKEY", chartKey);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(chartsJson) };
            }

            if (body.Contains("VL1234567890abc", StringComparison.Ordinal))
            {
                JsonObject Row(string videoId, string title) => new()
                {
                    ["musicResponsiveListItemRenderer"] = new JsonObject
                    {
                        ["playlistItemData"] = new JsonObject { ["videoId"] = videoId },
                        ["fixedColumns"] = new JsonArray(new JsonObject
                        {
                            ["musicResponsiveListItemFixedColumnRenderer"] = new JsonObject
                            {
                                ["text"] = new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = "3:21" }) }
                            }
                        }),
                        ["flexColumns"] = new JsonArray(
                            new JsonObject
                            {
                                ["musicResponsiveListItemFlexColumnRenderer"] = new JsonObject
                                {
                                    ["text"] = new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = title }) }
                                }
                            },
                            new JsonObject
                            {
                                ["musicResponsiveListItemFlexColumnRenderer"] = new JsonObject
                                {
                                    ["text"] = new JsonObject
                                    {
                                        ["runs"] = new JsonArray(new JsonObject
                                        {
                                            ["text"] = "Artist",
                                            ["navigationEndpoint"] = new JsonObject
                                            {
                                                ["browseEndpoint"] = new JsonObject { ["browseId"] = "UCartist" }
                                            }
                                        })
                                    }
                                }
                            })
                    }
                };
                var collection = new JsonObject
                {
                    ["header"] = new JsonObject
                    {
                        ["musicResponsiveHeaderRenderer"] = new JsonObject
                        {
                            ["title"] = new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = "Trending 20 Kenya" }) },
                            ["thumbnails"] = new JsonArray(new JsonObject { ["url"] = "https://images.test/cover" })
                        }
                    },
                    ["contents"] = new JsonObject
                    {
                        ["musicPlaylistShelfRenderer"] = new JsonObject
                        {
                            ["contents"] = new JsonArray(Row("abcdefghijk", "Song One"), Row("lmnopqrstuv", "Song Two"))
                        }
                    }
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(collection.ToJsonString())
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var head = await engine.FetchPlaylistHeadAsync("ytmusic", id, CancellationToken.None);
        Assert.Equal("Trending 20 Kenya", head.Name);
        Assert.Equal(2, head.TrackCount);
        Assert.Null(head.FailureCode);

        var prepared = await engine.PreparePlaylistSnapshotAsync(playlist!, head, CancellationToken.None);
        Assert.Equal(new[] { "abcdefghijk", "lmnopqrstuv" }, prepared.Candidates.Select(track => track.TrackSourceId));
        Assert.All(prepared.Candidates, candidate =>
            Assert.NotNull(WatchlistEngine.BuildWatchDownloadIntentFromCandidate("ytmusic", candidate)));

        var result = await engine.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
        Assert.NotEqual("source_failure", (await _repository.GetPlaylistWatchStateAsync("ytmusic", id))?.LastRunStatus);
        Assert.Equal(2, (await _repository.GetPlaylistWatchMissingTracksAsync("ytmusic", id)).Count);
        Assert.NotNull(await _repository.GetPlaylistTrackCandidateCacheAsync("ytmusic", id));
    }

    [Fact]
    public async Task SpotifyHomeTrending_HeadReturnsUsableFeedMetadata()
    {
        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var head = await engine.FetchPlaylistHeadAsync("spotify", "home-trending-songs", CancellationToken.None);
        Assert.Equal("Trending songs", head.Name);
        Assert.Null(head.FailureCode);
    }

    [Fact]
    public async Task AudiomackPlaylist_UnavailableSourcePreservesPreviousMembership()
    {
        const string id = "30682744";
        var playlist = await _repository.AddPlaylistWatchlistAsync("audiomack", id,
            new PlaylistWatchlistMetadataInput("Gengetone Gold", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync("audiomack", id,
            [new PlaylistWatchMissingTrackUpsert("101", "USAAA2600001", 1, "One", "Artist",
                "Album", 180000, null, null, null, "old", "old", "old")]);
        _snapshotHttp.Response = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        var result = await _provider.GetRequiredService<WatchlistEngine>()
            .ReconcilePlaylistAsync(playlist!, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("source_failure", (await _repository.GetPlaylistWatchStateAsync("audiomack", id))?.LastRunStatus);
        Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("audiomack", id));
    }

    [Fact]
    public async Task HundredPlaylistsWithThreeThousandCandidatesUseBoundedDurableHandoff()
    {
        var settings = _settingsService.LoadSettings();
        settings.PlaylistSnapshotTrackLimit = 3000;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        _settingsService.SaveSettings(settings);
        var playlists = new List<PlaylistWatchlistDto>();
        var generations = new Dictionary<string, string>();
        for (var n = 0; n < 100; n++)
        {
            var id = $"12345678-1234-1234-1234-{n:000000000000}";
            playlists.Add((await _repository.AddPlaylistWatchlistAsync("tidal", id, new PlaylistWatchlistMetadataInput("Synthetic", null, null, n == 0 ? 3000 : 0)))!);
            await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "tidal", id);
        }
        foreach (var request in await _repository.GetWatchlistReconciliationRequestsAsync(includePreparedSnapshotJson: false))
            generations[request.Identifier] = request.Generation;
        var requests = 0;
        var expansions = new ConcurrentQueue<string>();
        var active = 0;
        var peak = 0;
        _snapshotHttp.AsyncResponse = async (request, token) =>
        {
            Interlocked.Increment(ref requests);
            var count = Interlocked.Increment(ref active);
            int before;
            do { before = Volatile.Read(ref peak); if (before >= count) break; }
            while (Interlocked.CompareExchange(ref peak, count, before) != before);
            try
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                var first = request.RequestUri!.AbsolutePath.Contains(playlists[0].SourceId);
                var total = first ? 3000 : 0;
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
                var offset = query.ContainsKey("offset") ? int.Parse(query["offset"].ToString()) : 0;
                if (request.RequestUri.AbsolutePath.EndsWith("/items") && offset == 0)
                    expansions.Enqueue(request.RequestUri.AbsolutePath.Split('/')[3]);
                var items = Enumerable.Range(offset + 1, Math.Min(100, total - offset)).Select(id => new
                { item = new { id, title = "Synthetic " + id, duration = 180, artist = new { name = "Fixture" }, album = new { title = "Album" } } });
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(request.RequestUri.AbsolutePath.EndsWith("/items")
                    ? System.Text.Json.JsonSerializer.Serialize(new { totalNumberOfItems = total, items })
                    : System.Text.Json.JsonSerializer.Serialize(new { title = "Synthetic", numberOfTracks = total })) };
            }
            finally { Interlocked.Decrement(ref active); }
        };
        var published = new List<string>();
        var coordinator = new PlaylistPlatformSnapshotCoordinator(_provider, _settingsService, NullLogger<PlaylistPlatformSnapshotCoordinator>.Instance);
        await coordinator.PrepareSnapshotsAsync(playlists, (_, _, _) => Task.FromResult(false), _ => { },
            async (playlist, snapshot, failure, token) =>
            {
                Assert.Null(failure);
                Assert.NotNull(snapshot);
                Assert.True(await _repository.PublishPreparedWatchlistPlaylistAsync("tidal", playlist.SourceId,
                    generations[playlist.SourceId], System.Text.Json.JsonSerializer.Serialize(snapshot), token));
                lock (published) published.Add(playlist.SourceId);
            }, CancellationToken.None);
        Assert.Equal(100, published.Count);
        Assert.Equal(playlists.Select(item => item.SourceId), expansions);
        Assert.InRange(peak, 1, 3);
        Assert.Equal(0, active);
        Assert.Equal(229, requests); // 100 heads, 30 pages for the large playlist, 99 empty pages
        var lean = await _repository.GetWatchlistReconciliationRequestsAsync(includePreparedSnapshotJson: false);
        Assert.Equal(100, lean.Count);
        Assert.All(lean, item => { Assert.Equal("reconcile", item.Stage); Assert.Null(item.PreparedSnapshotJson); });
        var claim = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(1), "load-one",
            stage: "reconcile", playlistKey: "tidal:" + playlists[0].SourceId, includePreparedSnapshotJson: false));
        var json = await _repository.GetOwnedPreparedWatchlistSnapshotAsync("tidal", claim.Identifier, claim.Generation, "load-one");
        var prepared = System.Text.Json.JsonSerializer.Deserialize<PreparedPlaylistSnapshot>(json!)!;
        Assert.Equal(Enumerable.Range(1, 3000).Select(id => id.ToString()), prepared.Candidates.Select(item => item.TrackSourceId));
        Assert.Equal(3000, prepared.SnapshotTrackLimit);
        Assert.False(prepared.IsComplete); // Preserve the existing ceiling behavior at exactly the limit.
        Assert.Null(await _repository.GetOwnedPreparedWatchlistSnapshotAsync("tidal", claim.Identifier, generations[claim.Identifier], "load-one"));
        Assert.Empty(await _queueRepository.GetTasksAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EarlierPriorityPlaylistsReachQuotaWhileLowerPrioritySourceWorkIsHeld(bool holdExpansion)
        => RunAdmissionScenarioAsync(holdExpansion);

    [Fact]
    public Task CurrentSnapshotRevisitsKnownMissingAfterRefetch()
        => RunAdmissionScenarioAsync(false, cached: true);

    [Fact]
    public Task SharedIdentityAcrossPlaylistsCreatesOneAttempt()
        => RunAdmissionScenarioAsync(false, shared: true);

    [Fact]
    public Task FinalAdmissionStillQueuesBelowQuotaRemainder()
        => RunAdmissionScenarioAsync(false, belowQuota: true);

    private async Task RunAdmissionScenarioAsync(bool holdExpansion, bool cached = false, bool shared = false, bool belowQuota = false)
    {
        EnableRealQueueAdmissionFixture();
        const string firstId = "12345678-1234-1234-1234-123456789ab1";
        const string secondId = "12345678-1234-1234-1234-123456789ab2";
        const string thirdId = "12345678-1234-1234-1234-123456789ab3";
        var settings = _settingsService.LoadSettings();
        // Shared-identity case: two missing-table rows for one recording. Quota 3
        // puts the table (2 rows) below quota, so the final table-count exception
        // applies while identity dedupe still yields exactly one attempt.
        settings.WatchMaxItemsPerRun = belowQuota || shared ? 3 : 2;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);
        foreach (var item in new[] { ("spotify", firstId), ("deezer", secondId), ("spotify", thirdId) })
        {
            await _repository.AddPlaylistWatchlistAsync(item.Item1, item.Item2, new PlaylistWatchlistMetadataInput(item.Item2, null, null, 1));
            await ConfigurePlaylistDestinationAsync(item.Item1, item.Item2);
        }
        await _repository.UpdatePlaylistWatchlistPrioritiesAsync(new[] { ("spotify", firstId, 1), ("deezer", secondId, 2), ("spotify", thirdId, 3) });
        if (cached)
        {
            var engine = _provider.GetRequiredService<WatchlistEngine>();
            var buildRevision = typeof(WatchlistEngine).GetMethod("BuildProviderReadinessRevisionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var revision = await (Task<string>)buildRevision.Invoke(engine, new object[] { "spotify" })!;
            var candidates = new[] { new PlaylistTrackCandidate("0000000000000000000001", "USAAA2600001", "Synthetic 1", "Fixture Artist", "Album 1", null, 180000, null, Array.Empty<string>()) };
            var identity = PlaylistCandidateContract.BuildIdentityRevision("spotify", candidates);
            await _repository.UpsertPlaylistTrackCandidateCacheAsync("spotify", firstId, "one", System.Text.Json.JsonSerializer.Serialize(candidates),
                PlaylistCandidateContract.CurrentCacheSchemaVersion, identity, revision, true, sourceItemsObserved: 1);
            await _repository.UpsertPlaylistWatchMissingTracksAsync("spotify", firstId,
                new[] { new PlaylistWatchMissingTrackUpsert(candidates[0].TrackSourceId, candidates[0].Isrc, 1, "Synthetic 1", "Fixture Artist", "Album 1", 180000, null, null, null, "one", identity, revision) });
        }
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _snapshotHttp.AsyncResponse = async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            var path = request.RequestUri!.AbsolutePath;
            var isItems = path.EndsWith("/items", StringComparison.Ordinal);
            if (path.Contains(secondId) && !isItems)
            { secondEntered.TrySetResult(); await releaseSecond.Task.WaitAsync(token); }
            if (path.Contains(thirdId) && isItems == holdExpansion)
            { heldEntered.TrySetResult(); await releaseHeld.Task.WaitAsync(token); }
            var number = path.Contains(firstId) ? 1 : path.Contains(secondId) ? 2 : 3;
            var id = number == 2 ? "2002" : number == 1 ? "0000000000000000000001" : "0000000000000000000003";
            var isrc = "USAAA260000" + (shared && number == 2 ? 1 : number);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent(isItems
                ? System.Text.Json.JsonSerializer.Serialize(new { totalNumberOfItems = number == 3 ? 0 : 1, items = number == 3 ? Array.Empty<object>() : new object[] { new { item = new { id, title = "Synthetic " + number,
                    isrc, duration = 180, artist = new { name = "Fixture Artist" }, album = new { title = "Album " + number } } } } })
                : "{\"title\":\"Synthetic\",\"numberOfTracks\":1,\"lastUpdated\":\"one\"}") };
        };
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var hosted = new WatchlistRunCoordinator(_provider, logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = InvokeRunOnceAsync(hosted);
        try
        {
            await secondEntered.Task.WaitAsync(cts.Token);
            while ((await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", firstId)).Count == 0)
            {
                if (run.IsCompleted) { await run; Assert.Fail(string.Join("\n", _engineLogger.Entries.Select(entry => entry.Message))); }
                await Task.Delay(10, cts.Token);
            }
            Assert.Empty(await _queueRepository.GetTasksAsync()); // one eligible identity cannot fill quota two
            releaseSecond.TrySetResult();
            await heldEntered.Task.WaitAsync(cts.Token);
            if (shared || belowQuota)
            {
                while (hosted.GetRuntimeHealth().Platforms?.FirstOrDefault(platform => platform.Source == "deezer")?.Settled != 1)
                    await Task.Delay(10, cts.Token);
                Assert.Empty(await _queueRepository.GetTasksAsync());
                releaseHeld.TrySetResult();
                await run.WaitAsync(cts.Token);
                var finalQueue = await _queueRepository.GetTasksAsync();
                Assert.Equal(shared ? 1 : 2, finalQueue.Count);
                Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", firstId));
                Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("deezer", secondId));
                return;
            }
            while ((await _queueRepository.GetTasksAsync()).Count < 2)
            {
                if (run.IsCompleted) { await run; Assert.Fail(string.Join("\n", _engineLogger.Entries.Select(entry => entry.Message))); }
                await Task.Delay(10, cts.Token);
            }
            var queue = (await _queueRepository.GetTasksAsync()).OrderBy(item => item.Id).ToList();
            Assert.Equal(new[] { "Synthetic 1", "Synthetic 2" }, queue.Select(item => item.TrackTitle));
            Assert.All(queue, item => Assert.Equal("queued", item.Status));
            Assert.False(run.IsCompleted);
            var requests = await _repository.GetWatchlistReconciliationRequestsAsync(includePreparedSnapshotJson: false);
            Assert.All(requests, request => Assert.Null(request.PreparedSnapshotJson));
            Console.WriteLine($"Early real admission: heldExpansion={holdExpansion}, callsBeforeRelease={calls}, queued={queue.Count}");
        }
        catch (Exception error)
        {
            var due = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();
            throw new Xunit.Sdk.XunitException(error + "\nDue ledger rows: " + System.Text.Json.JsonSerializer.Serialize(due)
                + "\nEngine logs: " + string.Join("\n", _engineLogger.Entries.Select(entry => entry.Message))
                + "\nCoordinator logs: " + string.Join("\n", logger.Entries.Select(entry => entry.Message))
                + "\nRuntime: " + System.Text.Json.JsonSerializer.Serialize(hosted.GetRuntimeHealth())
                + "\nRequests: " + System.Text.Json.JsonSerializer.Serialize(await _repository.GetWatchlistReconciliationRequestsAsync(includePreparedSnapshotJson: false))
                + "\nOrder: " + System.Text.Json.JsonSerializer.Serialize((await _repository.GetPlaylistWatchlistAsync()).Select(item => new { item.Source, item.SourceId, item.SyncPriority })));

        }
        finally
        {
            releaseSecond.TrySetResult();
            releaseHeld.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(20));
            var summary = logger.Entries.LastOrDefault(entry => entry.Fields?.GetValueOrDefault("source") as string == "run")?.Fields;
            Assert.NotNull(summary);
            var firstPrepared = Assert.IsType<long>(summary!["first_prepared_persisted_ms"]);
            var firstMissing = Assert.IsType<long>(summary["first_missing_persisted_ms"]);
            var firstQueue = Assert.IsType<long>(summary["first_successful_enqueue_ms"]);
            Assert.InRange(firstPrepared, 0, firstMissing);
            Assert.True(firstMissing <= firstQueue);
            File.AppendAllText(Path.Join(Path.GetTempPath(), "watchlist-admission-throughput-observations.jsonl"),
                System.Text.Json.JsonSerializer.Serialize(new { holdExpansion, cached, shared, belowQuota, calls,
                    queued = (await _queueRepository.GetTasksAsync()).Count, metrics = summary }) + Environment.NewLine);
        }
    }

    private void EnableRealQueueAdmissionFixture(Action<IServiceCollection>? configure = null)
    {
        // Reuse real queue/identity/destination/admission code. Only source HTTP and idle runtime
        // collaborators are synthetic; no download worker or provider network service is started.
        var engine = _provider.GetRequiredService<WatchlistEngine>();
        SetPrivateField(engine, "_deezerClient", new DeezSpoTag.Integrations.Deezer.DeezerClient(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerClient>.Instance, null!));
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        var queueAdmission = _provider.GetRequiredService<WatchlistQueueAdmissionService>();
        var artist = _provider.GetRequiredService<ArtistWatchService>();
        var profiles = _provider.GetRequiredService<AutoTagProfileResolutionService>();
        var autoTag = (AutoTagService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        SetPrivateField(autoTag, "_activeJobIds", new ConcurrentDictionary<string, byte>());
        SetPrivateField(autoTag, "_activeJobStages", new ConcurrentDictionary<string, string>());
        var orchestration = (DownloadOrchestrationService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DownloadOrchestrationService));
        SetPrivateField(orchestration, "_autoTagService", autoTag);
        SetPrivateField(orchestration, "_phaseLock", new object());
        SetPrivateField(orchestration, "_enhancementResumeLock", new object());
        SetPrivateField(orchestration, "_pendingEnhancementResumeFolderIds", new HashSet<string>());
        SetPrivateField(orchestration, "_pendingEnhancementResumeRootPaths", new HashSet<string>());
        SetPrivateField(orchestration, "_wakeSignal", new SemaphoreSlim(0, 1));
        var intent = (DownloadIntentService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        var dedupe = new DeezSpoTag.Services.Download.DownloadDedupeService(_queueRepository, _repository,
            NullLogger<DeezSpoTag.Services.Download.DownloadDedupeService>.Instance, new PassthroughLocalTrackAmbiguityResolver());
        SetPrivateField(intent, "_queueRepository", _queueRepository);
        SetPrivateField(intent, "_settingsService", _settingsService);
        SetPrivateField(intent, "_libraryRepository", _repository);
        SetPrivateField(intent, "_orchestrationService", orchestration);
        SetPrivateField(intent, "_downloadTagSettingsResolver", new QueueFixtureTagSettings());
        SetPrivateField(intent, "_activityLog", new DeezSpoTag.Services.Download.NullActivityLogWriter());
        SetPrivateField(intent, "_deezspotagListener", new DeezSpoTag.Services.Download.Shared.Models.DeezSpoTagListener());
        SetPrivateField(intent, "_logger", NullLogger<DownloadIntentService>.Instance);
        SetPrivateField(intent, "_dedupeService", dedupe);
        SetPrivateField(intent, "_apiHealthTracker", new DeezSpoTag.Services.Download.DownloadApiHealthTracker());
        var services = new ServiceCollection();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(
            new DeezSpoTag.Services.Download.Shared.Models.DeezSpoTagListener());
        services.AddSingleton(_settingsService); services.AddSingleton(_repository); services.AddSingleton(_queueRepository);
        services.AddSingleton(engine); services.AddSingleton(reconciler); services.AddSingleton(queueAdmission);
        services.AddSingleton(artist); services.AddSingleton(profiles); services.AddSingleton(intent); services.AddSingleton(dedupe);
        services.AddSingleton(new DeezSpoTag.Services.Download.Utils.EnhancedPathTemplateProcessor(
            NullLogger<DeezSpoTag.Services.Download.Utils.EnhancedPathTemplateProcessor>.Instance));
        services.AddSingleton((PlaylistSyncService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PlaylistSyncService)));
        services.AddSingleton<PlaylistPlatformSnapshotCoordinator>(provider => new(provider, _settingsService, NullLogger<PlaylistPlatformSnapshotCoordinator>.Instance));
        configure?.Invoke(services);
        _provider.Dispose();
        _provider = services.BuildServiceProvider();
        SetPrivateField(engine, "_serviceProvider", _provider);
        SetPrivateField(intent, "_serviceProvider", _provider);
        // Use the existing adapter implementation with fake HTTP for both seed providers, keeping
        // each source's real candidate contracts, identity, missing ledger and queue policy.
        var adapters = (System.Collections.IDictionary)GetPrivateField(engine, "_sourceAdapters");
        var tidal = adapters["tidal"]!;
        foreach (var source in new[] { "spotify", "deezer" })
            adapters[source] = Activator.CreateInstance(tidal.GetType(), source,
                GetPrivateField(tidal, "_fetch"), GetPrivateField(tidal, "_fetchHead"));
    }

    private sealed class QueueFixtureTagSettings : DeezSpoTag.Services.Download.Shared.IDownloadTagSettingsResolver
    {
        public Task<DeezSpoTag.Core.Models.Settings.TagSettings?> ResolveAsync(long? id, CancellationToken token)
            => Task.FromResult<DeezSpoTag.Core.Models.Settings.TagSettings?>(new());
        public Task<DeezSpoTag.Services.Download.Shared.DownloadTagProfileSettings?> ResolveProfileAsync(long? id, CancellationToken token)
            => Task.FromResult<DeezSpoTag.Services.Download.Shared.DownloadTagProfileSettings?>(new(new(), "deezer", null, null));
    }

    [Fact]
    public async Task FirstOccurrenceMeasurementsAreMonotonicAndThreadSafe()
    {
        var logger = new ListLogger<WatchlistEngine>();
        using (var scope = WatchlistPerformanceMeasurement.Start(logger, "run", "measurement"))
        {
            var record = typeof(WatchlistPerformanceMeasurement).GetMethod("RecordFirst");
            Assert.NotNull(record);
            Parallel.For(0, 20, _ => record!.Invoke(scope, new object[] { "first_prepared" }));
            var values = GetPrivateField<ConcurrentDictionary<string, long>>(scope, "_values");
            var first = values["first_prepared_ms"];
            await Task.Delay(10);
            record!.Invoke(scope, new object[] { "first_prepared" });
            Assert.Equal(first, values["first_prepared_ms"]);
            record.Invoke(scope, new object[] { "first_successful_enqueue" });
            Assert.True(values["first_successful_enqueue_ms"] >= first);
        }
        Assert.Single(logger.Entries);
    }

    [Fact]
    public async Task DirectReconciliation_InvalidatesAnOlderInFlightPreparation()
    {
        var playlist = await _repository.AddPlaylistWatchlistAsync("unsupported", "manual-newer", new PlaylistWatchlistMetadataInput("Manual", null, null, 0));
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "unsupported", "manual-newer");
        var older = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        await _provider.GetRequiredService<PlaylistWatchReconciler>().ReconcilePlaylistAsync(playlist!, CancellationToken.None);
        var current = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.NotEqual(older.Generation, current.Generation);
        Assert.Equal("fetch", current.Stage);
        Assert.False(await _repository.PublishPreparedWatchlistPlaylistAsync("unsupported", "manual-newer", older.Generation, "obsolete"));
    }

    [Fact]
    public async Task ObsoletePreparationFailure_DoesNotBackOffANewerExplicitRequest()
    {
        const string id = "12345678-1234-1234-1234-123456789abc";
        await _repository.AddPlaylistWatchlistAsync("tidal", id, new PlaylistWatchlistMetadataInput("Refreshed", null, null, 0));
        await ConfigurePlaylistDestinationAsync("tidal", id);
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "tidal", id);
        string? refreshedGeneration = null;
        _snapshotHttp.AsyncResponse = async (_, _) =>
        {
            await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "tidal", id);
            refreshedGeneration = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync()).Generation;
            throw new HttpRequestException("obsolete preparation failure");
        };
        await InvokeRunOnceAsync(new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance));
        var current = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.Equal(refreshedGeneration, current.Generation);
        Assert.Equal("pending", current.Status);
        Assert.Null(current.LastError);
        Assert.Equal("fetch", current.Stage);
    }

    [Fact]
    public async Task RestartedConsumer_UsesDurableSnapshotWithoutReadingTheSourceAgain()
    {
        const string id = "12345678-1234-1234-1234-123456789abc";
        var playlist = await _repository.AddPlaylistWatchlistAsync("tidal", id, new PlaylistWatchlistMetadataInput("Restored", null, null, 0));
        await ConfigurePlaylistDestinationAsync("tidal", id);
        _snapshotHttp.Response = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent("{\"items\":[],\"totalNumberOfItems\":0,\"numberOfTracks\":0,\"title\":\"Restored\"}") };
        var prepared = await _provider.GetRequiredService<PlaylistWatchReconciler>().PreparePlaylistSnapshotAsync(playlist!,
            new PlaylistHeadSnapshot("tidal", id, Name: "Restored", TrackCount: 0), CancellationToken.None);
        Assert.True(prepared.IsComplete);
        // Supply explicitly authoritative empty evidence; an ordinary empty Tidal page alone is insufficient.
        prepared = prepared with { IsAuthoritativeEmpty = true, SourceItemsObserved = 0 };
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "tidal", id);
        var request = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.True(await _repository.PublishPreparedWatchlistPlaylistAsync("tidal", id, request.Generation,
            System.Text.Json.JsonSerializer.Serialize(prepared)));
        var calls = 0;
        _snapshotHttp.Response = _ => { Interlocked.Increment(ref calls); throw new InvalidOperationException("Unexpected source read after restart"); };
        await InvokeRunOnceAsync(new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance));
        Assert.Equal(0, calls);
        Assert.Equal("completed", (await _repository.GetPlaylistWatchStateAsync("tidal", id))?.LastRunStatus);
        Assert.Empty(await _repository.GetWatchlistReconciliationRequestsAsync());
    }

    [Fact]
    public async Task PlatformPreparation_ContinuesWhileEarlierReconciliationWaitsAndResumesPersistedWork()
    {
        var first = await _repository.AddPlaylistWatchlistAsync("unsupported", "prepare-first", new PlaylistWatchlistMetadataInput("First", null, null, 0));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "prepare-second", new PlaylistWatchlistMetadataInput("Second", null, null, 0));
        await ConfigurePlaylistDestinationAsync("unsupported", "prepare-first");
        await ConfigurePlaylistDestinationAsync("unsupported", "prepare-second");
        var ordered = await _repository.GetPlaylistWatchlistAsync();
        var firstId = ordered[0].SourceId;
        var laterId = ordered[1].SourceId;
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var held = reconciler.WithPlaylistExecutionAsync("unsupported", firstId, async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellation.Token);
            return true;
        }, cancellation.Token);
        await entered.Task.WaitAsync(cancellation.Token);
        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var run = InvokeRunOnceAsync(hosted);
        try
        {
            while (!(await _repository.GetWatchlistReconciliationRequestsAsync(cancellation.Token))
                .Any(item => item.Identifier == laterId && item.Stage == "reconcile"))
                await Task.Delay(20, cancellation.Token);
            Assert.False(run.IsCompleted);
            Assert.Null(await _repository.GetPlaylistTrackCandidateCacheAsync("unsupported", laterId));
        }
        finally
        {
            release.TrySetResult();
            await held;
            await run.WaitAsync(cancellation.Token);
        }
        Assert.NotNull((await _repository.GetPlaylistWatchStateAsync("unsupported", laterId))?.LastCheckedUtc);
    }

    [Fact]
    public async Task Preparation_IsReadOnlyAndPreparedConsumptionDoesNotFetchAgain()
    {
        const string id = "12345678-1234-1234-1234-123456789abc";
        var playlist = await _repository.AddPlaylistWatchlistAsync("tidal", id, new PlaylistWatchlistMetadataInput("Prepared", null, null, 0));
        _snapshotHttp.Response = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent("{\"items\":[],\"totalNumberOfItems\":0,\"numberOfTracks\":0,\"title\":\"Prepared\"}") };
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        var prepared = await reconciler.PreparePlaylistSnapshotAsync(playlist!,
            new PlaylistHeadSnapshot("tidal", id, Name: "Prepared", TrackCount: 0), CancellationToken.None);
        Assert.Equal("Prepared", prepared.Name);
        Assert.Null(await _repository.GetPlaylistTrackCandidateCacheAsync("tidal", id));
        Assert.Empty(await _repository.GetPlaylistWatchTrackStatusesAsync("tidal", id));
        Assert.Empty(await _queueRepository.GetTasksAsync());
        _snapshotHttp.Response = _ => throw new InvalidOperationException("Prepared consumption performed a second source request");
        await reconciler.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
    }

    [Fact]
    public async Task PerformanceScopes_IsolateConcurrentOperationsAndRestoreNestedScope()
    {
        var logger = new ListLogger<WatchlistEngine>();
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Run(string source, long count, TaskCompletionSource ready, Task wait)
        {
            using var measurement = WatchlistPerformanceMeasurement.Start(logger, source, "synthetic");
            ready.SetResult();
            await wait;
            Assert.Same(measurement, WatchlistPerformanceMeasurement.Current);
            measurement.Increment("tracks_examined", count);
            using (var nested = WatchlistPerformanceMeasurement.Start(logger, source, "nested"))
                Assert.Same(nested, WatchlistPerformanceMeasurement.Current);
            Assert.Same(measurement, WatchlistPerformanceMeasurement.Current);
            using (measurement.Measure("cache_lookup")) { }
            measurement.SetOutcome("completed");
        }
        await Task.WhenAll(
            Run("spotify", 100, firstReady, secondReady.Task),
            Run("deezer", 3000, secondReady, firstReady.Task));
        Assert.Null(WatchlistPerformanceMeasurement.Current);
        var summaries = logger.Entries.Where(entry => entry.Fields?.ContainsKey("tracks_examined") == true).ToList();
        Assert.Equal(2, summaries.Count);
        Assert.Contains(summaries, entry => Equals(entry.Fields!["tracks_examined"], 100L));
        Assert.Contains(summaries, entry => Equals(entry.Fields!["tracks_examined"], 3000L));
        Assert.All(summaries, entry => Assert.True(Convert.ToInt64(entry.Fields!["cache_lookup_ms"]) >= 0));
        Assert.All(summaries, entry => Assert.False(entry.Fields!.ContainsKey("snapshot_expand_ms")));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void PerformanceScope_EmitsOneTerminalSummaryAndPreservesOriginalFailure(string outcome)
    {
        var logger = new ListLogger<WatchlistEngine>();
        var measurement = WatchlistPerformanceMeasurement.Start(logger, "spotify", "test");
        var original = new OperationCanceledException("original");
        var caught = Assert.Throws<OperationCanceledException>((Action)(() =>
        {
            using (measurement)
            {
                measurement.SetOutcome(outcome);
                throw original;
            }
        }));
        measurement.Dispose();
        Assert.Same(original, caught);
        Assert.Single(logger.Entries);
        Assert.Equal(outcome, logger.Entries[0].Fields!["outcome"]);
        Assert.Null(WatchlistPerformanceMeasurement.Current);
    }

    [Fact]
    public async Task ReconciliationMeasurement_ReportsEarlyRejectedPlaylistOnce()
    {
        var result = await _provider.GetRequiredService<WatchlistEngine>().ReconcilePlaylistAsync(null!, CancellationToken.None);
        Assert.False(result.Success);
        var summary = Assert.Single(_engineLogger.Entries.Where(entry => entry.Fields?.ContainsKey("outcome") == true));
        Assert.Equal("failed", summary.Fields!["outcome"]);
        Assert.Equal(0L, summary.Fields["queue_deferred_tracks"]);
        Assert.Equal(0L, summary.Fields["attempted_tracks"]);
        Assert.False(summary.Fields.ContainsKey("snapshot_expand_ms"));
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(100, 3000)]
    [InlineData(1000, 3000)]
    [InlineData(1000, 1000)]
    [InlineData(3000, 3000)]
    [InlineData(3100, 3000)]
    public async Task SyntheticTidalExpansion_ReportsRealPagesAndPreservesOrderAndLimit(int total, int limit)
    {
        var offsets = new List<int>();
        _snapshotHttp.Response = request =>
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal("100", query["limit"]);
            var offset = int.Parse(query["offset"].ToString());
            offsets.Add(offset);
            var items = Enumerable.Range(offset + 1, Math.Min(100, total - offset)).Select(id => new
            {
                item = new { id, title = "Synthetic " + id, artist = new { name = "Fixture Artist" }, album = new { title = "Fixture Album" }, duration = 180 }
            });
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { totalNumberOfItems = total, items })) };
        };
        var logger = new ListLogger<WatchlistEngine>();
        object snapshot;
        long processAllocationDelta;
        using (var measurement = WatchlistPerformanceMeasurement.Start(logger, "tidal", "synthetic"))
        {
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var method = typeof(WatchlistEngine).GetMethod("GetTidalSnapshotAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var task = (Task)method.Invoke(_provider.GetRequiredService<WatchlistEngine>(), new object[] { "12345678-1234-1234-1234-123456789abc", limit, CancellationToken.None })!;
            await task;
            snapshot = task.GetType().GetProperty("Result")!.GetValue(task)!;
            processAllocationDelta = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            measurement.SetOutcome("completed");
        }
        var candidates = (IReadOnlyList<PlaylistTrackCandidate>)snapshot.GetType().GetProperty("Candidates")!.GetValue(snapshot)!;
        var collected = Math.Min(total, limit);
        Assert.Equal(collected, candidates.Count);
        Assert.Equal(Enumerable.Range(1, collected).Select(id => id.ToString()), candidates.Select(candidate => candidate.TrackSourceId));
        Assert.Equal(Enumerable.Range(0, (collected + 99) / 100).Select(page => page * 100), offsets);
        var fields = Assert.Single(logger.Entries).Fields!;
        Assert.Equal((long)offsets.Count, fields["snapshot_pages_attempted"]);
        Assert.Equal((long)offsets.Count, fields["snapshot_pages_succeeded"]);
        Assert.Equal(total < limit, (bool)snapshot.GetType().GetProperty("IsComplete")!.GetValue(snapshot)!);
        Assert.Empty(await _queueRepository.GetTasksAsync());
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "watchlist-synthetic-observations.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(new { provider = "tidal", total, collected, pages = offsets.Count,
                elapsedMs = fields["total_elapsed_ms"], processAllocationDeltaBytes = processAllocationDelta,
                dotnet = Environment.Version.ToString(), kind = "synthetic-fake-http" }) + Environment.NewLine);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(3000)]
    public async Task SyntheticCandidateCache_ReusesValidatedRowsAndInvalidatesChangedReadiness(int count)
    {
        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var revisionMethod = typeof(WatchlistEngine).GetMethod("BuildProviderReadinessRevisionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var revision = await (Task<string>)revisionMethod.Invoke(engine, new object[] { "spotify" })!;
        var candidates = Enumerable.Range(1, count).Select(id => new PlaylistTrackCandidate(
            id.ToString(), null, "Synthetic " + id, "Fixture Artist", "Fixture Album", null, 180000, null, Array.Empty<string>())).ToList();
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("spotify", "measurement-cache", "revision-one",
            System.Text.Json.JsonSerializer.Serialize(candidates), PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision("spotify", candidates), revision, true);
        var logger = new ListLogger<WatchlistEngine>();
        using (var measurement = WatchlistPerformanceMeasurement.Start(logger, "spotify", "measurement-cache"))
        {
            var cached = await engine.GetCachedPlaylistTrackCandidatesAsync("spotify", "measurement-cache", CancellationToken.None);
            Assert.Equal(candidates.Select(candidate => candidate.TrackSourceId), cached.Select(candidate => candidate.TrackSourceId));
            measurement.SetOutcome("completed");
        }
        var fields = Assert.Single(logger.Entries).Fields!;
        Assert.True(Convert.ToInt64(fields["cache_lookup_ms"]) >= 0);
        Assert.True(Convert.ToInt64(fields["cache_deserialize_ms"]) >= 0);
        Assert.Equal(0L, fields["snapshot_pages_attempted"]);
        candidates[0] = candidates[0] with { Title = "Updated Synthetic" };
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("spotify", "measurement-cache", "revision-two",
            System.Text.Json.JsonSerializer.Serialize(candidates), PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision("spotify", candidates), revision, true);
        var updated = await engine.GetCachedPlaylistTrackCandidatesAsync("spotify", "measurement-cache", CancellationToken.None);
        Assert.Equal("Updated Synthetic", updated[0].Title);
        Assert.Equal(count, updated.Count);
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("spotify", "measurement-cache", "revision-three",
            System.Text.Json.JsonSerializer.Serialize(candidates), PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision("spotify", candidates), "changed-readiness", true);
        Assert.Empty(await engine.GetCachedPlaylistTrackCandidatesAsync("spotify", "measurement-cache", CancellationToken.None));
        Assert.Empty(await _queueRepository.GetTasksAsync());
    }

    [Fact]
    public void PerformanceScope_LoggerFailureCannotReplaceOperationalError()
    {
        var logger = new ListLogger<WatchlistEngine>(failLogging: true);
        var original = new InvalidOperationException("original operation failed");
        var caught = Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var measurement = WatchlistPerformanceMeasurement.Start(logger, "spotify", "test");
            measurement.SetOutcome("failed");
            throw original;
        }));
        Assert.Same(original, caught);
        Assert.Null(WatchlistPerformanceMeasurement.Current);
    }

    [Fact]
    public async Task RunOnce_LeaseRenewalFault_StillEndsTheAdmissionRun()
    {
        var admission = _provider.GetRequiredService<WatchlistQueueAdmissionService>();
        var coordinator = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance)
        {
            // The renewal loop faults once it runs; the run's cleanup must still reach EndRun.
            LifecycleFaultInjectionForTesting = stage =>
                stage == "lease-renewal" ? new InvalidOperationException("lease renewal failed") : null
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeRunOnceAsync(coordinator));

        var activeGeneration = typeof(WatchlistQueueAdmissionService)
            .GetField("_activeGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(admission);
        Assert.Equal(0L, activeGeneration);
    }

    [Fact]
    public async Task RunOnce_SetupFaultAfterGateWait_ReleasesTheCycleGate()
    {
        var coordinator = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance)
        {
            LifecycleFaultInjectionForTesting = stage =>
                stage == "cycle-setup" ? new InvalidOperationException("cycle setup failed") : null
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeRunOnceAsync(coordinator));
        Assert.Equal("cycle setup failed", failure.Message);

        // The setup fault also escaped before the cycle body's finally: a runtime reset
        // must not find a stale, already-disposed active-cycle CTS.
        await coordinator.ResetRuntimeAsync(CancellationToken.None);

        // The gate was acquired before the fault: a second run must not wait forever.
        coordinator.LifecycleFaultInjectionForTesting = null;
        await InvokeRunOnceAsync(coordinator).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task RuntimeReset_AfterCycleTokenSourceWasDisposed_DoesNotThrow()
    {
        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var field = typeof(WatchlistRunCoordinator)
            .GetField("_activeCycleCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var disposed = new CancellationTokenSource();
        disposed.Dispose();
        field.SetValue(hosted, disposed);

        // The run's using-disposal can win the race against the outer finally that clears
        // the field; cancelling the stale source is then a no-op, not a reset failure.
        await hosted.ResetRuntimeAsync(CancellationToken.None);

        Assert.Null(field.GetValue(hosted));
    }

    [Fact]
    public async Task RunOnce_FaultDuringAdmissionSetup_CancelsAndAwaitsTheLeaseRenewalLoop()
    {
        var renewalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance)
        {
            LifecycleFaultInjectionForTesting = stage =>
                stage == "cycle-admission" ? new InvalidOperationException("admission setup failed") : null,
            LeaseRenewalDelayForTesting = async (_, token) =>
            {
                renewalEntered.TrySetResult();
                await renewalRelease.Task;
                try
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    renewalExited.TrySetResult(token.IsCancellationRequested);
                }
            }
        };

        var run = InvokeRunOnceAsync(coordinator);
        await renewalEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Strict: while the renewal seam is blocked the run cannot be complete, so the
        // run's finally must actually be awaiting the renewal loop.
        Assert.False(run.IsCompleted);
        renewalRelease.TrySetResult();

        // The fault happens after the renewal loop started but before the run's own
        // try/finally. The exception must be the injected one (never an
        // ObjectDisposedException from the renewal's linked CTS)...
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Equal("admission setup failed", failure.Message);
        // ...and the renewal loop must have been cancelled and awaited to completion.
        Assert.True(await renewalExited.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task RunOnce_LeaseRenewalFault_DoesNotReplaceTheCycleFailure()
    {
        var coordinator = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance)
        {
            LifecycleFaultInjectionForTesting = stage => stage switch
            {
                "cycle-core" => new InvalidOperationException("cycle core failed"),
                "lease-renewal" => new InvalidOperationException("lease renewal failed"),
                _ => null
            }
        };

        // A renewal fault is raised from the run's finally; it must not replace the cycle's
        // own exception.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeRunOnceAsync(coordinator));
        Assert.Equal("cycle core failed", failure.Message);
    }

    [Fact]
    public async Task RunOnce_SummaryPublishFailure_DoesNotWedgeTheCycleGate()
    {
        var coordinator = new WatchlistRunCoordinator(
            new ThrowingSummaryServiceProvider(_provider),
            NullLogger<WatchlistRunCoordinator>.Instance);

        // The publish failure is observability-only: it must neither escape the run nor
        // skip the cycle-gate release in the finally.
        await InvokeRunOnceAsync(coordinator).WaitAsync(TimeSpan.FromSeconds(20));
        // A second run proves the gate was released; a wedged gate would wait forever.
        await InvokeRunOnceAsync(coordinator).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void PreparationProgress_NeverReportsMoreCheckedPlaylistsThanExist()
    {
        var coordinator = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var publish = typeof(WatchlistRunCoordinator)
            .GetMethod("PublishPlatformProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var recordPreparation = typeof(WatchlistRunCoordinator)
            .GetMethod("RecordPreparationProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;

        publish.Invoke(coordinator, new object[]
        {
            new List<WatchlistPlatformProgress>
            {
                new("spotify", "Spotify", TotalPlaylists: 2, HeadsChecked: 2, Unchanged: 2,
                    Changed: 0, New: 0, RequiresExpansion: 0, Failed: 0)
            }
        });
        // Both heads were already counted; repeated preparation (a retried playlist)
        // must not push the checked count past the total.
        recordPreparation.Invoke(coordinator, new object[] { "spotify" });
        recordPreparation.Invoke(coordinator, new object[] { "spotify" });
        recordPreparation.Invoke(coordinator, new object[] { "spotify" });

        var progress = Assert.Single(coordinator.GetRuntimeHealth().PlatformProgress);
        Assert.Equal(2, progress.TotalPlaylists);
        Assert.Equal(2, progress.HeadsChecked);
    }

    [Fact]
    public async Task CancelledRun_ReportsCancellationWhileWaitingForCycleGate()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var coordinator = new WatchlistRunCoordinator(_provider, logger);
        var run = typeof(WatchlistRunCoordinator).GetMethod("RunOnceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var task = (Task)run.Invoke(coordinator, new object[] { cancellation.Token })!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        var summary = Assert.Single(logger.Entries.Where(entry => entry.Fields?.ContainsKey("outcome") == true));
        Assert.Equal("cancelled", summary.Fields!["outcome"]);
        Assert.True(summary.Fields.ContainsKey("cycle_gate_wait_ms"));
    }

    // ------------------------------------------------------------------ hosted lifecycle reliability
    //
    // These regressions start the real coordinator through StartAsync (the actual hosted
    // lifecycle), inject one recoverable failure at a guarded boundary, and require the SAME
    // worker instance to recover, keep its pending trigger and consume the retained request.
    // The fault-injection and retry-delay seams are internal test hooks that are null in
    // production; the assertions are about recovery behavior, not about the seams.

    private async Task<WatchlistRunCoordinator> StartRecoveryFixtureAsync(
        ListLogger<WatchlistRunCoordinator> logger,
        BackgroundWorkCoordinator background,
        string playlistId)
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", playlistId, new PlaylistWatchlistMetadataInput("Lifecycle", null, null, 0));
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "unsupported", playlistId);
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "due", cycleStartedUtc: null, cycleCompletedUtc: null, nextCycleUtc: DateTimeOffset.UtcNow.AddMinutes(-1));
        return new WatchlistRunCoordinator(_provider, background, new WatchlistRunSignal(), logger);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string> describe, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail(describe());
            }

            await Task.Delay(50);
        }
    }

    /// <summary>
    /// The full recovery path over the real admission machinery: a persisted due request,
    /// one injected startup failure, the worker retrying into recovery, request consumption
    /// and exactly one admission through the shared dedupe path — with the queue stable
    /// across further cycles, so recovery never double-admits.
    /// </summary>
    [Fact]
    public async Task HostedWorker_StartupRecoveryFailure_IsRetriedAndTheRetainedRequestIsConsumed()
    {
        EnableRealQueueAdmissionFixture();
        var settings = _settingsService.LoadSettings();
        settings.WatchMaxItemsPerRun = 5;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);
        const string playlistId = "12345678-1234-1234-1234-123456789ab1";
        await _repository.AddPlaylistWatchlistAsync("spotify", playlistId, new PlaylistWatchlistMetadataInput("Recovery Admission", null, null, 1));
        await ConfigurePlaylistDestinationAsync("spotify", playlistId);
        _snapshotHttp.AsyncResponse = (request, _) =>
        {
            var isItems = request.RequestUri!.AbsolutePath.EndsWith("/items", StringComparison.Ordinal);
            var content = isItems
                ? System.Text.Json.JsonSerializer.Serialize(new
                {
                    totalNumberOfItems = 1,
                    items = new[] { new { item = new { id = "0000000000000000000001", title = "Synthetic 1", isrc = "USAAA2600001", duration = 180, artist = new { name = "Fixture Artist" }, album = new { title = "Album 1" } } } }
                })
                : "{\"title\":\"Recovery Admission\",\"numberOfTracks\":1,\"lastUpdated\":\"one\"}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(content) });
        };
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", playlistId);
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "due", cycleStartedUtc: null, cycleCompletedUtc: null, nextCycleUtc: DateTimeOffset.UtcNow.AddMinutes(-1));

        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = new WatchlistRunCoordinator(_provider, background, new WatchlistRunSignal(), logger);
        var recoveryFaults = 0;
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "startup-recovery" && Interlocked.CompareExchange(ref recoveryFaults, 1, 0) == 0
                ? new InvalidOperationException("transient startup recovery failure")
                : null;
        hosted.LifecycleRetryDelayForTesting = (_, _) => Task.CompletedTask;

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => await _repository.GetWatchlistReconciliationRequestCountAsync() == 0
                    && (await _queueRepository.GetTasksAsync()).Count > 0,
                () => "the worker did not recover from the startup failure, consume the retained request and admit due work. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            Assert.Equal(1, recoveryFaults);
            var health = hosted.GetRuntimeHealth();
            Assert.True(
                string.IsNullOrEmpty(health.WorkerState) || health.WorkerState is "waiting" or "running",
                $"worker state after recovery: {health.WorkerState} / {health.WorkerLastError}");
            Assert.Null(health.WorkerLastError);

            // The queue stays exactly one across further cycles: recovery never double-admits.
            var queue = await _queueRepository.GetTasksAsync();
            Assert.Single(queue);
            Assert.All(queue, item => Assert.Equal("queued", item.Status));
            await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token);
            var settledQueue = await _queueRepository.GetTasksAsync();
            Assert.Equal(queue.Count, settledQueue.Count);
        }
        finally
        {
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }

        Assert.Equal("stopped", hosted.GetRuntimeHealth().WorkerState);
    }

    [Fact]
    public async Task HostedWorker_StartupRecoveryFailure_EmptyFixture_IsRetriedAndTheRetainedRequestIsConsumed()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "recovery-startup");
        var recoveryFaults = 0;
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "startup-recovery" && Interlocked.CompareExchange(ref recoveryFaults, 1, 0) == 0
                ? new InvalidOperationException("transient startup recovery failure")
                : null;
        hosted.LifecycleRetryDelayForTesting = (_, _) => Task.CompletedTask;

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => await _repository.GetWatchlistReconciliationRequestCountAsync() == 0,
                () => "the worker did not recover from the startup failure and consume the retained request. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            Assert.Equal(1, recoveryFaults);
            var health = hosted.GetRuntimeHealth();
            Assert.True(
                string.IsNullOrEmpty(health.WorkerState) || health.WorkerState is "waiting" or "running",
                $"worker state after recovery: {health.WorkerState} / {health.WorkerLastError}");
            Assert.Null(health.WorkerLastError);
        }
        finally
        {
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }

        Assert.Equal("stopped", hosted.GetRuntimeHealth().WorkerState);
    }

    [Fact]
    public async Task HostedWorker_SchedulerWaitFailure_IsRetriedWithoutARestart_AndConsumesRetainedWork()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "recovery-scheduler");
        var waitFaults = 0;
        var retryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "scheduler-wait" && Interlocked.CompareExchange(ref waitFaults, 1, 0) == 0
                ? new InvalidOperationException("transient scheduler wait failure")
                : null;
        hosted.LifecycleRetryDelayForTesting = async (_, token) =>
        {
            if (Interlocked.CompareExchange(ref waitFaults, 0, 0) == 1)
            {
                await retryGate.Task.WaitAsync(token);
            }
        };

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            // Hold inside the backoff and verify the reported stage is the boundary
            // that actually failed, not a later one.
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerState == "retrying"
                    && hosted.GetRuntimeHealth().WorkerLastError is not null,
                () => "the worker never entered its retry backoff. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            Assert.Equal("scheduler-wait", hosted.GetRuntimeHealth().WorkerFailureStage);

            retryGate.TrySetResult();
            await WaitUntilAsync(
                async () => await _repository.GetWatchlistReconciliationRequestCountAsync() == 0,
                () => "a scheduler-wait failure killed the worker instead of being retried. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            Assert.Equal(1, waitFaults);
        }
        finally
        {
            retryGate.TrySetResult();
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }

        Assert.Equal("stopped", hosted.GetRuntimeHealth().WorkerState);
    }

    [Fact]
    public async Task HostedWorker_NonShutdownCancellation_IsRecoverableAndDoesNotExitTheLoop()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "recovery-cancel");
        var cancellations = 0;
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "cycle-run" && Interlocked.CompareExchange(ref cancellations, 1, 0) == 0
                ? new OperationCanceledException("synthetic non-shutdown cancellation")
                : null;
        hosted.LifecycleRetryDelayForTesting = (_, _) => Task.CompletedTask;

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        var shutdownErrorCount = 0;
        try
        {
            await WaitUntilAsync(
                async () => await _repository.GetWatchlistReconciliationRequestCountAsync() == 0,
                () => "an unexpected cancellation permanently exited the worker loop. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            Assert.Equal(1, cancellations);
            shutdownErrorCount = logger.Entries.Count(entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }

        Assert.Equal("stopped", hosted.GetRuntimeHealth().WorkerState);
        // Genuine shutdown must exit promptly without an additional erroneous failure log.
        Assert.Equal(shutdownErrorCount, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
    }

    [Fact]
    public async Task HostedWorker_FatalException_RemainsTerminalAndIsVisibleInRuntimeHealth()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "fatal-worker");
        hosted.LifecycleFaultInjectionForTesting = _ => new UnrecoverableWorkerFaultException("watchlist coordinator is unrecoverable");

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerState == "failed",
                () => "a fatal worker exception was never made visible in runtime health. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            var health = hosted.GetRuntimeHealth();
            // The fault escaped local handling, so the escape point is the honest stage.
            Assert.Equal("execute-task", health.WorkerFailureStage);
            Assert.Contains("unrecoverable", health.WorkerLastError, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(health.WorkerFailureUtc);
        }
        finally
        {
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task HostedWorker_RuntimeReset_PreservesAnUnresolvedWorkerFailure()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "reset-preserves");
        var recoveryFaults = 0;
        var recoveryRetryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "startup-recovery" && Interlocked.CompareExchange(ref recoveryFaults, 1, 0) == 0
                ? new InvalidOperationException("unresolved recovery failure")
                : null;
        hosted.LifecycleRetryDelayForTesting = async (_, token) =>
        {
            if (Interlocked.CompareExchange(ref recoveryFaults, 0, 0) == 1)
            {
                await recoveryRetryGate.Task.WaitAsync(token);
            }
        };

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerState == "retrying"
                    && hosted.GetRuntimeHealth().WorkerLastError is not null,
                () => "the worker never reported its retrying state. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));

            var before = hosted.GetRuntimeHealth();
            await hosted.ResetRuntimeAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            var after = hosted.GetRuntimeHealth();
            // The reset must not erase the unresolved failure and must not claim a completed cycle.
            Assert.Equal("retrying", after.WorkerState);
            Assert.Equal(before.WorkerLastError, after.WorkerLastError);
            Assert.Equal(before.WorkerFailureUtc, after.WorkerFailureUtc);
            Assert.Null(after.LastCycleCompletedUtc);

            // Actual recovery — not the reset — clears the failure.
            recoveryFaults = 0;
            recoveryRetryGate.TrySetResult();
            await WaitUntilAsync(
                async () => await _repository.GetWatchlistReconciliationRequestCountAsync() == 0,
                () => "the worker never recovered after the failure was released. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            var recovered = hosted.GetRuntimeHealth();
            Assert.True(recovered.WorkerState is "waiting" or "running", $"state after recovery: {recovered.WorkerState}");
            Assert.Null(recovered.WorkerLastError);
        }
        finally
        {
            recoveryRetryGate.TrySetResult();
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task HostedWorker_ShutdownDuringRetryBackoff_ReportsStoppedNotFailed()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "shutdown-backoff");
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "scheduler-wait" ? new InvalidOperationException("recurring recoverable failure") : null;
        // Hold the worker inside the backoff until the test cancels, then reproduce
        // exactly what Task.Delay does: throw the stopping cancellation.
        hosted.LifecycleRetryDelayForTesting = async (_, token) =>
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(20);
            }

            throw new OperationCanceledException(token);
        };

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerState == "retrying",
                () => "the worker never entered its retry backoff. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
        }
        finally
        {
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }

        // Shutdown during the backoff must end the graceful path: ExecuteTask is
        // completed (not faulted), and the worker state reads stopped, never failed.
        var executeTask = Assert.IsAssignableFrom<Task>(hosted.ExecuteTask);
        Assert.True(executeTask.IsCompleted);
        Assert.False(executeTask.IsFaulted);
        var stopped = hosted.GetRuntimeHealth();
        Assert.Equal("stopped", stopped.WorkerState);
        // The historical failure stays separately identifiable after shutdown.
        Assert.Equal("scheduler-wait", stopped.WorkerFailureStage);
        Assert.NotNull(stopped.WorkerLastError);
        Assert.Contains("recurring recoverable failure", stopped.WorkerLastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HostedWorker_FatalCycleCoreFailure_IsTerminalNotSwallowedByTheCycleHandler()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "fatal-cycle-core");
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "cycle-core" ? new UnrecoverableWorkerFaultException("fatal inside the cycle handler") : null;
        hosted.LifecycleRetryDelayForTesting = (_, _) => Task.CompletedTask;

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerState == "failed",
                () => "a fatal failure inside the cycle handler was swallowed and the worker kept running as if healthy. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            var health = hosted.GetRuntimeHealth();
            Assert.Contains("fatal inside the cycle handler", health.WorkerLastError, StringComparison.OrdinalIgnoreCase);
            // The swallowed-and-continued failure would have consumed the request.
            Assert.True(await _repository.GetWatchlistReconciliationRequestCountAsync() > 0,
                "the fatal cycle failure must not have been followed by further admission.");
        }
        finally
        {
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task HostedWorker_CycleCoreRecoverableFailure_UsesTheWorkerRetryPolicy()
    {
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var background = new BackgroundWorkCoordinator();
        var hosted = await StartRecoveryFixtureAsync(logger, background, "cycle-core-retry");
        var cycleFaults = 0;
        var retryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosted.LifecycleFaultInjectionForTesting = stage =>
            stage == "cycle-core" && Interlocked.CompareExchange(ref cycleFaults, 1, 0) == 0
                ? new InvalidOperationException("transient cycle failure")
                : null;
        hosted.LifecycleRetryDelayForTesting = async (_, token) =>
        {
            if (Interlocked.CompareExchange(ref cycleFaults, 0, 0) == 1)
            {
                await retryGate.Task.WaitAsync(token);
            }
        };

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await hosted.StartAsync(lifetime.Token);
        background.ReleaseBackgroundWorkers();
        try
        {
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerState == "retrying"
                    && hosted.GetRuntimeHealth().WorkerLastError is not null,
                () => "a real cycle failure never became a visible worker retry. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
            var health = hosted.GetRuntimeHealth();
            // The cycle-run boundary is the guarded boundary a cycle-core failure
            // belongs to; scheduler-wait must never be named for it.
            Assert.Equal("cycle-run", health.WorkerFailureStage);
            Assert.NotNull(health.WorkerNextRetryUtc);

            // The failed cycle scheduled its next attempt at the watch interval
            // (existing end-of-cycle semantics). Pull the retained request's due
            // slot forward like a user re-trigger: re-mark the scheduler row due
            // and wake the worker through its own trigger API, so the retried
            // attempt runs deterministically instead of after the full interval.
            retryGate.TrySetResult();
            await _repository.UpdateWatchlistCycleStateAsync(
                "playlist", "due", cycleStartedUtc: null, cycleCompletedUtc: null,
                nextCycleUtc: DateTimeOffset.UtcNow.AddMinutes(-1));
            await hosted.TriggerRunOnceAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(
                async () => hosted.GetRuntimeHealth().WorkerLastError is null
                    && hosted.GetRuntimeHealth().WorkerState is "waiting" or "running",
                () => "the retried attempt never ran to a success that clears the failure. Logs:\n"
                    + string.Join("\n", logger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));

            // The lease safeguard is preserved: the failed cycle held the request's
            // lease, so the retained request stays claimed — never deleted, never
            // reset — until its lease window expires, exactly as designed. The
            // re-trigger's own "all" request may still be pending for its slot.
            var retained = Assert.Single(
                await _repository.GetWatchlistReconciliationRequestsAsync(includePreparedSnapshotJson: false),
                item => item.Identifier == "cycle-core-retry");
            Assert.Equal("processing", retained.Status);
            var recovered = hosted.GetRuntimeHealth();
            Assert.True(recovered.WorkerState is "waiting" or "running", $"state after recovery: {recovered.WorkerState}");
            Assert.Null(recovered.WorkerLastError);
        }
        finally
        {
            retryGate.TrySetResult();
            lifetime.Cancel();
            await hosted.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private sealed class UnrecoverableWorkerFaultException : Exception
    {
        public UnrecoverableWorkerFaultException(string message) : base(message) { }
    }

    [Fact]
    public async Task ReconciliationMeasurement_ReportsRealProviderFailureWithoutReplacingException()
    {
        var id = "12345678-1234-1234-1234-123456789abc";
        var playlist = await _repository.AddPlaylistWatchlistAsync("tidal", id, new PlaylistWatchlistMetadataInput("Synthetic", null, null, null));
        var original = new HttpRequestException("synthetic transport failure");
        _snapshotHttp.Response = _ => throw original;
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _provider.GetRequiredService<WatchlistEngine>()
            .ReconcilePlaylistAsync(playlist!, CancellationToken.None, prefetchedHead: new PlaylistHeadSnapshot("tidal", id, Name: "Synthetic", TrackCount: 100)));
        Assert.Same(original, exception);
        var fields = Assert.Single(_engineLogger.Entries.Where(entry => entry.Fields?.ContainsKey("outcome") == true)).Fields!;
        Assert.Equal("failed", fields["outcome"]);
        Assert.Equal("provider_io", fields["failure_category"]);
        Assert.Equal(1L, fields["snapshot_pages_attempted"]);
        Assert.Equal(0L, fields["snapshot_pages_succeeded"]);
        Assert.True(fields.ContainsKey("snapshot_expand_ms"));
        Assert.Empty(await _queueRepository.GetTasksAsync());
    }

    [Fact]
    public async Task ReconciliationMeasurement_ReportsCancellationDuringProviderExpansion()
    {
        var id = "12345678-1234-1234-1234-123456789abc";
        var playlist = await _repository.AddPlaylistWatchlistAsync("tidal", id, new PlaylistWatchlistMetadataInput("Synthetic", null, null, null));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _snapshotHttp.AsyncResponse = async (_, token) => { entered.SetResult(); return await never.Task.WaitAsync(token); };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = _provider.GetRequiredService<WatchlistEngine>().ReconcilePlaylistAsync(playlist!, cancellation.Token,
            prefetchedHead: new PlaylistHeadSnapshot("tidal", id, Name: "Synthetic", TrackCount: 100));
        await entered.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        var fields = Assert.Single(_engineLogger.Entries.Where(entry => entry.Fields?.ContainsKey("outcome") == true)).Fields!;
        Assert.Equal("cancelled", fields["outcome"]);
        Assert.Equal(1L, fields["snapshot_pages_attempted"]);
        Assert.Equal(0L, fields["snapshot_pages_succeeded"]);
        Assert.Empty(await _queueRepository.GetTasksAsync());
    }

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watch-hosted-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _configScope = new TestConfigRootScope(_tempRoot);

        var dbPath = Path.Join(_tempRoot, "library.db");
        var queueDbPath = Path.Join(_tempRoot, "queue.db");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={dbPath}",
                ["ConnectionStrings:Queue"] = $"Data Source={queueDbPath}",
                ["DataDirectory"] = _tempRoot
            })
            .Build();

        var dbService = new LibraryDbService(config, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        _repository = new LibraryRepository(config, NullLogger<LibraryRepository>.Instance);
        _configStore = new LibraryConfigStore(
            _repository,
            NullLogger<LibraryConfigStore>.Instance,
            new StubHostEnvironment(_tempRoot));
        _playlistVisualService = new PlaylistVisualService(
            new StubHttpClientFactory(),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);
        _settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = true;
        settings.WatchPollIntervalSeconds = 1;
        settings.WatchDelayBetweenArtistsSeconds = 1;
        settings.WatchDelayBetweenPlaylistsSeconds = 1;
        settings.WatchMaxItemsPerRun = 50;
        _settingsService.SaveSettings(settings);
        var profileService = new TaggingProfileService(
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<TaggingProfileService>.Instance);
        var profiles = await profileService.LoadAsync();
        profiles.Add(new DeezSpoTag.Core.Models.Settings.TaggingProfile
        {
            Id = "watchlist-test-profile",
            Name = "Watchlist Test Profile"
        });
        await profileService.SaveAsync(profiles);
        var destinationFolder = await _repository.AddFolderAsync(
            new LibraryRepository.FolderUpsertInput(
                RootPath: Path.Join(_tempRoot, "music"),
                DisplayName: "Watchlist Test Library",
                Enabled: true,
                LibraryName: "Music",
                DesiredQuality: "flac",
                ConvertEnabled: false,
                ConvertFormat: null,
                ConvertBitrate: null,
                AutoTagProfileId: "watchlist-test-profile"));
        _destinationFolderId = destinationFolder.Id;
        var queueAdmission = new WatchlistQueueAdmissionService();
        _queueRepository = new DownloadQueueRepository(
            config,
            NullLogger<DownloadQueueRepository>.Instance);

        var deferredServices = new DeferredServiceProvider();
        var playlistWatchService = new WatchlistEngine(
            _repository,
            new WatchlistEngine.PlaylistWatchPlatformServices
            {
                SpotifyMetadataService = null!,
                SpotifyPathfinderMetadataClient = null!,
                SpotifyArtistService = null!,
                DeezerClient = null!,
                DeezerGatewayService = null!,
                AppleCatalogService = new AppleMusicCatalogService(
                    _snapshotHttp,
                    _settingsService,
                    NullLogger<AppleMusicCatalogService>.Instance,
                    new MemoryCache(new MemoryCacheOptions())),
                BoomplayMetadataService = null!,
                BoomplayWatchlistMappingService = null!,
                YouTubeMusicClient = new YouTubeMusicSearchClient(_snapshotHttp.CreateDynamicClient()),
                AudiomackClient = new AudiomackApiClient(_snapshotHttp,
                    new AudiomackWebCredentialsProvider(_snapshotHttp, NullLogger<AudiomackWebCredentialsProvider>.Instance),
                    NullLogger<AudiomackApiClient>.Instance),
                AudiomackIdentityResolver = _audiomackIdentity,
                LibraryRecommendationService = null!,
                HttpClientFactory = _snapshotHttp,
                TidalAccessTokenProvider = new StubTidalAccessTokenProvider()
            },
            new WatchlistEngine.PlaylistWatchRuntimeServices
            {
                PlaylistVisualService = null!,
                WatchlistQueueAdmissionService = queueAdmission,
                ActivitiesRealtimeService = null!
            },
            _settingsService,
            serviceProvider: deferredServices,
            localIdentityResolver: new PassthroughLocalTrackAmbiguityResolver(),
            logger: _engineLogger);

        var artistWatchService = new ArtistWatchService(
            _repository,
            new ArtistWatchPlatformDependencies(
                spotifyArtistService: null!,
                spotifyMetadataService: null!,
                appleCatalogService: null!,
                deezerClient: null!,
                qobuzArtistService: null!,
                qobuzApiClient: null!,
                tidalTokens: null!,
                httpClientFactory: null!),
            new PlaylistWatchReconciler(playlistWatchService),
            _settingsService,
            activitiesRealtime: null!,
            NullLogger<ArtistWatchService>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(
            new DeezSpoTag.Services.Download.Shared.Models.DeezSpoTagListener());
        services.AddSingleton(_settingsService);
        services.AddSingleton(_repository);
        services.AddSingleton(_playlistVisualService);
        services.AddSingleton(_queueRepository);
        services.AddSingleton(queueAdmission);
        services.AddSingleton(new DownloadDedupeService(
            _queueRepository,
            _repository,
            NullLogger<DownloadDedupeService>.Instance,
            new PassthroughLocalTrackAmbiguityResolver()));
        services.AddSingleton(playlistWatchService);
        services.AddSingleton(new PlaylistWatchReconciler(playlistWatchService));
        services.AddSingleton(artistWatchService);
        services.AddSingleton(CreateProfileResolutionService());
        _provider = services.BuildServiceProvider();
        deferredServices.Attach(_provider);
    }

    private sealed class DeferredServiceProvider : IServiceProvider
    {
        private IServiceProvider? _inner;
        public void Attach(IServiceProvider inner) => _inner = inner;
        public object? GetService(Type serviceType) => (_inner ?? throw new InvalidOperationException("Test services are not ready.")).GetService(serviceType);
    }

    public Task DisposeAsync()
    {
        _provider?.Dispose();
        _configScope?.Dispose();
        try
        {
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
    public async Task UnchangedLargePlaylistDoesNotReconcileEveryTrackAgain()
    {
        var settings = _settingsService.LoadSettings();
        settings.PlaylistSnapshotTrackLimit = 3000;
        settings.WatchUseSnapshotIdChecking = true;
        _settingsService.SaveSettings(settings);
        var candidates = Enumerable.Range(1, 3000).Select(index => new PlaylistTrackCandidate(
            index.ToString(),
            "ISRC" + index,
            "Track " + index,
            "Artist",
            "Album",
            null,
            180000,
            false,
            Array.Empty<string>(),
            SourcePosition: index)).ToList();
        var playlist = await _repository.AddPlaylistWatchlistAsync(
            "unsupported",
            "large-unchanged",
            new PlaylistWatchlistMetadataInput("Large", null, null, 3000));
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        var prepared = await reconciler.PreparePlaylistSnapshotAsync(playlist!, null, CancellationToken.None);
        prepared = prepared with
        {
            Candidates = candidates,
            SnapshotId = "snap-large",
            Name = "Large",
            TrackCount = 3000,
            IsComplete = true,
            IsAuthoritativeEmpty = false,
            SourceItemsObserved = 3000,
            IdentityRevision = PlaylistCandidateContract.BuildIdentityRevision("unsupported", candidates),
            WasExpanded = true,
            SnapshotTrackLimit = 3000
        };

        var first = await reconciler.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
        Assert.True(first.Success, first.Message);
        var firstSummary = LatestSummary();
        Assert.Equal(3000L, Counter(firstSummary, "tracks_reconciled"));
        Assert.Equal(0L, Counter(firstSummary, "unchanged_selection_reused"));

        var second = await reconciler.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: prepared);
        Assert.True(second.Success, second.Message);
        var secondSummary = LatestSummary();
        Assert.Equal(0L, Counter(secondSummary, "tracks_reconciled"));
        Assert.Equal(0L, Counter(secondSummary, "tracks_persisted"));
        Assert.Equal(0L, Counter(secondSummary, "library_identity_resolved"));
        Assert.False(secondSummary.ContainsKey("batch_identity_lookup_ms"));
        Assert.Equal(1L, Counter(secondSummary, "unchanged_selection_reused"));
        Assert.Equal(3000, (await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "large-unchanged")).Count);

        var added = candidates.Concat(Enumerable.Range(3001, 10).Select(index => new PlaylistTrackCandidate(
            index.ToString(),
            "ISRC" + index,
            "Track " + index,
            "Artist",
            "Album",
            null,
            180000,
            false,
            Array.Empty<string>(),
            SourcePosition: index))).ToList();
        var changed = prepared with
        {
            Candidates = added,
            SnapshotId = "snap-large-2",
            TrackCount = 3010,
            SourceItemsObserved = 3010,
            IdentityRevision = PlaylistCandidateContract.BuildIdentityRevision("unsupported", added)
        };
        var third = await reconciler.ReconcilePlaylistAsync(playlist!, CancellationToken.None, preparedSnapshot: changed);
        Assert.True(third.Success, third.Message);
        var thirdSummary = LatestSummary();
        Assert.Equal(10L, Counter(thirdSummary, "tracks_reconciled"));
        Assert.Equal(10L, Counter(thirdSummary, "tracks_persisted"));
        Assert.Equal(0L, Counter(thirdSummary, "unchanged_selection_reused"));
        Assert.Equal(3010, (await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "large-unchanged")).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedSnapshotRechecksUnavailableWhenDueOrPreferencesChange(bool changePreferences)
    {
        var (playlist, snapshot) = await ReconciliationFixtureAsync("recheck");
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        Assert.True((await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: snapshot)).Success);
        var before = Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "recheck"));
        Assert.Equal("unavailable", before.Status);
        var deadline = changePreferences ? DateTimeOffset.UtcNow.AddDays(2) : DateTimeOffset.UtcNow.AddMinutes(-1);
        await _repository.MarkPlaylistWatchTrackUnavailableAsync("unsupported", "recheck", "1", null,
            "Previous check", changePreferences ? "previous-preferences" : before.UnavailableSettingsFingerprint!, deadline);

        Assert.True((await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: snapshot)).Success);
        var after = Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "recheck"));
        Assert.NotEqual(deadline, after.UnavailableNextRecheckUtc);
        Assert.True(after.UnavailableNextRecheckUtc > DateTimeOffset.UtcNow);
        // Availability was reconsidered without repeating library identity matching.
        Assert.Equal(0L, Counter(LatestSummary(), "tracks_reconciled"));
    }

    [Fact]
    public async Task ChangedSnapshotUpdatesExistingPositionsAndMetadata()
    {
        var (playlist, snapshot) = await ReconciliationFixtureAsync("reordered", 2);
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        Assert.True((await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: snapshot)).Success);
        var candidates = snapshot.Candidates.Reverse().Select((track, index) => track with
            { SourcePosition = index + 1, Title = "Corrected " + track.TrackSourceId }).ToList();
        var changed = snapshot with { Candidates = candidates, SnapshotId = "reordered-v2",
            IdentityRevision = PlaylistCandidateContract.BuildIdentityRevision("unsupported", candidates) };
        Assert.True((await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: changed)).Success);
        var statuses = await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "reordered");
        Assert.Equal(2, statuses.Single(track => track.TrackSourceId == "1").SourcePosition);
        Assert.Equal(1, statuses.Single(track => track.TrackSourceId == "2").SourcePosition);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_tempRoot, "library.db"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT title FROM playlist_watch_track WHERE source_id='reordered' AND track_source_id='1'";
        Assert.Equal("Corrected 1", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task FailedReconciliationDoesNotPublishACompletedLibraryWatermark()
    {
        var (playlist, snapshot) = await ReconciliationFixtureAsync("interrupted", 2);
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_tempRoot, "library.db"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER interrupt_reconcile BEFORE UPDATE OF identity_status ON playlist_watch_track WHEN NEW.track_source_id='2' BEGIN SELECT RAISE(ABORT,'injected interruption'); END;";
        await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: snapshot));
        var interrupted = await _repository.GetPlaylistTrackCandidateCacheAsync("unsupported", "interrupted");
        Assert.NotNull(interrupted);
        Assert.Empty(WatchlistEngine.PlaylistReconcileDelta.ReadLibraryWatermark(interrupted.IdentityRevision));
        Assert.Equal(2, (await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "interrupted")).Count);
        command.CommandText = "DROP TRIGGER interrupt_reconcile";
        await command.ExecuteNonQueryAsync();
        Assert.True((await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: snapshot)).Success);
        var recovered = await _repository.GetPlaylistTrackCandidateCacheAsync("unsupported", "interrupted");
        Assert.NotEmpty(WatchlistEngine.PlaylistReconcileDelta.ReadLibraryWatermark(recovered!.IdentityRevision));
        Assert.Equal(2, (await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "interrupted")).Count);
        Assert.Equal(2L, Counter(LatestSummary(), "tracks_reconciled"));
    }

    [Fact]
    public async Task AvailabilityRecheckReopensOnlyDueMissingLedgerRows()
    {
        var (playlist, snapshot) = await ReconciliationFixtureAsync("due-ledger", 2);
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        Assert.True((await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: snapshot)).Success);
        var status = (await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "due-ledger")).First();
        var fingerprint = status.UnavailableSettingsFingerprint!;
        await _repository.MarkPlaylistWatchTrackUnavailableAsync("unsupported", "due-ledger", "1", null, "due", fingerprint, DateTimeOffset.UtcNow.AddMinutes(-1));
        await _repository.MarkPlaylistWatchTrackUnavailableAsync("unsupported", "due-ledger", "2", null, "later", fingerprint, DateTimeOffset.UtcNow.AddDays(1));
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_tempRoot, "library.db"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO playlist_watch_missing_track(source,source_id,track_source_id,status) VALUES ('unsupported','due-ledger','1','unavailable'),('unsupported','due-ledger','2','unavailable')";
        await command.ExecuteNonQueryAsync();

        await _repository.ClearPlaylistWatchUnavailableStatusesWithDifferentFingerprintAsync("unsupported", "due-ledger", fingerprint);
        // Only a candidate accepted by selection may reopen its missing-download row.
        await _repository.UpsertPlaylistWatchMissingTracksAsync("unsupported", "due-ledger",
            new[] { "1", "2" }.Select(id => new PlaylistWatchMissingTrackUpsert(id, null, null,
                "Track", "Artist", "Album", 180000, null, null, null, null, null, null)).ToList());
        var due = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();
        Assert.Equal("1", Assert.Single(due).TrackSourceId);
        var statuses = await _repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "due-ledger");
        Assert.Equal("pending", statuses.Single(track => track.TrackSourceId == "1").Status);
        Assert.Equal("unavailable", statuses.Single(track => track.TrackSourceId == "2").Status);
    }

    private async Task<(PlaylistWatchlistDto Playlist, PreparedPlaylistSnapshot Snapshot)> ReconciliationFixtureAsync(string id, int count = 1)
    {
        var playlist = (await _repository.AddPlaylistWatchlistAsync("unsupported", id,
            new PlaylistWatchlistMetadataInput("Fixture", null, null, count)))!;
        var candidates = Enumerable.Range(1, count).Select(index => new PlaylistTrackCandidate(index.ToString(), null,
            "Track " + index, "Artist", "Album", null, 180000, false, Array.Empty<string>(), SourcePosition: index)).ToList();
        var prepared = await _provider.GetRequiredService<PlaylistWatchReconciler>()
            .PreparePlaylistSnapshotAsync(playlist, null, CancellationToken.None);
        return (playlist, prepared with { Candidates = candidates, SnapshotId = id + "-v1", Name = "Fixture",
            TrackCount = count, SourceItemsObserved = count, IsComplete = true, IsAuthoritativeEmpty = false,
            IdentityRevision = PlaylistCandidateContract.BuildIdentityRevision("unsupported", candidates), WasExpanded = true });
    }

    private IReadOnlyDictionary<string, object?> LatestSummary()
        => Assert.Single(_engineLogger.Entries.Where(entry => entry.Fields?.ContainsKey("tracks_reconciled") == true).TakeLast(1)).Fields!;

    private static long Counter(IReadOnlyDictionary<string, object?> fields, string name)
        => fields.TryGetValue(name, out var value) ? Convert.ToInt64(value) : 0L;

    [Fact]
    public async Task RunOnce_AccountsForEveryPlaylistDespitePersistedBackoff()
    {
        // Failing source path: deezer (service dependencies intentionally null).
        await _repository.AddPlaylistWatchlistAsync("deezer", "pl-fail", new PlaylistWatchlistMetadataInput("Failing", null, null, null));
        // Successful/no-op source path: unsupported source branch.
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-ok", new PlaylistWatchlistMetadataInput("Noop", null, null, null));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var failKey = "playlist:deezer:pl-fail";

        await InvokeRunOnceAsync(hosted);
        var failuresAfterFirst = GetFailureMap(hosted);
        failuresAfterFirst.TryGetValue(failKey, out var firstFailures);

        await InvokeRunOnceAsync(hosted);
        var failuresAfterSecond = GetFailureMap(hosted);
        failuresAfterSecond.TryGetValue(failKey, out var secondFailures);
        Assert.True(secondFailures >= firstFailures);

        await InvokeRunOnceAsync(hosted);
        var failuresAfterThird = GetFailureMap(hosted);
        failuresAfterThird.TryGetValue(failKey, out var thirdFailures);
        Assert.True(thirdFailures >= secondFailures);
    }

    [Fact]
    public void SystemicAuthBackoffObserver_DoesNotCountAsAnotherIncident()
    {
        var observer = new PlaylistReconciliationResult(
            false,
            "auth observer",
            0,
            0,
            0,
            0,
            0,
            0,
            1,
            null,
            SystemicFailures: 1,
            FailureFingerprint: "spotify_auth_client_token_failed:incident-1",
            FailureIsIncidentOrigin: false);
        var origin = observer with { FailureIsIncidentOrigin = true };

        Assert.False(WatchlistRunCoordinator.ShouldRecordSystemicFailure(observer));
        Assert.True(WatchlistRunCoordinator.ShouldRecordSystemicFailure(origin));
    }

    [Fact]
    public async Task SourceCircuit_CountsOneFingerprintOnce_AndSeparateIncidentsIndependently()
    {
        await InvokeOpenSourceCircuitAsync("spotify", "spotify_auth_client_token_failed:incident-1");
        await InvokeOpenSourceCircuitAsync("spotify", "spotify_auth_client_token_failed:incident-1");

        var first = await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "spotify");
        Assert.NotNull(first);
        Assert.Equal(1, first!.FailureCount);
        Assert.False(first.IsOpen);

        await InvokeOpenSourceCircuitAsync("spotify", "spotify_auth_client_token_failed:incident-2");

        var second = await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "spotify");
        Assert.NotNull(second);
        Assert.Equal(2, second!.FailureCount);
        Assert.True(second.IsOpen);
    }

    [Fact]
    public async Task SourceCircuit_DoesNotDeduplicateUnrelatedRepeatedFailures()
    {
        await InvokeOpenSourceCircuitAsync("spotify", "spotify_rate_limited");
        await InvokeOpenSourceCircuitAsync("spotify", "spotify_rate_limited");

        var state = await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "spotify");
        Assert.NotNull(state);
        Assert.Equal(2, state!.FailureCount);
        Assert.True(state.IsOpen);
    }

    [Fact]
    public async Task SpotifyAuthRecovery_ClearsOnlyAuthFailures_AndQueuesNoReconciliation()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "auth-failed",
            new PlaylistWatchlistMetadataInput("Auth failed", null, null, 10));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "rate-limited",
            new PlaylistWatchlistMetadataInput("Rate limited", null, null, 20));
        var stateService = new WatchlistStateService(_repository);
        await stateService.TransitionPlaylistAsync(
            new WatchlistPlaylistStateTransition(
                "spotify",
                "auth-failed",
                WatchlistPlaylistState.CircuitOpen,
                "Playlist source failed (spotify_auth_client_token_failed); the previous valid snapshot was preserved.",
                10,
                "snapshot-auth",
                DateTimeOffset.UtcNow.AddMinutes(5),
                2,
                TouchLastChecked: false),
            CancellationToken.None);
        await stateService.TransitionPlaylistAsync(
            new WatchlistPlaylistStateTransition(
                "spotify",
                "rate-limited",
                WatchlistPlaylistState.SourceFailure,
                "Playlist source failed (spotify_rate_limited); the previous valid snapshot was preserved.",
                20,
                "snapshot-rate",
                DateTimeOffset.UtcNow.AddMinutes(5),
                1,
                TouchLastChecked: false),
            CancellationToken.None);
        await _repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                "playlist",
                "spotify",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(5),
                Reason: "auth failed",
                Fingerprint: "spotify_auth_client_token_failed:incident-1",
                FailureCount: 2));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeSpotifyAuthRecoveryAsync(
            hosted,
            new SpotifyPathfinderMetadataClient.PathfinderAuthRecovery(
                "incident-1",
                "spotify_auth_client_token_failed"));

        var recovered = await _repository.GetPlaylistWatchStateAsync("spotify", "auth-failed");
        var unrelated = await _repository.GetPlaylistWatchStateAsync("spotify", "rate-limited");
        var circuit = await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "spotify");
        Assert.NotNull(recovered);
        Assert.Equal("pending", recovered!.LastRunStatus);
        Assert.Null(recovered.LastRunMessage);
        Assert.Null(recovered.NextAttemptUtc);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.NotNull(unrelated);
        Assert.Equal("source_failure", unrelated!.LastRunStatus);
        Assert.Contains("spotify_rate_limited", unrelated.LastRunMessage, StringComparison.Ordinal);
        Assert.NotNull(circuit);
        Assert.False(circuit!.IsOpen);
        Assert.Equal(0, circuit.FailureCount);
        // Recovery must not queue a reconciliation request: auth recovery launches no
        // full snapshot cycle. The cleared playlists are picked up by the next
        // authorized cycle instead.
        Assert.Equal(0, await _repository.GetWatchlistReconciliationRequestCountAsync());
    }

    [Fact]
    public async Task SpotifyAuthRecovery_DoesNotCreateWatchlistWorkWhileDisabled()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "auth-failed-disabled",
            new PlaylistWatchlistMetadataInput("Auth failed while disabled", null, null, 10));
        var stateService = new WatchlistStateService(_repository);
        await stateService.TransitionPlaylistAsync(
            new WatchlistPlaylistStateTransition(
                "spotify",
                "auth-failed-disabled",
                WatchlistPlaylistState.SourceFailure,
                "Playlist source failed (spotify_auth_client_token_failed); the previous valid snapshot was preserved.",
                10,
                "snapshot-auth-disabled",
                DateTimeOffset.UtcNow.AddMinutes(5),
                1,
                TouchLastChecked: false),
            CancellationToken.None);
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = false;
        _settingsService.SaveSettings(settings);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeSpotifyAuthRecoveryAsync(
            hosted,
            new SpotifyPathfinderMetadataClient.PathfinderAuthRecovery(
                "incident-disabled",
                "spotify_auth_client_token_failed"));

        var unchanged = await _repository.GetPlaylistWatchStateAsync("spotify", "auth-failed-disabled");
        Assert.NotNull(unchanged);
        Assert.Equal("source_failure", unchanged!.LastRunStatus);
        Assert.Equal(0, await _repository.GetWatchlistReconciliationRequestCountAsync());
    }

    [Fact]
    public async Task RunOnce_DoesNotDeferAdmissionWhenDownloadPipelineIsBusy()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-queue-gate", new PlaylistWatchlistMetadataInput("Queue Gate", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-queue-gate");
        await _queueRepository.EnqueueAsync(
            CreateQueueItem(
                "previous-watch-active",
                "queued",
                "{\"WatchlistOrigin\":\"playlist\",\"WatchlistSource\":\"spotify\",\"WatchlistPlaylistId\":\"playlist-1\",\"WatchlistTrackId\":\"track-1\"}"),
            CancellationToken.None);
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var hosted = new WatchlistRunCoordinator(_provider, logger);

        await InvokeRunOnceAsync(hosted);

        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains(
                "Watchlist download admission deferred while source metadata and target synchronization continue",
                StringComparison.Ordinal));
        var state = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-queue-gate", CancellationToken.None);
        Assert.NotNull(state?.LastCheckedUtc);
    }

    [Fact]
    public async Task DisableWatchlist_CancelsTheActiveCycleImmediately()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = false;
        _settingsService.SaveSettings(settings);
        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        using var activeCycle = new CancellationTokenSource();
        var activeCycleField = typeof(WatchlistRunCoordinator).GetField(
            "_activeCycleCancellation",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(activeCycleField);
        activeCycleField!.SetValue(hosted, activeCycle);

        var disableMethod = typeof(WatchlistRunCoordinator).GetMethod("DisableWatchlistAsync");
        Assert.NotNull(disableMethod);
        var disableTask = Assert.IsAssignableFrom<Task>(disableMethod!.Invoke(hosted, [CancellationToken.None]));
        await disableTask;

        Assert.True(activeCycle.IsCancellationRequested);
        Assert.False(hosted.GetRuntimeHealth().IsRunning);
    }

    [Fact]
    public async Task RunOnce_WhileDisabled_SchedulesTheNextCycleInsteadOfBusyLooping()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = false;
        _settingsService.SaveSettings(settings);
        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);

        await InvokeRunOnceAsync(hosted);
        var firstState = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.NotNull(firstState);
        Assert.Equal("completed", firstState!.CycleStatus);
        Assert.True(
            firstState.NextCycleUtc is { } firstNext && firstNext > DateTimeOffset.UtcNow,
            "A disabled coordinator must schedule a future next cycle so the wait phase sleeps.");

        // Running the next cycle once more must not strand the scheduler without a future
        // next_cycle_utc — that is the condition behind the disabled busy-loop.
        await InvokeRunOnceAsync(hosted);
        var secondState = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.NotNull(secondState);
        Assert.True(secondState!.NextCycleUtc is { } secondNext && secondNext > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task CycleState_PersistsLastCycleChangeCountsAndPreservesThemOnRunningUpdate()
    {
        var completed = DateTimeOffset.UtcNow;
        const string platformsJson = """[{"Source":"spotify","Label":"Spotify","TotalPlaylists":2}]""";
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "completed", completed.AddMinutes(-5), completed, completed.AddHours(6),
            cancellationToken: CancellationToken.None, lastCycleTrackChanges: 7, lastCycleArtworkChanges: 2,
            lastCyclePlatformsJson: platformsJson);
        var state = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Equal(7, state!.LastCycleTrackChanges);
        Assert.Equal(2, state.LastCycleArtworkChanges);
        Assert.Equal(platformsJson, state.LastCyclePlatformsJson);

        // The running-state update at cycle start must not clear the last completed cycle's counts.
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "running", DateTimeOffset.UtcNow, null, null, CancellationToken.None);
        state = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Equal(7, state!.LastCycleTrackChanges);
        Assert.Equal(2, state.LastCycleArtworkChanges);
        Assert.Equal(platformsJson, state.LastCyclePlatformsJson);
    }

    [Fact]
    public async Task RunOnce_FolderlessPlaylist_IsMarkedDisabledAndBackoffCleared()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "disabled-list", new PlaylistWatchlistMetadataInput("Disabled List", null, null, 10));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "disabled-list",
                DestinationFolderId: null,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        var reconciler = _provider.GetRequiredService<PlaylistWatchReconciler>();
        await reconciler.UpdatePlaylistStateAsync(
            "spotify", "disabled-list", 10, null,
            WatchlistPlaylistState.Backoff, "stale failure", DateTimeOffset.UtcNow.AddDays(-60), 3,
            CancellationToken.None);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var state = await _repository.GetPlaylistWatchStateAsync("spotify", "disabled-list", CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal("watchlist_disabled", state!.LastRunStatus);
        Assert.Null(state.NextAttemptUtc);
        Assert.Equal(0, state.ConsecutiveFailures);
    }

    [Fact]
    public async Task RunOnce_FolderlessPlaylist_PreservesMissingRowsButNeverAdmitsThem()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "disabled-preserved", new PlaylistWatchlistMetadataInput("Disabled Preserved", null, null, 10));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "disabled-preserved",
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
            "spotify",
            "disabled-preserved",
            [
                new PlaylistWatchMissingTrackUpsert(
                    "preserved-1", null, SourcePosition: 1, Title: "Preserved One", Artist: "Artist",
                    Album: "Album", DurationMs: 180000, CoverUrl: null, DeezerId: null,
                    MappingStatus: "matched", SnapshotId: "snapshot",
                    CandidateRevision: "candidate", ProviderReadinessRevision: "provider"),
                new PlaylistWatchMissingTrackUpsert(
                    "preserved-2", null, SourcePosition: 2, Title: "Preserved Two", Artist: "Artist",
                    Album: "Album", DurationMs: 180000, CoverUrl: null, DeezerId: null,
                    MappingStatus: "matched", SnapshotId: "snapshot",
                    CandidateRevision: "candidate", ProviderReadinessRevision: "provider")
            ]);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var state = await _repository.GetPlaylistWatchStateAsync("spotify", "disabled-preserved", CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal("watchlist_disabled", state!.LastRunStatus);

        // The rows survive the run untouched (they leave the missing set only via a
        // complete snapshot or a verified library file)...
        Assert.Equal(2, (await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "disabled-preserved")).Count);

        // ...but they are not due work: no admission wake and nothing queued.
        Assert.Equal(0, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Empty(await _queueRepository.GetTasksAsync());
    }

    [Fact]
    public async Task EnqueueMissingArtworkJobs_OnlyForTargetsMissingCurrentRevision()
    {
        // Mirror of the reported Deezer gap: cover stored locally, server id stored,
        // membership synced — but no artwork attempt recorded. The restored producer
        // must enqueue exactly one artwork job for the target missing the current
        // revision, and nothing when that revision is already applied there.
        const string playlistId = "artwork-deezer";
        await _repository.AddPlaylistWatchlistAsync(
            "deezer", playlistId, new PlaylistWatchlistMetadataInput("Artwork Deezer", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
            Source: "deezer",
            SourceId: playlistId,
            DestinationFolderId: _destinationFolderId,
            Service: "plex",
            SyncTargets: ["plex"],
            PreferredEngine: null,
            DownloadEngineOrder: null,
            DownloadVariantMode: null,
            SyncMode: "mirror",
            UpdateArtwork: true,
            ReuseSavedArtwork: false));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(501, "plex", "rating-501", "/music/501.flac", DateTimeOffset.UtcNow, "stereo")
        ]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "deezer", playlistId, new PlaylistWatchTrackVerification("track-501", 501, "verified"));

        var dataRoot = AppDataPaths.GetDataRoot(new StubWebHostEnvironment(_tempRoot));
        var visualDir = Path.Join(dataRoot, "playlist-visuals", "deezer", playlistId);
        Directory.CreateDirectory(visualDir);
        await File.WriteAllBytesAsync(
            Path.Join(visualDir, "cover-testartwork.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4]);
        Assert.True(_playlistVisualService.SetActiveVisual("deezer", playlistId, "cover-testartwork.jpg"));
        var revision = _playlistVisualService.GetTargetArtworkRevision("deezer", playlistId, "plex");
        Assert.False(string.IsNullOrWhiteSpace(revision));

        var playlist = Assert.Single(await _repository.GetPlaylistWatchlistAsync());
        var coordinator = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var method = typeof(WatchlistRunCoordinator).GetMethod(
            "EnqueueMissingArtworkJobsAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        async Task<bool> EnqueueMissingArtworkJobsAsync()
            => await (Task<bool>)method!.Invoke(coordinator, new object[] { _repository, playlist, CancellationToken.None })!;

        // Already applied on the target: nothing enqueued.
        await _repository.SetPlaylistWatchArtworkTargetStateAsync(
            "deezer", playlistId, "plex", revision!, success: true, null);
        Assert.False(await EnqueueMissingArtworkJobsAsync());
        Assert.Empty((await _repository.GetWatchlistSyncJobsAsync("deezer", playlistId))
            .Where(job => job.TrackId.StartsWith("artwork:", StringComparison.OrdinalIgnoreCase)));

        // No applied record (the reported gap): exactly one artwork job, coalesced on repeat.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                         "Data Source=" + Path.Join(_tempRoot, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM playlist_watch_artwork_target_state WHERE source='deezer' AND source_id=@id;";
            command.Parameters.AddWithValue("id", playlistId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        Assert.True(await EnqueueMissingArtworkJobsAsync());
        var artworkJob = Assert.Single((await _repository.GetWatchlistSyncJobsAsync("deezer", playlistId))
            .Where(job => job.TrackId.StartsWith("artwork:", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal($"artwork:{revision}", artworkJob.TrackId);
        Assert.Equal("plex", artworkJob.TargetService);
        Assert.Equal("pending", artworkJob.Status);

        _ = await EnqueueMissingArtworkJobsAsync();
        Assert.Single((await _repository.GetWatchlistSyncJobsAsync("deezer", playlistId))
            .Where(job => job.TrackId.StartsWith("artwork:", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task RunOnce_DoesNotTreatActiveManualDownloadAsPreviousWatchlistWork()
    {
        await _queueRepository.EnqueueAsync(
            CreateQueueItem(
                "manual-active",
                "downloading",
                "{\"title\":\"Manual Track\",\"artist\":\"Artist\"}"),
            CancellationToken.None);
        var logger = new ListLogger<WatchlistRunCoordinator>();
        var hosted = new WatchlistRunCoordinator(_provider, logger);

        await InvokeRunOnceAsync(hosted);

        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains(
                "previous Watchlist run to finish",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunOnce_CleansStaleFailureState_WhenWatchItemIsRemoved()
    {
        await _repository.AddPlaylistWatchlistAsync("deezer", "pl-stale", new PlaylistWatchlistMetadataInput("StaleFailing", null, null, null));
        await ConfigurePlaylistDestinationAsync("deezer", "pl-stale");

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var staleKey = "playlist:deezer:pl-stale";

        await InvokeRunOnceAsync(hosted);
        var failures = GetFailureMap(hosted);
        Assert.True(failures.ContainsKey(staleKey));

        await _repository.RemovePlaylistWatchlistAsync("deezer", "pl-stale");
        await InvokeRunOnceAsync(hosted);

        var failuresAfterCleanup = GetFailureMap(hosted);
        Assert.False(failuresAfterCleanup.ContainsKey(staleKey));
    }

    [Fact]
    public async Task RunOnce_HighVolumePlaylistLoad_ProcessesEveryMonitoredPlaylist()
    {
        var apiController = CreatePlaylistWatchlistController(_provider.GetRequiredService<WatchlistEngine>());

        var total = 220;
        for (var index = 0; index < total; index++)
        {
            var result = await apiController.Add(
                new WatchlistApiController.PlaylistWatchlistRequest(
                    Source: "unsupported",
                    SourceId: $"pl-load-{index:D4}",
                    Name: $"Load Playlist {index:D4}",
                    ImageUrl: null,
                    Description: null,
                    TrackCount: null),
                CancellationToken.None);
            Assert.IsType<OkObjectResult>(result);
            await ConfigurePlaylistDestinationAsync("unsupported", $"pl-load-{index:D4}");
        }

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var processedUnsupported = (await _repository.GetPlaylistWatchlistAsync())
            .Count(playlist => playlist.SourceId.StartsWith("pl-load-", StringComparison.Ordinal)
                               && playlist.LastCheckedUtc.HasValue);
        Assert.Equal(total, processedUnsupported);

        var failures = GetFailureMap(hosted);
        Assert.DoesNotContain(failures.Keys, key => key.StartsWith("playlist:unsupported:pl-load-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunOnce_ZeroQueueActivePlaylist_AdvancesWhenThereIsNoBlocker()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-zero-1", new PlaylistWatchlistMetadataInput("Zero One", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-zero-2", new PlaylistWatchlistMetadataInput("Zero Two", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-zero-1");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-zero-2");

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var firstState = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-zero-2", CancellationToken.None);
        var secondState = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-zero-1", CancellationToken.None);
        Assert.NotNull(firstState?.LastCheckedUtc);
        Assert.NotNull(secondState?.LastCheckedUtc);
    }

    [Fact]
    public async Task RunOnce_SourceCircuitOpen_SkipsPlaylistProcessingForThatSource()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-circuit-1", new PlaylistWatchlistMetadataInput("Circuit One", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-circuit-2", new PlaylistWatchlistMetadataInput("Circuit Two", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-circuit-1");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-circuit-2");

        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist",
                "unsupported",
                "pl-circuit-2",
                DateTimeOffset.UtcNow,
                null),
            CancellationToken.None);
        await _repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                "playlist",
                "unsupported",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(5),
                Reason: "Rate limited",
                Fingerprint: "provider_http_429",
                FailureCount: 3),
            CancellationToken.None);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var stateOne = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-circuit-1", CancellationToken.None);
        var stateTwo = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-circuit-2", CancellationToken.None);
        Assert.NotNull(stateOne);
        Assert.Equal("circuit_open", stateOne!.LastRunStatus);
        Assert.NotNull(stateTwo);
        Assert.Equal("circuit_open", stateTwo!.LastRunStatus);
    }

    [Fact]
    public async Task RunOnce_Restart_DoesNotPreserveActivePlaylistCursor()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-cursor-1", new PlaylistWatchlistMetadataInput("Cursor One", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-cursor-2", new PlaylistWatchlistMetadataInput("Cursor Two", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-cursor-1");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-cursor-2");

        var firstHosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(firstHosted);
        var schedulerBefore = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Null(schedulerBefore?.ActiveSourceId);

        var restartedHosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(restartedHosted);
        var schedulerAfter = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Null(schedulerAfter?.ActiveSourceId);
    }

    [Fact]
    public async Task PlaylistRuntimeReset_WaitsForThePerPlaylistStateGate()
    {
        const string id = "pl-reset-gate";
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", id, new PlaylistWatchlistMetadataInput("Reset Gate", null, null, 2));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            Source: "spotify",
            SourceId: id,
            SnapshotId: "snapshot-before-reset",
            TrackCount: 2,
            BatchNextOffset: null,
            BatchProcessingSnapshotId: null,
            LastCheckedUtc: DateTimeOffset.UtcNow));
        var controller = CreatePlaylistWatchlistController(_provider.GetRequiredService<WatchlistEngine>());

        var gate = await PlaylistWatchStateGate.AcquireAsync("spotify", id, CancellationToken.None);
        Task<Microsoft.AspNetCore.Mvc.IActionResult>? reset = null;
        try
        {
            reset = controller.ResetPlaylistRuntime("spotify", id, CancellationToken.None);
            // Bounded observation window: the gate exposes no ordering signal to await, so
            // the not-completed assertion cannot be made exact without a global test hook
            // that would race parallel tests. The persisted state assertion below is the
            // deterministic proof that the reset shared the writer gate.
            await Task.Delay(500);
            // The reset writes through the same per-playlist gate as run transitions instead
            // of racing them on the same row.
            Assert.False(reset.IsCompleted);
        }
        finally
        {
            gate.Dispose();
        }

        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await reset!.WaitAsync(TimeSpan.FromSeconds(20)));

        var state = await _repository.GetPlaylistWatchStateAsync("spotify", id);
        Assert.Equal("pending", state?.LastRunStatus);
        Assert.Equal("Manual runtime reset.", state?.LastRunMessage);
    }

    [Fact]
    public async Task RunOnce_WritesAndClearsActivePlaylistMarker()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-active-marker", new PlaylistWatchlistMetadataInput("Active Marker", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-active-marker");
        // Audit every scheduler write so the marker's presence can be observed without
        // racing the run: the rows are produced by the real run path, not seeded by hand.
        await ExecuteDatabaseSqlAsync("""
            CREATE TABLE scheduler_audit (active_source TEXT, active_source_id TEXT);
            CREATE TRIGGER audit_scheduler_insert AFTER INSERT ON watchlist_scheduler_state
            BEGIN
                INSERT INTO scheduler_audit VALUES (NEW.active_source, NEW.active_source_id);
            END;
            CREATE TRIGGER audit_scheduler_update AFTER UPDATE ON watchlist_scheduler_state
            BEGIN
                INSERT INTO scheduler_audit VALUES (NEW.active_source, NEW.active_source_id);
            END;
            """);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var audit = await ReadSchedulerAuditAsync();
        var markedIndex = audit.FindIndex(row => row.ActiveSourceId == "pl-active-marker");
        Assert.True(markedIndex >= 0, "The run never wrote itself as the active playlist.");
        Assert.Equal("unsupported", audit[markedIndex].ActiveSource);
        Assert.Contains(audit.Skip(markedIndex + 1), row => row.ActiveSourceId is null);
        Assert.Null((await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None))?.ActiveSourceId);
    }

    [Fact]
    public async Task RunOnce_StartupRecovery_ClearsStaleActiveMarkerFromHardKill()
    {
        // A hard kill leaves the active-item projection behind; nothing is running on
        // restart, so recovery must clear it instead of making the reset guard return 409.
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist", "unsupported", "pl-hard-killed", DateTimeOffset.UtcNow.AddMinutes(-5), null),
            CancellationToken.None);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Null(scheduler?.ActiveSource);
        Assert.Null(scheduler?.ActiveSourceId);
    }

    [Fact]
    public async Task RuntimeReset_ExplicitlyClearsActiveMarkerBeforeCleanup()
    {
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist", "unsupported", "pl-reset-active", DateTimeOffset.UtcNow.AddMinutes(-5), null),
            CancellationToken.None);
        // Only UPDATEs are audited: the bulk cleanup deletes the row, so a null marker row
        // can only come from the explicit clear, not from the cleanup removing the row.
        await ExecuteDatabaseSqlAsync("""
            CREATE TABLE scheduler_audit (active_source TEXT, active_source_id TEXT);
            CREATE TRIGGER audit_scheduler_update AFTER UPDATE ON watchlist_scheduler_state
            BEGIN
                INSERT INTO scheduler_audit VALUES (NEW.active_source, NEW.active_source_id);
            END;
            """);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await hosted.ResetRuntimeAsync(CancellationToken.None);

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Null(scheduler?.ActiveSource);
        Assert.Null(scheduler?.ActiveSourceId);
        var audit = await ReadSchedulerAuditAsync();
        Assert.Contains(audit, row => row.ActiveSource is null && row.ActiveSourceId is null);
    }

    [Fact]
    public async Task ProcessPlaylistWatchItems_CancelledRun_WritesThenClearsActiveMarkerInFinally()
    {
        const string id = "30682744";
        await _repository.AddPlaylistWatchlistAsync(
            "audiomack", id, new PlaylistWatchlistMetadataInput("Cancel Finally", null, null, 1));
        await ConfigurePlaylistDestinationAsync("audiomack", id);
        // No pre-seeded scheduler row: every marker row read below is produced by the run.
        await ExecuteDatabaseSqlAsync("""
            CREATE TABLE scheduler_audit (active_source TEXT, active_source_id TEXT);
            CREATE TRIGGER audit_scheduler_insert AFTER INSERT ON watchlist_scheduler_state
            BEGIN
                INSERT INTO scheduler_audit VALUES (NEW.active_source, NEW.active_source_id);
            END;
            CREATE TRIGGER audit_scheduler_update AFTER UPDATE ON watchlist_scheduler_state
            BEGIN
                INSERT INTO scheduler_audit VALUES (NEW.active_source, NEW.active_source_id);
            END;
            """);
        _snapshotHttp.Response = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"results":{"id":30682744,"type":"playlist","title":"Cancel Finally","tracks":[
                  {"id":101,"title":"One","artist":"Artist","isrc":"USAAA2600001","duration":180,"url_slug":"one","uploader":{"url_slug":"artist"}}
                ]}}
                """)
        };
        // Hold the per-playlist state gate so the run is guaranteed to be alive after it
        // writes the active marker (reconcile blocks on its first state write), then cancel.
        var stateGate = await PlaylistWatchStateGate.AcquireAsync("audiomack", id, CancellationToken.None);
        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var playlist = Assert.Single(await _repository.GetPlaylistWatchlistAsync());
        var buildItems = typeof(WatchlistRunCoordinator)
            .GetMethod("BuildPlaylistWatchItems", BindingFlags.Static | BindingFlags.NonPublic)!;
        var items = buildItems.Invoke(null, new object[] { new List<PlaylistWatchlistDto> { playlist } })!;
        var process = typeof(WatchlistRunCoordinator)
            .GetMethod("ProcessPlaylistWatchItemsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var cancellation = new CancellationTokenSource();
        Task? run = null;
        try
        {
            run = (Task)process.Invoke(hosted, new[] { items, _settingsService.LoadSettings(), _repository, _provider, cancellation.Token })!;
            await WaitUntilAsync(
                async () => (await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None))?.ActiveSourceId == id,
                () => $"The run never wrote itself as the active playlist (run: {(run!.IsFaulted ? run.Exception!.ToString() : run.Status.ToString())}).");
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        finally
        {
            stateGate.Dispose();
        }

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Null(scheduler?.ActiveSource);
        Assert.Null(scheduler?.ActiveSourceId);
        var audit = await ReadSchedulerAuditAsync();
        var markedIndex = audit.FindIndex(row => row.ActiveSourceId == id);
        Assert.True(markedIndex >= 0, "The run never wrote itself as the active playlist.");
        Assert.Contains(audit.Skip(markedIndex + 1), row => row.ActiveSourceId is null);
    }

    [Fact]
    public async Task RunOnce_StalePlaylistFocus_DoesNotOverridePriorityOrder()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchMaxTracksPerPlaylistCheck = 1;
        _settingsService.SaveSettings(settings);

        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-stale-focus-target", new PlaylistWatchlistMetadataInput("Stale Focus Target", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-priority-first", new PlaylistWatchlistMetadataInput("Priority First", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-stale-focus-target");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-priority-first");
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist",
                "unsupported",
                "pl-stale-focus-target",
                DateTimeOffset.UtcNow.AddHours(-2),
                null),
            CancellationToken.None);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var firstState = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-priority-first", CancellationToken.None);
        var staleFocusState = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-stale-focus-target", CancellationToken.None);
        Assert.NotNull(firstState?.LastCheckedUtc);
        Assert.NotNull(staleFocusState?.LastCheckedUtc);
        Assert.True(firstState!.LastCheckedUtc <= staleFocusState!.LastCheckedUtc);
    }

    [Fact]
    public async Task RunOnce_RecentExplicitPlaylistFocus_DoesNotOverridePriorityOrder()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchMaxTracksPerPlaylistCheck = 1;
        _settingsService.SaveSettings(settings);

        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-explicit-focus-target", new PlaylistWatchlistMetadataInput("Explicit Focus Target", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-priority-first", new PlaylistWatchlistMetadataInput("Priority First", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-explicit-focus-target");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-priority-first");
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist",
                "unsupported",
                "pl-explicit-focus-target",
                DateTimeOffset.UtcNow,
                null),
            CancellationToken.None);

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var firstState = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-priority-first", CancellationToken.None);
        var explicitFocusState = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-explicit-focus-target", CancellationToken.None);
        Assert.NotNull(explicitFocusState?.LastCheckedUtc);
        Assert.NotNull(firstState?.LastCheckedUtc);
        Assert.True(firstState!.LastCheckedUtc <= explicitFocusState!.LastCheckedUtc);
    }

    [Fact]
    public async Task GetAll_RejectsBulkSourceRefreshAndKeepsListCacheOnly()
    {
        await _repository.AddPlaylistWatchlistAsync("spotify", "pl-cache-only", new PlaylistWatchlistMetadataInput("Cache Only", null, null, null));

        var apiController = CreatePlaylistWatchlistController(_provider.GetRequiredService<WatchlistEngine>());

        var rejected = await apiController.GetAll(CancellationToken.None, refreshFromSource: true);
        var badRequest = Assert.IsType<BadRequestObjectResult>(rejected);
        Assert.Contains("cache-only", Assert.IsType<string>(badRequest.Value), StringComparison.OrdinalIgnoreCase);

        var cached = await apiController.GetAll(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(cached);
        var items = Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(ok.Value);
        Assert.Single(items);
        Assert.Equal("Cache Only", items[0].Name);
    }

    [Fact]
    public async Task TriggerAll_SchedulesRateLimitedRunWithoutInlinePlaylistRefresh()
    {
        await _repository.AddPlaylistWatchlistAsync("spotify", "pl-trigger-scheduled", new PlaylistWatchlistMetadataInput("Scheduled", null, null, null));

        var apiController = CreatePlaylistWatchlistController(_provider.GetRequiredService<WatchlistEngine>());

        var result = await apiController.TriggerAll(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        var queued = ok.Value?.GetType().GetProperty("queued")?.GetValue(ok.Value);
        var pending = ok.Value?.GetType().GetProperty("pending")?.GetValue(ok.Value);
        var queuedFlag = Assert.IsType<bool>(queued);
        Assert.False(queuedFlag);
        Assert.Equal(1, pending);

        var state = await _repository.GetPlaylistWatchStateAsync("spotify", "pl-trigger-scheduled", CancellationToken.None);
        Assert.Null(state?.LastCheckedUtc);
    }

    [Fact]
    public async Task GetWatchRuntime_ReturnsSchedulerAndCircuitTelemetry()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-runtime-1", new PlaylistWatchlistMetadataInput("Runtime One", null, null, null));
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist",
                "unsupported",
                "pl-runtime-1",
                DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        await _repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                "playlist",
                "unsupported",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(3),
                Reason: "Rate limited",
                Fingerprint: "provider_http_429",
                FailureCount: 2),
            CancellationToken.None);

        var controller = CreatePlaylistWatchlistController(_provider.GetRequiredService<WatchlistEngine>());

        var result = await controller.GetWatchRuntime(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(ok.Value);
        Assert.False(payload.GetProperty("queueStatusAvailable").GetBoolean());
        Assert.Equal(1, payload.GetProperty("playlists").GetArrayLength());
    }

    [Fact]
    public async Task BlockedTrackDetails_ReturnsEveryMonitoredPlaylistInOneBulkResponse()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "blocked-one",
            new PlaylistWatchlistMetadataInput("Blocked One", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "blocked-two",
            new PlaylistWatchlistMetadataInput("Blocked Two", null, null, 1));
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify",
            "blocked-one",
            [new PlaylistWatchIgnoreInsert("track-one", "ISRC00000001")]);
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify",
            "blocked-two",
            [new PlaylistWatchIgnoreInsert("track-two", null)]);

        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var revisionMethod = typeof(WatchlistEngine).GetMethod(
            "BuildProviderReadinessRevisionAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var revision = await (Task<string>)revisionMethod.Invoke(engine, new object[] { "spotify" })!;
        var candidate = new PlaylistTrackCandidate(
            "track-one",
            "ISRC00000001",
            "Blocked Track",
            "Blocked Artist",
            "Blocked Album",
            null,
            180000,
            null,
            Array.Empty<string>());
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "spotify",
            "blocked-one",
            "snapshot-one",
            System.Text.Json.JsonSerializer.Serialize(new[] { candidate }),
            PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision("spotify", [candidate]),
            revision,
            true);

        var controller = CreatePlaylistWatchlistController(engine);
        var result = Assert.IsType<OkObjectResult>(await controller.GetBlockedTrackDetails(CancellationToken.None));
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
        var rows = payload.EnumerateArray().ToDictionary(
            static row => row.GetProperty("SourceId").GetString()!,
            static row => row);

        Assert.Equal(2, rows.Count);
        Assert.Equal("Blocked Track", rows["blocked-one"].GetProperty("Title").GetString());
        Assert.Equal("Blocked Artist", rows["blocked-one"].GetProperty("Artist").GetString());
        Assert.Equal("Blocked Two", rows["blocked-two"].GetProperty("PlaylistName").GetString());
        Assert.Equal("track-two", rows["blocked-two"].GetProperty("Title").GetString());
    }

    [Fact]
    public async Task RunOnce_FullRunRechecksPersistedItemsAfterRestart()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchDelayBetweenPlaylistsSeconds = 3600;
        settings.WatchPollIntervalSeconds = 3600;
        _settingsService.SaveSettings(settings);

        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-persisted-delay", new PlaylistWatchlistMetadataInput("Persisted Delay", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-persisted-delay");

        var firstHosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(firstHosted);

        var state = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-persisted-delay", CancellationToken.None);
        Assert.NotNull(state?.LastCheckedUtc);
        var firstLastCheckedUtc = state!.LastCheckedUtc;

        var restartedHosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(restartedHosted);

        var stateAfterRestart = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-persisted-delay", CancellationToken.None);
        Assert.True(stateAfterRestart?.LastCheckedUtc > firstLastCheckedUtc);
        var restartedFailures = GetFailureMap(restartedHosted);
        Assert.Empty(restartedFailures);
    }

    [Fact]
    public async Task RunOnce_BackoffWarnings_OnlyLogAtThresholdMilestones()
    {
        await _repository.AddPlaylistWatchlistAsync("deezer", "pl-log-threshold", new PlaylistWatchlistMetadataInput("Failing", null, null, null));
        await ConfigurePlaylistDestinationAsync("deezer", "pl-log-threshold");

        var logger = new ListLogger<WatchlistRunCoordinator>();
        var hosted = new WatchlistRunCoordinator(_provider, logger);

        for (var run = 0; run < 6; run++)
        {
            await InvokeRunOnceAsync(hosted);
        }

        var warningCount = logger.Entries.Count(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("Watchlist item failed:", StringComparison.Ordinal));
        var debugCount = logger.Entries.Count(entry =>
            entry.Level == LogLevel.Debug
            && entry.Message.Contains("still failing under backoff threshold", StringComparison.Ordinal));

        // Canonical monitor flow should keep warning noise low.
        Assert.InRange(warningCount, 1, 4);
        Assert.InRange(debugCount, 1, 3);
    }

    [Fact]
    public async Task RunOnce_IgnoresPlaylistUntilExplicitDestinationIsAssigned()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "unsupported",
            "pl-no-destination",
            new PlaylistWatchlistMetadataInput("No Destination", null, null, null));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var ignored = await _repository.GetPlaylistWatchStateAsync(
            "unsupported",
            "pl-no-destination",
            CancellationToken.None);
        Assert.Null(ignored?.LastCheckedUtc);

        await ConfigurePlaylistDestinationAsync("unsupported", "pl-no-destination");
        await InvokeRunOnceAsync(hosted);

        var eligible = await _repository.GetPlaylistWatchStateAsync(
            "unsupported",
            "pl-no-destination",
            CancellationToken.None);
        Assert.NotNull(eligible?.LastCheckedUtc);
    }

    [Fact]
    public async Task RecoverCoordinatorState_AppliesOneShotSmoothSyncRecoveryAndForcesSourceRefresh()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "unsupported",
            "pl-smooth-recovery",
            new PlaylistWatchlistMetadataInput("Smooth Recovery", null, null, null));
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                "unsupported",
                "pl-smooth-recovery",
                null,
                1,
                null,
                null,
                DateTimeOffset.UtcNow.AddHours(-1),
                "backoff",
                "Recovered stale Watchlist work after its persisted deadline expired.",
                DateTimeOffset.UtcNow.AddHours(-2),
                3,
                "stale_recovered",
                1,
                1,
                DateTimeOffset.UtcNow.AddHours(-1),
                null));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRecoverCoordinatorStateAsync(hosted);

        var state = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-smooth-recovery");
        Assert.Equal("pending", state!.LastRunStatus);
        Assert.Equal("pending", state.CurrentPhase);
        Assert.Equal(0, state.ConsecutiveFailures);
        await InvokeRecoverCoordinatorStateAsync(hosted);
    }

    [Fact]
    public void WatchlistCycle_UsesBoundedDrainAndAttemptDeadlineWithoutPerPlaylistTargetSlices()
    {
        var hostedSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        var syncSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistPostDownloadSyncService.cs"));

        Assert.DoesNotContain("SteadyCycleBudget", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("RecoveryCycleBudget", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("PlaylistStartReserve", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("RemainingCycleBudget", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("RunInterleavedPlaylistSliceAsync", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolvePreSweepDrainBudget", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("WatchSmoothSyncEnabled", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SliceMembershipMaxJobs", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResidualTargetSyncMaxJobs", syncSource, StringComparison.Ordinal);
        // Target sync is drained only by the independent worker (bounded by the job-count
        // budget API, never a wall-clock budget); the coordinator never drains it.
        Assert.DoesNotContain("MaxDrainJobsPerCycle", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ProcessTargetSyncWorkAsync", hostedSource, StringComparison.Ordinal);
        Assert.Contains("TargetSyncAttemptDeadline", syncSource, StringComparison.Ordinal);
        Assert.Contains("RunBoundedAttemptAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("CancelAfter(deadline)", syncSource, StringComparison.Ordinal);
        Assert.Contains("PersistPlaylistProgressAsync", hostedSource, StringComparison.Ordinal);
        Assert.Contains("WaitForFullRunDeadlineAsync", hostedSource, StringComparison.Ordinal);
        Assert.Contains("UpdateWatchlistCycleStateAsync", hostedSource, StringComparison.Ordinal);
        // Startup recovery never invents sync work by scanning for incomplete memberships.
        Assert.DoesNotContain("EnqueueMembershipCatchUpForIncompletePlaylistsAsync", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPlaylistMembershipCatchUp", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectDuePlaylistItems", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("HasDueIdentityRetryPlaylistAsync", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlaylistsDueForIdentityRetryAsync", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("identityRetryOnly", hostedSource, StringComparison.Ordinal);
        var loopStart = hostedSource.IndexOf("foreach (var activeItem in playlistItems)", StringComparison.Ordinal);
        var loopEnd = hostedSource.IndexOf("private static async Task PersistPlaylistProgressAsync(", loopStart, StringComparison.Ordinal);
        var loopBody = hostedSource[loopStart..loopEnd];
        Assert.Contains("PersistPlaylistProgressAsync(repository, activeItem, pipelineToken)", loopBody, StringComparison.Ordinal);
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)", hostedSource, StringComparison.Ordinal);
        Assert.Contains("TryProcessItemAsync(", loopBody, StringComparison.Ordinal);
        Assert.Contains("GetWatchlistReconciliationRequestCountAsync", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IsSnapshotExpandedAsync", hostedSource, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryLinkingRunsOutsideTheDownloadAdmissionGate()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        var start = source.IndexOf(
            "private async Task<PlaylistRunResult> RunWatchCycleCoreAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private void ThrowIfWatchlistStopped(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var body = source[start..end];
        var link = body.IndexOf("ReconcilePlaylistWatchMissingTracksWithLibraryAsync(", StringComparison.Ordinal);
        var gate = body.IndexOf("if (queueAdmissionAllowed)", StringComparison.Ordinal);
        Assert.True(link >= 0 && gate > link);
        Assert.DoesNotContain("ReconcilePlaylistWatchMissingTracksWithLibraryAsync(", body[gate..], StringComparison.Ordinal);
        Assert.Contains("AdmitMissingTracksOnceAsync(", body[gate..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunOnce_WhileDownloadAdmissionClosed_LinksLibraryTrackAndSyncsMembership()
    {
        var (localTrackId, filePath) = await SeedPausedAdmissionLibraryTrackAsync();
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "paused-list", new PlaylistWatchlistMetadataInput("Paused", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
            Source: "spotify",
            SourceId: "paused-list",
            DestinationFolderId: _destinationFolderId,
            Service: "plex",
            SyncTargets: ["plex"],
            PreferredEngine: null,
            DownloadEngineOrder: null,
            DownloadVariantMode: null,
            SyncMode: "append",
            UpdateArtwork: false,
            ReuseSavedArtwork: false));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "paused-list",
            [new PlaylistWatchMissingTrackUpsert(
                "track-paused",
                "ISRCPAUSED01",
                SourcePosition: 1,
                Title: "Paused Song",
                Artist: "Artist One",
                Album: "Album One",
                DurationMs: 180000,
                CoverUrl: null,
                DeezerId: "dz-paused-1",
                MappingStatus: "matched",
                SnapshotId: null,
                CandidateRevision: null,
                ProviderReadinessRevision: null)]);
        // The recording already has a stored Plex identity, and an earlier partial sync left an
        // applied snapshot behind. Once the cycle links the track, trigger 1 of that same run
        // records the sync request and the worker syncs it — all without download admission.
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(localTrackId, "plex", "rating-paused", filePath, DateTimeOffset.UtcNow.AddSeconds(-121), "stereo")
        ]);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_tempRoot, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO playlist_watch_target_sync_state
    (source, source_id, target_service, applied_snapshot_id, status, last_error, applied_kind, applied_membership_hash, applied_source_playlist_id)
VALUES ('spotify', 'paused-list', 'plex', 'snap-paused', 'applied', NULL, 'partial', NULL, NULL);";
            await command.ExecuteNonQueryAsync();
        }

        var settings = _settingsService.LoadSettings();
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);

        await UpsertPausedCandidateCacheAsync();

        var readiness = new WatchlistPublicApiReadinessService(
            _settingsService, null!, null!, null!, null!, null!, null!,
            logger: NullLogger<WatchlistPublicApiReadinessService>.Instance,
            loginStorage: null,
            soulseek: null);
        var closedAdmission = new WatchlistQueueAdmissionService(
            readiness, NullLogger<WatchlistQueueAdmissionService>.Instance);
        Assert.False((await closedAdmission.EvaluateQueueGateAsync(CancellationToken.None)).Allowed);

        var auth = new PlatformAuthService(
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlatformAuthService>.Instance,
            Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(_tempRoot)));
        await auth.SaveAsync(new PlatformAuthState
        {
            Plex = new PlexAuth { Url = "http://plex.test", Token = "token", MachineIdentifier = "machine" }
        });
        var recordingTarget = new PausedRecordingLibraryTarget("plex");
        var workerLogger = new ListLogger<WatchlistPostDownloadSyncService>();
        var syncLogger = new ListLogger<PlaylistSyncService>();
        var coordinatorLogger = new ListLogger<WatchlistRunCoordinator>();
        EnableRealQueueAdmissionFixture(services =>
        {
            services.AddSingleton<WatchlistQueueAdmissionService>(closedAdmission);
            services.AddSingleton<PlaylistSyncService>(sp => new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
            {
                LibraryRepository = _repository,
                LocalIdentityResolver = new PassthroughLocalTrackAmbiguityResolver(),
                SpotifyMetadataService = null!,
                PlexApiClient = new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(new PausedPlexHandler())),
                JellyfinApiClient = null!,
                NavidromeApiClient = null!,
                PlaylistSyncEngine = new PlaylistSyncEngine(
                    new PlaylistSyncTargetRegistry([recordingTarget]),
                    (service, binding, ct) => _repository.GetPlaylistSyncTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, ct),
                    (service, binding, playlistId, ct) => _repository.UpdatePlaylistWatchTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, playlistId, ct),
                    (service, playlistId, ct) => Task.FromResult<int?>(null)),
                AuthService = auth,
                PlaylistVisualService = _playlistVisualService,
                MediaServerRefreshService = null!,
                SharedIdentityResolver = new SharedIdentityResolver(_repository),
                Logger = syncLogger
            }));
            services.AddSingleton<WatchlistPostDownloadSyncService>(sp => new WatchlistPostDownloadSyncService(
                sp, _settingsService, new WatchlistRunSignal(), workerLogger));
        });

        var hosted = new WatchlistRunCoordinator(_provider, coordinatorLogger);

        // Cycle 1 links the already-present library file even though download admission is closed.
        // After reconciliation the run records its trigger-1 sync request durably (the track is
        // linked and a stored Plex id exists, with only a partial applied snapshot behind it),
        // but no remote sync runs on the coordinator loop and no download may be queued.
        await InvokeRunOnceAsync(hosted);

        var linked = Assert.Single(
            await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "paused-list"),
            item => item.TrackSourceId == "track-paused");
        Assert.Equal(localTrackId, linked.LocalTrackId);
        Assert.Equal("identity_verified", linked.IdentityStatus);
        var recordedJob = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "paused-list"));
        Assert.Equal("pending", recordedJob.Status);
        Assert.Equal(0, recordingTarget.CreateCount);
        Assert.Empty(await _queueRepository.GetTasksAsync());
        Assert.False((await closedAdmission.EvaluateQueueGateAsync(CancellationToken.None)).Allowed);

        // The independent worker drains the recorded request and completes a real successful
        // membership — still with admission closed throughout.
        var worker = _provider.GetRequiredService<WatchlistPostDownloadSyncService>();
        Assert.Equal(1, await worker.ProcessTargetSyncWorkAsync(
            TargetSyncBudget.DrainAll(WatchlistSyncJobKind.All), CancellationToken.None));

        // Cycle 2 records nothing new (the snapshot is now fully applied) and a further drain
        // creates no duplicate target playlist.
        await InvokeRunOnceAsync(hosted);
        Assert.Equal(0, await worker.ProcessTargetSyncWorkAsync(
            TargetSyncBudget.DrainAll(WatchlistSyncJobKind.All), CancellationToken.None));

        var jobsAfterCycle2 = await _repository.GetWatchlistSyncJobsAsync("spotify", "paused-list");
        Assert.True(recordingTarget.CreateCount == 1,
            $"CreateCount={recordingTarget.CreateCount}; Jobs={System.Text.Json.JsonSerializer.Serialize(jobsAfterCycle2)}; " +
            $"WorkerLogs={string.Join(" || ", workerLogger.Entries.Select(entry => entry.Message))}; " +
            $"SyncLogs={string.Join(" || ", syncLogger.Entries.Select(entry => entry.Message))}; " +
            $"CoordinatorLogs={string.Join(" || ", coordinatorLogger.Entries.Select(entry => entry.Message))}");
        Assert.Equal(["rating-paused"], recordingTarget.CreatedItemIds);
        Assert.Equal("created-plex", await _repository.GetPlaylistSyncTargetPlaylistIdAsync("spotify", "paused-list", "plex"));
        var synced = Assert.Single(
            await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "paused-list"),
            item => item.TrackSourceId == "track-paused");
        Assert.Equal(localTrackId, synced.LocalTrackId);
        Assert.Equal("playlist_synced", synced.SyncStatus);
        var summary = Assert.Single(await _repository.GetPlaylistWatchlistAsync());
        Assert.Equal(1, summary.SyncedTrackCount);
        Assert.Equal(0, summary.IncompleteTrackCount);
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "paused-list"));
        Assert.Empty(await _queueRepository.GetTasksAsync());
        Assert.False(string.IsNullOrWhiteSpace(hosted.GetRuntimeHealth().LastAdmissionBlockReason));
    }

    private async Task UpsertPausedCandidateCacheAsync()
    {
        var candidates = new[]
        {
            new PlaylistTrackCandidate(
                "track-paused", "ISRCPAUSED01", "Paused Song", "Artist One", "Album One", null, 180000, false, Array.Empty<string>(), SourcePosition: 1)
        };
        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var revision = await (Task<string>)typeof(WatchlistEngine)
            .GetMethod("BuildProviderReadinessRevisionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(engine, new object[] { "spotify" })!;
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "spotify",
            "paused-list",
            "snap-paused",
            System.Text.Json.JsonSerializer.Serialize(candidates),
            PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision("spotify", candidates),
            revision,
            isComplete: true,
            cancellationToken: CancellationToken.None,
            sourceItemsObserved: candidates.Length);
    }

    private async Task<(long TrackId, string FilePath)> SeedPausedAdmissionLibraryTrackAsync()
    {
        var folder = Assert.Single(await _repository.GetFoldersAsync(), item => item.Id == _destinationFolderId);
        var filePath = Path.Join(folder.RootPath, "Artist One", "Album One", "01 - Paused Song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "audio placeholder");
        var track = new LocalTrackScanDto(
            ArtistName: "Artist One",
            AlbumTitle: "Album One",
            Title: "Paused Song",
            FilePath: filePath,
            TagTitle: "Paused Song",
            TagArtist: "Artist One",
            TagAlbum: "Album One",
            TagAlbumArtist: "Artist One",
            TagVersion: null,
            TagLabel: "Label One",
            TagCatalogNumber: "CAT-001",
            TagBpm: 120,
            TagKey: "C#m",
            TagTrackTotal: 1,
            TagDurationMs: 180000,
            TagYear: 2025,
            TagTrackNo: 1,
            TagDisc: 1,
            TagGenre: "Soundtrack",
            TagIsrc: "ISRCPAUSED01",
            TagReleaseDate: "2025-01-01",
            TagPublishDate: "2025-01-01",
            TagUrl: null,
            TagReleaseId: null,
            TagTrackId: null,
            TagMetaTaggedDate: null,
            LyricsUnsynced: null,
            LyricsSynced: null,
            TagGenres: ["Soundtrack"],
            TagStyles: Array.Empty<string>(),
            TagMoods: Array.Empty<string>(),
            TagRemixers: Array.Empty<string>(),
            TagOtherTags: Array.Empty<LocalTrackOtherTag>(),
            TrackNo: 1,
            Disc: 1,
            DurationMs: 180000,
            LyricsStatus: null,
            LyricsType: null,
            Codec: "flac",
            BitrateKbps: 1000,
            SampleRateHz: 48000,
            BitsPerSample: 24,
            Channels: 2,
            QualityRank: 4,
            AudioVariant: "stereo",
            DeezerTrackId: "dz-paused-1",
            Isrc: "ISRCPAUSED01",
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: "sp-paused-1",
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: "am-paused-1",
            AppleAlbumId: null,
            AppleArtistId: null,
            Source: "spotify",
            SourceId: "sp-paused-1");
        await _repository.IngestLocalScanAsync(
            await _repository.GetFoldersAsync(),
            [new LocalArtistScanDto("Artist One", "/covers/artist-one.jpg")],
            [new LocalAlbumScanDto(
                ArtistName: "Artist One",
                Title: "Album One",
                PreferredCoverPath: "/covers/album-one.jpg",
                LocalFolders: [folder.DisplayName],
                HasAnimatedArtwork: false)],
            [track],
            pruneMissingArtists: true);
        var trackId = await _repository.GetTrackIdForFilePathAsync(filePath);
        Assert.NotNull(trackId);
        return (trackId!.Value, filePath);
    }

    private sealed class PausedRecordingLibraryTarget(string targetId) : IPlaylistSyncTarget
    {
        private readonly Dictionary<string, List<string>> _items = new(StringComparer.Ordinal);

        public string TargetId { get; } = targetId;
        public PlaylistTargetKind TargetKind => PlaylistTargetKind.Library;
        public int CreateCount { get; private set; }
        public IReadOnlyList<string> CreatedItemIds { get; private set; } = [];

        public Task<bool> IsConnectedAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<TargetPlaylistLookup<string>> FindPlaylistAsync(string? playlistId, string name, CancellationToken cancellationToken)
            => Task.FromResult(string.IsNullOrWhiteSpace(playlistId) || !_items.ContainsKey(playlistId)
                ? TargetPlaylistLookup<string>.Missing()
                : TargetPlaylistLookup<string>.Found(playlistId));

        public Task<string?> CreatePlaylistAsync(string name, string? description, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<string?> CreateMissingPlaylistAsync(string name, string? description, IReadOnlyList<string> orderedItemIds, CancellationToken cancellationToken)
        {
            if (orderedItemIds.Count == 0)
            {
                return Task.FromResult<string?>(null);
            }

            CreateCount++;
            CreatedItemIds = orderedItemIds.ToList();
            _items["created-plex"] = orderedItemIds.ToList();
            return Task.FromResult<string?>("created-plex");
        }

        public Task<TargetPlaylistItemsRead> ReadItemIdsAsync(string playlistId, CancellationToken cancellationToken)
            => Task.FromResult(TargetPlaylistItemsRead.Ok(_items.TryGetValue(playlistId, out var items) ? items : []));

        public Task<PlaylistMembershipWriteResult> WriteMembershipAsync(PlaylistMembershipWrite write, CancellationToken cancellationToken)
        {
            _items[write.PlaylistId] = write.OrderedItemIds.ToList();
            return Task.FromResult(PlaylistMembershipWriteResult.Ok(write.OrderedItemIds.Count, 0));
        }
    }

    private sealed class PausedPlexHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<MediaContainer size=\"1\"><Track ratingKey=\"rating-paused\" /></MediaContainer>")
            });
    }

    [Fact]
    public async Task StartupRecovery_KeepsRequestedJobsWhoseMembershipsAreStillMissing()
    {
        const string playlistId = "recovery-cycle-list";
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", playlistId, new PlaylistWatchlistMetadataInput("Recovery", null, null, 3));
        await _repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
            Source: "spotify",
            SourceId: playlistId,
            DestinationFolderId: _destinationFolderId,
            Service: "plex",
            SyncTargets: ["plex"],
            PreferredEngine: null,
            DownloadEngineOrder: null,
            DownloadVariantMode: null,
            SyncMode: "mirror",
            UpdateArtwork: false,
            ReuseSavedArtwork: false));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            playlistId,
            Enumerable.Range(1, 3)
                .Select(index => new PlaylistWatchTrackInsert($"track-{index}", $"ISRCRECOVER{index:0000}"))
                .ToArray());
        for (var index = 1; index <= 3; index++)
        {
            var localId = 200 + index;
            await _repository.UpdatePlaylistWatchTrackVerificationAsync(
                "spotify", playlistId, new PlaylistWatchTrackVerification($"track-{index}", localId, "verified"));
            await _repository.UpsertMediaServerTrackMetadataAsync([
                new MediaServerTrackMetadataUpsertDto(localId, "plex", $"plex-{localId}", null, DateTimeOffset.UtcNow)
            ]);
        }

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            playlistId,
            "plex",
            "plex-playlist",
            Enumerable.Range(1, 3)
                .Select(index => new PlaylistWatchTargetMembershipWrite(
                    $"track-{index}",
                    200 + index,
                    $"plex-{200 + index}",
                    index == 1 ? "playlist_synced" : "waiting_for_target"))
                .ToArray());
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", playlistId, "snapshot-applied");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "seed-worker"));
        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed, "seed-worker", WatchlistAppliedKind.Partial, null, null));

        Assert.Single(await _repository.RequestWatchlistTargetSyncAsync("spotify", playlistId, "snapshot-applied"));
        Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", playlistId));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        var recovery = typeof(WatchlistRunCoordinator).GetMethod(
            "RecoverCoordinatorStateAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(recovery);
        await (Task)recovery!.Invoke(hosted, [CancellationToken.None])!;

        var afterRecovery = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", playlistId));
        Assert.Equal("pending", afterRecovery.Status);
        Assert.StartsWith("snapshot-applied", afterRecovery.SnapshotId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunOnce_PersistsLastProgressAfterEachPlaylist()
    {
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-progress-1", new PlaylistWatchlistMetadataInput("Progress One", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-progress-2", new PlaylistWatchlistMetadataInput("Progress Two", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-progress-1");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-progress-2");

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);
        var afterFlagOff = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.NotNull(afterFlagOff?.LastProgressUtc);

        await InvokeRunOnceAsync(hosted);
        var afterFlagOn = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.NotNull(afterFlagOn?.LastProgressUtc);
        Assert.True(afterFlagOn!.LastProgressUtc >= afterFlagOff!.LastProgressUtc);
    }

    [Fact]
    public async Task RunOnce_SnapshotsDuePlaylistsAndDrainsTargetJobs()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchPollIntervalSeconds = 3600;
        _settingsService.SaveSettings(settings);

        for (var index = 1; index <= 3; index++)
        {
            var sourceId = $"pl-slice-{index}";
            await _repository.AddPlaylistWatchlistAsync(
                "unsupported",
                sourceId,
                new PlaylistWatchlistMetadataInput($"Slice {index}", null, null, null));
            await ConfigurePlaylistDestinationAsync("unsupported", sourceId);
            await _repository.UpsertPlaylistWatchPreferenceAsync(
                new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                    Source: "unsupported",
                    SourceId: sourceId,
                    DestinationFolderId: _destinationFolderId,
                    Service: "plex",
                    SyncTargets: ["plex", "jellyfin", "navidrome"],
                    PreferredEngine: null,
                    DownloadEngineOrder: null,
                    DownloadVariantMode: null,
                    SyncMode: "mirror",
                    UpdateArtwork: true,
                    ReuseSavedArtwork: false));
            var jobs = await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
                "unsupported",
                sourceId,
                $"snapshot-{index}");
            Assert.Equal(3, jobs.Count);
        }

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.NotNull(scheduler?.LastProgressUtc);
        var checkedPlaylists = 0;
        for (var index = 1; index <= 3; index++)
        {
            var state = await _repository.GetPlaylistWatchStateAsync("unsupported", $"pl-slice-{index}", CancellationToken.None);
            if (state?.LastCheckedUtc != null)
            {
                checkedPlaylists++;
            }
        }

        Assert.Equal(3, checkedPlaylists);
        var remainingJobs = await _repository.GetWatchlistSyncJobStatusCountsAsync();
        Assert.True(remainingJobs.Due + remainingJobs.Processing + remainingJobs.RetryWaiting >= 1);
    }

    [Fact]
    public async Task RunOnce_ProcessesEveryPlaylistEvenWhenOneWasRecentlyChecked()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchPollIntervalSeconds = 3600;
        settings.WatchDelayBetweenPlaylistsSeconds = 1;
        _settingsService.SaveSettings(settings);

        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-head", new PlaylistWatchlistMetadataInput("Head", null, null, null));
        await _repository.AddPlaylistWatchlistAsync("unsupported", "pl-tail", new PlaylistWatchlistMetadataInput("Tail", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-head");
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-tail");
        var headChecked = DateTimeOffset.UtcNow;
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                "unsupported",
                "pl-head",
                null,
                1,
                null,
                null,
                headChecked,
                "unchanged",
                null,
                null,
                0,
                "unchanged",
                0,
                1,
                headChecked,
                headChecked.AddMinutes(45)));
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                "unsupported",
                "pl-tail",
                null,
                1,
                null,
                null,
                DateTimeOffset.UtcNow.AddHours(-2),
                "pending",
                null,
                null,
                0,
                "pending",
                0,
                1,
                DateTimeOffset.UtcNow.AddHours(-2),
                null));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var headAfter = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-head", CancellationToken.None);
        var tailAfter = await _repository.GetPlaylistWatchStateAsync("unsupported", "pl-tail", CancellationToken.None);
        Assert.NotNull(headAfter?.LastCheckedUtc);
        Assert.True(headAfter!.LastCheckedUtc > headChecked);
        Assert.NotNull(tailAfter?.LastCheckedUtc);
        Assert.True(tailAfter!.LastCheckedUtc > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task RunOnce_ChecksNeverCheckedAndPreviouslyVisitedPlaylists()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchPollIntervalSeconds = 3600;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        _settingsService.SaveSettings(settings);

        await _repository.AddPlaylistWatchlistAsync(
            "unsupported",
            "pl-never-checked",
            new PlaylistWatchlistMetadataInput("Never Checked", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-never-checked");

        await _repository.AddPlaylistWatchlistAsync(
            "unsupported",
            "pl-catch-up",
            new PlaylistWatchlistMetadataInput("Catch Up", null, null, null));
        await ConfigurePlaylistDestinationAsync("unsupported", "pl-catch-up");
        var catchUpChecked = DateTimeOffset.UtcNow.AddMinutes(-5);
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                "unsupported",
                "pl-catch-up",
                null,
                1,
                null,
                null,
                catchUpChecked,
                "waiting_for_target_sync",
                "Waiting for selected target servers.",
                null,
                0,
                "waiting_for_target_sync",
                0,
                1,
                catchUpChecked,
                catchUpChecked.AddMinutes(45)));

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        await InvokeRunOnceAsync(hosted);

        var neverCheckedAfter = await _repository.GetPlaylistWatchStateAsync(
            "unsupported",
            "pl-never-checked",
            CancellationToken.None);
        Assert.NotNull(neverCheckedAfter?.LastCheckedUtc);
        Assert.False(string.IsNullOrWhiteSpace(neverCheckedAfter!.LastRunStatus));
        Assert.NotNull(neverCheckedAfter.LastCheckedUtc);
    }

    [Fact]
    public async Task SchedulerState_PersistsCompletionAnchoredDeadline()
    {
        var completedUtc = DateTimeOffset.UtcNow;
        var nextCycleUtc = completedUtc.AddHours(1);
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist",
            "completed",
            completedUtc.AddMinutes(-5),
            completedUtc,
            nextCycleUtc);

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync("playlist");
        Assert.NotNull(scheduler);
        Assert.Equal("completed", scheduler!.CycleStatus);
        Assert.Equal(completedUtc, scheduler.CycleCompletedUtc);
        Assert.Equal(nextCycleUtc, scheduler.NextCycleUtc);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("paused")]
    [InlineData("retrying")]
    public void BatchGate_LiveWatchlistClaimBlocksAnotherRun(string status)
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var queueItem = CreateQueueItem("watch-owned", status, "{}", startedUtc.AddSeconds(1), startedUtc.AddMinutes(1));
        var claims = new[] { CreateClaim(queueItem.QueueUuid, "pending", startedUtc.AddSeconds(1)) };

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            claims, [queueItem], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.True(gate.HasUnsettledDownloads);
        Assert.Null(gate.LastBatchCompletedUtc);
        Assert.Null(gate.NextRunUtc);
    }

    [Fact]
    public void BatchGate_RetryWaitingQueueRowBlocksEvenWhenClaimIsTerminal()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var queueItem = CreateQueueItem("watch-terminal-claim", "retry_waiting", "{}", startedUtc.AddSeconds(1), DateTimeOffset.UtcNow);

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [CreateClaim(queueItem.QueueUuid, "completed", startedUtc.AddSeconds(1))],
            [queueItem], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.True(gate.HasUnsettledDownloads);
        Assert.Equal(1, gate.UnsettledDownloadCount);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("running")]
    public void BatchGate_CompletedDownloadInStagingBlocksUntilDestinationMove(string stagingStatus)
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var queueItem = CreateQueueItem("watch-staging", "completed", "{}", startedUtc.AddSeconds(1), DateTimeOffset.UtcNow)
            with { FinalizationStatus = stagingStatus };

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [CreateClaim(queueItem.QueueUuid, "pending", startedUtc.AddSeconds(1))],
            [queueItem], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.True(gate.HasUnsettledDownloads);
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("verified")]
    public void BatchGate_DestinationMoveSettlesEvenWithEnrichmentDisabled(string moveStatus)
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var queueItem = CreateQueueItem("watch-moved", "completed", "{}", startedUtc.AddSeconds(1), DateTimeOffset.UtcNow)
            with { FinalizationStatus = moveStatus, EnrichmentStatus = "not_required" };

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [CreateClaim(queueItem.QueueUuid, "pending", startedUtc.AddSeconds(1))],
            [queueItem], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.False(gate.HasUnsettledDownloads);
        Assert.Equal(0, gate.UnsettledDownloadCount);
    }

    [Fact]
    public void BatchGate_TerminalFailureWithoutScheduledRetryIsParked()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var queueItem = CreateQueueItem("watch-failed", "failed", "{}", startedUtc.AddSeconds(1), DateTimeOffset.UtcNow);

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [CreateClaim(queueItem.QueueUuid, "pending", startedUtc.AddSeconds(1))],
            [queueItem], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.False(gate.HasUnsettledDownloads);
    }

    [Fact]
    public void BatchGate_PausedWatchlistDownloadsAreCountedSeparatelyFromActiveWork()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var paused = CreateQueueItem("watch-paused", "paused", "{}", startedUtc.AddSeconds(1), startedUtc.AddMinutes(1));
        var running = CreateQueueItem("watch-running", "running", "{}", startedUtc.AddSeconds(2), startedUtc.AddMinutes(1));
        var manualPaused = CreateQueueItem("manual-paused", "paused", "{}", startedUtc.AddSeconds(3), startedUtc.AddMinutes(1));
        var claims = new[]
        {
            CreateClaim(paused.QueueUuid, "pending", startedUtc.AddSeconds(1)),
            CreateClaim(running.QueueUuid, "pending", startedUtc.AddSeconds(2))
        };

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            claims, [paused, running, manualPaused], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.True(gate.HasUnsettledDownloads);
        Assert.Equal(2, gate.UnsettledDownloadCount);
        Assert.Equal(1, gate.PausedWatchlistDownloadCount);
        Assert.Equal(1, gate.NonPausedUnsettledDownloadCount);
    }

    [Fact]
    public void BatchGate_PausedOnlyWatchlistDownloadDoesNotBlockSnapshotProgress()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var paused = CreateQueueItem("watch-paused-only", "paused", "{}", startedUtc.AddSeconds(1), startedUtc.AddMinutes(1));

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [CreateClaim(paused.QueueUuid, "pending", startedUtc.AddSeconds(1))],
            [paused], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.True(gate.HasUnsettledDownloads);
        Assert.Equal(1, gate.PausedWatchlistDownloadCount);
        Assert.Equal(0, gate.NonPausedUnsettledDownloadCount);
    }

    [Fact]
    public void AdmissionExclusion_RemovesRowsWithPendingClaimsOnly()
    {
        var now = DateTimeOffset.UtcNow;
        PlaylistWatchMissingTrackDto Row(string trackId)
            => new(0, "spotify", "playlist-a", trackId, null, 1, trackId, "Artist", "Album", 180000, null, null, "matched", "missing", null, null, null, null, now);
        var rows = new[] { Row("track-pending"), Row("track-free") };
        var pendingClaims = new[]
        {
            new PlaylistWatchDownloadClaimDto("spotify", "playlist-a", "track-pending", "q-1", 7, "pending", now)
        };

        var remaining = WatchlistEngine.ExcludeRowsWithPendingClaims(rows, pendingClaims);

        var remainingRow = Assert.Single(remaining);
        Assert.Equal("track-free", remainingRow.TrackSourceId);
    }

    [Fact]
    public async Task UnsettledGate_DetectsPausedWatchlistClaimOnly()
    {
        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var paused = CreateQueueItem("guard-paused", "paused", "{}", DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        await _queueRepository.EnqueueAsync(paused);

        // A paused manual download (no watchlist claim) never closes the watchlist gate.
        Assert.False(await engine.HasUnsettledWatchlistBatchAsync(CancellationToken.None));

        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "playlist", "track-paused", [paused.QueueUuid], 1);
        Assert.True(await engine.HasUnsettledWatchlistBatchAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StartupRecovery_RemovedGenericFailedQueueRowReturnsToMissingButActiveFinalizationClaimSurvives()
    {
        PlaylistWatchMissingTrackUpsert Missing(string trackId, int position)
            => new(
                trackId,
                Isrc: null,
                SourcePosition: position,
                Title: trackId,
                Artist: "Artist",
                Album: "Album",
                DurationMs: 180000,
                CoverUrl: null,
                DeezerId: null,
                MappingStatus: "mapped",
                SnapshotId: "snapshot",
                CandidateRevision: "candidate",
                ProviderReadinessRevision: "provider");

        // Genuine generic failure whose queue row was removed afterwards (or before
        // queue-clear coordination existed): last_error is "failed", not "canceled".
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "recovery-generic", new PlaylistWatchlistMetadataInput("Recovery generic", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "recovery-generic", [new PlaylistWatchTrackInsert("generic-track", "ISRC-RECOVERY-1")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "recovery-generic", [Missing("generic-track", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "recovery-generic", "generic-track", "queue-generic-failed");
        await _repository.MarkPlaylistWatchMissingTracksByQueueStatusAsync(
            "queue-generic-failed", "failed", "failed", retryAfterUtc: null);
        await _repository.UpdatePlaylistWatchTrackStatusAsync(
            "spotify", "recovery-generic", "generic-track", "failed");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "recovery-generic", "generic-track", ["queue-generic-failed"], 1);
        await _repository.UpdatePlaylistWatchDownloadClaimStatusAsync(
            "queue-generic-failed", "spotify", "recovery-generic", "generic-track", "failed");

        // Completed download cleared while finalization is still pending.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "recovery-finalizing", new PlaylistWatchlistMetadataInput("Recovery finalizing", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "recovery-finalizing", [new PlaylistWatchTrackInsert("finalizing-track", "ISRC-RECOVERY-2")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "recovery-finalizing", [Missing("finalizing-track", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "recovery-finalizing", "finalizing-track", "queue-finalizing");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "recovery-finalizing", "finalizing-track", ["queue-finalizing"], 1);
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "queue-finalizing", "{}", ["/music/final.flac"]);

        // A genuine failure whose failed queue row still exists must stay failed.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "recovery-live-failed", new PlaylistWatchlistMetadataInput("Recovery live failed", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "recovery-live-failed", [new PlaylistWatchTrackInsert("live-failed-track", "ISRC-RECOVERY-3")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "recovery-live-failed", [Missing("live-failed-track", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "recovery-live-failed", "live-failed-track", "queue-live-failed");
        await _repository.MarkPlaylistWatchMissingTracksByQueueStatusAsync(
            "queue-live-failed", "failed", "failed", retryAfterUtc: null);
        await _repository.UpdatePlaylistWatchTrackStatusAsync(
            "spotify", "recovery-live-failed", "live-failed-track", "failed");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "recovery-live-failed", "live-failed-track", ["queue-live-failed"], 1);
        await _repository.UpdatePlaylistWatchDownloadClaimStatusAsync(
            "queue-live-failed", "spotify", "recovery-live-failed", "live-failed-track", "failed");
        await _queueRepository.EnqueueAsync(
            CreateQueueItem("queue-live-failed", "failed", "{}"));

        var before = await _repository.GetPlaylistWatchlistAsync();
        Assert.Equal(1, Assert.Single(before, row => row.SourceId == "recovery-generic").FailedTrackCount);

        await _provider.GetRequiredService<PlaylistWatchReconciler>()
            .RecoverInvalidPendingWatchClaimsAsync(CancellationToken.None);

        // Removed generic-failed ownership returns to plain missing admission.
        var genericRows = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "recovery-generic");
        var genericRow = Assert.Single(genericRows);
        Assert.Equal("missing", genericRow.Status);
        Assert.Null(genericRow.QueueUuid);
        Assert.Empty(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-generic-failed"));

        // Still-finalizing ownership is left for the finalization outbox sweep.
        var finalizingRows = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "recovery-finalizing");
        Assert.Equal("queued", Assert.Single(finalizingRows).Status);
        var finalizingClaim = Assert.Single(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-finalizing"));
        Assert.Equal("pending", finalizingClaim.Status);

        // The live failed queue row keeps its genuine failed presentation.
        var after = await _repository.GetPlaylistWatchlistAsync();
        Assert.Equal(0, Assert.Single(after, row => row.SourceId == "recovery-generic").FailedTrackCount);
        Assert.Equal(1, Assert.Single(after, row => row.SourceId == "recovery-live-failed").FailedTrackCount);
    }

    [Fact]
    public void BatchGate_ManualQueueItemDoesNotBlockWatchlist()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        var manual = CreateQueueItem("manual", "running", "{}", startedUtc.AddSeconds(1), startedUtc.AddMinutes(1));

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [], [manual], startedUtc, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.False(gate.HasUnsettledDownloads);
    }

    [Fact]
    public void BatchGate_TerminalBatchStartsIntervalAtLastDownloadCompletion()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-20);
        var firstCompleted = startedUtc.AddMinutes(8);
        var lastCompleted = startedUtc.AddMinutes(10);
        var items = new[]
        {
            CreateQueueItem("watch-1", "completed", "{}", startedUtc.AddSeconds(1), firstCompleted)
                with { FinalizationStatus = "moved" },
            CreateQueueItem("watch-2", "failed", "{}", startedUtc.AddSeconds(2), lastCompleted)
        };
        var claims = new[]
        {
            CreateClaim("watch-1", "completed", firstCompleted),
            CreateClaim("watch-2", "failed", lastCompleted)
        };

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            claims, items, startedUtc, startedUtc.AddMinutes(12), TimeSpan.FromMinutes(5));

        Assert.False(gate.HasUnsettledDownloads);
        Assert.Equal(lastCompleted, gate.LastBatchCompletedUtc);
        Assert.Equal(lastCompleted.AddMinutes(5), gate.NextRunUtc);
    }

    [Fact]
    public void BatchGate_RestartUsesPersistedClaimsAndQueueOwnership()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddHours(-1);
        var queueItem = CreateQueueItem("persisted", "retrying", "{}", startedUtc.AddMinutes(1), DateTimeOffset.UtcNow);

        var gate = WatchlistRunCoordinator.EvaluateBatchGate(
            [CreateClaim("persisted", "pending", DateTimeOffset.UtcNow)],
            [queueItem],
            startedUtc,
            DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(1));

        Assert.True(gate.HasUnsettledDownloads);
    }

    [Fact]
    public async Task DestinationMoveMarksMovedAndWakesCoordinatorForWatchlistPayloadsOnly()
    {
        var stagingRoot = Path.Join(_tempRoot, "staging");
        var destinationPath = Path.Join(_tempRoot, "music", "Artist", "Album", "01 - Song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await File.WriteAllTextAsync(destinationPath, "audio");
        var sourcePath = Path.Join(stagingRoot, "Artist", "Song.flac");

        async Task<(DownloadQueueItem Item, WatchlistRunSignal Signal)> PersistMoveAsync(
            string queueUuid, object payload)
        {
            var signal = new WatchlistRunSignal();
            var item = CreateQueueItem(queueUuid, "completed",
                System.Text.Json.JsonSerializer.Serialize(payload));
            await _queueRepository.EnqueueAsync(item);
            var moveService = new AutoTagDownloadMoveService(
                _queueRepository, null!, null!, null!, null!,
                NullLogger<AutoTagDownloadMoveService>.Instance, signal);
            var persist = typeof(AutoTagDownloadMoveService).GetMethod(
                "PersistFinalDestinationsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var transitions = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                [queueUuid] = new Dictionary<string, string> { [sourcePath] = destinationPath }
            };
            await (Task)persist.Invoke(moveService,
                new object[] { new[] { item }, stagingRoot, transitions, CancellationToken.None })!;
            return (item, signal);
        }

        var (watchItem, watchSignal) = await PersistMoveAsync("move-wakeup-watch", new
        {
            filePath = sourcePath,
            WatchlistSource = "spotify",
            WatchlistPlaylistId = "playlist-move"
        });
        Assert.Equal("moved", (await _queueRepository.GetByUuidAsync(watchItem.QueueUuid))!.FinalizationStatus);
        Assert.True(watchSignal.IsPending);
        Assert.Equal(WatchlistWakeReason.Finalization,
            await watchSignal.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None, WatchlistWakeReason.ScheduledRefresh));

        var (manualItem, manualSignal) = await PersistMoveAsync("move-wakeup-manual", new { filePath = sourcePath });
        Assert.Equal("moved", (await _queueRepository.GetByUuidAsync(manualItem.QueueUuid))!.FinalizationStatus);
        Assert.False(manualSignal.IsPending);
    }

    [Fact]
    public async Task WaitingBatch_ReconciliationSignalStartsSnapshotRunWithoutConsumingRequest()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        var queueItem = CreateQueueItem("waiting-batch", "queued", "{}", startedUtc, DateTimeOffset.UtcNow);
        await _queueRepository.EnqueueAsync(queueItem);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "playlist", "track", [queueItem.QueueUuid], 1);
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "waiting_downloads", startedUtc, null, DateTimeOffset.UtcNow.AddHours(6));
        await _repository.EnqueueWatchlistReconciliationRequestAsync("all", null, null);
        var signal = new WatchlistRunSignal();
        var hosted = new WatchlistRunCoordinator(
            _provider,
            new BackgroundWorkCoordinator(),
            signal,
            NullLogger<WatchlistRunCoordinator>.Instance);
        using var cancellation = new CancellationTokenSource();

        var waitTask = InvokeWaitForFullRunDeadlineAsync(hosted, cancellation.Token);
        signal.Request(WatchlistWakeReason.Reconciliation);
        await Task.Delay(100);

        // A pending reconciliation starts its snapshot run immediately (even
        // while a batch is active): the wait ends, and the request is consumed
        // by that run — here the wait simply returns before cancellation.
        Assert.True(waitTask.IsCompleted);
        cancellation.Cancel();
    }


    private async Task SeedHistoricalFinalizationRowAsync(string queueUuid, int attemptCount, string filePath)
    {
        await _repository.UpsertWatchlistFinalizationOutboxAsync(queueUuid, "{\"WatchlistOrigin\":\"playlist\"}", [filePath]);
        // Seed this exact historical row. Claiming the oldest due row would repeatedly
        // reseed an earlier retry and leave later fixture rows at zero attempts.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_tempRoot, "library.db"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE watchlist_finalization_outbox SET status='retry',attempt_count=@attempts,next_attempt_utc='2000-01-01',last_error='Unverified historical work' WHERE queue_uuid=@uuid;";
        command.Parameters.AddWithValue("attempts", attemptCount);
        command.Parameters.AddWithValue("uuid", queueUuid);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task AdmissionDispatch_BoundaryReleaseFinishesWithConfiguredQuota()
    {
        EnableRealQueueAdmissionFixture();
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = true;
        settings.WatchMaxItemsPerRun = 3;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);

        const string source = "spotify";
        const string playlistId = "boundary-release";
        await _repository.AddPlaylistWatchlistAsync(source, playlistId,
            new PlaylistWatchlistMetadataInput("Boundary Release", null, null, 6));
        await ConfigurePlaylistDestinationAsync(source, playlistId);

        PlaylistWatchMissingTrackUpsert Row(int n, string title, int position, string releaseIdentity)
            => new(
                n.ToString("D22"),
                $"USAAA260010{n}",
                position,
                title,
                "Fixture Artist",
                title,
                180000,
                null,
                null,
                null,
                "boundary-test",
                "boundary-test",
                "boundary-test",
                ReleaseIdentity: releaseIdentity);

        // Repository order interleaves X around Y/Z. Verified-release grouping makes
        // X contiguous; with quota 3 the boundary file is X2, so only X3 may follow.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(source, playlistId,
        [
            Row(1, "Boundary Y", 1, "spotify:album:y"),
            Row(2, "Boundary X1", 2, "spotify:album:x"),
            Row(3, "Boundary Z", 3, "spotify:album:z"),
            Row(4, "Boundary X2", 4, "spotify:album:x"),
            Row(5, "Boundary X3", 5, "spotify:album:x"),
            Row(6, "Boundary W", 6, "spotify:album:w")
        ]);

        var admission = _provider.GetRequiredService<WatchlistQueueAdmissionService>();
        var token = admission.BeginRun(3);
        try
        {
            var playlists = await _repository.GetPlaylistWatchlistAsync();
            await _provider.GetRequiredService<PlaylistWatchReconciler>()
                .AdmitDueMissingTracksFromLedgerAsync(playlists, CancellationToken.None, allowBelowQuota: false);
        }
        finally
        {
            admission.EndRun(token);
        }

        var queue = (await _queueRepository.GetTasksAsync()).OrderBy(item => item.Id).ToList();
        Assert.Equal(
            ["Boundary Y", "Boundary X1", "Boundary X2", "Boundary X3"],
            queue.Select(item => item.TrackTitle));
        Assert.All(queue, item => Assert.Equal("queued", item.Status));
    }

    [Fact]
    public async Task AdmissionDispatch_ThirtyPlusThirtyFiveRowsStopAtConfiguredQuota()
    {
        EnableRealQueueAdmissionFixture();
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = true;
        settings.WatchMaxItemsPerRun = 50;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);

        const string source = "spotify";
        const string firstId = "quota-rap-254";
        const string secondId = "quota-gengetone-gold";
        await _repository.AddPlaylistWatchlistAsync(source, firstId,
            new PlaylistWatchlistMetadataInput("Rap 254", null, null, 30));
        await _repository.AddPlaylistWatchlistAsync(source, secondId,
            new PlaylistWatchlistMetadataInput("Gengetone Gold", null, null, 35));
        await ConfigurePlaylistDestinationAsync(source, firstId);
        await ConfigurePlaylistDestinationAsync(source, secondId);
        await _repository.UpdatePlaylistWatchlistPrioritiesAsync([(source, firstId, 1), (source, secondId, 2)]);

        PlaylistWatchMissingTrackUpsert Row(int n, string title, int position, string album)
            => new(
                n.ToString("D22"),
                $"USAAA2600{n:D3}",
                position,
                title,
                "Fixture Artist",
                album,
                180000,
                null,
                null,
                null,
                "quota-size-test",
                "quota-size-test",
                "quota-size-test");

        // The reported shape: 30 rows from the first playlist and 35 from the
        // second, with the playlist titles stored as (meaningless) album text and
        // no verified release identity on any row.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(source, firstId,
            Enumerable.Range(1, 30).Select(n => Row(n, $"Rap 254 Track {n:D2}", n, "Rap 254")).ToList());
        await _repository.UpsertPlaylistWatchMissingTracksAsync(source, secondId,
            Enumerable.Range(31, 35).Select(n => Row(n, $"Gengetone Gold Track {n - 30:D2}", n - 30, "Gengetone Gold")).ToList());

        var admission = _provider.GetRequiredService<WatchlistQueueAdmissionService>();
        var token = admission.BeginRun(50);
        try
        {
            var playlists = await _repository.GetPlaylistWatchlistAsync();
            await _provider.GetRequiredService<PlaylistWatchReconciler>()
                .AdmitDueMissingTracksFromLedgerAsync(playlists, CancellationToken.None, allowBelowQuota: false);
        }
        finally
        {
            admission.EndRun(token);
        }

        var queue = (await _queueRepository.GetTasksAsync()).OrderBy(item => item.Id).ToList();
        Assert.Equal(50, queue.Count);
        Assert.Equal(30, queue.Count(item => item.TrackTitle.StartsWith("Rap 254 Track", StringComparison.Ordinal)));
        Assert.Equal(20, queue.Count(item => item.TrackTitle.StartsWith("Gengetone Gold Track", StringComparison.Ordinal)));
        Assert.All(queue, item => Assert.Equal("queued", item.Status));

        var claims = await _repository.GetAllPlaylistWatchDownloadClaimsAsync();
        Assert.Equal(50, claims.Count);
        Assert.Equal(30, claims.Count(item => item.SourceId == firstId));
        Assert.Equal(20, claims.Count(item => item.SourceId == secondId));
    }

    [Fact]
    public async Task AdmissionDispatch_BoundaryReleaseFinishesAcrossPlaylists()
    {
        EnableRealQueueAdmissionFixture();
        var settings = _settingsService.LoadSettings();
        settings.WatchEnabled = true;
        settings.WatchMaxItemsPerRun = 2;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);

        const string source = "spotify";
        const string firstId = "quota-cross-a";
        const string secondId = "quota-cross-b";
        await _repository.AddPlaylistWatchlistAsync(source, firstId,
            new PlaylistWatchlistMetadataInput("Cross A", null, null, 2));
        await _repository.AddPlaylistWatchlistAsync(source, secondId,
            new PlaylistWatchlistMetadataInput("Cross B", null, null, 4));
        await ConfigurePlaylistDestinationAsync(source, firstId);
        await ConfigurePlaylistDestinationAsync(source, secondId);
        await _repository.UpdatePlaylistWatchlistPrioritiesAsync([(source, firstId, 1), (source, secondId, 2)]);

        PlaylistWatchMissingTrackUpsert Row(int n, string title, int position, string releaseIdentity)
            => new(
                n.ToString("D22"),
                $"USAAA2600{n:D3}",
                position,
                title,
                "Fixture Artist",
                title,
                180000,
                null,
                null,
                null,
                "quota-cross-test",
                "quota-cross-test",
                "quota-cross-test",
                ReleaseIdentity: releaseIdentity);

        // Quota two makes playlist-a's second X file the boundary file. The same
        // verified release continues in playlist-b (grouped ahead of its
        // interleaved Y row); Y and Z never start.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(source, firstId,
        [
            Row(1, "Cross A X1", 1, "deezer:album:cross-x"),
            Row(2, "Cross A X2", 2, "deezer:album:cross-x")
        ]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(source, secondId,
        [
            Row(3, "Cross B X3", 1, "deezer:album:cross-x"),
            Row(4, "Cross B Y1", 2, "deezer:album:cross-y"),
            Row(5, "Cross B X4", 3, "deezer:album:cross-x"),
            Row(6, "Cross B Z1", 4, "deezer:album:cross-z")
        ]);

        var admission = _provider.GetRequiredService<WatchlistQueueAdmissionService>();
        var token = admission.BeginRun(2);
        try
        {
            var playlists = await _repository.GetPlaylistWatchlistAsync();
            await _provider.GetRequiredService<PlaylistWatchReconciler>()
                .AdmitDueMissingTracksFromLedgerAsync(playlists, CancellationToken.None, allowBelowQuota: false);
        }
        finally
        {
            admission.EndRun(token);
        }

        var queue = (await _queueRepository.GetTasksAsync()).OrderBy(item => item.Id).ToList();
        Assert.Equal(
            ["Cross A X1", "Cross A X2", "Cross B X3", "Cross B X4"],
            queue.Select(item => item.TrackTitle));
        Assert.All(queue, item => Assert.Equal("queued", item.Status));

        var claims = await _repository.GetAllPlaylistWatchDownloadClaimsAsync();
        Assert.Equal(2, claims.Count(item => item.SourceId == firstId));
        Assert.Equal(2, claims.Count(item => item.SourceId == secondId));
    }

    [Fact]
    public async Task CentralBatchDoesNotTopUpAsFilesMoveAndFinalizationDoesNotHoldNextBatch()
    {
        var signal = new WatchlistRunSignal();
        EnableRealQueueAdmissionFixture(services =>
        {
            services.AddSingleton(signal);
            services.AddSingleton(provider => new WatchlistFinalizationService(
                _queueRepository, _repository, provider.GetRequiredService<PlaylistWatchReconciler>(),
                null!, NullLogger<WatchlistFinalizationService>.Instance));
            services.AddSingleton(provider => new WatchlistPostDownloadSyncService(
                provider, _settingsService, signal, NullLogger<WatchlistPostDownloadSyncService>.Instance));
        });
        var settings = _settingsService.LoadSettings();
        settings.WatchMaxItemsPerRun = 2;
        settings.WatchDelayBetweenPlaylistsSeconds = 0;
        settings.Service = "deezer";
        _settingsService.SaveSettings(settings);
        const string source = "spotify";
        const string playlistId = "two-batches";
        await _repository.AddPlaylistWatchlistAsync(source, playlistId,
            new PlaylistWatchlistMetadataInput("Two batches", null, null, 4));
        await ConfigurePlaylistDestinationAsync(source, playlistId);
        var engine = _provider.GetRequiredService<WatchlistEngine>();
        var revision = await (Task<string>)typeof(WatchlistEngine)
            .GetMethod("BuildProviderReadinessRevisionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(engine, new object[] { source })!;
        var candidates = Enumerable.Range(1, 4).Select(n => new PlaylistTrackCandidate(
            n.ToString("D22"), $"USAAA260000{n}", $"Batch Song {n}", "Fixture Artist", $"Album {n}",
            null, 180000, null, Array.Empty<string>(), SourcePosition: n)).ToList();
        var identity = PlaylistCandidateContract.BuildIdentityRevision(source, candidates);
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(source, playlistId, "cached",
            System.Text.Json.JsonSerializer.Serialize(candidates), PlaylistCandidateContract.CurrentCacheSchemaVersion,
            identity, revision, true, sourceItemsObserved: 4);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(source, playlistId, candidates.Select((candidate, i) =>
            new PlaylistWatchMissingTrackUpsert(candidate.TrackSourceId, candidate.Isrc, i + 1, candidate.Title!,
                candidate.Artist!, candidate.Album, 180000, null, null, null, "cached", identity, revision)).ToList());
        // A NAS-sized historical backlog cannot hold either admission path.
        for (var n = 0; n < 88; n++)
            await SeedHistoricalFinalizationRowAsync($"history-{n}", 18765, $"/missing/history-{n}.flac");
        var providerReads = 0;
        _snapshotHttp.Response = _ =>
        {
            providerReads++;
            throw new InvalidOperationException("Batch release must reuse the cached snapshot");
        };
        var hosted = new WatchlistRunCoordinator(_provider, new BackgroundWorkCoordinator(), signal,
            NullLogger<WatchlistRunCoordinator>.Instance);
        var release = typeof(WatchlistRunCoordinator).GetMethod("ReleaseNextAdmissionBatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        signal.Request(WatchlistWakeReason.TargetSync);
        await ((Task)release.Invoke(hosted, new object[] { _repository, cancellation.Token })!).WaitAsync(cancellation.Token);
        var first = await _queueRepository.GetTasksAsync();
        Assert.Equal(2, first.Count);
        Assert.All(first, item => Assert.Equal("queued", item.Status));
        await _repository.UpdateWatchlistCycleStateAsync("playlist", "waiting_downloads",
            DateTimeOffset.UtcNow.AddMinutes(-1), null, DateTimeOffset.UtcNow.AddHours(6));
        using var holding = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        var wait = InvokeWaitForFullRunDeadlineAsync(hosted, holding.Token);
        try
        {
            await Task.Delay(100, cancellation.Token);
            Assert.Equal(2, (await _queueRepository.GetTasksAsync()).Count);
            var sync = _provider.GetRequiredService<WatchlistPostDownloadSyncService>();

            async Task CompleteBatchItemAsync(DownloadQueueItem item)
            {
                await _queueRepository.UpdateStatusAsync(item.QueueUuid, "completed");
                // Enrichment disabled: destination arrival ("moved", before the later
                // ingestion-verified "verified") is the batch-gate trigger.
                await _queueRepository.SetEnrichmentStatusAsync(item.QueueUuid, "not_required");
                await _queueRepository.MarkMoveSucceededAsync(item.QueueUuid);
                await _repository.UpsertWatchlistFinalizationOutboxAsync(item.QueueUuid, item.PayloadJson,
                    [$"/missing/import/{item.QueueUuid}.flac"]);
                for (var pass = 0; pass < 4; pass++)
                    await sync.ProcessFinalizationWorkAsync(cancellation.Token);
            }

            await CompleteBatchItemAsync(first[0]);
            Assert.True((await _repository.GetWatchlistFinalizationBacklogCountsAsync()).Unresolved > 0);
            signal.Request(WatchlistWakeReason.Finalization);
            // One file reaching its destination does NOT free a slot: the batch stays
            // closed (no top-up) while the second file is still unsettled, even though
            // historical finalization retries remain unresolved.
            await Task.Delay(750, cancellation.Token);
            Assert.Equal(2, (await _queueRepository.GetTasksAsync()).Count);

            await CompleteBatchItemAsync(first[1]);
            signal.Request(WatchlistWakeReason.Finalization);
            while ((await _queueRepository.GetTasksAsync()).Count < 4)
            {
                if (wait.IsCompleted) await wait;
                await Task.Delay(20, cancellation.Token);
            }

            // Stop the observed coordinator before advancing synthetic retry history.
            // Otherwise it can claim a row while the fixture updates only retry rows,
            // then overwrite that synthetic history with its earlier attempt snapshot.
            holding.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            Assert.Equal(0, (await _repository.GetWatchlistFinalizationBacklogCountsAsync()).Processing);
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_tempRoot, "library.db"));
            await connection.OpenAsync(cancellation.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE watchlist_finalization_outbox SET attempt_count=10, next_attempt_utc='2000-01-01' WHERE status='retry';";
            await command.ExecuteNonQueryAsync(cancellation.Token);
            await sync.ProcessFinalizationWorkAsync(cancellation.Token);
            Assert.Equal(0, (await _repository.GetWatchlistFinalizationBacklogCountsAsync()).Unresolved);
            var both = await _queueRepository.GetTasksAsync();
            Assert.Equal(4, both.Count);
            Assert.Equal(4, both.Select(item => item.QueueUuid).Distinct().Count());
            Assert.Equal(4, both.Select(item => item.SpotifyTrackId).Distinct().Count());
            Assert.Equal(2, both.Count(item => item.Status == "queued"));
            Assert.Equal(0, providerReads);
            Assert.Equal(90, (await _repository.GetWatchlistFinalizationBacklogCountsAsync()).Blocked);
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        }
    }

    /// <summary>
    /// NAS-style recovery: 88 historical retry jobs with no admitted claims after restart. The
    /// persisted waiting_downloads row must be re-evaluated and progress again instead of holding
    /// the coordinator hostage on stale finalization work.
    /// </summary>
    [Fact]
    public async Task StaleWaitingSchedulerRowWithHistoricalBacklogEvaluatesAgainAfterRestart()
    {
        var startedUtc = DateTimeOffset.UtcNow.AddHours(-10);
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "waiting_downloads", startedUtc, null, null);
        for (var n = 0; n < 6; n++)
        {
            await SeedHistoricalFinalizationRowAsync($"q-stale-{n}", 500 + n, "/music/final/stale-" + n + ".flac");
        }
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "unspent-request");

        var hosted = new WatchlistRunCoordinator(_provider, NullLogger<WatchlistRunCoordinator>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var waitTask = InvokeWaitForFullRunDeadlineAsync(hosted, cancellation.Token);
        var completed = waitTask == await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(10), cancellation.Token));
        Assert.True(completed, "The wait phase stayed blocked on a historical finalization backlog without admitted claims.");
        Assert.Equal(1, await _repository.GetWatchlistReconciliationRequestCountAsync());
    }

    /// <summary>
    /// Admission is held only by genuinely active downloading/enriching work. An
    /// unfinished finalization (matching/linking proof) for one admitted file must
    /// not hold waiting_downloads or block snapshot progress for everything else.
    /// </summary>
    [Fact]
    public async Task CurrentUnfinishedImportDoesNotHoldWaitingDownloads()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "import-list", new PlaylistWatchlistMetadataInput("Import", null, null, 1));
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "q-import-open", "{\"WatchlistOrigin\":\"playlist\"}", ["/music/final/importing.flac"]);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "import-list", "sp-import-1", ["q-import-open"], null);
        var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-2);
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "waiting_downloads", startedUtc, null, null);

        var signal = new WatchlistRunSignal();
        var hosted = new WatchlistRunCoordinator(
            _provider,
            new BackgroundWorkCoordinator(),
            signal,
            NullLogger<WatchlistRunCoordinator>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var waitTask = InvokeWaitForFullRunDeadlineAsync(hosted, cancellation.Token);
        var completed = waitTask == await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(10), cancellation.Token));
        Assert.True(completed, "waiting_downloads must not keep holding on finalization alone; no download or enrichment is active.");
        await waitTask;
        Assert.DoesNotContain(
            "finish finalizing",
            hosted.GetRuntimeHealth().LastAdmissionBlockReason ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HeartbeatAndProgress_DoNotOverwriteCurrentPhase()
    {
        var repository = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var admission = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistQueueAdmissionService.cs"));

        Assert.Contains("TouchPlaylistWatchHeartbeatAsync", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("SET current_phase=@phase", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("heartbeat_utc=@heartbeatUtc", repository, StringComparison.Ordinal);
        Assert.Contains("current_track_index=@currentTrackIndex", repository, StringComparison.Ordinal);
        Assert.Contains("now.AddMinutes(45)", admission, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_UnknownWatchlistStatus_ReturnsPending()
    {
        var logger = new ListLogger<WatchlistStateService>();
        _ = new WatchlistStateService(_repository, logger);
        var unknown = "unknown_token_" + Guid.NewGuid().ToString("N");

        Assert.Equal(WatchlistPlaylistState.Pending, WatchlistStateService.Parse("stale_recovered"));
        Assert.Equal(WatchlistPlaylistState.Pending, WatchlistStateService.Parse(unknown));
        Assert.Equal(WatchlistPlaylistState.Pending, WatchlistStateService.Parse(unknown));
        Assert.Equal(WatchlistPlaylistState.Pending, WatchlistStateService.Parse("waiting_for_target_sync"));
        Assert.Equal(WatchlistPlaylistState.Pending, WatchlistStateService.Parse("pending"));
        Assert.Equal(1, logger.Entries.Count(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(unknown, StringComparison.Ordinal)));
    }

    private static async Task InvokeRunOnceAsync(WatchlistRunCoordinator hosted)
    {
        var method = typeof(WatchlistRunCoordinator).GetMethod("RunOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(hosted, new object[] { CancellationToken.None });
        Assert.NotNull(result);
        await (Task)result!;
    }

    private static PlaylistWatchDownloadClaimDto CreateClaim(
        string queueUuid,
        string status,
        DateTimeOffset updatedAt)
        => new("spotify", "playlist", queueUuid, queueUuid, 1, status, updatedAt);

    private static DownloadQueueItem CreateQueueItem(
        string queueUuid,
        string status,
        string payloadJson,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? updatedAt = null)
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
            PayloadJson: payloadJson,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: createdAt ?? DateTimeOffset.UtcNow,
            UpdatedAt: updatedAt ?? DateTimeOffset.UtcNow);

    private static ConcurrentDictionary<string, int> GetFailureMap(WatchlistRunCoordinator hosted)
        => (ConcurrentDictionary<string, int>)GetPrivateField(hosted, "_consecutiveFailures");

    private static object GetPrivateField(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field!.GetValue(instance)!;
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
        => (T)GetPrivateField(instance, fieldName);

    private static void SetPrivateField(object instance, string fieldName, object value)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(instance, value);
    }

    private static async Task InvokeRecoverCoordinatorStateAsync(WatchlistRunCoordinator hosted)
    {
        var method = typeof(WatchlistRunCoordinator).GetMethod(
            "RecoverCoordinatorStateAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(hosted, new object[] { CancellationToken.None });
        Assert.NotNull(result);
        await (Task)result!;
    }

    private static async Task InvokeWaitForFullRunDeadlineAsync(
        WatchlistRunCoordinator hosted,
        CancellationToken cancellationToken)
    {
        var method = typeof(WatchlistRunCoordinator).GetMethod(
            "WaitForFullRunDeadlineAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(hosted, new object[] { cancellationToken });
        Assert.NotNull(result);
        await (Task)result!;
    }

    private async Task InvokeOpenSourceCircuitAsync(string source, string fingerprint)
    {
        var method = typeof(WatchlistRunCoordinator).GetMethod(
            "OpenSourceCircuitAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(
            null,
            new object?[]
            {
                _repository,
                source,
                fingerprint,
                "test failure",
                CancellationToken.None,
                "playlist"
            });
        Assert.NotNull(result);
        await (Task)result!;
    }

    private static async Task InvokeSpotifyAuthRecoveryAsync(
        WatchlistRunCoordinator hosted,
        SpotifyPathfinderMetadataClient.PathfinderAuthRecovery recovery)
    {
        var method = typeof(WatchlistRunCoordinator).GetMethod(
            "HandleSpotifyAuthenticationRecoveredAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(hosted, new object[] { recovery, CancellationToken.None });
        Assert.NotNull(result);
        await (Task)result!;
    }

    private async Task ConfigurePlaylistDestinationAsync(string source, string sourceId)
    {
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: source,
                SourceId: sourceId,
                DestinationFolderId: _destinationFolderId,
                Service: null,
                SyncTargets: null,
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: null,
                UpdateArtwork: true,
                ReuseSavedArtwork: false));
    }

    private async Task ExecuteDatabaseSqlAsync(string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Join(_tempRoot, "library.db")}");
        await connection.OpenAsync();
        await using var command = new Microsoft.Data.Sqlite.SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<(string? ActiveSource, string? ActiveSourceId)>> ReadSchedulerAuditAsync()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Join(_tempRoot, "library.db")}");
        await connection.OpenAsync();
        await using var command = new Microsoft.Data.Sqlite.SqliteCommand(
            "SELECT active_source, active_source_id FROM scheduler_audit ORDER BY rowid;", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string?, string?)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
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

    private WatchlistApiController CreatePlaylistWatchlistController(WatchlistEngine playlistWatchService)
        => new(new LibraryPlaylistWatchlistDependencies
        {
            Repository = _repository,
            ConfigStore = _configStore,
            PlaylistWatchReconciler = new PlaylistWatchReconciler(playlistWatchService),
            PlaylistSyncService = null!,
            PlaylistVisualService = _playlistVisualService,
            QueueRepository = null!,
            ProfileResolutionService = CreateProfileResolutionService(),
            BoomplayMetadataService = null!,
            AudiomackClient = new AudiomackApiClient(_snapshotHttp,
                new AudiomackWebCredentialsProvider(_snapshotHttp, NullLogger<AudiomackWebCredentialsProvider>.Instance),
                NullLogger<AudiomackApiClient>.Instance)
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

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Response { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? AsyncResponse { get; set; }
        public HttpClient CreateClient(string name) => AsyncResponse is not null ? new(new AsyncSnapshotHandler(AsyncResponse))
            : Response is null ? new() : new(new SnapshotHandler(Response));

        /// <summary>For long-lived clients captured once at construction: handlers read the current stub delegates at send time.</summary>
        public HttpClient CreateDynamicClient() => new(new DynamicSnapshotHandler(this));

        private sealed class DynamicSnapshotHandler(StubHttpClientFactory factory) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (factory.AsyncResponse is not null)
                {
                    return factory.AsyncResponse(request, cancellationToken);
                }

                if (factory.Response is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(factory.Response(request));
                }

                throw new InvalidOperationException("No stub snapshot response configured.");
            }
        }
        private sealed class AsyncSnapshotHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => response(request, cancellationToken);
        }
        private sealed class SnapshotHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(response(request));
            }
        }
    }

    private sealed class StubAudiomackIdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
        {
            var result = TrackIdentityResolution.Empty(request);
            var id = request.SourceUrl?.EndsWith("/three", StringComparison.Ordinal) == true
                ? null : request.SourceUrl?.EndsWith("/one", StringComparison.Ordinal) == true ? "900101" : "900102";
            return Task.FromResult(result with { DeezerId = id });
        }
    }

    private sealed class StubTidalAccessTokenProvider : ITidalAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
            => Task.FromResult("test-token");

        public Task<string> GetCountryCodeAsync(CancellationToken cancellationToken)
            => Task.FromResult("US");

        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<bool> ValidateCredentialsAsync(CancellationToken cancellationToken)
            => Task.FromResult(true);

        public void Invalidate()
        {
        }
    }

    private sealed class ThrowingSummaryServiceProvider(IServiceProvider inner) : IServiceProvider
    {
        private readonly ThrowingSummaryListener _listener = new();

        public object? GetService(Type serviceType)
            => serviceType == typeof(DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener)
                ? _listener
                : inner.GetService(serviceType);

        private sealed class ThrowingSummaryListener : DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener
        {
            public void Send(string eventName, object? data = null)
            {
                if (string.Equals(eventName, "summaryToast", StringComparison.Ordinal))
                {
                    // Not in ExpectedExceptionPolicy: the old publish catch let it escape
                    // and the cycle gate was never released.
                    throw new Exception("summary publish failed");
                }
            }
        }
    }

    internal sealed class ListLogger<T>(bool failLogging = false) : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (failLogging) throw new InvalidOperationException("Diagnostic logger failed.");
            lock (Entries)
                Entries.Add(new LogEntry(logLevel, formatter(state, exception),
                    state is IEnumerable<KeyValuePair<string, object?>> fields
                        ? fields.ToDictionary(pair => pair.Key, pair => pair.Value) : null));
        }
    }

    internal sealed record LogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?>? Fields = null);

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
