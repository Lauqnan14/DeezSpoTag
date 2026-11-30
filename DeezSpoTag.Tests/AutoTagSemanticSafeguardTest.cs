using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Behavioral safeguards for the final semantic layer and shared provider evidence.
/// These tests use real audio containers through the same writer the runner calls.
/// </summary>
public sealed class AutoTagSemanticSafeguardTest
{
    [Fact]
    public void FinalizationComment_DescribesSelectedDimensionsOnly()
    {
        var root = ResolveRoot();
        var source = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.TagWrites.cs"));
        Assert.Contains("Each selected dimension is replaced wholesale", source, StringComparison.Ordinal);
        Assert.Contains("A dimension the run did not select is not", source, StringComparison.Ordinal);
        Assert.DoesNotContain("a dimension the run did not select for AutoTag is", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public async Task KnownAtomicGenreAndStyle_AreNeverSplitIntoRAndBFragments(string extension)
    {
        var root = Directory.CreateTempSubdirectory("autotag-semantic-").FullName;
        try
        {
            var path = CreateAudio(root, extension);
            var catalog = new PersonalGenreCatalog(
                [new PersonalGenreTaxon("randb-test", "R&B", PersonalGenreTaxonKind.Genre)],
                []);
            var normalization = GenreNormalizationSnapshot.Create(
                enabled: false, rules: [], blockList: [], catalog: catalog);
            var settings = CreateSettings(normalization.AtomicKeys);

            var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
                Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
            collaborators.GetType().GetProperty(nameof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators.Logger))!
                .SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
            var runner = new LocalAutoTagRunner(collaborators);

            var source = new AutoTagTrack
            {
                Title = "Atomic genre",
                Artists = ["Artist"],
                Album = "Album",
                Genres = ["R&B"],
                Styles = ["R&B/Soul"]
            };
            var config = new LocalAutoTagRunner.AutoTagRunnerConfig
            {
                Tags = ["genre", "style"],
                Separators = new LocalAutoTagRunner.AutoTagSeparators { Id3 = ",", Vorbis = ";", Mp4 = "," }
            };

            await runner.WriteTagsOnetaggerStyleAsync(
                new LocalAutoTagRunner.TagWriteRequest
                {
                    FilePath = path,
                    SourceTrack = source,
                    CoreTrack = LocalAutoTagRunner.BuildCoreTrack(source, ",", false, settings),
                    EffectiveTagSettings = new TagSettings { Genre = true, Style = true },
                    Config = config,
                    Settings = settings,
                    PlatformId = "test",
                    Separator = ","
                },
                CancellationToken.None);

            using var file = TagLib.File.Create(path);
            Assert.DoesNotContain("R", file.Tag.Genres, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("B", file.Tag.Genres, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("R&B", file.Tag.Genres);
            var style = LocalAutoTagRunner.ReadRawTagValues(file, "." + extension, "STYLE")
                .SelectMany(value => value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(value => value.Length > 0)
                .ToList();
            Assert.DoesNotContain("R", style, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("B", style, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("R&B/Soul", style);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CompositeNotInTaxonomy_StaysWholeAndBecomesAUserDecision()
    {
        var catalog = PersonalGenreCatalog.Default;
        var normalization = GenreNormalizationSnapshot.Create(
            enabled: true, rules: [], blockList: [], catalog: catalog);
        var options = new GenreNormalizationOptions { AtomicKeys = normalization.AtomicKeys };

        var tokens = GenreValueTokenizer.Tokenize(
            "R&B & Soul", ".flac", normalizationEnabled: true, options.IsAtomic);
        Assert.Equal(new[] { "R&B & Soul" }, tokens);

        Assert.True(GenreTermRecognizer.IsWholeValueRecognized("R&B", catalog, normalization));
        Assert.True(catalog.TryMatch("R&B", out _));
        Assert.True(GenreTermRecognizer.IsWholeValueRecognized("Soul", catalog, normalization));
        var detected = GenreCompositeDetector.TryDetect(
            "R&B & Soul", catalog, normalization, out var proposal);
        Assert.True(detected, detected ? string.Empty : $"recognised={GenreTermRecognizer.IsWholeValueRecognized("R&B", catalog, normalization)}");
        Assert.Equal(new[] { "R&B", "Soul" }, proposal.Parts);
    }

    [Fact]
    public void SharedSongDetails_FillGapsOnlyForTheSameRecording()
    {
        var native = NativeTrack();
        var details = NativeTrack();
        details.Bpm = 120;
        details.Other["songwriter"] = ["Writer One"];

        var added = Merge(native, details, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bpm", "songwriter" });
        Assert.Contains("bpm", added);
        Assert.Equal(120, native.Bpm);
        Assert.Equal(["Writer One"], native.Other["songwriter"]);

        var blocked = NativeTrack();
        var conflicting = NativeTrack();
        conflicting.Isrc = "US9999999999";
        conflicting.Bpm = 140;
        var blockedAdded = Merge(blocked, conflicting, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bpm" });
        Assert.Empty(blockedAdded);
        Assert.Null(blocked.Bpm);
    }

    [Fact]
    public void SourceTagIsProviderIdentityAndShazamIsNeverClaimedAsNativeSource()
    {
        var root = ResolveRoot();
        var source = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.TagFieldWriters.cs"));
        Assert.Contains("if (string.Equals(context.PlatformId, ShazamPlatform", source, StringComparison.Ordinal);
        Assert.Contains("sourceValues.Add(context.PlatformId.ToUpperInvariant())", source, StringComparison.Ordinal);
        Assert.Contains("SourceIdRawTag", source, StringComparison.Ordinal);
    }

    private static AutoTagTrack NativeTrack() => new()
    {
        Title = "Song",
        Artists = ["Artist"],
        Isrc = "US1234567890",
        Duration = TimeSpan.FromSeconds(200)
    };

    private static HashSet<string> Merge(AutoTagTrack native, AutoTagTrack details, HashSet<string> eligible)
    {
        var method = typeof(LocalAutoTagRunner).GetMethod("MergeSharedSongDetails", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (HashSet<string>)method.Invoke(null, [native, details, eligible])!;
    }

    private static DeezSpoTagSettings CreateSettings(IReadOnlySet<string> atomicKeys)
        => new()
        {
            GenreNormalization = new GenreNormalizationOptions
            {
                AtomicKeys = atomicKeys,
                BlockList = []
            }
        };

    private static string CreateAudio(string root, string extension)
    {
        var path = Path.Combine(root, "track." + extension);
        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return path;
    }

    private static string ResolveRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DeezSpoTag.Web/DeezSpoTag.Web.csproj")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
