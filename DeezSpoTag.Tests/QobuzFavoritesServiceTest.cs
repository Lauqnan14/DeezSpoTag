using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Favorites;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class QobuzFavoritesServiceTest
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1000, 100)]
    public async Task GetFavoritesAsync_UsesNativeEndpointsHeadersMappingAndLimitClamp(int limit, int expectedCount)
    {
        var root = NewRoot();
        try
        {
            var handler = new FavoritesHandler("success");
            var service = await CreateServiceAsync(root, handler);

            var result = await service.GetFavoritesAsync(limit, CancellationToken.None);

            Assert.True(result.Available);
            Assert.Equal(expectedCount, result.Tracks.Count);
            Assert.Equal(expectedCount, result.Albums.Count);
            Assert.Equal(expectedCount, result.Playlists.Count);
            Assert.Equal("1", result.Tracks[0].Id);
            Assert.Equal("track", result.Tracks[0].Type);
            Assert.Equal("Artist 1", result.Tracks[0].Subtitle);
            Assert.Equal(180000, result.Tracks[0].DurationMs);
            Assert.Equal("album", result.Albums[0].Type);
            Assert.Equal("playlist", result.Playlists[0].Type);
            Assert.Equal("Owner 1", result.Playlists[0].Subtitle);
            Assert.Equal(3, handler.Requests.Count);
            Assert.All(handler.Requests, request =>
            {
                Assert.Equal("app-id", request.AppId);
                Assert.Equal("user-token", request.Token);
                Assert.Contains("limit=50", request.Url, StringComparison.Ordinal);
                Assert.Contains("offset=0", request.Url, StringComparison.Ordinal);
            });
            Assert.Contains(handler.Requests, request => request.Url.Contains("type=tracks", StringComparison.Ordinal));
            Assert.Contains(handler.Requests, request => request.Url.Contains("type=albums", StringComparison.Ordinal));
            Assert.Contains(handler.Requests, request => request.Url.Contains("playlist/getUserPlaylists", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GetFavoritesAsync_NoCredentialsReturnsUnavailableWithoutHttp()
    {
        var root = NewRoot();
        try
        {
            var handler = new FavoritesHandler("success");
            var service = await CreateServiceAsync(root, handler, credentials: false);

            var result = await service.GetFavoritesAsync(10, CancellationToken.None);

            Assert.False(result.Available);
            Assert.Equal("Qobuz account not connected.", result.Message);
            Assert.Empty(handler.Requests);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GetFavoritesAsync_HttpFailureReturnsEmptySectionsRatherThanThrowing()
    {
        var root = NewRoot();
        try
        {
            var handler = new FavoritesHandler("http-error");
            var service = await CreateServiceAsync(root, handler);

            var result = await service.GetFavoritesAsync(10, CancellationToken.None);

            Assert.True(result.Available);
            Assert.Empty(result.Tracks);
            Assert.Empty(result.Albums);
            Assert.Empty(result.Playlists);
            Assert.Equal(3, handler.Requests.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GetFavoritesAsync_MalformedJsonReturnsUnavailable()
    {
        var root = NewRoot();
        try
        {
            var handler = new FavoritesHandler("malformed");
            var service = await CreateServiceAsync(root, handler);

            var result = await service.GetFavoritesAsync(10, CancellationToken.None);

            Assert.False(result.Available);
            Assert.Equal("Qobuz favorites unavailable.", result.Message);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GetFavoritesAsync_CallerCancellationPropagates()
    {
        var root = NewRoot();
        try
        {
            var handler = new FavoritesHandler("cancel");
            var service = await CreateServiceAsync(root, handler);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.GetFavoritesAsync(10, cancellation.Token));
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task<QobuzFavoritesService> CreateServiceAsync(
        string root,
        HttpMessageHandler handler,
        bool credentials = true)
    {
        if (credentials)
        {
            var authDirectory = Path.Join(root, "Data", "autotag");
            Directory.CreateDirectory(authDirectory);
            await File.WriteAllTextAsync(Path.Join(authDirectory, "qobuz.json"), JsonSerializer.Serialize(new
            {
                appId = "app-id",
                authToken = "user-token",
                country = "US"
            }));
        }

        var environment = new TestWebHostEnvironment(root);
        var auth = new PlatformAuthService(
            environment,
            NullLogger<PlatformAuthService>.Instance,
            new EphemeralDataProtectionProvider());
        var connections = new PlatformSyncConnectionProvider(auth);
        return new QobuzFavoritesService(
            new HttpClient(handler, disposeHandler: false),
            connections,
            NullLogger<QobuzFavoritesService>.Instance);
    }

    private static string NewRoot()
    {
        var root = Path.Join(Path.GetTempPath(), "qobuz-favorites-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed record CapturedRequest(string Url, string AppId, string Token);

    private sealed class FavoritesHandler(string mode) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(new CapturedRequest(
                url,
                string.Join(",", request.Headers.GetValues("x-app-id")),
                string.Join(",", request.Headers.GetValues("X-User-Auth-Token"))));
            if (mode == "cancel") throw new OperationCanceledException(cancellationToken);
            if (mode == "http-error")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (mode == "malformed")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") });
            }

            var isPlaylist = url.Contains("playlist/getUserPlaylists", StringComparison.Ordinal);
            var isTrack = url.Contains("type=tracks", StringComparison.Ordinal);
            var items = Enumerable.Range(1, 101).Select(index => isPlaylist
                ? (object)new { id = index, name = $"Playlist {index}", owner = new { name = $"Owner {index}" } }
                : isTrack
                    ? new { id = index, name = $"Track {index}", performer = new { name = $"Artist {index}" }, duration = 180 }
                    : new { id = index, name = $"Album {index}", artist = new { name = $"Artist {index}" } }).ToArray();
            var payload = JsonSerializer.Serialize(new { items });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }

    private sealed class TestWebHostEnvironment(string root) : IWebHostEnvironment, IAppDataRootOverride
    {
        public string AppDataRoot { get; } = Path.Join(root, "Data");
        public string ApplicationName { get; set; } = "tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.Join(root, "wwwroot");
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
