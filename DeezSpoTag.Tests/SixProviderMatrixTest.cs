using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Behavioral matrix over the six production matrix providers. Each case drives the real
/// TrackIdentityResolver branch through the production provider transport and parser, backed by
/// fake native HTTP responses, and asserts that a clean exhausted empty lookup differs from an
/// operational failure. No CompletedEmpty candidate is fabricated here.
/// </summary>
public sealed class SixProviderMatrixTest
{
    /// <summary>
    /// Section 11.6: the Qobuz branch must be proved with a REAL native HTTP client and parser,
    /// not the typed metadata adapter used by the generic matrix theory.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QobuzNativeHttpLookupUsesRealParserAndMatrix(bool empty)
    {
        var resolver = QobuzNativeHttp(empty);
        var result = await resolver.ResolveAsync(Request("qobuz"), CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "qobuz");
        var evidence = candidate.LookupEvidence;
        Assert.NotNull(evidence);
        var status = FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, evidence);

        if (empty)
        {
            Assert.True(status == EngineLookupStatus.CompletedEmpty,
                string.Join(" | ", evidence.Select(route =>
                    $"{route.RouteKey}:c={route.Completed}:e={route.Exhausted}:f={route.FailureClass}:{route.Detail}")));
            Assert.Contains(evidence, route => route.Completed && route.Exhausted);
        }
        else
        {
            Assert.Equal(EngineLookupStatus.Failed, status);
            Assert.Contains(evidence, route =>
                route.RequiredForNegative && !string.IsNullOrWhiteSpace(route.FailureClass));
        }
    }

    /// <summary>
    /// Section 5 holdouts through NATIVE discovery: unrelated synthetic identities, live/studio
    /// and remix wording, and real 403/429 responses are driven through the production Qobuz
    /// client and parser. An operational failure or an incomplete coverage window must never be
    /// reported as a conclusive empty answer (the route-level basis for Unavailable).
    /// </summary>
    [Theory]
    [InlineData("clean-empty", false, 200, false)]
    [InlineData("route-403", false, 403, false)]
    [InlineData("origin-429", false, 429, false)]
    [InlineData("truncated-coverage", false, 200, true)]
    [InlineData("renamed-clean-empty", true, 200, false)]
    [InlineData("renamed-route-403", true, 403, false)]
    [InlineData("renamed-origin-429", true, 429, false)]
    public async Task QobuzNativeHoldout_FailuresAndIncompleteCoverageAreNotCompletedEmpty(
        string name, bool renamed, int status, bool truncated)
    {
        var resolver = QobuzNativeHoldout((HttpStatusCode)status, truncated);
        var request = new TrackIdentityResolutionRequest(
            "shazam", null,
            renamed ? "Holdout " + name : "Song",
            renamed ? "Renamed Artist " + name : "Artist",
            renamed ? "Renamed Album " + name : "Album",
            null, 180000, TargetPlatforms: ["qobuz"]);
        var result = await resolver.ResolveAsync(request, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "qobuz");
        var lookup = FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!);

        if (status == 200 && !truncated)
        {
            Assert.Equal(EngineLookupStatus.CompletedEmpty, lookup);
        }
        else
        {
            Assert.NotEqual(EngineLookupStatus.CompletedEmpty, lookup);
            Assert.Contains(candidate.LookupEvidence!, route =>
                route.RequiredForNegative && (!route.Completed || !string.IsNullOrWhiteSpace(route.FailureClass)));
        }
    }

    private static TrackIdentityResolver QobuzNativeHoldout(HttpStatusCode status, bool truncated)
    {
        var client = new HttpClient(new HoldoutQobuzNativeHandler(status, truncated));
        var options = Microsoft.Extensions.Options.Options.Create(
            new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en",
                BaseUrl = $"https://qobuz-holdout-{Guid.NewGuid():N}.test" });
        var api = new QobuzApiClient(client, new MemoryCache(new MemoryCacheOptions()), options);
        var metadata = new QobuzMetadataService(api,
            new QobuzArtistService(api, new MemoryCache(new MemoryCacheOptions()), options), options);
        var resolver = new QobuzTrackResolver(metadata, options, NullLogger<QobuzTrackResolver>.Instance);
        return new TrackIdentityResolver(null!, null!, null!, resolver, null!, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private static TrackIdentityResolver QobuzNativeHttp(bool empty, bool malformed = false, HoldoutCorpusTest.Case? holdout = null)
    {
        var client = new HttpClient(new MatrixQobuzNativeHandler(empty, malformed, holdout));
        // A unique origin keeps the production per-origin 429 cooldown from leaking between
        // tests: it is intentionally shared in memory and other fixtures exercise 429.
        var options = Microsoft.Extensions.Options.Options.Create(
            new QobuzApiConfig { SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en",
                BaseUrl = $"https://qobuz-native-{Guid.NewGuid():N}.test" });
        var api = new QobuzApiClient(client, new MemoryCache(new MemoryCacheOptions()), options);
        var metadata = new QobuzMetadataService(api,
            new QobuzArtistService(api, new MemoryCache(new MemoryCacheOptions()), options), options);
        var resolver = new QobuzTrackResolver(metadata, options, NullLogger<QobuzTrackResolver>.Instance);
        return new TrackIdentityResolver(null!, null!, null!, resolver, null!, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("deezer")]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    [InlineData("amazon")]
    public async Task CleanEmptyLookupIsCompletedEmptyForEveryProvider(string provider)
    {
        var resolver = BuildResolver(provider, empty: true);
        var result = await resolver.ResolveAsync(Request(provider), CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == provider);

        Assert.NotNull(candidate.LookupEvidence);
        var status = FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!);
        Assert.True(status == EngineLookupStatus.CompletedEmpty,
            $"{provider}: " + string.Join(" | ", candidate.LookupEvidence!.Select(route =>
                $"{route.RouteKey} completed={route.Completed} exhausted={route.Exhausted} class={route.FailureClass} detail={route.Detail}")));
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("deezer")]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    [InlineData("amazon")]
    public async Task OperationalFailureIsFailedForEveryProvider(string provider)
    {
        var resolver = BuildResolver(provider, empty: false);
        var result = await resolver.ResolveAsync(Request(provider), CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == provider);

        Assert.NotNull(candidate.LookupEvidence);
        Assert.Equal(EngineLookupStatus.Failed,
            FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!));
        Assert.Contains(candidate.LookupEvidence!, route =>
            !route.Completed && !string.IsNullOrWhiteSpace(route.FailureClass));
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("deezer")]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    [InlineData("amazon")]
    public async Task MalformedSuccessIsNeverCompletedEmpty(string provider)
    {
        var resolver = BuildMalformedResolver(provider);
        var result = await resolver.ResolveAsync(Request(provider), CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == provider);

        Assert.False(candidate.Accepted);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, candidate.LookupEvidence ?? []));
        Assert.Contains(candidate.LookupEvidence ?? [], route =>
            !route.Completed && !string.IsNullOrWhiteSpace(route.FailureClass));
    }

    private static TrackIdentityResolver BuildMalformedResolver(string provider) => provider switch
    {
        "spotify" => SpotifyNativeResolverTest.CreateNativeResolver(
            new SpotifyNativeResolverTest.NativeSpotifyHandler("malformed")),
        "deezer" => DeezerMalformed(),
        "apple" => new TrackIdentityResolver(null!, null!, null!, null!, null!,
            new AppleMusicCatalogService(new MatrixHttpFactory("not json"),
                new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance),
                NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions())),
            null!, null!, null, NullLogger<TrackIdentityResolver>.Instance),
        "qobuz" => QobuzNativeHttp(empty: false, malformed: true),
        "tidal" => TidalMalformed(),
        "amazon" => new TrackIdentityResolver(null!, null!, null!, null!,
            new AmazonMusicMetadataService(new MatrixAmazonFactory(empty: false, malformed: true),
                new PlatformAuthService(new MatrixWebHost(), NullLogger<PlatformAuthService>.Instance,
                    Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(
                        new DirectoryInfo(Path.Combine(Path.GetTempPath(), "matrix-dp-" + Guid.NewGuid().ToString("N"))))),
                NullLogger<AmazonMusicMetadataService>.Instance),
            null!, null!, null!, null, NullLogger<TrackIdentityResolver>.Instance),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    private static TrackIdentityResolver DeezerMalformed()
    {
        var session = new DeezerSessionManager(NullLogger<DeezerSessionManager>.Instance,
            () => null, () => new DeezerMatrixHandler(empty: false, malformed: true));
        var client = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(NullLogger<AuthenticatedDeezerService>.Instance,
            client, new MatrixLoginStorage());
        return new TrackIdentityResolver(null!, null!, null!, null!, null!, null!, auth, client, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private static TrackIdentityResolver TidalMalformed()
    {
        var transport = new DeezSpoTag.Integrations.TargetApiTransport(
            new HttpClient(new MatrixTidalHandler(empty: false, malformed: true))) { SkipPacing = true, MaxAttempts = 1 };
        var catalog = new TidalCatalogClient(transport,
            _ => Task.FromResult<TidalTargetCredentials?>(new TidalTargetCredentials("token", "US")));
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new MatrixTidalRegistry()), new MatrixTidalTokenProvider(),
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance), catalog);
        return new TrackIdentityResolver(null!, null!, service, null!, null!, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    [InlineData("amazon")]
    public async Task CallerCancellationIsNeverAnEmptyAnswer(string provider)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var resolver = BuildResolver(provider, empty: true);

        if (string.Equals(provider, "deezer", StringComparison.Ordinal))
        {
            var result = await resolver.ResolveAsync(Request(provider), cancellation.Token);
            var candidate = Assert.Single(result.Candidates, item => item.Platform == provider);
            Assert.False(candidate.Accepted);
            Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
                FallbackFailureClassifier.ResolveLookupStatus(false, candidate.LookupEvidence ?? []));
            return;
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.ResolveAsync(Request(provider), cancellation.Token));
    }

    [Fact]
    public async Task TruncatedAmazonPageIsNotCompletedEmpty()
    {
        var http = new MatrixAmazonFactory(empty: true, fullPage: true);
        var service = new AmazonMusicMetadataService(http,
            new PlatformAuthService(new MatrixWebHost(), NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(
                    new DirectoryInfo(Path.Combine(Path.GetTempPath(), "matrix-dp-" + Guid.NewGuid().ToString("N"))))),
            NullLogger<AmazonMusicMetadataService>.Instance);
        var resolver = new TrackIdentityResolver(null!, null!, null!, null!, service, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);

        var result = await resolver.ResolveAsync(Request("amazon"), CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "amazon");
        Assert.Equal(EngineLookupStatus.Failed,
            FallbackFailureClassifier.ResolveLookupStatus(candidate.Accepted, candidate.LookupEvidence!));
    }

    private static TrackIdentityResolutionRequest Request(string provider)
        => new("shazam", null, "Song", "Artist", "Album", null, 180000,
            TargetPlatforms: [provider]);

    internal static async Task<TrackIdentityResolution> ResolveNativeHoldoutAsync(
        string provider,
        HoldoutCorpusTest.Case holdout)
    {
        var source = holdout.Source;
        var request = new TrackIdentityResolutionRequest(
            "shazam", null, source.Title, source.Artist, source.Album, source.Isrc, source.DurationMs,
            TargetPlatforms: [provider]);
        return await BuildNativeHoldoutResolver(provider, holdout).ResolveAsync(request, CancellationToken.None);
    }

    private static TrackIdentityResolver BuildNativeHoldoutResolver(string provider, HoldoutCorpusTest.Case holdout)
        => provider switch
        {
            "spotify" => SpotifyNativeResolverTest.CreateNativeResolver(
                new SpotifyNativeResolverTest.NativeSpotifyHandler("holdout", holdout)),
            "deezer" => Deezer(empty: true, holdout),
            "apple" => Apple(empty: true, holdout),
            "qobuz" => QobuzNativeHttp(empty: true, holdout: holdout),
            "tidal" => Tidal(empty: true, holdout),
            "amazon" => Amazon(empty: true, holdout),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
        };

    internal static string SerializeHoldoutPayload(object value)
        => JsonSerializer.Serialize(value, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

    private static int HoldoutProviderId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return 0;
        var hash = 17;
        foreach (var value in providerId) hash = unchecked(hash * 31 + char.ToUpperInvariant(value));
        return 1000 + Math.Abs(hash % 1_000_000);
    }

    private static string HoldoutAppleId(string? providerId)
        => string.IsNullOrWhiteSpace(providerId)
            ? string.Empty
            : HoldoutProviderId(providerId).ToString();

    private static string HoldoutAmazonId(string? providerId)
        => string.IsNullOrWhiteSpace(providerId)
            ? string.Empty
            : "B" + HoldoutProviderId(providerId).ToString("D10");

    private static TrackIdentityResolver BuildResolver(string provider, bool empty)
        => provider switch
        {
            "spotify" => Spotify(empty),
            "deezer" => Deezer(empty),
            "apple" => Apple(empty),
            "qobuz" => Qobuz(empty),
            "tidal" => Tidal(empty),
            "amazon" => Amazon(empty),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
        };

    private static TrackIdentityResolver Spotify(bool empty)
        => SpotifyNativeResolverTest.CreateNativeResolver(
            new SpotifyNativeResolverTest.NativeSpotifyHandler(empty ? "empty" : "http-403"));

    private static TrackIdentityResolver Deezer(bool empty, HoldoutCorpusTest.Case? holdout = null)
    {
        var session = new DeezerSessionManager(NullLogger<DeezerSessionManager>.Instance,
            () => null, () => new DeezerMatrixHandler(empty, holdout: holdout));
        var client = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(NullLogger<AuthenticatedDeezerService>.Instance,
            client, new MatrixLoginStorage());
        return new TrackIdentityResolver(null!, null!, null!, null!, null!, null!, auth, client, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private static TrackIdentityResolver Apple(bool empty, HoldoutCorpusTest.Case? holdout = null)
    {
        var options = Options.Create(new DeezSpoTagSettings());
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        // Warm first-load genre preference normalization outside the resolver's provider
        // timeout; the holdout fixture is otherwise fully in-memory and deterministic.
        settings.LoadSettings();
        var catalog = new AppleMusicCatalogService(new MatrixAppleFactory(empty, holdout),
            settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        return new TrackIdentityResolver(null!, null!, null!, null!, null!, catalog, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private static TrackIdentityResolver Qobuz(bool empty)
        => QobuzNativeHttp(empty);

    private static TrackIdentityResolver Tidal(bool empty, HoldoutCorpusTest.Case? holdout = null)
    {
        var transport = new DeezSpoTag.Integrations.TargetApiTransport(
            new HttpClient(new MatrixTidalHandler(empty, holdout: holdout))) { SkipPacing = true, MaxAttempts = 1 };
        var catalog = new TidalCatalogClient(transport,
            _ => Task.FromResult<TidalTargetCredentials?>(new TidalTargetCredentials("token", "US")));
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new MatrixTidalRegistry()), new MatrixTidalTokenProvider(),
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance), catalog);
        return new TrackIdentityResolver(null!, null!, service, null!, null!, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private static TrackIdentityResolver Amazon(bool empty, HoldoutCorpusTest.Case? holdout = null)
    {
        var http = new MatrixAmazonFactory(empty, holdout: holdout);
        var service = new AmazonMusicMetadataService(http,
            new PlatformAuthService(new MatrixWebHost(), NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(
                    new DirectoryInfo(Path.Combine(Path.GetTempPath(), "matrix-dp-" + Guid.NewGuid().ToString("N"))))),
            NullLogger<AmazonMusicMetadataService>.Instance);
        return new TrackIdentityResolver(null!, null!, null!, null!, service, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppleUnresolvedMetadataSearchIsNotRepeatedAndKeepsItsEvidence(bool empty)
    {
        var factory = new MatrixAppleFactory(empty);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        settings.LoadSettings();
        var catalog = new AppleMusicCatalogService(factory, settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var resolver = new TrackIdentityResolver(null!, null!, null!, null!, null!, catalog,
            null!, null!, null, NullLogger<TrackIdentityResolver>.Instance);
        var result = await resolver.ResolveAsync(Request("apple") with
        {
            Album = "Seed Album", Storefront = "us"
        }, CancellationToken.None);

        var candidate = Assert.Single(result.Candidates, row => row.Platform == "apple");
        Assert.False(candidate.Accepted);
        Assert.Single(candidate.LookupEvidence!, route => route.RouteKey == "apple:search");
        Assert.Single(factory.Requests, uri => uri.AbsolutePath.EndsWith("/search"));
        Assert.Equal(empty ? EngineLookupStatus.CompletedEmpty : EngineLookupStatus.Failed,
            candidate.LookupStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableDeezerSeedStillSuppliesMetadataWithoutRelaxingAppleValidation(bool differentRecording)
    {
        var handler = new UnreadableSeedHandler(differentRecording);
        var session = new DeezerSessionManager(NullLogger<DeezerSessionManager>.Instance,
            () => null, () => handler);
        var client = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(NullLogger<AuthenticatedDeezerService>.Instance,
            client, new MatrixLoginStorage());
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        settings.LoadSettings();
        var apple = new AppleMusicCatalogService(handler, settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var resolver = new TrackIdentityResolver(null!, null!, null!, null!, null!, apple,
            auth, client, null, NullLogger<TrackIdentityResolver>.Instance);
        var result = await resolver.ResolveAsync(new TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/4386610211", "Tena",
            "Darassa, Marioo, Harmonize", null, null, null,
            DeezerId: "4386610211", SpotifyId: "6EUuuSXbWg7BSsciqvWb8G",
            // The resolver cache is process-wide and storefront-scoped. Keep the positive
            // and rejection fixtures independent rather than replaying a cached acceptance.
            TargetPlatforms: ["apple"], Storefront: differentRecording ? "gb" : "us"), CancellationToken.None);

        Assert.Equal("4386610211", result.DeezerId);
        Assert.Equal("6EUuuSXbWg7BSsciqvWb8G", result.SpotifyId);
        Assert.Equal("ZA56E2641472", result.Isrc);
        Assert.Equal("Tena", result.Album);
        Assert.Equal(155000, result.DurationMs);
        Assert.Equal(differentRecording ? null : "6829801746", result.AppleId);
        Assert.Equal(1, handler.DeezerReads);
        Assert.DoesNotContain(handler.Requests, uri =>
            uri.Host.EndsWith("deezer.com", StringComparison.Ordinal) && uri.AbsolutePath.Contains("search"));
        Assert.DoesNotContain(handler.Requests, uri => uri.AbsolutePath.Contains("/tickets")
            || uri.AbsolutePath.Contains("/dl/"));
    }

    // Catalog identity and playability are separate: this exact Deezer seed remains
    // useful even though it has no playback countries or preview. No media is served.
    private sealed class UnreadableSeedHandler(bool differentRecording) : HttpMessageHandler, IHttpClientFactory
    {
        public int DeezerReads { get; private set; }
        public List<Uri> Requests { get; } = new();
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            Requests.Add(uri);
            string body;
            if (uri.Host.EndsWith("deezer.com", StringComparison.Ordinal))
            {
                DeezerReads++;
                body = """
                    {"id":4386610211,"title":"Tena","title_short":"Tena","isrc":"ZA56E2641472",
                     "duration":155,"readable":false,"available_countries":[],"preview":"",
                     "release_date":"2099-12-22","artist":{"name":"Darassa"},
                     "album":{"id":1136891731,"title":"Tena"}}
                    """;
            }
            else if (uri.Host == "music.apple.com")
            {
                body = "<html>eyJhbGciOiJFUzI1NiJ9.eyJleHAiOjQxMDI0NDQ4MDB9.c2lnbmF0dXJl</html>";
            }
            else
            {
                var track = new
                {
                    id = "6829801746", type = "songs",
                    attributes = new
                    {
                        name = differentRecording ? "Tena (Live)" : "Tena",
                        artistName = "Darassa, Marioo & Harmonize", albumName = "Tena",
                        durationInMillis = 155000,
                        isrc = differentRecording ? "USAAA1234567" : "ZA56E2641472"
                    }
                };
                body = uri.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)
                    ? JsonSerializer.Serialize(new { results = new { songs = new { data = new[] { track } } } })
                    : JsonSerializer.Serialize(new { data = new[] { track } });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }

    private sealed class MatrixAppleFactory(bool empty, HoldoutCorpusTest.Case? holdout = null) : IHttpClientFactory
    {
        public List<Uri> Requests { get; } = new();
        public HttpClient CreateClient(string name) => new(new MatrixAppleHandler(empty, holdout, Requests));
    }

    private sealed class MatrixAppleHandler(bool empty, HoldoutCorpusTest.Case? holdout, List<Uri> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            requests.Add(request.RequestUri!);
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/browse", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/home", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>eyJhbGciOiJFUzI1NiJ9.eyJleHAiOjQxMDI0NDQ4MDB9.c2lnbmF0dXJl</html>")
                });
            }
            if (holdout?.Name is "route-403" or "origin-429")
            {
                return Task.FromResult(new HttpResponseMessage(holdout.Name == "route-403"
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("provider failure")
                });
            }
            var isSongLookup = path.Contains("/songs", StringComparison.OrdinalIgnoreCase);
            var body = holdout is not null
                ? isSongLookup
                    ? SerializeHoldoutPayload(new
                    {
                        data = new[]
                        {
                            new
                            {
                                id = HoldoutAppleId(holdout.Candidate.ProviderId),
                                type = "songs",
                                attributes = new
                                {
                                    name = holdout.Candidate.Title,
                                    artistName = holdout.Candidate.Artist,
                                    albumName = holdout.Candidate.Album,
                                    durationInMillis = holdout.Candidate.DurationMs,
                                    isrc = holdout.Candidate.Isrc
                                }
                            }
                        }
                    })
                    : SerializeHoldoutPayload(new
                    {
                        results = new
                        {
                            songs = new
                            {
                                data = new[]
                                {
                                    new
                                    {
                                        id = HoldoutAppleId(holdout.Candidate.ProviderId),
                                        type = "songs",
                                        attributes = new
                                        {
                                            name = holdout.Candidate.Title,
                                            artistName = holdout.Candidate.Artist,
                                            albumName = holdout.Candidate.Album,
                                            durationInMillis = holdout.Candidate.DurationMs,
                                            isrc = holdout.Candidate.Isrc
                                        }
                                    }
                                }
                            }
                        }
                    })
                : empty
                    ? (isSongLookup ? "{\"data\":[]}" : "{\"results\":{\"songs\":{\"data\":[]}}}")
                    : (isSongLookup ? "{\"data\":{}}" : "{\"results\":{}}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class MatrixAmazonFactory(bool empty, bool fullPage = false, bool malformed = false, HoldoutCorpusTest.Case? holdout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new MatrixAmazonHandler(empty, fullPage, malformed, holdout));
    }

    private sealed class MatrixAmazonHandler(bool empty, bool fullPage, bool malformed, HoldoutCorpusTest.Case? holdout) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsolutePath.Contains("config.json", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"sessionId\":\"fixture\",\"deviceId\":\"fixture\",\"csrf\":\"fixture\"}")
                });
            }
            if (holdout?.Name is "route-403" or "origin-429")
            {
                return Task.FromResult(new HttpResponseMessage(holdout.Name == "route-403"
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("provider failure")
                });
            }
            if (fullPage)
            {
                var items = string.Join(",", Enumerable.Range(1, 25).Select(index =>
                    $"{{\"iconButton\":{{\"observer\":{{\"storageKey\":\"B00TEST{index:D4}:B00ALB{index:D4}\"}}}}," +
                    $"\"primaryText\":{{\"title\":\"Song {index}\"}},\"secondaryText1\":\"Artist\"," +
                    $"\"isrc\":\"USZZZ{index:D6}\"}}"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"items\":[{items}]}}")
                });
            }
            if (malformed)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("not json")
                });
            }
            if (holdout is not null)
            {
                var item = new
                {
                    iconButton = new
                    {
                        observer = new
                        {
                            storageKey = "B00ALBUM0000:" + HoldoutAmazonId(holdout.Candidate.ProviderId)
                        }
                    },
                    primaryText = new { title = holdout.Candidate.Title },
                    secondaryText1 = holdout.Candidate.Artist,
                    secondaryText3 = holdout.Candidate.DurationMs is > 0
                        ? $"{(holdout.Candidate.DurationMs.Value / 60000)}:{(holdout.Candidate.DurationMs.Value / 1000) % 60:D2}"
                        : null,
                    durationMs = holdout.Candidate.DurationMs,
                    isrc = holdout.Candidate.Isrc
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SerializeHoldoutPayload(new { items = new[] { item } }))
                });
            }
            var status = empty ? HttpStatusCode.OK : HttpStatusCode.InternalServerError;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"items\":[]}") });
        }
    }

    private sealed class MatrixHttpFactory(string body, HttpStatusCode status = HttpStatusCode.OK) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new MatrixHandler(body, status));
    }

    /// <summary>REAL native Qobuz response shapes, returned by a fake transport.</summary>
    private sealed class HoldoutQobuzNativeHandler(HttpStatusCode status, bool truncated) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (status != HttpStatusCode.OK)
            {
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent("{\"error\":{\"code\":429,\"message\":\"throttled\"}}")
                });
            }
            // A positive total with an empty window is incomplete coverage, not an exhausted
            // catalogue; only a zero total proves a clean empty answer for this native contract.
            var body = truncated
                ? "{\"tracks\":{\"total\":50,\"items\":[]},\"albums\":{\"total\":50,\"items\":[]},\"artists\":{\"total\":50,\"items\":[]}}"
                : "{\"tracks\":{\"total\":0,\"items\":[]},\"albums\":{\"total\":0,\"items\":[]},\"artists\":{\"total\":0,\"items\":[]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class MatrixQobuzNativeHandler(bool empty, bool malformed, HoldoutCorpusTest.Case? holdout) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (holdout?.Name is "route-403" or "origin-429")
            {
                return Task.FromResult(new HttpResponseMessage(holdout.Name == "route-403"
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":{\"code\":429,\"message\":\"throttled\"}}")
                });
            }
            if (malformed)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") });
            }
            if (!empty && holdout is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{\"error\":{\"code\":500,\"message\":\"upstream\"}}")
                });
            }
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("autosuggest", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"query\":\"Song\",\"tracks\":[],\"albums\":[],\"artists\":[]}")
                });
            }
            var body = holdout is null
                ? "{\"tracks\":{\"total\":0,\"items\":[]},\"albums\":{\"total\":0,\"items\":[]},\"artists\":{\"total\":0,\"items\":[]}}"
                : SerializeHoldoutPayload(new
                {
                    tracks = new
                    {
                        total = 1,
                        items = new[]
                        {
                            new
                            {
                                id = string.IsNullOrWhiteSpace(holdout.Candidate.ProviderId)
                                    ? (int?)null
                                    : HoldoutProviderId(holdout.Candidate.ProviderId),
                                title = holdout.Candidate.Title,
                                duration = holdout.Candidate.DurationMs / 1000,
                                isrc = holdout.Candidate.Isrc,
                                performer = new { name = holdout.Candidate.Artist },
                                album = new { title = holdout.Candidate.Album }
                            }
                        }
                    },
                    albums = new { total = 0, items = Array.Empty<object>() },
                    artists = new { total = 0, items = Array.Empty<object>() }
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class MatrixHandler(string body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class DeezerMatrixHandler(bool empty, bool malformed = false, HoldoutCorpusTest.Case? holdout = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (holdout?.Name is "route-403" or "origin-429")
            {
                return Task.FromResult(new HttpResponseMessage(holdout.Name == "route-403"
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("provider failure")
                });
            }
            if (holdout is not null)
            {
                var candidate = holdout.Candidate;
                var track = new
                {
                    id = string.IsNullOrWhiteSpace(candidate.ProviderId)
                        ? (int?)null
                        : HoldoutProviderId(candidate.ProviderId),
                    title = candidate.Title,
                    title_short = candidate.Title,
                    isrc = candidate.Isrc,
                    duration = candidate.DurationMs / 1000,
                    artist = new { name = candidate.Artist },
                    album = new { title = candidate.Album }
                };
                var body = request.RequestUri?.AbsolutePath.Contains("/track/", StringComparison.OrdinalIgnoreCase) == true
                    ? JsonSerializer.Serialize(track)
                    : SerializeHoldoutPayload(new { data = new[] { track }, total = 1 });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(malformed ? "not json" : empty ? "{\"data\":[]}" : "{\"error\":{\"code\":500,\"message\":\"unavailable\"}}")
            });
        }
    }

    private sealed class MatrixLoginStorage : DeezSpoTag.Services.Authentication.ILoginStorageService
    {
        public Task<DeezSpoTag.Services.Authentication.LoginData?> LoadLoginCredentialsAsync()
            => Task.FromResult<DeezSpoTag.Services.Authentication.LoginData?>(null);
        public Task SaveLoginCredentialsAsync(DeezSpoTag.Services.Authentication.LoginData data) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private sealed class MatrixTidalHandler(bool empty, bool malformed = false, HoldoutCorpusTest.Case? holdout = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (holdout?.Name is "route-403" or "origin-429")
            {
                return Task.FromResult(new HttpResponseMessage(holdout.Name == "route-403"
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("provider failure")
                });
            }
            if (holdout is not null)
            {
                var candidate = holdout.Candidate;
                var trackId = string.IsNullOrWhiteSpace(candidate.ProviderId)
                    ? string.Empty
                    : HoldoutProviderId(candidate.ProviderId).ToString();
                var artistId = "artist-" + trackId;
                var albumId = "album-" + trackId;
                var identifier = new
                {
                    type = "tracks",
                    id = trackId,
                    relationships = new
                    {
                        artists = new { data = new[] { new { type = "artists", id = artistId } } },
                        albums = new { data = new[] { new { type = "albums", id = albumId } } }
                    }
                };
                var included = new object[]
                {
                    new
                    {
                        type = "tracks",
                        id = trackId,
                        attributes = new
                        {
                            title = candidate.Title,
                            isrc = candidate.Isrc,
                            duration = candidate.DurationMs / 1000,
                            audioQuality = "LOSSLESS",
                            audioModes = new[] { "STEREO" }
                        }
                    },
                    new { type = "artists", id = artistId, attributes = new { name = candidate.Artist } },
                    new { type = "albums", id = albumId, attributes = new { title = candidate.Album } }
                };
                var isSearch = request.RequestUri?.AbsolutePath.Contains("searchResults", StringComparison.OrdinalIgnoreCase) == true;
                var body = SerializeHoldoutPayload(isSearch
                    ? new
                    {
                        data = new[]
                        {
                            new
                            {
                                type = "searchResults",
                                id = "results",
                                relationships = new { tracks = new { data = new[] { identifier } } }
                            }
                        },
                        included,
                        meta = new { total = 1 }
                    }
                    : new { data = new[] { identifier }, included, meta = new { total = 1 } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
            return Task.FromResult(new HttpResponseMessage(empty ? HttpStatusCode.OK : HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(malformed ? "{\"data\":\"invalid\"}" : "{\"data\":[],\"meta\":{\"total\":0}}")
            });
        }
    }

    private sealed class MatrixTidalRegistry : DeezSpoTag.Integrations.Tidal.ITidalPublicProviderRegistry
    {
        public IReadOnlyList<TidalPublicProvider> Providers => [];
        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TidalPublicProvider>>([]);
        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken ct) => GetProvidersAsync(ct);
        public Task<TidalPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => Task.FromResult<TidalPublicProvider?>(null);
        public Task RecordSuccessAsync(string endpoint, long responseTimeMs, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class MatrixTidalTokenProvider : DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("token");
        public Task<string> GetCountryCodeAsync(CancellationToken ct) => Task.FromResult("US");
        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ValidateCredentialsAsync(CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() { }
    }

    // ------------------------------------------------------- progressive validated evidence

    private static TrackIdentityResolutionRequest ProgressiveRequest()
        => new("deezer", "https://www.deezer.com/track/4456225102", "Si Ni Mbegu", "Sailors 254",
            "Si Ni Mbegu", "USA2P2699533", 168000, TargetPlatforms: ["qobuz", "amazon"]);

    /// <summary>
    /// A validated Qobuz identity must be published while an unrelated platform lookup is
    /// still blocked, so a ready saved-ID step never waits on the rest of the matrix.
    /// </summary>
    [Fact]
    public async Task ValidatedQobuzProgressIsPublishedWhileAmazonIsBlocked()
    {
        using var gate = new BlockingAmazonGate();
        var resolver = new TrackIdentityResolver(null!, null!, null!, PositiveQobuzResolver(),
            AmazonWithHandler(new BlockingAmazonHandler(gate)), null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance);
        var published = new List<TrackIdentityResolution>();
        var qobuzPublished = new TaskCompletionSource<TrackIdentityResolution>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var resolution = resolver.ResolveAsync(ProgressiveRequest(), (snapshot, _) =>
        {
            published.Add(snapshot);
            if (!string.IsNullOrWhiteSpace(snapshot.QobuzId))
            {
                qobuzPublished.TrySetResult(snapshot);
            }

            return Task.CompletedTask;
        }, CancellationToken.None);

        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var progress = await qobuzPublished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("473014411", progress.QobuzId);
        Assert.Contains("473014411", progress.QobuzUrl ?? string.Empty, StringComparison.Ordinal);
        // A platform with no completed outcome is unfinished, never an empty identity.
        Assert.Null(progress.AmazonId);
        Assert.DoesNotContain(progress.Candidates, candidate => candidate.Platform == "amazon");
        Assert.False(gate.Released);

        gate.Release();
        var final = await resolution;
        Assert.Equal("473014411", final.QobuzId);
    }

    /// <summary>
    /// A provider row that the existing validator rejects must never surface as a usable ID in
    /// a progressive snapshot, even though the lookup itself completed.
    /// </summary>
    [Fact]
    public async Task UnvalidatedQobuzCandidateIsNeverPublishedAsUsableId()
    {
        var resolver = new TrackIdentityResolver(null!, null!, null!, MismatchingQobuzResolver(),
            AmazonWithHandler(new MatrixAmazonHandler(empty: true, fullPage: false, malformed: false, holdout: null)),
            null!, null!, null!, null, NullLogger<TrackIdentityResolver>.Instance);
        var published = new List<TrackIdentityResolution>();

        var final = await resolver.ResolveAsync(ProgressiveRequest(), (snapshot, _) =>
        {
            published.Add(snapshot);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.All(published, snapshot => Assert.Null(snapshot.QobuzId));
        Assert.Null(final.QobuzId);
        var qobuz = Assert.Single(final.Candidates, candidate => candidate.Platform == "qobuz");
        Assert.False(qobuz.Accepted);
    }

    /// <summary>
    /// The added overload is a default interface method: resolvers that return one complete
    /// result are unchanged and simply never publish progress.
    /// </summary>
    [Fact]
    public async Task InterfaceDefaultKeepsCompleteResultBehaviorForOtherResolvers()
    {
        ITrackIdentityResolver resolver = new NullTrackIdentityResolver();
        var callbacks = 0;

        var result = await resolver.ResolveAsync(ProgressiveRequest(), (_, _) =>
        {
            callbacks++;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(0, callbacks);
        Assert.Empty(result.Candidates);
    }

    private static QobuzTrackResolver PositiveQobuzResolver()
        => BuildQobuzResolver(new PositiveQobuzHandler());

    private static QobuzTrackResolver MismatchingQobuzResolver()
        => BuildQobuzResolver(new MismatchingQobuzHandler());

    private static QobuzTrackResolver BuildQobuzResolver(HttpMessageHandler handler)
    {
        var options = Options.Create(new QobuzApiConfig
        {
            SearchAppSecret = "test-secret", AppId = "test", DefaultStore = "us-en",
            BaseUrl = $"https://qobuz-progress-{Guid.NewGuid():N}.test"
        });
        var api = new QobuzApiClient(new HttpClient(handler), new MemoryCache(new MemoryCacheOptions()), options);
        var metadata = new QobuzMetadataService(api,
            new QobuzArtistService(api, new MemoryCache(new MemoryCacheOptions()), options), options);
        return new QobuzTrackResolver(metadata, options, NullLogger<QobuzTrackResolver>.Instance);
    }

    private static AmazonMusicMetadataService AmazonWithHandler(HttpMessageHandler handler)
        => new(new MatrixHandlerFactory(handler),
            new PlatformAuthService(new MatrixWebHost(), NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(
                    new DirectoryInfo(Path.Combine(Path.GetTempPath(), "matrix-dp-" + Guid.NewGuid().ToString("N"))))),
            NullLogger<AmazonMusicMetadataService>.Instance);

    private sealed class MatrixHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class PositiveQobuzHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri!.AbsolutePath.Contains("autosuggest", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"query\":\"Si Ni Mbegu\",\"tracks\":[],\"albums\":[],\"artists\":[]}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"tracks\":{\"total\":1,\"items\":[{\"id\":473014411,\"title\":\"Si Ni Mbegu\",\"duration\":168," +
                    "\"isrc\":\"USA2P2699533\",\"performer\":{\"name\":\"Sailors 254\"},\"album\":{\"title\":\"Si Ni Mbegu\"}}]}," +
                    "\"albums\":{\"total\":0,\"items\":[]},\"artists\":{\"total\":0,\"items\":[]}}")
            });
        }
    }

    private sealed class MismatchingQobuzHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri!.AbsolutePath.Contains("autosuggest", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"query\":\"Si Ni Mbegu\",\"tracks\":[],\"albums\":[],\"artists\":[]}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"tracks\":{\"total\":1,\"items\":[{\"id\":999999999,\"title\":\"Different Song\",\"duration\":240," +
                    "\"isrc\":\"GBF9G2600002\",\"performer\":{\"name\":\"Someone Else\"},\"album\":{\"title\":\"Other\"}}]}," +
                    "\"albums\":{\"total\":0,\"items\":[]},\"artists\":{\"total\":0,\"items\":[]}}")
            });
        }
    }

    private sealed class BlockingAmazonGate : IDisposable
    {
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Released => _release.Task.IsCompleted;
        public void Release() => _release.TrySetResult(true);
        public Task WaitForReleaseAsync(CancellationToken ct)
            => _release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        public void Dispose() => Release();
    }

    private sealed class BlockingAmazonHandler(BlockingAmazonGate gate) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsolutePath.Contains("config.json", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"sessionId\":\"fixture\",\"deviceId\":\"fixture\",\"csrf\":\"fixture\"}")
                };
            }

            gate.Started.TrySetResult(true);
            await gate.WaitForReleaseAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"items\":[]}")
            };
        }
    }

    private sealed class MatrixWebHost : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "matrix-web-" + Guid.NewGuid().ToString("N"));
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
        public string ApplicationName { get; set; } = "test";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "matrix-content-" + Guid.NewGuid().ToString("N"));
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

}
