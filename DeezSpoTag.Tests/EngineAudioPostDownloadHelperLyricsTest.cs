using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class EngineAudioPostDownloadHelperLyricsTest
{
    private static MethodInfo GetStaticMethod(string name)
    {
        return typeof(EngineAudioPostDownloadHelper).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"EngineAudioPostDownloadHelper.{name} not found.");
    }

    private static T InvokeStatic<T>(string methodName, params object?[] args)
    {
        return (T)(GetStaticMethod(methodName).Invoke(null, args)
            ?? throw new InvalidOperationException($"EngineAudioPostDownloadHelper.{methodName} returned null."));
    }

    private static T? InvokeStaticNullable<T>(string methodName, params object?[] args) where T : class
    {
        return GetStaticMethod(methodName).Invoke(null, args) as T;
    }

    [Fact]
    public void NormalizeLrcLines_FiltersInvalidAndDuplicateLines()
    {
        var lines = new[]
        {
            "[00:01.00]First line",
            "plain text",
            "   [00:01.00]First line  ",
            "[00:02.50]Second line",
            ""
        };

        var normalized = InvokeStatic<List<string>>("NormalizeLrcLines", (object)lines);

        Assert.Equal(2, normalized.Count);
        Assert.Equal("[00:01.00]First line", normalized[0]);
        Assert.Equal("[00:02.50]Second line", normalized[1]);
    }

    [Fact]
    public void ToSyncLyricOrNull_ParsesTimestampAndText()
    {
        var line = "[03:05.25]  Hello world  ";

        var syncLyric = InvokeStatic<SyncLyric?>("ToSyncLyricOrNull", line);

        Assert.NotNull(syncLyric);
        Assert.Equal((3 * 60 * 1000) + (5 * 1000) + 250, syncLyric!.Timestamp);
        Assert.Equal("Hello world", syncLyric.Text);
    }

    [Fact]
    public void ToSyncLyricOrNull_ReturnsNullForInvalidLine()
    {
        var syncLyric = InvokeStaticNullable<SyncLyric>("ToSyncLyricOrNull", "not-an-lrc-line");
        Assert.Null(syncLyric);
    }

    [Fact]
    public void ResolveSyncedLinesFromSidecars_UsesLrcWhenPresent()
    {
        using var tmp = new TemporaryDirectory();
        var lrcPath = Path.Join(tmp.Path, "track.lrc");
        var ttmlPath = Path.Join(tmp.Path, "track.ttml");
        File.WriteAllText(lrcPath, "[00:01.00]Line A\n[00:02.00]Line B\n");
        File.WriteAllText(ttmlPath, "<tt><body><div><p begin=\"00:00:03.000\">Ignored</p></div></body></tt>");

        var lines = InvokeStatic<List<string>>("ResolveSyncedLinesFromSidecars", lrcPath, ttmlPath);

        Assert.Equal(2, lines.Count);
        Assert.Equal("[00:01.00]Line A", lines[0]);
        Assert.Equal("[00:02.00]Line B", lines[1]);
    }

    [Fact]
    public void ResolveSyncedLinesFromSidecars_DoesNotConvertTtmlToLrc()
    {
        using var tmp = new TemporaryDirectory();
        var lrcPath = Path.Join(tmp.Path, "track.lrc");
        var ttmlPath = Path.Join(tmp.Path, "track.ttml");
        File.WriteAllText(ttmlPath, "<tt><body><div><p begin=\"00:00:03.000\">Ignored</p></div></body></tt>");

        var lines = InvokeStatic<List<string>>("ResolveSyncedLinesFromSidecars", lrcPath, ttmlPath);

        Assert.Empty(lines);
    }

    [Fact]
    public void ResolveUnsyncedTextFromSidecars_PrefersTxtThenFallsBackToSyncedText()
    {
        using var tmp = new TemporaryDirectory();
        var txtPath = Path.Join(tmp.Path, "track.txt");
        var lrcPath = Path.Join(tmp.Path, "track.lrc");
        var ttmlPath = Path.Join(tmp.Path, "track.ttml");

        File.WriteAllText(lrcPath, "[00:01.00]Line A\n[00:02.00]Line B\n");
        File.WriteAllText(txtPath, " Unsynced from txt ");

        var fromTxt = InvokeStatic<string>("ResolveUnsyncedTextFromSidecars", txtPath, lrcPath, ttmlPath);
        Assert.Equal("Unsynced from txt", fromTxt);

        File.Delete(txtPath);

        var fromSynced = InvokeStatic<string>("ResolveUnsyncedTextFromSidecars", txtPath, lrcPath, ttmlPath);
        Assert.Equal($"Line A{Environment.NewLine}Line B", fromSynced);
    }

    [Fact]
    public void ConvertSyncedLyricsToUnsynced_JoinsNonEmptyLines()
    {
        var synced = new List<SyncLyric>
        {
            new() { Timestamp = 1000, Text = "First" },
            new() { Timestamp = 2000, Text = " " },
            new() { Timestamp = 3000, Text = "Second" }
        };

        var unsynced = InvokeStatic<string>("ConvertSyncedLyricsToUnsynced", synced);

        Assert.Equal($"First{Environment.NewLine}Second", unsynced);
    }

    [Fact]
    public void HydrateLyricsFromSidecars_FillsUnsyncedAndSyncedWhenMissing()
    {
        using var tmp = new TemporaryDirectory();
        var outputPath = Path.Join(tmp.Path, "track.flac");
        File.WriteAllText(Path.Join(tmp.Path, "track.lrc"), "[00:01.00]Line 1\n[00:02.00]Line 2\n");
        File.WriteAllText(Path.Join(tmp.Path, "track.txt"), "Plain lyrics");

        var track = new Track
        {
            Title = "Song",
            MainArtist = new Artist("1", "Artist"),
            Album = new Album("1", "Album"),
            Lyrics = new Lyrics("1")
        };
        var tagSettings = new TagSettings
        {
            Lyrics = true,
            SyncedLyrics = true
        };

        GetStaticMethod("HydrateLyricsFromSidecars").Invoke(null, [track, outputPath, tagSettings]);

        Assert.Equal("Plain lyrics", track.Lyrics.Unsync);
        Assert.NotEmpty(track.Lyrics.Sync);
        Assert.Equal(2, track.Lyrics.SyncID3.Count);
        Assert.Equal("Line 1", track.Lyrics.SyncID3[0].Text);
        Assert.Equal(1000, track.Lyrics.SyncID3[0].Timestamp);
    }

    [Fact]
    public void CreateTrackFromPayload_PreservesDurationForLyricsLookup()
    {
        var payload = new TestQueueItem
        {
            Id = "queue-track",
            Title = "Birthday Riddim",
            Artist = "KiDi",
            Album = "The Golden Boy",
            Isrc = "USUYG1440436",
            DurationSeconds = 158
        };
        object?[] arguments = [payload, new DeezSpoTagSettings(), "tidal", "275365544", null];

        var track = Assert.IsType<Track>(GetStaticMethod("CreateTrackFromPayload").Invoke(null, arguments));

        Assert.Equal(158, track.Duration);
        Assert.Equal("USUYG1440436", track.ISRC);
    }

    [Fact]
    public void CreateLyricsLookupTrack_UsesCanonicalIdentityWithoutMutatingAtmosTrack()
    {
        var payload = new TestQueueItem
        {
            Id = "atmos-queue-track",
            Title = "Atmos title",
            Artist = "Atmos artist",
            Album = "Atmos album",
            Isrc = "ATMOS-ISRC",
            TidalId = "atmos-tidal-id",
            DurationSeconds = 159,
            LyricsIdentityTitle = "Canonical title",
            LyricsIdentityArtist = "Canonical artist",
            LyricsIdentityAlbum = "Canonical album",
            LyricsIdentityIsrc = "CANONICAL-ISRC",
            LyricsIdentityTidalId = "canonical-tidal-id",
            LyricsIdentityDurationSeconds = 158
        };
        var variantTrack = new Track
        {
            Id = "atmos-queue-track",
            Title = "Atmos title",
            MainArtist = new Artist("0", "Atmos artist"),
            Album = new Album("0", "Atmos album"),
            ISRC = "ATMOS-ISRC",
            Duration = 159,
            Urls = new Dictionary<string, string> { ["tidal_track_id"] = "atmos-tidal-id" }
        };

        var lookupTrack = Assert.IsType<Track>(GetStaticMethod("CreateLyricsLookupTrack").Invoke(null, [variantTrack, payload]));

        Assert.Equal("Canonical title", lookupTrack.Title);
        Assert.Equal("Canonical artist", Assert.IsType<Artist>(lookupTrack.MainArtist).Name);
        Assert.Equal("Canonical album", Assert.IsType<Album>(lookupTrack.Album).Title);
        Assert.Equal("CANONICAL-ISRC", lookupTrack.ISRC);
        Assert.Equal(158, lookupTrack.Duration);
        Assert.Equal("canonical-tidal-id", lookupTrack.Urls["tidal_track_id"]);
        Assert.Equal("Atmos title", variantTrack.Title);
        Assert.Equal("ATMOS-ISRC", variantTrack.ISRC);
        Assert.Equal("atmos-tidal-id", variantTrack.Urls["tidal_track_id"]);
    }

    [Fact]
    public void ShouldPersistLyricsResolution_PreservesSuccessfulLyricsWhenAnotherProviderFails()
    {
        var lyrics = new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric { Text = "Line only", Milliseconds = 1000 }]
        };
        var result = new LyricsResolutionResult(
            lyrics,
            new LyricsResolutionPlan(["lrc"], ["apple", "spotify"], true),
            ["apple", "spotify"],
            ["lrc"],
            new Dictionary<string, string> { ["lrc"] = "spotify" },
            "Word timing provider timed out.",
            [new LyricsProviderOutcome("apple", "transient-failure", "timeout")],
            Incomplete: true);

        Assert.True(Assert.IsType<bool>(GetStaticMethod("ShouldPersistLyricsResolution").Invoke(null, [result])));
    }

    [Fact]
    public void SynchronizeTrackWithPayloadForTagging_PreservesAtmosIsrcAndAddsStereoMetadataIds()
    {
        var track = new Track
        {
            Title = "Birthday Riddim",
            ISRC = "USUYG1440436",
            Duration = 0,
            Source = "tidal",
            SourceId = "275365544"
        };
        var payload = new TestQueueItem
        {
            Title = "Birthday Riddim",
            Artist = "KiDi",
            Album = "The Golden Boy",
            Isrc = "USUYG1358396",
            DurationSeconds = 158,
            AppleId = "1604260328",
            DeezerId = "1616948912",
            SpotifyId = "0IYRMpl9aTh4uz4NAk89IE"
        };

        EngineAudioPostDownloadHelper.SynchronizeTrackWithPayloadForTagging(track, payload);

        Assert.Equal("USUYG1440436", track.ISRC);
        Assert.Equal(158, track.Duration);
        Assert.Equal("1604260328", track.Urls["apple_track_id"]);
        Assert.Equal("1616948912", track.Urls["deezer_track_id"]);
        Assert.Equal("0IYRMpl9aTh4uz4NAk89IE", track.Urls["spotify_track_id"]);
    }


    /// <summary>
    /// A YouTube-origin payload persists the exact video URL through the existing source_url
    /// dictionary convention. No YouTube-specific provider key is introduced: the URL cannot
    /// become a download engine or a lyrics provider, and the six accepted catalogue identities
    /// stay on their own keys.
    /// </summary>
    [Fact]
    public void YouTubeOriginUrl_UsesSourceUrlConvention_WithoutBecomingAnEngineOrLyricsProvider()
    {
        const string youtubeUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
        var payload = new TestQueueItem
        {
            Id = "yt-consumer",
            Engine = "qobuz",
            SourceService = "ytmusic",
            SourceUrl = youtubeUrl,
            YouTubeMusicId = "dQw4w9WgXcQ",
            YouTubeMusicUrl = youtubeUrl,
            SpotifyId = "spotify-1",
            DeezerId = "deez-1",
            AppleId = "apple-1",
            QobuzId = "qobuz-1",
            TidalId = "tidal-1",
            AmazonId = "B0AMAZON1",
            Title = "Song",
            Artist = "Artist"
        };
        object?[] arguments = [payload, new DeezSpoTagSettings(), "qobuz", "qobuz-1", null];

        var track = Assert.IsType<Track>(GetStaticMethod("CreateTrackFromPayload").Invoke(null, arguments));
        EngineAudioPostDownloadHelper.SynchronizeTrackWithPayloadForTagging(track, payload);

        Assert.Equal(youtubeUrl, track.Urls["source_url"]);
        Assert.DoesNotContain(track.Urls.Keys, key => key.Contains("youtube", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(track.Urls.Keys, key => key.Equals("ytmusic", StringComparison.OrdinalIgnoreCase));
        // Every catalogue ID stays on its own provider key; none is derived from the YouTube URL.
        Assert.Equal("spotify-1", track.Urls["spotify_track_id"]);
        Assert.Equal("deez-1", track.Urls["deezer_track_id"]);
        Assert.Equal("apple-1", track.Urls["apple_track_id"]);
        Assert.Equal("qobuz-1", track.Urls["qobuz_track_id"]);
        Assert.Equal("tidal-1", track.Urls["tidal_track_id"]);
        Assert.Equal("B0AMAZON1", track.Urls["amazon_track_id"]);
        Assert.Equal("qobuz", payload.Engine);
    }

    /// <summary>
    /// The stereo lyrics snapshot is authoritative even while an Atmos delivering Apple ID is
    /// queued. Each provider receives its own matched stereo ID, never another platform's ID.
    /// <summary>
    /// Afro-style case: an empty lyrics-specific snapshot must not erase the engine's
    /// own accepted URLs. The lyrics consumer resolves the Deezer ID from those URLs.
    /// </summary>
    [Fact]
    public void AcceptedMatrixIdsReachLyricsAfterFailedResolutionAndRestart()
    {
        var payload = new TestQueueItem
        {
            Id = "failed-audio-accepted-identity",
            LyricsIdentityTitle = "Afro (mama oh)",
            LyricsIdentityArtist = "Rorexxie, Prof. Omari Shabani, Les Wanyika",
            LyricsIdentityIsrc = "QZDA72400612",
            LyricsIdentityDeezerId = string.Empty,
            LyricsIdentityAppleId = string.Empty
        };
        var variantTrack = new Track
        {
            Id = "2655468492",
            Title = "Afro (mama oh)",
            MainArtist = new Artist("0", "Rorexxie"),
            Album = new Album("0", "Sikiliza Bazee"),
            ISRC = "QZDA72400612",
            Source = "deezer",
            SourceId = "2655468492",
            Urls = new Dictionary<string, string>
            {
                ["deezer_track_id"] = "2655468492",
                ["deezer"] = "https://www.deezer.com/track/2655468492"
            }
        };

        var lookup = Assert.IsType<Track>(GetStaticMethod("CreateLyricsLookupTrack").Invoke(null, [variantTrack, payload]));

        Assert.Equal("2655468492", lookup.Urls["deezer_track_id"]);
        Assert.True(DeezSpoTag.Services.Utils.TrackIdNormalization.TryResolveDeezerTrackId(lookup, out var resolved));
        Assert.Equal("2655468492", resolved);
    }

    /// </summary>
    [Fact]
    public void StereoLyricsSnapshot_UsesEachProvidersOwnIdWithAtmosDeliveringAppleId()
    {
        var payload = new TestQueueItem
        {
            Id = "atmos-delivery",
            AppleId = "atmos-apple-id",
            LyricsIdentityTitle = "Stereo title",
            LyricsIdentityArtist = "Stereo artist",
            LyricsIdentityIsrc = "USAAA1234567",
            LyricsIdentityAppleId = "stereo-apple-id",
            LyricsIdentitySpotifyId = "stereo-spotify-id",
            LyricsIdentityDeezerId = "stereo-deezer-id",
            LyricsIdentityQobuzId = "stereo-qobuz-id",
            LyricsIdentityTidalId = "stereo-tidal-id",
            LyricsIdentityAmazonId = "stereo-amazon-id",
            LyricsIdentityDurationSeconds = 180
        };
        var variantTrack = new Track
        {
            Id = "atmos-delivery",
            Title = "Atmos title",
            MainArtist = new Artist("0", "Atmos artist"),
            Album = new Album("0", "Atmos album"),
            ISRC = "ATMOS-ISRC",
            Urls = new Dictionary<string, string> { ["apple_track_id"] = "atmos-apple-id" }
        };

        var lookup = Assert.IsType<Track>(GetStaticMethod("CreateLyricsLookupTrack").Invoke(null, [variantTrack, payload]));

        Assert.Equal("Stereo title", lookup.Title);
        Assert.Equal("USAAA1234567", lookup.ISRC);
        Assert.Equal("stereo-apple-id", lookup.Urls["apple_track_id"]);
        Assert.Equal("https://music.apple.com/us/song/stereo-apple-id?i=stereo-apple-id", lookup.Urls["apple"]);
        Assert.Equal("stereo-spotify-id", lookup.Urls["spotify_track_id"]);
        Assert.Equal("https://open.spotify.com/track/stereo-spotify-id", lookup.Urls["spotify"]);
        Assert.Equal("stereo-deezer-id", lookup.Urls["deezer_track_id"]);
        Assert.Equal("https://www.deezer.com/track/stereo-deezer-id", lookup.Urls["deezer"]);
        Assert.Equal("stereo-qobuz-id", lookup.Urls["qobuz_track_id"]);
        Assert.Equal("stereo-tidal-id", lookup.Urls["tidal_track_id"]);
        Assert.Equal("stereo-amazon-id", lookup.Urls["amazon_track_id"]);
        Assert.Equal("atmos-apple-id", payload.AppleId);
        Assert.Equal("atmos-apple-id", variantTrack.Urls["apple_track_id"]);
        Assert.All(lookup.Urls.Values, value => Assert.DoesNotContain("atmos-apple-id", value, StringComparison.Ordinal));
    }

    private sealed class TestQueueItem : EngineQueueItemBase
    {
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deezspotag-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for test temp folders.
            }
        }
    }
}
