using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TagLib;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Real writer -> saved audio file -> real LocalLibraryScanner -> SQLite -> LibraryRepository
/// reopen coverage for the physical date fields the app actually writes. No database schema
/// or writer meaning is changed by these regressions.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class AutoTagDateIndexRoundTripTest
{
    private static readonly string[] Extensions = [".flac", ".mp3", ".m4a"];

    public static TheoryData<string, string> DateCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var extension in Extensions)
        {
            foreach (var name in DateCase.AllNames)
            {
                data.Add(extension, name);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DateCases))]
    public async Task ScannerMapsPrimaryAndLegacyDatesWithExplicitPrecedence(string extension, string caseName)
    {
        var spec = DateCase.ByName(caseName);
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"No valid audio fixture could be created for {extension}.");

        WriteDateTags(fixture.Path, extension, spec);
        var (release, publish, _) = ScanWithRealScannerMapping(fixture.Path);

        Assert.Equal(spec.ExpectedRelease, release);
        Assert.Equal(spec.ExpectedPublish, publish);
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task YearAloneNeverBecomesAFullDate(string extension)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"No valid audio fixture could be created for {extension}.");

        WriteDateTags(fixture.Path, extension, new DateCase { YearOnly = 2019 });
        var (release, publish, year) = ScanWithRealScannerMapping(fixture.Path);

        Assert.True(year is null or 2019, $"Unexpected container year: {year}");
        Assert.DoesNotContain("-", release ?? string.Empty);
        Assert.True(release is null || release == "2019", $"Year-only input produced an invented date: {release}");
        Assert.Null(publish);
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task YearFieldOnScanDataDoesNotManufactureAReleaseDate(string extension)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"No valid audio fixture could be created for {extension}.");

        var (release, publish) = ScanWithYearOnlyScanData(fixture.Path, 2019);

        Assert.Null(release);
        Assert.Null(publish);
    }

    [Fact]
    public async Task Id3YearAndDayFramesCombineIntoOneFullDate()
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".mp3");
        Assert.True(fixture.Available);

        // TagLib rewrites a version 2.3 TYER/TDAT pair into a synthesized, malformed TDRC
        // when it reopens the file, so keep the frames in an ID3v2.4 container for this
        // reader-level regression. The writer-version behavior belongs to Task 1.
        using (var file = TagLib.File.Create(fixture.Path))
        {
            var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagTypes.Id3v2, true);
            id3.Version = 4;
            TagLib.Id3v2.TextInformationFrame.Get(id3, "TYER", true).Text = ["2020"];
            TagLib.Id3v2.TextInformationFrame.Get(id3, "TDAT", true).Text = ["3005"];
            file.Save();
        }

        var (release, publish, _) = ScanWithRealScannerMapping(fixture.Path);

        Assert.Equal("2020-05-30", release);
        Assert.Null(publish);
    }

    [Fact]
    public async Task Mp4DayFieldWinsOverCustomDateAndDuplicatesCollapse()
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".m4a");
        Assert.True(fixture.Available);

        using (var file = TagLib.File.Create(fixture.Path))
        {
            var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
            Assert.True(AppleDashBoxReflectionHelper.TrySetValues(apple, "©day", ["2021-03-14"]));
            Assert.True(AppleDashBoxReflectionHelper.TrySetValues(apple, "DATE", ["2001-01-01"]));
            Assert.True(AppleDashBoxReflectionHelper.TrySetValues(apple, "ORIGINALDATE", ["1999-12-31"]));
            file.Save();
        }

        var (release, publish, _) = ScanWithRealScannerMapping(fixture.Path);
        Assert.Equal("2021-03-14", release);
        Assert.Equal("1999-12-31", publish);
        Assert.DoesNotContain("2001-01-01", release ?? string.Empty);
    }

    [Fact]
    public async Task Mp4CustomDateIsUsableWhenNativeDayIsAbsent()
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".m4a");
        Assert.True(fixture.Available);

        using (var file = TagLib.File.Create(fixture.Path))
        {
            var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
            Assert.True(AppleDashBoxReflectionHelper.TrySetValues(apple, "DATE", ["2001-01-01"]));
            file.Save();
        }

        var (release, publish, _) = ScanWithRealScannerMapping(fixture.Path);
        Assert.Equal("2001-01-01", release);
        Assert.Null(publish);
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task RealScannerIngestAndRepositoryReopenPreserveBothDates(string extension)
    {
        var root = Path.Join(Path.GetTempPath(), "dsh-date-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        try
        {
            using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
            Assert.True(fixture.Available, $"No valid audio fixture could be created for {extension}.");

            WriteDateTags(
                fixture.Path,
                extension,
                new DateCase
                {
                    PrimaryRelease = ["2021-03-14"],
                    LegacyRelease = ["2001-01-01"],
                    PrimaryPublish = ["1999-12-31"],
                    LegacyPublish = ["2005-06-07"]
                });

            var musicRoot = Path.Join(root, "music");
            var libraryPath = Path.Join(musicRoot, "Artist", "Album", "01 Track" + extension);
            Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
            System.IO.File.Copy(fixture.Path, libraryPath, overwrite: true);
            var before = SHA256.HashData(System.IO.File.ReadAllBytes(libraryPath));

            var dbPath = Path.Join(root, "library.db");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
                })
                .Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            var folder = await repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
                RootPath: musicRoot,
                DisplayName: "Music",
                Enabled: true,
                LibraryName: "Music",
                DesiredQuality: "flac",
                ConvertEnabled: false,
                ConvertFormat: null,
                ConvertBitrate: null,
                AutoTagProfileId: "profile"));

            var configStore = new LibraryConfigStore(
                repository,
                NullLogger<LibraryConfigStore>.Instance,
                new TestWebHostEnvironment(root));
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var scanner = new LocalLibraryScanner(
                configStore,
                settingsService,
                new AudioQualitySignalAnalyzer(NullLogger<AudioQualitySignalAnalyzer>.Instance),
                NullLogger<LocalLibraryScanner>.Instance);

            var snapshot = scanner.ScanFiles(folder, [libraryPath], progress: null, CancellationToken.None);
            var payload = LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot);
            var track = Assert.Single(payload.Tracks);
            Assert.Equal("2021-03-14", track.TagReleaseDate);
            Assert.Equal("1999-12-31", track.TagPublishDate);

            await repository.IngestLocalScanAsync(
                [folder],
                payload.Artists,
                payload.Albums,
                payload.Tracks,
                pruneMissingArtists: false,
                CancellationToken.None);

            var reopened = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            var states = await reopened.GetLocalScanFileStatesAsync(folder.Id, CancellationToken.None);
            var state = Assert.Single(states.Values);
            Assert.Equal("2021-03-14", state.Scan.TagReleaseDate);
            Assert.Equal("1999-12-31", state.Scan.TagPublishDate);
            Assert.Equal(before, SHA256.HashData(System.IO.File.ReadAllBytes(libraryPath)));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // best-effort cleanup
            }
        }
    }

    private static (string? Release, string? Publish, int? Year) ScanWithRealScannerMapping(string path)
    {
        using var file = TagLib.File.Create(path);
        var dataType = typeof(LocalLibraryScanner).GetNestedType("TrackScanData", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("TrackScanData not found.");
        var data = Activator.CreateInstance(dataType, nonPublic: true)
            ?? throw new InvalidOperationException("TrackScanData could not be created.");
        SetProperty(dataType, data, "FilePath", path);
        SetProperty(dataType, data, "TrackTitle", Path.GetFileNameWithoutExtension(path));

        var apply = typeof(LocalLibraryScanner).GetMethod("ApplyPrimaryTagValues", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ApplyPrimaryTagValues not found.");
        apply.Invoke(null, [file, data]);

        var finalize = typeof(LocalLibraryScanner).GetMethod("FinalizeTrackScanData", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("FinalizeTrackScanData not found.");
        finalize.Invoke(null, [data, "Artist", "Album"]);

        return (
            GetProperty<string?>(dataType, data, "TagReleaseDate"),
            GetProperty<string?>(dataType, data, "TagPublishDate"),
            GetProperty<int?>(dataType, data, "TagYear"));
    }

    private static (string? Release, string? Publish) ScanWithYearOnlyScanData(string path, int year)
    {
        using var file = TagLib.File.Create(path);
        var dataType = typeof(LocalLibraryScanner).GetNestedType("TrackScanData", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("TrackScanData not found.");
        var data = Activator.CreateInstance(dataType, nonPublic: true)
            ?? throw new InvalidOperationException("TrackScanData could not be created.");
        SetProperty(dataType, data, "FilePath", path);
        SetProperty(dataType, data, "TrackTitle", Path.GetFileNameWithoutExtension(path));
        SetProperty(dataType, data, "TagYear", year);

        var finalize = typeof(LocalLibraryScanner).GetMethod("FinalizeTrackScanData", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("FinalizeTrackScanData not found.");
        finalize.Invoke(null, [data, "Artist", "Album"]);

        return (
            GetProperty<string?>(dataType, data, "TagReleaseDate"),
            GetProperty<string?>(dataType, data, "TagPublishDate"));
    }

    private static void SetProperty(Type type, object instance, string name, object? value)
    {
        var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property {name} not found.");
        property.SetValue(instance, value);
    }

    private static T? GetProperty<T>(Type type, object instance, string name)
    {
        var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property {name} not found.");
        return (T?)property.GetValue(instance);
    }

    private static void WriteDateTags(string path, string extension, DateCase spec)
    {
        using var file = TagLib.File.Create(path);

        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagTypes.Id3v2, true);
            id3.Version = 4;
            SetTextFrame(id3, "TDRC", spec.PrimaryRelease);
            SetTextFrame(id3, "TDRL", spec.PrimaryPublish);
            SetUserTextFrame(id3, "RELEASEDATE", spec.LegacyRelease);
            SetUserTextFrame(id3, "PUBLISHDATE", spec.LegacyPublish);
        }
        else if (extension.Equals(".flac", StringComparison.OrdinalIgnoreCase))
        {
            var xiph = (TagLib.Ogg.XiphComment)file.GetTag(TagTypes.Xiph, true);
            SetVorbisField(xiph, "DATE", spec.PrimaryRelease);
            SetVorbisField(xiph, "ORIGINALDATE", spec.PrimaryPublish);
            SetVorbisField(xiph, "RELEASEDATE", spec.LegacyRelease);
            SetVorbisField(xiph, "PUBLISHDATE", spec.LegacyPublish);
        }
        else
        {
            var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
            SetDash(apple, "©day", spec.PrimaryRelease);
            SetDash(apple, "ORIGINALDATE", spec.PrimaryPublish);
            SetDash(apple, "RELEASEDATE", spec.LegacyRelease);
            SetDash(apple, "PUBLISHDATE", spec.LegacyPublish);
        }

        if (spec.YearOnly.HasValue)
        {
            if (extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".m4b", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                // Write the exact strings the app writes; TagLib's combined Year setter
                // leaves only a native day value that container readers expand to Jan 1.
                var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
                var yearText = spec.YearOnly.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                SetDash(apple, "©day", [yearText]);
                SetDash(apple, "DATE", [yearText]);
            }
            else
            {
                file.Tag.Year = (uint)spec.YearOnly.Value;
            }
        }

        file.Save();
    }

    private static void SetTextFrame(TagLib.Id3v2.Tag tag, string name, string[]? values)
    {
        if (values is null)
        {
            return;
        }

        TagLib.Id3v2.TextInformationFrame.Get(tag, name, true).Text = values;
    }

    private static void SetUserTextFrame(TagLib.Id3v2.Tag tag, string name, string[]? values)
    {
        if (values is null)
        {
            return;
        }

        TagLib.Id3v2.UserTextInformationFrame.Get(tag, name, true).Text = values;
    }

    private static void SetVorbisField(TagLib.Ogg.XiphComment tag, string name, string[]? values)
    {
        if (values is null)
        {
            return;
        }

        tag.SetField(name, values);
    }

    private static void SetDash(TagLib.Mpeg4.AppleTag tag, string name, string[]? values)
    {
        if (values is null)
        {
            return;
        }

        if (values.Any(value => string.IsNullOrWhiteSpace(value)))
        {
            tag.SetDashBox("com.apple.iTunes", name, string.Empty);
            return;
        }

        Assert.True(AppleDashBoxReflectionHelper.TrySetValues(tag, name, values));
    }

    private sealed record DateCase
    {
        public static readonly string[] AllNames =
        [
            "primary_release_only",
            "primary_publish_only",
            "distinct_release_and_publish",
            "primary_release_beats_legacy",
            "primary_publish_beats_legacy",
            "invalid_primary_release_exposes_legacy",
            "empty_primary_publish_exposes_legacy",
            "malformed_primary_release_exposes_legacy",
            "duplicate_primary_release_single_value",
            "timestamp_primary_release_is_date_only",
            "no_dates",
            "legacy_release_only",
            "legacy_publish_only",
            "release_and_publish_independent"
        ];

        public string[]? PrimaryRelease { get; init; }
        public string[]? LegacyRelease { get; init; }
        public string[]? PrimaryPublish { get; init; }
        public string[]? LegacyPublish { get; init; }
        public int? YearOnly { get; init; }
        public string? ExpectedRelease { get; init; }
        public string? ExpectedPublish { get; init; }

        public static DateCase ByName(string name) => name switch
        {
            "primary_release_only" => new DateCase
            {
                PrimaryRelease = ["2021-03-14"], ExpectedRelease = "2021-03-14"
            },
            "primary_publish_only" => new DateCase
            {
                PrimaryPublish = ["1999-12-31"], ExpectedPublish = "1999-12-31"
            },
            "distinct_release_and_publish" => new DateCase
            {
                PrimaryRelease = ["2021-03-14"],
                PrimaryPublish = ["1999-12-31"],
                ExpectedRelease = "2021-03-14",
                ExpectedPublish = "1999-12-31"
            },
            "primary_release_beats_legacy" => new DateCase
            {
                PrimaryRelease = ["2021-03-14"],
                LegacyRelease = ["2001-01-01"],
                ExpectedRelease = "2021-03-14"
            },
            "primary_publish_beats_legacy" => new DateCase
            {
                PrimaryPublish = ["1999-12-31"],
                LegacyPublish = ["2005-06-07"],
                ExpectedPublish = "1999-12-31"
            },
            "invalid_primary_release_exposes_legacy" => new DateCase
            {
                PrimaryRelease = ["not-a-date"],
                LegacyRelease = ["2001-01-01"],
                ExpectedRelease = "2001-01-01"
            },
            "empty_primary_publish_exposes_legacy" => new DateCase
            {
                PrimaryPublish = [string.Empty],
                LegacyPublish = ["2005-06-07"],
                ExpectedPublish = "2005-06-07"
            },
            "malformed_primary_release_exposes_legacy" => new DateCase
            {
                PrimaryRelease = ["2021-99-99"],
                LegacyRelease = ["2001-01-01"],
                ExpectedRelease = "2001-01-01"
            },
            "duplicate_primary_release_single_value" => new DateCase
            {
                PrimaryRelease = ["2021-03-14", "2021-03-14"],
                ExpectedRelease = "2021-03-14"
            },
            "timestamp_primary_release_is_date_only" => new DateCase
            {
                PrimaryRelease = ["2021-03-14T22:10:00"],
                ExpectedRelease = "2021-03-14"
            },
            "no_dates" => new DateCase(),
            "legacy_release_only" => new DateCase
            {
                LegacyRelease = ["2001-01-01"], ExpectedRelease = "2001-01-01"
            },
            "legacy_publish_only" => new DateCase
            {
                LegacyPublish = ["2005-06-07"], ExpectedPublish = "2005-06-07"
            },
            "release_and_publish_independent" => new DateCase
            {
                PrimaryRelease = ["2021-03-14"],
                PrimaryPublish = ["not-a-date"],
                LegacyPublish = ["2005-06-07"],
                ExpectedRelease = "2021-03-14",
                ExpectedPublish = "2005-06-07"
            },
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
        };
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public TestWebHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            WebRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
            WebRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
    }
}
