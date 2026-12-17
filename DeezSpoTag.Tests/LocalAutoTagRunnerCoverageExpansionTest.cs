using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class LocalAutoTagRunnerCoverageExpansionTest
{
    private static readonly string[] DeezerSpotifyPlatforms = ["deezer", "spotify"];

    private static readonly Type AutoTagRunnerConfigType =
        typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("LocalAutoTagRunner.AutoTagRunnerConfig not found.");

    private static readonly Type LyricsRequestFlagsType =
        typeof(LocalAutoTagRunner).GetNestedType("LyricsRequestFlags", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("LocalAutoTagRunner.LyricsRequestFlags not found.");

    private static MethodInfo RunnerMethod(string name, params Type[] parameterTypes)
    {
        var method = parameterTypes.Length == 0
            ? typeof(LocalAutoTagRunner).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
            : typeof(LocalAutoTagRunner).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, parameterTypes);
        return method ?? throw new InvalidOperationException($"LocalAutoTagRunner.{name} not found.");
    }

    private static T InvokeStatic<T>(string methodName, params object?[] args)
    {
        var methods = typeof(LocalAutoTagRunner).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Concat(typeof(LocalAutoTagRunner).Assembly.GetTypes()
                .Where(type => type.Name == typeof(LocalAutoTagRunner).Name && type != typeof(LocalAutoTagRunner))
                .SelectMany(type => type.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)))
            .Where(method => method.Name == methodName && method.GetParameters().Length == args.Length)
            .ToArray();
        var method = methods.FirstOrDefault(candidate =>
        {
            var parameters = candidate.GetParameters();
            for (var index = 0; index < parameters.Length; index++)
            {
                var argument = args[index];
                if (argument is null) continue;
                var expected = parameters[index].ParameterType;
                if (!expected.IsInstanceOfType(argument) && !(expected.IsGenericType && argument.GetType().IsGenericType))
                {
                    return false;
                }
            }
            return true;
        }) ?? throw new InvalidOperationException($"LocalAutoTagRunner.{methodName} not found.");
        return (T)(method.Invoke(null, args)
            ?? throw new InvalidOperationException($"LocalAutoTagRunner.{methodName} returned null."));
    }

    private static object CreateRunnerConfig(
        List<string>? tags = null,
        List<string>? targetFiles = null,
        bool includeSubfolders = true,
        List<string>? platforms = null,
        string? manualReleasePreference = null,
        long? manualDestinationFolderId = null)
    {
        var config = Activator.CreateInstance(AutoTagRunnerConfigType)
            ?? throw new InvalidOperationException("Failed to instantiate AutoTagRunnerConfig.");

        AutoTagRunnerConfigType.GetProperty("Tags")!.SetValue(config, tags ?? new List<string>());
        AutoTagRunnerConfigType.GetProperty("TargetFiles")!.SetValue(config, targetFiles);
        AutoTagRunnerConfigType.GetProperty("IncludeSubfolders")!.SetValue(config, includeSubfolders);
        AutoTagRunnerConfigType.GetProperty("Platforms")!.SetValue(config, platforms ?? new List<string>());
        AutoTagRunnerConfigType.GetProperty("ManualReleasePreference")!.SetValue(config, manualReleasePreference);
        AutoTagRunnerConfigType.GetProperty("ManualDestinationFolderId")!.SetValue(config, manualDestinationFolderId);
        return config;
    }

    private static (bool WantsSynced, bool WantsUnsynced, bool WantsTtml) ApplyLyricsPreferenceGate(
        DeezSpoTagSettings settings,
        bool wantsSynced,
        bool wantsUnsynced,
        bool wantsTtml)
    {
        var flags = Activator.CreateInstance(
            LyricsRequestFlagsType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [wantsSynced, wantsUnsynced, wantsTtml],
            culture: null)
            ?? throw new InvalidOperationException("Failed to instantiate LyricsRequestFlags.");
        var result = RunnerMethod("ApplyLyricsPreferenceGate").Invoke(null, [settings, flags])
            ?? throw new InvalidOperationException("ApplyLyricsPreferenceGate returned null.");

        return (
            (bool)LyricsRequestFlagsType.GetProperty("WantsSynced")!.GetValue(result)!,
            (bool)LyricsRequestFlagsType.GetProperty("WantsUnsynced")!.GetValue(result)!,
            (bool)LyricsRequestFlagsType.GetProperty("WantsTtml")!.GetValue(result)!);
    }

    [Fact]
    public void ParseLyricsTypeSelection_NormalizesAliases()
    {
        var selected = InvokeStatic<HashSet<string>>(
            "ParseLyricsTypeSelection",
            "synced-lyrics, time_synced_lyrics, ttmllyrics, unsynced");

        Assert.Contains("lyrics", selected);
        Assert.Contains("syllable-lyrics", selected);
        Assert.Contains("ttml-lyrics", selected);
        Assert.Contains("unsynced-lyrics", selected);
    }

    [Fact]
    public void ParseLyricsTypeSelection_UsesDefaultSet_WhenRawIsOnlySeparators()
    {
        var selected = InvokeStatic<HashSet<string>>("ParseLyricsTypeSelection", ", , ,");

        Assert.Contains("lyrics", selected);
        Assert.Contains("syllable-lyrics", selected);
        Assert.Contains("ttml-lyrics", selected);
        Assert.Contains("unsynced-lyrics", selected);
    }

    [Fact]
    public void NormalizeLyricsFormat_MapsKnownValuesAndDefaultsToBoth()
    {
        Assert.Equal("lrc", InvokeStatic<string>("NormalizeLyricsFormat", "LRC"));
        Assert.Equal("lrc", InvokeStatic<string>("NormalizeLyricsFormat", "elrc"));
        Assert.Equal("ttml", InvokeStatic<string>("NormalizeLyricsFormat", " ttml "));
        Assert.Equal("both", InvokeStatic<string>("NormalizeLyricsFormat", "both"));
        Assert.Equal("both", InvokeStatic<string>("NormalizeLyricsFormat", "richlyrics"));
        Assert.Equal("both", InvokeStatic<string>("NormalizeLyricsFormat", "unknown"));
    }

    [Fact]
    public void ApplyLyricsPreferenceGate_DisablesAllRequestsWhenLyricsTogglesOff()
    {
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = false,
            SyncedLyrics = false,
            Tags = new TagSettings
            {
                Lyrics = false,
                SyncedLyrics = false
            }
        };

        var result = ApplyLyricsPreferenceGate(settings, true, true, true);

        Assert.False(result.WantsSynced);
        Assert.False(result.WantsUnsynced);
        Assert.False(result.WantsTtml);
    }

    [Fact]
    public void ApplyLyricsPreferenceGate_DoesNotUseTagFlagsAsBypassWhenLyricsTogglesOff()
    {
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = false,
            SyncedLyrics = false,
            Tags = new TagSettings
            {
                Lyrics = true,
                SyncedLyrics = true
            }
        };

        var result = ApplyLyricsPreferenceGate(settings, true, true, true);

        Assert.False(result.WantsSynced);
        Assert.False(result.WantsUnsynced);
        Assert.False(result.WantsTtml);
    }

    [Fact]
    public void ApplyLyricsPreferenceGate_HonorsLrcOnlyFormatAndSyncedType()
    {
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "synced-lyrics",
            LrcFormat = "lrc"
        };

        var result = ApplyLyricsPreferenceGate(settings, true, true, true);

        Assert.True(result.WantsSynced);
        Assert.False(result.WantsUnsynced);
        Assert.False(result.WantsTtml);
    }

    [Fact]
    public void ApplyLyricsPreferenceGate_AllowsTtmlOnlyWhenTtmlTypeAndOutputAreSelected()
    {
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "ttml-lyrics",
            LrcFormat = "ttml"
        };

        var result = ApplyLyricsPreferenceGate(settings, true, true, true);

        Assert.False(result.WantsSynced);
        Assert.False(result.WantsUnsynced);
        Assert.True(result.WantsTtml);
    }

    [Fact]
    public void ShouldRequestAnyLyrics_ReturnsFalseWhenRequestedTypesDoNotPermitSyncedOrTtml()
    {
        var config = CreateRunnerConfig(tags: new List<string> { "syncedLyrics", "ttmlLyrics" });
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "unsynced-lyrics",
            LrcFormat = "ttml"
        };

        var shouldRequest = InvokeStatic<bool>("ShouldRequestAnyLyrics", config, settings);

        Assert.False(shouldRequest);
    }

    [Fact]
    public void ShouldRequestAnyLyrics_AllowsAnyFlowWhenLyricsTagsAreRequested()
    {
        var config = CreateRunnerConfig(tags: new List<string> { "syncedLyrics" });
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "synced-lyrics",
            LrcFormat = "lrc"
        };

        var shouldLookup = InvokeStatic<bool>("ShouldRequestAnyLyrics", config, settings);

        Assert.True(shouldLookup);
    }

    [Fact]
    public void ShouldRequestAnyLyrics_AllowsExplicitManualEnrichment()
    {
        var config = CreateRunnerConfig(
            tags: new List<string> { "syncedLyrics" },
            manualReleasePreference: "album",
            manualDestinationFolderId: 1);
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "synced-lyrics",
            LrcFormat = "lrc"
        };

        var shouldLookup = InvokeStatic<bool>("ShouldRequestAnyLyrics", config, settings);

        Assert.True(shouldLookup);
    }

    [Theory]
    [InlineData("SHAZAM_URL")]
    [InlineData("SHAZAM_TRACK_ID")]
    [InlineData("SHAZAM_SPOTIFY_URL")]
    [InlineData("SHAZAM_MATCH_STRATEGY")]
    [InlineData("SHAZAM_TITLE_SIMILARITY")]
    [InlineData("SHAZAM_ARTIST_SIMILARITY")]
    [InlineData("SHAZAM_DURATION_DIFF_SECONDS")]
    public void ShazamIdentityAndMatchScores_AreNotPersistedAsOtherTags(string key)
    {
        Assert.True(InvokeStatic<bool>("IsNonPersistedOtherRawKey", key));
        Assert.False(InvokeStatic<bool>("ShouldPersistOtherRawKey", key));
    }

    [Fact]
    public void VerifyOtherTagsPersisted_AcceptsShazamOnlyExtrasWithoutAFileWrite()
    {
        var track = new AutoTagTrack
        {
            Title = "No Brainer",
            Artists = ["DJ Khaled"],
            Other = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["SHAZAM_URL"] = ["https://www.shazam.com/track/1"],
                ["SHAZAM_TRACK_ID"] = ["1"],
                ["SHAZAM_MATCH_STRATEGY"] = ["FINGERPRINT"],
                ["SHAZAM_TITLE_SIMILARITY"] = ["0.940"]
            }
        };

        var persisted = InvokeStatic<bool>("VerifyOtherTagsPersisted", null, ".m4a", track);

        Assert.True(persisted);
    }

    [Fact]
    public void OtherTagsPersistenceFailure_DoesNotFailTheFile()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("ShouldPersistOtherRawKey(pair.Key)", source, StringComparison.Ordinal);
        Assert.Contains("expectedRawTags.Count == 0", source, StringComparison.Ordinal);
        Assert.Contains("IsNonPersistedOtherRawKey(kvp.Key)", source, StringComparison.Ordinal);
        Assert.Contains("persistenceFailures.Remove(SupportedTag.OtherTags)", source, StringComparison.Ordinal);
        Assert.Contains("extra tags were not persisted; identity tags were kept", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AtmosLookup_UsesShazamStereoIsrcAndKeepsFileIsrc()
    {
        var source = new AutoTagAudioInfo
        {
            Title = "No Brainer",
            Artist = "DJ Khaled",
            Isrc = "ATMOSISRC001",
            Tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["SHAZAM_ISRC"] = ["USUM71806679"]
            }
        };

        var lookup = (AutoTagAudioInfo)RunnerMethod(
            "CreateCatalogLookupInfo",
            typeof(bool),
            typeof(AutoTagAudioInfo)).Invoke(null, [true, source])!;
        Assert.Equal("USUM71806679", lookup.Isrc);
        Assert.Equal("ATMOSISRC001", source.Isrc);

        var incoming = new AutoTagTrack { Title = "No Brainer", Artists = ["DJ Khaled"], Isrc = "USUM71806679" };
        RunnerMethod(
            "PreserveAtmosFileIsrc",
            typeof(bool),
            typeof(AutoTagAudioInfo),
            typeof(AutoTagTrack)).Invoke(null, [true, source, incoming]);
        Assert.Equal("ATMOSISRC001", incoming.Isrc);
    }

    [Fact]
    public void LyricsLookupEntryPoints_FollowRequestedLyricsTags()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("if (ShouldRequestAnyLyrics(context.Plan.Config, context.Plan.Settings))", source, StringComparison.Ordinal);
        Assert.Contains("var wantsAppleLyrics = ShouldRequestAnyLyrics(config, settings);", source, StringComparison.Ordinal);
        Assert.Contains("var enableLyrics = ShouldRequestAnyLyrics(context.Config, context.Settings);", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ShouldPopulateLyrics", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ReadEnhancementLyricsWork", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveTargetFiles_OnlyKeepsInScopeSupportedNonAnimatedFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-runner-{Guid.NewGuid():N}");
        var outside = Path.Combine(Path.GetTempPath(), $"autotag-outside-{Guid.NewGuid():N}.flac");
        Directory.CreateDirectory(root);
        try
        {
            var valid = Path.Combine(root, "track.flac");
            var animated = Path.Combine(root, "square_animated_artwork.mp4");
            var unsupported = Path.Combine(root, "notes.txt");

            File.WriteAllText(valid, "audio");
            File.WriteAllText(animated, "video");
            File.WriteAllText(unsupported, "text");
            File.WriteAllText(outside, "audio");

            var config = CreateRunnerConfig(
                targetFiles: new List<string> { valid, animated, unsupported, outside, "   " });

            var resolved = InvokeStatic<IEnumerable<string>>("ResolveTargetFiles", root, config).ToList();

            Assert.Single(resolved);
            Assert.Equal(Path.GetFullPath(valid), resolved[0]);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            if (File.Exists(outside))
            {
                File.Delete(outside);
            }
        }
    }

    [Fact]
    public void ResolveTargetFiles_EnumeratesDirectory_WhenTargetFilesNotProvided()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-enumerate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var topLevelFlac = Path.Combine(root, "one.flac");
            var topLevelAnimatedMp4 = Path.Combine(root, "square_animated_artwork.mp4");
            var subDir = Path.Combine(root, "sub");
            var subLevelMp3 = Path.Combine(subDir, "two.mp3");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(topLevelFlac, "audio");
            File.WriteAllText(topLevelAnimatedMp4, "video");
            File.WriteAllText(subLevelMp3, "audio");

            var noSubfoldersConfig = CreateRunnerConfig(targetFiles: null, includeSubfolders: false);
            var noSubfolders = InvokeStatic<IEnumerable<string>>("ResolveTargetFiles", root, noSubfoldersConfig).ToList();
            Assert.Single(noSubfolders);
            Assert.Equal(Path.GetFullPath(topLevelFlac), noSubfolders[0]);

            var withSubfoldersConfig = CreateRunnerConfig(targetFiles: null, includeSubfolders: true);
            var withSubfolders = InvokeStatic<IEnumerable<string>>("ResolveTargetFiles", root, withSubfoldersConfig).ToList();
            Assert.Equal(2, withSubfolders.Count);
            Assert.Contains(Path.GetFullPath(topLevelFlac), withSubfolders);
            Assert.Contains(Path.GetFullPath(subLevelMp3), withSubfolders);

            var emptyTargetsConfig = CreateRunnerConfig(targetFiles: new List<string>(), includeSubfolders: true);
            var emptyTargets = InvokeStatic<IEnumerable<string>>("ResolveTargetFiles", root, emptyTargetsConfig).ToList();
            Assert.Equal(2, emptyTargets.Count);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void ResolveTargetFiles_ExcludesOnlyTheTopLevelIncompleteSubtree()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-runner-incomplete-{Guid.NewGuid():N}");
        var partial = Path.Combine(root, "incomplete", "partial.flac");
        var legitimate = Path.Combine(root, "Artist", "incomplete", "complete.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legitimate)!);
        try
        {
            File.WriteAllText(partial, "partial");
            File.WriteAllText(legitimate, "audio");

            var enumerated = InvokeStatic<IEnumerable<string>>(
                "ResolveTargetFiles",
                root,
                CreateRunnerConfig(targetFiles: null, includeSubfolders: true)).ToList();
            Assert.DoesNotContain(Path.GetFullPath(partial), enumerated);
            Assert.Contains(Path.GetFullPath(legitimate), enumerated);

            var explicitTargets = InvokeStatic<IEnumerable<string>>(
                "ResolveTargetFiles",
                root,
                CreateRunnerConfig(targetFiles: new List<string> { partial, legitimate })).ToList();
            Assert.DoesNotContain(Path.GetFullPath(partial), explicitTargets);
            Assert.Contains(Path.GetFullPath(legitimate), explicitTargets);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IsPathWithinScope_ReturnsFalseForEqualPath_AndTrueForDescendant()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-scope-{Guid.NewGuid():N}");
        var child = Path.Combine(root, "sub", "file.flac");

        Assert.False(InvokeStatic<bool>("IsPathWithinScope", root, root));
        Assert.True(InvokeStatic<bool>("IsPathWithinScope", child, root));
        Assert.False(InvokeStatic<bool>("IsPathWithinScope", string.Empty, root));
    }

    [Fact]
    public void BuildEffectivePlatforms_TrimsAndDeduplicatesEntries()
    {
        var config = CreateRunnerConfig(platforms: new List<string> { " deezer ", "Deezer", " spotify ", string.Empty });

        var platforms = InvokeStatic<List<string>>("BuildEffectivePlatforms", config, new DeezSpoTagSettings());

        Assert.Equal(DeezerSpotifyPlatforms, platforms);
    }

    [Fact]
    public void BuildEffectivePlatforms_ExcludesLyricsOnlyPlatformsOutsideManualEnrichment()
    {
        var config = CreateRunnerConfig(platforms: new List<string> { "deezer", "musixmatch", "lrclib" });

        var platforms = InvokeStatic<List<string>>("BuildEffectivePlatforms", config, new DeezSpoTagSettings());

        Assert.Equal(new[] { "deezer" }, platforms);
    }

    [Fact]
    public void BuildEffectivePlatforms_CollapsesLyricsProvidersIntoOnePassWhenLyricsAreRequested()
    {
        var config = CreateRunnerConfig(
            tags: new List<string> { "syncedLyrics" },
            platforms: new List<string> { "deezer", "musixmatch", "lrclib" });
        var settings = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "synced-lyrics",
            LrcFormat = "lrc"
        };

        var platforms = InvokeStatic<List<string>>("BuildEffectivePlatforms", config, settings);

        Assert.Equal(new[] { "deezer", "lyrics" }, platforms);
    }

    [Fact]
    public void ResolveLyricsProviderOrder_PreservesConfiguredFallbackChain()
    {
        var config = CreateRunnerConfig(
            platforms: new List<string> { "deezer", "musixmatch", "lrclib" },
            manualReleasePreference: "album",
            manualDestinationFolderId: 1);

        var providers = InvokeStatic<List<string>>("ResolveLyricsProviderOrder", config);

        Assert.Equal(new[] { "musixmatch", "lrclib" }, providers);
    }

    [Fact]
    public void BuildMatchCacheKey_ChangesWhenEffectiveLyricsPolicyChanges()
    {
        var config = CreateRunnerConfig(tags: new List<string> { "syncedLyrics" }, platforms: new List<string> { "deezer" });
        var info = new AutoTagAudioInfo
        {
            Title = "Title",
            Artist = "Artist",
            Artists = new List<string> { "Artist" },
            Album = "Album",
            DurationSeconds = 180
        };
        var matching = new AutoTagMatchingConfig
        {
            MatchDuration = true,
            MaxDurationDifferenceSeconds = 3,
            Strictness = 0.75
        };

        var disabledByType = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "unsynced-lyrics",
            LrcFormat = "lrc"
        };

        var enabledByType = new DeezSpoTagSettings
        {
            SaveLyrics = true,
            SyncedLyrics = true,
            LrcType = "lyrics,syllable-lyrics",
            LrcFormat = "lrc"
        };

        var disabledKey = InvokeStatic<string>("BuildMatchCacheKey", "deezer", info, config, disabledByType, matching);
        var enabledKey = InvokeStatic<string>("BuildMatchCacheKey", "deezer", info, config, enabledByType, matching);

        Assert.NotEqual(disabledKey, enabledKey);
    }

    [Theory]
    [InlineData("square_animated_artwork.mp4", true)]
    [InlineData("Artist - tall_animated_artwork.mp4", true)]
    [InlineData("cover.webp", true)]
    [InlineData("cover_tall.gif", true)]
    [InlineData("Artist - Album.webp", true)]
    [InlineData("track.mp4", false)]
    [InlineData("square_animated_artwork.flac", false)]
    public void IsAnimatedArtworkFile_DetectsKnownAnimatedArtworkPatterns(string fileName, bool expected)
    {
        var result = AnimatedArtworkFileNaming.IsAnimatedArtworkSidecar(fileName);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("cover.webp", true)]
    [InlineData("cover_tall.gif", true)]
    [InlineData("motion.webp", true)]
    [InlineData("motion_portrait.gif", true)]
    [InlineData("folder.webp", false)]
    [InlineData("artist.webp", false)]
    [InlineData("Artist - Album.webp", false)]
    public void IsAlbumAnimatedArtworkSidecar_ExcludesArtistArtwork(string fileName, bool expected)
    {
        var result = AnimatedArtworkNaming.IsAlbumAnimatedArtworkSidecar(
            fileName,
            "motion",
            "motion_portrait");

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Runner_AllowsOtherPlatformsAfterForcedShazamNoMatch()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("if (config.ForceShazam || (hasShazamConfig && shazamConfig.ForceMatch))", source, StringComparison.Ordinal);
        Assert.Contains("ApplyShazamRecognition(info, recognized, preferShazamCore, shazamConfig)", source, StringComparison.Ordinal);
        Assert.Contains("WantsArtworkFromSettings", source, StringComparison.Ordinal);
        Assert.Contains("plan.ShazamConflictResolution || !plan.Config.ParseFilename", PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs"), StringComparison.Ordinal);
        Assert.Contains("ShazamFailureKind.Infrastructure", source, StringComparison.Ordinal);
        Assert.Contains("ShazamFailureKind.NoMatch", source, StringComparison.Ordinal);
        Assert.Contains("new ShazamEnrichmentResult(false, \"shazam could not identify track\", false, ShazamFailureKind.NoMatch)", source, StringComparison.Ordinal);
        Assert.Contains("continuing with {context.Platform}", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ShouldShortCircuitOnShazamIdentifyFailure", source, StringComparison.Ordinal);
        Assert.DoesNotContain("EmitSkippedStatus(context, shazamResult.Error ?? \"shazam identify failed\", shazamResult.UsedShazam)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("EmitReviewStatus(\n                    context,\n                    shazamResult.Error ?? \"shazam identify failed\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ShazamFingerprintMatching_UsesOriginalFileIdentityForValidation()
    {
        var runnerSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");
        var matcherSource = ReadSource("DeezSpoTag.Web", "Services", "AutoTag", "ShazamMatcher.cs");

        Assert.Contains("var validationInfo = firstManualPass", runnerSource, StringComparison.Ordinal);
        Assert.Contains("? BuildAudioInfo(", runnerSource, StringComparison.Ordinal);
        Assert.Contains(": CloneAudioInfo(context.Plan.OriginalManualInfo[context.FileIndex]);", runnerSource, StringComparison.Ordinal);
        Assert.Contains("var info = firstManualPass", runnerSource, StringComparison.Ordinal);
        Assert.Contains("? CloneAudioInfo(validationInfo)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("var identityIsTrusted = IsTrustedSourceIdentity(validationInfo, context.File, context.Plan.Config);", runnerSource, StringComparison.Ordinal);
        Assert.Contains("TrackTitleMatcher.HasVersionDrift(info.Title, incomingFullTitle)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("var matchInfo = string.Equals(context.Platform, ShazamPlatform, StringComparison.OrdinalIgnoreCase)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("&& identityIsTrusted", runnerSource, StringComparison.Ordinal);
        Assert.Contains("? validationInfo", runnerSource, StringComparison.Ordinal);
        Assert.Contains("trustSourceIdentity: identityIsTrusted", runnerSource, StringComparison.Ordinal);
        Assert.Contains("var match = await ResolvePlatformMatchAsync(context, matchInfo);", runnerSource, StringComparison.Ordinal);
        Assert.Contains("RestoreTrustedCoreIdentity(plan.OriginalManualInfo[index], plan.ResolvedManualInfo[index], plan.Files[index]);", runnerSource, StringComparison.Ordinal);
        Assert.Contains("plan.OriginalManualInfo[index] = CloneAudioInfo(original);", runnerSource, StringComparison.Ordinal);
        Assert.Contains("HasTrustworthyEmbeddedIdentity(validationInfo, context.File)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("usedShazamForStatus", runnerSource, StringComparison.Ordinal);
        Assert.Contains("var validationBasis", runnerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("var validationBasis = isManualEnrichment", runnerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("var match = await ResolvePlatformMatchAsync(context, info, usedShazamForStatus);", runnerSource, StringComparison.Ordinal);
        Assert.Contains("Isrc = recognized.Isrc,", matcherSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Isrc = FirstNonEmpty(recognized.Isrc, info.Isrc)", matcherSource, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionalEnrichmentFailures_DoNotFailResolvedProviderMetadata()
    {
        var runnerSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("catch (Exception ex) when (ex is not OperationCanceledException)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("optional {stepName} failed; continuing with provider metadata", runnerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ArtworkPersistenceFailure_DoesNotDiscardPersistedProviderMetadata()
    {
        var runnerSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("persistenceFailures.Remove(SupportedTag.AlbumArt)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("returnedTags.Remove(SupportedTag.AlbumArt)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("retaining provider metadata and reporting artwork as missing", runnerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ShazamProviderMatch_UsesAsyncRecognizerWithoutTaskRunWrapper()
    {
        var matcherSource = ReadSource("DeezSpoTag.Web", "Services", "AutoTag", "ShazamMatcher.cs");

        Assert.Contains("await _recognitionService.RecognizeAttemptAsync(filePath, cancellationToken)", matcherSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task" + ".Run(", matcherSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ShazamRecognition_RetryWindowsStayInsideTheValidatedSignatureBand()
    {
        var source = ReadSource("DeezSpoTag.Web", "Services", "ShazamRecognitionService.cs");

        Assert.Contains("AudioOnlySignatureRetryWindowsSeconds = [12, 14]", source, StringComparison.Ordinal);
        // The windows are the validated audio-only signature band; the runtime
        // field and every configured value must stay inside it.
        var windows = Assert.IsType<int[]>(typeof(ShazamRecognitionService)
            .GetField("AudioOnlySignatureRetryWindowsSeconds", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null));
        Assert.Equal(new[] { 12, 14 }, windows);
        Assert.All(windows, seconds => Assert.InRange(seconds, 12, 14));
        // The former 15-second whole-process deadline mixed interpreter startup,
        // fingerprinting and HTTP retries. Each now has a budget within a hard ceiling.
        var type = typeof(ShazamRecognitionService);
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var startup = (TimeSpan)type.GetField("RecognizerStartupTimeout", flags)!.GetValue(null)!;
        var fingerprint = (int)type.GetField("RecognizerFingerprintTimeoutSeconds", flags)!.GetRawConstantValue()!;
        var request = (int)type.GetField("RecognizerScriptTimeoutSeconds", flags)!.GetRawConstantValue()!;
        var overall = (TimeSpan)type.GetField("RecognizerProcessTimeout", flags)!.GetValue(null)!;
        Assert.True(startup > TimeSpan.Zero);
        Assert.True(fingerprint > 0);
        Assert.True(request > 0);
        Assert.True(startup.TotalSeconds + fingerprint + request < overall.TotalSeconds);
        Assert.True(overall <= TimeSpan.FromSeconds(75));
        Assert.DoesNotContain("UseSearchAssistedFallbackAfterAudioOnlyMiss", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Mp4NonCoreFields_FallThroughToRawTagWriter()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("if (Mp4TagHelper.TrySetMp4Field(", source, StringComparison.Ordinal);
        Assert.Contains("SetRaw(context, binding.Mp4Field, binding.Tag, values);", source, StringComparison.Ordinal);
        Assert.Contains("default:\n                    return false;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticEnrichment_DoesNotApplyManualReleasePreference()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("PreferredReleaseType = IsManualEnrichment(config)", source, StringComparison.Ordinal);
        Assert.Contains("? config.ManualReleasePreference\n                : null", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PreferredReleaseType = config.ManualReleasePreference", source, StringComparison.Ordinal);
    }

    [Fact]
    public void StyleMerge_SplitsConfiguredCompositeValuesBeforeDeduplication()
    {
        var normalized = InvokeStatic<List<string>>(
            "NormalizeStyleValues",
            new[] { "Synthwave, New Wave", "Synthwave", "New Wave" },
            ", ", null, null, false, null, null);

        Assert.Equal(new[] { "Synthwave", "New Wave" }, normalized);

        var normalizedLegacyVorbis = InvokeStatic<List<string>>(
            "NormalizeStyleValues",
            new[] { "Synthwave, New Wave", "Synthwave" },
            string.Empty, null, null, false, null, null);

        Assert.Equal(new[] { "Synthwave", "New Wave" }, normalizedLegacyVorbis);
    }

    [Fact]
    public void GenreWrite_PerformsFinalCanonicalDedupeAfterFormatting()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        var body = ExtractMethodBody(source, "private static void ApplyGenreAndStyleTagWrites");
        var capitalize = body.IndexOf("CapitalizeWithExplicitSpellings(", StringComparison.Ordinal);
        var finalNormalization = body.IndexOf("GenreWriteAddsNothing(", capitalize, StringComparison.Ordinal);

        Assert.True(capitalize >= 0, "genre formatting must remain in the writer");
        Assert.True(finalNormalization > capitalize,
            "formatting must run before the no-op decision, preserving explicit OriginalNames");
        Assert.Contains("context.GenreIsAtomic", body, StringComparison.Ordinal);
    }

    [Fact]
    public void EnhancementArtistSeparator_UsesVorbisSeparatorForNonMp3NonMp4Files()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");
        var body = ExtractMethodBody(source, "private static string ResolveArtistSeparator");

        Assert.Contains("return config.Separators.Vorbis ?? \"\";", body, StringComparison.Ordinal);
        Assert.Contains("return config.Separators.Id3 ?? \"\";", body, StringComparison.Ordinal);
        Assert.True(
            body.LastIndexOf("return config.Separators.Vorbis ?? \"\";", StringComparison.Ordinal)
            > body.LastIndexOf("return config.Separators.Id3 ?? \"\";", StringComparison.Ordinal),
            "Non-MP3/non-MP4 formats must fall through to Vorbis separators after the MP3 branch.");
    }

    [Fact]
    public void AutomaticEnrichment_AttemptsAppleExtrasOnlyOncePerFile()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("if (context.Plan.AttemptedAppleExtras.Add(context.FileIndex))", source, StringComparison.Ordinal);
        Assert.DoesNotContain("if (!isManualEnrichment || context.Plan.AttemptedAppleExtras.Add(context.FileIndex))", source, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryWideEnhancement_UsesFortyFileBatchesWithoutTargetFilePath()
    {
        var runnerSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");
        var autoTagSource = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTagService.cs");
        var workflowSource = ReadSource("DeezSpoTag.Web", "Services", "AutoTagService.EnhancementWorkflows.cs");
        var organizerSource = ReadSource("DeezSpoTag.Web", "Services", "AutoTagLibraryOrganizer.cs");
        var plannerSource = ReadSource("DeezSpoTag.Web", "Services", "AutoTag", "EnhancementBatchPlanner.cs");
        var executeBody = ExtractMethodBody(runnerSource, "private async Task ExecutePlatformPassesAsync");
        var batchBody = ExtractMethodBody(runnerSource, "private async Task ExecuteLibraryWideEnhancementBatchesAsync");
        var enhancementBody = ExtractMethodBody(autoTagSource, "private bool TryBuildEnhancementStage");

        Assert.Contains("DefaultLibraryWideEnhancementBatchSize = 40", runnerSource, StringComparison.Ordinal);
        Assert.Contains("LibraryWideEnhancementBatchSize", runnerSource, StringComparison.Ordinal);
        Assert.Contains("ExecuteLibraryWideEnhancementBatchesAsync", executeBody, StringComparison.Ordinal);
        Assert.Contains("config.TargetFiles == null || config.TargetFiles.Count == 0", runnerSource, StringComparison.Ordinal);
        // Artist-alphabetical two-wave order keeps albums contiguous inside an artist block.
        Assert.Contains("OrderFilesForEnhancementRun(", runnerSource, StringComparison.Ordinal);
        Assert.Contains("ReadArtistSortMeta(file)", runnerSource, StringComparison.Ordinal);
        Assert.Contains("tag.FirstAlbumArtist", runnerSource, StringComparison.Ordinal);
        Assert.Contains("tag.Performers", runnerSource, StringComparison.Ordinal);
        Assert.Contains("preferPathAnchor: true", runnerSource, StringComparison.Ordinal);
        Assert.Contains("BuildLibraryWideEnhancementBatchRanges(plan.Files, passFileCount, batchSize)", batchBody, StringComparison.Ordinal);
        // Batches extend past the limit only to finish the active album.
        Assert.Contains("end - start < resolvedBatchSize", plannerSource, StringComparison.Ordinal);
        Assert.Contains("SameAlbumDirectory(orderedFiles[end - 1], orderedFiles[end])", plannerSource, StringComparison.Ordinal);
        Assert.Contains("for (var platformIndex = firstPlatformIndex; platformIndex < plan.PlatformCount; platformIndex++)", batchBody, StringComparison.Ordinal);
        Assert.Contains("new AutoTagCompletedBatch(rangeIndex + 1, ranges.Count, batchFiles)", batchBody, StringComparison.Ordinal);
        // The batch hook is a notification: the runner must not offer a stop-after-batch control.
        Assert.DoesNotContain("Func<IReadOnlyList<string>, CancellationToken, Task<bool>>", runnerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("(files, token) => ApplyEnhancementBatchSectionsAsync", autoTagSource, StringComparison.Ordinal);
        Assert.Contains("RunCoordinatedEnhancementBatchAsync(job, stage.ConfigPath, batch, token)", autoTagSource, StringComparison.Ordinal);
        Assert.Contains("OrganizePathInBatchesAsync", workflowSource, StringComparison.Ordinal);
        Assert.Contains("options.BatchScopedFilesOnly = true;", workflowSource, StringComparison.Ordinal);
        Assert.Contains("if (options.BatchScopedFilesOnly)", organizerSource, StringComparison.Ordinal);
        Assert.Contains("stageRoot[AutoTagLiterals.LibraryWideEnhancementBatchSizeKey] = EnhancementBatchSize;", enhancementBody, StringComparison.Ordinal);
        Assert.Contains("WriteStringList(stageRoot, AutoTagLiterals.TargetFilesKey, targetFiles);", enhancementBody, StringComparison.Ordinal);
    }

    [Fact]
    public void AlbumIdentityReconcile_SkipsReviewedAndMissingFilesInsteadOfFailingTheJob()
    {
        var source = ReadSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.AlbumIdentity.cs");
        Assert.Contains("ShouldSkipAlbumIdentityFile(plan.ReviewedFiles, filePath)", source, StringComparison.Ordinal);
        Assert.Contains("skipped album-identity reconcile for missing or reviewed file", source, StringComparison.Ordinal);
        Assert.Contains("ex is FileNotFoundException", source, StringComparison.Ordinal);

        Assert.True(InvokeStatic<bool>(
            "ShouldSkipAlbumIdentityFile",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            "/tmp/deezspotag-missing-review-file.flac"));

        var existing = Path.GetTempFileName();
        try
        {
            Assert.True(InvokeStatic<bool>(
                "ShouldSkipAlbumIdentityFile",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { existing },
                existing));
            Assert.False(InvokeStatic<bool>(
                "ShouldSkipAlbumIdentityFile",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                existing));
        }
        finally
        {
            File.Delete(existing);
        }
    }

    [Fact]
    public void MissingFiles_AreSkippedOnLaterPlatformPasses()
    {
        var source = ReadSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.Sidecars.cs");
        Assert.Contains("file is no longer at this path", source, StringComparison.Ordinal);
        Assert.Contains("!IOFile.Exists(context.File)", source, StringComparison.Ordinal);
    }

    private static string ReadSource(params string[] pathParts)
        => File.ReadAllText(Path.Join([ResolveRepoRoot(), .. pathParts]));

    private static string ExtractMethodBody(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find method: {methodSignature}");
        var brace = source.IndexOf('{', start);
        Assert.True(brace > start, $"Could not find method body: {methodSignature}");
        var depth = 0;
        for (var index = brace; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source.Substring(brace, index - brace + 1);
                }
            }
        }

        throw new InvalidOperationException($"Could not extract method body: {methodSignature}");
    }

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Join(current.FullName, "Directory.Build.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Repository root could not be resolved.");
    }
}
