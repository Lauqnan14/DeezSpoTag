using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Metadata.Qobuz;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class QobuzMetadataServiceTest
{
    [Theory]
    [InlineData(98, "Brésil", "Brazil")]
    [InlineData(94, "Musiques du monde", "World")]
    [InlineData(113, "Alternatif et Indé", "Alternative & Indie")]
    [InlineData(1, "Divers", "Miscellaneous")]
    [InlineData(98, "untrusted source label", "Brazil")]
    [InlineData(98, null, "Brazil")]
    [InlineData(999999, "French label without a known identity", null)]
    [InlineData(0, "Brésil", null)]
    public async Task DownloadMetadata_UsesQobuzEnglishGenreIdentityWithoutWritingRawLabels(
        int genreId, string? rawName, string? expected)
    {
        var native = new QobuzTrack { Id = 123, ISRC = "USAAA2600001", Title = "Song",
            Album = new QobuzAlbum { Id = "album", Title = "Album",
                Genre = new QobuzGenre { Id = genreId, Name = rawName } } };
        var api = new StubQobuzApiClient {
            OfficialResponse = new QobuzTrackSearchResponse {
                Tracks = new QobuzSearchList<QobuzTrack> { Items = [native] } } };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret" });
        var metadata = new QobuzMetadataService(api,
            new QobuzArtistService(api, new MemoryCache(new MemoryCacheOptions()), options), options);
        var resolver = new DeezSpoTag.Web.Services.QobuzMetadataResolver(metadata,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.QobuzMetadataResolver>.Instance);
        var track = new DeezSpoTag.Core.Models.Track { ISRC = native.ISRC,
            Album = new DeezSpoTag.Core.Models.Album("Album") { Genre = ["Jazz"] } };

        await resolver.ResolveTrackAsync(track, new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings(), CancellationToken.None);
        Assert.Equal(expected is null ? new[] { "Jazz" } : new[] { "Jazz", expected }, track.Album.Genre);
        Assert.Equal("123", track.QobuzId);
        Assert.Equal(rawName, native.Album.Genre.Name); // Source evidence stays intact.
        // A repeated resolution must not duplicate the localized value.
        await resolver.ResolveTrackAsync(track, new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings(), CancellationToken.None);
        Assert.Equal(expected is null ? new[] { "Jazz" } : new[] { "Jazz", expected }, track.Album.Genre);
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task DownloadMetadata_WritesEnglishGenreToPhysicalFile(string extension)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qobuz-english-" + Guid.NewGuid().ToString("N"));
        using var config = new TestConfigRootScope(root);
        try
        {
            var native = new QobuzTrack { Id = 123, ISRC = "USAAA2600001", Title = "Song",
                Album = new QobuzAlbum { Id = "album", Title = "Album", Genre = new QobuzGenre { Id = 98, Name = "Brésil" } } };
            var api = new StubQobuzApiClient { OfficialResponse = new QobuzTrackSearchResponse {
                Tracks = new QobuzSearchList<QobuzTrack> { Items = [native] } } };
            var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret" });
            var resolver = new DeezSpoTag.Web.Services.QobuzMetadataResolver(new QobuzMetadataService(api,
                new QobuzArtistService(api, new MemoryCache(new MemoryCacheOptions()), options), options),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.QobuzMetadataResolver>.Instance);
            var track = new DeezSpoTag.Core.Models.Track { ISRC = native.ISRC, Title = "Song",
                MainArtist = new DeezSpoTag.Core.Models.Artist("Artist"), Album = new DeezSpoTag.Core.Models.Album("Album") };
            await resolver.ResolveTrackAsync(track, new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings(), CancellationToken.None);

            var path = System.IO.Path.Combine(root, "track" + extension);
            var start = new System.Diagnostics.ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
            foreach (var arg in new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path })
                start.ArgumentList.Add(arg);
            using (var process = System.Diagnostics.Process.Start(start)!)
            {
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, error);
            }
            var settings = new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance);
            var writer = new DeezSpoTag.Services.Download.Utils.AudioTagger(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Download.Utils.AudioTagger>.Instance, settings);
            var tags = new DeezSpoTag.Core.Models.Settings.TagSettings();
            foreach (var property in typeof(DeezSpoTag.Core.Models.Settings.TagSettings).GetProperties())
                if (property.PropertyType == typeof(bool) && property.CanWrite) property.SetValue(tags, false);
            tags.Genre = true;
            await writer.TagTrackAsync(extension, path, track, tags);
            using var readback = TagLib.File.Create(path);
            Assert.Contains("Brazil", readback.Tag.Genres);
            Assert.DoesNotContain("Brésil", readback.Tag.Genres);
        }
        finally { System.IO.Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CatalogSearchRetainsNativeAlbumUrlForTheSameTrackAndAlbum()
    {
        var album = new QobuzAlbum { Id = "abc", Title = "Song", Duration = 180, TracksCount = 1,
            Url = "https://www.qobuz.com/us-en/album/song/abc",
            Artists = [new QobuzArtist { Name = "Artist" }] };
        var client = new StubQobuzApiClient { AlbumPageTrackIds = [123],
            CatalogResponse = new QobuzCatalogSearchResponse {
                Tracks = new QobuzSearchList<QobuzTrack> { Items = [new QobuzTrack { Id = 123,
                    Title = "Song", Duration = 180, Album = new QobuzAlbum { Id = "abc" } }] },
                Albums = new QobuzSearchList<QobuzAlbum> { Items = [album] } } };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret" });
        var service = new QobuzMetadataService(client,
            new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        Assert.Equal(album.Url, Assert.Single(await service.SearchTracks("Song Artist", CancellationToken.None)).Album?.Url);
    }

    [Theory]
    [InlineData("https://notqobuz.com/us-en/album/song/abc", 123)]
    [InlineData("http://www.qobuz.com/us-en/album/song/abc", 123)]
    [InlineData("https://www.qobuz.com/us-en/album/song/abc", 999)]
    public async Task NativeAlbumVerificationRejectsUntrustedHostAndConflictingPageIds(string url, int metadataId)
    {
        var metadata = WebUtility.HtmlEncode(JsonSerializer.Serialize(new { item_id = metadataId,
            item_name = "Song", item_brand = "Artist" }));
        using var client = new HttpClient(new StubHttpMessageHandler(
            $"<div data-track=\"123\" data-track-v2=\"{metadata}\"><span class=\"track__item track__item--duration\">00:03:00</span></div>"));
        var api = new QobuzApiClient(client, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", BaseUrl = $"https://origin-{Guid.NewGuid():N}.qobuz.com", AppId = "test" }));
        Assert.Empty(await api.GetAlbumPageTracksAsync(url, CancellationToken.None));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task TrackDetailsPreservesHttpStatusForNativeVerification(int status)
    {
        using var client = new HttpClient(new StatusHttpMessageHandler((HttpStatusCode)status));
        var api = new QobuzApiClient(client, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", BaseUrl = $"https://origin-{Guid.NewGuid():N}.qobuz.com", AppId = "test" }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.GetTrackAsync(123, CancellationToken.None));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task FailedCatalogSearchIsNotReportedAsAnEmptyCatalog(int status)
    {
        // A failed search used to return null, which QobuzMetadataService counted as a
        // successful empty source -- a 403/429/5xx then masqueraded as "no such recording".
        using var client = new HttpClient(new StatusHttpMessageHandler((HttpStatusCode)status));
        var api = new QobuzApiClient(client, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", BaseUrl = $"https://origin-{Guid.NewGuid():N}.qobuz.com", AppId = "test" }));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => api.SearchTracksAsync("Pop Bottles", 20, 0, CancellationToken.None));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        // A fresh origin for the second call: a 403/429 above arms the production origin
        // cooldown, which would (correctly) defer this call locally with a synthetic 429
        // instead of dispatching it — this test asserts the dispatched status is preserved.
        using var catalogClient = new HttpClient(new StatusHttpMessageHandler((HttpStatusCode)status));
        var catalogApi = new QobuzApiClient(catalogClient, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", BaseUrl = $"https://origin-{Guid.NewGuid():N}.qobuz.com", AppId = "test" }));
        var catalogError = await Assert.ThrowsAsync<HttpRequestException>(
            () => catalogApi.SearchCatalogAsync("Pop Bottles", 20, 0, CancellationToken.None));
        Assert.Equal((HttpStatusCode)status, catalogError.StatusCode);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task AutosuggestFailureIsNotAnEmptyCatalog(int status)
    {
        using var http = new HttpClient(new StatusHttpMessageHandler((HttpStatusCode)status));
        var api = new QobuzApiClient(http, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", BaseUrl = $"https://origin-{Guid.NewGuid():N}.qobuz.com" }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            api.SearchAutosuggestAsync("us-en", "Song", CancellationToken.None));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
    }

    private sealed class StatusHttpMessageHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchSources_PreserveExactCatalogResultWhenOfficialSourceFails(bool isrcLookup)
    {
        var expected = new QobuzTrack { Id = 74444082, ISRC = "USGZ20930467", Title = "Big Boy" };
        var client = new StubQobuzApiClient
        {
            OfficialFailure = new HttpRequestException("official source unavailable"),
            CatalogResponse = new QobuzCatalogSearchResponse { Tracks = new QobuzSearchList<QobuzTrack> { Items = [expected] } }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(client,
            new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        if (isrcLookup)
            Assert.Same(expected, await service.FindTrackByISRC("USGZ20930467", CancellationToken.None));
        else
            Assert.Contains(expected, await service.SearchTracks("Big Boy Jackson", CancellationToken.None));
    }

    [Fact]
    public async Task ExactIsrcResult_DoesNotWaitForASlowSiblingSource()
    {
        var pending = new TaskCompletionSource<QobuzTrackSearchResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new StubQobuzApiClient
        {
            PendingOfficial = pending.Task,
            CatalogResponse = new QobuzCatalogSearchResponse { Tracks = new QobuzSearchList<QobuzTrack> { Items = [new QobuzTrack { Id = 196087, ISRC = "USAR19901463" }] } }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(client, new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        try
        {
            var result = await service.FindTrackByISRC("USAR19901463", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(196087, result?.Id);
        }
        finally { pending.TrySetResult(null); }
    }

    [Fact]
    public async Task SearchTracks_AllSourcesFailedDoesNotBecomeEmptyCatalog()
    {
        var client = new StubQobuzApiClient
        {
            OfficialFailure = new HttpRequestException("official failed"),
            CatalogFailure = new HttpRequestException("catalog failed"),
            AutosuggestFailure = new HttpRequestException("autosuggest failed")
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(client,
            new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        var searchFailure = await Assert.ThrowsAsync<AggregateException>(() => service.SearchTracks("Big Boy", CancellationToken.None));
        var isrcFailure = await Assert.ThrowsAsync<AggregateException>(() => service.FindTrackByISRC("USGZ20930467", CancellationToken.None));
        Assert.Equal(3, searchFailure.InnerExceptions.Count);
        Assert.Equal(3, isrcFailure.InnerExceptions.Count);
        Assert.Contains(searchFailure.InnerExceptions, failure => failure.Message == "catalog failed");
    }

    [Fact]
    public async Task SearchTracks_CallerCancellationPropagates()
    {
        var client = new StubQobuzApiClient();
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(client,
            new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SearchTracks("Big Boy", cancellation.Token));
    }

    [Fact]
    public void NativeJsonDistinguishesMissingTotalFromExplicitZero()
    {
        var missing = JsonSerializer.Deserialize<QobuzTrackSearchResponse>("""
            {"tracks":{"items":[]}}
            """)!;
        Assert.False(missing.Tracks!.TotalSpecified);

        var explicitZero = JsonSerializer.Deserialize<QobuzTrackSearchResponse>("""
            {"tracks":{"total":0,"items":[]}}
            """)!;
        Assert.True(explicitZero.Tracks!.TotalSpecified);
        Assert.Equal(0, explicitZero.Tracks.Total);

        var missingItems = JsonSerializer.Deserialize<QobuzTrackSearchResponse>("""
            {"tracks":{"total":0}}
            """)!;
        Assert.False(missingItems.Tracks!.ItemsSpecified);
        var validEmptyItems = JsonSerializer.Deserialize<QobuzTrackSearchResponse>("""
            {"tracks":{"total":0,"items":[]}}
            """)!;
        Assert.True(validEmptyItems.Tracks!.ItemsSpecified);
    }

    [Fact]
    public async Task ExploratoryAlbumPageIsOptionalDiscoveryEvidence()
    {
        var apiClient = new StubQobuzApiClient
        {
            AlbumResponse = new QobuzAlbumSearchResponse
            {
                Albums = new QobuzSearchList<QobuzAlbum>
                {
                    Total = 1,
                    Items = [new QobuzAlbum { Id = "album-1", Title = "Album", Url = "https://www.qobuz.com/us-en/album/-/album-1" }]
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchAlbumTracksLookupAsync("query", CancellationToken.None);

        var page = Assert.Single(lookup.Evidence.Where(route => route.RouteKey.StartsWith("qobuz:album-page:", StringComparison.Ordinal)));
        Assert.False(page.RequiredForNegative);
        Assert.True(page.Completed);
        Assert.False(page.Exhausted);
    }

    [Fact]
    public async Task NativeAlbumTotalWithoutFullCoverageIsNotExhausted()
    {
        var apiClient = new StubQobuzApiClient
        {
            AlbumResponse = new QobuzAlbumSearchResponse
            {
                Albums = new QobuzSearchList<QobuzAlbum>
                {
                    Total = 5,
                    Items = new List<QobuzAlbum> { new() { Id = "album-1" } }
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchAlbumTracksLookupAsync("query", CancellationToken.None);

        Assert.Contains(lookup.Evidence, route =>
            route.RouteKey == "qobuz:album-search" && route.Completed && !route.Exhausted);
    }

    [Fact]
    public async Task NativeTotalWithoutFullCoverageIsNotExhausted()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponse = new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack>
                {
                    Total = 12, Offset = 0,
                    Items = new List<QobuzTrack> { new() { Id = 1, ISRC = "USAAA1111111" } }
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupAsync("query", CancellationToken.None);

        Assert.Contains(lookup.Evidence, route =>
            route.RouteKey == "qobuz:official-search" && route.Completed && !route.Exhausted);
    }

    [Fact]
    public async Task PageTwoCandidateIsDiscoveredAndNativeSearchBecomesExhausted()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack>
                {
                    Total = 2, Offset = offset,
                    Items = offset == 0
                        ? [new QobuzTrack { Id = 1, ISRC = "USAAA1111111", Title = "Unrelated" }]
                        : [new QobuzTrack { Id = 2, ISRC = "USBBB2222222", Title = "Wanted" }]
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupAsync("Wanted Artist", CancellationToken.None);

        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.Contains(tracks, track => track.Id == 2);
        Assert.Contains(apiClient.OfficialOffsets, offset => offset == 0);
        Assert.Contains(apiClient.OfficialOffsets, offset => offset == 1);
        var route = Assert.Single(lookup.Evidence.Where(entry => entry.RouteKey == "qobuz:official-search"));
        Assert.True(route.Completed);
        Assert.True(route.Exhausted);
    }

    [Fact]
    public async Task FailedPageTwoDoesNotClaimExhaustiveCoverage()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => offset == 0
                ? new QobuzTrackSearchResponse
                {
                    Tracks = new QobuzSearchList<QobuzTrack>
                    {
                        Total = 2, Offset = 0,
                        Items = [new QobuzTrack { Id = 1, ISRC = "USAAA1111111", Title = "First" }]
                    }
                }
                : throw new HttpRequestException("page 2 failed")
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupAsync("First Artist", CancellationToken.None);

        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.Contains(tracks, track => track.Id == 1);
        var route = Assert.Single(lookup.Evidence.Where(entry => entry.RouteKey == "qobuz:official-search"));
        Assert.False(route.Completed);
        Assert.False(route.Exhausted);
    }

    [Fact]
    public async Task MissingTotalOnLaterPageStaysUnexhausted()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset =>
            {
                var list = new QobuzSearchList<QobuzTrack>
                {
                    Offset = offset,
                    Items = [new QobuzTrack { Id = offset + 1, Title = "Track" }]
                };
                // Only the first page carries an authoritative total; omit it on the next page.
                if (offset == 0) list.Total = 2;
                return new QobuzTrackSearchResponse { Tracks = list };
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupAsync("Track Artist", CancellationToken.None);

        var route = Assert.Single(lookup.Evidence.Where(entry => entry.RouteKey == "qobuz:official-search"));
        Assert.True(route.Completed);
        Assert.False(route.Exhausted);
    }

    [Fact]
    public async Task ValidatedFirstPagePositiveStopsFurtherPagesAndSiblingRoutes()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack>
                {
                    Total = 100, Offset = offset,
                    Items = [new QobuzTrack { Id = 1, ISRC = "USAAA1111111", Title = "Wanted" }]
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupWithStopAsync("query", CancellationToken.None,
            items => items.Any(track => track.ISRC == "USAAA1111111"));

        Assert.Equal([0], apiClient.OfficialOffsets);
        Assert.Empty(apiClient.CatalogOffsets);
        Assert.Equal(0, apiClient.AutosuggestCalls);
        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.Contains(tracks, track => track.Id == 1);
        Assert.DoesNotContain(lookup.Evidence, route => route.RouteKey == "qobuz:catalog-search");
    }

    [Fact]
    public async Task LaterPagePositiveIsFoundAndStopsFurtherPages()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack>
                {
                    Total = 100, Offset = offset,
                    Items = offset == 0
                        ? [new QobuzTrack { Id = 1, ISRC = "USZZZ9999999" }]
                        : [new QobuzTrack { Id = 2, ISRC = "USAAA1111111" }]
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupWithStopAsync("query", CancellationToken.None,
            items => items.Any(track => track.ISRC == "USAAA1111111"));

        Assert.Equal([0, 1], apiClient.OfficialOffsets);
        Assert.Empty(apiClient.CatalogOffsets);
        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.Contains(tracks, track => track.Id == 2);
    }

    [Fact]
    public async Task UnmatchedRecordingStillConsumesEveryRequiredPageAndRoute()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack>
                {
                    Total = 3, Offset = offset,
                    Items = [new QobuzTrack { Id = offset + 1, ISRC = "USZZZ9999999" }]
                }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupWithStopAsync("query", CancellationToken.None,
            items => items.Any(track => track.ISRC == "USAAA1111111"));

        Assert.Equal([0, 1, 2], apiClient.OfficialOffsets);
        Assert.NotEmpty(apiClient.CatalogOffsets);
        Assert.Equal(1, apiClient.AutosuggestCalls);
        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.DoesNotContain(tracks, track => track.ISRC == "USAAA1111111");
    }

    [Fact]
    public async Task Real429OnFirstRouteStopsSiblingRoutesAndAnyFurtherPage()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialFailure = new HttpRequestException("HTTP 429 too many requests", null, HttpStatusCode.TooManyRequests)
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupWithStopAsync("query", CancellationToken.None,
            items => items.Any(track => track.ISRC == "USAAA1111111"));

        Assert.Equal([0], apiClient.OfficialOffsets);
        Assert.Empty(apiClient.CatalogOffsets);
        Assert.Equal(0, apiClient.AutosuggestCalls);
        var route = Assert.Single(lookup.Evidence.Where(entry => entry.RouteKey == "qobuz:official-search"));
        Assert.Equal("provider_rate_limited", route.FailureClass);
        Assert.Equal(429, route.HttpStatusCode);
    }

    [Fact]
    public async Task StoppedPaginationWithLaterPageFailureKeepsCandidatesButNotExhaustive()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => offset == 0
                ? new QobuzTrackSearchResponse
                {
                    Tracks = new QobuzSearchList<QobuzTrack>
                    {
                        Total = 3, Offset = 0,
                        Items = [new QobuzTrack { Id = 1, ISRC = "USOTHER11111", Title = "First" }]
                    }
                }
                : throw new HttpRequestException("HTTP 429 too many requests", null, HttpStatusCode.TooManyRequests)
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupWithStopAsync("query", CancellationToken.None,
            items => items.Any(track => track.ISRC == "USAAA1111111"));

        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.Contains(tracks, track => track.Id == 1);
        Assert.Equal([0, 1], apiClient.OfficialOffsets);
        Assert.Empty(apiClient.CatalogOffsets);
        Assert.Equal(0, apiClient.AutosuggestCalls);
        var route = Assert.Single(lookup.Evidence.Where(entry => entry.RouteKey == "qobuz:official-search"));
        Assert.False(route.Completed);
        Assert.False(route.Exhausted);
        Assert.Equal("provider_rate_limited", route.FailureClass);
    }

    [Fact]
    public async Task CancellationDuringPaginationPropagatesWithoutCompletingCoverage()
    {
        var gate = new TaskCompletionSource<QobuzTrackSearchResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var apiClient = new StubQobuzApiClient { PendingOfficial = gate.Task };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);
        using var cancellation = new CancellationTokenSource();

        var lookup = service.SearchTracksLookupWithStopAsync("query", cancellation.Token,
            items => items.Any(track => track.ISRC == "USAAA1111111"));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal([0], apiClient.OfficialOffsets);
    }

    [Fact]
    public async Task DeadlineDuringPaginationPreservesEarlierPagesAndRouteEvidence()
    {
        var apiClient = new StubQobuzApiClient
        {
            OfficialResponseFactory = offset => offset == 0
                ? new QobuzTrackSearchResponse
                {
                    Tracks = new QobuzSearchList<QobuzTrack>
                    {
                        Total = 10, Offset = 0,
                        Items = [new QobuzTrack { Id = 1, ISRC = "USAAA1111111" }]
                    }
                }
                : throw new OperationCanceledException("native deadline")
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchTracksLookupWithStopAsync("query", CancellationToken.None, null);

        var tracks = lookup.Value ?? throw new InvalidOperationException("Expected track results from the completed lookup.");
        Assert.Contains(tracks, track => track.Id == 1);
        var route = Assert.Single(lookup.Evidence.Where(entry => entry.RouteKey == "qobuz:official-search"));
        Assert.False(route.Completed);
        Assert.False(route.Exhausted);
    }

    [Fact]
    public async Task Native429RetryAfterSurvivesToEvidenceAndRetryDelay()
    {
        var handler = new RetryAfterHandler(TimeSpan.FromSeconds(45));
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://retryafter-{Guid.NewGuid():N}.qobuz.com")
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en" });
        var api = new DeezSpoTag.Integrations.Qobuz.QobuzApiClient(http,
            new MemoryCache(new MemoryCacheOptions()), options);
        var service = new QobuzMetadataService(api,
            new QobuzArtistService(api, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.FindTrackByIsrcLookupAsync("USCGH1697037", CancellationToken.None);

        Assert.Contains(lookup.Evidence, route =>
            route.HttpStatusCode == 429 && route.RetryAfterUtc.HasValue);
        Assert.NotNull(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetRetryAfterUtc(lookup.Failure));
        var delay = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.MinimumRetryDelay(lookup.Failure!);
        Assert.True(delay.HasValue && delay.Value > TimeSpan.Zero, "Native Retry-After must reach the retry schedule.");
    }

    private sealed class RetryAfterHandler(TimeSpan delta) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{}")
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(delta);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task QobuzOriginCooldownBlocksRedundantRequestsUntilDue()
    {
        var handler = new RetryAfterHandler(TimeSpan.FromMinutes(1));
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://cooldown-{Guid.NewGuid():N}.qobuz.com")
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test" });
        var api = new DeezSpoTag.Integrations.Qobuz.QobuzApiClient(http,
            new MemoryCache(new MemoryCacheOptions()), options);

        await Assert.ThrowsAsync<HttpRequestException>(() => api.SearchCatalogAsync("q", 20, 0, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => api.SearchCatalogAsync("q", 20, 0, CancellationToken.None));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task QobuzOrigin403CooldownBlocksRedundantRequestsUntilDue()
    {
        // A header-less 403 edge denial (Akamai "Access Denied") is an origin-wide refusal:
        // it must arm the same cooldown as a 429 so later items defer locally instead of
        // re-issuing doomed catalog searches until the retry budget burns out.
        var handler = new ForbiddenHandler();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://cooldown403-{Guid.NewGuid():N}.qobuz.com")
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test" });
        var api = new DeezSpoTag.Integrations.Qobuz.QobuzApiClient(http,
            new MemoryCache(new MemoryCacheOptions()), options);

        var first = await Assert.ThrowsAsync<HttpRequestException>(
            () => api.SearchCatalogAsync("q", 20, 0, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
        Assert.NotNull(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetRetryAfterUtc(first));
        Assert.Null(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetDeferredUntilUtc(first));

        var second = await Assert.ThrowsAsync<HttpRequestException>(
            () => api.SearchCatalogAsync("q", 20, 0, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
        Assert.True(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetDeferredUntilUtc(second) > DateTimeOffset.UtcNow);
    }

    private sealed class ForbiddenHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<HTML><HEAD><TITLE>Access Denied</TITLE></HEAD></HTML>")
            });
        }
    }

    [Fact]
    public void QobuzTrack_AllowsNullAlbumReleasedAt()
    {
        var track = JsonSerializer.Deserialize<QobuzTrack>("""
            {
              "id": 123,
              "title": "Example",
              "album": {
                "id": "album-id",
                "title": "Example Album",
                "released_at": null
              }
            }
            """);

        Assert.NotNull(track);
        Assert.NotNull(track.Album);
        Assert.Null(track.Album.ReleasedAt);
    }

    [Fact]
    public async Task FindTrackByIsrc_UsesExactCatalogSearchResult()
    {
        var expected = new QobuzTrack { Id = 41904271, ISRC = "USCGH1697037", Title = "Caroline" };
        var apiClient = new StubQobuzApiClient
        {
            CatalogResponse = new QobuzCatalogSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack> { Items = [expected] }
            }
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(
            apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options),
            options);

        var track = await service.FindTrackByISRC("USCGH1697037", CancellationToken.None);

        Assert.Same(expected, track);
    }

    [Fact]
    public async Task OfficialIsrcLookupUsesBareIdentifierAndFiltersReturnedIsrc()
    {
        var expected = new QobuzTrack { Id = 41904271, ISRC = "USCGH1697037", Title = "Caroline" };
        var apiClient = new StubQobuzApiClient();
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        await service.FindTrackByISRC("USCGH1697037", CancellationToken.None);

        Assert.Contains("USCGH1697037", apiClient.OfficialQueries);
        Assert.DoesNotContain(apiClient.OfficialQueries, query => query.Contains("isrc:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MalformedOrTruncatedSuccessIsNotCompletedEmpty()
    {
        static QobuzMetadataService Build(StubQobuzApiClient client)
        {
            var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
            return new QobuzMetadataService(client,
                new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        }

        static QobuzAutosuggestResponse EmptyAutosuggest() => new()
        {
            Tracks = JsonDocument.Parse("[]").RootElement.Clone()
        };

        // A clean HTTP 200 with no results list is not a completed negative.
        var missingRoot = new StubQobuzApiClient
        {
            OfficialResponse = new QobuzTrackSearchResponse(),
            CatalogResponse = new QobuzCatalogSearchResponse { Tracks = new QobuzSearchList<QobuzTrack>() },
            AutosuggestResponse = EmptyAutosuggest()
        };
        var missingLookup = await Build(missingRoot).FindTrackByIsrcLookupAsync("USCGH1697037", CancellationToken.None);
        Assert.Null(missingLookup.Value);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, missingLookup.Evidence));
        Assert.Contains(missingLookup.Evidence, evidence =>
            evidence.RouteKey == "qobuz:official-isrc" && !evidence.Completed);

        // A null document and a provider claiming results while returning none are unanswered too.
        var nullDocument = new StubQobuzApiClient
        {
            OfficialResponse = null,
            CatalogResponse = new QobuzCatalogSearchResponse { Tracks = new QobuzSearchList<QobuzTrack>() },
            AutosuggestResponse = EmptyAutosuggest()
        };
        var nullLookup = await Build(nullDocument).FindTrackByIsrcLookupAsync("USCGH1697037", CancellationToken.None);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, nullLookup.Evidence));

        var contradictory = new StubQobuzApiClient
        {
            OfficialResponse = new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack> { Total = 12, Items = new List<QobuzTrack>() }
            },
            CatalogResponse = new QobuzCatalogSearchResponse { Tracks = new QobuzSearchList<QobuzTrack>() },
            AutosuggestResponse = EmptyAutosuggest()
        };
        var contradictoryLookup = await Build(contradictory).FindTrackByIsrcLookupAsync("USCGH1697037", CancellationToken.None);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, contradictoryLookup.Evidence));

        // Valid empty arrays with provider total 0 may still complete an absent lookup.
        var validEmpty = new StubQobuzApiClient
        {
            OfficialResponse = new QobuzTrackSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack> { Total = 0, Items = new List<QobuzTrack>() }
            },
            CatalogResponse = new QobuzCatalogSearchResponse
            {
                Tracks = new QobuzSearchList<QobuzTrack> { Total = 0, Items = new List<QobuzTrack>() }
            },
            AutosuggestResponse = EmptyAutosuggest()
        };
        var emptyLookup = await Build(validEmpty).FindTrackByIsrcLookupAsync("USCGH1697037", CancellationToken.None);
        Assert.Null(emptyLookup.Value);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, emptyLookup.Evidence));
    }

    [Fact]
    public async Task SuccessfulSourcesDoNotEraseRequiredSiblingFailure()
    {
        var apiClient = new StubQobuzApiClient
        {
            CatalogFailure = new HttpRequestException("throttled", null, HttpStatusCode.TooManyRequests)
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.FindTrackByIsrcLookupAsync("USCGH1697037", CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.Contains(lookup.Evidence, evidence =>
            evidence.RouteKey == "qobuz:catalog-isrc" && !evidence.Completed && evidence.HttpStatusCode == 429);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
    }

    [Fact]
    public async Task AlbumFailureRelevanceUsesSourceAlbumEvidence()
    {
        static QobuzMetadataService Build(StubQobuzApiClient client)
        {
            var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
            return new QobuzMetadataService(client,
                new QobuzArtistService(client, new MemoryCache(new MemoryCacheOptions()), options), options);
        }
        static StubQobuzApiClient BuildClient() => new()
        {
            AlbumResponse = new QobuzAlbumSearchResponse
            {
                Albums = new QobuzSearchList<QobuzAlbum>
                {
                    Items = [new QobuzAlbum { Id = "blocked", Title = "Krismas Imefika",
                        Artists = [new QobuzArtist { Name = "1000hills Music" }],
                        Url = "https://www.qobuz.com/fr-fr/album/blocked/blocked" }]
                }
            },
            AlbumPageTracksFactory = _ => Task.FromException<List<QobuzTrack>>(
                new HttpRequestException("Access Denied", null, HttpStatusCode.Forbidden))
        };

        var unrelated = await Build(BuildClient()).SearchAlbumTracksLookupAsync(
            "1000hills Music Anajua Jina Langu", CancellationToken.None,
            "Anajua Jina Langu", "1000hills Music");
        var matching = await Build(BuildClient()).SearchAlbumTracksLookupAsync(
            "Caribbean Reggae Rockers Hot Reggae Nights", CancellationToken.None,
            "Krismas Imefika", "1000hills Music");

        // Exploratory HTML album pages are optional discovery even when their album metadata
        // matches the source: they have no native paging proof. Required unresolved evidence
        // is recorded only when a plausible track candidate needs page verification.
        Assert.False(Assert.Single(unrelated.Evidence.Where(e => e.RouteKey.StartsWith("qobuz:album-page", StringComparison.Ordinal))).RequiredForNegative);
        Assert.False(Assert.Single(matching.Evidence.Where(e => e.RouteKey.StartsWith("qobuz:album-page", StringComparison.Ordinal))).RequiredForNegative);
    }

    [Fact]
    public async Task FirstAlbumPageFailureDoesNotHideLaterValidRecording()
    {
        var valid = new QobuzTrack { Id = 777, ISRC = "USUM72409025", Title = "MUTT" };
        var apiClient = new StubQobuzApiClient
        {
            AlbumResponse = new QobuzAlbumSearchResponse
            {
                Albums = new QobuzSearchList<QobuzAlbum>
                {
                    Items =
                    [
                        new QobuzAlbum { Id = "blocked", Title = "Noisy", Url = "https://www.qobuz.com/fr-fr/album/noisy/blocked" },
                        new QobuzAlbum { Id = "good", Title = "MUTT", Url = "https://www.qobuz.com/us-en/album/mutt/good" }
                    ]
                }
            },
            AlbumPageTracksFactory = url => url.Contains("/fr-fr/", StringComparison.Ordinal)
                ? Task.FromException<List<QobuzTrack>>(new HttpRequestException("Access Denied", null, HttpStatusCode.Forbidden))
                : Task.FromResult(new List<QobuzTrack> { valid })
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options), options);

        var lookup = await service.SearchAlbumTracksLookupAsync("Leon Thomas MUTT", CancellationToken.None);

        Assert.Equal(777, Assert.Single(lookup.Value!).Id);
        Assert.Contains(lookup.Evidence, evidence =>
            evidence.RouteKey == "qobuz:album-page:blocked" && !evidence.Completed && evidence.HttpStatusCode == 403);
        Assert.Contains(lookup.Evidence, evidence => evidence.RouteKey == "qobuz:album-page:good" && evidence.Completed);
    }

    [Fact]
    public async Task QobuzApiClient_ParsesAlbumPageTrackMetadata()
    {
        using var client = new HttpClient(new StubHttpMessageHandler("""
<div class="track" data-track="390061370" data-status="paused" data-duration="300"
     data-track-v2="{&quot;item_name&quot;:&quot;Moyo&quot;,&quot;item_id&quot;:390061370,&quot;price&quot;:0.95,&quot;item_brand&quot;:&quot;Lony Bway&quot;,&quot;item_category&quot;:&quot;Seven&quot;,&quot;item_variant_max&quot;:&quot;44.1Khz - 16-bits&quot;,&quot;quantity&quot;:&quot;1&quot;}">
    <span class="track__item track__item--duration">00:02:35</span>
</div>
"""));
        var apiClient = new QobuzApiClient(
            client,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", BaseUrl = $"https://origin-{Guid.NewGuid():N}.qobuz.com", AppId = "test" }));

        var tracks = await apiClient.GetAlbumPageTracksAsync(
            "https://www.qobuz.com/us-en/album/seven-lony-bway/wn2l81itwnrgk",
            CancellationToken.None);

        var track = Assert.Single(tracks);
        Assert.Equal(390061370, track.Id);
        Assert.Equal("Moyo", track.Title);
        Assert.Equal(155, track.Duration);
        Assert.Equal("Lony Bway", track.Performer?.Name);
        Assert.Equal("Seven", track.Album?.Title);
        Assert.Equal(16, track.MaximumBitDepth);
        Assert.Equal(44.1, track.MaximumSamplingRate);
    }

    [Fact]
    public async Task SearchTracksAutosuggest_ParsesAlbumAndArtistMetadata()
    {
        var apiClient = new StubQobuzApiClient
        {
            AutosuggestResponse = BuildAutosuggestResponse()
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(
            apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options),
            options);

        var tracks = await service.SearchTracksAutosuggest("Daft Punk Discovery", "us-en", CancellationToken.None);

        var track = Assert.Single(tracks);
        Assert.Equal(99112233, track.Id);
        Assert.Equal("Harder, Better, Faster, Stronger", track.Title);
        Assert.Equal("GBDUW0000059", track.ISRC);
        Assert.Equal(224, track.Duration);
        Assert.Equal(101, track.Performer?.Id);
        Assert.Equal("Daft Punk", track.Performer?.Name);
        Assert.Equal("alb-1", track.Album?.Id);
        Assert.Equal("Discovery", track.Album?.Title);
        Assert.Equal(101, track.Album?.Artists[0].Id);
        Assert.Equal("Daft Punk", track.Album?.Artists[0].Name);
    }

    [Fact]
    public async Task SearchTracksAutosuggest_ParsesArrayShape()
    {
        var apiClient = new StubQobuzApiClient
        {
            AutosuggestResponse = BuildArrayAutosuggestResponse()
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(
            apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options),
            options);

        var tracks = await service.SearchTracksAutosuggest("False 9 Freestyle Breeder LW", "us-en", CancellationToken.None);

        var track = Assert.Single(tracks);
        Assert.Equal(388061043, track.Id);
        Assert.Equal("False 9 Freestyle", track.Title);
        Assert.Equal("Breeder LW", track.Performer?.Name);
        Assert.Equal("False 9 Freestyle", track.Album?.Title);
    }

    [Fact]
    public async Task SearchTracks_AddsSingleTrackAlbumFromCatalogSearch()
    {
        var apiClient = new StubQobuzApiClient
        {
            CatalogResponse = new QobuzCatalogSearchResponse
            {
                Albums = new QobuzSearchList<QobuzAlbum>
                {
                    Items =
                    [
                        new QobuzAlbum
                        {
                            Id = "b2qy6awwmy7kh",
                            QobuzId = 388061042,
                            Title = "False 9 Freestyle",
                            Duration = 216,
                            TracksCount = 1,
                            Url = "https://www.qobuz.com/us-en/album/false-9-freestyle-breeder-lw/b2qy6awwmy7kh",
                            Artists = [new QobuzArtist { Id = 3984203, Name = "Breeder LW" }]
                        }
                    ]
                }
            },
            AlbumPageTrackIds = [388061043]
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(
            apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options),
            options);

        var tracks = await service.SearchTracks("False 9 Freestyle Breeder LW", CancellationToken.None);

        var track = Assert.Single(tracks);
        Assert.Equal(388061043, track.Id);
        Assert.Equal("False 9 Freestyle", track.Title);
        Assert.Equal("Breeder LW", track.Performer?.Name);
        Assert.Equal(216, track.Duration);
    }

    [Fact]
    public async Task SearchAlbumTracks_ExpandsMultiTrackAlbumPageTracksFromAlbumSearch()
    {
        var apiClient = new StubQobuzApiClient
        {
            AlbumResponse = new QobuzAlbumSearchResponse
            {
                Albums = new QobuzSearchList<QobuzAlbum>
                {
                    Items =
                    [
                        new QobuzAlbum
                        {
                            Id = "wn2l81itwnrgk",
                            Title = "Seven",
                            TracksCount = 7,
                            Url = "https://www.qobuz.com/us-en/album/seven-lony-bway/wn2l81itwnrgk",
                            Artists = [new QobuzArtist { Name = "Lony Bway" }]
                        }
                    ]
                }
            },
            AlbumPageTracks =
            [
                new QobuzTrack
                {
                    Id = 390061370,
                    Title = "Moyo",
                    Duration = 155,
                    Performer = new QobuzArtist { Name = "Lony Bway" },
                    Album = new QobuzAlbum { Title = "Seven" }
                }
            ]
        };
        var options = Options.Create(new QobuzApiConfig { SearchAppSecret = "test-secret", DefaultStore = "us-en" });
        var service = new QobuzMetadataService(
            apiClient,
            new QobuzArtistService(apiClient, new MemoryCache(new MemoryCacheOptions()), options),
            options);

        var tracks = await service.SearchAlbumTracks("Lony Bway Seven", CancellationToken.None);

        var track = Assert.Single(tracks);
        Assert.Equal(390061370, track.Id);
        Assert.Equal("Moyo", track.Title);
        Assert.Equal("Lony Bway", track.Performer?.Name);
        Assert.Equal("Seven", track.Album?.Title);
        Assert.Equal(7, track.Album?.TracksCount);
    }

    private static QobuzAutosuggestResponse BuildAutosuggestResponse()
    {
        using var document = JsonDocument.Parse("""
{
  "query": "Daft Punk Discovery",
  "tracks": {
    "items": [
      {
        "id": 99112233,
        "title": "Harder, Better, Faster, Stronger",
        "duration": 224,
        "isrc": "GBDUW0000059",
        "maximum_bit_depth": 24,
        "maximum_sampling_rate": 96,
        "hires": true,
        "performer": { "id": 101, "name": "Daft Punk" },
        "album": {
          "id": "alb-1",
          "title": "Discovery",
          "maximum_bit_depth": 24,
          "maximum_sampling_rate": 96,
          "hires": true,
          "streamable": true,
          "downloadable": true,
          "purchasable": true,
          "artist": { "id": 101, "name": "Daft Punk" }
        }
      }
    ]
  }
}
""");
        return new QobuzAutosuggestResponse
        {
            Query = "Daft Punk Discovery",
            Tracks = document.RootElement.GetProperty("tracks").Clone()
        };
    }

    private static QobuzAutosuggestResponse BuildArrayAutosuggestResponse()
    {
        using var document = JsonDocument.Parse("""
{
  "query": "False 9 Freestyle Breeder LW",
  "tracks": [
    {
      "id": 388061043,
      "title": "False 9 Freestyle",
      "duration": 216,
      "artist": "Breeder LW",
      "album": "False 9 Freestyle"
    }
  ]
}
""");
        return new QobuzAutosuggestResponse
        {
            Query = "False 9 Freestyle Breeder LW",
            Tracks = document.RootElement.GetProperty("tracks").Clone()
        };
    }

    private sealed class StubQobuzApiClient : IQobuzApiClient
    {
        public List<string> OfficialQueries { get; } = new();
        public List<int> OfficialOffsets { get; } = new();
        public List<int> CatalogOffsets { get; } = new();
        public int AutosuggestCalls { get; private set; }
        public Func<int, QobuzTrackSearchResponse?>? OfficialResponseFactory { get; init; }
        public Func<int, QobuzCatalogSearchResponse?>? CatalogResponseFactory { get; init; }
        public Exception? OfficialFailure { get; init; }
        public Task<QobuzTrackSearchResponse?>? PendingOfficial { get; init; }
        public Exception? CatalogFailure { get; init; }
        public Exception? AutosuggestFailure { get; init; }
        // Valid HTTP 200 empty payloads by default: a missing document is injected explicitly
        // by the malformed-response regression rather than being the fake's implicit state.
        public QobuzAutosuggestResponse? AutosuggestResponse { get; init; } = new()
        {
            Tracks = JsonDocument.Parse("[]").RootElement.Clone()
        };
        public QobuzCatalogSearchResponse? CatalogResponse { get; init; } = new()
        {
            Tracks = new QobuzSearchList<QobuzTrack>()
        };
        public QobuzTrackSearchResponse? OfficialResponse { get; init; } = new()
        {
            Tracks = new QobuzSearchList<QobuzTrack>()
        };
        public QobuzAlbumSearchResponse? AlbumResponse { get; init; } = new()
        {
            Albums = new QobuzSearchList<QobuzAlbum>()
        };
        public List<int> AlbumPageTrackIds { get; init; } = new();
        public List<QobuzTrack> AlbumPageTracks { get; init; } = new();
        public Func<string, Task<List<QobuzTrack>>>? AlbumPageTracksFactory { get; init; }

        public Task<QobuzAutosuggestResponse?> SearchAutosuggestAsync(
            string store,
            string query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AutosuggestCalls++;
            return AutosuggestFailure is null ? Task.FromResult(AutosuggestResponse)
                : Task.FromException<QobuzAutosuggestResponse?>(AutosuggestFailure);
        }

        public Task<QobuzCatalogSearchResponse?> SearchCatalogAsync(
            string query,
            int limit,
            int offset,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CatalogOffsets.Add(offset);
            if (CatalogFailure is not null) return Task.FromException<QobuzCatalogSearchResponse?>(CatalogFailure);
            return Task.FromResult(CatalogResponseFactory is null ? CatalogResponse : CatalogResponseFactory(offset));
        }

        public Task<List<int>> GetAlbumPageTrackIdsAsync(string albumUrl, CancellationToken cancellationToken)
        {
            return Task.FromResult(AlbumPageTrackIds);
        }

        public Task<List<QobuzTrack>> GetAlbumPageTracksAsync(string albumUrl, CancellationToken cancellationToken)
        {
            return AlbumPageTracksFactory is null ? Task.FromResult(AlbumPageTracks) : AlbumPageTracksFactory(albumUrl);
        }

        public Task<QobuzArtist?> GetArtistAsync(int artistId, string store, int offset, int limit, CancellationToken cancellationToken)
        {
            return Task.FromResult<QobuzArtist?>(null);
        }

        public Task<QobuzTrackSearchResponse?> SearchTracksAsync(
            string query,
            int limit,
            int offset,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OfficialQueries.Add(query);
            OfficialOffsets.Add(offset);
            if (PendingOfficial != null) return PendingOfficial.WaitAsync(cancellationToken);
            if (OfficialFailure is not null) return Task.FromException<QobuzTrackSearchResponse?>(OfficialFailure);
            return Task.FromResult(OfficialResponseFactory is null ? OfficialResponse : OfficialResponseFactory(offset));
        }

        public Task<QobuzAlbumSearchResponse?> SearchAlbumsAsync(
            string query,
            int limit,
            int offset,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(AlbumResponse);
        }

        public Task<QobuzArtistSearchResponse?> SearchArtistsAsync(
            string query,
            int limit,
            int offset,
            CancellationToken cancellationToken)
        {
            return Task.FromResult<QobuzArtistSearchResponse?>(null);
        }

        public Task<QobuzTrack?> GetTrackAsync(int trackId, CancellationToken cancellationToken)
        {
            return Task.FromResult<QobuzTrack?>(null);
        }
    }

    [Fact]
    public async Task QobuzOriginCapsConcurrentCatalogueRequests()
    {
        var handler = new ConcurrencyHandler();
        using var http = new HttpClient(handler);
        var options = Options.Create(new QobuzApiConfig
        {
            AppId = "test",
            SearchAppSecret = "test-secret",
            BaseUrl = $"https://qobuz-concurrency-{Guid.NewGuid():N}.test"
        });
        var api = new DeezSpoTag.Integrations.Qobuz.QobuzApiClient(
            http, new MemoryCache(new MemoryCacheOptions()), options);

        var tasks = Enumerable.Range(0, 8)
            .Select(index => api.SearchTracksAsync($"query-{index}", 20, 0, CancellationToken.None))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(8, handler.Calls);
        Assert.InRange(handler.MaxConcurrent, 1, 4);
    }

    private sealed class ConcurrencyHandler : HttpMessageHandler
    {
        private int _current;
        private int _max;
        public int Calls;

        public int MaxConcurrent => Volatile.Read(ref _max);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _current);
            Interlocked.Increment(ref Calls);
            int seen;
            do
            {
                seen = Volatile.Read(ref _max);
            }
            while (now > seen && Interlocked.CompareExchange(ref _max, now, seen) != seen);
            try
            {
                await Task.Delay(25, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"tracks":{"total":0,"items":[]}}""")
                };
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }

    private sealed class StubHttpMessageHandler(string html) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html)
            });
        }
    }

}
