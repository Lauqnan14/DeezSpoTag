using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Enhancement runs with genre in overwriteTags rewrote genre tags on every run in
/// the matching platform's order, so the history diff showed order-only churn
/// (HipHop, Rap → Rap, HipHop) with no content change. When the sanitized genre set
/// equals the file's current set, the file's order must be preserved.
/// </summary>
public sealed class AutoTagGenreOrderPreservationTest
{
    [Fact]
    public void SameGenreSet_PreservesTheFileOrder()
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.PreserveGenreOrderWhenSetEqual(
            new List<string> { "Rap", "HipHop" },
            new[] { "HipHop", "Rap" });

        Assert.Equal(new[] { "HipHop", "Rap" }, result);
    }

    [Fact]
    public void SameGenreSet_AdoptsSanitizedCasingButKeepsFileOrder()
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.PreserveGenreOrderWhenSetEqual(
            new List<string> { "rap", "hiphop" },
            new[] { "HipHop", "Rap" });

        Assert.Equal(new[] { "hiphop", "rap" }, result);
    }

    [Fact]
    public void DifferentGenreSet_KeepsThePlatformOrder()
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.PreserveGenreOrderWhenSetEqual(
            new List<string> { "Rap", "HipHop", "Pop" },
            new[] { "HipHop", "Rap" });

        Assert.Equal(new[] { "Rap", "HipHop", "Pop" }, result);
    }

    [Fact]
    public void DifferentValuesWithSameCount_KeepsThePlatformOrder()
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.PreserveGenreOrderWhenSetEqual(
            new List<string> { "Rap", "Trap" },
            new[] { "HipHop", "Rap" });

        Assert.Equal(new[] { "Rap", "Trap" }, result);
    }

    [Fact]
    public void EmptyExistingTags_KeepsThePlatformOrder()
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.PreserveGenreOrderWhenSetEqual(
            new List<string> { "Rap", "HipHop" },
            Array.Empty<string>());

        Assert.Equal(new[] { "Rap", "HipHop" }, result);
    }

    [Fact]
    public void DuplicateSanitizedValues_KeepsThePlatformOrder()
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.PreserveGenreOrderWhenSetEqual(
            new List<string> { "Rap", "rap" },
            new[] { "HipHop", "Rap" });

        Assert.Equal(new[] { "Rap", "rap" }, result);
    }

    [Fact]
    public void BothGenreWritePaths_PreserveOrderWhenSetEqual()
    {
        var runnerSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        // Standard bindings (SetField) and raw-tag writes (SetRaw) both keep the
        // file's genre order when the sanitized set is unchanged — otherwise every
        // run reorders the tags.
        Assert.Contains(
            "values = PreserveGenreOrderWhenSetEqual(values, context.File.Tag?.Genres);",
            runnerSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "values = PreserveGenreOrderWhenSetEqual(values, existingForOrder);",
            runnerSource,
            StringComparison.Ordinal);
        Assert.Equal(
            2,
            runnerSource.Split("values = PreserveGenreOrderWhenSetEqual(values, ").Length - 1);
    }

    [Theory]
    [InlineData("R&B", "R&B")]
    [InlineData("r&b", "R&B")]
    [InlineData("r&b dance", "R&B Dance")]
    [InlineData("hip hop", "Hip Hop")]
    [InlineData("HipHop", "HipHop")]
    [InlineData("EDM", "EDM")]
    [InlineData("edm", "EDM")]
    [InlineData("drum & bass", "Drum & Bass")]
    public void CapitalizeGenre_KeepsAmpersandCompoundsAndExistingCasing(string input, string expected)
    {
        var result = DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.CapitalizeGenre(input);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void CapitalizeGenre_NeverFlattensExistingCasing()
    {
        var runnerSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        var capitalizeStart = runnerSource.IndexOf(
            "internal static string CapitalizeGenre(",
            StringComparison.Ordinal);
        Assert.True(capitalizeStart >= 0, "Missing CapitalizeGenre.");
        var body = runnerSource[capitalizeStart..(capitalizeStart + 1600)];

        // The old implementation title-cased via word[1..].ToLowerInvariant(), which
        // corrupted R&B → R&b and HipHop → Hiphop on every capitalization pass.
        Assert.DoesNotContain("ToLowerInvariant()", body, StringComparison.Ordinal);
        // The ampersand boundary keeps compound genres like R&B intact.
        Assert.Contains("chars[c - 1] == '&'", body, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- provider merge boundaries

    /// <summary>
    /// A stored aggregate plus an incoming label it already contains must not
    /// produce the aggregate again beside that label.
    /// </summary>
    [Fact]
    public async Task ProviderPass_StoredAggregatePlusIncomingValueDoesNotAccumulate()
    {
        var path = CreateAudio(".mp3");
        try
        {
            SetStoredGenres(path, ["Electronic,Hip Hop,Dance"]);

            await RunProviderPassAsync(path, ".mp3", ", ", genres: ["Dance"], styles: []);
            Assert.Equal(["Electronic,Hip Hop,Dance"], ReadStoredGenreEntries(path));

            await RunProviderPassAsync(path, ".mp3", ", ", genres: ["Dance"], styles: []);
            Assert.Equal(["Electronic,Hip Hop,Dance"], ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Theory]
    [InlineData(".mp3", ", ", "Electronic,Hip Hop", "Dance, Electronic, Hip Hop")]
    [InlineData(".flac", ", ", "Electronic, Hip Hop", "Dance, Electronic, Hip Hop")]
    [InlineData(".m4a", ", ", "Electronic,Hip Hop", "Dance|Electronic|Hip Hop")]
    public async Task ProviderPass_DecodesStoredContainerListBeforeMerge(
        string extension, string separator, string stored, string expected)
    {
        var path = CreateAudio(extension);
        try
        {
            SetStoredGenres(path, [stored]);

            await RunProviderPassAsync(path, extension, separator, genres: ["Dance"], styles: []);

            Assert.Equal(expected.Split('|'), ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderPass_KeepsNativeVorbisMultiValues()
    {
        var path = CreateAudio(".flac");
        try
        {
            SetStoredGenres(path, ["Electronic", "Hip Hop", "Dance"]);

            await RunProviderPassAsync(path, ".flac", "", genres: ["Trap"], styles: []);

            Assert.Equal(["Trap", "Electronic", "Hip Hop", "Dance"], ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderStylePass_DecodesStoredListBeforeMerge()
    {
        var path = CreateAudio(".mp3");
        try
        {
            SetStoredStyle(path, ["Electronic,Hip Hop"]);

            await RunProviderPassAsync(path, ".mp3", ", ", genres: [], styles: ["Dance"]);

            Assert.Equal(["Electronic, Hip Hop, Dance"], ReadStoredStyleEntries(path, ".mp3"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderPass_ProtectsLiteralCommaNameInsideAList()
    {
        var path = CreateAudio(".mp3");
        try
        {
            SetStoredGenres(path, ["Folk, World, & Country,Rock"]);

            await RunProviderPassAsync(path, ".mp3", ", ", genres: ["Pop"], styles: []);

            Assert.Equal(["Pop, Folk, World, & Country, Rock"], ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderPass_ProtectsLiteralCommaNameAlone()
    {
        var path = CreateAudio(".mp3");
        try
        {
            SetStoredGenres(path, ["Folk, World, & Country"]);

            await RunProviderPassAsync(path, ".mp3", ", ", genres: ["Rock"], styles: []);

            Assert.Equal(["Rock, Folk, World, & Country"], ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderPass_RetainsAmpersandAndSlashComposites()
    {
        var path = CreateAudio(".mp3");
        try
        {
            SetStoredGenres(path, ["R&B"]);

            await RunProviderPassAsync(path, ".mp3", ", ", genres: ["R&B/Swing"], styles: []);

            Assert.Equal(["R&B/Swing, R&B"], ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task ProviderPass_MergeOffReplacesStoredList()
    {
        var path = CreateAudio(".mp3");
        try
        {
            SetStoredGenres(path, ["Electronic,Hip Hop"]);

            await RunProviderPassAsync(path, ".mp3", ", ", genres: ["Dance"], styles: [], mergeGenres: false);

            Assert.Equal(["Dance"], ReadStoredGenreEntries(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    private static void SetStoredGenres(string path, IEnumerable<string> values)
    {
        using var file = TagLib.File.Create(path);
        file.Tag.Genres = values.ToArray();
        file.Save();
    }

    private static void SetStoredStyle(string path, IEnumerable<string> values)
        => LocalAutoTagRunner.SetSemanticRawTagForTest(path, "STYLE", values.ToArray());

    private static List<string> ReadStoredGenreEntries(string path)
    {
        using var file = TagLib.File.Create(path);
        return file.Tag.Genres
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .ToList();
    }

    private static List<string> ReadStoredStyleEntries(string path, string extension)
    {
        using var file = TagLib.File.Create(path);
        return LocalAutoTagRunner.ReadRawTagValues(file, extension, "STYLE")
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .ToList();
    }

    private static async Task RunProviderPassAsync(
        string path,
        string extension,
        string separator,
        List<string> genres,
        List<string> styles,
        bool mergeGenres = true)
    {
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
            Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        collaborators.GetType()
            .GetProperty(nameof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators.Logger))!
            .SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
        var runner = new LocalAutoTagRunner(collaborators);

        var source = new AutoTagTrack
        {
            Title = "Track",
            Artists = ["Artist"],
            Album = "Album",
            Genres = genres,
            Styles = styles
        };
        var config = new LocalAutoTagRunner.AutoTagRunnerConfig
        {
            Tags = ["genre", "style"],
            OverwriteTags = ["genre", "style"],
            MergeGenres = mergeGenres,
            MergeStyles = mergeGenres,
            Separators = new LocalAutoTagRunner.AutoTagSeparators
            {
                Id3 = separator,
                Vorbis = separator,
                Mp4 = separator
            }
        };
        var settings = new DeezSpoTagSettings();

        await runner.WriteTagsOnetaggerStyleAsync(
            new LocalAutoTagRunner.TagWriteRequest
            {
                FilePath = path,
                SourceTrack = source,
                CoreTrack = LocalAutoTagRunner.BuildCoreTrack(source, separator, false, settings),
                EffectiveTagSettings = new TagSettings { Genre = true, Style = true },
                Config = config,
                Settings = settings,
                PlatformId = "test",
                Separator = separator
            },
            CancellationToken.None);
    }

    private static string CreateAudio(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("autotag-genre-merge-").FullName;
        var path = Path.Combine(directory, "track" + extension);
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return path;
    }

    private static string ReadSource(params string[] pathParts)
        => PartialSourceReader.ReadTypeSource(pathParts);

    private static string ResolveRepoRoot()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (Directory.Exists(Path.Join(directory, "DeezSpoTag.Web"))
                && Directory.Exists(Path.Join(directory, "DeezSpoTag.Tests")))
            {
                return directory;
            }

            directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
