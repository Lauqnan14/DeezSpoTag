using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Native in-process Apple sign-in service behavior (replaces the former
/// shared-file wrapper control contract): no external wrapper is required,
/// status derives from the persisted native session, and logout clears it.
/// </summary>
public sealed class AppleMusicWrapperSharedControlTest : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"deezspotag-apple-native-test-{Guid.NewGuid():N}");
    private readonly string? _previousDataDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
    private readonly string? _previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");

    public AppleMusicWrapperSharedControlTest()
    {
        Directory.CreateDirectory(_tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _tempRoot);
    }

    private AppleMusicWrapperService CreateService() => new(
        new TestWebHostEnvironment(),
        platformAuthService: null!,
        settingsService: null!,
        httpClientFactory: null!,
        NullLogger<AppleMusicWrapperService>.Instance);

    [Fact]
    public void Native_service_reports_missing_without_session_and_no_external_mode()
    {
        var service = CreateService();
        var status = service.GetStatus();
        Assert.False(status.WrapperReady);
        Assert.Equal("missing", status.Status);
        Assert.False(AppleMusicWrapperService.IsExternalModeEnabled());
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
        Assert.True(service.GetStatus().WrapperReady);

        var result = await service.LogoutExternalWrapperSessionAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(File.Exists(sessionPath));
        Assert.False(service.GetStatus().WrapperReady);
    }

    [Fact]
    public async Task Submit_two_factor_without_pending_login_reports_unavailable()
    {
        var service = CreateService();
        var status = await service.SubmitTwoFactorAsync("123456", CancellationToken.None);
        Assert.Equal("failed", status.Status);
        Assert.False(status.WrapperReady);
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

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
