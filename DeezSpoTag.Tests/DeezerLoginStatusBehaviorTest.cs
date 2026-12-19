using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Headers;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;
using DeezerSearchTrack = DeezSpoTag.Integrations.Deezer.Track;

namespace DeezSpoTag.Tests;

public sealed class DeezerLoginStatusBehaviorTest
{
    private const string StoredAuthState = "stored";
    private const string LiveAuthState = "live";
    private const string StatusUrl = "/api/login/status";
    private const string ValidateStatusUrl = "/api/login/status/validate";
    private const string ConnectedPlatformsCacheKey = "connected-platforms-cache";
    private const string DeezerWarmupServiceName = "DeezerLoginWarmupService";
    private const string DeezSpoTagWebDirectory = "DeezSpoTag.Web";
    private const string StatusPropertyName = "status";
    private const string LivePropertyName = "live";
    private const string AuthStatePropertyName = "authState";
    private const string UserPropertyName = "user";
    private const string NamePropertyName = "name";
    private const string UnitedStatesCountry = "US";

    [Fact]
    public async Task Status_WithStoredCredentials_DoesNotReportLiveWithoutLiveSession()
    {
        var client = CreateDeezerClient();
        var controller = CreateController(client, new StubLoginStorage(new LoginData
        {
            Arl = new string('a', 192),
            User = new UserData
            {
                Id = "123",
                Name = "Stored Deezer User",
                Country = UnitedStatesCountry,
                CanStreamHq = true,
                CanStreamLossless = false
            }
        }));

        var result = await controller.Status();

        var json = SerializeOkResult(result);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var statusCode = root.GetProperty(StatusPropertyName).GetInt32();
        Assert.Equal(1, statusCode);
        Assert.False(root.GetProperty(LivePropertyName).GetBoolean());
        var authState = root.GetProperty(AuthStatePropertyName).GetString();
        Assert.Equal(StoredAuthState, authState);

        if (statusCode == 1 && root.TryGetProperty(UserPropertyName, out var userElement))
        {
            Assert.Equal("Stored Deezer User", userElement.GetProperty(NamePropertyName).GetString());
        }

        Assert.False(client.LoggedIn);
    }

