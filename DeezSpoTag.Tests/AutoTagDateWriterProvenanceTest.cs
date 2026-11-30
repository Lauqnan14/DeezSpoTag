using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Task 1 regressions: provider date provenance and the physical date writers.
///
/// Release and publish are two independent facts. The writer must keep them in
/// their existing separate physical fields (DATE/TDRC/©day versus
/// ORIGINALDATE/TDRL), never manufacture one from the other, and never duplicate
/// a value across repeated runs. These tests drive the real writer against real
/// ffmpeg-generated containers; they do not rename text files.
/// </summary>
public sealed class AutoTagDateWriterProvenanceTest
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string ReleaseTag = "releaseDate";
    private const string PublishTag = "publishDate";
    private const string FullDate = "Y-M-D";
    private const string YearOnly = "Y";

    private static readonly DateTime ReleaseMoment = new(2020, 2, 3);
    private static readonly DateTime PublishMoment = new(2019, 1, 9);
    private static readonly DateTime SeedReleaseMoment = new(1999, 12, 31);
    private static readonly DateTime SeedPublishMoment = new(1998, 10, 11);

    public static IEnumerable<object[]> ContainerCases()
    {
        // extension, id3v24, release raw field, publish raw field, extra release-part field
        yield return new object[] { ".flac", true, "DATE", "ORIGINALDATE", null };
        yield return new object[] { ".mp3", true, "TDRC", "TDRL", null };
        yield return new object[] { ".mp3", false, "TDRC", "TDRL", null };
        yield return new object[] { ".m4a", true, "©day", "ORIGINALDATE", null };
    }

    // -- provider provenance ------------------------------------------------

    [Fact]
    public async Task MusicBrainzFakeResponse_KeepsSelectedReleaseDateSeparateFromFirstReleaseDate()
    {
        var recordingId = Guid.NewGuid().ToString();
        var artistId = Guid.NewGuid().ToString();
        var releaseId = Guid.NewGuid().ToString();
        var urls = new List<string>();

        using var http = new HttpClient(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            urls.Add(path);
            if (path.Contains("/recording/", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new Recording
                {
                    Id = recordingId,
                    Title = "Song",
                    Length = 180000,
                    FirstReleaseDate = "1977-05-01",
                    Isrcs = ["USRC1000001"],
                    ArtistCredit =
                    [
                        new ArtistCredit
                        {
                            Name = "Artist",
                            Artist = new Artist { Id = artistId, Name = "Artist" }
                        }
                    ]
                }, JsonOptions));
            }

            if (path.EndsWith("/release", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(new BrowseReleases
                {
                    ReleaseCount = 1,
                    Releases =
                    [
                        new Release
                        {
                            Id = releaseId,
                            Title = "Later Album",
                            Country = "US",
                            Date = "2001-01-01",
                            Status = "Official",
                            ReleaseGroup = new ReleaseGroup
                            {
                                Id = Guid.NewGuid().ToString(),
                                PrimaryType = "Album",
                                FirstReleaseDate = "1977-05-01"
                            }
                        }
                    ]
                }, JsonOptions));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var matcher = new MusicBrainzMatcher(
            new MusicBrainzClient(http, NullLogger<MusicBrainzClient>.Instance),
            NullLogger<MusicBrainzMatcher>.Instance);
        var info = new AutoTagAudioInfo
        {
            Title = "Song",
            Artist = "Artist",
            Artists = ["Artist"],
            DurationSeconds = 180,
            Isrc = "USRC1000001",
            Tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["MUSICBRAINZ_TRACK_ID"] = [recordingId]
            }
        };
        var result = await matcher.MatchAsync(
            info,
            new AutoTagMatchingConfig { Strictness = 0.7, MatchDuration = false },
            new MusicBrainzMatchConfig { PreferredReleaseCountries = "US" },
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(urls, url => url.EndsWith("/release", StringComparison.Ordinal));
        var track = result!.Track;

        // The selected release supplies ReleaseDate; the recording's first release
        // stays as a separate raw ORIGINALDATE value.
        Assert.Equal(new DateTime(2001, 1, 1), track.ReleaseDate);
        // The same first-release date appears on both the recording and the
        // selected release group. It must stay one provenance value, not two.
        Assert.Equal(new[] { "1977-05-01" }, track.Other["ORIGINALDATE"]);

        // First-release evidence must never be silently re-labelled as PublishDate.
        Assert.Null(track.PublishDate);
    }

    [Fact]
    public void BeatportFactory_KeepsPublishDateDistinctFromReleaseDate()
    {
        var source = new BeatportTrackInfo
        {
            Title = "Song",
            Artists = ["Artist"],
            AlbumArtists = ["Artist"],
            ReleaseDate = new DateTime(2020, 2, 3),
            PublishDate = new DateTime(2019, 1, 9)
        };

        var mapped = AutoTagTrackFactory.FromBeatport(source);

        Assert.Equal(new DateTime(2020, 2, 3), mapped.ReleaseDate);
        Assert.Equal(new DateTime(2019, 1, 9), mapped.PublishDate);
        Assert.NotEqual(mapped.ReleaseDate, mapped.PublishDate);
    }

    // -- parser contract ----------------------------------------------------

    public static IEnumerable<object[]> MusicBrainzDateCases()
    {
        yield return new object[] { "2020-02-03", new DateTime?(new DateTime(2020, 2, 3)) };
        yield return new object[] { "2020-02", new DateTime?(new DateTime(2020, 2, 1)) };
        yield return new object[] { "2020", new DateTime?(new DateTime(2020, 1, 1)) };
        yield return new object[] { "not-a-date", null };
        yield return new object[] { "", null };
        yield return new object[] { "0000-00-00", null };
        // The MusicBrainz contract is date-only; a timestamp is not a release date.
        yield return new object[] { "2020-02-03T12:34:56Z", null };
    }

    [Theory]
    [MemberData(nameof(MusicBrainzDateCases))]
    public void MusicBrainzParser_AcceptsOnlyItsDeclaredDatePrecision(string raw, DateTime? expected)
    {
        var parse = typeof(MusicBrainzMatcher).GetMethod("ParseDate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("MusicBrainzMatcher.ParseDate not found.");
        Assert.Equal(expected, (DateTime?)parse.Invoke(null, [raw]));
    }

    [Theory]
    [InlineData("2020-02-03", true)]
    [InlineData("not-a-date", false)]
    [InlineData("", false)]
    [InlineData("0000-00-00", false)]
    public void DeezerParser_RejectsInvalidDates(string raw, bool valid)
    {
        var parse = typeof(DeezerMatcher).GetMethod("TryParseDate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("DeezerMatcher.TryParseDate not found.");
        var parsed = (DateTime?)parse.Invoke(null, [raw]);
        Assert.Equal(valid, parsed.HasValue);
    }

    [Theory]
    [InlineData("2020", true)]
    [InlineData("0000", false)]
    [InlineData("not-a-date", false)]
    public void SpotifyParser_RejectsZeroYearSentinel(string raw, bool valid)
    {
        var parse = typeof(SpotifyClient).GetMethod("TryParseDate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("SpotifyClient.TryParseDate not found.");
        var parsed = (DateTime?)parse.Invoke(null, [raw]);
        Assert.Equal(valid, parsed.HasValue);
    }

    [Theory]
    [InlineData("2020-02-03", true)]
    [InlineData("2020", false)]
    [InlineData("not-a-date", false)]
    public void BeatportParser_OnlyAcceptsFullDates(string raw, bool valid)
    {
        var parse = typeof(BeatportMatcher).GetMethod("ParseDate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("BeatportMatcher.ParseDate not found.");
        var parsed = (DateTime?)parse.Invoke(null, [raw]);
        Assert.Equal(valid, parsed.HasValue);
    }

    [Theory]
    [InlineData("2020-02-03", true)]
    [InlineData("0000-00-00", false)]
    [InlineData("not-a-date", false)]
    [InlineData("2020-02-03T12:34:56Z", true)]
    public void DownloadTaggerDateParser_RejectsSentinelAndInvalidValues(string raw, bool valid)
    {
        var parsed = DeezSpoTag.Core.Models.CustomDate.FromString(raw);
        Assert.Equal(valid, parsed.IsValid());
        Assert.Equal(valid, parsed.ToDateTime().HasValue);
    }

    // -- physical writer ----------------------------------------------------

    [Theory]
    [MemberData(nameof(ContainerCases))]
    public async Task DistinctDatesAreWrittenToSeparateFieldsWithoutCrossOverwrite(
        string extension, bool id3v24, string releaseField, string publishField, string? releasePartField)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");

        await WriteDatesAsync(fixture.Path, ReleaseMoment, PublishMoment,
            [ReleaseTag, PublishTag], overwrite: true, id3v24, FullDate);

        using var file = TagLib.File.Create(fixture.Path);
        var release = Read(file, extension, releaseField);
        var publish = Read(file, extension, publishField);
        Assert.Equal("2020-02-03", release);
        Assert.Equal("2019-01-09", publish);

        if (releasePartField is not null)
        {
            Assert.Equal("0302", Read(file, extension, releasePartField));
        }

        // Neither field borrows the other field's value.
        Assert.DoesNotContain("2019-01-09", ReadAll(file, extension, releaseField));
        Assert.DoesNotContain("2020-02-03", ReadAll(file, extension, publishField));
    }

    [Theory]
    [MemberData(nameof(ContainerCases))]
    public async Task YearOnlyDateFormatWritesOnlyTheYear(
        string extension, bool id3v24, string releaseField, string publishField, string? releasePartField)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");

        await WriteDatesAsync(fixture.Path, ReleaseMoment, PublishMoment,
            [ReleaseTag, PublishTag], overwrite: true, id3v24, YearOnly);

        using var file = TagLib.File.Create(fixture.Path);
        Assert.Equal("2020", Read(file, extension, releaseField));
        Assert.Equal("2019", Read(file, extension, publishField));
        if (releasePartField is not null)
        {
            Assert.Empty(ReadAll(file, extension, releasePartField));
        }
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task UnselectedDateTagWritesNothing(string extension)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");

        var before = SnapshotDateFields(fixture.Path, extension);

        // Dates exist on the source track, but neither tag is selected.
        await WriteDatesAsync(fixture.Path, ReleaseMoment, PublishMoment,
            [], overwrite: true, id3v24: true, FullDate);

        Assert.Equal(before, SnapshotDateFields(fixture.Path, extension));
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task AbsentSourceDateWritesNothing(string extension)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");

        var before = SnapshotDateFields(fixture.Path, extension);

        await WriteDatesAsync(fixture.Path, release: null, publish: null,
            [ReleaseTag, PublishTag], overwrite: true, id3v24: true, FullDate);

        Assert.Equal(before, SnapshotDateFields(fixture.Path, extension));
    }

    [Theory]
    [MemberData(nameof(ContainerCases))]
    public async Task OverwriteDisabledKeepsExistingDates_OverwriteEnabledReplacesBoth(
        string extension, bool id3v24, string releaseField, string publishField, string? releasePartField)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");

        await WriteDatesAsync(fixture.Path, SeedReleaseMoment, SeedPublishMoment,
            [ReleaseTag, PublishTag], overwrite: true, id3v24, FullDate);

        await WriteDatesAsync(fixture.Path, ReleaseMoment, PublishMoment,
            [ReleaseTag, PublishTag], overwrite: false, id3v24, FullDate);
        using (var file = TagLib.File.Create(fixture.Path))
        {
            Assert.Equal("1999-12-31", Read(file, extension, releaseField));
            Assert.Equal("1998-10-11", Read(file, extension, publishField));
        }

        await WriteDatesAsync(fixture.Path, ReleaseMoment, PublishMoment,
            [ReleaseTag, PublishTag], overwrite: true, id3v24, FullDate);
        using (var file = TagLib.File.Create(fixture.Path))
        {
            Assert.Equal("2020-02-03", Read(file, extension, releaseField));
            Assert.Equal("2019-01-09", Read(file, extension, publishField));
        }
    }

    [Theory]
    [MemberData(nameof(ContainerCases))]
    public async Task RepeatedRunIsIdempotent_NoDuplicateDateValues(
        string extension, bool id3v24, string releaseField, string publishField, string? releasePartField)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");

        for (var run = 0; run < 3; run++)
        {
            await WriteDatesAsync(fixture.Path, ReleaseMoment, PublishMoment,
                [ReleaseTag, PublishTag], overwrite: true, id3v24, FullDate);
        }

        using var file = TagLib.File.Create(fixture.Path);
        Assert.Equal(new[] { "2020-02-03" }, ReadAll(file, extension, releaseField));
        Assert.Equal(new[] { "2019-01-09" }, ReadAll(file, extension, publishField));
        if (releasePartField is not null)
        {
            Assert.Equal(new[] { "0302" }, ReadAll(file, extension, releasePartField));
        }
    }

    // -- helpers ------------------------------------------------------------

    private static async Task WriteDatesAsync(
        string path,
        DateTime? release,
        DateTime? publish,
        string[] tags,
        bool overwrite,
        bool id3v24,
        string dateFormat)
    {
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(
            typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        collaborators.GetType().GetProperty("Logger")!.SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
        var runner = new LocalAutoTagRunner(collaborators);
        var settings = new DeezSpoTagSettings();
        var track = new AutoTagTrack
        {
            Title = "Song",
            Artists = ["Artist"],
            Album = "Album",
            ReleaseDate = release,
            PublishDate = publish
        };
        var config = new LocalAutoTagRunner.AutoTagRunnerConfig
        {
            Tags = tags.ToList(),
            OverwriteTags = new List<string>(),
            Overwrite = overwrite,
            Id3v24 = id3v24,
            Technical = new TechnicalTagSettings { DateFormat = dateFormat },
            Separators = new LocalAutoTagRunner.AutoTagSeparators { Id3 = ";", Vorbis = ";", Mp4 = ";" },
            Platforms = new List<string> { "test" }
        };
        await runner.WriteTagsOnetaggerStyleAsync(
            new LocalAutoTagRunner.TagWriteRequest
            {
                FilePath = path,
                SourceTrack = track,
                CoreTrack = LocalAutoTagRunner.BuildCoreTrack(track, ";", false, settings),
                EffectiveTagSettings = new TagSettings(),
                Config = config,
                Settings = settings,
                PlatformId = "test",
                Separator = ";"
            },
            CancellationToken.None);
    }

    private static Dictionary<string, List<string>> SnapshotDateFields(string path, string extension)
    {
        var fields = extension == ".mp3"
            ? new[] { "TDRC", "TYER", "TDAT", "TDRL", "ORIGINALDATE" }
            : new[] { "DATE", "TDRC", "TDRL", "ORIGINALDATE", "©day" };
        using var file = TagLib.File.Create(path);
        return fields.ToDictionary(
            field => field,
            field => ReadAll(file, extension, field),
            StringComparer.Ordinal);
    }

    private static List<string> ReadAll(TagLib.File file, string extension, string rawName)
        => LocalAutoTagRunner.ReadRawTagValues(file, extension, rawName);

    private static string? Read(TagLib.File file, string extension, string rawName)
        => ReadAll(file, extension, rawName).FirstOrDefault();

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken _)
            => Task.FromResult(responder(request));
    }
}
