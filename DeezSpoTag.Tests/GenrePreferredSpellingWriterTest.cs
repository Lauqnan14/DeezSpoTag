using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using TagLib;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Cross-path regressions for the effective vocabulary spelling at real audio writer
/// boundaries. The preferred value deliberately contains every composite separator the
/// normalizer knows; it must remain one value even while composite normalization is off.
/// </summary>
[CollectionDefinition("Genre preferred spelling writer", DisableParallelization = true)]
public sealed class GenrePreferredSpellingWriterCollection;

[Collection("Genre preferred spelling writer")]
public sealed class GenrePreferredSpellingWriterTest
{
    private const string SourceAlias = "preferred spelling source";
    private const string TaxonId = "preferred-spelling-test";
    private const string PreferredSpelling = "R and B, R&B/Soul";

    public static IEnumerable<object[]> Extensions()
    {
        foreach (var extension in new[] { "mp3", "flac", "m4a" })
        {
            yield return new object[] { extension };
        }
    }

    public static IEnumerable<object[]> ProviderExtensions()
    {
        foreach (var extension in new[] { "mp3", "flac", "m4a" })
        {
            yield return new object[] { extension, false };
            yield return new object[] { extension, true };
        }
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public async Task TrackAndDownloadTaggerWritePreferredGenreAndStyleWithNormalizationOff(string extension)
    {
        var root = NewRoot();
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var path = CreateAudio(root, extension);
            var settingsService = await CreateSettingsService(root);
            var settings = settingsService.LoadSettings();
            Assert.False(settings.GenreNormalization.Enabled);
            Assert.True(settings.GenreNormalization.IsAtomic(PreferredSpelling));

            var track = new Track
            {
                Title = "Preferred spelling",
                MainArtist = new DeezSpoTag.Core.Models.Artist("Artist"),
                Album = new Album("Album") { Genre = [SourceAlias] },
                Styles = [SourceAlias]
            };
            track.ApplySettings(settings);
            Assert.Equal(new[] { PreferredSpelling }, track.Album.Genre);
            Assert.Equal(new[] { PreferredSpelling }, track.Styles);

            settings.Tags = new TagSettings { Genre = true, Style = true, SaveID3v1 = false };
            var tagger = new AudioTagger(NullLogger<AudioTagger>.Instance, settingsService);
            await tagger.TagTrackAsync(path, track, settings);

            AssertWrittenValues(path, extension);
        }
        finally
        {
            Cleanup(root);
        }
    }

    /// <summary>
    /// The AutoTag provider writer is an ordinary write: Genre Intelligence-owned
    /// spelling rules (preferred spellings, atomicity, aliases) must not apply
    /// on the way in. The terminal genre-intelligence stage owns cleanup; the
    /// provider stage writes the provider's values untouched (subject only to
    /// ordinary formatting such as capitalization).
    /// </summary>
    [Theory]
    [MemberData(nameof(ProviderExtensions))]
    public async Task AutoTagProviderWriterWritesProviderValuesUntouchedByGenreIntelligenceSpelling(string extension, bool customStyleTag)
    {
        var root = NewRoot();
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var path = CreateAudio(root, extension);
            var settings = (await CreateSettingsService(root)).LoadSettings();
            var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
                Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
            collaborators.GetType().GetProperty(nameof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators.Logger))!
                .SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
            var runner = new LocalAutoTagRunner(collaborators);
            var source = new AutoTagTrack
            {
                Title = "Preferred spelling",
                Artists = ["Artist"],
                Album = "Album",
                Genres = [SourceAlias],
                Styles = [SourceAlias]
            };
            var config = new LocalAutoTagRunner.AutoTagRunnerConfig
            {
                Tags = ["genre", "style"],
                Overwrite = true,
                CapitalizeGenres = true,
                Separators = new LocalAutoTagRunner.AutoTagSeparators
                {
                    Id3 = ",",
                    Vorbis = ";",
                    Mp4 = ","
                }
            };
            if (customStyleTag)
            {
                config.StylesOptions = "customTag";
                config.StylesCustomTag = new LocalAutoTagRunner.AutoTagStylesCustomTag
                {
                    Id3 = "PERSONAL_STYLE",
                    Vorbis = "PERSONAL_STYLE",
                    Mp4 = "PERSONAL_STYLE"
                };
            }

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

