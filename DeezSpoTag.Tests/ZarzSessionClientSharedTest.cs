using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Tests for the single Zarz session client shared by the Amazon and Qobuz download services,
/// including each service's provider-specific identity.
/// </summary>
public sealed class ZarzSessionClientSharedTest
{
    [Fact]
    public void BuildUri_TrimsBaseAndPath()
    {
        var client = Client("Amazon", "amazon", "amzn@2.2.0", "/dl/amazeamazeamaze", "amazeamazeamaze");
        Assert.Equal("https://api.zarz.moe/v2/tickets", client.BuildUri("/tickets").ToString());
        Assert.Equal("https://api.zarz.moe/v2/tickets", client.BuildUri("tickets").ToString());
    }

    [Fact]
    public void BuildFailure_IncludesStatusAndTrimmedBody()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("  retry later  ")
        };
        var message = ZarzSessionClient.BuildFailure("Amazon session bootstrap", response, "  retry later  ");
        Assert.Equal("Amazon session bootstrap failed with HTTP 429: retry later", message);
    }

    [Theory]
    [InlineData("2026-10-31T10:15:00Z", true)]
    [InlineData("not-a-date", false)]
    [InlineData(null, false)]
    public void ParseExpiry_AcceptsOnlyParseableDates(string? value, bool expected)
        => Assert.Equal(expected, ZarzSessionClient.ParseExpiry(value).HasValue);

    [Fact]
    public void AmazonAndQobuz_ConfigureTheSameProtocolWithDifferentIdentities()
    {
        var amazon = CreateClient(typeof(AmazonDownloadService), CreateAmazonService());
        var qobuz = CreateClient(typeof(QobuzDownloadService), CreateQobuzService());
        Assert.Equal("amazon", amazon.Source);
        Assert.Equal("amzn@2.3.12", amazon.AppVersion);
        Assert.Equal("/dl/amazeamazeamaze", amazon.DownloadPath);
        Assert.Equal("amazeamazeamaze", amazon.ResourcePrefix);
        Assert.Equal("Amazon", amazon.ProviderName);
        Assert.Equal("qobuz", qobuz.Source);
        Assert.Equal("qobuz-web@1.2.21", qobuz.AppVersion);
        Assert.Equal("/dl/qbz", qobuz.DownloadPath);
        Assert.Equal("qbz", qobuz.ResourcePrefix);
        Assert.Equal("Qobuz", qobuz.ProviderName);
        Assert.Equal(amazon.BaseUrl, qobuz.BaseUrl);
    }

    [Fact]
    public void AllFourProviders_UseTheSharedSignedClientWithRetainedIdentities()
    {
        var amazon = CreateClient(typeof(AmazonDownloadService), CreateAmazonService());
        var qobuz = CreateClient(typeof(QobuzDownloadService), CreateQobuzService());
        var tidalField = typeof(TidalDownloadService).GetField("_zarz", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(tidalField);
        var tidal = Assert.IsType<ZarzSessionClient>(tidalField!.GetValue(
            new TidalDownloadService(NullLogger<TidalDownloadService>.Instance, null!, null!,
                new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance)))).Options;
        var deezer = CreateClient(typeof(DeezerPublicDownloadService), CreateDeezerService());

        Assert.Equal(new[] { "amazon", "qobuz", "tidal", "deezer" }, new[] { amazon.Source, qobuz.Source, tidal.Source, deezer.Source });
        Assert.Equal(new[] { "amazeamazeamaze", "qbz", "tid", "dzr" },
            new[] { amazon.ResourcePrefix, qobuz.ResourcePrefix, tidal.ResourcePrefix, deezer.ResourcePrefix });
        Assert.Equal(new[] { "amzn@2.3.12", "qobuz-web@1.2.21", "tidal-web@1.2.5", "deezer@1.3.5" },
            new[] { amazon.AppVersion, qobuz.AppVersion, tidal.AppVersion, deezer.AppVersion });
        Assert.Equal("Deezer", deezer.ProviderName);
        Assert.Equal("/dl/dzr", deezer.DownloadPath);
        Assert.All(new[] { amazon, qobuz, tidal, deezer }, options =>
            Assert.Equal("https://api.zarz.moe/v2", options.BaseUrl));
    }

    private static DeezerPublicDownloadService CreateDeezerService()
        => new(NullLogger<DeezerPublicDownloadService>.Instance,
            new StubDeezerProviderRegistry(),
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance),
            null!);

    private sealed class StubDeezerProviderRegistry : IDeezerPublicProviderRegistry
    {
        public Task<IReadOnlyList<DeezerPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DeezerPublicProvider>>(Array.Empty<DeezerPublicProvider>());
        public Task<IReadOnlyList<DeezerPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<DeezerPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<DeezerPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private static ZarzSessionClient Client(string providerName, string source, string appVersion, string downloadPath, string prefix)
        => new(new ZarzSessionClientOptions(source, providerName, appVersion, "https://api.zarz.moe/v2", downloadPath, prefix,
            ZarzSignedSessionContract.BuildBootstrapQuery, ZarzSignedSessionContract.ResolveVerificationUrl,
            ZarzSignedSessionContract.ExchangeGrantAsync, ZarzSignedSessionContract.RefreshPath),
            () => new HttpClient(new StubHandler()), new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance));

    private static ZarzSessionClientOptions CreateClient(Type serviceType, object service)
    {
        var field = serviceType.GetField("_zarz", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var client = Assert.IsType<ZarzSessionClient>(field.GetValue(service));
        return client.Options;
    }

    private static AmazonDownloadService CreateAmazonService()
        => new(NullLogger<AmazonDownloadService>.Instance, null!,
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance), null);

    private static QobuzDownloadService CreateQobuzService()
        => new(NullLogger<QobuzDownloadService>.Instance, Options.Create(new QobuzApiConfig()),
            null!, new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance),
            new StubProviderRegistry());

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class StubProviderRegistry : IQobuzPublicProviderRegistry
    {
        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<QobuzPublicProvider>>(Array.Empty<QobuzPublicProvider>());
        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<QobuzPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
