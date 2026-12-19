using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Destructive handling around the settings file: duplicate consolidation
/// must never delete a file that is not ours, and an unreadable settings
/// file must be preserved instead of being overwritten with defaults.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class SettingsFileSafetyTest : IDisposable
{
    private readonly string _tempRoot;
    private readonly string? _previousConfigDir;
    private readonly string? _previousDataDir;

    public SettingsFileSafetyTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), $"deezspotag-settings-safety-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        _previousDataDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", null);
    }

    [Fact]
    public void UnrelatedConfigJsonUnderDataRootIsLeftUntouched()
    {
        var foreignPath = Path.Join(_tempRoot, "config.json");
        File.WriteAllText(foreignPath, "{\"name\":\"another-app\",\"port\":1234}");

        _ = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);

        Assert.True(File.Exists(foreignPath), "A config.json that does not belong to DeezSpoTag must not be deleted.");
        Assert.Contains("another-app", File.ReadAllText(foreignPath), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidSettingsJsonIsPreservedBeforeDefaultsAreWritten()
    {
        var settingsDirectory = Path.Join(_tempRoot, "deezspotag");
        Directory.CreateDirectory(settingsDirectory);
        var configPath = Path.Join(settingsDirectory, "config.json");
        const string invalidJson = "{ this is not valid json";
        File.WriteAllText(configPath, invalidJson);

        var service = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = service.LoadSettings();

        Assert.NotNull(settings);
        Assert.NotEqual(invalidJson, File.ReadAllText(configPath));
        var backups = Directory.GetFiles(settingsDirectory, "config.json.bad-*");
        Assert.Single(backups);
        Assert.Equal(invalidJson, File.ReadAllText(backups[0]));
    }

    [Fact]
    public void DuplicateDeezSpoTagConfigIsBackedUpInsteadOfDeleted()
    {
        // The canonical file exists, so consolidation only has to deal with
        // the duplicate: it is moved aside, never deleted.
        var settingsDirectory = Path.Join(_tempRoot, "deezspotag");
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(Path.Join(settingsDirectory, "config.json"), "{\"downloadLocation\":\"/music\",\"tags\":{}}");

        var nestedDirectory = Path.Join(_tempRoot, "deezspotag", "deezspotag");
        Directory.CreateDirectory(nestedDirectory);
        var duplicatePath = Path.Join(nestedDirectory, "config.json");
        File.WriteAllText(duplicatePath, "{\"downloadLocation\":\"/music/old\",\"soulseek\":{}}");

        _ = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);

        Assert.False(File.Exists(duplicatePath));
        var backups = Directory.GetFiles(nestedDirectory, "config.json.duplicate-*.bak");
        Assert.Single(backups);
        Assert.Contains("/music/old", File.ReadAllText(backups[0]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentUpdatesDoNotLoseWrites()
    {
        var service = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var initial = service.LoadSettings().ReviewFolderPath?.Length ?? 0;

        // ReviewFolderPath is only trimmed by the fixer, so a lost update is
        // visible as a shorter string. 20 concurrent read-modify-write calls
        // must all land when Update holds the settings lock.
        const int updates = 20;
        await Task.WhenAll(Enumerable.Range(0, updates).Select(_ => Task.Run(() =>
            service.Update(settings =>
            {
                settings.ReviewFolderPath = (settings.ReviewFolderPath ?? string.Empty) + "x";
                return true;
            }))));

        Assert.Equal(initial + updates, service.LoadSettings().ReviewFolderPath?.Length ?? 0);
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
