using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.Audiomack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A provider response that declares a mood explicitly must not leak the same
/// value into provider Style. Untyped evidence stays under the existing taxonomy
/// and preservation rules; this fixture asserts both the matcher payload and the
/// bytes written to a real audio file.
/// </summary>
public sealed class AutoTagMoodLeakageTest : IDisposable
{
    private const string DisplayTagsResponse = """
    {
      "id": 99123,
      "title": "Mood Leakage",
      "artist": "Test Artist",
      "genre": "afrobeats",
      "subgenres": ["amapiano"],
      "mood": "happy",
      "moods": ["happy"],
      "tags": [
        { "name": "happy", "type": "mood" },
        { "name": "amapiano", "type": "subgenre" },
        { "name": "afrobeats", "type": "genre" }
      ],
      "tagdisplay": "Happy,Mood Music,Sad",
      "usertags": "happy,personal-only-tag",
      "duration": 200,
      "url": "https://audiomack.com/test-artist/song/mood-leakage",
      "url_slug": "mood-leakage",
      "artist_slug": "test-artist",
      "type": "song"
    }
    """;

    private const string UserTagsResponse = """
    {
      "id": 99124,
      "title": "Mood Leakage Two",
      "artist": "Test Artist",
      "genre": "afrobeats",
      "subgenres": ["amapiano"],
      "mood": "happy",
      "moods": ["happy"],
      "tags": [
        { "name": "happy", "type": "mood" },
        { "name": "amapiano", "type": "subgenre" }
      ],
      "usertags": "happy,personal-only-tag",
      "duration": 200,
      "url": "https://audiomack.com/test-artist/song/mood-leakage-two",
      "url_slug": "mood-leakage-two",
      "artist_slug": "test-artist",
      "type": "song"
    }
    """;

