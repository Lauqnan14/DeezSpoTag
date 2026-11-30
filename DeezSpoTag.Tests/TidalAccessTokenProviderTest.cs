using System;
using System.Net;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class TidalAccessTokenProviderTest
{
    private sealed class StatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    [Fact]
    public async Task TidalCatalogLookup_KeepsFailureDistinctFromEmptyCatalog()
    {
        static TidalCatalogClient CreateClient(HttpStatusCode status, string body)
        {
            var http = new HttpClient(new StatusHandler(status, body));
            var transport = new TargetApiTransport(http) { SkipPacing = true, MaxAttempts = 1 };
            return new TidalCatalogClient(transport,
                _ => Task.FromResult<TidalTargetCredentials?>(new TidalTargetCredentials("app-token", "US")));
        }

        var rejected = await CreateClient(HttpStatusCode.Unauthorized, """{"subStatus":6007}""")
            .GetTracksByIsrcLookupAsync("USCM50700260", CancellationToken.None);
        Assert.True(rejected.IsOperationalFailure);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Empty(rejected.Tracks);

        var empty = await CreateClient(HttpStatusCode.OK, """{"data":[]}""")
            .GetTracksByIsrcLookupAsync("USCM50700260", CancellationToken.None);
        Assert.False(empty.IsOperationalFailure);
        Assert.Empty(empty.Tracks);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"errors\":[]}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":\"invalid\"}")]
    [InlineData("{\"data\":{\"type\":\"tracks\"}}")]
    [InlineData("[]")]
    public async Task CatalogLookup_MalformedSuccessIsNotAnEmptyCatalog(string body)
    {
        var transport = new TargetApiTransport(new HttpClient(new StatusHandler(HttpStatusCode.OK, body)))
            { SkipPacing = true, MaxAttempts = 1 };
        var catalog = new TidalCatalogClient(transport,
            _ => Task.FromResult<TidalTargetCredentials?>(new("token", "US")));
        var result = await catalog.GetTracksByIsrcLookupAsync("USCM50700260");
        Assert.True(result.IsOperationalFailure);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Contains("malformed", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CatalogLookup_ReadsNativeTotalFromResponseJson()
    {
        var transport = new TargetApiTransport(
            new HttpClient(new StatusHandler(HttpStatusCode.OK, "{\"data\":[],\"meta\":{\"total\":0}}")))
        {
            SkipPacing = true,
            MaxAttempts = 1
        };
        var catalog = new TidalCatalogClient(transport,
            _ => Task.FromResult<TidalTargetCredentials?>(new("token", "US")));

        var lookup = await catalog.GetTracksByIsrcLookupAsync("USCM50700260");

        Assert.True(lookup.Succeeded);
        Assert.Equal(0, lookup.Total);
    }

    [Fact]
    public async Task CatalogTokenDoesNotReuseOrOverwriteThePersonalToken()
    {
        var personal = BuildJwt(DateTimeOffset.UtcNow.AddHours(2));
        var credentials = new StubCredentialProvider(new("", "", personal, "", "user", "US", true));
        using var http = new HttpClient(new TokenHandler());
        var provider = new TidalAccessTokenProvider(new FixedHttpFactory(http), credentials);
        Assert.Equal(personal, await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal("refreshed-1", await ReadCatalogToken(provider));
        Assert.Equal(personal, await provider.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentAndDelayedCatalogRejectionsRefreshOnlyTheRejectedToken()
    {
        using var handler = new TokenHandler();
        using var http = new HttpClient(handler);
        var personal = BuildJwt(DateTimeOffset.UtcNow.AddHours(2));
        var provider = new TidalAccessTokenProvider(new FixedHttpFactory(http),
            new StubCredentialProvider(new("", "", personal, "", "user", "US", true)));
        Assert.Equal(personal, await provider.GetAccessTokenAsync(CancellationToken.None));
        var oldToken = await ReadCatalogToken(provider);
        var results = await Task.WhenAll(System.Linq.Enumerable.Range(0, 8).Select(_ => RefreshRejected(provider, oldToken)));
        Assert.All(results, Assert.True);
        Assert.Equal("refreshed-2", await ReadCatalogToken(provider));
        Assert.True(await RefreshRejected(provider, oldToken));
        Assert.Equal(2, handler.Requests);
        Assert.Equal(personal, await provider.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RejectedPersonalTokenUsesARealRefreshGrant()
    {
        using var handler = new TokenHandler();
        using var http = new HttpClient(handler);
        var provider = new TidalAccessTokenProvider(new FixedHttpFactory(http),
            new StubCredentialProvider(new("", "", "", "refresh-token", "user", "US", true)));
        var oldToken = await provider.GetAccessTokenAsync(CancellationToken.None);
        Assert.True(await RefreshRejected(provider, oldToken));
        Assert.NotEqual(oldToken, await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(2, handler.Requests);
        Assert.All(handler.Grants, grant => Assert.Contains("grant_type=refresh_token", grant));
    }

    [Fact]
    public async Task RejectedStaticPersonalTokenCannotBeReturnedAsRefreshed()
    {
        var provider = CreateProvider(BuildJwt(DateTimeOffset.UtcNow.AddHours(2)), out _);
        var rejected = await provider.GetAccessTokenAsync(CancellationToken.None);
        Assert.False(await RefreshRejected(provider, rejected));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAccessTokenAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(401, 2, 1)]
    [InlineData(403, 1, 0)]
    public async Task CatalogAuthRecoveryIsBoundedAndDoesNotRotateForPermissionErrors(int status, int expectedReads, int expectedRefreshes)
    {
        var reads = 0;
        var refreshes = 0;
        using var http = new HttpClient(new CallbackHandler(_ =>
        {
            Interlocked.Increment(ref reads);
            return new((HttpStatusCode)status) { Content = new StringContent("{}") };
        }));
        var transport = new TargetApiTransport(http) { SkipPacing = true, MaxAttempts = 1 };
        var constructor = typeof(TidalCatalogClient).GetConstructor([
            typeof(TargetApiTransport), typeof(Func<CancellationToken, Task<TidalTargetCredentials?>>),
            typeof(Uri), typeof(Func<string, CancellationToken, Task<bool>>)]);
        Assert.NotNull(constructor);
        var catalog = (TidalCatalogClient)constructor.Invoke([transport,
            (Func<CancellationToken, Task<TidalTargetCredentials?>>)(_ => Task.FromResult<TidalTargetCredentials?>(new("token", "US"))),
            null,
            (Func<string, CancellationToken, Task<bool>>)((_, _) => { refreshes++; return Task.FromResult(true); })]);
        var outcome = await catalog.GetTracksByIsrcLookupAsync("USCM50700260");
        Assert.True(outcome.IsOperationalFailure);
        Assert.Equal((HttpStatusCode)status, outcome.StatusCode);
        Assert.Equal(expectedReads, reads);
        Assert.Equal(expectedRefreshes, refreshes);
    }

    [Fact]
    public async Task LegacyCatalogReadPreservesOperationalFailure()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.Forbidden, "{}"));
        var catalog = new TidalCatalogClient(new TargetApiTransport(http) { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<TidalTargetCredentials?>(new("token", "US")));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => catalog.GetTracksByIsrcAsync("USCM50700260"));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task PersonalValidationRefreshesOnceAfterAnActualTokenRejection()
    {
        var validations = 0;
        var grants = 0;
        using var http = new HttpClient(new CallbackHandler(request =>
        {
            if (request.RequestUri!.Host == "auth.tidal.com")
            {
                grants++;
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(
                    new { access_token = "validation-" + grants, expires_in = 3600 })) };
            }
            validations++;
            return new(validations == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        }));
        var provider = new TidalAccessTokenProvider(new FixedHttpFactory(http),
            new StubCredentialProvider(new("", "", "", "refresh-token", "user", "US", true)));
        Assert.True(await provider.ValidateCredentialsAsync(CancellationToken.None));
        Assert.Equal(2, validations);
        Assert.Equal(2, grants);
    }

    [Fact]
    public async Task CatalogRejectionRecoversWithANewApplicationTokenAndTheConfiguredCountry()
    {
        var grants = 0;
        var reads = 0;
        using var http = new HttpClient(new CallbackHandler(request =>
        {
            if (request.RequestUri!.Host == "auth.tidal.com")
            {
                grants++;
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(
                    new { access_token = "catalog-" + grants, expires_in = 3600 })) };
            }
            reads++;
            Assert.Contains("countryCode=GB", request.RequestUri.Query);
            Assert.Equal("catalog-" + reads, request.Headers.Authorization!.Parameter);
            return new(reads == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
                { Content = new StringContent("{\"data\":[]}") };
        }));
        var provider = new TidalAccessTokenProvider(new FixedHttpFactory(http),
            new StubCredentialProvider(new("", "", "", "", "", "GB", false)));
        var catalog = new TidalCatalogClient(new TargetApiTransport(http) { SkipPacing = true, MaxAttempts = 1 },
            async token => new(await provider.GetCatalogAccessTokenAsync(token), await provider.GetCountryCodeAsync(token)),
            refreshRejectedToken: provider.RefreshRejectedTokenAsync);
        var outcome = await catalog.GetTracksByIsrcLookupAsync("USCM50700260");
        Assert.False(outcome.IsOperationalFailure);
        Assert.Empty(outcome.Tracks);
        Assert.Equal(2, grants);
        Assert.Equal(2, reads);
    }

    private static Task<string> ReadCatalogToken(TidalAccessTokenProvider provider)
    {
        var method = typeof(TidalAccessTokenProvider).GetMethod("GetCatalogAccessTokenAsync");
        Assert.NotNull(method);
        return (Task<string>)method.Invoke(provider, [CancellationToken.None])!;
    }

    private static Task<bool> RefreshRejected(TidalAccessTokenProvider provider, string token)
    {
        var method = typeof(TidalAccessTokenProvider).GetMethod("RefreshRejectedTokenAsync");
        Assert.NotNull(method);
        return (Task<bool>)method.Invoke(provider, [token, CancellationToken.None])!;
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(response(request));
    }

    private sealed class TokenHandler : HttpMessageHandler
    {
        private int _requests;
        public int Requests => _requests;
        public System.Collections.Concurrent.ConcurrentQueue<string> Grants { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Grants.Enqueue(await request.Content!.ReadAsStringAsync(token));
            var number = Interlocked.Increment(ref _requests);
            return new(HttpStatusCode.OK) { Content = new StringContent(
                JsonSerializer.Serialize(new { access_token = "refreshed-" + number, expires_in = 3600 })) };
        }
    }

    private sealed class FixedHttpFactory(HttpClient http) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => http;
    }

    private sealed class StubCredentialProvider : ITidalCredentialProvider
    {
        private readonly TidalOfficialCredentials _credentials;
        public int CallCount { get; private set; }

        public StubCredentialProvider(TidalOfficialCredentials credentials) => _credentials = credentials;

        public Task<TidalOfficialCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_credentials);
        }
    }

    private sealed class UnusedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => throw new InvalidOperationException("No HTTP call was expected for a supplied access token.");
    }

    private static string BuildJwt(DateTimeOffset expiry)
    {
        static string Encode(string json)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

        var payload = JsonSerializer.Serialize(new { exp = expiry.ToUnixTimeSeconds() });
        return $"{Encode("{\"alg\":\"none\"}")}.{Encode(payload)}.signature";
    }

    private static TidalAccessTokenProvider CreateProvider(string accessToken, out StubCredentialProvider credentials)
    {
        credentials = new StubCredentialProvider(new TidalOfficialCredentials(
            ClientId: string.Empty,
            ClientSecret: string.Empty,
            AccessToken: accessToken,
            RefreshToken: string.Empty,
            UserId: string.Empty,
            CountryCode: "US",
            CredentialsValid: true));
        return new TidalAccessTokenProvider(new UnusedHttpClientFactory(), credentials);
    }

    [Fact]
    public async Task GetAccessTokenAsync_UsesJwtExpiry_InsteadOfAssumedLifetime()
    {
        var token = BuildJwt(DateTimeOffset.UtcNow.AddHours(2));
        var provider = CreateProvider(token, out var credentials);

        Assert.Equal(token, await provider.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(token, await provider.GetAccessTokenAsync(CancellationToken.None));

        Assert.Equal(1, credentials.CallCount);
    }

    [Fact]
    public async Task GetAccessTokenAsync_RereadsCredentials_WhenSuppliedTokenAlreadyExpired()
    {
        var token = BuildJwt(DateTimeOffset.UtcNow.AddSeconds(-30));
        var provider = CreateProvider(token, out var credentials);

        await provider.GetAccessTokenAsync(CancellationToken.None);
        await provider.GetAccessTokenAsync(CancellationToken.None);

        Assert.Equal(2, credentials.CallCount);
    }

    [Fact]
    public async Task GetAccessTokenAsync_DoesNotServeTokenExpiringInsideRefreshBuffer()
    {
        var token = BuildJwt(DateTimeOffset.UtcNow.AddSeconds(45));
        var provider = CreateProvider(token, out var credentials);

        await provider.GetAccessTokenAsync(CancellationToken.None);
        await provider.GetAccessTokenAsync(CancellationToken.None);

        Assert.Equal(2, credentials.CallCount);
    }

    [Fact]
    public async Task UsablePersonalTokenDoesNotWaitBehindAnApplicationRefresh()
    {
        var token = BuildJwt(DateTimeOffset.UtcNow.AddHours(2));
        var provider = CreateProvider(token, out _);
        Assert.Equal(token, await provider.GetAccessTokenAsync(CancellationToken.None));
        var gate = (SemaphoreSlim)typeof(TidalAccessTokenProvider).GetField("_tokenGate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;
        await gate.WaitAsync();
        Task<string>? lookup = null;
        try
        {
            lookup = provider.GetAccessTokenAsync(CancellationToken.None);
            Assert.Equal(token, await lookup.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            gate.Release();
            if (lookup is not null) await lookup;
        }
    }

    [Fact]
    public async Task Invalidate_ForcesCredentialReread()
    {
        var provider = CreateProvider(BuildJwt(DateTimeOffset.UtcNow.AddHours(2)), out var credentials);

        await provider.GetAccessTokenAsync(CancellationToken.None);
        provider.Invalidate();
        await provider.GetAccessTokenAsync(CancellationToken.None);

        Assert.Equal(2, credentials.CallCount);
    }
}
