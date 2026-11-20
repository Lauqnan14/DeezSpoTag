using System;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Plex;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PlexApiClientTimeoutHandlingTest
{
    [Fact]
    public async Task GetLibraryTracksAsync_DoesNotTreatTimeoutAsAnEmptyLibrary()
    {
        using var httpClient = new HttpClient(new TimeoutHandler());
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetLibraryTracksAsync("http://plex.local", "token", "1"));
    }

    [Fact]
    public async Task SearchTracksAsync_ReturnsEmpty_WhenRequestTimesOut()
    {
        using var httpClient = new HttpClient(new TimeoutHandler());
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        var result = await client.SearchTracksAsync(
            "http://plex.local:32400",
            "token",
            "kendrick lamar",
            CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task SearchTracksAsync_Throws_WhenCallerCancellationIsRequested()
    {
        using var httpClient = new HttpClient(new CancellationAwareHandler());
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await client.SearchTracksAsync(
                "http://plex.local:32400",
                "token",
                "kendrick lamar",
                cts.Token));
    }

    [Fact]
    public async Task LockArtistArtworkAsync_SetsThumbAndArtLockedFlags()
    {
        using var handler = new CaptureRequestHandler();
        using var httpClient = new HttpClient(handler);
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        var locked = await client.LockArtistArtworkAsync(
            "http://plex.local:32400",
            "token",
            "7",
            "1234",
            lockPoster: true,
            lockBackground: true,
            CancellationToken.None);

        Assert.True(locked);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Put, handler.LastRequest!.Method);
        var uri = handler.LastRequest.RequestUri!.ToString();
        Assert.Contains("/library/sections/7/all", uri, StringComparison.Ordinal);
        Assert.Contains("type=8", uri, StringComparison.Ordinal);
        Assert.Contains("id=1234", uri, StringComparison.Ordinal);
        Assert.Contains("thumb.locked=1", uri, StringComparison.Ordinal);
        Assert.Contains("art.locked=1", uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshMetadataAsync_RefreshesSpecificMetadataRatingKey()
    {
        using var handler = new CaptureRequestHandler();
        using var httpClient = new HttpClient(handler);
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        var refreshed = await client.RefreshMetadataAsync(
            "http://plex.local:32400",
            "token",
            "album-123",
            CancellationToken.None);

        Assert.True(refreshed);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Put, handler.LastRequest!.Method);
        var uri = handler.LastRequest.RequestUri!.ToString();
        Assert.Contains("/library/metadata/album-123/refresh", uri, StringComparison.Ordinal);
        Assert.DoesNotContain("/library/sections/", uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetMetadataParentKeysAsync_ReadsAlbumAndArtistRatingKeys()
    {
        using var httpClient = new HttpClient(new XmlHandler(
            "<MediaContainer><Track ratingKey=\"track-1\" parentRatingKey=\"album-1\" grandparentRatingKey=\"artist-1\" /></MediaContainer>"));
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        var parentKeys = await client.GetMetadataParentKeysAsync(
            "http://plex.local:32400",
            "token",
            "track-1",
            CancellationToken.None);

        Assert.Equal("album-1", parentKeys.AlbumRatingKey);
        Assert.Equal("artist-1", parentKeys.ArtistRatingKey);
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new TaskCanceledException("The request timed out.");
        }
    }

    private sealed class CancellationAwareHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task RefreshLibrarySectionAsync_SendsEncodedPathWithinSelectedSection()
    {
        using var handler = new CaptureRequestHandler();
        using var httpClient = new HttpClient(handler);
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        var refreshed = await client.RefreshLibrarySectionAsync(
            "http://plex.local:32400", "tok en", "7", "/music/Artist's Album", CancellationToken.None);

        Assert.True(refreshed);
        var url = handler.LastRequest!.RequestUri!.ToString();
        Assert.Contains("/library/sections/7/refresh", url, StringComparison.Ordinal);
        Assert.Contains("force=1", url, StringComparison.Ordinal);
        var query = new Uri(url).Query.TrimStart('?').Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair.Length > 1 ? pair[1] : string.Empty);
        Assert.Equal("/music/Artist's Album", Uri.UnescapeDataString(query["path"]));
        Assert.Equal("tok en", Uri.UnescapeDataString(query["X-Plex-Token"]));
        Assert.DoesNotContain("/all", url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("music/Artist")]
    [InlineData("/music/../private")]
    [InlineData("/")]
    public async Task RefreshLibrarySectionAsync_RejectsInvalidDirectory(string path)
    {
        using var handler = new CaptureRequestHandler();
        using var httpClient = new HttpClient(handler);
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        Assert.False(await client.RefreshLibrarySectionAsync(
            "http://plex.local:32400", "token", "7", path, CancellationToken.None));
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task GetLibrarySectionsAsync_RetainsDistinctLocationRoots()
    {
        const string xml = """
            <MediaContainer size="2">
              <Directory key="7" type="artist" title="Music" refreshing="0">
                <Location path="/music"/>
                <Location path="/music2"/>
                <Location path="/music"/>
              </Directory>
              <Directory key="8" type="movie" title="Films"/>
            </MediaContainer>
            """;
        using var httpClient = new HttpClient(new XmlHandler(xml));
        var client = new PlexApiClient(NullLogger<PlexApiClient>.Instance, httpClient);

        var sections = await client.GetLibrarySectionsAsync("http://plex.local:32400", "token", CancellationToken.None);

        var music = Assert.Single(sections, section => section.Key == "7");
        Assert.Equal(new[] { "/music", "/music2" }, music.Locations);
        Assert.Empty(sections.Single(section => section.Key == "8").Locations);
    }

    private sealed class CaptureRequestHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class XmlHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml)
            });
        }
    }
}
