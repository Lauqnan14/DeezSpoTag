using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class ArtistMetadataExtractionCallerTest
{
    [Theory]
    [InlineData("RØMANS", "ROMANS", true)]
    [InlineData("Straße", "STRASSE", true)]
    [InlineData("", "ROMANS", false)]
    [InlineData("Adele", "Alicia Keys", false)]
    public void SpotifyCanonicalFallback_UsesSharedArtistNormalizer(string candidate, string target, bool expected)
    {
        var method = typeof(SpotifyArtistService).GetMethod(
            "IsCanonicalArtistNameEquivalent", BindingFlags.Static | BindingFlags.NonPublic)!;
        var actual = (bool)method.Invoke(null, [candidate, new[] { target }])!;

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void SpotifyAliasTargets_PreserveSharedConnectorAndCanonicalVariants()
    {
        var method = typeof(SpotifyArtistService).GetMethod(
            "BuildArtistAliasTargets", BindingFlags.Static | BindingFlags.NonPublic)!;

        var targets = Assert.IsType<HashSet<string>>(method.Invoke(null, ["RØMANS"])!);

        Assert.Contains("ROMANS", targets, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("RØMANS", targets, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void SpotifyShazamScoring_UsesSharedWhitespaceNormalizer()
    {
        var track = new SpotifyTrackSummary(
            "track-1", "Song - Live", "Artist Name", "Album", 180000,
            "https://open.spotify.com/track/track-1", null, "USABC1234567");
        var method = typeof(SpotifyArtistService).GetMethod(
            "ScoreShazamMetadataCandidate", BindingFlags.Static | BindingFlags.NonPublic)!;

        var score = (int)method.Invoke(null, [track, "usabc1234567", "song live", "artist name"])!;

        Assert.Equal(11_500, score);
    }

    [Fact]
    public void SpotifyAlbumMerge_UsesSharedWhitespaceNormalizerWithoutIds()
    {
        var primary = new List<SpotifyAlbum>
        {
            new("", "Album - Deluxe", null, "album", 0, [], null)
        };
        var fallback = new List<SpotifyAlbum>
        {
            new("", "Album Deluxe", "2024-02-03", "album", 12, [], "https://open.spotify.com/album/fallback")
        };
        var method = typeof(SpotifyArtistService).GetMethod("MergeAlbums", BindingFlags.Static | BindingFlags.NonPublic)!;

        var merged = Assert.IsType<List<SpotifyAlbum>>(method.Invoke(null, [primary, fallback]));

        var album = Assert.Single(merged);
        Assert.Equal("2024-02-03", album.ReleaseDate);
        Assert.Equal(12, album.TotalTracks);
        Assert.Equal("https://open.spotify.com/album/fallback", album.SourceUrl);
    }

    [Fact]
    public void SpotifyTopTracks_FillMissingReleaseDateByNormalizedAlbumName()
    {
        var page = new SpotifyArtistHydratedPage(
            new SpotifyArtistOverview(
                "artist-1", "Artist", null, null, [], null, [], "https://open.spotify.com/artist/artist-1",
                null, null, "all"),
            new SpotifyArtistExtras(null, null, null, null),
            new List<SpotifyTrackSummary>
            {
                new("track-1", "Song", "Artist", "Album - Deluxe", 180000,
                    "https://open.spotify.com/track/track-1", null, null)
            },
            new List<SpotifyRelatedArtist>(),
            new List<SpotifyAlbumSummary>(),
            new List<SpotifyAlbumSummary>());
        var method = typeof(SpotifyArtistService).GetMethod("BuildArtistTopTracks", BindingFlags.Static | BindingFlags.NonPublic)!;

        var tracks = Assert.IsType<List<SpotifyTrack>>(method.Invoke(null,
            [page, new List<SpotifyAlbum> { new("", "Album Deluxe", "2024-02-03", "album", 12, [], null) }, "Artist"]));

        Assert.Equal("2024-02-03", Assert.Single(tracks).ReleaseDate);
    }

    [Fact]
    public async Task SpotifyFolderRewrite_NormalizationOnlyDifferenceDoesNotTouchLibrary()
    {
        var handler = new CanonicalArtistHandler();
        var pathfinder = CreatePathfinder(handler);
        var service = (SpotifyArtistService)RuntimeHelpers.GetUninitializedObject(typeof(SpotifyArtistService));
        typeof(SpotifyArtistService).GetField("_pathfinderMetadataClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, pathfinder);
        typeof(SpotifyArtistService).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, NullLogger<SpotifyArtistService>.Instance);
        var method = typeof(SpotifyArtistService).GetMethod(
            "TryRewriteArtistFoldersToCanonicalNameAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)method.Invoke(service, [1L, "Library-Artist", "0000000000000000000001", CancellationToken.None])!;

        Assert.True(handler.Calls > 0);
    }

    [Fact]
    public void MetadataRequestOverrides_ApplyOnlySuppliedOptionalPreferences()
    {
        var tracked = new MetadataUpdaterTrackedArtist
        {
            IncludeAvatar = false, IncludeBackground = true, IncludeBio = false,
            IncludePopularSongs = true, OcrTextArtBlockingEnabled = false, SaveArtistFolderImage = true
        };
        var request = new MetadataUpdaterRunRequest
        {
            IncludeAvatar = true, IncludeBackground = null, IncludeBio = true,
            IncludePopularSongs = null, OcrTextArtBlockingEnabled = true, SaveArtistFolderImage = false
        };
        var method = typeof(ArtistMetadataUpdaterService).GetMethod(
            "ApplyRequestOverrides", BindingFlags.Static | BindingFlags.NonPublic)!;

        method.Invoke(null, [tracked, request, 17]);

        Assert.True(tracked.IncludeAvatar);
        Assert.True(tracked.IncludeBackground);
        Assert.True(tracked.IncludeBio);
        Assert.True(tracked.IncludePopularSongs);
        Assert.True(tracked.OcrTextArtBlockingEnabled);
        Assert.False(tracked.SaveArtistFolderImage);
        Assert.Equal(17, tracked.IntervalDays);
    }

    [Fact]
    public void MetadataSeeding_AppliesOnlySuppliedOptionalPreferences()
    {
        var state = new MetadataUpdaterState();
        var tracked = new MetadataUpdaterTrackedArtist
        {
            ArtistId = 7, ArtistName = "Before", IncludeAvatar = false, IncludeBackground = false,
            IncludeBio = true, IncludePopularSongs = false, OcrTextArtBlockingEnabled = false,
            SaveArtistFolderImage = true
        };
        state.Artists.Add(tracked);
        var request = new MetadataUpdaterRunRequest
        {
            IncludeAvatar = null, IncludeBackground = true, IncludeBio = false,
            IncludePopularSongs = true, OcrTextArtBlockingEnabled = null, SaveArtistFolderImage = false
        };
        var method = typeof(ArtistMetadataUpdaterService).GetMethod("SeedTrackedArtists", BindingFlags.Static | BindingFlags.NonPublic)!;

        method.Invoke(null, [state, request, new[] { new ArtistDto(7, "Artist", true, null, null) }]);

        Assert.False(tracked.IncludeAvatar);
        Assert.True(tracked.IncludeBackground);
        Assert.False(tracked.IncludeBio);
        Assert.True(tracked.IncludePopularSongs);
        Assert.False(tracked.OcrTextArtBlockingEnabled);
        Assert.False(tracked.SaveArtistFolderImage);
    }

    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "success")]
    [InlineData(false, "http-error")]
    [InlineData(true, "http-error")]
    [InlineData(false, "malformed")]
    [InlineData(true, "malformed")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    public async Task TidalArtistWatch_NativeFetchPreservesRequestAndFailureSemantics(bool albumTracks, string mode)
    {
        var handler = new TidalWatchHandler(mode);
        var service = (ArtistWatchService)RuntimeHelpers.GetUninitializedObject(typeof(ArtistWatchService));
        typeof(ArtistWatchService).GetField("_tidalTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new TidalTokenStub());
        typeof(ArtistWatchService).GetField("_httpClientFactory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new WatchHttpFactory(handler));
        typeof(ArtistWatchService).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, NullLogger<ArtistWatchService>.Instance);
        var method = typeof(ArtistWatchService).GetMethod(
            albumTracks ? "TryGetTidalAlbumTracksAsync" : "TryGetTidalArtistAlbumsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        object?[] arguments = albumTracks
            ? [null, "123", CancellationToken.None]
            : [null, "123", "EPSANDSINGLES", 25, 50, CancellationToken.None];
        var task = (Task<JsonDocument?>)method.Invoke(service, arguments)!;

        if (mode == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            return;
        }

        using var document = await task;
        if (mode == "success")
        {
            Assert.NotNull(document);
            Assert.Equal("Bearer", handler.AuthorizationScheme);
            Assert.Equal("watch-token", handler.AuthorizationValue);
            Assert.Contains("countryCode=US", handler.Url, StringComparison.Ordinal);
            Assert.Contains(albumTracks ? "/albums/123/tracks" : "/artists/123/albums", handler.Url, StringComparison.Ordinal);
            if (!albumTracks)
            {
                Assert.Contains("filter=EPSANDSINGLES", handler.Url, StringComparison.Ordinal);
                Assert.Contains("limit=25", handler.Url, StringComparison.Ordinal);
                Assert.Contains("offset=50", handler.Url, StringComparison.Ordinal);
            }
        }
        else
        {
            Assert.Null(document);
        }
    }

    private static SpotifyPathfinderMetadataClient CreatePathfinder(HttpMessageHandler handler)
    {
        var client = new SpotifyPathfinderMetadataClient(
            null!, null!, null!, new BackgroundUser(), new WatchHttpFactory(handler),
            NullLogger<SpotifyPathfinderMetadataClient>.Instance);
        var type = typeof(SpotifyPathfinderMetadataClient);
        var tokenType = type.GetNestedType("AnonymousWebPlayerToken", BindingFlags.NonPublic)!;
        var token = Activator.CreateInstance(tokenType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: ["native-access", DateTimeOffset.UtcNow.AddHours(1)], culture: null)!;
        type.GetField("_anonymousWebPlayerToken", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, token);
        const string cacheKey = "artist-extraction-caller-test";
        type.GetField("_backgroundUserBlobCachedPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, cacheKey);
        type.GetField("_backgroundUserBlobCheckedAt", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(client, DateTimeOffset.UtcNow);
        var context = Activator.CreateInstance(type.GetNestedType("PathfinderAuthContext", BindingFlags.NonPublic)!,
            ["native-access", "native-client", "native-version", "native-device"])!;
        var stateType = type.GetNestedType("BlobAuthState", BindingFlags.NonPublic)!;
        var state = Activator.CreateInstance(stateType, nonPublic: true)!;
        stateType.GetProperty("Context")!.SetValue(state, context);
        stateType.GetProperty("AccessTokenExpiresAt")!.SetValue(state, DateTimeOffset.UtcNow.AddHours(1));
        stateType.GetProperty("ClientTokenExpiresAt")!.SetValue(state, DateTimeOffset.UtcNow.AddHours(1));
        ((IDictionary)type.GetField("_blobAuthStates", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!)
            .Add(cacheKey, state);
        return client;
    }

    private sealed class BackgroundUser : ISpotifyUserContextAccessor
    {
        public string? UserId => null;
    }

    private sealed class WatchHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CanonicalArtistHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"artistUnion":{"profile":{"name":"Library Artist"}}}}""")
            });
        }
    }

    private sealed class TidalTokenStub : ITidalAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("watch-token");
        public Task<string> GetCountryCodeAsync(CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ValidateCredentialsAsync(CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() { }
    }

    private sealed class TidalWatchHandler(string mode) : HttpMessageHandler
    {
        public string Url { get; private set; } = string.Empty;
        public string? AuthorizationScheme { get; private set; }
        public string? AuthorizationValue { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri!.AbsoluteUri;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationValue = request.Headers.Authorization?.Parameter;
            if (mode == "cancel") throw new OperationCanceledException(cancellationToken);
            var status = mode == "http-error" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            var body = mode == "malformed" ? "not json" : "{\"items\":[]}";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
