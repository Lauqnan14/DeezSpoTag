using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Security;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PublicApiDefinitionCatalogTest
{
    [Fact]
    public void Defaults_PinCurrentProviderValues()
    {
        var catalog = new PublicApiDefinitionCatalog();

        Assert.Equal(["amazon", "qobuz", "tidal", "deezer"], PublicApiDefinitionCatalog.Slugs);
        Assert.Equal("amzn@2.3.12", catalog.Get("amazon").AppVersion);
        Assert.Equal("https://api.zarz.moe/v2/dl/amazeamazeamaze", catalog.Get("amazon").Endpoint);
        Assert.Equal("https://api.zarz.moe/v2/health", catalog.Get("amazon").HealthEndpoint);
        Assert.Null(catalog.Get("amazon").HealthServiceKey);

        Assert.Equal("qobuz-web@1.2.21", catalog.Get("qobuz").AppVersion);
        Assert.Equal("https://api.zarz.moe/v1/health", catalog.Get("qobuz").HealthEndpoint);
        Assert.Equal("qobuz", catalog.Get("qobuz").HealthServiceKey);
        Assert.True(catalog.Get("qobuz").RequiresVerification);

        var tidal = catalog.Get("tidal");
        Assert.Equal("tidal-web@1.2.5", tidal.AppVersion);
        var capabilities = Assert.IsType<TidalPublicProviderCapabilities>(tidal.Capabilities);
        Assert.False(capabilities.SupportsMetadata);
        Assert.True(capabilities.SupportsStereo);
        Assert.True(capabilities.SupportsAtmos);
        Assert.True(capabilities.SupportsDirectAssets);
        Assert.True(capabilities.SupportsManifests);

        var deezer = catalog.Get("deezer");
        Assert.Equal("deezer@1.3.5", deezer.AppVersion);
        Assert.Equal("zarz-api", deezer.ProviderId);
        Assert.Equal("zarz-v2", deezer.Kind);
        Assert.Equal("https://api.zarz.moe/v2/dl/dzr", deezer.Endpoint);
        Assert.Equal("https://api.zarz.moe/v1/health", deezer.HealthEndpoint);
        Assert.Equal("deezer", deezer.HealthServiceKey);
        Assert.Equal("dzr", deezer.ResourcePrefix);
        Assert.True(deezer.RequiresVerification);
        Assert.Equal("1.3.12", deezer.SourceExtensionVersion);
    }

    [Fact]
    public async Task Apply_ChangesSnapshot_AndRollbackRestores()
    {
        var catalog = new PublicApiDefinitionCatalog();
        var updated = catalog.Get("deezer") with { AppVersion = "deezer@9.9.9", SourceExtensionVersion = "9.9.9" };

        await catalog.ApplyAsync(updated, CancellationToken.None);

        Assert.Equal("deezer@9.9.9", catalog.Get("deezer").AppVersion);
        Assert.True(catalog.HasPrevious("deezer"));

        Assert.True(await catalog.RollbackAsync("deezer", CancellationToken.None));
        Assert.Equal("deezer@1.3.5", catalog.Get("deezer").AppVersion);
    }

    [Fact]
    public async Task Apply_RejectsUnknownSlug()
    {
        var catalog = new PublicApiDefinitionCatalog();
        var alien = catalog.Get("deezer") with { Slug = "bogus" };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => catalog.ApplyAsync(alien, CancellationToken.None));
    }

    [Fact]
    public async Task Overrides_PersistThroughProtectedStore_AndReload()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Join(root, "autotag", "public-api-definition-overrides.json");
            var store = new ProtectedCredentialFileStore(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Join(root, "keys"))),
                "DeezSpoTag.PublicApi.Definitions");
            var catalog = new PublicApiDefinitionCatalog(store, path);
            await catalog.ApplyAsync(
                catalog.Get("qobuz") with { AppVersion = "qobuz-web@9.9.9", SourceExtensionVersion = "9.9.9" },
                CancellationToken.None);

            Assert.True(File.Exists(path));
            var stored = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("qobuz-web@9.9.9", stored, StringComparison.Ordinal);

            var reloaded = new PublicApiDefinitionCatalog(store, path);
            Assert.Equal("qobuz-web@9.9.9", reloaded.Get("qobuz").AppVersion);
            Assert.Equal("qobuz-web@1.2.21", (await RollbackAndGetAsync(reloaded)));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static async Task<string> RollbackAndGetAsync(PublicApiDefinitionCatalog catalog)
    {
        Assert.True(await catalog.RollbackAsync("qobuz", CancellationToken.None));
        return catalog.Get("qobuz").AppVersion;
    }
}
