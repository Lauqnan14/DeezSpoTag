using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Task 4: the native Spotify proof uses the PRODUCTION resolver type and its parser, not the
/// typed fake used by the generic matrix theory. Validated positive, completed negative,
/// plausible ambiguity, truncated coverage, malformed data and operational-failure route
/// evidence are produced by SpotifyIdResolver / SpotifySearchService themselves.
/// </summary>
public sealed class SpotifyNativeResolverTest
{
    private const string Isrc = "USAAA1234567";

    private static SpotifySearchItem Item(string id, string? isrc, string name, string subtitle, int? durationMs = 180000)
        => new(id, name, "track", "https://open.spotify.com/track/" + id, "image", subtitle, durationMs, Isrc: isrc);

    [Fact]
    public void ProductionParser_AcceptsOneValidatedRecording()
    {
        var found = SpotifyIdResolver.SelectVerifiedCandidate(
            [Item("spotify-1", Isrc, "Song", "Artist • Album")], "Song", "Artist", "Album", Isrc, 180000);
        Assert.NotNull(found);
        Assert.Equal("spotify-1", found!.Id);
    }

    [Fact]
    public void ProductionParser_CompletedNegativeIsNoCandidate()
    {
        Assert.Null(SpotifyIdResolver.SelectVerifiedCandidate([], "Song", "Artist", "Album", Isrc, 180000));
        Assert.Null(SpotifyIdResolver.SelectVerifiedCandidate(null, "Song", "Artist", "Album", Isrc, 180000));
    }

    [Fact]
    public void ProductionParser_PlausibleAmbiguityIsNotACandidate()
    {
        // Without an ISRC to discriminate, two distinct validated recordings stay ambiguous:
        // no single identity may be invented. With a source ISRC, a conflicting-ISRC candidate
        // is definitively rejected instead, which is a different (resolved) outcome.
        var found = SpotifyIdResolver.SelectVerifiedCandidate(
            [Item("spotify-1", null, "Song", "Artist • Album"),
             Item("spotify-2", null, "Song", "Artist • Album")],
            "Song", "Artist", "Album", null, 180000);
        Assert.Null(found);

        var resolved = SpotifyIdResolver.SelectVerifiedCandidate(
            [Item("spotify-1", Isrc, "Song", "Artist • Album"),
             Item("spotify-2", "USBBB7654321", "Song", "Artist • Album")],
            "Song", "Artist", "Album", Isrc, 180000);
        Assert.NotNull(resolved);
        Assert.Equal("spotify-1", resolved!.Id);
    }

    [Fact]
    public void ProductionParser_TruncatedCoverageCannotInventAnIsrcMatch()
    {
        // The ISRC route requires hydration; an item without a native ISRC cannot be matched to
        // the requested recording even when its title and artist look plausible.
        var found = SpotifyIdResolver.SelectVerifiedCandidate(
            [Item("spotify-1", null, "Song", "Artist • Album")], "Song", "Artist", "Album", Isrc, 180000);
        Assert.Null(found);
    }

    [Fact]
    public void ProductionParser_MalformedOrUnusableItemsAreRejected()
    {
        Assert.Null(SpotifyIdResolver.SelectVerifiedCandidate(
            [Item("", Isrc, "Song", "Artist • Album")], "Song", "Artist", "Album", Isrc, 180000));
        Assert.Null(SpotifyIdResolver.SelectVerifiedCandidate(
            [Item("spotify-1", Isrc, "Song", "Artist • Album", 90000)],
            "Song", "Artist", "Album", Isrc, 180000));
    }

    [Theory]
    [InlineData(3, 3, true)]    // a full authoritative window is exhausted
    [InlineData(10, 3, false)]  // total exceeds the window -> incomplete coverage
    [InlineData(0, 3, true)]    // native total absent, short page completes the window
    public void ProductionRouteEvidence_UsesNativeTotalForCoverage(int total, int itemCount, bool exhausted)
    {
        var items = new List<SpotifySearchItem>();
        for (var i = 0; i < itemCount; i++) items.Add(Item("id-" + i, null, "Song", "Artist"));
        var response = new SpotifySearchTypeResponse("track", items, total);
        var evidence = new List<LookupRouteEvidence>();
        InvokeRecordSearchEvidence(evidence, "spotify:metadata", response, 10);

        var route = Assert.Single(evidence);
        Assert.Equal("spotify:metadata", route.RouteKey);
        Assert.True(route.Completed);
        Assert.Equal(exhausted, route.Exhausted);
        Assert.True(string.IsNullOrWhiteSpace(route.FailureClass));
    }

