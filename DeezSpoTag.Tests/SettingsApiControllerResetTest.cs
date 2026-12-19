using System;
using System.IO;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Reset must not invalidate every API client by rotating the master token,
/// and the response must not echo the token back to the browser.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class SettingsApiControllerResetTest : IDisposable
{
    private readonly string _tempRoot;
    private readonly string? _previousConfigDir;
    private readonly string? _previousDataDir;

    public SettingsApiControllerResetTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), $"deezspotag-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        _previousDataDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", null);
    }

    [Fact]
    public void ResetKeepsTheApiTokenAndRedactsItFromTheResponse()
    {
        var settingsDirectory = Path.Join(_tempRoot, "deezspotag");
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(
            Path.Join(settingsDirectory, "config.json"),
            "{\"apiToken\":\"existing-master-token\",\"downloadLocation\":\"/music\"}");

        var service = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var controller = new SettingsApiController(
            NullLogger<SettingsApiController>.Instance,
            service,
            null!,
            null!,
            null);

        var result = Assert.IsType<OkObjectResult>(controller.ResetSettings());

        var settingsProperty = result.Value!.GetType().GetProperty("settings");
        Assert.NotNull(settingsProperty);
        var returnedSettings = Assert.IsType<DeezSpoTagSettings>(settingsProperty!.GetValue(result.Value));

        Assert.Equal(string.Empty, returnedSettings.ApiToken);
        Assert.Equal("existing-master-token", service.LoadSettings().ApiToken);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _previousConfigDir);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataDir);
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
