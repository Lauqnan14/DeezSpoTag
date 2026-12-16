using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("ArtistAliasGateway")]
public sealed class AutoTagServiceEligibilityTest
{
    [Fact]
    public void TopLevelIncompletePredicateMatchesOnlyTheDirectWorkspaceSubtree()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-incomplete-rule-{Guid.NewGuid():N}");

        Assert.True(DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(
            root + Path.DirectorySeparatorChar,
            Path.Combine(root, ".", "incomplete")));
        Assert.True(DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(
            root,
            Path.Combine(root, "INCOMPLETE", "peer", "track.flac")));

        Assert.False(DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(
            root,
            Path.Combine(root, "incomplete-album", "track.flac")));
        Assert.False(DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(
            root,
            Path.Combine(root, "Artist", "incomplete", "track.flac")));
        Assert.False(DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(
            root,
            Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}", "incomplete", "track.flac")));
    }

    private static MethodInfo ServiceMethod(string name)
    {
        return typeof(AutoTagService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"AutoTagService.{name} not found.");
    }

    private static T InvokeStatic<T>(string methodName, params object?[] args)
    {
        var result = ServiceMethod(methodName).Invoke(null, args);
        if (result == null)
        {
            return default!;
        }

        return (T)result;
    }

    [Fact]
    public void NormalizeRootPath_ReturnsNullForMissingDirectory()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"autotag-missing-{Guid.NewGuid():N}");
        var normalized = InvokeStatic<string?>("NormalizeRootPath", missing);
        Assert.Null(normalized);
    }

    [Fact]
    public void HasEligibleInputFiles_ReturnsTrueWhenConfigJsonCannotBeParsed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-config-invalid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var result = InvokeStatic<bool>("HasEligibleInputFiles", root, "{not-json");
            Assert.True(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HasEligibleInputFiles_ReturnsTrueWhenTargetFilesContainSupportedInScopeAudioFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-targets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var candidate = Path.Combine(root, "track.flac");
            var outside = Path.Combine(Path.GetTempPath(), $"autotag-outside-{Guid.NewGuid():N}.flac");
            File.WriteAllText(candidate, "audio");
            File.WriteAllText(outside, "audio");

            var configJson = $$"""
                {
                  "targetFiles": [
                    "{{candidate.Replace("\\", "\\\\")}}",
                    "{{outside.Replace("\\", "\\\\")}}"
                  ]
                }
                """;

            var result = InvokeStatic<bool>("HasEligibleInputFiles", root, configJson);
            Assert.True(result);

            File.Delete(outside);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HasEligibleInputFiles_ReturnsFalseWhenNoSupportedFilesExist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-no-audio-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "notes.txt"), "not audio");
            var configJson = """{"includeSubfolders": true}""";

            var result = InvokeStatic<bool>("HasEligibleInputFiles", root, configJson);

            Assert.False(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HasEligibleInputFiles_IgnoresOnlyTopLevelIncompleteAudio()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-incomplete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "incomplete", "peer"));
        try
        {
            File.WriteAllText(Path.Combine(root, "incomplete", "peer", "partial.flac"), "partial");
            Assert.False(InvokeStatic<bool>("HasEligibleInputFiles", root, """{"includeSubfolders":true}"""));

            Directory.CreateDirectory(Path.Combine(root, "Artist", "incomplete"));
            File.WriteAllText(Path.Combine(root, "Artist", "incomplete", "complete.flac"), "audio");
            Assert.True(InvokeStatic<bool>("HasEligibleInputFiles", root, """{"includeSubfolders":true}"""));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HasEligibleInputFiles_IgnoresExplicitTargetInsideTopLevelIncomplete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"autotag-incomplete-target-{Guid.NewGuid():N}");
        var candidate = Path.Combine(root, "incomplete", "partial.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
        try
        {
            File.WriteAllText(candidate, "partial");
            var configJson = JsonSerializer.Serialize(new { targetFiles = new[] { candidate } });

            Assert.False(InvokeStatic<bool>("HasEligibleInputFiles", root, configJson));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EvaluateIdentityReviewGuard_FlagsSharpTitleAndArtistReplacement()
    {
        var diff = new AutoTagTagDiff
        {
            Before = Snapshot("Mema Meni So", ["Obaapa Christy"], ["Obaapa Christy"]),
            After = Snapshot("Oba Ha Mema", ["T M Jayarathna"], ["T M Jayarathna"])
        };

        var reason = InvokeStatic<string?>("EvaluateIdentityReviewGuard", diff);

        Assert.NotNull(reason);
        Assert.Contains("requires user review", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateIdentityReviewGuard_AllowsSameArtistTitleCleanup()
    {
        var diff = new AutoTagTagDiff
        {
            Before = Snapshot("Mema Meni So", ["Obaapa Christy"], ["Obaapa Christy"]),
            After = Snapshot("Mema Meni So - Remastered", ["Obaapa Christy"], ["Obaapa Christy"])
        };

        var reason = InvokeStatic<string?>("EvaluateIdentityReviewGuard", diff);

        Assert.Null(reason);
    }

    [Fact]
    public void EvaluateIdentityReviewGuard_FlagsSameTitleArtistReplacement()
    {
        var diff = new AutoTagTagDiff
        {
            Before = Snapshot("All Over You", ["Deobi"], ["Deobi"]),
            After = Snapshot("All Over You", ["O.B.I"], ["O.B.I"])
        };

        var reason = InvokeStatic<string?>("EvaluateIdentityReviewGuard", diff);

        Assert.NotNull(reason);
        Assert.Contains("artist identity changed sharply", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateIdentityReviewGuard_AllowsArtistCasingCleanup()
    {
        var diff = new AutoTagTagDiff
        {
            Before = Snapshot("Steppas", ["A Boogie wit da Hoodie"], ["A Boogie wit da Hoodie"]),
            After = Snapshot("Steppas", ["A Boogie Wit da Hoodie"], ["A Boogie Wit da Hoodie"])
        };

        var reason = InvokeStatic<string?>("EvaluateIdentityReviewGuard", diff);

        Assert.Null(reason);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("download_enrichment")]
    [InlineData("manual_enrichment")]
    [InlineData("soulseek_enrichment")]
    [InlineData("enhancement_only")]
    [InlineData("enhancement_recent_downloads")]
    [InlineData("artist_alias_merge")]
    public async System.Threading.Tasks.Task IdentityReviewHonoursSavedAliasesAcrossRunIntents(string runIntent)
    {
        var db = Path.Combine(Path.GetTempPath(), $"alias-review-{Guid.NewGuid():N}.db");
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:Library"]=$"Data Source={db}" }).Build();
        var gateway = typeof(DeezSpoTag.Services.Library.ArtistAliasGateway).GetField("_service",BindingFlags.Static|BindingFlags.NonPublic)!;
        var previous = gateway.GetValue(null);
        try
        {
            var aliases = new DeezSpoTag.Services.Library.ArtistAliasService(config,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Library.ArtistAliasService>.Instance);
            await aliases.SaveGroupAsync("Abbas Doobeez",new[] { "Abbas","Abbas Kubaff" });
            DeezSpoTag.Services.Library.ArtistAliasGateway.Configure(aliases);
            await DeezSpoTag.Services.Library.ArtistAliasGateway.EnsureLoadedAsync();
            foreach (var pair in new[] {
                (Before:"Abbas",After:"Abbas Doobeez",Title:"Chapaa Remix"),
                (Before:"Abbas Kubaff",After:"Abbas Doobeez",Title:"Tokelezea (feat. Chantelle)"),
                (Before:"Other Artist feat. Abbas",After:"Other Artist feat. Abbas Doobeez",Title:"Song (feat. Abbas)") })
            {
                var path = Path.Combine(Path.GetTempPath(),"new-addition.flac");
                var before = Snapshot(pair.Title,[pair.Before],[pair.Before]);
                var after = Snapshot(pair.Title.Replace("feat. Abbas)","feat. Abbas Doobeez)",StringComparison.Ordinal),[pair.After],[pair.After]);
                var diff = new AutoTagTagDiff { Before=before,After=after };
                var job = new AutoTagJob { RunIntent=runIntent };
                job.TagDiffs[path]=diff;
                var status = new TaggingStatusWrap { Platform="itunes", Status=new TaggingStatus { Path=path,Status="ok" } };
                ServiceMethod("ApplyIdentityReviewGuard").Invoke(null,new object[] { job,status });
                Assert.Equal("ok",status.Status.Status);
                Assert.Null(status.Status.Message);
                Assert.Equal(pair.Before,Assert.Single(before.Meta!.Artists));
                Assert.Equal(pair.After,Assert.Single(after.Meta!.Artists));
            }
            var unrelated = new AutoTagTagDiff {
                Before=Snapshot("Chapaa Remix",["Abbas"],["Abbas"]),
                After=Snapshot("Chapaa Remix",["T M Jayarathna"],["T M Jayarathna"]) };
            Assert.Contains("requires user review",InvokeStatic<string?>("EvaluateIdentityReviewGuard",unrelated)!);
            // A changed saved preference is used without restarting the host.
            await aliases.SaveGroupAsync("Abbas Kubaff",new[] { "Abbas","Abbas Doobeez" });
            await DeezSpoTag.Services.Library.ArtistAliasGateway.EnsureLoadedAsync();
            Assert.Null(InvokeStatic<string?>("EvaluateIdentityReviewGuard",new AutoTagTagDiff {
                Before=Snapshot("Chapaa Remix",["Abbas Doobeez"],["Abbas Doobeez"]),
                After=Snapshot("Chapaa Remix",["Abbas Kubaff"],["Abbas Kubaff"]) }));
        }
        finally
        {
            gateway.SetValue(null,previous);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(db);
        }
    }

    [Fact]
    public void SelectRequestedPlatformDiff_ReturnsOriginalToRequestedCumulativeState()
    {
        var original = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["ARTIST"] = ["Original Artist"]
        });
        var platform1 = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["ARTIST"] = ["Original Artist"],
            ["SPOTIFY_URL"] = ["spotify:track:1"]
        });
        var platform2 = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["ARTIST"] = ["Original Artist"],
            ["SPOTIFY_URL"] = ["spotify:track:1"],
            ["GENRE"] = ["Dance"]
        });
        var platform4 = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["ARTIST"] = ["Original Artist"],
            ["SPOTIFY_URL"] = ["spotify:track:1"],
            ["GENRE"] = ["Dance"],
            ["LABEL"] = ["Example Label"]
        });
        var stored = new AutoTagTagDiff
        {
            Path = "/music/track.flac",
            Before = original,
            After = platform4,
            LastPlatform = "platform4",
            PlatformDiffs =
            [
                PlatformStep("platform1", original, platform1),
                PlatformStep("platform2", platform1, platform2),
                PlatformStep("platform4", platform2, platform4)
            ]
        };

        var selected = InvokeStatic<AutoTagTagDiff>("SelectRequestedPlatformDiff", stored, "platform2");

        Assert.Same(original, selected.Before);
        Assert.Same(platform2, selected.After);
        Assert.Equal("original", selected.BasePlatform);
        Assert.Equal("platform2", selected.TargetPlatform);
        Assert.Equal("platform2", selected.LastPlatform);
        Assert.False(selected.IsFinalPlatformDiff);
        Assert.Equal(["platform1", "platform2"], selected.PlatformDiffs.Select(step => step.Platform));
        var selectedAfter = Assert.IsType<AutoTagTagSnapshot>(selected.After);
        Assert.Equal(["spotify:track:1"], selectedAfter.Tags["SPOTIFY_URL"]);
        Assert.Equal(["Dance"], selectedAfter.Tags["GENRE"]);
        Assert.False(selectedAfter.Tags.ContainsKey("LABEL"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalizedDiff_LastProviderLinkShowsPhysicalOutcomeAndEarlierLinksStayHistorical(bool unavailable)
    {
        var original = SnapshotWithTags("My Way", new Dictionary<string, string[]> { ["ALBUMARTIST"] = ["Harmonize"] });
        var earlier = SnapshotWithTags("My Way", new Dictionary<string, string[]> { ["ALBUMARTIST"] = ["Earlier Artist"] });
        var provider = SnapshotWithTags("My Way", new Dictionary<string, string[]> { ["ALBUMARTIST"] = ["Provider Artist"] });
        var physical = unavailable ? null : SnapshotWithTags("My Way", new Dictionary<string, string[]> { ["ALBUMARTIST"] = ["Final Artist"] });
        var stored = new AutoTagTagDiff { Before = original, After = physical, LastPlatform = "finalization",
            PlatformDiffs = [PlatformStep("first", original, earlier), PlatformStep("last", earlier, provider),
                new AutoTagPlatformDiffSnapshot { Platform = "finalization", Before = provider, After = physical,
                    Status = unavailable ? "unavailable" : "completed" }] };
        var displayed = InvokeStatic<AutoTagTagDiff>("SelectRequestedPlatformDiff", stored, "last");
        Assert.Same(physical, displayed.After);
        Assert.Equal("finalization", displayed.TargetPlatform);
        Assert.Equal(!unavailable, displayed.IsFinalPlatformDiff);
        Assert.Same(earlier, InvokeStatic<AutoTagTagDiff>("SelectRequestedPlatformDiff", stored, "first").After);
        Assert.Same(provider, stored.PlatformDiffs[1].After);
        Assert.Same(original, displayed.Before);
    }

    [Fact]
    public void SelectRequestedPlatformDiff_IgnoresSkippedPlatformsWithoutSnapshots()
    {
        var original = SnapshotWithTags("Track", new Dictionary<string, string[]>());
        var platform1 = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["SPOTIFY_URL"] = ["spotify:track:1"]
        });
        var platform2 = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["SPOTIFY_URL"] = ["spotify:track:1"],
            ["GENRE"] = ["Dance"]
        });
        var platform4 = SnapshotWithTags("Track", new Dictionary<string, string[]>
        {
            ["SPOTIFY_URL"] = ["spotify:track:1"],
            ["GENRE"] = ["Dance"],
            ["LABEL"] = ["Example Label"]
        });
        var stored = new AutoTagTagDiff
        {
            Before = original,
            After = platform4,
            PlatformDiffs =
            [
                PlatformStep("platform1", original, platform1),
                PlatformStep("platform2", platform1, platform2),
                new AutoTagPlatformDiffSnapshot { Platform = "platform3", Status = "skipped" },
                PlatformStep("platform4", platform2, platform4)
            ]
        };

        var selected = InvokeStatic<AutoTagTagDiff>("SelectRequestedPlatformDiff", stored, "platform4");

        Assert.Same(original, selected.Before);
        Assert.Same(platform4, selected.After);
        Assert.Equal(["platform1", "platform2", "platform4"], selected.PlatformDiffs.Select(step => step.Platform));
        Assert.True(selected.IsFinalPlatformDiff);
    }

    private static AutoTagPlatformDiffSnapshot PlatformStep(
        string platform,
        AutoTagTagSnapshot before,
        AutoTagTagSnapshot after)
    {
        return new AutoTagPlatformDiffSnapshot
        {
            Platform = platform,
            Status = "tagged",
            Before = before,
            After = after
        };
    }

    [Fact]
    public void ProviderIdentityPersistence_CoversEveryEligibleExtension()
    {
        var field = typeof(AutoTagService).GetField(
            "EligibleAudioExtensions",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("AutoTagService.EligibleAudioExtensions not found.");
        var eligible = ((HashSet<string>)field.GetValue(null)!)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var covered = ProviderIdentityFormatPersistenceTest.EligibleAudioExtensions
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(eligible, covered);
    }

    private static AutoTagTagSnapshot SnapshotWithTags(
        string title,
        Dictionary<string, string[]> tags)
    {
        return new AutoTagTagSnapshot
        {
            Meta = new QuickTagDumpMeta { Title = title },
            Tags = tags.ToDictionary(
                entry => entry.Key,
                entry => entry.Value.ToList(),
                StringComparer.OrdinalIgnoreCase)
        };
    }

    private static AutoTagTagSnapshot Snapshot(string title, string[] artists, string[] albumArtists)
    {
        return new AutoTagTagSnapshot
        {
            Meta = new QuickTagDumpMeta
            {
                Title = title,
                Artists = artists.ToList(),
                AlbumArtists = albumArtists.ToList()
            }
        };
    }
}