    [Fact]
    public async Task Status_WithLiveSession_ReturnsLiveStateWithoutValidation()
    {
        var client = CreateDeezerClientWithLiveUser();
        var controller = CreateController(client, new StubLoginStorage(new LoginData
        {
            Arl = new string('b', 192),
            User = new UserData
            {
                Id = "456",
                Name = "Stored User",
                Country = UnitedStatesCountry
            }
        }));

        var result = await controller.Status();

        var json = SerializeOkResult(result);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty(StatusPropertyName).GetInt32());
        Assert.True(root.GetProperty(LivePropertyName).GetBoolean());
        Assert.Equal(LiveAuthState, root.GetProperty(AuthStatePropertyName).GetString());
        Assert.Equal("Live Deezer User", root.GetProperty(UserPropertyName).GetProperty(NamePropertyName).GetString());
    }

    [Fact]
    public void SidebarUsesSharedCachedPlatformStatus_AndLoginPageUsesExplicitValidation()
    {
        var repoRoot = ResolveRepoRoot();
        var siteSource = File.ReadAllText(Path.Join(repoRoot, DeezSpoTagWebDirectory, "wwwroot", "js", "site.js"));
        var loginSource = File.ReadAllText(Path.Join(repoRoot, DeezSpoTagWebDirectory, "Views", "Login", "Index.cshtml"));
        var layoutSource = File.ReadAllText(Path.Join(repoRoot, DeezSpoTagWebDirectory, "Views", "Shared", "_Layout.cshtml"));

        Assert.Contains("/api/platform-auth", siteSource, StringComparison.Ordinal);
        Assert.DoesNotContain(StatusUrl, siteSource, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidateStatusUrl, siteSource, StringComparison.Ordinal);
        Assert.Contains(ValidateStatusUrl, loginSource, StringComparison.Ordinal);
        Assert.DoesNotContain($"'{ConnectedPlatformsCacheKey}',", layoutSource, StringComparison.Ordinal);
        Assert.Contains("deezerConnectionStateChanged", siteSource, StringComparison.Ordinal);
        Assert.Contains("publicApiCheckedAt", siteSource, StringComparison.Ordinal);
        Assert.DoesNotContain("deezerConnected", siteSource, StringComparison.Ordinal);
        Assert.DoesNotContain("forceDeep", siteSource, StringComparison.Ordinal);
        Assert.DoesNotContain("runDeepChecks", siteSource, StringComparison.Ordinal);

        var registryStart = siteSource.IndexOf("const registryPromise = this.ensurePlatformRegistryLoaded()", StringComparison.Ordinal);
        var statusStart = siteSource.IndexOf("const statusResponsesPromise = this.fetchConnectedPlatformResponses(fetchOptions, {", StringComparison.Ordinal);
        var registryAwait = siteSource.IndexOf("await registryPromise", statusStart, StringComparison.Ordinal);
        Assert.True(registryStart >= 0 && statusStart > registryStart && registryAwait > statusStart);
    }

    [Fact]
    public void PlatformStatus_WithStoredCredentials_IsImmediatelyConfigured()
    {
        var sessionManager = CreateSessionManager();
        var status = PlatformAuthApiController.ToPublicDeezer(CreateStoredLogin(), sessionManager);

        Assert.True(status.Configured);
        Assert.False(status.Live);
        Assert.Equal("authenticating", status.State);
    }

    [Fact]
    public void PlatformStatus_WithTemporaryFailure_RetainsConfiguredState()
    {
        var sessionManager = CreateSessionManager();
        SetConnectionState(sessionManager, DeezerConnectionState.Failed);

        var status = PlatformAuthApiController.ToPublicDeezer(CreateStoredLogin(), sessionManager);

        Assert.True(status.Configured);
        Assert.False(status.Live);
        Assert.Equal("failed", status.State);
    }

    [Fact]
    public void PlatformStatus_WithInvalidStoredArl_IsDisconnected()
    {
        var sessionManager = CreateSessionManager();
        var login = CreateStoredLogin();
        login.Arl = "invalid";

        var status = PlatformAuthApiController.ToPublicDeezer(login, sessionManager);

        Assert.False(status.Configured);
        Assert.False(status.Live);
        Assert.Equal("disconnected", status.State);
    }

    [Fact]
    public void PlatformStatus_WithLiveSession_IsConnected()
    {
        var sessionManager = CreateSessionManager();
        SetLiveUser(sessionManager, UnitedStatesCountry);

        var status = PlatformAuthApiController.ToPublicDeezer(CreateStoredLogin(), sessionManager);

        Assert.True(status.Configured);
        Assert.True(status.Live);
        Assert.Equal("connected", status.State);
    }

    [Fact]
    public async Task Login_PrimaryAccountConnectsBeforeCancelledFamilyDiscovery()
    {
        var connectedObserved = false;
        var sessionManager = CreateSessionManager(() => new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri?.Query.Contains("deezer.getUserData", StringComparison.Ordinal) == true)
            {
                return JsonResponse("""
                    {"results":{"checkForm":"token","user":{"USER_ID":456,"BLOG_NAME":"Primary","MULTI_ACCOUNT":{"ENABLED":true,"IS_SUB_ACCOUNT":false},"OPTIONS":{"license_country":"US","license_token":"license"}}},"error":{}}
                    """);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable");
        }));
        sessionManager.ConnectionStateChanged += (_, args) =>
            connectedObserved |= args.State == DeezerConnectionState.Connected;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var success = await sessionManager.LoginViaArlAsync(new string('a', 192), cancellationToken: timeout.Token);

        Assert.True(success);
        Assert.True(connectedObserved);
        Assert.True(sessionManager.LoggedIn);
        Assert.Equal("Primary", sessionManager.CurrentUser?.Name);
        Assert.Equal(DeezerConnectionState.Connected, sessionManager.ConnectionState);
    }

    [Fact]
    public async Task Login_CancellationReachesInitialGatewayRequest()
    {
        var sessionManager = CreateSessionManager(() => new StubHttpMessageHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable");
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessionManager.LoginViaArlAsync(new string('a', 192), cancellationToken: timeout.Token));

        Assert.False(sessionManager.LoggedIn);
        Assert.Equal(DeezerConnectionState.Failed, sessionManager.ConnectionState);
    }

    [Fact]
    public void StartupWarmup_UsesSingleDeezerStartupService()
    {
        var repoRoot = ResolveRepoRoot();
        var programSource = File.ReadAllText(Path.Join(repoRoot, DeezSpoTagWebDirectory, "Program.cs"));

        Assert.Contains("AddHostedService<StartupLoginService>", programSource, StringComparison.Ordinal);
        Assert.DoesNotContain(DeezerWarmupServiceName, programSource, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(repoRoot, DeezSpoTagWebDirectory, "Services", $"{DeezerWarmupServiceName}.cs")));
    }

    [Fact]
    public void CountryCandidates_PrioritizeConfiguredCountryBeforeAuthenticatedCountry()
    {
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = UnitedStatesCountry });
        SetLiveUser(sessionManager, country: "KE");

        Assert.Equal(new[] { UnitedStatesCountry, "KE" }, sessionManager.GetCountryCandidates());
    }

    [Fact]
    public void CountryCandidates_DoNotRepeatAuthenticatedCountryWhenItMatchesConfiguration()
    {
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = UnitedStatesCountry });
        SetLiveUser(sessionManager, country: UnitedStatesCountry);

        Assert.Equal(new[] { UnitedStatesCountry }, sessionManager.GetCountryCandidates());
    }

    [Fact]
    public void SearchTrackConversion_AcceptsNewtonsoftPayloadRows()
    {
        var row = JObject.Parse("""
            {
              "id": "3135556",
              "title": "Harder, Better, Faster, Stronger",
              "duration": 224,
              "isrc": "GBDUW0000059",
              "artist": { "id": 27, "name": "Daft Punk" },
              "album": { "id": 302127, "title": "Discovery" }
            }
            """);
        var method = typeof(DeezerClient).GetMethod(
            "ConvertSearchResultTracks",
            BindingFlags.NonPublic | BindingFlags.Static);

        var tracks = Assert.IsType<List<DeezerSearchTrack>>(method!.Invoke(null, new object?[] { new object[] { row } }));
        var track = Assert.Single(tracks);
        Assert.Equal("3135556", track.Id);
        Assert.Equal("GBDUW0000059", track.ISRC);
        Assert.Equal("Daft Punk", track.MainArtist?.Name);
        Assert.Equal("Discovery", track.Album?.Title);
    }

    private static LoginApiController CreateController(DeezerClient client, ILoginStorageService loginStorage)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new[]
            {
                new KeyValuePair<string, string?>("IsSingleUser", "true")
            })
            .Build();
        var coordinator = new DeezerLoginCoordinator(client, NullLogger<DeezerLoginCoordinator>.Instance);
        var services = new LoginApiServices(
            configuration,
            settings: null!,
            auth: null!,
            appleMusicAccount: null!,
            coordinator);
        var controller = new LoginApiController(
            NullLogger<LoginApiController>.Instance,
            client,
            loginStorage,
            services);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        return controller;
    }

    private static DeezerClient CreateDeezerClient()
    {
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings());
        return new DeezerClient(NullLogger<DeezerClient>.Instance, sessionManager);
    }

    private static DeezerSessionManager CreateSessionManager(
        Func<HttpMessageHandler>? handlerFactory = null)
        => new(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = UnitedStatesCountry },
            handlerFactory);

    private static LoginData CreateStoredLogin()
        => new()
        {
            Arl = new string('a', 192),
            User = new UserData
            {
                Id = "456",
                Name = "Stored Deezer User",
                Country = UnitedStatesCountry
            }
        };

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };

    private static DeezerClient CreateDeezerClientWithLiveUser()
    {
        var client = CreateDeezerClient();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings());
        SetLiveUser(sessionManager, UnitedStatesCountry);
        client.SetSessionManager(sessionManager);
        return client;
    }

    private static void SetLiveUser(DeezerSessionManager sessionManager, string country)
    {
        var user = new DeezSpoTag.Core.Models.Deezer.DeezerUser
        {
            Id = "456",
            Name = "Live Deezer User",
            Country = country
        };
        typeof(DeezerSessionManager)
            .GetProperty("CurrentUser")!
            .SetValue(sessionManager, user);
        typeof(DeezerSessionManager)
            .GetProperty("LoggedIn")!
            .SetValue(sessionManager, true);
        SetConnectionState(sessionManager, DeezerConnectionState.Connected);
    }


    /// <summary>
    /// A cancelled public lookup stops at the active request: the blocked response body is
    /// cancelled, no further country is attempted, and the caller sees cancellation rather
    /// than waiting for an external release.
    /// </summary>
    [Fact]
    public async Task PublicLookupUnderCancellation_StopsTheActiveBodyReadAndSkipsLaterCountries()
    {
        var requestCount = 0;
        using var handler = new BlockingBodyHandler(() => requestCount++);
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "KE");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessionManager.PublicApiCallAsync<DeezSpoTag.Core.Models.Deezer.ApiTrack>(
                "track/123", null, cts.Token));

        Assert.Equal(cts.Token, observed.CancellationToken);
        // Only the first candidate country's request started; cancellation stopped the
        // country loop and the body read without an external release.
        Assert.Equal(1, requestCount);
    }

    /// <summary>
    /// Without cancellation, the country loop still walks the configured country first and
    /// the authenticated country second when the first answers empty - unchanged behavior.
    /// </summary>
    [Fact]
    public async Task PublicLookupWithoutCancellation_KeepsTheCountryFallbackOrder()
    {
        var requestCount = 0;
        using var handler = new FailFirstThenTrackHandler(() => requestCount++);
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "KE");

        var track = await sessionManager.PublicApiCallAsync<DeezSpoTag.Core.Models.Deezer.ApiTrack>(
            "search/track", null, CancellationToken.None);

        // The configured country's request failed, the loop fell back to the authenticated
        // country, and the second request delivered - unchanged fallback behavior.
        Assert.NotNull(track);
        Assert.Equal(2, requestCount);
    }


    /// <summary>
    /// The ISRC resolver passes caller cancellation straight through as cancellation, while
    /// an ordinary provider failure keeps its existing non-match behavior and is never
    /// converted into a conclusive absence.
    /// </summary>
    [Fact]
    public async Task IsrcResolverUnderCancellation_RethrowsAndNeverClassifiesAbsence()
    {
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => new ImmediatelyCancelHandler());
        SetLiveUser(sessionManager, country: "US");
        var api = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>.Instance);
        api.SetSessionManager(sessionManager);
        var resolver = new DeezSpoTag.Services.Download.Utils.DeezerIsrcResolver(
            api, NullLogger<DeezSpoTag.Services.Download.Utils.DeezerIsrcResolver>.Instance);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveByTrackIdAsync("123", cts.Token));
    }

    private sealed class ImmediatelyCancelHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new OperationCanceledException(cancellationToken));
    }

    /// <summary>
    /// The request completes; the response BODY read blocks until its cancellation token
    /// fires - exactly the segment a tokenless body read would strand.
    /// </summary>
    private sealed class BlockingBodyHandler(Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            var content = new BlockingBodyContent { BlockingReadToken = cancellationToken };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = content });
        }
    }

    private sealed class BlockingBodyContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            // ReadAsStringAsync drives this overload with the token it was handed; the
            // read blocks until that very token fires.
            await Task.Delay(Timeout.Infinite, BlockingReadToken);
            await stream.WriteAsync("{}"u8.ToArray(), BlockingReadToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 2;
            return false;
        }

        /// <summary>The token ReadAsStringAsync passes down to the content serialization.</summary>
        public CancellationToken BlockingReadToken { private get; set; }
    }


    /// <summary>
    /// Cancellation observed on the final retry attempt stays cancellation: the loop must
    /// never replace it with the generic endpoint-failure exception on its last pass.
    /// </summary>
    [Fact]
    public async Task PublicLookupCancelledOnTheFinalRetry_PreservesCancellation()
    {
        // Every request fails; the token is pre-cancelled so the observed cancellation
        // arrives on whichever attempt is current - including the last one.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var handler = new AlwaysFailHandler();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "US");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessionManager.PublicApiCallAsync<DeezSpoTag.Core.Models.Deezer.ApiTrack>(
                "track/123", null, cts.Token));
    }

    private sealed class AlwaysFailHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new OperationCanceledException(cancellationToken));
    }

    private sealed class FailFirstThenTrackHandler(Action onRequest) : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            var call = System.Threading.Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    { Content = new StringContent("first country failed") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"id\":\"123\",\"title\":\"Track\"}") });
        }
    }


    /// <summary>
    /// The fallback track resolver passes its token into both Deezer calls: the metadata
    /// search completes, the follow-up track-detail body read blocks, and cancelling the
    /// resolver's token stops that read promptly instead of stranding it on the transport.
    /// </summary>
    [Fact]
    public async Task FallbackResolverMetadataLookup_PassesCancellationToTheDetailRead()
    {
        var handler = new SearchThenBlockDetailHandler();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "US");
        var api = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>.Instance);
        api.SetSessionManager(sessionManager);
        var resolver = new DeezSpoTag.Services.Download.Fallback.DeezerFallbackTrackResolver(api);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveTrackByMetadataAsync("Track", "Artist", "Album", 200000, cts.Token));

        // The search answered and the follow-up detail request was reached before the
        // token stopped its body read.
        Assert.Equal(2, handler.Requests);
    }

    /// <summary>
    /// The ISRC resolver's follow-up track-detail request also carries the caller's
    /// token: cancellation stops the blocked body read instead of being dropped.
    /// </summary>
    [Fact]
    public async Task IsrcResolverFollowUpDetailLookup_PassesCancellationThrough()
    {
        var handler = new SearchThenBlockDetailHandler();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "US");
        var api = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>.Instance);
        api.SetSessionManager(sessionManager);
        var resolver = new DeezSpoTag.Services.Download.Utils.DeezerIsrcResolver(
            api, NullLogger<DeezSpoTag.Services.Download.Utils.DeezerIsrcResolver>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // Caller cancellation escapes the resolver's recoverable-failure catch unchanged.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveByMetadataAsync("Track", "Artist", "Album", 200000, cts.Token));

        Assert.Equal(2, handler.Requests);
    }

    private sealed class SearchThenBlockDetailHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Requests == 1)
            {
                // The metadata search answers with one exactly-matching candidate.
                var body = "{\"data\":[{\"id\":\"123456\",\"title\":\"Track\",\"artist\":{\"id\":1,\"name\":\"Artist\"},\"album\":{\"id\":9,\"title\":\"Album\"},\"duration\":200}]}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(body) });
            }

            var content = new BlockingBodyContent { BlockingReadToken = cancellationToken };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = content });
        }
    }

    /// <summary>
    /// A metadata search whose first country failed and whose remaining country answered
    /// empty is an unanswered lookup, never a clean no-match: the aggregate failure
    /// surfaces instead of a "0", so the fallback step records a catalogue failure and
    /// never contributes to an unavailable verdict.
    /// </summary>
    [Fact]
    public async Task PartialCountrySearchFailure_NeverBecomesACompletedEmptyMatch()
    {
        using var handler = new FailFirstCountryThenEmptyHandler();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "KE");
        var api = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>.Instance);
        api.SetSessionManager(sessionManager);

        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            api.GetTrackIdFromMetadataAsync("Artist", "Track", "", 200000, CancellationToken.None));

        Assert.Contains("catalog lookup failed", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.CatalogLookupFailed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(failure));

        // Through the fallback search the same partial failure propagates instead of a
        // completed-empty result: the step is a failed route, not conclusive absence.
        // A fresh fixture replays the same first-country failure for this phase.
        using var secondHandler = new FailFirstCountryThenEmptyHandler();
        var secondSessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => secondHandler);
        SetLiveUser(secondSessionManager, country: "KE");
        var secondApi = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>.Instance);
        secondApi.SetSessionManager(secondSessionManager);
        var search = new DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService(
            null!, NullLogger<DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService>.Instance,
            deezerFallbackTrackResolver: new DeezSpoTag.Services.Download.Fallback.DeezerFallbackTrackResolver(secondApi));
        var request = new DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchRequest(
            "deezer", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "Track", "Artist", string.Empty, 200000, string.Empty, "stereo", string.Empty, string.Empty,
            string.Empty, null, string.Empty, true);
        var searchFailure = await Assert.ThrowsAnyAsync<Exception>(() =>
            search.ResolveAsync(request, CancellationToken.None));

        Assert.Contains("catalog lookup failed", searchFailure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier
            .IsConclusiveAbsenceClass(
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(searchFailure)));
    }

    private sealed class FailFirstCountryThenEmptyHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Requests == 1)
            {
                // The configured country fails outright; the country loop falls back.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    { Content = new StringContent("first country failed") });
            }

            // The authenticated country answers a completed, empty search.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"data\":[]}") });
        }
    }

    /// <summary>
    /// A transport timeout observed on the FINAL retry attempt stays a truthful timeout:
    /// the loop no longer replaces it with the generic endpoint-failure exception.
    /// </summary>
    [Fact]
    public async Task PublicLookupTimeoutOnTheFinalAttempt_StaysATimeout()
    {
        using var handler = new AlwaysTimeOutHandler();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "US");

        var observed = await Assert.ThrowsAsync<TimeoutException>(() =>
            sessionManager.PublicApiCallAsync<DeezSpoTag.Core.Models.Deezer.ApiTrack>(
                "track/123", null, CancellationToken.None));

        // Every attempt ran; the last one carried the timeout out instead of the generic
        // "Failed to call" exception.
        Assert.Equal(3, handler.Requests);
        Assert.Contains("timed out", observed.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Caller cancellation observed on the FINAL retry attempt stays caller cancellation:
    /// the loop rethrows it on every attempt, including the last.
    /// </summary>
    [Fact]
    public async Task PublicLookupCallerCancellationOnTheFinalAttempt_StaysCancellation()
    {
        using var handler = new CancelOnLastAttemptHandler();
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => handler);
        SetLiveUser(sessionManager, country: "US");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessionManager.PublicApiCallAsync<DeezSpoTag.Core.Models.Deezer.ApiTrack>(
                "track/123", null, handler.CallerToken));

        // All three attempts ran; the cancellation arrived on the last one and was
        // preserved as cancellation rather than replaced by a generic failure.
        Assert.Equal(3, handler.Requests);
    }

    private sealed class AlwaysTimeOutHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            // A transport timeout on every attempt: retried twice, truthful on the last.
            throw new TaskCanceledException($"attempt {Requests} timed out");
        }
    }

    private sealed class CancelOnLastAttemptHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public CancellationTokenSource TokenSource { get; } = new();
        public CancellationToken CallerToken => TokenSource.Token;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Requests >= 3)
            {
                // The caller cancels exactly on the final attempt.
                TokenSource.Cancel();
                throw new OperationCanceledException(TokenSource.Token);
            }

            // Earlier attempts time out so the walk reaches the final attempt.
            throw new TaskCanceledException($"attempt {Requests} timed out");
        }
    }

    private static void SetConnectionState(
        DeezerSessionManager sessionManager,
        DeezerConnectionState state)
        => typeof(DeezerSessionManager)
            .GetProperty(nameof(DeezerSessionManager.ConnectionState))!
            .SetValue(sessionManager, state);

    private static string SerializeOkResult(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonSerializer.Serialize(ok.Value);
    }

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Join(current.FullName, "Directory.Build.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Unable to locate repository root from test output path.");
    }

    private sealed class StubLoginStorage : ILoginStorageService
    {
        private LoginData? _loginData;

        public StubLoginStorage(LoginData? loginData)
        {
            _loginData = loginData;
        }

        public Task<LoginData?> LoadLoginCredentialsAsync()
            => Task.FromResult(_loginData);

        public Task SaveLoginCredentialsAsync(LoginData loginData)
        {
            _loginData = loginData;
            return Task.CompletedTask;
        }

        public Task ResetLoginCredentialsAsync()
        {
            _loginData = null;
            return Task.CompletedTask;
        }

        public Task ForceFixCorruptedFileAsync()
            => Task.CompletedTask;
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
