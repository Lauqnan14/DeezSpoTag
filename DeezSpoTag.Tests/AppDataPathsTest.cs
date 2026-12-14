using System;
using System.IO;
using DeezSpoTag.Services.Utils;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("DataRoot Environment")]
public sealed class AppDataPathsTest
{
    [Theory]
    [InlineData("DeezSpoTag.Web/Data")]
    [InlineData("DeezSpoTag.Workers/bin/Debug/net10.0/Data")]
    public void UnifiedDataRoot_IgnoresLegacyConfiguredRootForBothHosts(string legacySuffix)
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-legacy-root-" + Path.GetRandomFileName());
        var fallback = Path.Join(root, "canonical");
        try
        {
            var legacyRoot = legacySuffix.StartsWith("DeezSpoTag.Workers", StringComparison.Ordinal)
                ? Path.GetFullPath(legacySuffix)
                : Path.Join(root, legacySuffix);
            using var scope = new TestConfigRootScope(legacyRoot);

            Assert.Equal(Path.GetFullPath(fallback), AppDataPathResolver.ResolveDataRootOrDefault(fallback));
            Assert.Equal(Path.GetFullPath(fallback), AppDataPathResolver.EnsureConfiguredDataAndConfigRoots(fallback));
            Assert.Equal(Path.GetFullPath(fallback), Environment.GetEnvironmentVariable(AppDataPathResolver.DataDirEnvVar));
            Assert.Equal(Path.GetFullPath(fallback), Environment.GetEnvironmentVariable(AppDataPathResolver.ConfigDirEnvVar));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetDataRoot_UsesEnvironmentOverrideBeforeProcessEnvironment()
    {
        var previousConfigDir = Environment.GetEnvironmentVariable(AppDataPathResolver.ConfigDirEnvVar);
        var previousDataDir = Environment.GetEnvironmentVariable(AppDataPathResolver.DataDirEnvVar);
        var configuredRoot = Path.Join(Path.GetTempPath(), "deezspotag-config-root-" + Path.GetRandomFileName());
        var overrideRoot = Path.Join(Path.GetTempPath(), "deezspotag-override-root-" + Path.GetRandomFileName());
        try
        {
            Environment.SetEnvironmentVariable(AppDataPathResolver.ConfigDirEnvVar, configuredRoot);
            Environment.SetEnvironmentVariable(AppDataPathResolver.DataDirEnvVar, configuredRoot);

            var resolved = AppDataPaths.GetDataRoot(new OverrideWebHostEnvironment(overrideRoot));

            Assert.Equal(Path.GetFullPath(overrideRoot), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppDataPathResolver.ConfigDirEnvVar, previousConfigDir);
            Environment.SetEnvironmentVariable(AppDataPathResolver.DataDirEnvVar, previousDataDir);
        }
    }

    [Fact]
    public void CopyLegacyWorkersData_DoesNotRestoreDeletedAutotagCredentials()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-auth-migrate-" + Path.GetRandomFileName());
        var source = Path.Join(root, "legacy");
        var target = Path.Join(root, "canonical");
        try
        {
            Directory.CreateDirectory(Path.Join(source, "autotag"));
            Directory.CreateDirectory(Path.Join(target, "autotag"));
            File.WriteAllText(Path.Join(source, "autotag", "jellyfin.json"), """{"url":"http://nas:8096"}""");
            File.WriteAllText(Path.Join(source, "autotag", "plex.json"), """{"url":"http://nas:32400"}""");
            File.WriteAllText(Path.Join(target, "autotag", "plex.json"), """{"url":"http://local:32400"}""");

            AppDataPathResolver.CopyLegacyWorkersData(source, target);

            Assert.False(File.Exists(Path.Join(target, "autotag", "jellyfin.json")));
            Assert.Equal("""{"url":"http://local:32400"}""", File.ReadAllText(Path.Join(target, "autotag", "plex.json")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void CopyLegacyWorkersData_CopiesAutotagCredentialsOnFirstMigration()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-auth-first-migrate-" + Path.GetRandomFileName());
        var source = Path.Join(root, "legacy");
        var target = Path.Join(root, "canonical");
        try
        {
            Directory.CreateDirectory(Path.Join(source, "autotag"));
            File.WriteAllText(Path.Join(source, "autotag", "jellyfin.json"), """{"url":"http://nas:8096"}""");

            AppDataPathResolver.CopyLegacyWorkersData(source, target);

            Assert.True(File.Exists(Path.Join(target, "autotag", "jellyfin.json")));
            Assert.Equal("""{"url":"http://nas:8096"}""", File.ReadAllText(Path.Join(target, "autotag", "jellyfin.json")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void ConsolidateLegacySettingsCopies_KeepsLiveSettingsAndArchivesDifferentLegacyCopies()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-web-config-" + Path.GetRandomFileName());
        try
        {
            var live = Path.Join(root, "workers");
            var web = Path.Join(root, "web");
            var output = Path.Join(root, "output");
            var liveConfig = Path.Join(live, "deezspotag", "config.json");
            var webConfig = Path.Join(web, "deezspotag", "config.json");
            var outputConfig = Path.Join(output, "deezspotag", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(liveConfig)!);
            Directory.CreateDirectory(Path.GetDirectoryName(webConfig)!);
            Directory.CreateDirectory(Path.GetDirectoryName(outputConfig)!);
            File.WriteAllText(liveConfig, """{"watchMaxItemsPerRun":20,"watchEnabled":true}""");
            File.WriteAllText(webConfig, """{"watchMaxItemsPerRun":50,"watchEnabled":false}""");
            File.WriteAllText(outputConfig, File.ReadAllText(webConfig));

            AppDataPathResolver.ConsolidateLegacySettingsCopies(live, web, output);
            AppDataPathResolver.ConsolidateLegacySettingsCopies(live, web, output);

            Assert.Equal("""{"watchMaxItemsPerRun":20,"watchEnabled":true}""", File.ReadAllText(liveConfig));
            Assert.False(File.Exists(webConfig));
            Assert.False(File.Exists(outputConfig));
            var archive = Assert.Single(Directory.GetFiles(Path.Join(live, "migration-archive")));
            Assert.Equal("""{"watchMaxItemsPerRun":50,"watchEnabled":false}""", File.ReadAllText(archive));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConsolidateLegacySettingsCopies_RecoversMissingLiveSettingsBeforeRemovingLegacy()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-web-recover-" + Path.GetRandomFileName());
        try
        {
            var live = Path.Join(root, "workers");
            var web = Path.Join(root, "web");
            var legacy = Path.Join(web, "deezspotag", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
            File.WriteAllText(legacy, """{"watchMaxItemsPerRun":50}""");

            AppDataPathResolver.ConsolidateLegacySettingsCopies(live, web);

            Assert.Equal("""{"watchMaxItemsPerRun":50}""", File.ReadAllText(Path.Join(live, "deezspotag", "config.json")));
            Assert.False(File.Exists(legacy));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConsolidateLegacySettingsCopies_RecoversNewestCopyWhenLiveSettingsAreMissing()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-config-newest-" + Path.GetRandomFileName());
        try
        {
            var live = Path.Join(root, "workers");
            var oldRoot = Path.Join(root, "web");
            var newerRoot = Path.Join(root, "output");
            var old = Path.Join(oldRoot, "deezspotag", "config.json");
            var newer = Path.Join(newerRoot, "deezspotag", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            Directory.CreateDirectory(Path.GetDirectoryName(newer)!);
            File.WriteAllText(old, """{"watchMaxItemsPerRun":20}""");
            File.WriteAllText(newer, """{"watchMaxItemsPerRun":50}""");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddDays(-1));

            AppDataPathResolver.ConsolidateLegacySettingsCopies(live, oldRoot, newerRoot);

            Assert.Equal("""{"watchMaxItemsPerRun":50}""", File.ReadAllText(Path.Join(live, "deezspotag", "config.json")));
            Assert.False(File.Exists(old));
            Assert.False(File.Exists(newer));
            var archive = Assert.Single(Directory.GetFiles(Path.Join(live, "migration-archive")));
            Assert.Equal("""{"watchMaxItemsPerRun":20}""", File.ReadAllText(archive));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConsolidateLegacySettingsCopies_DoesNotRemoveLegacyWhenLiveSettingsAreInvalid()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-web-invalid-" + Path.GetRandomFileName());
        try
        {
            var live = Path.Join(root, "workers");
            var web = Path.Join(root, "web");
            var liveConfig = Path.Join(live, "deezspotag", "config.json");
            var legacy = Path.Join(web, "deezspotag", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(liveConfig)!);
            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
            File.WriteAllText(liveConfig, "{broken");
            File.WriteAllText(legacy, """{"watchMaxItemsPerRun":50}""");

            Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
                AppDataPathResolver.ConsolidateLegacySettingsCopies(live, web));
            Assert.True(File.Exists(legacy));
            Assert.Equal("{broken", File.ReadAllText(liveConfig));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConsolidateLegacySettingsCopies_DoesNotDeleteConfiguredLiveRoot()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-web-same-root-" + Path.GetRandomFileName());
        try
        {
            var config = Path.Join(root, "deezspotag", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            File.WriteAllText(config, """{"watchEnabled":false}""");

            AppDataPathResolver.ConsolidateLegacySettingsCopies(root, root);

            Assert.Equal("""{"watchEnabled":false}""", File.ReadAllText(config));
            Assert.False(Directory.Exists(Path.Join(root, "migration-archive")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConsolidateLegacySettingsCopies_PreservesLegacyIfArchiveCannotBeVerified()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-web-archive-failure-" + Path.GetRandomFileName());
        try
        {
            var live = Path.Join(root, "workers");
            var web = Path.Join(root, "web");
            var liveConfig = Path.Join(live, "deezspotag", "config.json");
            var legacy = Path.Join(web, "deezspotag", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(liveConfig)!);
            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
            File.WriteAllText(liveConfig, """{"watchEnabled":true}""");
            File.WriteAllText(legacy, """{"watchEnabled":false}""");
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(legacy)))
                .ToLowerInvariant();
            var archive = Path.Join(live, "migration-archive", $"legacy-config-{hash}.bak");
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            File.WriteAllText(archive, "not the original settings");

            Assert.Throws<IOException>(() => AppDataPathResolver.ConsolidateLegacySettingsCopies(live, web));

            Assert.Equal("""{"watchEnabled":true}""", File.ReadAllText(liveConfig));
            Assert.Equal("""{"watchEnabled":false}""", File.ReadAllText(legacy));
            Assert.Equal("not the original settings", File.ReadAllText(archive));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetLegacySettingsDataRoots_CoversWebAndWorkersOutputsIncludingOlderFramework()
    {
        var contentRoot = Path.Join(Path.GetTempPath(), "web-content");
        var baseDirectory = Path.Join(Path.GetTempPath(), "web-output");

        var roots = AppDataPathResolver.GetLegacySettingsDataRoots(contentRoot, baseDirectory);

        Assert.Contains(Path.Join(contentRoot, "Data"), roots);
        Assert.Contains(Path.Join(baseDirectory, "Data"), roots);
        Assert.Contains(roots, path => path.EndsWith(Path.Join("DeezSpoTag.Web", "Data"), StringComparison.Ordinal));
        Assert.Contains(roots, path => path.EndsWith(
            Path.Join("DeezSpoTag.Workers", "bin", "Debug", "net8.0", "Data"), StringComparison.Ordinal));
        Assert.Contains(roots, path => path.EndsWith(
            Path.Join("DeezSpoTag.Web", "bin", "Release", "net10.0", "Data"), StringComparison.Ordinal));
    }

    private sealed class OverrideWebHostEnvironment(string rootPath) : IWebHostEnvironment, IAppDataRootOverride
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string WebRootPath { get; set; } = rootPath;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = rootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string? AppDataRoot { get; } = rootPath;
    }
}
