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

    private static readonly string[] ObservedMoodLabels = ["Happy", "Sad", "Love", "Chill"];

    private static void AssertNoExplicitMoodInStyles(AutoTagTrack track)
        => Assert.DoesNotContain(
            track.Styles,
            style => ObservedMoodLabels.Any(label => string.Equals(style, label, StringComparison.OrdinalIgnoreCase)));

    private static void AssertNoMoodInRawStyles(string path)
        => Assert.DoesNotContain(
            ReadSemanticStyles(path),
            style => ObservedMoodLabels.Any(label => string.Equals(style, label, StringComparison.OrdinalIgnoreCase)));

    private static AudiomackSongCandidate CandidateWith(
        string? genre = null,
        string[]? tagDisplay = null,
        string[]? userTags = null,
        string[]? subgenres = null,
        string? mood = null,
        string[]? moods = null,
        (string Name, string? Type)[]? typedTags = null)
        => new AudiomackSongCandidate(
            Id: "1", Title: "Mood Mapping", Artist: "Test Artist", Album: null,
            Genre: genre, Mood: mood, Isrc: null, Label: null, DurationSeconds: 200,
            ArtworkUrl: null, ReleasedDate: null, Url: null, UrlSlug: null,
            ArtistSlug: null, UploaderName: null, AlbumId: null)
        {
            TagDisplay = tagDisplay ?? Array.Empty<string>(),
            UserTags = userTags ?? Array.Empty<string>(),
            Subgenres = subgenres ?? Array.Empty<string>(),
            Moods = moods ?? Array.Empty<string>(),
            TypedTags = typedTags
        };

    [Fact]
    public void Matcher_ExplicitTypedMoodIsNotAlsoADisplayStyle()
    {
        var track = MatcherTrack(DisplayTagsResponse);

        Assert.Equal("Happy, Sad", track.Mood);
        Assert.Equal(new[] { "Afrobeats" }, track.Genres);
        Assert.Contains("Amapiano", track.Styles);
        // A real style whose wording resembles a mood is not a blacklisted value.
        Assert.Contains("Mood Music", track.Styles);
        Assert.Contains("Sad", track.Mood);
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
        Assert.Equal("Happy, Sad", result!.Track.Mood);
        Assert.Contains("Mood Music", result.Track.Styles);
        AssertNoExplicitMoodInStyles(result.Track);
    }

    [Fact]
    public async Task PhysicalWrite_MoodGoesToMoodAndNotToProviderStyle()
    {
        var path = await WriteProviderTrack(MatcherTrack(DisplayTagsResponse));

        Assert.Equal(new[] { "Happy, Sad" }, ReadRaw(path, "MOOD"));
        Assert.Equal(new[] { "Afrobeats" }, ReadGenres(path));
        Assert.Contains("Amapiano", ReadSemanticStyles(path));
        Assert.Contains("Mood Music", ReadSemanticStyles(path));
        AssertNoMoodInRawStyles(path);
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

        Assert.Equal(new[] { "Happy, Sad" }, ReadRaw(path, "MOOD"));
        Assert.Empty(ReadRaw(path, "STYLE"));
        Assert.Equal(new[] { "Afrobeats" }, ReadGenres(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenreIntelligence_PreservationSettingNeverRecreatesTheMoodInStyle(bool preserveUnmapped)
    {
        var path = await WriteProviderTrack(MatcherTrack(DisplayTagsResponse));
        // Seed the unknown Style value independently: mood terms must not be used
        // as the preservation fixture now that they belong to MOOD.
        AddRaw(path, "STYLE", "Personal-only-tag");
        var resolution = Clean(path, new PersonalGenreSettings(PreserveUnmappedTags: preserveUnmapped));

        AssertNoExplicitMoodInResolution(resolution);
        Assert.Equal(new[] { "Happy, Sad" }, ReadRaw(path, "MOOD"));
        AssertNoMoodInRawStyles(path);
        Assert.Contains("Mood Music", ReadSemanticStyles(path));
        Assert.Equal(preserveUnmapped, resolution.Preserved.Any(item => item.Value == "Personal-only-tag"));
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
        Assert.Equal(new[] { "Happy, Sad" }, ReadRaw(path, "MOOD"));
        AssertNoExplicitMoodInResolution(resolution);

        // Explicit singular/plural/typed union must be equally stable, with no
        // cross-field drift on a second run.
        var explicitSource = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            mood: "happy",
            moods: new[] { "party" },
            typedTags: new (string Name, string? Type)[] { ("stargazing", "mood") }))!;
        var explicitPath = await WriteProviderTrack(explicitSource);
        await WriteProviderTrack(explicitSource, path: explicitPath);

        Assert.Equal(new[] { "Happy, Party, Stargazing" }, ReadRaw(explicitPath, "MOOD"));
        AssertNoMoodInRawStyles(explicitPath);
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task AudiomackMappedMoods_WriteToDedicatedFields(string extension)
    {
        var track = MatcherTrack(DisplayTagsResponse);
        var path = await WriteProviderTrack(track, path: CreateAudio(extension));

        // Each format's dedicated mood field carries the mapped value. The same
        // values must not reappear in STYLE or in promoted GENRE.
        Assert.Equal(new[] { "Happy, Sad" }, ReadMood(path));
        AssertNoMoodInRawStyles(path);
        Assert.DoesNotContain(ReadRaw(path, "STYLE"), value => ObservedMoodLabels.Any(
            label => string.Equals(value, label, StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("Amapiano", ReadSemanticStyles(path));
        Assert.Contains("Mood Music", ReadSemanticStyles(path));
        Assert.Equal(new[] { "Afrobeats" }, ReadGenres(path));
    }

    [Fact]
    public async Task MoodOverwrite_SettingsHonourExistingValues()
    {
        var source = MatcherTrack(DisplayTagsResponse);
        var path = await WriteProviderTrack(source);
        SetRaw(path, "MOOD", "Original Mood");

        await WriteProviderTrack(source, path: path, overwrite: false);
        Assert.Equal(new[] { "Original Mood" }, ReadMood(path));

        await WriteProviderTrack(source, path: path, overwrite: true);
        Assert.Equal(new[] { "Happy, Sad" }, ReadMood(path));
        AssertNoMoodInRawStyles(path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reporting_MoodStatusReflectsActualWriteAndDisabledSetting(bool moodEnabled)
    {
        var path = CreateAudio();
        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Title = "Mood Leakage";
            file.Tag.Performers = ["Test Artist"];
            file.Save();
        }

        var type = typeof(LocalAutoTagRunner);
        var plan = Activator.CreateInstance(type.GetNestedType("AutoTagRunPlan", BindingFlags.NonPublic)!)!;
        var context = Activator.CreateInstance(type.GetNestedType("AutoTagFileRunContext", BindingFlags.NonPublic)!)!;
        void Set(object target, string key, object value) => target.GetType().GetProperty(key)!.SetValue(target, value);

        Set(plan, "Config", new LocalAutoTagRunner.AutoTagRunnerConfig
        {
            Platforms = ["audiomack"],
            Tags = moodEnabled ? ["genre", "style", "mood"] : ["genre", "style"],
            SaveArtwork = false,
            SaveArtworkArtist = false,
            MaterializeToTemplatePath = false,
            Overwrite = true
        });
        Set(plan, "JobId", "mood-status-test");
        Set(plan, "ConfigPath", Path.Combine(_directory, "config.json"));
        Set(plan, "TargetPath", _directory);
        Set(plan, "MatchingConfig", new AutoTagMatchingConfig());
        Set(plan, "Settings", new DeezSpoTagSettings());
        Set(plan, "TagSettings", new TagSettings { Genre = true, Style = true, Mood = moodEnabled });
        Set(plan, "Files", new List<string> { path });
        Set(plan, "EffectivePlatforms", new List<string> { "audiomack" });
        Set(plan, "PlatformSupportedTags", new Dictionary<string, HashSet<SupportedTag>>
        {
            ["audiomack"] = [SupportedTag.Genre, SupportedTag.Style, SupportedTag.Mood]
        });
        Set(plan, "ShazamCache", new Dictionary<string, ShazamRecognitionInfo?>());
        Set(plan, "EnableShazamFallback", false);
        Set(plan, "ForceShazamMatch", false);
        Set(plan, "ShazamConflictResolution", false);
        ((HashSet<int>)plan.GetType().GetProperty("PreparedExternalFiles")!.GetValue(plan)!).Add(0);
        var matches = (Dictionary<(int, string), AutoTagMatchResult?>)plan.GetType()
            .GetProperty("ExternalMatchResults")!.GetValue(plan)!;
        matches[(0, "audiomack")] = new AutoTagMatchResult
        {
            Accuracy = 1,
            Track = MatcherTrack(DisplayTagsResponse),
            MatchStrategy = "text"
        };

        var statuses = new List<TaggingStatusWrap>();
        Set(context, "Plan", plan);
        Set(context, "File", path);
        Set(context, "FileIndex", 0);
        Set(context, "Platform", "audiomack");
        Set(context, "PlatformIndex", 0);
        Set(context, "Token", CancellationToken.None);
        Set(context, "StatusCallback", (Action<TaggingStatusWrap>)statuses.Add);
        Set(context, "LogCallback", (Action<string>)(_ => { }));

        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
            Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        collaborators.GetType()
            .GetProperty(nameof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators.Logger))!
            .SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
        var runner = new LocalAutoTagRunner(collaborators);
        var method = type.GetMethod("ProcessPlatformFileAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(runner, [context])!;

        var wrap = Assert.Single(statuses, status => status.Status is { Status: "tagged" });
        var status = wrap.Status!;
        if (moodEnabled)
        {
            Assert.Contains("mood", status.RequestedTags);
            Assert.Contains("mood", status.ReturnedTags);
            Assert.Contains("mood", status.WrittenTags);
            Assert.DoesNotContain("mood", status.MissingTags);
            Assert.Equal(new[] { "Happy, Sad" }, ReadMood(path));
        }
        else
        {
            // Mood was supplied by the provider but disabled by the user: it is
            // neither requested nor reported as a missing/returned/written tag,
            // and no MOOD value reaches the file.
            Assert.DoesNotContain("mood", status.RequestedTags);
            Assert.DoesNotContain("mood", status.ReturnedTags);
            Assert.DoesNotContain("mood", status.WrittenTags);
            Assert.DoesNotContain("mood", status.MissingTags);
            Assert.Empty(ReadMood(path));
        }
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

    [Fact]
    public void UntypedObservedMoods_AreMappedToMoodInsteadOfStyle()
    {
        var display = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            tagDisplay: new[] { "Afropop", "Highlife", "Love", "Happy" }))!;
        Assert.Equal("Love, Happy", display.Mood);
        Assert.Equal(new[] { "Afropop", "Highlife" }, display.Styles);
        Assert.Equal(new[] { "Afrobeats" }, display.Genres);

        var mixedCase = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            tagDisplay: new[] { "afropop", "highlife", "love", "happy", "Love" }))!;
        Assert.Equal("Love, Happy", mixedCase.Mood);
        Assert.Equal(new[] { "Afropop", "Highlife" }, mixedCase.Styles);

        var user = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            userTags: new[] { "Afro-Soul", "Afrobeats", "Love", "Chill" }))!;
        Assert.Equal("Love, Chill", user.Mood);
        Assert.Equal(new[] { "Afro-Soul", "Afrobeats" }, user.Styles);

        var duplicateEvidence = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            mood: "love",
            tagDisplay: new[] { "Afropop", "LOVE", "Happy" }))!;
        Assert.Equal("Love, Happy", duplicateEvidence.Mood);
        Assert.Equal(new[] { "Afropop" }, duplicateEvidence.Styles);
    }

    [Fact]
    public void ExplicitMoodSources_AreUnionedWithoutStyleLeakage()
    {
        var track = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            mood: "happy",
            moods: new[] { "happy", "party", "stargazing" },
            subgenres: new[] { "amapiano", "happy" },
            typedTags: new (string Name, string? Type)[]
            {
                ("amapiano", "subgenre"),
                ("happy", "subgenre"),
                ("chill", "mood"),
                ("stargazing", "mood")
            }))!;

        // Singular, plural and typed moods form one deduplicated union, including
        // a label this taxonomy has never seen. The same exact label declared as a
        // subgenre does not survive as a second musical Style.
        Assert.Equal("Happy, Party, Stargazing, Chill", track.Mood);
        Assert.Equal(new[] { "Amapiano" }, track.Styles);
        Assert.Equal(new[] { "Afrobeats" }, track.Genres);
    }

    [Fact]
    public void TypedMusicalLabelsAndMoodLikeNames_ArePreserved()
    {
        var typedHappy = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            typedTags: new (string Name, string? Type)[] { ("happy", "subgenre") }))!;
        Assert.Equal(new[] { "Happy" }, typedHappy.Styles);
        Assert.Null(typedHappy.Mood);

        var moodLikeNames = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "afrobeats",
            tagDisplay: new[]
            {
                "Happy Hardcore", "Mood Music", "Darkwave", "Love Songs", "personal-only-tag"
            }))!;
        Assert.Equal(
            new[] { "Happy Hardcore", "Mood Music", "Darkwave", "Love Songs", "Personal-only-tag" },
            moodLikeNames.Styles);
        Assert.Null(moodLikeNames.Mood);

        var promoted = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            tagDisplay: new[] { "Love", "Happy", "Amapiano" }))!;
        Assert.Equal("Love, Happy", promoted.Mood);
        Assert.Equal(new[] { "Amapiano" }, promoted.Styles);
        Assert.Equal(new[] { "Amapiano" }, promoted.Genres);

        var nonMusic = AudiomackMatcher.ToAutoTagTrack(CandidateWith(
            genre: "audiobook",
            tagDisplay: new[] { "Love", "Happy" }))!;
        Assert.Equal("Love, Happy", nonMusic.Mood);
        Assert.Empty(nonMusic.Styles);
        Assert.Empty(nonMusic.Genres);
    }

    private static void AssertNoExplicitMoodInResolution(PersonalGenreResolution resolution)
    {
        Assert.DoesNotContain(resolution.Styles, value => ObservedMoodLabels.Any(label => string.Equals(value, label, StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(resolution.Genres, value => ObservedMoodLabels.Any(label => string.Equals(value, label, StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(resolution.Preserved, item => ObservedMoodLabels.Any(label => string.Equals(item.Value, label, StringComparison.OrdinalIgnoreCase)));
    }

    private string CreateAudio(string extension = ".flac")
    {
        var path = Path.Combine(_directory, $"track{Guid.NewGuid():N}{extension}");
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
        bool styleSetting = true,
        bool overwrite = true)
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
            Overwrite = overwrite,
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
        return GenreSemanticTagIo.ReadSnapshot(file, Path.GetExtension(path), "STYLE")
            .Observations.Where(item => item.InputField == PersonalGenreTaxonKind.Genre)
            .Select(item => item.RawValue)
            .ToList();
    }

    private static IReadOnlyList<string> ReadSemanticStyles(string path)
    {
        using var file = TagLib.File.Create(path);
        return GenreSemanticTagIo.ReadSnapshot(file, Path.GetExtension(path), "STYLE")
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

    private static List<string> ReadMood(string path)
        => ReadRaw(
            path,
            Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? "TMOO" : "MOOD");

    private static void SetRaw(string path, string name, params string[] values)
    {
        using var file = TagLib.File.Create(path);
        var vorbis = (TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true);
        vorbis.SetField(name, values);
        file.Save();
    }

    private static void AddRaw(string path, string name, params string[] values)
    {
        using var file = TagLib.File.Create(path);
        var vorbis = (TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true);
        var existing = vorbis.GetField(name) ?? Array.Empty<string>();
        vorbis.SetField(name, existing.Concat(values).ToArray());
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