    [Fact]
    public void ProductionRouteEvidence_MalformedOrAbsentResponseIsNeverCompletedEmpty()
    {
        var evidence = new List<LookupRouteEvidence>();
        InvokeRecordSearchEvidence(evidence, "spotify:track-search", null, 8);
        var route = Assert.Single(evidence);
        Assert.False(route.Completed);
        Assert.Equal(FallbackFailureClassifier.IdentityUnresolved, route.FailureClass);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, evidence));
    }

    [Fact]
    public async Task ProductionHttpResolver_ValidatedPositiveUsesNativeTransportAndParser()
    {
        var handler = new NativeSpotifyHandler("positive");
        var resolver = CreateNativeResolver(handler);
        var source = new TrackIdentityResolutionRequest(
            "shazam", null, "Song", "Artist", "Album", Isrc, 180000,
            TargetPlatforms: ["spotify"]);

        var result = await resolver.ResolveAsync(source, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "spotify");

        Assert.True(candidate.Accepted);
        Assert.Equal("spotify-1", candidate.Id);
        Assert.True(handler.Calls > 0);
    }

    [Fact]
    public async Task ProductionHttpResolver_IsrcRouteHydratesThroughConcreteMetadataService()
    {
        const string trackId = "spotify-native-hydration-1";
        var cache = (System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Stamp, SpotifyTrackSummary Track)>)
            typeof(SpotifyMetadataService).GetField("LibrespotTrackCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        cache[trackId] = (DateTimeOffset.UtcNow, new SpotifyTrackSummary(
            trackId, "Song", "Artist", "Album", 180000,
            "https://open.spotify.com/track/" + trackId, null, Isrc));
        try
        {
            var metadata = new SpotifyMetadataService(
                null!, null!, null!, null!, null!, null!, null!,
                NullLogger<SpotifyMetadataService>.Instance);
            var handler = new NativeSpotifyHandler("hydrate");
            var resolver = CreateNativeResolver(handler, metadata);
            var source = new TrackIdentityResolutionRequest(
                "shazam", null, "Song", "Artist", "Album", Isrc, 180000,
                TargetPlatforms: ["spotify"]);

            var result = await resolver.ResolveAsync(source, CancellationToken.None);
            var candidate = Assert.Single(result.Candidates, item => item.Platform == "spotify");

            Assert.True(candidate.Accepted);
            Assert.Equal(trackId, candidate.Id);
            Assert.Contains(candidate.LookupEvidence!, route => route.RouteKey == "spotify:isrc");
        }
        finally
        {
            cache.TryRemove(trackId, out _);
        }
    }

    [Fact]
    public async Task ProductionHttpResolver_CleanNativeEmptyCompletesEveryRequiredRoute()
    {
        var handler = new NativeSpotifyHandler("empty");
        var resolver = CreateNativeResolver(handler);
        var source = new TrackIdentityResolutionRequest(
            "shazam", null, "Song", "Artist", "Album", Isrc, 180000,
            TargetPlatforms: ["spotify"]);

        var result = await resolver.ResolveAsync(source, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "spotify");

        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!));
        Assert.Contains(candidate.LookupEvidence!, route =>
            route.RouteKey == "spotify:metadata" && route.Completed && route.Exhausted);
        Assert.Contains(candidate.LookupEvidence!, route =>
            route.RouteKey == "spotify:isrc" && route.Completed && route.Exhausted);
    }

    [Fact]
    public async Task ProductionHttpResolver_ShortNativePageWithoutAuthoritativeTotalIsIncomplete()
    {
        var handler = new NativeSpotifyHandler("truncated");
        var resolver = CreateNativeResolver(handler);
        var source = new TrackIdentityResolutionRequest(
            "shazam", null, "Song", "Artist", "Album", Isrc, 180000,
            TargetPlatforms: ["spotify"]);

        var result = await resolver.ResolveAsync(source, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "spotify");

        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!));
        Assert.NotEmpty(candidate.LookupEvidence!);
        Assert.All(candidate.LookupEvidence!, route => Assert.False(route.Exhausted));
    }

    [Theory]
    [InlineData("http-403")]
    [InlineData("malformed")]
    public async Task ProductionHttpResolver_OperationalOrMalformedResponseIsNeverCompletedEmpty(string mode)
    {
        var handler = new NativeSpotifyHandler(mode);
        var resolver = CreateNativeResolver(handler);
        var source = new TrackIdentityResolutionRequest(
            "shazam", null, "Song", "Artist", "Album", Isrc, 180000,
            TargetPlatforms: ["spotify"]);

        var result = await resolver.ResolveAsync(source, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "spotify");

        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!));
        Assert.Contains(candidate.LookupEvidence!, route =>
            route.RequiredForNegative && !string.IsNullOrWhiteSpace(route.FailureClass));
    }

    internal static TrackIdentityResolver CreateNativeResolver(
        NativeSpotifyHandler handler,
        SpotifyMetadataService? metadataService = null)
    {
        var factory = new NativeHttpFactory(handler);
        var pathfinder = new SpotifyPathfinderMetadataClient(
            null!, null!, null!, new NativeUser(), factory,
            NullLogger<SpotifyPathfinderMetadataClient>.Instance);
        PrimeNativeAuthentication(pathfinder);
        var search = new SpotifySearchService(
            null!, pathfinder, metadataService!, factory, null!, null!, null!,
            NullLogger<SpotifySearchService>.Instance);
        ISpotifyIdResolver spotify = new SpotifyIdResolver(search);
        return new TrackIdentityResolver(
            spotify, null!, null!, null!, null!, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private static void PrimeNativeAuthentication(SpotifyPathfinderMetadataClient client)
    {
        var type = typeof(SpotifyPathfinderMetadataClient);
        var tokenType = type.GetNestedType("AnonymousWebPlayerToken", BindingFlags.NonPublic)!;
        var token = Activator.CreateInstance(tokenType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: ["native-access", DateTimeOffset.UtcNow.AddHours(1)], culture: null)!;
        type.GetField("_anonymousWebPlayerToken", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, token);

        const string cacheKey = "native-spotify-test";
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
    }

    private sealed class NativeUser : ISpotifyUserContextAccessor
    {
        public string? UserId => null;
    }

    private sealed class NativeHttpFactory(NativeSpotifyHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    internal sealed class NativeSpotifyHandler(string mode, HoldoutCorpusTest.Case? holdout = null) : HttpMessageHandler
    {
        private const string EmptyEnvelope = """{"data":{"searchSuggestions":{"items":[]}}}""";
        private const string PositiveEnvelope = """
            {"data":{"searchSuggestions":{"items":[{"trackUnion":{
              "id":"spotify-1","name":"Song","externalIds":{"isrc":"USAAA1234567"},
              "duration":{"totalMilliseconds":180000},
              "artists":{"items":[{"profile":{"name":"Artist"}}]},
              "albumOfTrack":{"name":"Album"}
            }}]}}}
            """;
        private const string HydrationEnvelope = """
            {"data":{"searchSuggestions":{"items":[{"trackUnion":{
              "id":"spotify-native-hydration-1","name":"Song",
              "duration":{"totalMilliseconds":180000},
              "artists":{"items":[{"profile":{"name":"Artist"}}]},
              "albumOfTrack":{"name":"Album"}
            }}]}}}
            """;
        private const string TruncatedEnvelope = """
            {"data":{"searchSuggestions":{"totalCount":10,"items":[{"trackUnion":{
              "id":"spotify-truncated-1","name":"Song","isrc":"USBBB9999999",
              "duration":{"totalMilliseconds":180000},
              "artists":{"items":[{"profile":{"name":"Artist"}}]},
              "albumOfTrack":{"name":"Album"}
            }}]}}}
            """;

        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (holdout?.Name == "route-403" || holdout?.Name == "origin-429")
            {
                return new HttpResponseMessage(holdout.Name == "route-403"
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("provider failure", Encoding.UTF8, "text/plain")
                };
            }
            if (mode == "http-403")
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("forbidden", Encoding.UTF8, "text/plain")
                };
            }

            var requestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var body = mode switch
            {
                "malformed" => "not json",
                "positive" => PositiveEnvelope,
                "truncated" => TruncatedEnvelope,
                "holdout" => BuildHoldoutEnvelope(holdout!),
                "hydrate" when request.Method == HttpMethod.Post
                    && requestBody.Contains("isrc:", StringComparison.OrdinalIgnoreCase) => HydrationEnvelope,
                _ => EmptyEnvelope
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }

        private static string BuildHoldoutEnvelope(HoldoutCorpusTest.Case holdout)
        {
            var candidate = holdout.Candidate;
            return SixProviderMatrixTest.SerializeHoldoutPayload(new
            {
                data = new
                {
                    searchSuggestions = new
                    {
                        totalCount = 1,
                        items = new[]
                        {
                            new
                            {
                                trackUnion = new
                                {
                                    id = candidate.ProviderId,
                                    name = candidate.Title,
                                    externalIds = new { isrc = candidate.Isrc },
                                    duration = new { totalMilliseconds = candidate.DurationMs },
                                    artists = new { items = new[] { new { profile = new { name = candidate.Artist } } } },
                                    albumOfTrack = new { name = candidate.Album }
                                }
                            }
                        }
                    }
                }
            });
        }
    }

    private static void InvokeRecordSearchEvidence(
        List<LookupRouteEvidence> evidence, string routeKey, SpotifySearchTypeResponse? response, int requestedLimit)
    {
        var method = typeof(SpotifyIdResolver).GetMethod(
            "RecordSearchEvidence", BindingFlags.Static | BindingFlags.NonPublic)!;
        method.Invoke(null, [evidence, routeKey, response, requestedLimit]);
    }
}
