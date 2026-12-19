using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Native in-process Apple sign-in service behavior: no external wrapper is
/// required, status derives from the persisted native session, and logout
/// clears it.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class AppleMusicAccountSessionTest : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"deezspotag-apple-native-test-{Guid.NewGuid():N}");
    private readonly string? _previousDataDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
    private readonly string? _previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");

    public AppleMusicAccountSessionTest()
    {
        Directory.CreateDirectory(_tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _tempRoot);
    }

    private static AppleMusicAccountService CreateService() => new(
        platformAuthService: null!,
        settingsService: null!,
        httpClientFactory: null!,
        NullLogger<AppleMusicAccountService>.Instance);

    [Fact]
    public void Native_service_reports_missing_without_session()
    {
        var service = CreateService();
        var status = service.GetStatus();
        Assert.False(status.SessionReady);
        Assert.Equal("missing", status.Status);
    }

    [Fact]
    public async Task Logout_clears_persisted_native_session()
    {
        var accountDir = Path.Combine(_tempRoot, "apple-music", "account");
        Directory.CreateDirectory(accountDir);
        File.WriteAllText(Path.Combine(accountDir, "device.json"), "{}");
        var sessionPath = Path.Combine(accountDir, "session.json");
        await File.WriteAllTextAsync(sessionPath, "{}");

        var service = CreateService();
        Assert.True(service.GetStatus().SessionReady);

        var result = await service.LogoutAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(File.Exists(sessionPath));
        Assert.False(service.GetStatus().SessionReady);
    }

    [Fact]
    public async Task Submit_two_factor_without_pending_login_reports_unavailable()
    {
        var service = CreateService();
        var status = await service.SubmitTwoFactorAsync("123456", CancellationToken.None);
        Assert.Equal("failed", status.Status);
        Assert.False(status.SessionReady);
    }

    [Fact]
    public async Task Legacy_wrapper_session_keys_load_as_native_session()
    {
        var authDirectory = Path.Join(_tempRoot, "autotag");
        Directory.CreateDirectory(authDirectory);
        var authPath = Path.Join(authDirectory, "applemusic.json");
        await File.WriteAllTextAsync(authPath, JsonSerializer.Serialize(new
        {
            email = "listener@example.com",
            wrapperReady = true,
            wrapperLoggedInAt = DateTimeOffset.UtcNow
        }));

        var service = new PlatformAuthService(
            new TestWebHostEnvironment(_tempRoot),
            NullLogger<PlatformAuthService>.Instance,
            DataProtectionProvider.Create(new DirectoryInfo(Path.Join(_tempRoot, "keys"))));

        var loaded = await service.LoadAsync();
        Assert.True(loaded.AppleMusic?.SessionReady);
        Assert.NotNull(loaded.AppleMusic?.SessionLoggedInAt);

        await service.SaveAsync(loaded);
        var reloaded = await service.LoadAsync();
        Assert.True(reloaded.AppleMusic?.SessionReady);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataDir);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _previousConfigDir);
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class TestWebHostEnvironment(string contentRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRoot;
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