            // Untouched by Genre Intelligence spelling rules: the provider's
            // source alias is written as-is (plain capitalization aside), NOT
            // rewritten to the preferred spelling, and never split.
            using var written = TagLib.File.Create(path);
            Assert.Equal(new[] { "Preferred Spelling Source" }, written.Tag.Genres);
            var style = LocalAutoTagRunner.ReadRawTagValues(written, "." + extension, customStyleTag ? "PERSONAL_STYLE" : "STYLE")
                .SelectMany(value => value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(value => value.Length > 0)
                .ToList();
            Assert.Equal(new[] { "Preferred Spelling Source" }, style);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public async Task QuickTagSaveAndClonePreservePreferredGenreAndStyleAsWholeValues(string extension)
    {
        var root = NewRoot();
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var source = CreateAudio(root, extension, "source");
            var destination = CreateAudio(root, extension, "destination");
            var settingsService = await CreateSettingsService(root);
            var service = await CreateQuickTagService(root, settingsService);
            _ = service.Save(new QuickTagSaveRequest
            {
                Path = source,
                Changes =
                [
                    new QuickTagChangeRequest { Type = "genre", Value = Json($"\"{SourceAlias}\"") },
                    new QuickTagChangeRequest { Type = "raw", Tag = "STYLE", Value = Json($"[\"{SourceAlias}\"]") }
                ]
            });
            AssertWrittenValues(source, extension);

            var clone = service.CloneAllTags(source, destination, enforceLibraryPathCheck: false);
            Assert.True(clone.Success, clone.Error);
            AssertWrittenValues(destination, extension);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task QuickTagMp4AtlAdditionalFields_RemainReadableAndAtomicGenresStayWhole()
    {
        var root = NewRoot();
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var path = CreateAudio(root, "m4a");
            var track = new ATL.Track(path);
            var additional = track.AdditionalFields ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            additional["----:com.apple.iTunes:PERSONAL_STYLE"] = "R&B";
            track.AdditionalFields = additional;
            Assert.True(track.Save(), "the synthetic ATL additional field must persist");

            var settingsService = await CreateSettingsService(root);
            var service = await CreateQuickTagService(root, settingsService);
            var dump = service.Dump(path, includeArtworkData: false, enforceLibraryPathCheck: false);

            var styleKey = Assert.Single(dump.Tags.Keys, key =>
                key.EndsWith("PERSONAL_STYLE", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new[] { "R&B" }, dump.Tags[styleKey].ToArray());
            Assert.Single(dump.Tags[styleKey]);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public void TerminalVerificationRereadsWithEffectiveAtomicNormalization(string extension)
    {
        var root = NewRoot();
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var path = CreateAudio(root, extension);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = [PreferredSpelling];
                file.Save();
            }
            LocalAutoTagRunner.SetSemanticRawTagForTest(path, "STYLE", [PreferredSpelling]);

            var plan = new Dictionary<PersonalGenreTaxonKind, List<string>>
            {
                [PersonalGenreTaxonKind.Genre] = [PreferredSpelling],
                [PersonalGenreTaxonKind.Style] = [PreferredSpelling]
            };
            var selected = new HashSet<string>(StringComparer.Ordinal) { "genre", "style" };
            var options = new AutoTagGenreIntelligenceSettings();

            Assert.Empty(GenreSemanticTagIo.VerifyWrittenFields(
                path, "." + extension, "STYLE", plan, options, selected,
                normalization: CreateNormalization()));

            // Joined containers split the comma when verification falls back to defaults.
            // This proves the effective normalization above is doing real work.
            if (extension != "flac")
            {
                Assert.NotEmpty(GenreSemanticTagIo.VerifyWrittenFields(
                    path, "." + extension, "STYLE", plan, options, selected));
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task DownloadIntentNormalizationUsesAtomicKeysWithNormalizationOff()
    {
        var root = NewRoot();
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var settingsService = await CreateSettingsService(root);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            typeof(DownloadIntentService).GetField("_settingsService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, settingsService);
            var normalize = typeof(DownloadIntentService).GetMethod("NormalizeGenres", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var values = (List<string>)normalize.Invoke(service, [new[] { SourceAlias }])!;

            Assert.Equal(new[] { PreferredSpelling }, values);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void DownloadAndDiagnosticHostsRegisterAndPrimeTheSharedNormalizationProvider()
    {
        var root = ResolveRepositoryRoot();
        var api = System.IO.File.ReadAllText(Path.Combine(root, "DeezSpoTag.API", "Program.cs"));
        var workers = System.IO.File.ReadAllText(Path.Combine(root, "DeezSpoTag.Workers", "Program.cs"));
        foreach (var host in new[] { api, workers })
        {
            Assert.Contains("AddSingleton<DeezSpoTag.Services.Genre.PersonalGenreStore>()", host, StringComparison.Ordinal);
            Assert.Contains("AddSingleton<DeezSpoTag.Services.Genre.GenreNormalizationProvider>()", host, StringComparison.Ordinal);
            Assert.Contains("MigrateAndPrimeAsync(", host, StringComparison.Ordinal);
        }

        var cli = System.IO.File.ReadAllText(Path.Combine(root, "Tools", "AutoTagRunnerCli", "Program.cs"));
        Assert.Contains("AddSingleton<PersonalGenreStore>()", cli, StringComparison.Ordinal);
        Assert.Contains("AddSingleton<PersonalGenreService>()", cli, StringComparison.Ordinal);
        Assert.Contains("AddSingleton<GenreNormalizationProvider>()", cli, StringComparison.Ordinal);
        Assert.Contains("LocalAutoTagRunner.LocalAutoTagRunnerCollaborators", cli, StringComparison.Ordinal);
        Assert.Contains("MigrateAndPrimeAsync(", cli, StringComparison.Ordinal);
        Assert.Contains("GetRequiredService<DeezSpoTagSettingsService>().LoadSettings()", cli, StringComparison.Ordinal);
        Assert.DoesNotContain("GetStaticDefaultSettings()", cli, StringComparison.Ordinal);
    }

    private static async Task<QuickTagService> CreateQuickTagService(string root, DeezSpoTagSettingsService settingsService)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(root, "library.db") + ";Pooling=False"
            })
            .Build();
        await using (var connection = new SqliteConnection(configuration.GetConnectionString("Library")))
        {
            await connection.OpenAsync();
            await using var schema = typeof(LibraryRepository).Assembly.GetManifestResourceStream("DeezSpoTag.Services.Library.Schema.library.sql")!;
            using var reader = new StreamReader(schema);
            await using var schemaCommand = connection.CreateCommand();
            schemaCommand.CommandText = await reader.ReadToEndAsync();
            await schemaCommand.ExecuteNonQueryAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO folder(id, root_path, display_name) VALUES(1, @root, 'Test library');";
            command.Parameters.AddWithValue("root", root);
            await command.ExecuteNonQueryAsync();
        }

        var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        var environment = new TestHostEnvironment { ContentRootPath = root };
        var store = new LibraryConfigStore(repository, NullLogger<LibraryConfigStore>.Instance, environment);
        return new QuickTagService(NullLogger<QuickTagService>.Instance, store, settingsService, null!);
    }

    private static async Task<DeezSpoTagSettingsService> CreateSettingsService(string root)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(root, "genre.db") + ";Pooling=False"
            })
            .Build();
        var store = new PersonalGenreStore(configuration);
        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            TaxonId,
            "Original Test Term",
            PersonalGenreTaxonKind.Genre,
            Aliases: [SourceAlias, PreferredSpelling]));
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Enabled: true,
            NormalizeGenreTags: false,
            TermEdits: [new PersonalGenreTermEdit(TaxonId, OriginalName: PreferredSpelling)],
            GenreTagBlockList: []));
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.RefreshAsync();
        return new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance, provider);
    }

    private static GenreNormalizationSnapshot CreateNormalization()
    {
        var catalog = new PersonalGenreCatalog(
            [new PersonalGenreTaxon(TaxonId, "Original Test Term", PersonalGenreTaxonKind.Genre,
                Aliases: [SourceAlias, PreferredSpelling])],
            [new PersonalGenreTermEdit(TaxonId, OriginalName: PreferredSpelling)]);
        return GenreNormalizationSnapshot.Create(
            enabled: false,
            rules: [],
            blockList: [],
            catalog: catalog);
    }

    private static void AssertWrittenValues(string path, string extension, string styleTagName = "STYLE")
    {
        using var file = TagLib.File.Create(path);
        Assert.Equal(new[] { PreferredSpelling }, file.Tag.Genres);
        var style = LocalAutoTagRunner.ReadRawTagValues(file, "." + extension, styleTagName)
            .SelectMany(value => value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(value => value.Length > 0)
            .ToList();
        Assert.Equal(new[] { PreferredSpelling }, style);
    }

    private static string CreateAudio(string root, string extension, string name = "track")
    {
        var path = Path.Combine(root, name + "." + extension);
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

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private static string NewRoot()
        => Directory.CreateTempSubdirectory("genre-preferred-writer-").FullName;

    private static void Cleanup(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string ResolveRepositoryRoot([CallerFilePath] string sourceFilePath = "")
    {
        foreach (var start in new[]
                 {
                     Path.GetDirectoryName(sourceFilePath)!,
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory(),
                     Path.GetDirectoryName(typeof(DownloadIntentService).Assembly.Location)!
                 })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null && !System.IO.File.Exists(Path.Combine(directory.FullName, "DeezSpoTag.API", "Program.cs")))
            {
                directory = directory.Parent;
            }

            if (directory is not null)
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private sealed class TestHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