[Collection("Settings Config Isolation")]
public sealed class AutoTagReviewRoutingTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "review-routing-" + Guid.NewGuid().ToString("N"));
    private readonly TestConfigRootScope _scope;
    private readonly DeezSpoTag.Services.Settings.DeezSpoTagSettingsService _settings;
    private readonly AutoTagService _service;
    private readonly DeezSpoTag.Web.Services.Review.ReviewStore _reviewStore;

    public AutoTagReviewRoutingTest()
    {
        _scope = new TestConfigRootScope(_root);
        _settings = new(Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance);
        var settings = _settings.LoadSettings();
        settings.DownloadLocation = Path.Join(_root, "staging");
        settings.ReviewFolderPath = Path.Join(_root, "review");
        _settings.SaveSettings(settings);
        _reviewStore = new DeezSpoTag.Web.Services.Review.ReviewStore(
            Path.Join(_root, "review-store", "review.db"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.Review.ReviewStore>.Instance);
        _service = (AutoTagService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        SetField("_settingsService", _settings);
        SetField("_logger", Microsoft.Extensions.Logging.Abstractions.NullLogger<AutoTagService>.Instance);
        SetField("_lastJobFullSaveUtc", new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>());
        SetField("_jobsDir", _root);
        SetField("_reviewStore", _reviewStore);
    }

    private void SetField(string name, object value) => typeof(AutoTagService)
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(_service, value);

    [Theory]
    [InlineData("soulseek_enrichment", "shazam", false)]
    [InlineData("download_enrichment", "shazam", false)]
    [InlineData("enhancement_only", "spotify", false)]
    [InlineData("manual_enrichment", "itunes", true)]
    [InlineData("default", "shazam", true)]
    public void ExplicitReviewMovesAudioImmediatelyRegardlessOfPlatformOrCandidate(string intent, string platform, bool candidate)
    {
        var source = Path.Join(_root, "staging", "Artist", "Album", "song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "unchanged audio bytes");
        var status = new TaggingStatusWrap { Platform = platform, Status = new TaggingStatus
        {
            Status = "review", Path = source, Message = "Release selection could not be verified because a provider failed.",
            DestinationFolderId = 42,
            SourceTitle = "Queued song", SourceArtist = "Queued Artist", SourceIsrc = "QUEUED123",
            CandidateTitle = candidate ? "Candidate song" : null
        }};
        Route(new AutoTagJob { RunIntent = intent, ProfileId = "profile-1", ProfileName = "Profile One" }, status);
        var destination = Path.Join(_root, "review", "Artist", "Album", "song.flac");
        Assert.False(File.Exists(source));
        Assert.Equal("unchanged audio bytes", File.ReadAllText(destination));
        Assert.Equal(destination, status.Status.ReviewDestinationPath);
        Assert.False(File.Exists(Path.ChangeExtension(destination, ".review.txt")),
            "new review flags are database-backed and must not write .review.txt files");

        Assert.False(string.IsNullOrWhiteSpace(status.Status.ReviewItemId));
        var persisted = _reviewStore.GetById(status.Status.ReviewItemId!);
        Assert.NotNull(persisted);
        Assert.Equal(DeezSpoTag.Web.Services.Review.ReviewStore.StatusPending, persisted!.Status);
        Assert.Equal(destination, persisted.ReviewPath);
        Assert.Equal(42, persisted.DestinationFolderId);
        Assert.Equal("profile-1", persisted.ProfileId);
        Assert.Equal("Profile One", persisted.ProfileName);
        Assert.Equal("Queued song", persisted.SourceTitle);
        Assert.Equal("QUEUED123", persisted.SourceIsrc);
        Assert.Contains("Release selection could not be verified", persisted.Reason);
        if (candidate)
        {
            Assert.Equal("Candidate song", persisted.CandidateTitle);
            Assert.Contains("title", persisted.FlaggedFields);
        }
    }

    [Fact]
    public void FlaggedLibraryFileOutsideDownloadRoot_KeepsHierarchyAndMovesSidecars()
    {
        // Library layout as on disk (Artist/Album under a library root that is
        // not the download location): the flagged track travels with its lyrics
        // sidecar, the album cover is copied for Review, and the unflagged track
        // plus the originals stay exactly where they are.
        var libraryAlbum = Path.Join(_root, "library", "Alt Artist", "Alt Album");
        var source = Path.Join(libraryAlbum, "song.flac");
        Directory.CreateDirectory(libraryAlbum);
        File.WriteAllText(source, "audio");
        File.WriteAllText(Path.Join(libraryAlbum, "song.lrc"), "lyrics");
        File.WriteAllText(Path.Join(libraryAlbum, "cover.jpg"), "cover");
        File.WriteAllText(Path.Join(libraryAlbum, "other.flac"), "other audio");
        var status = new TaggingStatusWrap { Platform = "shazam", Status = new TaggingStatus
        {
            Status = "review", Path = source, Message = "Identity conflict.",
            SourceTitle = "Queued song", SourceArtist = "Alt Artist"
        }};

        Route(new AutoTagJob { RunIntent = "download_enrichment" }, status);

        var destination = Path.Join(_root, "review", "Alt Artist", "Alt Album", "song.flac");
        Assert.Equal(destination, status.Status.ReviewDestinationPath);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(destination));
        Assert.True(File.Exists(Path.Join(_root, "review", "Alt Artist", "Alt Album", "song.lrc")),
            "the existing lyrics sidecar moves with the flagged audio");
        Assert.True(File.Exists(Path.Join(_root, "review", "Alt Artist", "Alt Album", "cover.jpg")),
            "shared album artwork is copied into Review");
        Assert.True(File.Exists(Path.Join(libraryAlbum, "cover.jpg")),
            "the original cover stays with the unflagged track");
        Assert.True(File.Exists(Path.Join(libraryAlbum, "other.flac")),
            "unflagged tracks in the album are left intact");

        Assert.False(string.IsNullOrWhiteSpace(status.Status.ReviewItemId));
        var persisted = _reviewStore.GetById(status.Status.ReviewItemId!);
        Assert.NotNull(persisted);
        Assert.Equal(DeezSpoTag.Web.Services.Review.ReviewStore.StatusPending, persisted!.Status);
        Assert.Equal(destination, persisted.ReviewPath);
        Assert.False(string.IsNullOrWhiteSpace(persisted.MovePlanJson),
            "the bundle move is recorded on the row before it runs");
    }

    [Fact]
    public void UnconfiguredReviewFolderPausesWithoutLeavingAnUnroutedReviewAsSuccess()
    {
        var settings = _settings.LoadSettings(); settings.ReviewFolderPath = ""; _settings.SaveSettings(settings);
        var source = Path.Join(_root, "song.flac"); File.WriteAllText(source, "audio");
        var exception = Assert.Throws<TargetInvocationException>(() => Route(new AutoTagJob { RunIntent = "soulseek_enrichment" },
            new TaggingStatusWrap { Platform = "shazam", Status = new TaggingStatus { Status = "review", Path = source } }));
        Assert.IsType<DeezSpoTag.Web.Services.AutoTagRunPausedException>(exception.InnerException);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void ProviderErrorWithoutReviewDoesNotMoveAudio()
    {
        var source = Path.Join(_root, "song.flac"); File.WriteAllText(source, "audio");
        Route(new AutoTagJob(), new TaggingStatusWrap { Platform = "musicbrainz",
            Status = new TaggingStatus { Status = "error", Path = source, Outcome = "provider_error" } });
        Assert.True(File.Exists(source));
        Assert.False(Directory.Exists(Path.Join(_root, "review")));
    }

    private void Route(AutoTagJob job, TaggingStatusWrap status) => typeof(AutoTagService)
        .GetMethod("RouteReviewFileIfNeeded", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_service, new object[] { job, status });

    public void Dispose() { _scope.Dispose(); Directory.Delete(_root, recursive: true); }
}


/// <summary>
/// Bundle routing through the AutoTag entry point with a real library root:
/// the flagged file is the artist's only album, so the whole artist folder —
/// artwork included — moves into Review.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class AutoTagReviewBundleRoutingTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "review-bundle-" + Guid.NewGuid().ToString("N"));
    private readonly TestConfigRootScope _scope;
    private readonly DeezSpoTag.Services.Settings.DeezSpoTagSettingsService _settings;
    private readonly AutoTagService _service;
    private readonly DeezSpoTag.Web.Services.Review.ReviewStore _reviewStore;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _configuration;
    private readonly DeezSpoTag.Services.Library.LibraryRepository _libraryRepository;
    private readonly DeezSpoTag.Services.Download.Queue.DownloadQueueRepository _queueRepository;

    public AutoTagReviewBundleRoutingTest()
    {
        _scope = new TestConfigRootScope(_root);
        _settings = new(Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance);
        var settings = _settings.LoadSettings();
        settings.DownloadLocation = Path.Join(_root, "staging");
        settings.ReviewFolderPath = Path.Join(_root, "review");
        _settings.SaveSettings(settings);
        _reviewStore = new DeezSpoTag.Web.Services.Review.ReviewStore(
            Path.Join(_root, "review-store", "review.db"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.Review.ReviewStore>.Instance);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = $"Data Source={Path.Join(_root, "library.db")}",
            ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
            ["DataDirectory"] = _root
        }).Build();
        _configuration = configuration;
        new DeezSpoTag.Services.Library.LibraryDbService(
            configuration,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Library.LibraryDbService>.Instance)
            .EnsureSchemaAsync().GetAwaiter().GetResult();
        var libraryRepository = new DeezSpoTag.Services.Library.LibraryRepository(
            configuration,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Library.LibraryRepository>.Instance);
        _libraryRepository = libraryRepository;
        _queueRepository = new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(
            configuration,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
        libraryRepository.AddFolderAsync(new DeezSpoTag.Services.Library.LibraryRepository.FolderUpsertInput(
            Path.Join(_root, "library"),
            "Library",
            Enabled: true,
            LibraryName: null,
            DesiredQuality: "podcast",
            ConvertEnabled: false,
            ConvertFormat: null,
            ConvertBitrate: null)).GetAwaiter().GetResult();
        _service = (AutoTagService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        SetField("_settingsService", _settings);
        SetField("_logger", Microsoft.Extensions.Logging.Abstractions.NullLogger<AutoTagService>.Instance);
        SetField("_lastJobFullSaveUtc", new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>());
        SetField("_jobsDir", _root);
        SetField("_reviewStore", _reviewStore);
        SetField("_libraryRepository", libraryRepository);
    }

    private void SetField(string name, object value) => SetField(_service, name, value);

    private static void SetField(AutoTagService service, string name, object value) => typeof(AutoTagService)
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, value);

    private AutoTagService CreateRestartableService(string jobsDir)
    {
        var service = (AutoTagService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        SetField(service, "_settingsService", _settings);
        SetField(service, "_logger", Microsoft.Extensions.Logging.Abstractions.NullLogger<AutoTagService>.Instance);
        SetField(service, "_libraryRepository", _libraryRepository);
        SetField(service, "_queueRepository", _queueRepository);
        SetField(service, "_reviewStore", _reviewStore);
        SetField(service, "_notifications", new DeezSpoTag.Services.Download.Shared.Models.NullNotificationSink());
        SetField(service, "_jobs", new System.Collections.Concurrent.ConcurrentDictionary<string, AutoTagJob>());
        SetField(service, "_admissionClaims", new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_activeJobIds", new System.Collections.Concurrent.ConcurrentDictionary<string, byte>());
        SetField(service, "_activeJobStages", new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_lastActivityLines", new System.Collections.Concurrent.ConcurrentDictionary<string, string>());
        SetField(service, "_stuckRecoveryJobs", new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_jobCancellationSources", new System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.CancellationTokenSource>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_lastRunIndexUpdateUtc", new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_lastJobFullSaveUtc", new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_archivedLogLineCounts", new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_archivedStatusEntryCounts", new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_archiveLocks", new System.Collections.Concurrent.ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase));
        SetField(service, "_archivedRunSummariesCacheLock", new object());
        SetField(service, "_runIndexLock", new object());
        SetField(service, "_jobsDir", jobsDir);
        SetField(service, "_historyDir", Path.Join(_root, "history"));
        SetField(service, "_workersHistoryDir", Path.Join(_root, "workers-history"));
        SetField(service, "_runtimeConfigDir", Path.Join(_root, "runtime"));
        SetField(service, "_lastConfigPath", Path.Join(_root, "last-config.json"));
        SetField(service, "_lastJobPath", Path.Join(_root, "last-job.json"));
        SetField(service, "_runIndexPath", Path.Join(_root, "run-index.json"));
        SetField(service, "_jsonOptions", new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        });
        SetField(service, "_jsonCompactOptions", new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            PropertyNameCaseInsensitive = true
        });
        return service;
    }

    private void Route(AutoTagJob job, TaggingStatusWrap status) => typeof(AutoTagService)
        .GetMethod("RouteReviewFileIfNeeded", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_service, new object[] { job, status });

    [Fact]
    public void FlaggedOnlyAlbumOfArtist_MovesWholeArtistFolderWithArtwork()
    {
        var artistDir = Path.Join(_root, "library", "AltB Artist");
        var albumDir = Path.Join(artistDir, "AltB Album");
        var source = Path.Join(albumDir, "song.flac");
        Directory.CreateDirectory(albumDir);
        File.WriteAllText(source, "audio");
        File.WriteAllText(Path.Join(albumDir, "song.lrc"), "lyrics");
        File.WriteAllText(Path.Join(albumDir, "cover.jpg"), "album cover");
        File.WriteAllText(Path.Join(artistDir, "folder.jpg"), "artist artwork");

        var status = new TaggingStatusWrap { Platform = "shazam", Status = new TaggingStatus
        {
            Status = "review", Path = source, Message = "Identity conflict.",
            SourceTitle = "Queued song", SourceArtist = "AltB Artist"
        }};

        Route(new AutoTagJob { RunIntent = "download_enrichment" }, status);

        var destination = Path.Join(_root, "review", "AltB Artist", "AltB Album", "song.flac");
        Assert.Equal(destination, status.Status.ReviewDestinationPath);
        Assert.True(File.Exists(destination));
        Assert.True(File.Exists(Path.Join(_root, "review", "AltB Artist", "AltB Album", "song.lrc")));
        Assert.True(File.Exists(Path.Join(_root, "review", "AltB Artist", "AltB Album", "cover.jpg")));
        Assert.True(File.Exists(Path.Join(_root, "review", "AltB Artist", "folder.jpg")),
            "artist artwork moves with the artist's only album");
        Assert.False(Directory.Exists(artistDir), "the whole artist folder moved");
        Assert.Equal(DeezSpoTag.Web.Services.Review.ReviewStore.StatusPending,
            _reviewStore.GetById(status.Status.ReviewItemId!)!.Status);
    }

    [Fact]
    public void StartJob_ResumablePersistedJob_RestartsUnderSameIdFromStoredConfig()
    {
        var jobsDir = Path.Join(_root, "restart-jobs");
        Directory.CreateDirectory(jobsDir);
        var stagingDir = Path.Join(_root, "staging");
        Directory.CreateDirectory(stagingDir);
        var audio = Path.Join(stagingDir, "song.flac");
        File.WriteAllText(audio, "audio");
        var configJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["targetFiles"] = new[] { audio },
            ["includeSubfolders"] = true
        });
        const string jobId = "revret-restart-probe";
        var persisted = new AutoTagJob
        {
            Id = jobId,
            Status = AutoTagLiterals.InterruptedStatus,
            RootPath = stagingDir,
            Trigger = AutoTagLiterals.ManualTrigger,
            RunIntent = AutoTagLiterals.RunIntentDownloadEnrichment,
            ProfileId = "profile-1",
            ResumeConfigJson = configJson,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            LastActivityAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        };
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        var persistedPath = Path.Join(jobsDir, jobId + ".json");
        File.WriteAllText(persistedPath, JsonSerializer.Serialize(persisted, jsonOptions));

        // A fresh service instance (simulated restart) re-admits the persisted
        // interrupted job under the same id instead of returning it unlaunched.
        var service = CreateRestartableService(jobsDir);
        var job = service.StartJob(
            stagingDir,
            configJson,
            new AutoTagService.StartJobOptions(
                ProfileId: "profile-1",
                RunIntent: AutoTagLiterals.RunIntentDownloadEnrichment,
                JobId: jobId)).GetAwaiter().GetResult();

        Assert.NotNull(job);
        Assert.Equal(jobId, job!.Id);
        var persistedJson = File.ReadAllText(persistedPath);
        Assert.Contains("resumeConfigJson", persistedJson, StringComparison.Ordinal);
        Assert.Contains(jobId, persistedJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ResumeJobAsync_PersistedCheckpointlessJob_RestartsUnderSameIdFromStoredConfig()
    {
        var jobsDir = Path.Join(_root, "resume-jobs");
        Directory.CreateDirectory(jobsDir);
        var stagingDir = Path.Join(_root, "resume-staging");
        Directory.CreateDirectory(stagingDir);
        var audio = Path.Join(stagingDir, "song.flac");
        File.WriteAllText(audio, "audio");
        var configJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["targetFiles"] = new[] { audio },
            ["includeSubfolders"] = true
        });
        const string jobId = "revret-resume-probe";
        var persisted = new AutoTagJob
        {
            Id = jobId,
            Status = AutoTagLiterals.InterruptedStatus,
            RootPath = stagingDir,
            Trigger = AutoTagLiterals.ManualTrigger,
            RunIntent = AutoTagLiterals.RunIntentManualEnrichment,
            ProfileId = "profile-1",
            ResumeConfigJson = configJson,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            LastActivityAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        };
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        var persistedPath = Path.Join(jobsDir, jobId + ".json");
        File.WriteAllText(persistedPath, JsonSerializer.Serialize(persisted, jsonOptions));

        // The full restart path: a fresh service resumes the persisted,
        // checkpoint-less job under its own id from the stored config.
        var service = CreateRestartableService(jobsDir);
        var outcome = service.ResumeJobAsync(jobId).GetAwaiter().GetResult();

        Assert.NotNull(outcome);
        Assert.True(outcome!.Success, outcome.Error);
        Assert.Equal(jobId, outcome.ResumedJobId);
        var persistedJson = File.ReadAllText(persistedPath);
        Assert.Contains("resumeConfigJson", persistedJson, StringComparison.Ordinal);
        Assert.Contains(jobId, persistedJson, StringComparison.Ordinal);
    }

    [Fact]
    public void StartJob_CallerSuppliedId_SaveFailure_ReturnsFailedAndExposesNothing()
    {
        // The jobs directory is a regular file, so durable admission cannot save.
        var jobsFile = Path.Join(_root, "jobs-file");
        File.WriteAllText(jobsFile, "not a directory");
        var stagingDir = Path.Join(_root, "unsavable-staging");
        Directory.CreateDirectory(stagingDir);
        var audio = Path.Join(stagingDir, "song.flac");
        File.WriteAllText(audio, "audio");
        var configJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["targetFiles"] = new[] { audio },
            ["includeSubfolders"] = true
        });

        var service = CreateRestartableService(jobsFile);
        var job = service.StartJob(
            stagingDir,
            configJson,
            new AutoTagService.StartJobOptions(
                ProfileId: "profile-1",
                RunIntent: AutoTagLiterals.RunIntentManualEnrichment,
                JobId: "revret-unsavable")).GetAwaiter().GetResult();

        Assert.NotNull(job);
        Assert.Equal(AutoTagLiterals.FailedStatus, job!.Status);
        Assert.True(service.GetJob("revret-unsavable") is null,
            "a job that could not be durably saved is never exposed in memory");
    }

    [Fact]
    public void StartJob_ExistingLiveJobWithDifferentTargets_ReturnsExistingWithoutDuplicate()
    {
        var jobsDir = Path.Join(_root, "live-jobs");
        Directory.CreateDirectory(jobsDir);
        var stagingDir = Path.Join(_root, "live-staging");
        Directory.CreateDirectory(stagingDir);
        var audioA = Path.Join(stagingDir, "a.flac");
        var audioB = Path.Join(stagingDir, "b.flac");
        File.WriteAllText(audioA, "a");
        File.WriteAllText(audioB, "b");

        var service = CreateRestartableService(jobsDir);
        var jobs = (System.Collections.Concurrent.ConcurrentDictionary<string, AutoTagJob>)typeof(AutoTagService)
            .GetField("_jobs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        var active = (System.Collections.Concurrent.ConcurrentDictionary<string, byte>)typeof(AutoTagService)
            .GetField("_activeJobIds", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        var existing = new AutoTagJob
        {
            Id = "revret-live",
            Status = AutoTagLiterals.RunningStatus,
            RootPath = stagingDir,
            ResumeConfigJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["targetFiles"] = new[] { audioA }
            })
        };
        jobs[existing.Id] = existing;
        active[existing.Id] = 0;

        var configB = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["targetFiles"] = new[] { audioB },
            ["includeSubfolders"] = true
        });
        var returned = service.StartJob(
            stagingDir,
            configB,
            new AutoTagService.StartJobOptions(
                ProfileId: "profile-1",
                RunIntent: AutoTagLiterals.RunIntentManualEnrichment,
                JobId: "revret-live")).GetAwaiter().GetResult();

        Assert.Same(existing, returned);
        Assert.Single(jobs);
    }

    public void Dispose() { _scope.Dispose(); Directory.Delete(_root, recursive: true); }
}
