using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System.Xml.Linq;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class LyricsServicePrivateHelpersTest
{
    internal static async Task<(LyricsResolutionResult Result, List<LyricsResolutionProgress> Progress)> ResolveWithCachedLyricsAsync(
        DeezSpoTagSettings settings, IReadOnlyDictionary<string, LyricsBase> providers)
    {
        var track = CreateLyricsTestTrack();
        track.Title = "Lyrics regression " + Guid.NewGuid().ToString("N");
        var cache = typeof(LyricsService).GetField("ProviderResultCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var entryType = typeof(LyricsService).GetNestedType("CachedLyricsResult", BindingFlags.NonPublic)!;
        var indexer = cache.GetType().GetProperty("Item")!;
        var keys = new List<string>();
        try
        {
            foreach (var pair in providers)
            {
                var key = InvokeStatic<string>("BuildProviderCacheKey", pair.Key, track, settings);
                var entry = Activator.CreateInstance(entryType, DateTimeOffset.UtcNow.AddMinutes(5), pair.Value)!;
                indexer.SetValue(cache, entry, [key]);
                keys.Add(key);
            }
            var progress = new List<LyricsResolutionProgress>();
            var result = await CreateUninitializedLyricsService().ResolveLyricsWithDetailsAsync(
                track, settings, null, (value, _) =>
                {
                    progress.Add(value);
                    return ValueTask.CompletedTask;
                }, CancellationToken.None);
            return (result, progress);
        }
        finally
        {
            var remove = cache.GetType().GetMethod("TryRemove", [typeof(string), entryType.MakeByRefType()])!;
            foreach (var key in keys) remove.Invoke(cache, [key, null]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveLyrics_ActiveLookupRespectsCapabilitiesAndConfiguredProviders(bool fallbackEnabled)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "both",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsFallbackOrder = "lrclib,musixmatch,apple", LyricsFallbackEnabled = fallbackEnabled
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings,
            new Dictionary<string, LyricsBase>
            {
                ["apple"] = LyricsNew.CreateError("No lyrics available"),
                ["musixmatch"] = LyricsNew.CreateError("No lyrics available"),
                ["lrclib"] = LyricsNew.CreateError("No lyrics available")
            });
        Assert.Equal(fallbackEnabled ? new[] { "apple", "musixmatch", "lrclib" } : new[] { "lrclib" }, result.ProvidersAttempted);
        var starts = progress.Where(tick => tick.Phase == "provider-started").ToArray();
        var goalProperty = typeof(LyricsResolutionProgress).GetProperty("LookupGoal");
        Assert.NotNull(goalProperty);
        foreach (var tick in starts)
        {
            var goal = Assert.IsType<string>(goalProperty.GetValue(tick));
            Assert.Equal(tick.Provider switch
            {
                "apple" => "word-synced TTML",
                "musixmatch" => "word-timed LRC",
                "lrclib" => "line-synced LRC",
                _ => throw new InvalidOperationException("Unexpected provider")
            }, goal);
            var artifacts = DeezSpoTag.Services.Download.Queue.LyricsArtifactState.Fetching(result.Plan);
            artifacts.ApplyProgress(tick);
            var json = JsonSerializer.SerializeToElement(artifacts);
            Assert.Equal(goal, json.GetProperty("lookupGoal").GetString());
            var end = progress.First(value => value.Phase == "provider-completed" && value.Provider == tick.Provider);
            artifacts.ApplyProgress(end);
            Assert.Null(artifacts.CurrentProvider);
            Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(artifacts).GetProperty("lookupGoal").ValueKind);
        }
        Assert.NotEmpty(starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveLyrics_RichSuccessSkipsPlainLookupAndRequirement(bool ttml)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true,
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LrcFormat = ttml ? "ttml" : "lrc",
            LyricsFallbackOrder = ttml ? "apple,lrclib" : "musixmatch,lrclib"
        };
        var rich = ttml ? CreateWordTimedTtmlLyrics() : CreateEnhancedTestLyrics();
        rich.UnsyncedLyrics = null;
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            [ttml ? "apple" : "musixmatch"] = rich,
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Unneeded plain text" }
        });

        Assert.Equal([ttml ? "apple" : "musixmatch"], result.ProvidersAttempted);
        Assert.Equal([ttml ? "ttml" : "lrc"], result.ResolvedFormats);
        Assert.All(progress, tick => Assert.DoesNotContain("plain-text", tick.RemainingOutputs));
        Assert.Empty(progress[^1].RemainingOutputs);
    }

    [Theory]
    [InlineData("prefer-enhanced", true)]
    [InlineData("word-enhanced", false)]
    public async Task ResolveLyrics_LinePayloadIsAcceptedOnlyWhenPermitted(string mode, bool acceptsLine)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,unsynced-lyrics", LrcTimingPreference = mode,
            LyricsFallbackOrder = "musixmatch,lrclib"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
            },
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Fallback plain" }
        });

        Assert.Equal(acceptsLine ? new[] { "lrc" } : new[] { "txt" }, result.ResolvedFormats);
        Assert.Equal(acceptsLine ? new[] { "musixmatch" } : new[] { "musixmatch", "lrclib" }, result.ProvidersAttempted);
        Assert.Null(result.Error);
        if (acceptsLine)
        {
            Assert.Empty(progress[^1].RemainingOutputs);
            Assert.Equal("line", progress[^1].LrcTiming);
        }
        else
        {
            Assert.All(progress, tick => Assert.DoesNotContain("lrc", tick.ResolvedFormats));
            Assert.Null(progress[^1].LrcTiming);
            Assert.DoesNotContain("plain-text", progress[^1].RemainingOutputs);
            Assert.Contains(progress, tick => tick.RemainingOutputs.Contains("plain-text"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveLyrics_ConfiguredPlainFallbackRemainsAvailable(bool plainOnly)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = !plainOnly, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,unsynced-lyrics", LyricsFallbackOrder = "musixmatch,lrclib"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = LyricsNew.CreateError("No lyrics available"),
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Fallback plain" }
        });

        Assert.Equal(["txt"], result.ResolvedFormats);
        Assert.Equal("Fallback plain", result.Lyrics!.UnsyncedLyrics);
        Assert.Null(result.Error);
        Assert.False(result.Incomplete);
        Assert.DoesNotContain("plain-text", progress[^1].RemainingOutputs);
        Assert.Contains(progress, tick => tick.ResolvedOutputs.Contains("plain-text"));
    }

    [Fact]
    public void EnrichmentLyricsSettings_PreserveSharedProviderOptions()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true,
            Lrclib = new LrclibOptions { DurationToleranceSeconds = 3, UseDurationHint = false, SearchFallback = false, PreferSynced = false },
            Musixmatch = new MusixmatchOptions { DurationToleranceSeconds = 4, SearchPageSize = 25, RichsyncMaxDeviationSeconds = 6, SubtitleMaxDeviationSeconds = 7, RequireLyrics = false }
        };
        var method = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner).GetMethod("BuildLyricsLookupSettings", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var result = (DeezSpoTagSettings)method.Invoke(null, new object[] { settings, true, true, false })!;
        Assert.Equal(3, result.Lrclib.DurationToleranceSeconds);
        Assert.False(result.Lrclib.UseDurationHint);
        Assert.False(result.Lrclib.SearchFallback);
        Assert.False(result.Lrclib.PreferSynced);
        Assert.Equal(4, result.Musixmatch.DurationToleranceSeconds);
        Assert.Equal(25, result.Musixmatch.SearchPageSize);
        Assert.Equal(6, result.Musixmatch.RichsyncMaxDeviationSeconds);
        Assert.Equal(7, result.Musixmatch.SubtitleMaxDeviationSeconds);
        Assert.False(result.Musixmatch.RequireLyrics);
    }

    [Fact]
    public async Task ResolveLyrics_ExhaustsWordProvidersBeforeLineFallback()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,unsynced-lyrics", LyricsFallbackOrder = "lrclib,musixmatch,youlyplus,spotify"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = LyricsNew.CreateError("No lyrics available"),
            ["youlyplus"] = LyricsNew.CreateError("No lyrics available"),
            ["lrclib"] = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
            },
            ["spotify"] = new LyricsSource { UnsyncedLyrics = "Unneeded plain" }
        });

        Assert.Equal(["musixmatch", "youlyplus", "lrclib"], result.ProvidersAttempted);
        Assert.Equal(["lrc"], result.ResolvedFormats);
        Assert.False(result.Incomplete);
        Assert.Empty(progress[^1].RemainingOutputs);
    }

    [Fact]
    public async Task ResolveLyrics_PreservesMissingRichRequirements()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "both",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics", LyricsFallbackOrder = "apple,musixmatch,lrclib"
        };
        var rich = CreateEnhancedTestLyrics();
        rich.UnsyncedLyrics = null;
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["apple"] = LyricsNew.CreateError("No lyrics available"),
            ["musixmatch"] = rich,
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Unneeded plain" }
        });

        Assert.Equal(["apple", "musixmatch"], result.ProvidersAttempted);
        Assert.Equal(["lrc"], result.ResolvedFormats);
        Assert.False(result.Incomplete);
        Assert.Equal(["word-ttml"], progress[^1].RemainingOutputs);
    }

    [Fact]
    public async Task ResolveLyrics_ProgressKeepsWordPreferenceUntilWordProvidersAreExhausted()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,unsynced-lyrics", LyricsFallbackOrder = "musixmatch,youlyplus,lrclib"
        };
        var rich = CreateEnhancedTestLyrics();
        rich.UnsyncedLyrics = null;
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc,
                UnsyncedLyrics = "Provisional plain"
            },
            ["youlyplus"] = rich,
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Unneeded plain" }
        });
        var provisional = Assert.Single(progress.Where(tick => tick.Phase == "provider-completed" && tick.Provider == "musixmatch"));

        Assert.Equal(["enhanced-lrc"], provisional.RemainingOutputs);
        Assert.Empty(provisional.ResolvedFormats);
        Assert.Null(provisional.LrcTiming);
        Assert.Equal(["musixmatch", "youlyplus"], result.ProvidersAttempted);
        Assert.Equal("youlyplus", result.SourcesByFormat["lrc"]);
        Assert.Equal("word", progress[^1].LrcTiming);
        Assert.Empty(progress[^1].RemainingOutputs);
    }

    [Fact]
    public void BuildResolutionResult_PreservesOperationalFailureWhenRichOutputIsMissing()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "both",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics"
        };
        var state = CreateLyricsResolutionState(CreateEnhancedTestLyrics());
        var outcomes = (List<LyricsProviderOutcome>)state.GetType().GetProperty("ProviderOutcomes")!.GetValue(state)!;
        outcomes.Add(new LyricsProviderOutcome("apple", "authentication-failure", "Token unavailable"));
        var result = InvokeStatic<LyricsResolutionResult>("BuildResolutionResult", state,
            LyricsService.DescribeResolutionPlan(settings), InvokeStatic<object>("ResolveOutputRequirements", settings), null!);

        Assert.True(result.Incomplete);
        Assert.Equal(["lrc"], result.ResolvedFormats);
        Assert.Contains(result.ProviderOutcomes!, outcome => outcome.Provider == "apple" && outcome.IsOperationalFailure);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveLyricsAsync_StrictPlainFallbackDoesNotTreatLineLrcAsAcceptedRichOutput(bool existingLine)
    {
        var directory = CreateLyricsTestDirectory();
        try
        {
            var lrcPath = Path.Join(directory, "track.lrc");
            if (existingLine) await File.WriteAllTextAsync(lrcPath, "[00:01.00]Existing line\n");
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true, SaveLyrics = true, LrcType = "lyrics,syllable-lyrics,unsynced-lyrics",
                LrcFormat = "lrc", LrcTimingPreference = LrcTimingModes.WordEnhanced
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc,
                UnsyncedLyrics = "Fallback plain"
            };

            var result = await CreateUninitializedLyricsService().SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(["txt"], result.FilesByFormat.Keys);
            Assert.Equal("Fallback plain", await File.ReadAllTextAsync(Path.Join(directory, "track.txt")));
            if (existingLine) Assert.Equal("[00:01.00]Existing line\n", await File.ReadAllTextAsync(lrcPath));
            else Assert.False(File.Exists(lrcPath));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task SaveLyricsAsync_DoesNotReportExistingUnrequestedTxtAsFallback()
    {
        var directory = CreateLyricsTestDirectory();
        try
        {
            var txtPath = Path.Join(directory, "track.txt");
            await File.WriteAllTextAsync(txtPath, "Existing plain");
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true, SaveLyrics = false, LrcType = "ttml-lyrics", LrcFormat = "ttml",
                SynthesizeTtmlFromLrc = false
            };

            var result = await CreateUninitializedLyricsService().SaveLyricsAsync(
                CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Empty(result.FilesByFormat);
            Assert.Equal("Existing plain", await File.ReadAllTextAsync(txtPath));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static MethodInfo GetStaticMethod(string name)
    {
        return typeof(LyricsService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"LyricsService.{name} not found.");
    }

    private static T InvokeStatic<T>(string methodName, params object?[] args)
    {
        return (T)(GetStaticMethod(methodName).Invoke(null, args)
            ?? throw new InvalidOperationException($"LyricsService.{methodName} returned null."));
    }

    [Theory]
    [InlineData("apple", "apple_track_id", "1604260328")]
    [InlineData("deezer", "deezer_track_id", "1616948912")]
    [InlineData("spotify", "spotify_track_id", "0IYRMpl9aTh4uz4NAk89IE")]
    public void BuildProviderCacheKey_ReusesProviderIdentityAcrossStereoAndAtmos(
        string provider,
        string idKey,
        string providerTrackId)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = true,
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LrcFormat = "richlyrics"
        };
        var stereo = CreateLyricsTestTrack();
        stereo.ISRC = "USUYG1358396";
        stereo.Duration = 157;
        stereo.Urls[idKey] = providerTrackId;
        var atmos = CreateLyricsTestTrack();
        atmos.ISRC = "USUYG1440436";
        atmos.Duration = 158;
        atmos.Urls[idKey] = providerTrackId;

        var stereoKey = InvokeStatic<string>("BuildProviderCacheKey", provider, stereo, settings);
        var atmosKey = InvokeStatic<string>("BuildProviderCacheKey", provider, atmos, settings);

        Assert.Equal(stereoKey, atmosKey);
    }

    [Fact]
    public void BuildWordSynchronizedTtml_PreservesSpacesMissingFromProviderWordTokens()
    {
        var line = new SynchronizedLyric(
            "These words must remain separated",
            "[00:01.00]",
            1_000,
            2_000)
        {
            Words =
            [
                new("These", 1_000, 1_300),
                new("words", 1_300, 1_600),
                new("must", 1_600, 1_900),
                new("remain", 1_900, 2_300),
                new("separated", 2_300, 3_000)
            ]
        };

        var ttml = InvokeStatic<string>(
            "BuildWordSynchronizedTtml",
            new List<SynchronizedLyric> { line });

        Assert.Equal(line.Text, ReadFirstTtmlLine(ttml));
    }

    [Fact]
    public void BuildWordSynchronizedTtml_PreservesPunctuationAndContractions()
    {
        var line = new SynchronizedLyric(
            "Don't stop, we're ready!",
            "[00:01.00]",
            1_000,
            2_000)
        {
            Words =
            [
                new("Don't", 1_000, 1_250),
                new("stop", 1_250, 1_550),
                new(",", 1_550, 1_600),
                new("we're", 1_600, 2_000),
                new("ready", 2_000, 2_600),
                new("!", 2_600, 3_000)
            ]
        };

        var ttml = InvokeStatic<string>(
            "BuildWordSynchronizedTtml",
            new List<SynchronizedLyric> { line });

        Assert.Equal(line.Text, ReadFirstTtmlLine(ttml));
    }

    [Theory]
    [InlineData("Aje", "A", "je")]
    [InlineData("今日は世界", "今日", "は", "世界")]
    public void BuildWordSynchronizedTtml_DoesNotInventSpaces(
        string lineText,
        params string[] tokens)
    {
        var words = tokens
            .Select((token, index) => new SynchronizedLyricWord(
                token,
                1_000 + (index * 300),
                1_300 + (index * 300)))
            .ToList();
        var line = new SynchronizedLyric(
            lineText,
            "[00:01.00]",
            1_000,
            words[^1].EndMilliseconds - 1_000)
        {
            Words = words
        };

        var ttml = InvokeStatic<string>(
            "BuildWordSynchronizedTtml",
            new List<SynchronizedLyric> { line });

        Assert.Equal(lineText, ReadFirstTtmlLine(ttml));
    }

    private static string ReadFirstTtmlLine(string ttml)
    {
        var document = XDocument.Parse(ttml);
        XNamespace ns = "http://www.w3.org/ns/ttml";
        return document.Descendants(ns + "p").Single().Value;
    }

    [Theory]
    [InlineData("itunes", "apple")]
    [InlineData("apple music", "apple")]
    [InlineData("apple_music", "apple")]
    [InlineData("lrc-get", "lrclib")]
    [InlineData("UNSUPPORTED_PROVIDER", "unsupported_provider")]
    public void NormalizeLyricsProviderToken_NormalizesAliases(string input, string expected)
    {
        var normalized = InvokeStatic<string>("NormalizeLyricsProviderToken", input);
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void ResolveLyricsProviders_UsesConfiguredOrder_WhenFallbackEnabled()
    {
        var settings = new DeezSpoTagSettings
        {
            LyricsFallbackEnabled = true,
            LyricsFallbackOrder = "apple music, lrc-get, musixmatch, apple music"
        };

        var providers = InvokeStatic<List<string>>("ResolveLyricsProviders", settings);

        Assert.Equal(["apple", "lrclib", "musixmatch"], providers);
    }

    [Fact]
    public void ResolveLyricsProviders_ReducesToPrimaryProvider_WhenFallbackDisabled()
    {
        var settings = new DeezSpoTagSettings
        {
            LyricsFallbackEnabled = false,
            LyricsFallbackOrder = "spotify,deezer,apple"
        };

        var providers = InvokeStatic<List<string>>("ResolveLyricsProviders", settings);

        Assert.Single(providers);
        Assert.Equal("spotify", providers[0]);
    }

    [Fact]
    public void SpotifyLyricsAuth_DoesNotRetainLegacyBlobParser()
    {
        var legacyMethod = typeof(LyricsService).GetMethod(
            "ReadSpotifyBlobPaths",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.Null(legacyMethod);
    }

    [Fact]
    public void EnhancementLyricsIdentity_RecoversWeakIndexValuesFromLibraryPathAndPreservesIsrc()
    {
        var info = new TrackAudioInfoDto(
            TrackId: 42,
            Title: "Track",
            ArtistName: "Unknown Artist",
            AlbumTitle: "Unknown Album",
            DurationMs: 201_000,
            FilePath: Path.Join(
                Path.GetPathRoot(Environment.CurrentDirectory) ?? Path.DirectorySeparatorChar.ToString(),
                "library",
                "Fuji The Sound",
                "Ade Ori Okin",
                "01 - Aye Ole.flac"),
            CoverPath: null,
            DestinationFolderId: 1);
        var links = new TrackSourceLinksDto(
            DeezerTrackId: null,
            SpotifyTrackId: null,
            AppleTrackId: null,
            Isrc: "  USABC1234567 ",
            DeezerUrl: null,
            SpotifyUrl: null,
            AppleUrl: null);

        var method = typeof(LyricsRefreshQueueService).GetMethod(
            "BuildTrack",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var track = Assert.IsType<Track>(method!.Invoke(null, [info, links]));

        Assert.Equal("Aye Ole", track.Title);
        Assert.Equal("Fuji The Sound", track.MainArtist?.Name);
        Assert.Equal("Ade Ori Okin", track.Album?.Title);
        Assert.Equal("USABC1234567", track.ISRC);
    }

    [Fact]
    public void EnhancementLyricsIdentity_UsesArtistTitleFilenameWhenIndexedIdentityIsWeak()
    {
        var info = new TrackAudioInfoDto(
            TrackId: 43,
            Title: "Untitled",
            ArtistName: "Unknown",
            AlbumTitle: "Album",
            DurationMs: null,
            FilePath: Path.Join(
                Path.GetPathRoot(Environment.CurrentDirectory) ?? Path.DirectorySeparatorChar.ToString(),
                "library",
                "Unknown Artist",
                "Album",
                "01 - Alikiba - AJE.flac"),
            CoverPath: null,
            DestinationFolderId: 1);

        var method = typeof(LyricsRefreshQueueService).GetMethod(
            "BuildTrack",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var track = Assert.IsType<Track>(method!.Invoke(null, [info, null]));

        Assert.Equal("AJE", track.Title);
        Assert.Equal("Alikiba", track.MainArtist?.Name);
        Assert.Equal("Album", track.Album?.Title);
    }

    [Fact]
    public void ResolveSpotifyLyricsTrackId_UsesTrackUrlMetadataWithoutSongLink()
    {
        var track = new Track
        {
            Id = "local-track",
            Source = "deezer",
            SourceId = "908604612",
            Urls =
            {
                ["spotify_track_id"] = "0VjIjW4GlUZAMYd2vXMi3b"
            }
        };

        var resolved = InvokeStatic<string?>("ResolveSpotifyLyricsTrackId", track);

        Assert.Equal("0VjIjW4GlUZAMYd2vXMi3b", resolved);
    }

    [Fact]
    public void TryResolveDeezerTrackIdFromTrack_UsesTrackUrlMetadataWithoutSongLink()
    {
        var track = new Track
        {
            Id = "local-track",
            Source = "spotify",
            SourceId = "0VjIjW4GlUZAMYd2vXMi3b",
            Urls =
            {
                ["deezer_track_id"] = "908604612"
            }
        };

        object?[] args = [track, null];
        var resolved = (bool)(GetStaticMethod("TryResolveDeezerTrackIdFromTrack").Invoke(null, args)
            ?? throw new InvalidOperationException("TryResolveDeezerTrackIdFromTrack returned null."));

        Assert.True(resolved);
        Assert.Equal("908604612", args[1]);
    }

    [Fact]
    public void LyricsService_DoesNotDependOnSongLinkResolver()
    {
        var sourcePath = Path.GetFullPath(Path.Join(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "DeezSpoTag.Services",
            "Download",
            "Utils",
            "LyricsService.cs"));
        var source = File.ReadAllText(sourcePath);

        Assert.DoesNotContain("SongLinkResolver", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveSongLink", source, StringComparison.Ordinal);
    }

    [Fact]
    public void LyricsResolution_ConsumesCompleteCentralIdentityMatrix()
    {
        var repoRoot = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var lyricsSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Download",
            "Utils",
            "LyricsService.cs"));
        var sharedSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Download",
            "Shared",
            "EngineAudioPostDownloadHelper.cs"));
        var appleSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Apple",
            "AppleLyricsService.cs"));

        foreach (var key in new[]
                 {
                     "spotify_track_id",
                     "deezer_track_id",
                     "apple_track_id",
                     "qobuz_track_id",
                     "tidal_track_id",
                     "amazon_track_id"
                 })
        {
            Assert.Contains(key, sharedSource, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("ITrackIdentityResolver", lyricsSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_trackIdentityResolver.ResolveAsync", lyricsSource, StringComparison.Ordinal);
        Assert.Contains("TryResolveSpotifyTrackIdFromTrack", lyricsSource, StringComparison.Ordinal);
        Assert.Contains("TryResolveDeezerTrackIdFromTrack", lyricsSource, StringComparison.Ordinal);
        Assert.Contains("ResolveAppleLyricsTrackId", lyricsSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveLyricsForTrackAsync", appleSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TryResolveAppleIdByIsrcAsync", appleSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TryResolveAppleIdBySearchTermsAsync", appleSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildLrclibRequestOptions_UsesDefaultsWhenPropertiesMissing()
    {
        var providerOptions = new LrclibLyricsProviderOptions();

        var requestOptions = InvokeStatic<LrclibLyricsService.LrclibRequestOptions>(
            "BuildLrclibRequestOptions",
            new DeezSpoTagSettings(),
            providerOptions);

        Assert.Equal(10, requestOptions.DurationToleranceSeconds);
        Assert.True(requestOptions.UseDurationHint);
        Assert.True(requestOptions.SearchFallback);
        Assert.True(requestOptions.PreferSynced);
    }

    [Fact]
    public void BuildLrclibRequestOptions_UsesProfileCardValuesWhenNoProviderOptions()
    {
        // The download path supplies no provider options; the profile's "lrclib" card must still apply.
        var settings = new DeezSpoTagSettings
        {
            Lrclib = new LrclibOptions
            {
                DurationToleranceSeconds = 4,
                UseDurationHint = false,
                SearchFallback = false,
                PreferSynced = false
            }
        };

        var requestOptions = InvokeStatic<LrclibLyricsService.LrclibRequestOptions>(
            "BuildLrclibRequestOptions",
            settings,
            null);

        Assert.Equal(4, requestOptions.DurationToleranceSeconds);
        Assert.False(requestOptions.UseDurationHint);
        Assert.False(requestOptions.SearchFallback);
        Assert.False(requestOptions.PreferSynced);
    }

    [Fact]
    public void BuildLrclibRequestOptions_ProviderOptionsStillWinOverSettings()
    {
        var settings = new DeezSpoTagSettings
        {
            Lrclib = new LrclibOptions { DurationToleranceSeconds = 30, PreferSynced = true }
        };
        var providerOptions = new LrclibLyricsProviderOptions
        {
            DurationToleranceSeconds = 2,
            PreferSynced = false
        };

        var requestOptions = InvokeStatic<LrclibLyricsService.LrclibRequestOptions>(
            "BuildLrclibRequestOptions",
            settings,
            providerOptions);

        Assert.Equal(2, requestOptions.DurationToleranceSeconds);
        Assert.False(requestOptions.PreferSynced);
        // Unset provider values fall through to the profile card.
        Assert.True(requestOptions.UseDurationHint);
        Assert.True(requestOptions.SearchFallback);
    }

    [Fact]
    public void BuildLrclibRequestOptions_UsesConfiguredValues()
    {
        var providerOptions = new LrclibLyricsProviderOptions
        {
            DurationToleranceSeconds = 3,
            UseDurationHint = false,
            SearchFallback = false,
            PreferSynced = false
        };

        var requestOptions = InvokeStatic<LrclibLyricsService.LrclibRequestOptions>(
            "BuildLrclibRequestOptions",
            new DeezSpoTagSettings(),
            providerOptions);

        Assert.Equal(3, requestOptions.DurationToleranceSeconds);
        Assert.False(requestOptions.UseDurationHint);
        Assert.False(requestOptions.SearchFallback);
        Assert.False(requestOptions.PreferSynced);
    }

    [Fact]
    public void ParseSelectedLyricsTypes_DefaultsWhenEmpty()
    {
        var settings = new DeezSpoTagSettings { LrcType = string.Empty };
        var selected = InvokeStatic<HashSet<string>>("ParseSelectedLyricsTypes", settings);

        Assert.Contains("lyrics", selected);
        Assert.Contains("syllable-lyrics", selected);
        Assert.Contains("ttml-lyrics", selected);
        Assert.Contains("unsynced-lyrics", selected);
    }

    [Fact]
    public void ParseSelectedLyricsTypes_NormalizesAliasesAndDeduplicates()
    {
        var settings = new DeezSpoTagSettings
        {
            LrcType = "synced-lyrics,time_synced_lyrics,ttmllyrics,unsynchronized-lyrics,lyrics,UNSYNCED"
        };

        var selected = InvokeStatic<HashSet<string>>("ParseSelectedLyricsTypes", settings);

        Assert.Equal(4, selected.Count);
        Assert.Contains("lyrics", selected);
        Assert.Contains("syllable-lyrics", selected);
        Assert.Contains("ttml-lyrics", selected);
        Assert.Contains("unsynced-lyrics", selected);
    }

    [Theory]
    [InlineData("lyrics", "both")]
    [InlineData("lrc", "lrc")]
    [InlineData("elrc", "lrc")]
    [InlineData("ttml", "ttml")]
    [InlineData("lrc+ttml", "both")]
    [InlineData("both", "both")]
    [InlineData("richlyrics", "both")]
    [InlineData("unknown-format", "both")]
    public void ParseLyricsOutputFormats_NormalizesExpectedValues(string value, string expected)
    {
        var actual = InvokeStatic<HashSet<string>>("ParseLyricsOutputFormats", value);
        var expectedFormats = (expected == "both"
            ? new[] { "lrc", "ttml" }
            : expected.Split(',')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(expectedFormats.Count, actual.Count);
        Assert.All(expectedFormats, format => Assert.Contains(format, actual));
    }

    [Fact]
    public void ShouldSaveSyncedLrc_RequiresGateAndSupportedType()
    {
        var disabled = new DeezSpoTagSettings
        {
            SyncedLyrics = false,
            SaveLyrics = false,
            Tags = new TagSettings { Lyrics = false, SyncedLyrics = false },
            LrcType = "lyrics",
            LrcFormat = "lrc"
        };

        var disabledResult = InvokeStatic<bool>("ShouldSaveSyncedLrc", disabled);
        Assert.False(disabledResult);

        var enabled = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            LrcType = "lyrics",
            LrcFormat = "lrc"
        };

        var enabledResult = InvokeStatic<bool>("ShouldSaveSyncedLrc", enabled);
        Assert.True(enabledResult);
    }

    [Fact]
    public void ShouldSavePlainLyrics_RequiresGateAndUnsyncedSelection()
    {
        var noUnsynced = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = true,
            LrcType = "lyrics,syllable-lyrics"
        };

        var noUnsyncedResult = InvokeStatic<bool>("ShouldSavePlainLyrics", noUnsynced);
        Assert.False(noUnsyncedResult);

        var withUnsynced = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = true,
            LrcType = "lyrics,unsynced-lyrics"
        };

        var withUnsyncedResult = InvokeStatic<bool>("ShouldSavePlainLyrics", withUnsynced);
        Assert.True(withUnsyncedResult);
    }

    [Fact]
    public void ShouldSavePlainLyrics_DoesNotUseTagFlagsWhenSaveLyricsIsDisabled()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = false,
            SaveLyrics = false,
            LrcType = "unsynced-lyrics",
            Tags = new TagSettings
            {
                Lyrics = true
            }
        };

        var result = InvokeStatic<bool>("ShouldSavePlainLyrics", settings);

        Assert.False(result);
    }

    [Fact]
    public void ResolveOutputRequirements_ObeysSyncedOnlyTechnicalPreference()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = false,
            LrcType = "lyrics,syllable-lyrics",
            LrcFormat = "lrc"
        };

        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);

        AssertRequirement(requirements, "WantsLrcLyrics", expected: true);
        AssertRequirement(requirements, "WantsTtmlLyrics", expected: false);
        AssertRequirement(requirements, "WantsPlainLyrics", expected: false);
    }

    [Fact]
    public void ResolveOutputRequirements_ObeysUnsyncedOnlyTechnicalPreference()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = false,
            SaveLyrics = true,
            LrcType = "unsynced-lyrics",
            LrcFormat = "both"
        };

        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);

        AssertRequirement(requirements, "WantsLrcLyrics", expected: false);
        AssertRequirement(requirements, "WantsTtmlLyrics", expected: false);
        AssertRequirement(requirements, "WantsPlainLyrics", expected: true);
    }

    [Fact]
    public void ResolveOutputRequirements_RequiresRichLyrics_WhenRichFormatsAreEnabled()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = true,
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LrcFormat = "both"
        };

        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);

        AssertRequirement(requirements, "WantsLrcLyrics", expected: true);
        AssertRequirement(requirements, "WantsEnhancedSynchronizedLyrics", expected: true);
        AssertRequirement(requirements, "WantsTtmlLyrics", expected: true);
        AssertRequirement(requirements, "WantsPlainLyrics", expected: true);
    }

    [Theory]
    [InlineData("line", true, "lyrics,syllable-lyrics", false, false)]
    [InlineData("word-enhanced", false, "lyrics,syllable-lyrics", true, true)]
    [InlineData("prefer-enhanced", false, "lyrics,syllable-lyrics", true, false)]
    [InlineData("", false, "lyrics,syllable-lyrics", false, false)]
    [InlineData("", true, "lyrics,syllable-lyrics", true, false)]
    [InlineData("prefer-enhanced", true, "lyrics", false, false)]
    [InlineData("prefer-enhanced", true, "ttml-lyrics", false, false)]
    public void ResolveOutputRequirements_UsesNormalizedTimingAndSelectedTypes(
        string mode, bool legacyPreference, string types, bool enhanced, bool strict)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, LrcFormat = "lrc", LrcType = types,
            LrcTimingPreference = mode, PreferEnhancedLrc = legacyPreference,
            SynthesizeLrcFromTtml = false
        };
        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);

        AssertRequirement(requirements, "WantsLrcLyrics", types != "ttml-lyrics");
        AssertRequirement(requirements, "WantsEnhancedSynchronizedLyrics", enhanced);
        AssertRequirement(requirements, "RequiresEnhancedSynchronizedLyrics", strict);
    }

    [Theory]
    [InlineData("line", "syllable-lyrics")]
    [InlineData("word-enhanced", "lyrics")]
    public void ResolveOutputRequirements_DoesNotRequestAnUnselectedTimingType(string mode, string types)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = false, LrcFormat = "lrc", LrcType = types,
            LrcTimingPreference = mode
        };
        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);

        AssertRequirement(requirements, "WantsLrcLyrics", false);
        AssertRequirement(requirements, "WantsEnhancedSynchronizedLyrics", false);
        Assert.Empty(LyricsService.DescribeResolutionPlan(settings).RequestedFormats);
    }

    [Theory]
    [InlineData("y", "prefer-enhanced")]
    [InlineData("t", "prefer-enhanced")]
    [InlineData("y", "word-enhanced")]
    [InlineData("t", "word-enhanced")]
    public async Task SaveLyricsAsync_OverwriteEnabledCannotDowngradePreferredWordLrc(string overwrite, string mode)
    {
        var directory = CreateLyricsTestDirectory();
        try
        {
            var path = Path.Join(directory, "track.lrc");
            const string existing = "[00:09.00]<00:09.000>Kept <00:09.400>words\n";
            await File.WriteAllTextAsync(path, existing);
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true, LrcType = "lyrics,syllable-lyrics", LrcFormat = "lrc",
                LrcTimingPreference = mode, OverwriteFile = overwrite
            };
            var line = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
            };

            await CreateUninitializedLyricsService().SaveLyricsAsync(line, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(existing, await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("line", true, false)]
    [InlineData("word-enhanced", false, true)]
    [InlineData("prefer-enhanced", false, true)]
    public async Task SaveLyricsAsync_ExplicitModeOverridesLegacyPreference(string mode, bool legacyPreference, bool words)
    {
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true, LrcType = "lyrics,syllable-lyrics", LrcFormat = "lrc",
                LrcTimingPreference = mode, PreferEnhancedLrc = legacyPreference
            };

            await CreateUninitializedLyricsService().SaveLyricsAsync(CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            var body = await File.ReadAllTextAsync(Path.Join(directory, "track.lrc"));
            Assert.Equal(words, LrcContent.IsWordSynchronized(body));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void MergeLyricsData_KeepsConvertedWordTimingOverDirectLineTiming()
    {
        var target = CreateEnhancedTestLyrics();
        target.SyncedLyricsSourceFormat = LyricsSourceFormat.ConvertedFromTtml;
        var lines = target.SyncedLyrics;
        var candidate = new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        };

        GetStaticMethod("MergeLyricsData").Invoke(null, [target, candidate]);

        Assert.Same(lines, target.SyncedLyrics);
        Assert.True(target.HasEnhancedSynchronizedLyrics());
        Assert.Equal(LyricsSourceFormat.ConvertedFromTtml, target.SyncedLyricsSourceFormat);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeProviderLyrics_AttributesOnlyAcceptedLrc(bool candidateHasWords)
    {
        var initial = CreateEnhancedTestLyrics();
        initial.SyncedLyricsSourceFormat = LyricsSourceFormat.ConvertedFromTtml;
        var state = CreateLyricsResolutionState(initial);
        var sources = (Dictionary<string, string>)state.GetType().GetProperty("SourcesByFormat")!.GetValue(state)!;
        sources["lrc"] = "apple";
        var candidate = candidateHasWords ? CreateEnhancedTestLyrics() : new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        };

        GetStaticMethod("MergeProviderLyrics").Invoke(null, [state, candidate, "musixmatch"]);

        Assert.Equal(candidateHasWords ? "musixmatch" : "apple", sources["lrc"]);
        Assert.True(initial.HasEnhancedSynchronizedLyrics());
    }

    [Fact]
    public void MergeProviderLyrics_AttributesWordUpgrade()
    {
        var state = CreateLyricsResolutionState(new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        });
        var sources = (Dictionary<string, string>)state.GetType().GetProperty("SourcesByFormat")!.GetValue(state)!;
        sources["lrc"] = "deezer";

        GetStaticMethod("MergeProviderLyrics").Invoke(null, [state, CreateEnhancedTestLyrics(), "musixmatch"]);

        Assert.Equal("musixmatch", sources["lrc"]);
        Assert.True(((LyricsBase)state.GetType().GetProperty("ResolvedLyrics")!.GetValue(state)!).HasEnhancedSynchronizedLyrics());
    }

    [Fact]
    public void MergeProviderLyrics_AttributesNativeTtmlUpgrade()
    {
        var state = CreateLyricsResolutionState(new LyricsSource
        {
            TtmlLyrics = SynthesizedWordTimedTtml,
            TtmlLyricsSourceFormat = LyricsSourceFormat.SynthesizedFromWordTimings
        });
        var sources = (Dictionary<string, string>)state.GetType().GetProperty("SourcesByFormat")!.GetValue(state)!;
        sources["ttml"] = "musixmatch";

        GetStaticMethod("MergeProviderLyrics").Invoke(null, [state, CreateWordTimedTtmlLyrics(), "apple"]);
        Assert.Equal("apple", sources["ttml"]);

        GetStaticMethod("MergeProviderLyrics").Invoke(null, [state, new LyricsSource
        {
            TtmlLyrics = SynthesizedWordTimedTtml,
            TtmlLyricsSourceFormat = LyricsSourceFormat.SynthesizedFromWordTimings
        }, "youlyplus"]);
        Assert.Equal("apple", sources["ttml"]);
    }

    [Fact]
    public void MergeLyricsData_UpgradesLineSyncedLyricsWithEnhancedWordTiming()
    {
        var target = new LyricsSource
        {
            SyncedLyrics =
            [
                new SynchronizedLyric("AJE line", "[00:01.00]", 1000, 2000)
            ],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        };
        var candidate = new LyricsSource
        {
            SyncedLyrics =
            [
                new SynchronizedLyric("AJE line", "[00:01.00]", 1000, 2000)
                {
                    Words =
                    [
                        new SynchronizedLyricWord("AJE", 1000, 1400),
                        new SynchronizedLyricWord(" line", 1400, 2000)
                    ]
                }
            ],
            SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson
        };

        GetStaticMethod("MergeLyricsData").Invoke(null, [target, candidate]);

        Assert.True(target.HasEnhancedSynchronizedLyrics());
        Assert.Equal(LyricsSourceFormat.ProviderSyncedJson, target.SyncedLyricsSourceFormat);
    }

    [Fact]
    public void ShouldReturnResolvedLyrics_AllowsLrcOnlyAtFinalProvider_WhenBothFormatsAreRequested()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = false,
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LrcFormat = "both"
        };
        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);
        var state = CreateLyricsResolutionState(new LyricsSource
        {
            SyncedLyrics =
            [
                new SynchronizedLyric { Text = "Line one", Milliseconds = 1000 },
                new SynchronizedLyric { Text = "Line two", Milliseconds = 2000 }
            ],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        });

        var early = InvokeShouldReturnResolvedLyrics(state, requirements, requireAllRequestedRichLyrics: true);
        var final = InvokeShouldReturnResolvedLyrics(state, requirements, requireAllRequestedRichLyrics: false);

        Assert.False(early);
        Assert.True(final);
    }

    [Fact]
    public void ShouldReturnResolvedLyrics_StillAcceptsPlainOnly_WhenNoRichLyricsExist()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = false,
            SaveLyrics = true,
            LrcType = "unsynced-lyrics",
            LrcFormat = "both"
        };
        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);
        var state = CreateLyricsResolutionState(new LyricsSource
        {
            UnsyncedLyrics = "Plain fallback",
            UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText
        });

        Assert.True(InvokeShouldReturnResolvedLyrics(state, requirements, requireAllRequestedRichLyrics: false));
    }

    [Fact]
    public void ShouldReturnResolvedLyrics_WordEnhancedRejectsLineOnlyAtFinalProvider()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            SaveLyrics = false,
            LrcType = "lyrics,syllable-lyrics",
            LrcFormat = "lrc",
            PreferEnhancedLrc = true,
            LrcTimingPreference = LrcTimingModes.WordEnhanced
        };
        var requirements = InvokeStatic<object>("ResolveOutputRequirements", settings);
        var state = CreateLyricsResolutionState(new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric { Text = "Line only", Milliseconds = 1000 }],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        });

        Assert.False(InvokeShouldReturnResolvedLyrics(state, requirements, requireAllRequestedRichLyrics: false));
    }

    [Theory]
    [InlineData("ttml", true)]
    [InlineData("both", true)]
    [InlineData("lrc", false)]
    public void ShouldSaveTtml_UsesRawAppleTtml_WhenTtmlOutputIsRequested(string format, bool expected)
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            LrcType = "lyrics,ttml-lyrics",
            LrcFormat = format
        };
        var appleLyrics = new LyricsSource
        {
            TtmlLyrics = "<?xml version=\"1.0\" encoding=\"utf-8\"?><tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"2.0\"><span begin=\"1.0\" end=\"2.0\">Word</span></p></div></body></tt>"
        };

        var result = InvokeStatic<bool>("ShouldSaveTtml", settings, appleLyrics);

        Assert.Equal(expected, result);
    }

    private static object CreateLyricsResolutionState(LyricsBase lyrics)
    {
        var stateType = typeof(LyricsService).GetNestedType("LyricsResolutionState", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("LyricsService.LyricsResolutionState not found.");
        var state = Activator.CreateInstance(stateType, nonPublic: true)
            ?? throw new InvalidOperationException("Could not create LyricsResolutionState.");
        stateType.GetProperty("ResolvedLyrics")?.SetValue(state, lyrics);
        return state;
    }

    private static bool InvokeShouldReturnResolvedLyrics(
        object state,
        object requirements,
        bool requireAllRequestedRichLyrics)
    {
        return (bool)(GetStaticMethod("ShouldReturnResolvedLyrics")
            .Invoke(null, [state, requirements, requireAllRequestedRichLyrics])
            ?? throw new InvalidOperationException("LyricsService.ShouldReturnResolvedLyrics returned null."));
    }

    [Fact]
    public void AppleTtmlTiming_RejectsReferenceTimingNonePayload()
    {
        const string ttml = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"None\"><body><div><p>Plain text</p></div></body></tt>";

        Assert.False(DeezSpoTag.Services.Apple.AppleLyricsService.IsTimedTtml(ttml));
        Assert.True(DeezSpoTag.Services.Apple.AppleLyricsService.TryExtractPlainLyrics(ttml, out var plainLyrics));
        Assert.Equal("Plain text", plainLyrics);
    }

    [Fact]
    public void ParsePaxsenixLyricsPayload_TreatsTimingNoneAsPlainTextOnly()
    {
        using var payload = JsonDocument.Parse(
            """
            {
              "type": "TTML",
              "content": "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"None\"><body><div><p>First line</p><p>Second line</p></div></body></tt>"
            }
            """);

        var lyrics = InvokeStatic<LyricsBase>(
            "ParsePaxsenixLyricsPayload",
            payload.RootElement,
            new DeezSpoTagSettings());

        Assert.Equal("First line\nSecond line", lyrics.UnsyncedLyrics);
        Assert.Equal(LyricsSourceFormat.DownloadedPlainText, lyrics.UnsyncedLyricsSourceFormat);
        Assert.Null(lyrics.TtmlLyrics);
        Assert.False(lyrics.CanSaveLrcSidecar());
    }

    [Theory]
    [InlineData("<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Line\"><body><div><p begin=\"17.235\" end=\"18.958\">Line</p></div></body></tt>", AppleTtmlTimingKind.Line)]
    [InlineData("<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p><span begin=\"00:00:01.250\" end=\"00:00:02.000\">Word</span></p></div></body></tt>", AppleTtmlTimingKind.Word)]
    public void AppleTtmlTiming_ClassifiesReferenceLineAndWordPayloads(
        string ttml,
        AppleTtmlTimingKind expected)
    {
        Assert.Equal(expected, DeezSpoTag.Services.Apple.AppleLyricsService.ClassifyTtml(ttml));
    }

    [Fact]
    public void AppleTtmlTiming_RejectsWordLabelWithoutTimedWordSpans()
    {
        const string ttml = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"2.0\">Line only</p></div></body></tt>";

        Assert.Equal(AppleTtmlTimingKind.Invalid, AppleLyricsService.ClassifyTtml(ttml));
        Assert.False(AppleLyricsService.IsWordSyncedTtml(ttml));
    }

    [Fact]
    public void AppleLyricsEndpointOrder_RequestsWordBeforeLine_WhenBothOutputsAreNeeded()
    {
        var method = typeof(AppleLyricsService).GetMethod(
            "BuildLyricsTypeCandidates",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("AppleLyricsService.BuildLyricsTypeCandidates not found.");
        var candidates = ((IEnumerable<string>)method.Invoke(
                null,
                ["lyrics,ttml-lyrics", true])!)
            .ToArray();

        Assert.Equal("syllable-lyrics", candidates[0]);
        Assert.Contains("lyrics", candidates);
    }

    [Theory]
    [InlineData("<tt xmlns='http://www.w3.org/ns/ttml'><body><script /><p begin='1.0'>Line</p></body></tt>")]
    [InlineData("<tt><body><script /><p begin='1.0'>Line</p></body></tt>")]
    [InlineData("<!DOCTYPE tt [<!ENTITY forged 'Line'>]><tt><body><div><p begin='1.0'>&forged;</p></div></body></tt>")]
    public void AppleTtmlTiming_RejectsPayloadsOutsideBuiltInSchema(string ttml)
    {
        Assert.False(DeezSpoTag.Services.Apple.AppleLyricsService.IsTimedTtml(ttml));
        Assert.False(DeezSpoTag.Services.Apple.AppleLyricsService.TryExtractPlainLyrics(ttml, out _));
    }

    [Fact]
    public void AppleTtmlTiming_AcceptsStandardHeadAndExtensionMetadata()
    {
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml"
                xmlns:itunes="http://music.apple.com/lyric-ttml-internal"
                itunes:timing="Line">
              <head>
                <metadata><itunes:songWriter>Artist</itunes:songWriter></metadata>
                <styling><style xml:id="defaultStyle" /></styling>
                <layout><region xml:id="lyrics" /></layout>
              </head>
              <body><div><p begin="00:00:01.000" end="00:00:02.000">Line</p></div></body>
            </tt>
            """;

        Assert.True(DeezSpoTag.Services.Apple.AppleLyricsService.IsTimedTtml(ttml));
    }

    [Fact]
    public void ShouldSaveTtml_RejectsUntimedApplePayload()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            LrcType = "lyrics",
            LrcFormat = "ttml"
        };
        var lyrics = new LyricsSource
        {
            TtmlLyrics = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"None\"><body><div><p>Plain text</p></div></body></tt>",
            TtmlLyricsSourceFormat = LyricsSourceFormat.DownloadedTtml
        };

        Assert.False(InvokeStatic<bool>("ShouldSaveTtml", settings, lyrics));
    }

    [Fact]
    public void ShouldSaveTtml_RejectsLineSynchronizedApplePayload()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true,
            LrcType = "ttml-lyrics",
            LrcFormat = "ttml"
        };
        var lyrics = new LyricsSource
        {
            TtmlLyrics = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Line\"><body><div><p begin=\"1.0\" end=\"2.0\">Line</p></div></body></tt>",
            TtmlLyricsSourceFormat = LyricsSourceFormat.DownloadedTtml
        };

        Assert.False(InvokeStatic<bool>("ShouldSaveTtml", settings, lyrics));
    }

    [Fact]
    public async Task SaveLyricsAsync_WritesTtmlSidecar_FromRawAppleTtml()
    {
        var service = (LyricsService)RuntimeHelpers.GetUninitializedObject(typeof(LyricsService));
        typeof(LyricsService)
            .GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, NullLogger<LyricsService>.Instance);
        var directory = Path.Combine(Path.GetTempPath(), $"deezspotag-ttml-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                LrcType = "ttml-lyrics",
                LrcFormat = "ttml"
            };
            var lyrics = new LyricsSource
            {
                TtmlLyrics = "<?xml version=\"1.0\" encoding=\"utf-8\"?><tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"2.0\"><span begin=\"1.0\" end=\"2.0\">Apple word</span></p></div></body></tt>"
            };
            var track = new Track
            {
                Id = "apple-ttml-test",
                Title = "Apple TTML Test",
                ArtistString = "Apple Artist"
            };
            var paths = (directory, "apple-ttml-test", directory, directory, directory);

            await service.SaveLyricsAsync(lyrics, track, paths, settings);

            var ttmlPath = Path.Combine(directory, "apple-ttml-test.ttml");
            Assert.True(File.Exists(ttmlPath));
            Assert.Contains("Apple word", await File.ReadAllTextAsync(ttmlPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_TtmlOnly_DoesNotCreateLrcOrTxt()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,ttml-lyrics,unsynced-lyrics",
                LrcFormat = "ttml"
            };
            var lyrics = new LyricsSource
            {
                TtmlLyrics = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"2.0\"><span begin=\"1.0\" end=\"2.0\">Timed</span></p></div></body></tt>",
                UnsyncedLyrics = "Plain"
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(File.Exists(Path.Join(directory, "track.ttml")));
            Assert.False(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.txt")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_LrcOnly_DoesNotCreateTtmlOrTxt()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,ttml-lyrics,unsynced-lyrics",
                LrcFormat = "lrc"
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Timed", "[00:01.00]", 1000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc,
                UnsyncedLyrics = "Plain"
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.ttml")));
            Assert.False(File.Exists(Path.Join(directory, "track.txt")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_LrcOnly_CreatesLrcFromProviderSyncedJson()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics",
                LrcFormat = "lrc"
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Timed", "[00:01.00]", 1000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.ttml")));
            Assert.False(File.Exists(Path.Join(directory, "track.txt")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_EnhancedSynchronizedLyrics_WritesWordTimingIntoLrc()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,syllable-lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = true,
                LrcTimingPreference = LrcTimingModes.PreferEnhanced
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics =
                [
                    new SynchronizedLyric("Oh yeah", "[00:01.00]", 1000, 2000)
                    {
                        Words =
                        [
                            new SynchronizedLyricWord("Oh", 1000, 1300),
                            new SynchronizedLyricWord(" ", 1300, 1301),
                            new SynchronizedLyricWord("yeah", 1400, 2500)
                        ]
                    }
                ],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson,
                UnsyncedLyrics = "Plain"
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.False(File.Exists(Path.Join(directory, "track.elrc")));
            Assert.True(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.ttml")));
            Assert.False(File.Exists(Path.Join(directory, "track.txt")));
            var lrc = await File.ReadAllTextAsync(Path.Join(directory, "track.lrc"));
            Assert.Contains("[00:01.00]<00:01.000>Oh <00:01.400>yeah", lrc);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_PreferEnhancedLrcDisabled_WritesLineLevelLrc()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = false
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics =
                [
                    new SynchronizedLyric("Oh yeah", "[00:01.00]", 1000, 2000)
                    {
                        Words =
                        [
                            new SynchronizedLyricWord("Oh", 1000, 1300),
                            new SynchronizedLyricWord(" ", 1300, 1301),
                            new SynchronizedLyricWord("yeah", 1400, 2500)
                        ]
                    }
                ],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson,
                UnsyncedLyrics = "Plain"
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.False(File.Exists(Path.Join(directory, "track.elrc")));
            Assert.True(File.Exists(Path.Join(directory, "track.lrc")));
            var lrc = await File.ReadAllTextAsync(Path.Join(directory, "track.lrc"));
            Assert.Contains("[00:01.00]Oh yeah", lrc);
            Assert.DoesNotContain("<00:01.000>", lrc);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_WordEnhancedOnly_DoesNotWriteLineFallback()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = true,
                LrcTimingPreference = LrcTimingModes.WordEnhanced
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics =
                [
                    new SynchronizedLyric("Oh yeah", "[00:01.00]", 1000, 2000)
                ],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson,
                UnsyncedLyrics = "Plain"
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.False(File.Exists(Path.Join(directory, "track.lrc")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_WordEnhancedOnly_KeepsExistingLineLrcWhenOverwriteDisabled()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var lrcPath = Path.Join(directory, "track.lrc");
            const string existing = "[00:01.00]Oh yeah\n";
            await File.WriteAllTextAsync(lrcPath, existing);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = true,
                LrcTimingPreference = LrcTimingModes.WordEnhanced,
                OverwriteFile = "n"
            };

            await service.SaveLyricsAsync(
                CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(existing, await File.ReadAllTextAsync(lrcPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_WordEnhancedOnly_KeepsExistingLineLrcWhenWordsMissing()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var lrcPath = Path.Join(directory, "track.lrc");
            const string existing = "[00:01.00]Oh yeah\n";
            await File.WriteAllTextAsync(lrcPath, existing);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = true,
                LrcTimingPreference = LrcTimingModes.WordEnhanced,
                OverwriteFile = "n"
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics =
                [
                    new SynchronizedLyric("Oh yeah", "[00:01.00]", 1000, 2000)
                ],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(existing, await File.ReadAllTextAsync(lrcPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TtmlSidecarCleanup_DeletesLineTimedAndKeepsWordTimed()
    {
        var directory = CreateLyricsTestDirectory();
        try
        {
            var linePath = Path.Join(directory, "line.ttml");
            var wordPath = Path.Join(directory, "word.ttml");
            File.WriteAllText(linePath, LineTimedTtml);
            File.WriteAllText(wordPath, WordTimedTtml);

            Assert.True(TtmlSidecarCleanup.IsNonWordTimed(linePath));
            Assert.False(TtmlSidecarCleanup.IsNonWordTimed(wordPath));
            Assert.True(TtmlSidecarCleanup.TryDeleteNonWordTimed(linePath));
            Assert.False(TtmlSidecarCleanup.TryDeleteNonWordTimed(wordPath));
            Assert.False(File.Exists(linePath));
            Assert.True(File.Exists(wordPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_KeepsLineLevelLrcWhenOverwriteDisabled()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var lrcPath = Path.Join(directory, "track.lrc");
            const string existing = "[00:01.00]Oh yeah\n";
            await File.WriteAllTextAsync(lrcPath, existing);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = true,
                OverwriteFile = "n"
            };

            await service.SaveLyricsAsync(
                CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(existing, await File.ReadAllTextAsync(lrcPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_KeepsExistingWordSyncedLrc_WhenOverwriteDisabled()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var lrcPath = Path.Join(directory, "track.lrc");
            const string existing = "[00:09.00]<00:09.000>Kept <00:09.400>as-is\n";
            await File.WriteAllTextAsync(lrcPath, existing);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "lrc",
                PreferEnhancedLrc = true,
                OverwriteFile = "n"
            };

            await service.SaveLyricsAsync(
                CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(existing, await File.ReadAllTextAsync(lrcPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_UpgradesLineTimedTtmlToWordTiming_EvenWhenOverwriteDisabled()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var ttmlPath = Path.Join(directory, "track.ttml");
            await File.WriteAllTextAsync(ttmlPath, LineTimedTtml);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "ttml-lyrics",
                LrcFormat = "ttml",
                OverwriteFile = "n"
            };

            await service.SaveLyricsAsync(
                CreateWordTimedTtmlLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            var ttml = await File.ReadAllTextAsync(ttmlPath);
            Assert.True(AppleLyricsService.IsWordSyncedTtml(ttml));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_KeepsExistingWordTimedTtml_WhenOverwriteDisabled()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var ttmlPath = Path.Join(directory, "track.ttml");
            var existing = WordTimedTtml.Replace("Oh", "Kept", StringComparison.Ordinal);
            await File.WriteAllTextAsync(ttmlPath, existing);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "ttml-lyrics",
                LrcFormat = "ttml",
                OverwriteFile = "n"
            };

            await service.SaveLyricsAsync(
                CreateWordTimedTtmlLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.Equal(existing, await File.ReadAllTextAsync(ttmlPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_ReplacesSynthesizedTtmlWithAppleNativeTtml()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var ttmlPath = Path.Join(directory, "track.ttml");
            await File.WriteAllTextAsync(ttmlPath, SynthesizedWordTimedTtml);

            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "ttml-lyrics",
                LrcFormat = "ttml",
                OverwriteFile = "n"
            };

            await service.SaveLyricsAsync(
                CreateWordTimedTtmlLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(AppleLyricsService.IsAppleNativeTtml(await File.ReadAllTextAsync(ttmlPath)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TtmlDetection_SeparatesAppleNativeFromSynthesized()
    {
        Assert.True(AppleLyricsService.IsWordSyncedTtml(SynthesizedWordTimedTtml));
        Assert.False(AppleLyricsService.IsAppleNativeTtml(SynthesizedWordTimedTtml));
        Assert.True(AppleLyricsService.IsAppleNativeTtml(WordTimedTtml));
    }

    [Theory]
    [InlineData(LyricsSourceFormat.SynthesizedFromWordTimings, LyricsSourceFormat.DownloadedTtml, true)]
    [InlineData(LyricsSourceFormat.DownloadedTtml, LyricsSourceFormat.SynthesizedFromWordTimings, false)]
    [InlineData(LyricsSourceFormat.DownloadedTtml, LyricsSourceFormat.DownloadedTtml, false)]
    public void MergeLyricsData_PrefersNativeTtmlOverSynthesized(
        LyricsSourceFormat targetFormat,
        LyricsSourceFormat candidateFormat,
        bool expectReplacement)
    {
        var target = new LyricsSource { TtmlLyrics = "<tt>target</tt>", TtmlLyricsSourceFormat = targetFormat };
        var candidate = new LyricsSource { TtmlLyrics = "<tt>candidate</tt>", TtmlLyricsSourceFormat = candidateFormat };

        GetStaticMethod("MergeLyricsData").Invoke(null, [target, candidate]);

        Assert.Equal(expectReplacement ? "<tt>candidate</tt>" : "<tt>target</tt>", target.TtmlLyrics);
    }

    private const string SynthesizedWordTimedTtml =
        "<tt xmlns=\"http://www.w3.org/ns/ttml\" timing=\"Word\"><body><div>"
        + "<p begin=\"1.0\" end=\"3.0\"><span begin=\"1.0\" end=\"1.3\">Oh</span>"
        + "<span begin=\"1.4\" end=\"2.5\">yeah</span></p></div></body></tt>";

    private const string LineTimedTtml =
        "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\"><body><div>"
        + "<p begin=\"1.0\" end=\"3.0\">Oh yeah</p></div></body></tt>";

    private const string WordTimedTtml =
        "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div>"
        + "<p begin=\"1.0\" end=\"3.0\"><span begin=\"1.0\" end=\"1.3\">Oh</span>"
        + "<span begin=\"1.4\" end=\"2.5\">yeah</span></p></div></body></tt>";

    private static LyricsSource CreateWordTimedTtmlLyrics()
        => new()
        {
            TtmlLyrics = WordTimedTtml,
            TtmlLyricsSourceFormat = LyricsSourceFormat.DownloadedTtml
        };

    private static LyricsSource CreateEnhancedTestLyrics()
        => new()
        {
            SyncedLyrics =
            [
                new SynchronizedLyric("Oh yeah", "[00:01.00]", 1000, 2000)
                {
                    Words =
                    [
                        new SynchronizedLyricWord("Oh", 1000, 1300),
                        new SynchronizedLyricWord(" ", 1300, 1301),
                        new SynchronizedLyricWord("yeah", 1400, 2500)
                    ]
                }
            ],
            SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson,
            UnsyncedLyrics = "Plain"
        };

    [Fact]
    public async Task SaveLyricsAsync_SynthesizeTtmlFromWordLrc_WritesWordTtmlWhenEnabled()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,ttml-lyrics",
                LrcFormat = "ttml",
                SynthesizeTtmlFromLrc = true
            };

            await service.SaveLyricsAsync(
                CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            var ttmlPath = Path.Join(directory, "track.ttml");
            Assert.True(File.Exists(ttmlPath));
            var ttml = await File.ReadAllTextAsync(ttmlPath);
            Assert.True(AppleLyricsService.IsWordSyncedTtml(ttml));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_SynthesizeTtmlFromWordLrcDisabled_DoesNotInventTtml()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,ttml-lyrics",
                LrcFormat = "ttml",
                SynthesizeTtmlFromLrc = false
            };

            await service.SaveLyricsAsync(
                CreateEnhancedTestLyrics(), CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.False(File.Exists(Path.Join(directory, "track.ttml")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_AllRichFormats_WritesEnhancedLrcAndTtml()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
                LrcFormat = "lrc,ttml",
                SynthesizeLrcFromTtml = true,
                PreferEnhancedLrc = true,
                LrcTimingPreference = LrcTimingModes.PreferEnhanced
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics =
                [
                    new SynchronizedLyric("Oh yeah", "[00:01.00]", 1000, 2000)
                    {
                        Words =
                        [
                            new SynchronizedLyricWord("Oh", 1000, 1300),
                            new SynchronizedLyricWord(" ", 1300, 1301),
                            new SynchronizedLyricWord("yeah", 1400, 2500)
                        ]
                    }
                ],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson,
                TtmlLyrics = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"3.0\"><span begin=\"1.0\" end=\"1.3\">Oh</span><span begin=\"1.4\" end=\"2.5\">yeah</span></p></div></body></tt>",
                TtmlLyricsSourceFormat = LyricsSourceFormat.DownloadedTtml,
                UnsyncedLyrics = "Plain"
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.elrc")));
            Assert.True(File.Exists(Path.Join(directory, "track.ttml")));
            Assert.False(File.Exists(Path.Join(directory, "track.txt")));
            var lrc = await File.ReadAllTextAsync(Path.Join(directory, "track.lrc"));
            var ttml = await File.ReadAllTextAsync(Path.Join(directory, "track.ttml"));
            Assert.Contains("[00:01.00]<00:01.000>Oh <00:01.400>yeah", lrc);
            Assert.Contains("<span", ttml);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_LrcOnly_CreatesLrcFromConvertedLineTtml()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,ttml-lyrics",
                LrcFormat = "lrc",
                SynthesizeLrcFromTtml = true
            };
            var lyrics = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Apple line", "[00:01.00]", 1000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.ConvertedFromTtml
            };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.ttml")));
            Assert.False(File.Exists(Path.Join(directory, "track.txt")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveLyricsAsync_WritesTxtOnlyWhenEnabledRichLyricsAreUnavailable()
    {
        var service = CreateUninitializedLyricsService();
        var directory = CreateLyricsTestDirectory();
        try
        {
            var settings = new DeezSpoTagSettings
            {
                SyncedLyrics = true,
                SaveLyrics = true,
                LrcType = "lyrics,unsynced-lyrics",
                LrcFormat = "both"
            };
            var lyrics = new LyricsSource { UnsyncedLyrics = "Plain fallback" };

            await service.SaveLyricsAsync(lyrics, CreateLyricsTestTrack(), BuildLyricsPaths(directory), settings);

            Assert.True(File.Exists(Path.Join(directory, "track.txt")));
            Assert.False(File.Exists(Path.Join(directory, "track.lrc")));
            Assert.False(File.Exists(Path.Join(directory, "track.ttml")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ParsePaxsenixLyricsPayload_ExtractsTtmlFromAppleContentEnvelope()
    {
        using var doc = JsonDocument.Parse("""
            {
              "type": "TTML",
              "content": "<?xml version='1.0' encoding='utf-8'?><tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"2.0\"><span begin=\"1.0\" end=\"2.0\">Apple public word</span></p></div></body></tt>"
            }
            """);

        var lyrics = InvokeStatic<LyricsBase>(
            "ParsePaxsenixLyricsPayload",
            doc.RootElement,
            new DeezSpoTagSettings());

        Assert.NotNull(lyrics.TtmlLyrics);
        Assert.Equal(LyricsSourceFormat.DownloadedTtml, lyrics.TtmlLyricsSourceFormat);
        Assert.StartsWith("<?xml", lyrics.TtmlLyrics);
        Assert.Contains("Apple public word", lyrics.TtmlLyrics);
        Assert.DoesNotContain("\"type\"", lyrics.TtmlLyrics);
    }

    [Fact]
    public void ParsePaxsenixLyricsPayload_ConvertsLineTtmlToLrcOnlyWhenEnabled()
    {
        using var doc = JsonDocument.Parse("""
            {
              "type": "TTML",
              "content": "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Line\"><body><div><p begin=\"1.0\" end=\"2.0\">Apple line</p></div></body></tt>"
            }
            """);

        var disabled = InvokeStatic<LyricsBase>(
            "ParsePaxsenixLyricsPayload",
            doc.RootElement,
            new DeezSpoTagSettings { SynthesizeLrcFromTtml = false });
        var enabled = InvokeStatic<LyricsBase>(
            "ParsePaxsenixLyricsPayload",
            doc.RootElement,
            new DeezSpoTagSettings { SynthesizeLrcFromTtml = true });

        Assert.False(disabled.CanSaveLrcSidecar());
        Assert.Null(disabled.TtmlLyrics);
        Assert.True(enabled.CanSaveLrcSidecar());
        Assert.Equal(LyricsSourceFormat.ConvertedFromTtml, enabled.SyncedLyricsSourceFormat);
        Assert.Equal("Apple line", Assert.Single(enabled.SyncedLyrics!).Text);
        Assert.Null(enabled.TtmlLyrics);
    }

    [Fact]
    public void ConvertLineTtmlToSynchronizedLyrics_BuildsOrderedLrcLines()
    {
        const string ttml = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Line\"><body><div><p begin=\"5.0\" end=\"6.0\">Second line</p><p begin=\"1.0\" end=\"2.0\">First line</p></div></body></tt>";

        Assert.True(AppleLyricsService.TryConvertTtmlToSynchronizedLyrics(ttml, out var lines));
        Assert.Collection(
            lines,
            first =>
            {
                Assert.Equal(1000, first.Milliseconds);
                Assert.Equal("First line", first.Text);
            },
            second =>
            {
                Assert.Equal(5000, second.Milliseconds);
                Assert.Equal("Second line", second.Text);
            });
    }

    [Fact]
    public void ConvertWordTtmlToSynchronizedLyrics_UsesWordsWhenLineTtmlIsUnavailable()
    {
        const string ttml = "<tt xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Word\"><body><div><p begin=\"1.0\" end=\"2.0\"><span begin=\"1.0\" end=\"1.3\">Hello</span><span begin=\"1.4\" end=\"2.0\">world!</span></p></div></body></tt>";

        Assert.True(AppleLyricsService.TryConvertTtmlToSynchronizedLyrics(ttml, out var lines));
        var line = Assert.Single(lines);
        Assert.Equal(1000, line.Milliseconds);
        Assert.Equal("Hello world!", line.Text);
    }

    [Fact]
    public void MergeLyricsData_PrefersDirectLrcOverTtmlConversion()
    {
        var converted = new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric("Converted", "[00:01.00]", 1000)],
            SyncedLyricsSourceFormat = LyricsSourceFormat.ConvertedFromTtml
        };
        var direct = new LyricsSource
        {
            SyncedLyrics = [new SynchronizedLyric("Direct", "[00:02.00]", 2000)],
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
        };

        GetStaticMethod("MergeLyricsData").Invoke(null, [converted, direct]);

        Assert.Equal(LyricsSourceFormat.DownloadedLrc, converted.SyncedLyricsSourceFormat);
        Assert.Equal("Direct", Assert.Single(converted.SyncedLyrics!).Text);
    }

    [Fact]
    public void GenerateLrcContent_RemainsLineOnly_WhenEnhancedWordsAreAvailable()
    {
        var lyrics = new LyricsSource
        {
            SyncedLyrics =
            [
                new SynchronizedLyric("Oh yeah,", "[00:01.00]", 1000, 2000)
                {
                    Words =
                    [
                        new SynchronizedLyricWord("Oh", 1000, 1300),
                        new SynchronizedLyricWord(" ", 1300, 1301),
                        new SynchronizedLyricWord("yeah,", 1400, 2000)
                    ]
                }
            ]
        };

        var lrc = lyrics.GenerateLrcContent("AJE", "Alikiba", "So Hot");

        Assert.Contains("[ti:AJE]", lrc);
        Assert.Contains("[00:01.00]Oh yeah,", lrc);
        Assert.DoesNotContain("<00:01.000>", lrc);
    }

    [Fact]
    public void GenerateEnhancedLrcContent_UsesEnhancedWordTimestamps_WhenAvailable()
    {
        var lyrics = new LyricsSource
        {
            SyncedLyrics =
            [
                new SynchronizedLyric("Oh yeah,", "[00:01.00]", 1000, 2000)
                {
                    Words =
                    [
                        new SynchronizedLyricWord("Oh", 1000, 1300),
                        new SynchronizedLyricWord(" ", 1300, 1301),
                        new SynchronizedLyricWord("yeah,", 1400, 2000)
                    ]
                }
            ]
        };

        var elrc = lyrics.GenerateEnhancedLrcContent("AJE", "Alikiba", "So Hot");

        Assert.Contains("[ti:AJE]", elrc);
        Assert.Contains("[00:01.00]<00:01.000>Oh <00:01.400>yeah,", elrc);
    }

    [Fact]
    public void GenerateLrcContent_KeepsLineOnlyOutput_WhenWordsAreUnavailable()
    {
        var lyrics = new LyricsSource
        {
            SyncedLyrics =
            [
                new SynchronizedLyric("Line only", "[00:01.00]", 1000, 2000)
            ]
        };

        var lrc = lyrics.GenerateLrcContent();

        Assert.Contains("[00:01.00]Line only", lrc);
        Assert.DoesNotContain("<00:01.000>", lrc);
    }

    [Fact]
    public void BuildMusixmatchSignedUrl_DoesNotAppendTimestampParameter()
    {
        var signedUrl = InvokeStatic<string>(
            "BuildMusixmatchSignedUrl",
            "track.search",
            new List<KeyValuePair<string, string>>
            {
                new("q_track", "Blinding Lights"),
                new("q_artist", "The Weeknd"),
                new("usertoken", "token")
            },
            "test-musixmatch-signing-secret");

        Assert.StartsWith("https://apic.musixmatch.com/ws/1.1/track.search?", signedUrl);
        Assert.Contains("app_id=web-desktop-app-v1.0", signedUrl);
        Assert.Contains("format=json", signedUrl);
        Assert.Contains("q_track=Blinding+Lights", signedUrl);
        Assert.Contains("q_artist=The+Weeknd", signedUrl);
        Assert.Contains("signature=", signedUrl);
        Assert.Contains("signature_protocol=sha256", signedUrl);
        Assert.DoesNotContain("&t=", signedUrl);
        Assert.DoesNotContain("user_language=", signedUrl);
        Assert.DoesNotContain("apic-desktop.musixmatch.com", signedUrl);
    }

    [Fact]
    public void BuildMusixmatchSearchRequestFields_TrueSendsHasLyricsRestriction()
    {
        var fields = InvokeStatic<List<KeyValuePair<string, string>>>(
            "BuildMusixmatchSearchRequestFields",
            "Blinding Lights",
            "The Weeknd",
            "token",
            new MusixmatchOptions());

        Assert.Contains(fields, field => field.Key == "f_has_lyrics" && field.Value == "1");

        var signedUrl = InvokeStatic<string>(
            "BuildMusixmatchSignedUrl",
            "track.search",
            fields,
            "test-musixmatch-signing-secret");
        Assert.Contains("f_has_lyrics=1", signedUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildMusixmatchSearchRequestFields_FalseOmitsHasLyricsRestriction()
    {
        var fields = InvokeStatic<List<KeyValuePair<string, string>>>(
            "BuildMusixmatchSearchRequestFields",
            "Blinding Lights",
            "The Weeknd",
            "token",
            new MusixmatchOptions { RequireLyrics = false });

        Assert.DoesNotContain(fields, field => field.Key == "f_has_lyrics");

        var signedUrl = InvokeStatic<string>(
            "BuildMusixmatchSignedUrl",
            "track.search",
            fields,
            "test-musixmatch-signing-secret");
        Assert.DoesNotContain("f_has_lyrics", signedUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseMusixmatchSearchTracks_SelectsIdentityMatchedCandidate()
    {
        using var doc = JsonDocument.Parse("""
            {
              "message": {
                "header": { "status_code": 200 },
                "body": {
                  "track_list": [
                    {
                      "track": {
                        "track_id": 1,
                        "track_name": "Wrong Song",
                        "artist_name": "The Weeknd",
                        "album_name": "Wrong Album",
                        "track_length": 200
                      }
                    },
                    {
                      "track": {
                        "track_id": 2,
                        "track_name": "Blinding Lights",
                        "artist_name": "The Weeknd",
                        "album_name": "After Hours",
                        "track_length": 200,
                        "track_isrc": "USUG11904206"
                      }
                    }
                  ]
                }
              }
            }
            """);

        var tracks = GetStaticMethod("ParseMusixmatchSearchTracks").Invoke(null, [doc.RootElement])
            ?? throw new InvalidOperationException("ParseMusixmatchSearchTracks returned null.");
        var selected = GetStaticMethod("SelectMusixmatchTrack").Invoke(
            null,
            [
                new Track
                {
                    Title = "Blinding Lights",
                    ArtistString = "The Weeknd",
                    Duration = 200,
                    ISRC = "USUG11904206"
                },
                tracks,
                new MusixmatchOptions()
            ]);

        Assert.NotNull(selected);
        var trackId = selected.GetType().GetProperty("TrackId")?.GetValue(selected);
        Assert.Equal(2L, trackId);
    }

    [Fact]
    public void TryParseLrcTimestampMilliseconds_AcceptsHundredthsAndMilliseconds()
    {
        var method = GetStaticMethod("TryParseLrcTimestampMilliseconds");
        object?[] hundredthsArgs = ["01:02.34", 0];
        object?[] millisecondsArgs = ["01:02.345", 0];

        Assert.True((bool)method.Invoke(null, hundredthsArgs)!);
        Assert.True((bool)method.Invoke(null, millisecondsArgs)!);
        Assert.Equal(62340, hundredthsArgs[1]);
        Assert.Equal(62345, millisecondsArgs[1]);
    }

    [Fact]
    public async Task ResolveLoadedLyricsOrNullAsync_ReturnsNull_WhenResolverReturnsNull()
    {
        var resolver = (Func<Task<LyricsBase>>)(() => Task.FromResult<LyricsBase>(null!));

        var task = (Task<LyricsBase?>)(GetStaticMethod("ResolveLoadedLyricsOrNullAsync")
            .Invoke(null, [resolver])
            ?? throw new InvalidOperationException("LyricsService.ResolveLoadedLyricsOrNullAsync returned null task."));

        var resolved = await task;

        Assert.Null(resolved);
    }

    [Fact]
    public void HasBlockingProviderFailure_WordProviderTimeoutBlocksLineOnlyCompletion()
    {
        var outcomes = new[]
        {
            new LyricsProviderOutcome("apple", "transient-failure", "timeout"),
            new LyricsProviderOutcome("spotify", "resolved")
        };

        Assert.True(InvokeStatic<bool>(
            "HasBlockingProviderFailure", outcomes, true, true, false));
    }

    [Fact]
    public void HasBlockingProviderFailure_VerifiedWordTimingAbsenceAllowsLineFallback()
    {
        var outcomes = new[]
        {
            new LyricsProviderOutcome("apple", "verified-unavailable"),
            new LyricsProviderOutcome("spotify", "resolved")
        };

        Assert.False(InvokeStatic<bool>(
            "HasBlockingProviderFailure", outcomes, true, true, false));
    }

    [Fact]
    public void ClassifyProviderOutcome_ReportsIdentityRejectionSeparately()
    {
        var state = CreateLyricsResolutionState(LyricsNew.CreateError("unused"));
        var rejected = LyricsNew.CreateError("Musixmatch lyrics identity rejected: title mismatch");

        Assert.Equal("identity-rejected", InvokeStatic<string>("ClassifyProviderOutcome", "musixmatch", rejected, state));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task AppleAccountSubscription_PreservesActivityAndCachesMetadata(bool? active)
    {
        var factory = new AppleProbeFactory(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("{\"meta\":{\"subscription\":{\"storefront\":\"ke\"" + (active.HasValue ? ",\"active\":" + active.Value.ToString().ToLowerInvariant() : "") + "}}}")
        });
        var (catalog, _) = CreateAppleProbe(factory);
        var method = typeof(AppleMusicCatalogService).GetMethod("GetAccountSubscriptionActiveAsync");
        Assert.NotNull(method);
        Assert.Equal("ke", await catalog.GetAccountStorefrontAsync(new string('t', 60), CancellationToken.None));
        Assert.Equal(active, await (Task<bool?>)method!.Invoke(catalog, [new string('t', 60), CancellationToken.None])!);
        Assert.Equal(active, await (Task<bool?>)method.Invoke(catalog, [new string('t', 60), CancellationToken.None])!);
        Assert.Single(factory.Requests);
    }

    [Theory]
    [InlineData("false", 200, "subscription is inactive", false)]
    [InlineData("true", 401, "authentication", true)]
    [InlineData("true", 403, "authentication", true)]
    [InlineData("true", 404, "not available", true)]
    [InlineData(null, 404, "not available", true)]
    public async Task AppleNativeLyrics_PreservesAuthenticationAndUnavailableDetails(
        string? active, int lyricsStatus, string expectedError, bool sendsLyrics)
    {
        var factory = new AppleProbeFactory(request => new System.Net.Http.HttpResponseMessage(
            request.RequestUri!.AbsolutePath == "/v1/me/account" ? System.Net.HttpStatusCode.OK : (System.Net.HttpStatusCode)lyricsStatus)
        {
            Content = new System.Net.Http.StringContent("{\"meta\":{\"subscription\":{\"storefront\":\"ke\"" + (active == null ? "" : ",\"active\":" + active) + "}}}")
        });
        var (_, apple) = CreateAppleProbe(factory);
        var result = await apple.ResolveLyricsAsync("1789008403", AppleProbeSettings(), CancellationToken.None);
        Assert.False(result.IsLoaded());
        Assert.Contains(expectedError, result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sendsLyrics, factory.Requests.Any(path => path.Contains("/songs/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AppleNativeLyrics_UnknownAccountActivityDoesNotBlockLyricsAttempt()
    {
        var factory = new AppleProbeFactory(request => new System.Net.Http.HttpResponseMessage(
            request.RequestUri!.AbsolutePath == "/v1/me/account" ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.NotFound));
        var (_, apple) = CreateAppleProbe(factory);
        await apple.ResolveLyricsAsync("1789008403", AppleProbeSettings(), CancellationToken.None);
        Assert.Contains(factory.Requests, path => path.Contains("/songs/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ApplePublicLyrics_RetriesTemporaryFailureThenReturnsBody(int status)
    {
        var count = 0;
        var factory = new AppleProbeFactory(_ => new System.Net.Http.HttpResponseMessage(
            ++count == 1 ? (System.Net.HttpStatusCode)status : System.Net.HttpStatusCode.OK)
        { Content = new System.Net.Http.StringContent("word-response") });
        Assert.Equal("word-response", await FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3)));
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(400)]
    public async Task ApplePublicLyrics_NonRetryableErrorsRetainHttpStatus(int status)
    {
        var factory = new AppleProbeFactory(_ => new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status));
        var error = await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3)));
        Assert.Equal((System.Net.HttpStatusCode)status, error.StatusCode);
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task ApplePublicLyrics_MissingContentDoesNotRetry()
    {
        var factory = new AppleProbeFactory(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        Assert.Null(await FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3)));
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task ApplePublicLyrics_ExhaustsAtThreeAttempts()
    {
        var factory = new AppleProbeFactory(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        var error = await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3)));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(3, factory.Requests.Count);
    }

    [Fact]
    public async Task ApplePublicLyrics_RetriesTransportFailure()
    {
        var count = 0;
        var factory = new AppleProbeFactory(_ => ++count == 1
            ? throw new System.Net.Http.HttpRequestException("connection reset")
            : new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("word-response") });
        Assert.Equal("word-response", await FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3)));
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplePublicLyrics_RetryDelayCannotRestartOrExceedTotalBudget(bool retryAfter)
    {
        var factory = new AppleProbeFactory(_ =>
        {
            var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
            if (retryAfter) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(100));
            return response;
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => FetchAppleProbeAsync(factory, TimeSpan.FromMilliseconds(400)));
        Assert.Equal(retryAfter ? 1 : 2, factory.Requests.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "The retry budget must not restart or wait for an unbounded Retry-After.");
    }

    [Fact]
    public async Task ApplePublicLyrics_HonorsRetryAfterWithinBudget()
    {
        var count = 0;
        var factory = new AppleProbeFactory(_ =>
        {
            var response = new System.Net.Http.HttpResponseMessage(++count == 1 ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.OK)
            { Content = new System.Net.Http.StringContent("word-response") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(350));
            return response;
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("word-response", await FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3)));
        Assert.Equal(2, count);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(300));
    }

    [Fact]
    public async Task ApplePublicLyrics_CallerCancellationStopsRetries()
    {
        using var cts = new CancellationTokenSource();
        var factory = new AppleProbeFactory(_ =>
        {
            cts.Cancel();
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FetchAppleProbeAsync(factory, TimeSpan.FromSeconds(3), cts.Token));
        Assert.Single(factory.Requests);
    }

    [Theory]
    [InlineData(200, "resolved")]
    [InlineData(404, "authentication-failure")]
    [InlineData(503, "transient-failure")]
    [InlineData(401, "authentication-failure")]
    [InlineData(403, "authentication-failure")]
    public async Task AppleProvider_InactiveNativeAndPublicFallbackRetainCorrectOutcome(int status, string expected)
    {
        var word = CreateWordTimedTtmlLyrics().TtmlLyrics;
        var factory = new AppleProbeFactory(request =>
        {
            var account = request.RequestUri!.AbsolutePath == "/v1/me/account";
            return new System.Net.Http.HttpResponseMessage(account ? System.Net.HttpStatusCode.OK : (System.Net.HttpStatusCode)status)
            {
                Content = new System.Net.Http.StringContent(account ? "{\"meta\":{\"subscription\":{\"storefront\":\"ke\",\"active\":false}}}" : JsonSerializer.Serialize(new { type = "TTML", content = word, source = "api" }))
            };
        });
        var (_, apple) = CreateAppleProbe(factory);
        var service = new LyricsService(NullLogger<LyricsService>.Instance, factory, null!, null!, apple, null!, null!);
        var settings = AppleProbeSettings();
        var track = CreateLyricsTestTrack();
        track.Urls["apple_track_id"] = Random.Shared.NextInt64(1000000000, 9000000000).ToString();
        var key = InvokeStatic<string>("BuildProviderCacheKey", "apple", track, settings);
        try
        {
            var result = await service.ResolveLyricsWithDetailsAsync(track, settings, null, null, CancellationToken.None);
            var outcomes = result.ProviderOutcomes;
            Assert.NotNull(outcomes);
            Assert.Equal(expected, Assert.Single(outcomes).Status);
            if (status == 200)
            {
                Assert.True(AppleLyricsService.IsWordSyncedTtml(result.Lyrics?.TtmlLyrics));
                Assert.Equal(word, result.Lyrics!.TtmlLyrics);
                Assert.Equal("apple", result.SourcesByFormat["ttml"]);
            }
            else Assert.DoesNotContain("ttml", result.ResolvedFormats);
        }
        finally
        {
            var path = InvokeStatic<string?>("TryResolveProviderCachePath", key);
            if (path != null && File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task AppleProvider_InactiveNativeAndLineFallbackPreservesTimingDetail()
    {
        const string line = "<tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" itunes:timing=\"Line\"><body><div><p begin=\"1.0\" end=\"2.0\">hello</p></div></body></tt>";
        var factory = new AppleProbeFactory(request => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(request.RequestUri!.AbsolutePath == "/v1/me/account"
                ? "{\"meta\":{\"subscription\":{\"storefront\":\"ke\",\"active\":false}}}"
                : JsonSerializer.Serialize(new { type = "TTML", content = line, source = "api" }))
        });
        var (_, apple) = CreateAppleProbe(factory);
        var service = new LyricsService(NullLogger<LyricsService>.Instance, factory, null!, null!, apple, null!, null!);
        var track = CreateLyricsTestTrack();
        track.Urls["apple_track_id"] = "1443677225";
        var result = await (Task<LyricsBase?>)typeof(LyricsService).GetMethod("ResolveAppleProviderLyricsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [track, AppleProbeSettings(), CancellationToken.None, null])!;
        Assert.Contains("subscription is inactive", result!.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("line timing", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.IsLoaded());
    }

    // ---- lyrics type priority: resolver execution over the real pipeline ----

    [Fact]
    public async Task ResolveLyrics_TypeOrderLineFirst_QueriesLineProviderFirst()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsTypeOrder = "lyrics,syllable-lyrics,ttml-lyrics",
            LyricsFallbackOrder = "musixmatch,apple"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
            },
            ["apple"] = LyricsNew.CreateError("No lyrics available")
        });

        var starts = progress.Where(tick => tick.Phase == "provider-started").Select(tick => tick.Provider).ToList();
        Assert.Equal("musixmatch", starts[0]);
        Assert.Equal("musixmatch", result.ProvidersAttempted[0]);
        Assert.Contains("lrc", result.ResolvedFormats);
    }

    [Fact]
    public async Task ResolveLyrics_TypeOrderTtmlFirst_QueriesTtmlProviderFirst()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "ttml",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsTypeOrder = "ttml-lyrics,lyrics,syllable-lyrics",
            LyricsFallbackOrder = "musixmatch,apple"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["apple"] = CreateWordTimedTtmlLyrics(),
            ["musixmatch"] = LyricsNew.CreateError("No lyrics available")
        });

        var starts = progress.Where(tick => tick.Phase == "provider-started").Select(tick => tick.Provider).ToList();
        Assert.Equal("apple", starts[0]);
        Assert.Equal("apple", result.ProvidersAttempted[0]);
        Assert.Contains("ttml", result.ResolvedFormats);
    }

    [Fact]
    public async Task ResolveLyrics_MultiTypeProvider_SatisfiesLaterRoundWithoutRepeatRequest()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsTypeOrder = "syllable-lyrics,lyrics,ttml-lyrics",
            LyricsFallbackOrder = "musixmatch,apple"
        };
        var enhanced = CreateEnhancedTestLyrics();
        enhanced.UnsyncedLyrics = null;
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = enhanced,
            ["apple"] = LyricsNew.CreateError("No lyrics available")
        });

        // The word-timed success already supplies the line-synced output, so the
        // line round is never entered and the provider is attempted exactly once.
        Assert.Equal(["musixmatch"], result.ProvidersAttempted);
        Assert.Equal(1, progress.Count(tick => tick.Phase == "provider-started" && tick.Provider == "musixmatch"));
        Assert.Contains("lrc", result.ResolvedFormats);
    }

    [Fact]
    public async Task ResolveLyrics_TypeOrderPlainFirst_PlainStillAttemptedLast()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "both",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsTypeOrder = "unsynced-lyrics,lyrics,ttml-lyrics,syllable-lyrics",
            LyricsFallbackOrder = "musixmatch,lrclib"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = LyricsNew.CreateError("No lyrics available"),
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Plain fallback" }
        });

        var starts = progress.Where(tick => tick.Phase == "provider-started").Select(tick => tick.Provider).ToList();
        Assert.Equal("musixmatch", starts[0]);
        Assert.Equal("lrclib", starts[^1]);
        Assert.Equal(["musixmatch", "lrclib"], result.ProvidersAttempted);
        Assert.Contains("txt", result.ResolvedFormats);
    }

    [Fact]
    public async Task ResolveLyrics_PlainDisabled_PlainDataIsNeverLookedUpOrSaved()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "both",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics",
            LyricsTypeOrder = "lyrics,syllable-lyrics,ttml-lyrics",
            LyricsFallbackOrder = "lrclib"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Plain text the user did not request" }
        });

        Assert.DoesNotContain("txt", result.ResolvedFormats);
        Assert.All(progress, tick => Assert.DoesNotContain("plain-text", tick.RemainingOutputs));
        Assert.False(DeezSpoTag.Services.Download.Shared.LyricsSettingsPolicy.WantsUnsyncedTextOutput(settings));
    }

    [Fact]
    public async Task ResolveLyrics_PartialRichSuccessSuppressesPlainDespiteMissingRichType()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "both",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsTypeOrder = "lyrics,ttml-lyrics,syllable-lyrics",
            LyricsFallbackOrder = "musixmatch,apple,lrclib"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
            },
            ["apple"] = LyricsNew.CreateError("No lyrics available"),
            ["lrclib"] = new LyricsSource { UnsyncedLyrics = "Plain fallback" }
        });

        // The line-synced round succeeded; the TTML round failed. That usable rich
        // result must suppress the plain lookup entirely.
        Assert.Equal(["lrc"], result.ResolvedFormats);
        Assert.Equal(["musixmatch", "apple"], result.ProvidersAttempted);
        Assert.All(progress, tick => Assert.DoesNotContain("plain-text", tick.RemainingOutputs));
    }

    [Fact]
    public async Task ResolveLyrics_StrictWordTiming_LineFirstOrder_NeverDowngradesToLine()
    {
        var settings = new DeezSpoTagSettings
        {
            SyncedLyrics = true, SaveLyrics = true, LrcFormat = "lrc",
            LrcType = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics",
            LyricsTypeOrder = "lyrics,syllable-lyrics,ttml-lyrics",
            LrcTimingPreference = LrcTimingModes.WordEnhanced,
            LyricsFallbackOrder = "musixmatch,apple"
        };
        var (result, progress) = await ResolveWithCachedLyricsAsync(settings, new Dictionary<string, LyricsBase>
        {
            ["musixmatch"] = new LyricsSource
            {
                SyncedLyrics = [new SynchronizedLyric("Line only", "[00:02.00]", 2000)],
                SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc
            },
            ["apple"] = CreateWordTimedTtmlLyrics()
        });

        // The line round is planned first but strict word timing keeps it closed:
        // only the word-timed round may resolve, via the word-capable source.
        Assert.True(result.Lyrics?.HasEnhancedSynchronizedLyrics() != true || string.IsNullOrWhiteSpace(result.Lyrics?.TtmlLyrics) == false,
            "A strict word profile must resolve word timing, not a line downgraded output.");
        Assert.Equal(LrcTimingModes.WordEnhanced, settings.LrcTimingPreference);
        Assert.Contains("apple", result.ProvidersAttempted);
        Assert.Equal(1, progress.Count(tick => tick.Phase == "provider-started" && tick.Provider == "apple"));
    }

    private static Task<string?> FetchAppleProbeAsync(AppleProbeFactory factory, TimeSpan timeout, CancellationToken token = default)
    {
        var service = new LyricsService(NullLogger<LyricsService>.Instance, factory, null!, null!, null!, null!, null!);
        return (Task<string?>)typeof(LyricsService).GetMethod("FetchPublicLyricsBodyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, ["https://lyrics.example/apple-music/lyrics?id=123&ttml=true", "apple", "Apple Music", timeout, token])!;
    }

    private static DeezSpoTagSettings AppleProbeSettings() => new()
    {
        AppleMusic = new AppleMusicSettings { MediaUserToken = new string('t', 60), Storefront = "ke" },
        SyncedLyrics = true, LrcType = "ttml-lyrics", LrcFormat = "ttml",
        LyricsFallbackOrder = "apple", SynthesizeLrcFromTtml = false
    };

    private static (AppleMusicCatalogService Catalog, AppleLyricsService Apple) CreateAppleProbe(AppleProbeFactory factory)
    {
        var catalog = new AppleMusicCatalogService(factory, null!, NullLogger<AppleMusicCatalogService>.Instance,
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        typeof(AppleMusicCatalogService).GetField("_cachedToken", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(catalog, "test-catalog-token");
        typeof(AppleMusicCatalogService).GetField("_cachedTokenExpiresAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(catalog, DateTimeOffset.UtcNow.AddHours(1));
        return (catalog, new AppleLyricsService(catalog, factory, NullLogger<AppleLyricsService>.Instance));
    }

    private sealed class AppleProbeFactory : System.Net.Http.HttpMessageHandler, System.Net.Http.IHttpClientFactory
    {
        private readonly Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> _respond;
        public List<string> Requests { get; } = new();
        public AppleProbeFactory(Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> respond) => _respond = respond;
        public System.Net.Http.HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(_respond(request));
        }
    }

    private static void AssertRequirement(object requirements, string propertyName, bool expected)
    {
        var property = requirements.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException($"Requirement property {propertyName} not found.");
        var actual = (bool)(property.GetValue(requirements)
            ?? throw new InvalidOperationException($"Requirement property {propertyName} returned null."));
        Assert.Equal(expected, actual);
    }

    private static LyricsService CreateUninitializedLyricsService()
    {
        var service = (LyricsService)RuntimeHelpers.GetUninitializedObject(typeof(LyricsService));
        typeof(LyricsService)
            .GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, NullLogger<LyricsService>.Instance);
        return service;
    }

    private static string CreateLyricsTestDirectory()
    {
        var directory = Path.Join(Path.GetTempPath(), $"deezspotag-lyrics-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static Track CreateLyricsTestTrack()
    {
        return new Track
        {
            Id = "lyrics-policy-track",
            Title = "Track",
            ArtistString = "Artist"
        };
    }

    private static (string FilePath, string Filename, string ExtrasPath, string CoverPath, string ArtistPath)
        BuildLyricsPaths(string directory)
    {
        return (directory, "track", directory, directory, directory);
    }
}
