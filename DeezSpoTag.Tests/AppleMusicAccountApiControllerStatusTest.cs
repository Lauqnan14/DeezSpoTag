using System;
using System.IO;
using System.Net;
using System.Text.Json;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Apple login tab polls the account status endpoint while a sign-in is in
/// flight. The endpoint must report the live in-process state on every call;
/// a cached snapshot hides 2FA, success and logout transitions.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class AppleMusicAccountApiControllerStatusTest : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), $"deezspotag-apple-status-test-{Guid.NewGuid():N}");
    private readonly string? _previousDataDir =
        Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
    private readonly string? _previousConfigDir =
        Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");

    public AppleMusicAccountApiControllerStatusTest()
    {
        Directory.CreateDirectory(_tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _tempRoot);
    }

    [Fact]
    public void Status_ReflectsNativeSessionChangesImmediately()
    {
        var controller = CreateController();

        Assert.False(ReadBool(controller.Status(), "signedIn"));

        WriteNativeSession();

        // A cached snapshot would still say "not signed in" here.
        Assert.True(ReadBool(controller.Status(), "signedIn"));
    }

    private static AppleMusicAccountApiController CreateController()
    {
        var service = new AppleMusicAccountService(
            platformAuthService: null!,
            settingsService: null!,
            httpClientFactory: null!,
            NullLogger<AppleMusicAccountService>.Instance);

        var controller = new AppleMusicAccountApiController(
            service,
            NullLogger<AppleMusicAccountApiController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        return controller;
    }

    private void WriteNativeSession()
    {
        var accountDir = Path.Combine(_tempRoot, "apple-music", "account");
        Directory.CreateDirectory(accountDir);
        File.WriteAllText(Path.Combine(accountDir, "device.json"), "{}");
        File.WriteAllText(Path.Combine(accountDir, "session.json"), "{}");
    }

    private static bool ReadBool(IActionResult result, string propertyName)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        return document.RootElement.GetProperty(propertyName).GetBoolean();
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
}
