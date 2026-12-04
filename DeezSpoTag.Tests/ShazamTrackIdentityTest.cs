using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services.AutoTag;
using TagLib;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Shazam's track id is the recording id AutoTag stores. Selecting either Track ID or
/// Recording ID writes SHAZAM_TRACK_ID. An id-first match keeps that Shazam id and does
/// not adopt the Deezer or Spotify id it used to find the metadata.
/// </summary>
public sealed class ShazamTrackIdentityTest
{
    private const string ShazamTrackId = "shazam-track-id";
    private const string ShazamUrl = "https://www.shazam.com/track/shazam-track-id";
    private const string SpotifyTrackId = "0VjIjW4GlUZAMYd2vXMi3b";

    [Fact]
    public void PhysicalAcDcArtistSurvivesTheRealAudioInfoReader()
    {
        var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), "shazam-acdc-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var path = System.IO.Path.Join(root, "Back In Black.wav");
            DeliveredAudioQualityGuardTest.WriteWave(path, 16);
            using (var audio = TagLib.File.Create(path))
            {
                audio.Tag.Title = "Back In Black";
                audio.Tag.Performers = ["AC/DC"];
                audio.Tag.Album = "Back In Black";
                audio.Save();
            }
            var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LocalAutoTagRunner));
            typeof(LocalAutoTagRunner).GetField("_logger", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(runner,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalAutoTagRunner>.Instance);
            var info = (AutoTagAudioInfo)typeof(LocalAutoTagRunner).GetMethod("BuildAudioInfo", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(runner, new object?[] { path, root, false, null, null })!;
            Assert.Equal("AC/DC", info.Artist);
            Assert.Equal(new[] { "AC/DC" }, info.Artists);
            using var unchanged = TagLib.File.Create(path);
            Assert.Equal(new[] { "AC/DC" }, unchanged.Tag.Performers);
        }
        finally { System.IO.Directory.Delete(root, true); }
    }

    [Fact]
    public void DifferentIsrcRejectsCandidateWithoutAuthorizingSourceReview()
    {
        var source = new AutoTagAudioInfo
        {
            Title = "Aye [Explicit]", Artist = "Lil Uzi Vert",
            Artists = ["Lil Uzi Vert", "Travis Scott"], Isrc = "USAT22306849", DurationSeconds = 207
        };
        var candidate = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            Title = "Aye (feat. Travis Scott)", Artist = "Lil Uzi Vert",
            Artists = ["Lil Uzi Vert", "Travis Scott"], Isrc = "USAT22306850", DurationMs = 207000
        };

        var assessment = Assess(source, candidate);
        Assert.False((bool)assessment.GetType().GetProperty("CandidateCompatible")!.GetValue(assessment)!);
        Assert.False((bool)assessment.GetType().GetProperty("MaterialSongConflict")!.GetValue(assessment)!);
        Assert.Contains("ISRC", (string)assessment.GetType().GetProperty("Reason")!.GetValue(assessment)!,
            StringComparison.Ordinal);
        Assert.False((bool)Invoke("HasSubstantiveShazamConflict", [source, candidate,
            new LocalAutoTagRunner.AutoTagRunnerConfig()])!);
    }

    [Fact]
    public void AlternateVersionOrDurationRejectsCandidateWithoutAuthorizingSourceReview()
    {
        var source = new AutoTagAudioInfo
        {
            Title = "Mama Said Knock You Out", Artist = "LL COOL J", Artists = ["LL COOL J"],
            Album = "Austin City Limits - Live", Isrc = "FR5R00907805", DurationSeconds = 190
        };
        var sameWorkDifferentIsrc = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            TrackId = "6021058", Title = "Mama Said Knock You Out", Artist = "LL COOL J",
            Artists = ["LL COOL J"], Isrc = "USDJ29000008"
        };
        var alternateVersion = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            Title = "Mama Said Knock You Out (Live)", Artist = "LL COOL J",
            Artists = ["LL COOL J"], Isrc = source.Isrc
        };
        var longDuration = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            Title = "Mama Said Knock You Out", Artist = "LL COOL J",
            Artists = ["LL COOL J"], Isrc = source.Isrc, DurationMs = 400000
        };

        foreach (var candidate in new[] { sameWorkDifferentIsrc, alternateVersion, longDuration })
        {
            var assessment = Assess(source, candidate);
            Assert.False((bool)assessment.GetType().GetProperty("CandidateCompatible")!.GetValue(assessment)!);
            Assert.False((bool)assessment.GetType().GetProperty("MaterialSongConflict")!.GetValue(assessment)!);
            Assert.False((bool)Invoke("HasSubstantiveShazamConflict", [source, candidate,
                new LocalAutoTagRunner.AutoTagRunnerConfig()])!);
        }
        Assert.Equal("Austin City Limits - Live", source.Album);
        Assert.Equal("FR5R00907805", source.Isrc);
    }

    [Fact]
    public async Task AyeFeaturedCreditPassesNativeAndVerifiedGuards()
    {
        var source = new AutoTagAudioInfo
        {
            Title = "Aye [Explicit]", Artist = "Lil Uzi Vert",
            Artists = ["Lil Uzi Vert", "Travis Scott"], Isrc = "USAT22306849", DurationSeconds = 207
        };
        var recognized = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            TrackId = "aye", Title = "Aye (feat. Travis Scott)", Artist = "Lil Uzi Vert",
            Artists = ["Lil Uzi Vert", "Travis Scott"], Isrc = source.Isrc, DurationMs = 207000
        };
        var cache = new Dictionary<string, DeezSpoTag.Web.Services.ShazamRecognitionInfo?> { ["aye.flac"] = recognized };
        var matching = new AutoTagMatchingConfig { Strictness = 0.7 };

        var match = await CreateMatcher().MatchAsync("aye.flac", source, matching,
            new ShazamMatchConfig(), cache, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Null(Invoke("EvaluateVerifiedRecordingMismatchGuard", [source, match, matching, false]));
        Assert.Null(Invoke("EvaluateVerifiedRecordingMismatchGuard", [source, match, matching, true]));
    }

    [Theory]
    [InlineData("different-isrc")]
    [InlineData("studio-to-live")]
    public async Task OrdinaryMatchingRejectsIncompatibleCandidates(string scenario)
    {
        var source = new AutoTagAudioInfo
        {
            Title = "Mama Said Knock You Out", Artist = "LL COOL J", Artists = ["LL COOL J"],
            Album = "Austin City Limits - Live", Isrc = "FR5R00907805", DurationSeconds = 190
        };
        var candidate = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            TrackId = "6021058",
            Title = scenario == "studio-to-live" ? "Mama Said Knock You Out (Live)" : source.Title,
            Artist = "LL COOL J", Artists = ["LL COOL J"],
            Isrc = scenario == "different-isrc" ? "USDJ29000008" : source.Isrc, DurationMs = 190000
        };
        var assessment = Assess(source, candidate);
        Assert.False((bool)assessment.GetType().GetProperty("CandidateCompatible")!.GetValue(assessment)!);

        var cache = new Dictionary<string, DeezSpoTag.Web.Services.ShazamRecognitionInfo?>
        {
            ["candidate.flac"] = candidate
        };
        var match = await CreateMatcher().MatchAsync("candidate.flac", source,
            new AutoTagMatchingConfig { Strictness = 0.7 }, new ShazamMatchConfig(),
            cache, CancellationToken.None);
        Assert.Null(match);
    }

    [Fact]
    public async Task EquivalentCreditFormattingDoesNotFailTheLaterSimilarityCheck()
    {
        var source = new AutoTagAudioInfo
        {
            Title = "I'm Coming Out - Maurice's Club Mix", Artist = "Diana Ross",
            Artists = ["Diana Ross"], Isrc = "USAAA2600002", DurationSeconds = 240
        };
        var recognized = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            Title = "I'm Coming Out (Maurice's Club Mix)", Artist = "Diana Ross",
            Artists = ["Diana Ross"], Isrc = source.Isrc, DurationMs = 240000
        };
        var cache = new Dictionary<string, DeezSpoTag.Web.Services.ShazamRecognitionInfo?> { ["coming.flac"] = recognized };
        var matching = new AutoTagMatchingConfig { Strictness = 0.7 };

        var match = await CreateMatcher().MatchAsync("coming.flac", source, matching,
            new ShazamMatchConfig(), cache, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Null(Invoke("EvaluateVerifiedRecordingMismatchGuard", [source, match, matching, true]));
    }

    [Fact]
    public void MaterialSongConflictRequiresIncompatibleCoreTitle()
    {
        var source = new AutoTagAudioInfo
        {
            Title = "My Way", Artist = "Harmonize", Artists = ["Harmonize"],
            Isrc = "ZA41S2224787", DurationSeconds = 228
        };
        var unrelated = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            Title = "Best of Harmonize Made of Us Mix 2023", Artist = "Dj majisu",
            Artists = ["Dj majisu"], Isrc = "USAAA2600001"
        };
        var sameWorkDifferentWording = new DeezSpoTag.Web.Services.ShazamRecognitionInfo
        {
            Title = "My Way (Live at Wembley)", Artist = "Harmonize",
            Artists = ["Harmonize"], Isrc = source.Isrc
        };

        var conflict = Assess(source, unrelated);
        Assert.True((bool)conflict.GetType().GetProperty("MaterialSongConflict")!.GetValue(conflict)!);
        Assert.False((bool)conflict.GetType().GetProperty("CandidateCompatible")!.GetValue(conflict)!);
        Assert.True((bool)Invoke("HasSubstantiveShazamConflict", [source, unrelated,
            new LocalAutoTagRunner.AutoTagRunnerConfig()])!);

        var benign = Assess(source, sameWorkDifferentWording);
        Assert.False((bool)benign.GetType().GetProperty("MaterialSongConflict")!.GetValue(benign)!);
        Assert.False((bool)benign.GetType().GetProperty("CandidateCompatible")!.GetValue(benign)!);
        Assert.False((bool)Invoke("HasSubstantiveShazamConflict", [source, sameWorkDifferentWording,
            new LocalAutoTagRunner.AutoTagRunnerConfig()])!);
    }

    [Fact]
    public void SharedGuestDoesNotProveThePrimaryArtistIdentity()
    {
        var source = new AutoTagAudioInfo { Title = "Song", Artist = "Original Lead",
            Artists = ["Original Lead", "Shared Guest"], Isrc = "USAAA2600001" };
        var recognized = new DeezSpoTag.Web.Services.ShazamRecognitionInfo {
            Title = "Song", Artist = "Different Lead", Artists = ["Different Lead", "Shared Guest"], Isrc = source.Isrc };
        Assert.False((bool)Invoke("IsCompatibleShazamRecording", [source, recognized,
            new LocalAutoTagRunner.AutoTagRunnerConfig()])!);
    }

    [Theory]
    [InlineData("Watch Out", "2 Chainz", "Watch Out (Bonus Track)", "2 Chainz", true)]
    [InlineData("Party No Dey Stop (with Zinoleesky)", "Adekunle Gold", "Party No Dey Stop", "Adekunle Gold & Zinoleesky", true)]
    [InlineData("MENU", "Bayanni", "MENU", "Bayanni & Rybeena", true)]
    [InlineData("Bezerk [Explicit]", "Big Sean", "Bezerk (feat. A$AP Ferg)", "Big Sean & Hit Boy", true)]
    [InlineData("Back In Black", "AC/DC", "Back In Black", "AC/DC", true)]
    [InlineData("I'm Coming Out - Maurice's Club Mix", "Diana Ross", "I'm Coming Out (Maurice's Club Mix)", "Diana Ross", true)]
    [InlineData("My Way", "Harmonize", "Best of Harmonize Made of Us Mix 2023", "Dj majisu", false)]
    [InlineData("UNAVAILABLE", "Davido", "UNAVAILABLE (feat. Musa Keys) [Latto Remix]", "Davido", false)]
    [InlineData("Gonna Fly Now", "Bill Conti", "Gonna Fly Now", "Quintessenza Brass", false)]
    public void NasRecordingComparisonsUseIdentityRatherThanFullCreditStrings(
        string title, string artist, string candidateTitle, string candidateArtist, bool expected)
    {
        var source = new AutoTagAudioInfo { Title = title, Artist = artist,
            Artists = DeezSpoTag.Core.Utils.ArtistNameNormalizer.ExpandArtistNames([artist]), Isrc = "USAAA2600001" };
        var candidate = new DeezSpoTag.Web.Services.ShazamRecognitionInfo {
            Title = candidateTitle, Artist = candidateArtist, Isrc = source.Isrc };
        var config = new LocalAutoTagRunner.AutoTagRunnerConfig {
            Strictness = 0.7, Custom = System.Text.Json.Nodes.JsonNode.Parse(
                "{\"shazam\":{\"min_title_similarity\":72,\"min_artist_similarity\":100,\"max_duration_delta_seconds\":5}}")!.AsObject() };
        Assert.Equal(expected, (bool)Invoke("IsCompatibleShazamRecording", [source, candidate, config])!);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("title", false)]
    [InlineData("artist", false)]
    [InlineData("isrc", false)]
    [InlineData("duration", false)]
    public void ForcedFingerprintHonorsRecordingIdentityAndShazamQualityGuards(string conflict, bool expected)
    {
        var source = new AutoTagAudioInfo { Title = "My Way", Artist = "Harmonize", Artists = ["Harmonize"],
            Isrc = "ZA41S2224787", DurationSeconds = 228 };
        var recognized = new DeezSpoTag.Web.Services.ShazamRecognitionInfo {
            Title = conflict == "title" ? "My Way (Live)" : "My Way",
            Artist = conflict == "artist" ? "Dj majisu" : "Harmonize",
            Isrc = conflict == "isrc" ? "USAAA2600001" : "ZA41S2224787",
            DurationMs = conflict == "duration" ? 600000 : 228000 };
        Assert.Equal(expected, (bool)Invoke("IsCompatibleShazamRecording", [source, recognized,
            new LocalAutoTagRunner.AutoTagRunnerConfig()])!);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("artist")]
    [InlineData("isrc")]
    [InlineData("duration")]
    public void FreshFingerprintCannotAttachItsIdentityToAConflictingResolverRecording(string conflict)
    {
        var match = new AutoTagMatchResult { Track = new AutoTagTrack {
            Title = "Song", Artists = ["Artist"], Isrc = "GBBKS1000335", Duration = TimeSpan.FromSeconds(228) } };
        match.Track.Other["SHAZAM_MATCH_PROVIDER"] = ["DEEZER"];
        var recognized = new DeezSpoTag.Web.Services.ShazamRecognitionInfo {
            TrackId = "53080365", Url = "https://www.shazam.com/track/53080365",
            Title = conflict == "title" ? "Another Song" : "Song",
            Artist = conflict == "artist" ? "Another Artist" : "Artist",
            Isrc = conflict == "isrc" ? "USUG11904206" : "GBBKS1000335",
            DurationMs = conflict == "duration" ? 260000 : 228000 };
        Invoke("RestoreRecognizedShazamIdentity", [match, recognized]);
        Assert.Null(match.Track.TrackId);
        Assert.DoesNotContain("SHAZAM_TRACK_ID", match.Track.Other.Keys);
        Assert.Null(Capture(match).TrackId);
    }

    [Fact]
    public void IdFirstMatch_KeepsTheShazamTrackIdAndDropsTheResolverIdentity()
    {
        var match = new AutoTagMatchResult
        {
            Track = new AutoTagTrack
            {
                TrackId = SpotifyTrackId,
                ReleaseId = "spotify-album",
                ArtistId = "spotify-artist",
                AlbumArtistId = "spotify-album-artist",
                Url = "https://open.spotify.com/track/" + SpotifyTrackId,
                Other = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SPOTIFY_TRACK_ID"] = [SpotifyTrackId]
                }
            }
        };
        var source = new AutoTagAudioInfo
        {
            Tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["SHAZAM_TRACK_ID"] = [ShazamTrackId],
                ["SHAZAM_URL"] = [ShazamUrl]
            }
        };

        var prepared = (AutoTagMatchResult)Invoke(
            "PrepareShazamIdFirstMatch",
            [match, "spotify", source])!;
        var payload = Capture(prepared);

        Assert.True(payload.IsNativeProviderResult);
        Assert.Equal("shazam", payload.ProviderId);
        Assert.Equal(ShazamTrackId, payload.TrackId);
        Assert.Equal(ShazamUrl, payload.Url);
        Assert.Null(payload.ReleaseId);
        Assert.Null(payload.ArtistId);
        Assert.Null(payload.AlbumId);
        Assert.Null(payload.AlbumArtistId);
    }

    [Fact]
    public void ForeignResolverId_IsNotStoredAsTheShazamTrackId()
    {
        var match = new AutoTagMatchResult
        {
            Track = new AutoTagTrack
            {
                TrackId = SpotifyTrackId,
                ArtistId = "spotify-artist",
                Url = "https://open.spotify.com/track/" + SpotifyTrackId,
                Other = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SHAZAM_MATCH_PROVIDER"] = ["SPOTIFY"],
                    ["SHAZAM_TRACK_ID"] = ["different-shazam-id"]
                }
            }
        };

        var payload = Capture(match);

        Assert.False(payload.IsNativeProviderResult);
        Assert.Null(payload.TrackId);
        Assert.Null(payload.Url);
        Assert.Null(payload.ArtistId);
    }

    [Fact]
    public void RecordingIdSelection_EnablesOnlyTheProviderTrackIdField()
    {
        var recordingOnly = EnabledFields("recordingId");
        var trackOnly = EnabledFields("trackId");
        var both = EnabledFields("recordingId", "albumId");
        var neither = EnabledFields("title");

        Assert.Equal(new[] { ProviderIdentityField.TrackId }, recordingOnly.OrderBy(field => field).ToArray());
        Assert.Equal(new[] { ProviderIdentityField.TrackId }, trackOnly.OrderBy(field => field).ToArray());
        Assert.Equal(
            new[] { ProviderIdentityField.TrackId, ProviderIdentityField.AlbumId },
            both.OrderBy(field => field).ToArray());
        Assert.Empty(neither);
    }

    [Fact]
    public void ReturnedTags_ShowRecordingIdWhenTheProviderTrackIdIsPresent()
    {
        var payload = new ProviderIdentityPayload(
            "shazam",
            ShazamTrackId,
            null,
            null,
            null,
            null,
            ShazamUrl,
            true);
        var track = new AutoTagTrack { TrackId = ShazamTrackId, RecordingId = ShazamTrackId, Url = ShazamUrl };

        var shown = ReturnedTags(track, payload, SupportedTag.RecordingId);
        var hidden = ReturnedTags(track, payload, SupportedTag.Title);

        Assert.Contains(SupportedTag.RecordingId, shown);
        Assert.DoesNotContain(SupportedTag.RecordingId, hidden);
    }

    [Fact]
    public async Task RecordingIdSelection_WritesTheShazamTrackIdAndLeavesGenericRecordingIdAlone()
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".flac");
        Assert.True(fixture.Available);

        var config = Config(overwrite: true, "recordingId");
        var result = await Write(
            fixture.Path,
            new ProviderIdentityPayload("shazam", ShazamTrackId, "album", "release", "artist", "album-artist", ShazamUrl, true),
            config,
            EnabledFields(config));

        Assert.Empty(Failures(result));
        Assert.Contains(SupportedTag.TrackId, Attempted(result));
        Assert.Contains(SupportedTag.RecordingId, Attempted(result));
        Assert.Equal(ShazamTrackId, LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "SHAZAM_TRACK_ID"));
        Assert.Null(LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "SHAZAM_ALBUM_ID"));
        Assert.Null(LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "RECORDINGID"));
        Assert.True(HasTag(fixture.Path, SupportedTag.RecordingId, "shazam"));
        Assert.True(HasTag(fixture.Path, SupportedTag.TrackId, "shazam"));
        Assert.False(HasTag(fixture.Path, SupportedTag.RecordingId, "spotify"));
    }

    [Fact]
    public async Task RecordingIdSelection_WritesTheMusicBrainzRecordingIdWithoutTheGenericField()
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".flac");
        Assert.True(fixture.Available);

        const string recordingId = "cb91b696-c25a-42e4-9338-4ce493b401c6";
        var config = Config(overwrite: true, "recordingId");
        var result = await Write(
            fixture.Path,
            new ProviderIdentityPayload("musicbrainz", recordingId, null, null, null, null, null, true)
            {
                MediumTrackId = "11111111-1111-1111-1111-111111111111"
            },
            config,
            EnabledFields(config));

        Assert.Empty(Failures(result));
        Assert.Equal(recordingId, LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "MUSICBRAINZ_TRACK_ID"));
        Assert.Equal(recordingId, LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "MUSICBRAINZ_RECORDING_ID"));
        Assert.Equal("11111111-1111-1111-1111-111111111111", LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "MUSICBRAINZ_TRACKID"));
        Assert.Null(LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "RECORDINGID"));
        Assert.True(HasTag(fixture.Path, SupportedTag.RecordingId, "musicbrainz"));
    }

    [Fact]
    public async Task RecordingIdOverwrite_ReplacesTheStoredShazamTrackId()
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".flac");
        Assert.True(fixture.Available);

        var first = Config(overwrite: true, "recordingId");
        await Write(
            fixture.Path,
            new ProviderIdentityPayload("shazam", "old-shazam-id", null, null, null, null, null, true),
            first,
            EnabledFields(first));

        var second = Config(overwrite: false, "recordingId");
        SetOverwriteTags(second, "recordingId");
        await Write(
            fixture.Path,
            new ProviderIdentityPayload("shazam", "new-shazam-id", null, null, null, null, null, true),
            second,
            EnabledFields(second));

        Assert.Equal("new-shazam-id", LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "SHAZAM_TRACK_ID"));
        Assert.Null(LocalAutoTagRunner.ReadRawIdentityValue(fixture.Path, "RECORDINGID"));
    }

    private static ProviderIdentityPayload Capture(AutoTagMatchResult match)
        => Assert.IsType<ProviderIdentityPayload>(Invoke("CaptureProviderIdentity", ["shazam", match]));

    private static HashSet<ProviderIdentityField> EnabledFields(params string[] tags)
        => EnabledFields(Config(overwrite: false, tags));

    private static HashSet<ProviderIdentityField> EnabledFields(object config)
        => Assert.IsType<HashSet<ProviderIdentityField>>(Invoke("ResolveEnabledProviderIdentityFields", [config]));

    private static HashSet<SupportedTag> ReturnedTags(
        AutoTagTrack track,
        ProviderIdentityPayload payload,
        params SupportedTag[] eligible)
    {
        var planType = typeof(LocalAutoTagRunner).GetNestedType("ProviderTagPlan", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ProviderTagPlan was not found.");
        var selected = eligible.ToHashSet();
        var plan = Activator.CreateInstance(planType, selected, selected, new HashSet<SupportedTag>());
        return Assert.IsType<HashSet<SupportedTag>>(Invoke("ResolveReturnedEligibleTags", [track, plan!, payload]));
    }

    private static bool HasTag(string path, SupportedTag tag, string platformId)
    {
        using var file = TagLib.File.Create(path);
        return Assert.IsType<bool>(Invoke(
            "HasTag",
            [file, System.IO.Path.GetExtension(path), tag, Config(overwrite: false), platformId]));
    }

    private static async Task<object> Write(
        string path,
        ProviderIdentityPayload payload,
        object config,
        IReadOnlySet<ProviderIdentityField> fields)
    {
        var method = typeof(LocalAutoTagRunner).GetMethod(
            "WriteProviderIdentityAsync",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("WriteProviderIdentityAsync was not found.");
        var task = (Task)method.Invoke(null, [path, payload, config, fields, CancellationToken.None])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static object Config(bool overwrite, params string[] tags)
    {
        var type = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("AutoTagRunnerConfig was not found.");
        var config = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("AutoTagRunnerConfig could not be created.");
        type.GetProperty("Overwrite")!.SetValue(config, overwrite);
        type.GetProperty("Tags")!.SetValue(config, tags.ToList());
        return config;
    }

    private static void SetOverwriteTags(object config, params string[] tags)
    {
        config.GetType().GetProperty("OverwriteTags")!.SetValue(config, tags.ToList());
    }

    private static IReadOnlyList<object> Failures(object result)
    {
        var failures = (System.Collections.IEnumerable)result.GetType().GetProperty("Failures")!.GetValue(result)!;
        return failures.Cast<object>().ToList();
    }

    private static HashSet<SupportedTag> Attempted(object result)
        => Assert.IsType<HashSet<SupportedTag>>(result.GetType().GetProperty("AttemptedTags")!.GetValue(result));

    private static ShazamMatcher CreateMatcher()
    {
        var service = (DeezSpoTag.Web.Services.ShazamRecognitionService)System.Runtime.CompilerServices
            .RuntimeHelpers.GetUninitializedObject(typeof(DeezSpoTag.Web.Services.ShazamRecognitionService));
        var probeType = typeof(DeezSpoTag.Web.Services.ShazamRecognitionService)
            .GetNestedType("RecognizerRuntimeProbe", BindingFlags.NonPublic)!;
        var probe = Activator.CreateInstance(probeType, true, null!, false);
        typeof(DeezSpoTag.Web.Services.ShazamRecognitionService)
            .GetField("_runtimeProbe", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, probe);
        return new ShazamMatcher(service, Microsoft.Extensions.Logging.Abstractions.NullLogger<ShazamMatcher>.Instance);
    }

    private static object Assess(AutoTagAudioInfo source, DeezSpoTag.Web.Services.ShazamRecognitionInfo candidate)
    {
        var method = typeof(ShazamMatcher).GetMethod("EvaluateSourceIdentity",
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        return method!.Invoke(null, [source, candidate, new AutoTagMatchingConfig { Strictness = 0.7 },
            new ShazamMatchConfig()])!;
    }

    private static object? Invoke(string name, object?[] arguments)
    {
        var method = typeof(LocalAutoTagRunner)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(candidate => candidate.Name == name && candidate.GetParameters().Length == arguments.Length);
        return method.Invoke(null, arguments);
    }
}
