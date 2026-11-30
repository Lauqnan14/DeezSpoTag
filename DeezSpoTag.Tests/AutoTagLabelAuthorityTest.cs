using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Record-label evidence must be separated from music-publisher credits. A file
/// carrying an explicit LABEL, a different PUBLISHER/TPUB and its own licensing
/// text must reconstruct with the explicit label, still load legacy-only files,
/// and never have its other tags rewritten.
/// </summary>
public sealed class AutoTagLabelAuthorityTest
{
    private const string ExplicitLabel = "Explicit Records";
    private const string MusicPublisher = "Music Publishing Co";
    private const string LicensingText = "Copyright 2026 Licensing Music";

    private static readonly MethodInfo BuildTrackFromTagMethod =
        typeof(AutoTagLibraryOrganizer).GetMethod(
            "BuildTrackFromTag",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("AutoTagLibraryOrganizer.BuildTrackFromTag not found.");

    private static readonly MethodInfo SetRawTagMethod =
        typeof(LocalAutoTagRunner).GetMethod(
            "SetSemanticRawTagForTest",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("LocalAutoTagRunner.SetSemanticRawTagForTest not found.");

    private static readonly MethodInfo ReadRawTagMethod =
        typeof(LocalAutoTagRunner).GetMethod(
            "ReadRawTagValues",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("LocalAutoTagRunner.ReadRawTagValues not found.");

    private static readonly MethodInfo ApplyPrimaryTagValuesMethod =
        typeof(LocalLibraryScanner).GetMethod(
            "ApplyPrimaryTagValues",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("LocalLibraryScanner.ApplyPrimaryTagValues not found.");

    private static readonly Type TrackScanDataType =
        typeof(LocalLibraryScanner).GetNestedType("TrackScanData", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("LocalLibraryScanner.TrackScanData not found.");

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void ExplicitLabelWinsOverMusicPublisherAndLicensingStaysIntact(string extension)
    {
        var path = CreateFixture(extension, includeExplicitLabel: true);
        try
        {
            var track = Reconstruct(path);

            Assert.NotNull(track.Album);
            Assert.Equal(ExplicitLabel, track.Album.Label);
            Assert.Equal([ExplicitLabel], ReadRaw(path, "LABEL"));
            Assert.Contains(MusicPublisher, ReadRaw(path, "PUBLISHER"));
            Assert.Contains(LicensingText, ReadRaw(path, "COPYRIGHT"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void OrganizerAndScannerAgreeOnTheExplicitLabel(string extension)
    {
        var path = CreateFixture(extension, includeExplicitLabel: true);
        try
        {
            var organizerLabel = Reconstruct(path).Album!.Label;
            var scannerLabel = ScanLabel(path);

            Assert.Equal(ExplicitLabel, organizerLabel);
            Assert.Equal(ExplicitLabel, scannerLabel);
            Assert.NotEqual(MusicPublisher, scannerLabel);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void LegacyPublisherOnlyStillLoadsAsDisplayCompatibility(string extension)
    {
        var path = CreateFixture(extension, includeExplicitLabel: false);
        try
        {
            Assert.Equal(MusicPublisher, Reconstruct(path).Album!.Label);
            Assert.Equal(MusicPublisher, ScanLabel(path));
            Assert.Empty(ReadRaw(path, "LABEL"));
            Assert.Contains(LicensingText, ReadRaw(path, "COPYRIGHT"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void OrganizationFromMusicPublisherIsPublisherEvidenceNotLabelEvidence(string extension)
    {
        var directory = Path.Combine(Path.GetTempPath(), "autotag-organization-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var labelled = Path.Combine(directory, "labelled." + extension);
            var creditOnly = Path.Combine(directory, "credit-only." + extension);
            foreach (var path in new[] { labelled, creditOnly })
            {
                CreateSilentAudio(path);
                SetRawTag(path, "MUSICPUBLISHER", MusicPublisher);
                SetRawTag(path, "ORGANIZATION", MusicPublisher);
            }
            SetRawTag(labelled, "LABEL", ExplicitLabel);

            Assert.Equal(ExplicitLabel, Reconstruct(labelled).Album!.Label);
            Assert.Equal(ExplicitLabel, ScanLabel(labelled));
            Assert.Contains(MusicPublisher, ReadRaw(labelled, "ORGANIZATION"));
            Assert.Contains(MusicPublisher, ReadRaw(labelled, "MUSICPUBLISHER"));

            // A file with only the credit fields must not acquire a verified
            // label from them: ORGANIZATION is still publisher evidence.
            Assert.NotEqual(MusicPublisher, Reconstruct(creditOnly).Album!.Label);
            Assert.NotEqual(MusicPublisher, ScanLabel(creditOnly));
            Assert.Contains(MusicPublisher, ReadRaw(creditOnly, "ORGANIZATION"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void ReconstructionDoesNotMigrateOrRewritePhysicalTags(string extension)
    {
        var path = CreateFixture(extension, includeExplicitLabel: true);
        try
        {
            var before = ReadAllTags(path);
            _ = Reconstruct(path);
            var after = ReadAllTags(path);

            Assert.Equal(before, after);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    private static string CreateFixture(string extension, bool includeExplicitLabel)
    {
        var directory = Path.Combine(Path.GetTempPath(), "autotag-label-authority-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "track." + extension);
        CreateSilentAudio(path);

        if (includeExplicitLabel)
        {
            SetRawTag(path, "LABEL", ExplicitLabel);
        }

        // TPUB is the ID3 publisher frame and PUBLISHER the app's cross-container
        // credit field. Both are legacy fallback sources, not verified label evidence.
        SetRawTag(path, "TPUB", MusicPublisher);
        SetRawTag(path, "PUBLISHER", MusicPublisher);
        SetRawTag(path, "COPYRIGHT", LicensingText);
        SetRawTag(path, "TCOP", LicensingText);
        return path;
    }

    private static void SetRawTag(string path, string name, string value)
        => SetRawTagMethod.Invoke(null, [path, name, new[] { value }]);

    private static IReadOnlyList<string> ReadRaw(string path, string name)
    {
        using var file = TagLib.File.Create(path);
        return (List<string>)ReadRawTagMethod.Invoke(null, [file, Path.GetExtension(path), name])!;
    }

    private static IReadOnlyDictionary<string, string[]> ReadAllTags(string path)
    {
        using var file = TagLib.File.Create(path);
        return new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["LABEL"] = ReadRaw(path, "LABEL").ToArray(),
            ["PUBLISHER"] = ReadRaw(path, "PUBLISHER").ToArray(),
            ["TPUB"] = ReadRaw(path, "TPUB").ToArray(),
            ["COPYRIGHT"] = ReadRaw(path, "COPYRIGHT").ToArray(),
            ["TCOP"] = ReadRaw(path, "TCOP").ToArray(),
            ["Publisher"] = [file.Tag.Publisher ?? string.Empty],
            ["Copyright"] = [file.Tag.Copyright ?? string.Empty]
        };
    }

    private static DeezSpoTag.Core.Models.Track Reconstruct(string path)
    {
        using var file = TagLib.File.Create(path);
        return (DeezSpoTag.Core.Models.Track)BuildTrackFromTagMethod.Invoke(
            null,
            [file, path, true, null])!;
    }

    private static string? ScanLabel(string path)
    {
        var data = Activator.CreateInstance(TrackScanDataType, nonPublic: true)!;
        TrackScanDataType.GetProperty("FilePath")!.SetValue(data, path);
        TrackScanDataType.GetProperty("TrackTitle")!.SetValue(data, "track");
        using var file = TagLib.File.Create(path);
        ApplyPrimaryTagValuesMethod.Invoke(null, [file, data]);
        return (string?)TrackScanDataType.GetProperty("TagLabel")!.GetValue(data);
    }

    private static void CreateSilentAudio(string path)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }
}
