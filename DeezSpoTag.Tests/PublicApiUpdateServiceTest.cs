using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class PublicApiUpdateServiceTest
{
    [Fact]
    public async Task Check_DetectsDeezerUpdate_AndProtocolBlockedQobuz()
    {
        using var fixture = new Fixture();
        var status = await fixture.Service.CheckAsync(force: true, CancellationToken.None);

        var deezer = Assert.Single(status.Providers, p => p.Slug == "deezer");
        Assert.True(deezer.UpdateAvailable);
        Assert.Equal("deezer@1.3.6", deezer.LatestAppVersion);
        Assert.False(deezer.ProtocolBlocked);

        var qobuz = Assert.Single(status.Providers, p => p.Slug == "qobuz");
        Assert.True(qobuz.UpdateAvailable);
        Assert.True(qobuz.ProtocolBlocked);
    }

    [Fact]
    public async Task Apply_ProtocolBlockedRequiresAcknowledgement()
    {
        using var fixture = new Fixture();
        await fixture.Service.CheckAsync(force: true, CancellationToken.None);

        await Assert.ThrowsAsync<PublicApiProtocolUpdateException>(
            () => fixture.Service.ApplyAsync("qobuz", acknowledgeProtocolChange: false, CancellationToken.None));
        Assert.Equal("qobuz-web@1.2.21", fixture.Catalog.Get("qobuz").AppVersion);

        await fixture.Service.ApplyAsync("qobuz", acknowledgeProtocolChange: true, CancellationToken.None);
        Assert.Equal("qobuz-web@1.2.22", fixture.Catalog.Get("qobuz").AppVersion);
    }

    [Fact]
    public async Task Apply_AndRollback_Deezer()
    {
        using var fixture = new Fixture();
        await fixture.Service.ApplyAsync("deezer", acknowledgeProtocolChange: false, CancellationToken.None);
        Assert.Equal("deezer@1.3.6", fixture.Catalog.Get("deezer").AppVersion);

        await fixture.Service.RollbackAsync("deezer", CancellationToken.None);
        Assert.Equal("deezer@1.3.5", fixture.Catalog.Get("deezer").AppVersion);
    }

    [Fact]
    public async Task AutoUpdate_AppliesUpdate_WhenNoProviderIsEnabled()
    {
        using var fixture = new Fixture();
        // The fixture registers no public providers at all, so every named provider is
        // disabled. Update lookups are the one behaviour that continues while disabled.
        var settings = fixture.SettingsService.LoadSettings();
        settings.PublicApiAutoUpdateEnabled = true;
        fixture.SettingsService.SaveSettings(settings);

        var applied = await fixture.Service.AutoUpdateOnceAsync(CancellationToken.None);

        Assert.Equal(1, applied);
        Assert.Equal("deezer@1.3.6", fixture.Catalog.Get("deezer").AppVersion);
        // Qobuz is protocol-blocked, so its update is not applied automatically.
        Assert.Equal("qobuz-web@1.2.21", fixture.Catalog.Get("qobuz").AppVersion);
    }

    [Fact]
    public async Task Check_ShaMismatch_IsRejectedPerProvider()
    {
        using var fixture = new Fixture(corruptDeezerSha: true);
        var status = await fixture.Service.CheckAsync(force: true, CancellationToken.None);

        var deezer = Assert.Single(status.Providers, p => p.Slug == "deezer");
        Assert.False(deezer.UpdateAvailable);
        Assert.NotNull(deezer.Error);
        Assert.Equal("deezer@1.3.5", fixture.Catalog.Get("deezer").AppVersion);
    }

    [Fact]
    public async Task GetStatus_CachesWithinInterval()
    {
        using var fixture = new Fixture();
        await fixture.Service.GetStatusAsync(CancellationToken.None);
        await fixture.Service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(1, fixture.Handler.RegistryHits);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;
        private readonly TestConfigRootScope _scope;

        public Fixture(bool corruptDeezerSha = false)
        {
            _root = Path.Combine(Path.GetTempPath(), "dst-pubapi-upd-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _scope = new TestConfigRootScope(_root);
            Catalog = new PublicApiDefinitionCatalog();
            Handler = new RegistryHandler(corruptDeezerSha);
            var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            SettingsService = settings;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
                ["DataDirectory"] = _root
            }).Build();
            var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
            Service = new PublicApiUpdateService(
                new StubFactory(Handler),
                Catalog,
                settings,
                repository,
                NullNotificationSink.Instance,
                NullLogger<PublicApiUpdateService>.Instance);
        }

        public DeezSpoTagSettingsService SettingsService { get; }

        public PublicApiDefinitionCatalog Catalog { get; }
        public RegistryHandler Handler { get; }
        public PublicApiUpdateService Service { get; }

        public void Dispose()
        {
            _scope.Dispose();
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }
    }

    private sealed class StubFactory(RegistryHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RegistryHandler(bool corruptDeezerSha) : HttpMessageHandler
    {
        private readonly byte[] _deezerPackage = BuildPackage(DeezerManifest);
        private readonly byte[] _qobuzPackage = BuildPackage(QobuzManifest);
        private string _registryJson = string.Empty;
        private bool _initialized;

        public int RegistryHits { get; private set; }

        private void EnsureInitialized()
        {
            if (_initialized) return;
            _initialized = true;
            var deezerSha = Sha(_deezerPackage);
            if (corruptDeezerSha) deezerSha = new string('0', 64);
            _registryJson = $$"""
            {"extensions":[
              {"id":"deezer","version":"1.3.13","download_url":"https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/extensions/deezer.sflx","sha256":"{{deezerSha}}"},
              {"id":"qobuz-web","version":"1.2.29","download_url":"https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/extensions/qobuz-web.sflx","sha256":"{{Sha(_qobuzPackage)}}"}
            ]}
            """;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            EnsureInitialized();
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("registry.json", StringComparison.Ordinal))
            {
                RegistryHits++;
                return Task.FromResult(Json(_registryJson));
            }
            if (path.EndsWith("deezer.sflx", StringComparison.Ordinal))
            {
                return Task.FromResult(Bytes(_deezerPackage));
            }
            if (path.EndsWith("qobuz-web.sflx", StringComparison.Ordinal))
            {
                return Task.FromResult(Bytes(_qobuzPackage));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string json)
            => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Bytes(byte[] bytes)
            => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

        private static string Sha(byte[] bytes)
            => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private static byte[] BuildPackage(string manifestJson)
        {
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry("manifest.json");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(manifestJson);
            }
            return stream.ToArray();
        }

        private const string DeezerManifest = """
        {"name":"deezer","version":"1.3.13","requiredRuntimeFeatures":["signedSession@1","sessionGrant@1"],
         "signedSession":{"namespace":"zarz-v2","baseUrl":"https://api.zarz.moe/v2","appVersion":"deezer@1.3.6","platform":"extension","schemeLabel":"ZARZ-HMAC-V1","timeWindowSeconds":300,
         "endpoints":{"bootstrap":"/bootstrap","challenge":"/challenge","exchange":"/session/exchange","refresh":"/session/refresh"}},
         "serviceHealth":[{"id":"zarz-api","url":"https://api.zarz.moe/v1/health","serviceKey":"deezer"}]}
        """;

        private const string QobuzManifest = """
        {"name":"qobuz-web","version":"1.2.28","requiredRuntimeFeatures":["signedSession@4","sessionGrant@1"],
         "signedSession":{"namespace":"zarz-v2","baseUrl":"https://api.zarz.moe/v2","appVersion":"qobuz-web@1.2.22","platform":"extension","schemeLabel":"ZARZ-HMAC-V1","timeWindowSeconds":300,
         "endpoints":{"bootstrap":"/bootstrap","challenge":"/challenge","exchange":"/session/exchange","refresh":"/session/refresh"}},
         "serviceHealth":[{"id":"zarz-api","url":"https://api.zarz.moe/v1/health","serviceKey":"qobuz"}]}
        """;
    }
}