    private readonly string _directory = Directory.CreateTempSubdirectory("deezspotag-mood-leak-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static AutoTagTrack MatcherTrack(string json)
    {
        var candidate = AudiomackApiClient.ParseSongResponse(json);
        Assert.NotNull(candidate);
        var track = AudiomackMatcher.ToAutoTagTrack(candidate!);
        Assert.NotNull(track);
        return track!;
    }

    private static void AssertNoExplicitMoodInStyles(AutoTagTrack track)
        => Assert.DoesNotContain(
            track.Styles,
            style => string.Equals(style, "Happy", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Matcher_ExplicitTypedMoodIsNotAlsoADisplayStyle()
    {
        var track = MatcherTrack(DisplayTagsResponse);

        Assert.Equal("Happy", track.Mood);
        Assert.Equal(new[] { "Afrobeats" }, track.Genres);
        Assert.Contains("Amapiano", track.Styles);
        // A real style whose wording resembles a mood is not a blacklisted value.
        Assert.Contains("Mood Music", track.Styles);
        Assert.Contains("Sad", track.Styles);
        AssertNoExplicitMoodInStyles(track);
    }

    [Fact]
    public void Matcher_ExplicitTypedMoodIsNotAlsoAUserStyleAndUnknownTagSurvives()
    {
        var track = MatcherTrack(UserTagsResponse);

        Assert.Equal("Happy", track.Mood);
        Assert.Contains("Amapiano", track.Styles);
        Assert.Contains("Personal-only-tag", track.Styles);
        AssertNoExplicitMoodInStyles(track);
    }

    [Fact]
    public async Task MatchAsync_FakeProviderResponseCarriesTheSameDimensionSplit()
    {
        var backend = new FakeAudiomackBackend(DisplayTagsResponse);
        var apiClient = new AudiomackApiClient(
            backend,
            new AudiomackWebCredentialsProvider(backend, NullLogger<AudiomackWebCredentialsProvider>.Instance),
            NullLogger<AudiomackApiClient>.Instance);
        var matcher = new AudiomackMatcher(apiClient, NullLogger<AudiomackMatcher>.Instance);
        var info = new AutoTagAudioInfo
        {
            Title = "Mood Leakage",
            Artist = "Test Artist",
            Artists = { "Test Artist" },
            DurationSeconds = 200
        };

        var result = await matcher.MatchAsync(
            info, new AutoTagMatchingConfig(), new AudiomackMatchConfig(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Happy", result!.Track.Mood);
        Assert.Contains("Mood Music", result.Track.Styles);
        AssertNoExplicitMoodInStyles(result.Track);
    }

    [Fact]
    public async Task PhysicalWrite_MoodGoesToMoodAndNotToProviderStyle()
    {
        var path = await WriteProviderTrack(MatcherTrack(DisplayTagsResponse));

        Assert.Equal(new[] { "Happy" }, ReadRaw(path, "MOOD"));
        Assert.Equal(new[] { "Afrobeats" }, ReadGenres(path));
        Assert.Contains("Amapiano", ReadSemanticStyles(path));
        Assert.Contains("Mood Music", ReadSemanticStyles(path));
        Assert.Contains("Sad", ReadSemanticStyles(path));
        Assert.DoesNotContain(ReadSemanticStyles(path), value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PhysicalWrite_UnselectedMoodDoesNotLeakIntoStyle()
    {
        var path = await WriteProviderTrack(
            MatcherTrack(DisplayTagsResponse), moodSelected: false, moodSetting: false);

        Assert.Empty(ReadRaw(path, "MOOD"));
        Assert.Contains("Amapiano", ReadSemanticStyles(path));
        Assert.DoesNotContain(ReadSemanticStyles(path), value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PhysicalWrite_UnselectedStyleStillWritesMood()
    {
        var path = await WriteProviderTrack(
            MatcherTrack(DisplayTagsResponse), styleSelected: false, styleSetting: false);

        Assert.Equal(new[] { "Happy" }, ReadRaw(path, "MOOD"));
        Assert.Empty(ReadRaw(path, "STYLE"));
        Assert.Equal(new[] { "Afrobeats" }, ReadGenres(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenreIntelligence_PreservationSettingNeverRecreatesTheMoodInStyle(bool preserveUnmapped)
    {
        var path = await WriteProviderTrack(MatcherTrack(DisplayTagsResponse));
        var resolution = Clean(path, new PersonalGenreSettings(PreserveUnmappedTags: preserveUnmapped));

        Assert.DoesNotContain(resolution.Styles, value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolution.Genres, value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "Happy" }, ReadRaw(path, "MOOD"));
        Assert.DoesNotContain(ReadSemanticStyles(path), value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Mood Music", ReadSemanticStyles(path));
        Assert.Equal(preserveUnmapped, resolution.Preserved.Any(item => item.Value == "Sad"));
    }

    [Fact]
    public async Task GenreIntelligence_ExplicitDecisionStillAppliesToUntypedEvidence()
    {
        var path = await WriteProviderTrack(MatcherTrack(UserTagsResponse));
        var resolution = Clean(
            path,
            new PersonalGenreSettings(PreserveUnmappedTags: false),
            [
                new PersonalGenreDecision(
                    1, "Personal-only-tag", "trap", PersonalGenreTaxonKind.Style, Origin: "rule")
            ]);

        Assert.Contains("Trap", resolution.Styles);
        Assert.DoesNotContain(resolution.Preserved, item => item.Value == "Personal-only-tag");
        AssertNoExplicitMoodInResolution(resolution);
        Assert.DoesNotContain(ReadSemanticStyles(path), value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RepeatedRun_DoesNotDuplicateOrMoveTheMood()
    {
        var path = await WriteProviderTrack(MatcherTrack(DisplayTagsResponse));
        Clean(path, new PersonalGenreSettings(PreserveUnmappedTags: true));
        var first = ReadState(path);

        await WriteProviderTrack(MatcherTrack(DisplayTagsResponse), path: path);
        var resolution = Clean(path, new PersonalGenreSettings(PreserveUnmappedTags: true));

        Assert.Equal(first, ReadState(path));
        Assert.Equal(new[] { "Happy" }, ReadRaw(path, "MOOD"));
        AssertNoExplicitMoodInResolution(resolution);
    }

    [Fact]
    public async Task Language_ThreeLetterCodeStaysLanguageThroughObservationResolutionAndWriteBack()
    {
        var path = await WriteProviderTrack(MatcherTrack(DisplayTagsResponse));
        SetRaw(path, "LANGUAGE", "eng", "Swahili");

        var snapshot = PersonalGenreService.ReadFileSnapshot(path, "STYLE", PersonalGenreCatalog.Default);
        Assert.Contains(snapshot.Observations, item =>
            item.InputField == PersonalGenreTaxonKind.Language
            && string.Equals(item.RawValue, "eng", StringComparison.Ordinal));

        var resolution = Clean(path, new PersonalGenreSettings(PreserveUnmappedTags: true));

        // The taxonomy's own Language value is still classified as Language; the
        // unknown three-letter code is preserved in Language, not reclassified.
        Assert.Equal(new[] { "Swahili" }, resolution.Languages);
        Assert.Contains(resolution.Preserved, item =>
            item.Value == "eng" && item.InputField == PersonalGenreTaxonKind.Language);
        Assert.DoesNotContain("eng", resolution.Genres);
        Assert.DoesNotContain("eng", resolution.Styles);
        Assert.Contains("eng", ReadRaw(path, "LANGUAGE"));
        Assert.Contains("Swahili", ReadRaw(path, "LANGUAGE"));
        Assert.DoesNotContain(ReadSemanticStyles(path), value => string.Equals(value, "eng", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ReadRaw(path, "MOOD"), value => string.Equals(value, "eng", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertNoExplicitMoodInResolution(PersonalGenreResolution resolution)
    {
        Assert.DoesNotContain(resolution.Styles, value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolution.Genres, value => string.Equals(value, "Happy", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolution.Preserved, item => string.Equals(item.Value, "Happy", StringComparison.OrdinalIgnoreCase));
    }

    private string CreateAudio()
    {
        var path = Path.Combine(_directory, $"track{Guid.NewGuid():N}.flac");
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[]
                 {
                     "-y", "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path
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

    private async Task<string> WriteProviderTrack(
        AutoTagTrack source,
        string? path = null,
        bool moodSelected = true,
        bool styleSelected = true,
        bool moodSetting = true,
        bool styleSetting = true)
    {
        path ??= CreateAudio();
        var settings = new DeezSpoTagSettings();
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
            Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        collaborators.GetType()
            .GetProperty(nameof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators.Logger))!
            .SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
        var runner = new LocalAutoTagRunner(collaborators);
        var tags = new List<string> { "genre", "language" };
        if (moodSelected) tags.Add("mood");
        if (styleSelected) tags.Add("style");
        var config = new LocalAutoTagRunner.AutoTagRunnerConfig
        {
            Tags = tags,
            Overwrite = true,
            Separators = new LocalAutoTagRunner.AutoTagSeparators { Id3 = ";", Vorbis = ";", Mp4 = ";" }
        };

        await runner.WriteTagsOnetaggerStyleAsync(
            new LocalAutoTagRunner.TagWriteRequest
            {
                FilePath = path,
                SourceTrack = source,
                CoreTrack = LocalAutoTagRunner.BuildCoreTrack(source, ",", false, settings),
                EffectiveTagSettings = new TagSettings
                {
                    Genre = true,
                    Style = styleSetting,
                    Mood = moodSetting,
                    Language = true
                },
                Config = config,
                Settings = settings,
                PlatformId = "audiomack",
                Separator = ";"
            },
            CancellationToken.None);
        return path;
    }

    private static PersonalGenreResolution Clean(
        string path,
        PersonalGenreSettings settings,
        IReadOnlyList<PersonalGenreDecision>? decisions = null)
    {
        var snapshot = PersonalGenreService.ReadFileSnapshot(path, "STYLE", PersonalGenreCatalog.Default);
        var resolution = PersonalGenreResolver.Resolve(
            snapshot.Observations, settings: settings, decisions: decisions);
        var plan = GenreSemanticTagIo.PlanFields(resolution, capitalizeGenres: true, canonicalStyleField: "STYLE");
        var type = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!;
        var config = JsonSerializer.Deserialize(
            "{\"Tags\":[\"genre\",\"style\",\"mood\",\"language\"],\"GenreIntelligence\":{\"Enabled\":true}}", type)!;
        var write = typeof(LocalAutoTagRunner).GetMethod("WriteGenreIntelligenceTags", BindingFlags.NonPublic | BindingFlags.Static)!;
        write.Invoke(null, [path, config, resolution, plan]);
        return resolution;
    }

    private static string ReadState(string path)
        => string.Join("|", ReadGenres(path)) + "||" + string.Join("|", ReadSemanticStyles(path))
           + "||" + string.Join("|", ReadRaw(path, "MOOD"));

    private static IReadOnlyList<string> ReadGenres(string path)
    {
        using var file = TagLib.File.Create(path);
        return GenreSemanticTagIo.ReadSnapshot(file, ".flac", "STYLE")
            .Observations.Where(item => item.InputField == PersonalGenreTaxonKind.Genre)
            .Select(item => item.RawValue)
            .ToList();
    }

    private static IReadOnlyList<string> ReadSemanticStyles(string path)
    {
        using var file = TagLib.File.Create(path);
        return GenreSemanticTagIo.ReadSnapshot(file, ".flac", "STYLE")
            .Observations.Where(item => item.InputField == PersonalGenreTaxonKind.Style)
            .Select(item => item.RawValue)
            .ToList();
    }

    private static List<string> ReadRaw(string path, string name)
    {
        using var file = TagLib.File.Create(path);
        var read = typeof(LocalAutoTagRunner).GetMethod("ReadRawTagValues", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (List<string>)read.Invoke(null, [file, Path.GetExtension(path), name])!;
    }

    private static void SetRaw(string path, string name, params string[] values)
    {
        using var file = TagLib.File.Create(path);
        var vorbis = (TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true);
        vorbis.SetField(name, values);
        file.Save();
    }

    private sealed class FakeAudiomackBackend : IHttpClientFactory
    {
        private const string DiscoveryHtml = """
        <html><body><script>window.env={API_PUBLIC_API_URL:"https://api.audiomack.test/v1/",API_CONSUMER_KEY:"fixture-key",API_CONSUMER_SECRET:"fixture-secret"};</script></body></html>
        """;

        private readonly string _json;

        public FakeAudiomackBackend(string json) => _json = json;

        public HttpClient CreateClient(string name) => new(new RoutingHandler(this));

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath.Trim('/');
            if (uri.Host.Equals("audiomack.com", StringComparison.OrdinalIgnoreCase)
                && path.Equals("search", StringComparison.OrdinalIgnoreCase))
            {
                return Text(DiscoveryHtml, "text/html");
            }

            if (uri.Host.Equals("api.audiomack.com", StringComparison.OrdinalIgnoreCase))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 2 && segments[1].Equals("search", StringComparison.OrdinalIgnoreCase))
                {
                    return Text("{\"results\":[" + _json + "]}", "application/json");
                }

                if (segments.Length >= 5 && segments[1].Equals("music", StringComparison.OrdinalIgnoreCase))
                {
                    return Text(_json, "application/json");
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Text(string body, string mediaType)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

        private sealed class RoutingHandler : HttpMessageHandler
        {
            private readonly FakeAudiomackBackend _owner;

            public RoutingHandler(FakeAudiomackBackend owner) => _owner = owner;

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(_owner.Respond(request));
            }
        }
    }
}
