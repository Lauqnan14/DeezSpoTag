using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Navidrome;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.CoverPort;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[CollectionDefinition("AutoTag consistency lifecycle", DisableParallelization = true)]
public sealed class AutoTagConsistencyLifecycleCollection;

/// <summary>
/// Full local path: a real <see cref="AutoTagService"/> job (provider-free AutoTag with Genre
/// Intelligence) -> physical tags -> the service's own known-file ingestion -> SQLite reopen.
/// No live providers, NAS or manual scanner/repository ingestion calls are involved: the only
/// ingestion is the one the service performs in its post-processing finalization.
/// </summary>
[Collection("AutoTag consistency lifecycle")]
public sealed class AutoTagConsistencyLifecycleTest
{
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task FinalReport_ReadsPhysicalTagsAfterReconciliationAndPreservesProviderSnapshots()
    {
        using var scope = new TempDataScope();
        using var harness = await Harness.CreateAsync(scope.Root, scope.Root, gatedRunner: true);
        var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
        SeedTags(path);
        var completion = new TaskCompletionSource<AutoTagJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.JobCompleted += job => completion.TrySetResult(job);
        var started = Assert.IsType<AutoTagJob>(await harness.Service.StartJob(scope.Root,
            BuildConfig(path, includeFolderUniformity: false), InPlaceOptions()));
        await harness.RunnerGate!.Ready.Task.WaitAsync(JobTimeout);
        var beforeFinalization = Assert.IsType<AutoTagTagDiff>(harness.Service.GetTagDiff(started.Id, path));
        var originalBefore = JsonSerializer.Serialize(beforeFinalization.Before);
        var platformHistory = JsonSerializer.Serialize(beforeFinalization.PlatformDiffs);
        // The actual batch reconciler runs after the platform callbacks that capture snapshots.
        var runnerType = typeof(LocalAutoTagRunner);
        var planType = runnerType.GetNestedType("AutoTagRunPlan", BindingFlags.NonPublic)!;
        var plan = RuntimeHelpers.GetUninitializedObject(planType);
        planType.GetProperty("Config")!.SetValue(plan, new LocalAutoTagRunner.AutoTagRunnerConfig());
        planType.GetProperty("TagSettings")!.SetValue(plan, new TagSettings());
        planType.GetProperty("EffectivePlatforms")!.SetValue(plan, new List<string>());
        var identity = DeezSpoTag.Core.Models.AlbumIdentity.Empty with { CanonicalAlbumArtist = "Reconciled Artist" };
        await (Task)runnerType.GetMethod("ReconcileAlbumIdentityFileAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [plan, path, identity, new HashSet<string>(["albumArtist"], StringComparer.OrdinalIgnoreCase), CancellationToken.None])!;
        harness.RunnerGate.Release();
        var finished = await completion.Task.WaitAsync(JobTimeout);
        Assert.Equal("completed", finished.Status);
        using var physical = TagLib.File.Create(path);
        Assert.Equal(new[] { "Reconciled Artist" }, physical.Tag.AlbumArtists);
        var finalDiff = Assert.IsType<AutoTagTagDiff>(harness.Service.GetTagDiff(finished.Id, path));
        Assert.Equal(new[] { "Reconciled Artist" }, finalDiff.After!.Tags["ALBUMARTIST"]);
        var loadPersisted = () => (Dictionary<string, AutoTagTagDiff>)typeof(AutoTagService)
            .GetMethod("LoadPersistedTagDiffs", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(harness.Service, [finished.Id])!;
        // The job is observable as completed before its final diff snapshot is
        // flushed. Wait for that snapshot with a bounded deadline instead of
        // assuming a particular write ordering under load.
        Dictionary<string, AutoTagTagDiff> persisted;
        var deadline = DateTime.UtcNow + JobTimeout;
        do
        {
            persisted = loadPersisted();
            if (persisted.ContainsKey(path)) break;
            await Task.Delay(50);
        } while (DateTime.UtcNow < deadline);
        Assert.True(persisted.ContainsKey(path), "The final diff snapshot was not persisted for " + path);
        Assert.Equal(new[] { "Reconciled Artist" }, persisted[path].After!.Tags["ALBUMARTIST"]);
        var lastProvider = beforeFinalization.PlatformDiffs.Last(step => step.After is not null).Platform;
        var displayed = Assert.IsType<AutoTagTagDiff>(harness.Service.GetTagDiff(finished.Id, path, lastProvider));
        Assert.Equal("finalization", displayed.TargetPlatform);
        Assert.True(displayed.IsFinalPlatformDiff);
        Assert.Equal(new[] { "Reconciled Artist" }, displayed.After!.Tags["ALBUMARTIST"]);
        Assert.Contains(finalDiff.Rows, row => row.Label == "Album Artists" && row.After == "Reconciled Artist");
        Assert.DoesNotContain(finalDiff.Rows, row => row.Label == "Tag: ALBUMARTIST");
        // Reopening the persisted archive must produce the same logical rows and
        // step comparison as the live job, with no recomputation drift.
        var archivedDisplayed = (AutoTagTagDiff)typeof(AutoTagService)
            .GetMethod("SelectRequestedPlatformDiff", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [persisted[path], lastProvider])!;
        Assert.Equal(displayed.Rows.Select(row => (row.Label, row.Before, row.After, row.BeforeDetail, row.AfterDetail)),
            archivedDisplayed.Rows.Select(row => (row.Label, row.Before, row.After, row.BeforeDetail, row.AfterDetail)));
        Assert.Equal(displayed.StageAvailable, archivedDisplayed.StageAvailable);
        Assert.Equal(displayed.StagePlatform, archivedDisplayed.StagePlatform);
        Assert.Equal(displayed.StageRows.Select(row => (row.Label, row.Before, row.After, row.BeforeDetail, row.AfterDetail)),
            archivedDisplayed.StageRows.Select(row => (row.Label, row.Before, row.After, row.BeforeDetail, row.AfterDetail)));
        Assert.Equal(originalBefore, JsonSerializer.Serialize(finalDiff.Before));
        Assert.Equal(platformHistory, JsonSerializer.Serialize(finalDiff.PlatformDiffs.Where(step => step.Platform != "finalization")));
    }

    [Fact]
    public async Task ArchivedDiff_StyleMoodMoveStep_MatchesLiveThroughPublicLookup()
    {
        using var scope = new TempDataScope();
        using var harness = await Harness.CreateAsync(scope.Root, scope.Root, gatedRunner: true);
        var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
        SeedTags(path);
        using (var seed = TagLib.File.Create(path))
        {
            var xiph = (TagLib.Ogg.XiphComment)seed.GetTag(TagLib.TagTypes.Xiph, true);
            xiph.SetField("STYLE", ["Amapiano", "Happy"]);
            xiph.RemoveField("MOOD");
            seed.Save();
        }

        var completion = new TaskCompletionSource<AutoTagJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.JobCompleted += job => completion.TrySetResult(job);
        var started = Assert.IsType<AutoTagJob>(await harness.Service.StartJob(scope.Root,
            BuildConfig(path, includeFolderUniformity: false), InPlaceOptions()));
        await harness.RunnerGate!.Ready.Task.WaitAsync(JobTimeout);

        // Capture a real provider step: before snapshot with the leak, then the
        // physical Style -> Mood correction, then the after snapshot. The gated
        // runner has already finished its inner run, so restore the leaked
        // state first — the capture reads whatever is on disk right now.
        using (var leaked = TagLib.File.Create(path))
        {
            var xiph = (TagLib.Ogg.XiphComment)leaked.GetTag(TagLib.TagTypes.Xiph, true);
            xiph.SetField("STYLE", ["Amapiano", "Happy"]);
            xiph.RemoveField("MOOD");
            leaked.Save();
        }

        var capture = typeof(AutoTagService)
            .GetMethod("TryCaptureTagDiff", BindingFlags.NonPublic | BindingFlags.Instance)!;
        capture.Invoke(harness.Service,
        [
            started,
            new TaggingStatusWrap
            {
                Platform = "audiomack",
                Status = new TaggingStatus { Path = path, Status = "tagging" }
            }
        ]);
        using (var corrected = TagLib.File.Create(path))
        {
            var xiph = (TagLib.Ogg.XiphComment)corrected.GetTag(TagLib.TagTypes.Xiph, true);
            xiph.SetField("STYLE", ["Amapiano"]);
            xiph.SetField("MOOD", ["Happy"]);
            corrected.Save();
        }
        capture.Invoke(harness.Service,
        [
            started,
            new TaggingStatusWrap
            {
                Platform = "audiomack",
                Status = new TaggingStatus { Path = path, Status = "tagged" }
            }
        ]);
        harness.RunnerGate.Release();
        var finished = await completion.Task.WaitAsync(JobTimeout);
        Assert.Equal("completed", finished.Status);

        // The archived tag-diffs.json alone (checkpoints deleted, no live-job
        // lookup) must still carry the Style/Mood step.
        var checkpointDirectory = (string)typeof(AutoTagService)
            .GetMethod("GetRunTagDiffCheckpointDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(harness.Service, [finished.Id])!;
        if (Directory.Exists(checkpointDirectory))
        {
            Directory.Delete(checkpointDirectory, recursive: true);
        }

        var archivedOnly = (Dictionary<string, AutoTagTagDiff>)typeof(AutoTagService)
            .GetMethod("ReadRunTagDiffs", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(harness.Service, [finished.Id])!;
        Assert.True(archivedOnly.TryGetValue(path, out var archivedDiff), "tag-diffs.json must contain the run diff");
        Assert.Contains(archivedDiff!.PlatformDiffs, step =>
            string.Equals(step.Platform, "audiomack", StringComparison.OrdinalIgnoreCase)
            && step.Before is not null && step.After is not null);

        var live = Assert.IsType<AutoTagTagDiff>(harness.Service.GetTagDiff(finished.Id, path, "audiomack"));
        Assert.True(live.StageAvailable);
        var liveStyle = Assert.Single(live.StageRows, row => row.Label == "Style");
        Assert.Contains("Happy", liveStyle.Before);
        Assert.Equal("Amapiano", liveStyle.After);
        var liveMood = Assert.Single(live.StageRows, row => row.Label == "Mood");
        Assert.Equal("Happy", liveMood.After);

        // A genuinely fresh service has no in-memory job or diff for this run:
        // the result must come from the persisted job and its tag-diff archive.
        using var reopened = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root, reuseData: true);
        var archived = Assert.IsType<AutoTagTagDiff>(reopened.Service.GetTagDiff(finished.Id, path, "audiomack"));
        static IEnumerable<(string, string, string, string?, string?, string?)> Project(IEnumerable<AutoTagDiffRow> rows)
            => rows.Select(row => (row.Label, row.Before, row.After, row.BeforeDetail, row.AfterDetail, row.RetainedSource));
        Assert.Equal(Project(live.Rows), Project(archived.Rows));
        Assert.Equal(live.StageAvailable, archived.StageAvailable);
        Assert.Equal(live.StagePlatform, archived.StagePlatform);
        Assert.Equal(Project(live.StageRows), Project(archived.StageRows));
        Assert.Contains(archived.StageRows, row => row.Label == "Style" && row.After == "Amapiano");
        Assert.Contains(archived.StageRows, row => row.Label == "Mood" && row.After == "Happy");

        var liveFinal = Assert.IsType<AutoTagTagDiff>(harness.Service.GetTagDiff(finished.Id, path));
        var archivedFinal = Assert.IsType<AutoTagTagDiff>(reopened.Service.GetTagDiff(finished.Id, path));
        Assert.Equal(Project(liveFinal.Rows), Project(archivedFinal.Rows));
    }

    [Theory]
    [InlineData("tidal", "stereo", true, 6)]
    [InlineData("tidal", "atmos", false, 3)]
    public async Task DownloadEnrichment_KeepsQueuedReleaseNumbering(
        string engine, string contentType, bool overwrite, int trackNumber)
    {
        using var scope = new TempDataScope();
        var catalogHandler = new AcceptingItunesHandler("Consistency Test Title", "Consistency Artist");
        using var catalog = new HttpClient(catalogHandler);
        var libraryRoot = Path.Combine(scope.Root, "Library");
        using var harness = await Harness.CreateAsync(scope.Root, libraryRoot,
            itunesMatcher: new ItunesMatcher(new ItunesClient(catalog, NullLogger<ItunesClient>.Instance)));
        var staging = Path.Combine(scope.Root, "_incoming");
        var payload = new DeezSpoTag.Services.Download.Tidal.TidalQueueItem
        {
            Title = "Consistency Test Title", Artist = "Consistency Artist", Album = "Consistency Album",
            TrackNumber = trackNumber, TrackTotal = 12, DiscNumber = 2, DiscTotal = 2, Position = 37,
            ContentType = contentType
        };
        var settings = new DeezSpoTagSettings { TracknameTemplate = "%tracknumber% - %title%", DownloadLocation = staging };
        var templates = new DeezSpoTag.Services.Download.Utils.EnhancedPathTemplateProcessor(
            NullLogger<DeezSpoTag.Services.Download.Utils.EnhancedPathTemplateProcessor>.Instance);
        var track = DeezSpoTag.Services.Download.Shared.EngineAudioPostDownloadHelper
            .BuildTrackContext(payload, settings, templates, engine, "123");
        var stem = $"{trackNumber:D2} - Consistency Test Title";
        Assert.Equal(stem, track.PathResult.Filename);
        var extension = contentType == "atmos" ? ".m4a" : ".flac";
        var path = CreateAudio(staging, track.PathResult.Filename + extension, atmos: contentType == "atmos");
        var tagger = new DeezSpoTag.Services.Download.Utils.AudioTagger(
            NullLogger<DeezSpoTag.Services.Download.Utils.AudioTagger>.Instance,
            harness.Provider.GetRequiredService<DeezSpoTagSettingsService>());
        await tagger.TagTrackAsync(extension, path, track.Track, new TagSettings
        {
            Title = true, Artist = true, Album = true, TrackNumber = true, TrackTotal = true,
            DiscNumber = true, DiscTotal = true, Genre = false
        });
        var lyricsPath = Path.ChangeExtension(path, ".lrc");
        await File.WriteAllTextAsync(lyricsPath, "[00:00.00] Test lyrics");
        var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
        await queue.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: "numbering", Engine: engine, ArtistName: payload.Artist, TrackTitle: payload.Title,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null,
            DurationMs: null, DestinationFolderId: 1, QualityRank: null, QueueOrder: null, ContentType: contentType,
            Status: "completed", PayloadJson: JsonSerializer.Serialize(new
            {
                filePath = path, payload.Album, payload.TrackNumber, payload.TrackTotal, payload.DiscNumber, payload.DiscTotal,
                files = new[] { new { path }, new { path = lyricsPath } }
            }), Progress: 100, Downloaded: 1, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));
        var queued = Assert.IsType<DownloadQueueItem>(await queue.GetByUuidAsync("numbering"));

        var config = JsonSerializer.Serialize(new
        {
            platforms = new[] { "itunes" },
            tags = new[] { "genre", "trackNumber", "trackTotal", "discNumber", "discTotal", "album" },
            targetFiles = new[] { path },
            enableShazam = false,
            overwrite
        });
        config = DownloadOrchestrationService.AddQueuedReleaseNumbering(config, [queued], [path], staging);
        var configPath = Path.Combine(scope.Root, "numbering-enrichment.json");
        await File.WriteAllTextAsync(configPath, config);
        var result = await harness.Provider.GetRequiredService<IAutoTagRunner>().RunAsync(
            new AutoTagRunRequest("numbering", staging, configPath, _ => { }, _ => { }), CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.True(catalogHandler.Requests > 0);

        var moveService = new AutoTagDownloadMoveService(queue,
            harness.Provider.GetRequiredService<DeezSpoTagSettingsService>(),
            harness.Provider.GetRequiredService<LibraryRepository>(),
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<QuickTagService>(), NullLogger<AutoTagDownloadMoveService>.Instance);
        var moved = await moveService.MoveForRootWithSummaryAsync(staging,
            new AutoTagOrganizerOptions { BatchScopedFilesOnly = true }, [path], [], CancellationToken.None);
        Assert.Equal(0, moved.FailedCount);
        var finalPath = Path.Combine(libraryRoot, stem + extension);
        var finalLyrics = Path.Combine(libraryRoot, stem + ".lrc");
        Assert.True(File.Exists(finalLyrics));
        var reloaded = Assert.IsType<DownloadQueueItem>(await queue.GetByUuidAsync("numbering"));
        Assert.Contains(finalPath, reloaded.FinalDestinationsJson);
        Assert.Contains(finalLyrics, reloaded.FinalDestinationsJson);
        using var tagged = TagLib.File.Create(finalPath);
        Assert.Equal("Consistency Album", tagged.Tag.Album);
        Assert.Equal((uint)trackNumber, tagged.Tag.Track);
        Assert.Equal(12u, tagged.Tag.TrackCount);
        Assert.Equal(2u, tagged.Tag.Disc);
        Assert.Equal(2u, tagged.Tag.DiscCount);
    }

    [Theory]
    [InlineData("aye")]
    [InlineData("llcoolj")]
    [InlineData("isrc-only")]
    public async Task BenignShazamCandidatesCompleteTheRealLifecycleWithoutReviewMove(string scenario)
    {
        using var scope = new TempDataScope();
        var previousPython = Environment.GetEnvironmentVariable("SHAZAM_PYTHON");
        Environment.SetEnvironmentVariable("SHAZAM_PYTHON",
            File.Exists("/usr/bin/python3") ? "/usr/bin/python3" : previousPython);
        try
        {
            var environment = new TestEnvironment(scope.Root);
            WriteShazamRecognitionScript(scope.Root, scenario);
            using var shazam = CreateAvailableShazamService(environment);
            Assert.True(shazam.IsAvailable, "fake recognizer probe must be available");
            var (catalogTitle, catalogArtist, candidateTitle, candidateIsrc) = scenario switch
            {
                "aye" => ("Aye [Explicit]", "Lil Uzi Vert", "Aye (feat. Travis Scott)", "USAT22306849"),
                "llcoolj" => ("Mama Said Knock You Out", "LL COOL J", "Mama Said Knock You Out", "USDJ29000008"),
                _ => ("Song Number One", "Test Performer", "Song Number One", "USDJ29000008")
            };
            var catalogHandler = new AcceptingItunesHandler(catalogTitle, catalogArtist);
            using var catalog = new HttpClient(catalogHandler);
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root,
                itunesMatcher: new ItunesMatcher(new ItunesClient(catalog, NullLogger<ItunesClient>.Instance)),
                shazamRecognition: shazam);
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var currentSettings = settings.LoadSettings();
            currentSettings.ReviewFolderPath = Path.Combine(scope.Root, "review");
            currentSettings.DownloadLocation = scope.Root;
            currentSettings.SaveArtwork = false;
            currentSettings.EmbedMaxQualityCover = false;
            settings.SaveSettings(currentSettings);
            await EnableShazamThroughProfile(harness);

            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
            WriteShazamSourceTags(path, scenario);
            var before = ReadShazamTags(path);
            var catalogCallsBefore = catalogHandler.Requests;

            var config = JsonSerializer.Serialize(new
            {
                platforms = new[] { "shazam", "itunes" },
                tags = new[] { "genre", "style", "language", "releaseDate" },
                targetFiles = new[] { path },
                enableShazam = true,
                parseFilename = false,
                genreIntelligence = new { enabled = true },
                custom = new { shazam = new { id_first = false } },
                enhancement = new { }
            });

            var shazamOptions = new AutoTagService.StartJobOptions
            {
                Trigger = "manual",
                RunIntent = "download_enrichment",
                SelectedEnhancementFeatures = ["tag-gap-fill"]
            };
            var recognitionsBefore = RecognitionCount(scope.Root);
            var job = await RunJobAsync(harness.Service, scope.Root, config, shazamOptions);
            Assert.True(RecognitionCount(scope.Root) > recognitionsBefore,
                "StartJob itself must invoke the synthetic recognizer");
            Assert.True(string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase),
                $"status={job.Status} error={job.Error} logs=[{string.Join(" | ", job.Logs)}]");
            Assert.Null(job.Error);
            Assert.True(File.Exists(path), "a benign candidate must not move the source file");
            Assert.Equal(0, job.ReviewCount);
            Assert.DoesNotContain(job.StatusHistory,
                status => string.Equals(status.Status?.Status?.Status, "review", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(job.StatusHistory, status =>
                string.Equals(status.Status?.Platform, "itunes", StringComparison.OrdinalIgnoreCase)
                && string.Equals(status.Status?.Status?.Status, "tagged", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(job.StatusHistory, status =>
                string.Equals(status.Status?.Status?.Outcome, "genre_intelligence_written", StringComparison.Ordinal));

            var shazamStatuses = job.StatusHistory.Where(status =>
                string.Equals(status.Status?.Platform, "shazam", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.NotEmpty(shazamStatuses);
            Assert.Contains(shazamStatuses, status =>
                !string.Equals(status.Status?.Status?.Status, "review", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status.Status?.Status?.Outcome, "fingerprint_conflict", StringComparison.OrdinalIgnoreCase));
            var recognitionLog = File.ReadAllText(Path.Combine(scope.Root, "recognitions.txt"));
            Assert.Contains(candidateTitle, recognitionLog, StringComparison.Ordinal);
            Assert.Contains(candidateIsrc, recognitionLog, StringComparison.Ordinal);

            var forbiddenOutcomes = new[] { "provider_error", "timeout", "unavailable", "recognizer_error", "recognizer_unavailable" };
            Assert.DoesNotContain(shazamStatuses, status =>
                string.Equals(status.Status?.Status?.Status, "error", StringComparison.OrdinalIgnoreCase)
                || (status.Status?.Status?.Outcome is { } outcome
                    && forbiddenOutcomes.Contains(outcome, StringComparer.OrdinalIgnoreCase)));
            if (scenario == "aye")
            {
                Assert.Contains(shazamStatuses, status =>
                    string.Equals(status.Status?.Status?.Status, "tagged", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(status.Status?.Status?.Outcome, "matched_no_changes", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                Assert.Contains(shazamStatuses, status =>
                    string.Equals(status.Status?.Status?.Status, "skipped", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(status.Status?.Status?.Outcome, "fingerprint_conflict", StringComparison.OrdinalIgnoreCase));
            }

            var shazamAt = shazamStatuses.Min(status => status.Timestamp);
            var itunesTaggedAt = job.StatusHistory
                .Where(status => string.Equals(status.Status?.Platform, "itunes", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(status.Status?.Status?.Status, "tagged", StringComparison.OrdinalIgnoreCase))
                .Min(status => status.Timestamp);
            Assert.True(shazamAt <= itunesTaggedAt,
                "recognition and candidate disposition must precede the compatible provider write");
            var after = ReadShazamTags(path);
            Assert.Equal(before.Title, after.Title);
            Assert.Equal(before.Artist, after.Artist);
            Assert.Equal(before.Album, after.Album);
            Assert.Equal(before.Isrc, after.Isrc);
            Assert.Equal(before.Performers, after.Performers);
            Assert.Equal(before.Artwork, after.Artwork);
            // The later provider wrote a nonidentity field that was absent before.
            Assert.Empty(before.Genres);
            Assert.Contains("Jazz", after.Genres);
            Assert.True(catalogHandler.Requests > catalogCallsBefore,
                "the later provider must actually be called after the rejected candidate");

            // A genuinely fresh service has no cached job: everything below is read
            // from the persisted job, history and archive files.
            var reopenHandler = new AcceptingItunesHandler(catalogTitle, catalogArtist);
            using var reopenCatalog = new HttpClient(reopenHandler);
            using var reopenShazam = CreateAvailableShazamService(new TestEnvironment(scope.Root));
            using var reopened = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root,
                itunesMatcher: new ItunesMatcher(new ItunesClient(reopenCatalog, NullLogger<ItunesClient>.Instance)),
                shazamRecognition: reopenShazam,
                reuseData: true);
            var reopenSettings = reopened.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var reopenCurrent = reopenSettings.LoadSettings();
            reopenCurrent.ReviewFolderPath = Path.Combine(scope.Root, "review");
            reopenCurrent.DownloadLocation = scope.Root;
            reopenCurrent.SaveArtwork = false;
            reopenCurrent.EmbedMaxQualityCover = false;
            reopenSettings.SaveSettings(reopenCurrent);
            await EnableShazamThroughProfile(reopened);

            var persisted = reopened.Service.GetJob(job.Id);
            Assert.NotNull(persisted);
            Assert.Equal("completed", persisted!.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(0, persisted.ReviewCount);
            var archivedStatuses = (List<TaggingStatusSnapshot>)typeof(AutoTagService)
                .GetMethod("ReadRunStatusHistory", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(reopened.Service, [job.Id])!;
            Assert.Contains(archivedStatuses, status =>
                string.Equals(status.Status?.Platform, "itunes", StringComparison.OrdinalIgnoreCase)
                && string.Equals(status.Status?.Status?.Status, "tagged", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(path));
            Assert.False(Directory.Exists(Path.Combine(scope.Root, "review")),
                "a benign rejection must not create a review report or move");
            var afterReopen = ReadShazamTags(path);
            Assert.Equal(before.Title, afterReopen.Title);
            Assert.Equal(before.Artist, afterReopen.Artist);
            Assert.Equal(before.Album, afterReopen.Album);
            Assert.Equal(before.Isrc, afterReopen.Isrc);
            Assert.Equal(before.Performers, afterReopen.Performers);
            Assert.Equal(before.Artwork, afterReopen.Artwork);

            var catalogCallsAtReopen = reopenHandler.Requests;
            // Re-open eligibility for the repeat run: with every selected field
            // populated and overwrite disabled, providers correctly skip with
            // no_eligible_tags whether Genre Intelligence is enabled or not.
            // Clearing GENRE makes the provider chain eligible again, which is
            // what proves the reopened service really re-runs recognition
            // instead of serving a cached in-memory result.
            using (var clearGenre = TagLib.File.Create(path))
            {
                clearGenre.Tag.Genres = [];
                clearGenre.Save();
            }
            var repeatRecognitionsBefore = RecognitionCount(scope.Root);
            var repeated = await RunJobAsync(reopened.Service, scope.Root, config, shazamOptions);
            Assert.True(RecognitionCount(scope.Root) > repeatRecognitionsBefore,
                "the reopened StartJob must invoke the recognizer again");
            Assert.Equal("completed", repeated.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(0, repeated.ReviewCount);
            Assert.True(File.Exists(path));
            Assert.Equal(before.Performers, ReadShazamTags(path).Performers);
            Assert.Equal(before.Artwork, ReadShazamTags(path).Artwork);
            Assert.True(RecognitionCount(scope.Root) - repeatRecognitionsBefore <= 2,
                "repeat recognition must stay within the bounded two-window budget");
            Assert.True(reopenHandler.Requests - catalogCallsAtReopen <= 1,
                "repeat provider lookup must not fan out");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHAZAM_PYTHON", previousPython);
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task DownloadEnrichment_ThrottledFingerprintKeepsProviderFlowAndReportsUnverified()
    {
        using var scope = new TempDataScope();
        var previousPython = Environment.GetEnvironmentVariable("SHAZAM_PYTHON");
        Environment.SetEnvironmentVariable("SHAZAM_PYTHON",
            File.Exists("/usr/bin/python3") ? "/usr/bin/python3" : previousPython);
        try
        {
            var environment = new TestEnvironment(scope.Root);
            var script = Path.Combine(scope.Root, "Tools", "shazam_port", "recognize.py");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, """
                import json,sys,pathlib
                with open(pathlib.Path(sys.argv[1]).with_name('recognitions.txt'),'a') as f:f.write('run\n')
                print(json.dumps({'ok':False,'rateLimited':True,'error':'rate limited the request'}))
                sys.exit(1)
                """);
            using var shazam = CreateAvailableShazamService(environment);
            using var catalog = new HttpClient(new AcceptingItunesHandler("Song Number One", "Test Performer"));
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root,
                itunesMatcher: new ItunesMatcher(new ItunesClient(catalog, NullLogger<ItunesClient>.Instance)),
                shazamRecognition: shazam);
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = scope.Root;
            current.SaveArtwork = false;
            current.EmbedMaxQualityCover = false;
            settings.SaveSettings(current);
            await EnableShazamThroughProfile(harness);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
            WriteShazamSourceTags(path, "isrc-only");
            var config = JsonSerializer.Serialize(new
            {
                platforms = new[] { "shazam", "itunes" },
                tags = new[] { "genre" },
                targetFiles = new[] { path },
                enableShazam = true,
                parseFilename = false,
                custom = new { shazam = new { id_first = false } },
                enhancement = new { }
            });
            var job = await RunJobAsync(harness.Service, scope.Root, config,
                new AutoTagService.StartJobOptions
                {
                    Trigger = "manual",
                    RunIntent = "download_enrichment",
                    SelectedEnhancementFeatures = ["tag-gap-fill"]
                });

            Assert.Equal("completed", job.Status, StringComparer.OrdinalIgnoreCase);
            Assert.True(job.StatusHistory.Any(status =>
                status.Status?.Platform == "shazam"
                && status.Status?.Status?.Outcome == "provider_error"),
                $"statuses=[{string.Join(" | ", job.StatusHistory.Select(status =>
                    $"{status.Status?.Platform}:{status.Status?.Status?.Outcome}:{status.Status?.Status?.Status}:{status.Status?.Status?.Message}"))}] logs=[{string.Join(" | ", job.Logs)}]");
            Assert.DoesNotContain(job.StatusHistory, status =>
                status.Status?.Platform == "shazam" && status.Status?.Status?.Outcome == "not_in_catalog");
            Assert.Contains(job.StatusHistory, status =>
                status.Status?.Platform == "itunes" && status.Status?.Status?.Status == "tagged");
            Assert.True(File.Exists(path));
            var recognitionLogPath = Path.Combine(Path.GetDirectoryName(path)!, "recognitions.txt");
            Assert.True(File.Exists(recognitionLogPath),
                $"recognizer not invoked; statuses=[{string.Join(" | ", job.StatusHistory.Select(status =>
                    $"{status.Status?.Platform}:{status.Status?.Status?.Outcome}:{status.Status?.Status?.Status}:{status.Status?.Status?.Message}"))}] logs=[{string.Join(" | ", job.Logs)}]");
            Assert.Single(File.ReadAllLines(recognitionLogPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHAZAM_PYTHON", previousPython);
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed class EmptyShazamDiscoveryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            });
    }

    private sealed class AcceptingItunesHandler(string title, string artist) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var body = $$"""
                {"resultCount":1,"results":[{"wrapperType":"track","kind":"song","trackId":991001,
                "collectionId":991010,"artistId":991020,"trackName":"{{title}}","artistName":"{{artist}}",
                "collectionName":"Fixture","primaryGenreName":"Jazz","trackTimeMillis":16000,
                "releaseDate":"2020-01-01T00:00:00Z","trackNumber":1,"trackCount":1,"discNumber":1,"discCount":1}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task EnableShazamThroughProfile(Harness harness)
    {
        var profiles = await harness.Provider.GetRequiredService<TaggingProfileService>().LoadAsync();
        var profile = profiles.First(item => item.Id == "lifecycle-profile");
        profile.AutoTag.Data["enableShazam"] = JsonSerializer.SerializeToElement(true);
        profile.AutoTag.Data["enableShazamFallback"] = JsonSerializer.SerializeToElement(true);
        profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(true);
        await harness.Provider.GetRequiredService<TaggingProfileService>().SaveAsync(profiles);
    }

    private static void WriteShazamRecognitionScript(string root, string scenario)
    {
        var script = Path.Combine(root, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        var (id, title, artist, isrc) = scenario switch
        {
            "aye" => ("aye", "Aye (feat. Travis Scott)", "Lil Uzi Vert", "USAT22306849"),
            "llcoolj" => ("6021058", "Mama Said Knock You Out", "LL COOL J", "USDJ29000008"),
            _ => ("song", "Song Number One", "Test Performer", "USDJ29000008")
        };
        var summary = JsonSerializer.Serialize(new { trackId = id, title, artist, isrc });
        var logPath = Path.Combine(root, "recognitions.txt");
        File.WriteAllText(script, "import json,sys\n" +
            "with open(" + JsonSerializer.Serialize(logPath) + ",'a') as f:f.write(sys.argv[1]+'|'+" +
            JsonSerializer.Serialize(title) + "+'|'+" + JsonSerializer.Serialize(isrc ?? string.Empty) + "+'|'+" +
            "(sys.argv[sys.argv.index('--signature-seconds')+1] if '--signature-seconds' in sys.argv else '12')+'\\n')\n" +
            "print(json.dumps({'ok':True,'matched':True,'summary':json.loads(" +
            JsonSerializer.Serialize(summary) + ")}))");
    }

    private static int RecognitionCount(string root)
    {
        var path = Path.Combine(root, "recognitions.txt");
        return File.Exists(path) ? File.ReadAllLines(path).Length : 0;
    }

    private static ShazamRecognitionService CreateAvailableShazamService(TestEnvironment environment)
    {
        var discovery = new ShazamDiscoveryService(new HttpClient(new EmptyShazamDiscoveryHandler()),
            NullLogger<ShazamDiscoveryService>.Instance, environment);
        var service = new ShazamRecognitionService(environment, discovery, NullLogger<ShazamRecognitionService>.Instance);
        typeof(ShazamRecognitionService)
            .GetMethod("RecordRuntimeProbeResult", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [true, false, null, DateTimeOffset.UtcNow]);
        typeof(ShazamRecognitionService)
            .GetField("_runtimeProbeCheckedAtUtc", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, DateTimeOffset.UtcNow.AddYears(1));
        return service;
    }

    private static void WriteShazamSourceTags(string path, string scenario)
    {
        using var audio = TagLib.File.Create(path);
        if (scenario == "aye")
        {
            audio.Tag.Title = "Aye [Explicit]";
            audio.Tag.Performers = ["Lil Uzi Vert", "Travis Scott"];
            audio.Tag.Album = "Pluto x Baby Pluto";
            audio.Tag.ISRC = "USAT22306849";
        }
        else if (scenario == "llcoolj")
        {
            audio.Tag.Title = "Mama Said Knock You Out";
            audio.Tag.Performers = ["LL COOL J"];
            audio.Tag.Album = "Austin City Limits - Live";
            audio.Tag.ISRC = "FR5R00907805";
        }
        else
        {
            audio.Tag.Title = "Song Number One";
            audio.Tag.Performers = ["Test Performer"];
            audio.Tag.Album = "Original Album";
            audio.Tag.ISRC = "USAAA2600001";
        }
        audio.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(new byte[] { 1, 2, 3, 4, 5 }))
        {
            Type = TagLib.PictureType.FrontCover,
            MimeType = "image/png"
        }];
        audio.Save();
    }

    private sealed record ShazamSourceTags(
        string Title, string Artist, string Album, string? Isrc,
        string[] Performers, byte[] Artwork, string[] Genres);

    private static ShazamSourceTags ReadShazamTags(string path)
    {
        using var audio = TagLib.File.Create(path);
        var artwork = audio.Tag.Pictures.FirstOrDefault()?.Data?.Data ?? [];
        return new ShazamSourceTags(
            audio.Tag.Title ?? string.Empty,
            audio.Tag.FirstPerformer ?? string.Empty,
            audio.Tag.Album ?? string.Empty,
            audio.Tag.ISRC,
            (audio.Tag.Performers ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray(),
            artwork,
            (audio.Tag.Genres ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray());
    }

    [Fact]
    public async Task RealJob_InPlaceEnhancement_ServiceIngestsAndFileAndIndexAgree()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
            SeedTags(path);
            var config = BuildConfig(path, includeFolderUniformity: false);

            var job = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("completed", job.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Null(job.Error);

            var indexed = ReadIndexed(harness.Configuration, path);
            Assert.True(indexed.Present,
                "the service did not ingest the enhanced file automatically; enhancedPaths=[" +
                string.Join(",", job.EnhancedFilePaths) + "] logs=[" + string.Join(" | ", job.Logs) + "]");
            AssertIndexedMatchesFile(path, indexed);

            // A repeated identical run must not duplicate values, grow the title or swap dates.
            var bytes = await File.ReadAllBytesAsync(path);
            var again = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("completed", again.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal(1, CountIndexedTracks(harness.Configuration, path));
            AssertIndexedMatchesFile(path, ReadIndexed(harness.Configuration, path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // ---- Task 1: scoped StartJob admission for download enrichment ----

    private static AutoTagService.StartJobOptions DownloadEnrichmentOptions() => new(
        RunIntent: AutoTagLiterals.RunIntentDownloadEnrichment,
        Trigger: "manual",
        SelectedEnhancementFeatures: ["tag-gap-fill"]);

    private static async Task SeedQueueRowAsync(DownloadQueueRepository repository, string uuid, string status)
    {
        await repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: "qobuz", ArtistName: "Unrelated", TrackTitle: uuid, Isrc: null,
            DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null, AppleAlbumId: null,
            AppleArtistId: null, DurationMs: null, DestinationFolderId: null, QualityRank: null,
            QueueOrder: null, ContentType: "stereo", Status: status,
            PayloadJson: JsonSerializer.Serialize(new { AudioAcquired = false }),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task StartJob_DownloadEnrichment_AdmitsWhenOnlyAnUnrelatedDownloadIsPaused()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "paused-admit.flac");
            SeedTags(path);
            var config = BuildConfig(path, includeFolderUniformity: false);
            await SeedQueueRowAsync(harness.Provider.GetRequiredService<DownloadQueueRepository>(),
                "paused-unrelated", "paused");

            var job = await harness.Service.StartJob(scope.Root, config, DownloadEnrichmentOptions());

            Assert.NotNull(job);
            Assert.Equal(AutoTagLiterals.RunIntentDownloadEnrichment, job!.RunIntent);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task StartJob_DownloadEnrichment_IsRejectedWhileADownloadIsRunnable()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "runnable-reject.flac");
            SeedTags(path);
            var config = BuildConfig(path, includeFolderUniformity: false);
            await SeedQueueRowAsync(harness.Provider.GetRequiredService<DownloadQueueRepository>(),
                "runnable-download", "queued");

            Assert.Null(await harness.Service.StartJob(scope.Root, config, DownloadEnrichmentOptions()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RealJob_OrganizedMove_ServiceIngestsFinalPathWithoutDuplicateRow()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var source = CreateAudio(Path.Combine(scope.Root, "Library"), "track.flac");
            SeedTags(source);
            var config = BuildConfig(source, includeFolderUniformity: true);

            var job = await RunJobAsync(harness.Service, scope.Root, config, OrganizedOptions());
            Assert.Equal("completed", job.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Null(job.Error);

            var organized = FindOrganizedAudio(scope.Root, job);
            Assert.True(File.Exists(organized), $"folder uniformity did not move the file: {job.Logs.LastOrDefault()}");
            Assert.NotEqual(Path.GetDirectoryName(source), Path.GetDirectoryName(organized));
            Assert.Contains("Consistency Artist", organized, StringComparison.Ordinal);
            Assert.Contains("Consistency Album", organized, StringComparison.Ordinal);
            Assert.False(File.Exists(source), "the source file should have been moved by folder uniformity");

            var finalIndex = ReadIndexed(harness.Configuration, organized);
            Assert.True(finalIndex.Present, "the service did not ingest the moved file automatically");
            AssertIndexedMatchesFile(organized, finalIndex);
            Assert.Equal(0, CountIndexedTracks(harness.Configuration, source));
            Assert.Equal(1, CountIndexedTracks(harness.Configuration, organized));

            var bytes = await File.ReadAllBytesAsync(organized);
            var again = await RunJobAsync(harness.Service, scope.Root,
                BuildConfig(organized, includeFolderUniformity: true), OrganizedOptions());
            Assert.Equal("completed", again.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(organized));
            Assert.Equal(1, CountIndexedTracks(harness.Configuration, organized));
            AssertIndexedMatchesFile(organized, ReadIndexed(harness.Configuration, organized));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static async Task DropMediaServerRefreshOutboxTableAsync(string root)
    {
        await using var db = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "DROP TABLE IF EXISTS media_server_refresh_outbox";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ConfigureFakePlexServerAsync(Harness harness)
    {
        var auth = harness.Provider.GetRequiredService<PlatformAuthService>();
        await auth.SaveAsync(new PlatformAuthState
        {
            Plex = new PlexAuth { Url = "http://127.0.0.1:1", Token = "test-token" }
        });
    }

    private static async Task RestoreLibrarySchemaAsync(Harness harness)
    {
        await new LibraryDbService(harness.Configuration, NullLogger<LibraryDbService>.Instance)
            .EnsureSchemaAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RealJob_OrganizedMove_HousekeepingFailureDoesNotClaimSuccessAndRetryRecovers()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var source = CreateAudio(Path.Combine(scope.Root, "Library"), "track.flac");
            SeedTags(source);
            var config = BuildConfig(source, includeFolderUniformity: true);

            // Force the post-verification housekeeping to fail durably: both the
            // outbox enqueue and its direct fallback write to the dropped table.
            await ConfigureFakePlexServerAsync(harness);
            await DropMediaServerRefreshOutboxTableAsync(scope.Root);

            var job = await RunJobAsync(harness.Service, scope.Root, config, OrganizedOptions());
            Assert.Equal("failed", job.Status, ignoreCase: true);
            Assert.Contains("could not be retained", job.Error ?? string.Join("\n", job.Logs), StringComparison.OrdinalIgnoreCase);

            // Indexed and refresh work are distinguished: the organized file is
            // moved and indexed, but the job must not claim success.
            var organized = FindOrganizedAudio(scope.Root, job);
            Assert.True(File.Exists(organized));
            Assert.True(ReadIndexed(harness.Configuration, organized).Present);

            await RestoreLibrarySchemaAsync(harness);
            var rerunConfig = BuildConfig(organized, includeFolderUniformity: true);
            var rerun = await RunJobAsync(harness.Service, scope.Root, rerunConfig, OrganizedOptions());
            Assert.Equal("completed", rerun.Status, StringComparer.OrdinalIgnoreCase);
            Assert.True(ReadIndexed(harness.Configuration, FindOrganizedAudio(scope.Root, rerun)).Present);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RealJob_InPlaceEnhancement_HousekeepingFailureDoesNotClaimSuccessAndRetryRecovers()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
            SeedTags(path);
            var config = BuildConfig(path, includeFolderUniformity: false);

            await ConfigureFakePlexServerAsync(harness);
            await DropMediaServerRefreshOutboxTableAsync(scope.Root);

            var job = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("failed", job.Status, ignoreCase: true);
            Assert.Contains("could not be retained", job.Error ?? string.Join("\n", job.Logs), StringComparison.OrdinalIgnoreCase);
            Assert.True(ReadIndexed(harness.Configuration, path).Present);

            await RestoreLibrarySchemaAsync(harness);
            var rerun = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("completed", rerun.Status, StringComparer.OrdinalIgnoreCase);
            Assert.True(ReadIndexed(harness.Configuration, path).Present);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RealJob_CancelAfterFileSave_DoesNotClaimIndexedSuccess_AndRecoversLater()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root, gatedRunner: true);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
            SeedTags(path);
            var config = BuildConfig(path, includeFolderUniformity: false);

            var completion = new TaskCompletionSource<AutoTagJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<AutoTagJob>? handler = null;
            handler = finished => completion.TrySetResult(finished);
            harness.Service.JobCompleted += handler;
            try
            {
                var started = Assert.IsType<AutoTagJob>(await harness.Service.StartJob(scope.Root, config, InPlaceOptions()));
                await harness.RunnerGate!.Ready.Task.WaitAsync(JobTimeout);
                Assert.Contains("hip-hop", ReadFileRaw(path, "GENRE"), StringComparer.OrdinalIgnoreCase);

                var stopped = await harness.Service.StopJobWithStatusAsync(started.Id, "user");
                Assert.True(stopped.Stopped);
                harness.RunnerGate.Release();

                var ended = await completion.Task.WaitAsync(JobTimeout);
                Assert.NotEqual("completed", ended.Status, StringComparer.OrdinalIgnoreCase);
                Assert.False(string.IsNullOrWhiteSpace(ended.Error));
                Assert.Equal(0, CountIndexedTracks(harness.Configuration, path));
                Assert.Contains("hip-hop", ReadFileRaw(path, "GENRE"), StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                harness.Service.JobCompleted -= handler;
            }

            // A later ordinary run repairs the saved-but-unindexed file.
            var recovery = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("completed", recovery.Status, StringComparer.OrdinalIgnoreCase);
            AssertIndexedMatchesFile(path, ReadIndexed(harness.Configuration, path));
            Assert.Equal(1, CountIndexedTracks(harness.Configuration, path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RealJob_IngestionFailureAfterFileSave_DoesNotClaimIndexedSuccess_AndRecoversLater()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "track.flac");
            SeedTags(path);
            var config = BuildConfig(path, includeFolderUniformity: false);
            await ExecuteSqlAsync(harness.Configuration,
                "CREATE TRIGGER block_track_insert BEFORE INSERT ON track BEGIN SELECT RAISE(ABORT, 'injected ingestion failure'); END;");

            var job = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("failed", job.Status, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("injected ingestion failure", job.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, CountIndexedTracks(harness.Configuration, path));
            Assert.Contains("hip-hop", ReadFileRaw(path, "GENRE"), StringComparer.OrdinalIgnoreCase);

            await ExecuteSqlAsync(harness.Configuration, "DROP TRIGGER block_track_insert;");
            var recovery = await RunJobAsync(harness.Service, scope.Root, config, InPlaceOptions());
            Assert.Equal("completed", recovery.Status, StringComparer.OrdinalIgnoreCase);
            AssertIndexedMatchesFile(path, ReadIndexed(harness.Configuration, path));
            Assert.Equal(1, CountIndexedTracks(harness.Configuration, path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void JobLifecycle_CompletesOnlyAfterKnownFileIngestion()
    {
        var root = ResolveRoot();
        var source = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Services/AutoTagService.JobLifecycle.cs"));
        var post = source.IndexOf("await RunSuccessPostProcessingAsync(", StringComparison.Ordinal);
        var finalize = source.IndexOf("await FinalizeStageExecution(job, success: true);", StringComparison.Ordinal);
        Assert.True(post >= 0);
        Assert.True(finalize > post);
        Assert.Contains("IngestKnownFilesAfterAutoMoveAsync(", source, StringComparison.Ordinal);
        Assert.Contains("IngestInPlaceEnhancedFilesAsync(job, cancellationToken)", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedMerge_RecoversThroughScannerEnhancementAndCompletedRefresh(bool sharedMembership)
    {
        var root = Path.Join(Path.GetTempPath(), "merge-combined-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var harness = await Harness.CreateAsync(root, root);
            var repository = harness.Provider.GetRequiredService<LibraryRepository>();
            var launcher = new AutoTagAliasEnhancementLauncher(
                repository,
                harness.Provider.GetRequiredService<LibraryConfigStore>(),
                harness.Provider.GetRequiredService<AutoTagProfileResolutionService>(),
                new AutoTagConfigBuilder(),
                harness.Service,
                NullLogger<AutoTagAliasEnhancementLauncher>.Instance);
            var manifestDirectory = Path.Join(root, "operations");
            var interruptedMerge = new LibraryAlbumMergeService(
                repository, null!, launcher, harness.Configuration,
                NullLogger<LibraryAlbumMergeService>.Instance, manifestDirectory,
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>()),
                afterAudioMove: () => throw new OperationCanceledException("stop after audio move"));
            var (winnerId, sourceId) = await SeedMergeAlbumsAsync(repository,
                harness.Configuration.GetConnectionString("Library")!, root);
            string? untouchedPath = null;
            string? untouchedHash = null;
            string[] sharedPaths = [];
            if (sharedMembership)
            {
                var sourcePath = Path.Join(root,"Merge Artist","Album (Deluxe Edition)","02 - Track 2.flac");
                untouchedPath = Path.Join(root,"Merge Artist","Album (Deluxe Edition)","02 - Track 2-copy.flac");
                File.Copy(sourcePath,untouchedPath);
                sharedPaths = [sourcePath, untouchedPath];
                untouchedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(untouchedPath)));
                await repository.IngestLocalScanAsync(await repository.GetFoldersAsync(),[new LocalArtistScanDto("Merge Artist",null)],
                    [new LocalAlbumScanDto("Merge Artist","Album (Deluxe Edition)",null,["Test folder"],false)],
                    [NewTrack("Album (Deluxe Edition)",untouchedPath,2,"ISRC-Album (Deluxe Edition)-2")],
                    pruneMissingArtists:false,CancellationToken.None);
            }
            var request = new LibraryAlbumMergeService.AlbumMergeRequest(1, winnerId, sourceId, "stereo");
            var preview = await interruptedMerge.BuildPreviewAsync(request, CancellationToken.None);
            Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
            var originalTrackId = Assert.Single(preview.Moves).TrackId;
            if(sharedMembership)
            {
                untouchedPath = sharedPaths.Single(path => path != Assert.Single(preview.Moves).SourcePath);
                untouchedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(untouchedPath)));
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                interruptedMerge.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));

            var operationId = Path.GetFileNameWithoutExtension(
                Directory.GetFiles(manifestDirectory, "*.json").Single());
            var reopened = new LibraryAlbumMergeService(
                repository, null!, launcher, harness.Configuration,
                NullLogger<LibraryAlbumMergeService>.Instance, manifestDirectory,
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>()));
            var recovered = await reopened.RecoverAsync(operationId, CancellationToken.None);
            Assert.True(recovered.MigrationCompleted);

            var movedPath = Assert.Single(recovered.AffectedFilePaths);
            var effectiveTrackId = await repository.GetTrackIdForFilePathAsync(movedPath);
            Assert.NotNull(effectiveTrackId);
            if (sharedMembership)
            {
                Assert.NotEqual(originalTrackId,effectiveTrackId);
                Assert.Equal(originalTrackId,await repository.GetTrackIdForFilePathAsync(untouchedPath!));
                Assert.Equal(untouchedHash,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(untouchedPath!))));
            }
            else Assert.Equal(originalTrackId,effectiveTrackId);

            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var jobId = Assert.Single(recovered.EnhancementJobIds);
            AutoTagJob? job = null;
            while (!wait.IsCancellationRequested)
            {
                job = harness.Service.GetJob(jobId);
                if (job != null && string.Equals(job.Status, "completed", StringComparison.Ordinal))
                {
                    break;
                }

                if (job != null && (string.Equals(job.Status, "failed", StringComparison.Ordinal)
                    || string.Equals(job.Status, "paused", StringComparison.Ordinal)))
                {
                    break;
                }

                await Task.Delay(100, wait.Token);
            }

            Assert.NotNull(job);
            Assert.Equal("completed", job!.Status);

            var folder = Assert.Single(await repository.GetFoldersAsync(CancellationToken.None));
            var scanner = harness.Provider.GetRequiredService<LocalLibraryScanner>();
            var snapshot = scanner.ScanFiles(folder, [movedPath], progress: null, CancellationToken.None);
            var payload = LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot);
            await repository.IngestLocalScanAsync(
                [folder], payload.Artists, payload.Albums, payload.Tracks,
                pruneMissingArtists: false, CancellationToken.None);
            var trackId = await repository.GetTrackIdForFilePathAsync(movedPath, CancellationToken.None);
            Assert.Equal(effectiveTrackId, trackId);
            await using (var verify = new SqliteConnection(harness.Configuration.GetConnectionString("Library")))
            {
                await verify.OpenAsync();
                await using var count = verify.CreateCommand();
                count.CommandText = @"
                    SELECT COUNT(*) FROM track t
                    JOIN track_local tl ON tl.track_id = t.id
                    JOIN audio_file af ON af.id = tl.audio_file_id
                    WHERE af.path = $path;";
                count.Parameters.AddWithValue("$path", movedPath);
                Assert.Equal(1L, Convert.ToInt64(await count.ExecuteScalarAsync()));
            }

            using var handler = new CombinedPlexHandler { TrackPath = movedPath, LocationPath = root };
            await repository.UpsertMediaServerPathMappingAsync("plex", root, root, CancellationToken.None);
            var auth = new PlatformAuthService(new TestEnvironment(root), NullLogger<PlatformAuthService>.Instance,
                new EphemeralDataProtectionProvider());
            await auth.SaveAsync(new PlatformAuthState
            {
                Plex = new PlexAuth { Url = "http://plex.local:32400", Token = "token" }
            });
            var refresh = new MediaServerLibraryRefreshService(auth,
                new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
                null!, null!, repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
            var outbox = new MediaServerRefreshOutboxService(repository, refresh,
                NullLogger<MediaServerRefreshOutboxService>.Instance);
            await outbox.EnqueueTargetAsync(folder.Id, "plex", [movedPath], CancellationToken.None);
            var owner = (string)typeof(MediaServerRefreshOutboxService)
                .GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
            var process = typeof(MediaServerRefreshOutboxService).GetMethod(
                "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await ExecuteSqlAsync(harness.Configuration,
                    "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');");
                var claimed = await repository.ClaimDueMediaServerRefreshesAsync(
                    1, TimeSpan.FromMinutes(5), owner);
                if (claimed.Count == 0)
                {
                    break;
                }

                await (Task)process.Invoke(outbox, [claimed[0], CancellationToken.None])!;
            }

            var outboxJob = Assert.Single(await repository.GetMediaServerRefreshOutboxSummariesAsync());
            Assert.Equal("completed", outboxJob.Status);
            var ids = await repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [trackId.Value]);
            Assert.Equal("plex-track-1", ids[trackId.Value]);
            using var audio = TagLib.File.Create(movedPath);
            Assert.Equal("Album", audio.Tag.Album);
            Assert.Contains("Hip-Hop", audio.Tag.Genres, StringComparer.OrdinalIgnoreCase);
            if(sharedMembership)
            {
                Assert.Equal(originalTrackId,await repository.GetTrackIdForFilePathAsync(untouchedPath!));
                Assert.Equal(untouchedHash,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(untouchedPath!))));
                using var retainedAudio=TagLib.File.Create(untouchedPath!);
                Assert.Equal("Album (Deluxe Edition)",retainedAudio.Tag.Album);
            }

        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // best effort
            }
        }
    }

    private sealed class CombinedPlexHandler : HttpMessageHandler
    {
        public string? TrackPath { get; set; }
        public string? LocationPath { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = $"<MediaContainer><Directory key='7' type='artist' title='Music'><Location path='{LocationPath}'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                payload = "<MediaContainer/>";
            }
            else if (url.Contains("X-Plex-Container-Start=0", StringComparison.Ordinal))
            {
                payload = $"<MediaContainer><Track ratingKey='plex-track-1' title='Track 2' duration='120000'><Media><Part file='{TrackPath}' size='1000'/></Media></Track></MediaContainer>";
            }
            else
            {
                payload = "<MediaContainer/>";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload)
            });
        }
    }

    [Fact]
    public async Task RealJob_AlbumMergePreservationSettings_AppliesTagsAndKeepsAlbumIdentity()
    {
        using var scope = new TempDataScope();
        try
        {
            using var harness = await Harness.CreateAsync(scope.Root, libraryRoot: scope.Root);
            var path = CreateAudio(Path.Combine(scope.Root, "Library", "_incoming"), "merge-target.flac");
            SeedTags(path);
            var config = JsonNode.Parse(BuildConfig(path, includeFolderUniformity: false))!.AsObject();
            config["preserveAlbumIdentity"] = true;
            config["albumMergePreservedAlbum"] = "Consistency Album";
            config["albumMergePreservedArtist"] = "Artist";

            var job = await RunJobAsync(harness.Service, scope.Root, config.ToJsonString(), InPlaceOptions());

            Assert.Equal("completed", job.Status);
            Assert.True(job.OkCount > 0, $"logs=[{string.Join(" | ", job.Logs)}]");
            Assert.Equal(0, job.ErrorCount);
            using var audio = TagLib.File.Create(path);
            Assert.Contains("hip-hop", audio.Tag.Genres, StringComparer.OrdinalIgnoreCase);
            Assert.Equal("Consistency Album", audio.Tag.Album);
            Assert.Equal(0u, audio.Tag.Track);
            Assert.True(ReadFileRaw(path, "DATE").Any(value =>
                value.Contains("2001-05-06", StringComparison.Ordinal)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task AlbumMergeEnhancement_RealLauncherSubmitsCommittedFilesWithoutDuplicatingJobs()
    {
        var root = Path.Join(Path.GetTempPath(), "album-merge-enhancement-" + Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Join(root, "music");
        Directory.CreateDirectory(libraryRoot);
        try
        {
            using var harness = await Harness.CreateAsync(root, root);
            var repository = harness.Provider.GetRequiredService<LibraryRepository>();
            var profileService = harness.Provider.GetRequiredService<TaggingProfileService>();
            var profiles = await profileService.LoadAsync();
            var profile = profiles.First(item => item.Id == "lifecycle-profile");
            var allowed = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(UnifiedTagConfig.Genre), nameof(UnifiedTagConfig.Style),
                nameof(UnifiedTagConfig.Language), nameof(UnifiedTagConfig.ReleaseDate)
            };
            foreach (var property in typeof(UnifiedTagConfig).GetProperties()
                .Where(property => property.PropertyType == typeof(TagSource)))
            {
                property.SetValue(profile.TagConfig,
                    allowed.Contains(property.Name) ? TagSource.AutoTagPlatform : TagSource.None);
            }
            profile.AutoTag.Data.Clear();
            profile.AutoTag.Data["platforms"] = JsonSerializer.SerializeToElement(new[] { "lifecycle-fake" });
            profile.AutoTag.Data["enableShazam"] = JsonSerializer.SerializeToElement(false);
            profile.AutoTag.Data["enableShazamFallback"] = JsonSerializer.SerializeToElement(false);
            profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(false);
            profile.AutoTag.Data["parseFilename"] = JsonSerializer.SerializeToElement(false);
            profile.AutoTag.Data["genreIntelligence"] =
                JsonSerializer.SerializeToElement(new { enabled = true });
            await profileService.SaveAsync(profiles);

            var launcher = new AutoTagAliasEnhancementLauncher(
                repository,
                harness.Provider.GetRequiredService<LibraryConfigStore>(),
                harness.Provider.GetRequiredService<AutoTagProfileResolutionService>(),
                new AutoTagConfigBuilder(),
                harness.Service,
                NullLogger<AutoTagAliasEnhancementLauncher>.Instance);
            var merge = new LibraryAlbumMergeService(
                repository,
                null!,
                launcher,
                harness.Configuration,
                NullLogger<LibraryAlbumMergeService>.Instance,
                Path.Join(root, "operations"),
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>()));

            var (winnerId, sourceId) = await SeedMergeAlbumsAsync(
                repository, harness.Configuration.GetConnectionString("Library")!, libraryRoot);
            var request = new LibraryAlbumMergeService.AlbumMergeRequest(1, winnerId, sourceId, "stereo");
            var preview = await merge.BuildPreviewAsync(request, CancellationToken.None);
            Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));

            var applied = await merge.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
            Assert.True(applied.MigrationCompleted);
            Assert.NotEmpty(applied.EnhancementJobIds);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            AutoTagJob? job = null;
            while (!wait.IsCancellationRequested)
            {
                job = harness.Service.GetJob(applied.EnhancementJobIds[0]);
                if (job != null && !string.Equals(job.Status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                await Task.Delay(100, wait.Token);
            }

            Assert.NotNull(job);
            Assert.Equal("completed", job!.Status);
            Assert.Null(job.Error);
            Assert.True(job.OkCount > 0, $"logs=[{string.Join(" | ", job.Logs)}]");
            Assert.Equal(0, job.ErrorCount);
            Assert.Equal("album_edition_merge", job.RunIntent);
            Assert.True(job.TargetRequested >= 1);
            Assert.True(job.TargetUsable >= 1);

            var enhancedPath = Assert.Single(applied.AffectedFilePaths);
            using (var audio = TagLib.File.Create(enhancedPath))
            {
                Assert.Equal("Album", audio.Tag.Album);
                Assert.Equal(2u, audio.Tag.Track);
                Assert.Contains("Hip-Hop", audio.Tag.Genres, StringComparer.OrdinalIgnoreCase);
            }

            // A retry of an already submitted operation must not create another job or
            // repeat the file moves.
            var retried = await merge.RetryEnhancementAsync(applied.OperationId, CancellationToken.None);
            Assert.True(retried.MigrationCompleted);
            Assert.Equal(applied.EnhancementJobIds.Count, retried.EnhancementJobIds.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort: worker file handles may still be releasing.
            }
        }
    }

    private static async Task<(long WinnerId, long SourceId)> SeedMergeAlbumsAsync(
        LibraryRepository repository, string connectionString, string libraryRoot)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var artist = connection.CreateCommand();
        artist.CommandText = "INSERT INTO artist (name) VALUES ('Merge Artist'); SELECT last_insert_rowid();";
        var artistId = Convert.ToInt64(await artist.ExecuteScalarAsync());

        var tracks = new List<LocalTrackScanDto>();
        foreach (var (title, index) in new[] { ("Album", 1), ("Album (Deluxe Edition)", 2) })
        {
            var directory = Path.Join(libraryRoot, "Merge Artist", title);
            Directory.CreateDirectory(directory);
            for (var trackNo = 1; trackNo <= index; trackNo++)
            {
                var name = $"{trackNo:00} - Track {trackNo}";
                var path = CreateAudio(directory, name + ".flac");
                using (var audio = TagLib.File.Create(path))
                {
                    audio.Tag.Title = $"Track {trackNo}";
                    audio.Tag.Performers = ["Merge Artist"];
                    audio.Tag.AlbumArtists = ["Merge Artist"];
                    audio.Tag.Album = title;
                    audio.Tag.Genres = ["Hip-Hop"];
                    audio.Save();
                }
                tracks.Add(NewTrack(title, path, trackNo,
                    isrc: trackNo == 1 ? "SHARED" : $"ISRC-{title}-{trackNo}"));
            }
        }

        var folders = await repository.GetFoldersAsync();
        await repository.IngestLocalScanAsync(
            folders,
            [new LocalArtistScanDto("Merge Artist", null)],
            [
                new LocalAlbumScanDto("Merge Artist", "Album", null, ["Test folder"], false),
                new LocalAlbumScanDto("Merge Artist", "Album (Deluxe Edition)", null, ["Test folder"], false)
            ],
            tracks,
            cancellationToken: CancellationToken.None);
        var albums = await repository.GetArtistAlbumsAsync(artistId);
        return (
            albums.Single(album => album.Title == "Album").Id,
            albums.Single(album => album.Title == "Album (Deluxe Edition)").Id);
    }

    private static LocalTrackScanDto NewTrack(string album, string path, int trackNo, string isrc)
        => new(
            ArtistName: "Merge Artist", AlbumTitle: album, Title: $"Track {trackNo}",
            FilePath: path, TagTitle: $"Track {trackNo}", TagArtist: "Merge Artist",
            TagAlbum: album, TagAlbumArtist: "Merge Artist", TagVersion: null, TagLabel: null,
            TagCatalogNumber: null, TagBpm: null, TagKey: null, TagTrackTotal: null,
            TagDurationMs: null, TagYear: null, TagTrackNo: trackNo, TagDisc: 1,
            TagGenre: null, TagIsrc: isrc, TagReleaseDate: null, TagPublishDate: null,
            TagUrl: null, TagReleaseId: null, TagTrackId: null, TagMetaTaggedDate: null,
            LyricsUnsynced: null, LyricsSynced: null, TagGenres: [], TagStyles: [],
            TagMoods: [], TagRemixers: [], TagOtherTags: [], TrackNo: trackNo, Disc: 1,
            DurationMs: 100, LyricsStatus: null, LyricsType: null, Codec: "flac",
            BitrateKbps: 1411, SampleRateHz: 44100, BitsPerSample: 16, Channels: 2,
            QualityRank: 5, AudioVariant: "stereo", DeezerTrackId: null, Isrc: isrc,
            DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
            AppleAlbumId: null, AppleArtistId: null, Source: "local", SourceId: isrc);

    private static void WriteSmallWav(string path)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        var dataLength = 1600;
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
    }

    private static AutoTagService.StartJobOptions InPlaceOptions() => new(
        RunIntent: "enhancement_only",
        Trigger: "manual",
        SelectedEnhancementFeatures: ["tag-gap-fill"]);

    private static AutoTagService.StartJobOptions OrganizedOptions() => new(
        RunIntent: "enhancement_only",
        Trigger: "manual",
        SelectedEnhancementFeatures: ["tag-gap-fill", "folder-uniformity"]);

    private static string BuildConfig(string path, bool includeFolderUniformity)
    {
        var enhancement = new Dictionary<string, object?>();
        if (includeFolderUniformity)
        {
            enhancement["folderUniformity"] = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["enforceFolderStructure"] = true,
                ["runDedupe"] = false,
                ["folderIds"] = new[] { 1L },
                ["onlyMoveWhenTagged"] = false,
                ["moveMisplacedFiles"] = true,
                ["renameFilesToTemplate"] = true,
                ["removeEmptyFolders"] = false
            };
        }

        return JsonSerializer.Serialize(new
        {
            platforms = new[] { "lifecycle-fake" },
            tags = new[] { "genre", "style", "language", "releaseDate" },
            targetFiles = new[] { path },
            enableShazam = false,
            parseFilename = false,
            genreIntelligence = new { enabled = true },
            enhancement
        });
    }

    private static async Task<AutoTagJob> RunJobAsync(
        AutoTagService service, string root, string configJson, AutoTagService.StartJobOptions options)
    {
        var completion = new TaskCompletionSource<AutoTagJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<AutoTagJob>? handler = null;
        handler = finished => completion.TrySetResult(finished);
        service.JobCompleted += handler;
        try
        {
            var started = await service.StartJob(root, configJson, options);
            Assert.NotNull(started);
            try
            {
                return await completion.Task.WaitAsync(JobTimeout);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"AutoTag job {started.Id} did not complete (status={started.Status}, error={started.Error}); logs=[" +
                    string.Join(" | ", started.Logs) + "]");
            }
        }
        finally
        {
            service.JobCompleted -= handler;
        }
    }

    private static string CreateAudio(string directory, string fileName, bool atmos = false)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1" })
        {
            start.ArgumentList.Add(argument);
        }
        if (atmos)
        {
            // An .m4a ipod container rejects E-AC-3; the app's Atmos output is the
            // same AAC-in-MP4 wrapper, so the fixture matches it.
            start.ArgumentList.Add("-c:a");
            start.ArgumentList.Add("aac");
        }
        start.ArgumentList.Add(path);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return path;
    }

    private static void SeedTags(string path)
    {
        using var file = TagLib.File.Create(path);
        file.Tag.Title = "Consistency Test Title";
        file.Tag.Performers = ["Consistency Artist"];
        file.Tag.AlbumArtists = ["Consistency Artist"];
        file.Tag.Album = "Consistency Album";
        file.Tag.Genres = ["Hip-Hop"];
        var xiph = (TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true);
        xiph.SetField("STYLE", ["Trap"]);
        xiph.SetField("LANGUAGE", ["eng"]);
        xiph.SetField("LABEL", ["Consistency Label"]);
        xiph.SetField("DATE", ["2001-05-06"]);
        xiph.SetField("ORIGINALDATE", ["1999-03-04"]);
        file.Save();
    }

    private static List<string> ReadFileRaw(string path, string field)
    {
        using var file = TagLib.File.Create(path);
        var xiph = (TagLib.Ogg.XiphComment?)file.GetTag(TagLib.TagTypes.Xiph);
        if (string.Equals(field, "GENRE", StringComparison.OrdinalIgnoreCase))
        {
            return file.Tag.Genres.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        }

        return xiph?.GetField(field)?.Where(value => !string.IsNullOrWhiteSpace(value)).ToList() ?? [];
    }

    private static string FindOrganizedAudio(string libraryRoot, AutoTagJob job)
    {
        var candidates = Directory.EnumerateFiles(libraryRoot, "*.flac", SearchOption.AllDirectories)
            .Where(path => !path.Contains("_incoming", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        Assert.True(candidates.Count == 1,
            "folder uniformity did not organize the file; candidates=[" + string.Join(",", candidates) +
            "] logs=[" + string.Join(" | ", job.Logs) + "]");
        return candidates[0];
    }

    private static void AssertIndexedMatchesFile(string path, IndexedTrack indexed)
    {
        Assert.Equal(ReadFileRaw(path, "GENRE").OrderBy(v => v).ToArray(),
            indexed.Genres.OrderBy(v => v).ToArray());
        Assert.Equal(ReadFileRaw(path, "STYLE").OrderBy(v => v).ToArray(),
            indexed.Styles.OrderBy(v => v).ToArray());
        Assert.Equal(ReadFileRaw(path, "LANGUAGE").FirstOrDefault(), indexed.Languages.FirstOrDefault());
        Assert.Equal(ReadFileRaw(path, "LABEL").FirstOrDefault(), indexed.Label);
        Assert.Equal(ReadFileRaw(path, "DATE").FirstOrDefault(), indexed.ReleaseDate);
        Assert.Equal(ReadFileRaw(path, "ORIGINALDATE").FirstOrDefault(), indexed.PublishDate);
    }

    private static IndexedTrack ReadIndexed(IConfiguration configuration, string path)
    {
        using var connection = new SqliteConnection(configuration.GetConnectionString("Library"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.id, t.tag_genre, t.tag_label, t.tag_release_date, t.tag_publish_date
            FROM track t
            JOIN track_local tl ON tl.track_id = t.id
            JOIN audio_file af ON af.id = tl.audio_file_id
            WHERE af.path = @path;
            """;
        command.Parameters.AddWithValue("path", path);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return new IndexedTrack(false, 0, [], [], null, null, null);
        }

        var id = reader.GetInt64(0);
        var track = new IndexedTrack(
            true,
            id,
            Genres: ReadValues(connection, "track_genre", id),
            Styles: ReadValues(connection, "track_style", id),
            Label: reader.GetValue(2) as string,
            ReleaseDate: reader.GetValue(3) as string,
            PublishDate: reader.GetValue(4) as string);
        var languages = ReadValues(connection, "track_other_tag", id, "LANGUAGE", "tag_value");
        return track with { Languages = languages };
    }

    private static List<string> ReadValues(
        SqliteConnection connection, string table, long trackId, string? keyColumn = null, string valueColumn = "value")
    {
        using var command = connection.CreateCommand();
        command.CommandText = keyColumn is null
            ? $"SELECT {valueColumn} FROM {table} WHERE track_id = @id ORDER BY {valueColumn};"
            : $"SELECT {valueColumn} FROM {table} WHERE track_id = @id AND tag_key = @key ORDER BY {valueColumn};";
        command.Parameters.AddWithValue("id", trackId);
        if (keyColumn is not null)
        {
            command.Parameters.AddWithValue("key", "LANGUAGE");
        }
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }
        return values;
    }

    private static int CountIndexedTracks(IConfiguration configuration, string path)
    {
        using var connection = new SqliteConnection(configuration.GetConnectionString("Library"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM track WHERE id IN (SELECT track_id FROM track_local WHERE audio_file_id=(SELECT id FROM audio_file WHERE path=@path))";
        command.Parameters.AddWithValue("path", path);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static async Task ExecuteSqlAsync(
        IConfiguration configuration, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection(configuration.GetConnectionString("Library"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await command.ExecuteNonQueryAsync();
    }

    private static string ResolveRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DeezSpoTag.Web/DeezSpoTag.Web.csproj")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed record IndexedTrack(
        bool Present,
        long Id,
        List<string> Genres,
        List<string> Styles,
        string? Label,
        string? ReleaseDate,
        string? PublishDate)
    {
        public List<string> Languages { get; init; } = [];
    }

    /// <summary>Real collaborators wired through DI; only the AutoTagService itself is created directly.</summary>
    internal sealed class Harness : IDisposable
    {
        private readonly ServiceProvider _provider;

        private Harness(ServiceProvider provider, AutoTagService service, IConfiguration configuration, GatedRunner? gate)
        {
            _provider = provider;
            Service = service;
            Configuration = configuration;
            RunnerGate = gate;
        }

        public AutoTagService Service { get; }
        public IServiceProvider Provider => _provider;
        public IConfiguration Configuration { get; }
        public GatedRunner? RunnerGate { get; }

        public static async Task<Harness> CreateAsync(string root, string libraryRoot, bool gatedRunner = false,
            ItunesMatcher? itunesMatcher = null, ShazamRecognitionService? shazamRecognition = null,
            bool reuseData = false)
        {
            var dbPath = Path.Combine(root, "library.db");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath};Pooling=False"
                })
                .Build();
            if (!reuseData)
            {
                await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                await ExecuteSqlAsync(configuration, "INSERT INTO library(id,name) VALUES(1,'Test library');");
                await ExecuteSqlAsync(configuration,
                    "INSERT INTO folder(id, root_path, display_name, enabled, library_id) VALUES(1, @root, 'Test folder', 1, 1);",
                    ("root", libraryRoot));
            }


            var environment = new TestEnvironment(root);
            var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var current = settings.LoadSettings();
            current.CreateArtistFolder = true;
            current.CreateAlbumFolder = true;
            settings.SaveSettings(current);

            var profileService = new TaggingProfileService(environment, NullLogger<TaggingProfileService>.Instance);
            var profiles = await profileService.LoadAsync();
            var profile = profiles.FirstOrDefault(static item => item.Id == "lifecycle-profile")
                ?? new TaggingProfile { Id = "lifecycle-profile", Name = "Lifecycle Profile", IsDefault = true };
            profile.IsDefault = true;
            profile.AutoTag.Data["tracknameTemplate"] = JsonSerializer.SerializeToElement("%title%");
            if (!profiles.Any(item => item.Id == profile.Id))
            {
                profiles.Add(profile);
            }
            if (!reuseData)
            {
                await profileService.SaveAsync(profiles);
                await ExecuteSqlAsync(configuration, "UPDATE folder SET auto_tag_profile_id='lifecycle-profile' WHERE id=1;");
            }

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<IWebHostEnvironment>(environment);
            services.AddSingleton<IHostEnvironment>(environment);
            services.AddSingleton<LibraryRepository>();
            services.AddSingleton<LibraryConfigStore>();
            services.AddSingleton<DownloadQueueRepository>();
            services.AddSingleton(settings);
            services.AddSingleton<LocalLibraryScanner>();
            services.AddSingleton<KnownLibraryFileIngestionService>();
            services.AddSingleton<AudioQualitySignalAnalyzer>();
            services.AddSingleton<PersonalGenreStore>();
            services.AddSingleton<GenreNormalizationProvider>();
            services.AddSingleton<PersonalGenreService>();
            services.AddSingleton<AutoTagMetadataService>();
            services.AddSingleton(new PortedPlatformRegistry(itunesMatcher is null
                ? [new FakePlatformDescriptor()]
                : [new FakePlatformDescriptor(), new ItunesPlatform(environment)]));
            if (itunesMatcher is not null) services.AddSingleton(itunesMatcher);
            services.AddSingleton<ShazamRecognitionService>(_ =>
                shazamRecognition ?? new ShazamRecognitionService(null!, null!, NullLogger<ShazamRecognitionService>.Instance));
            services.AddSingleton<AutoTagLibraryOrganizer>();
            services.AddSingleton(profileService);
            services.AddSingleton<AutoTagDefaultsStore>();
            services.AddSingleton<AutoTagProfileResolutionService>();
            services.AddSingleton<PlatformAuthService>(_ =>
                new PlatformAuthService(environment, NullLogger<PlatformAuthService>.Instance, new EphemeralDataProtectionProvider()));
            services.AddSingleton(Uninitialized<PlexApiClient>());
            services.AddSingleton(Uninitialized<JellyfinApiClient>());
            services.AddSingleton(Uninitialized<NavidromeApiClient>());
            services.AddSingleton<MediaServerLibraryRefreshService>();
            services.AddSingleton<MediaServerRefreshOutboxService>();
            services.AddSingleton<DuplicateCleanerService>();
            services.AddSingleton<INotificationSink, NullNotificationSink>();
            services.AddSingleton<QuickTagService>();
            services.AddSingleton(Uninitialized<LibraryScanRunner>());
            services.AddSingleton(Uninitialized<QualityScannerService>());
            services.AddSingleton(Uninitialized<LyricsRefreshQueueService>());
            services.AddSingleton(Uninitialized<LibraryArtistImageQueueService>());
            services.AddSingleton(Uninitialized<CoverLibraryMaintenanceService>());
            services.AddSingleton(Uninitialized<ActivitiesRealtimeService>());
            services.AddSingleton<IDeezSpoTagListener>(new DeezSpoTagListener());
            services.AddSingleton(Uninitialized<AutoTagDownloadMoveService>());

            services.AddSingleton<IAutoTagRunner>(sp =>
            {
                var runner = BuildRunner(sp);
                return gatedRunner ? new GatedRunner(runner) : runner;
            });

            var provider = services.BuildServiceProvider();
            var gate = provider.GetRequiredService<IAutoTagRunner>() as GatedRunner;
            var collaborators = (AutoTagService.AutoTagServiceCollaborators)RuntimeHelpers.GetUninitializedObject(
                typeof(AutoTagService.AutoTagServiceCollaborators));
            void Set(string name, object? value) => typeof(AutoTagService.AutoTagServiceCollaborators)
                .GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(collaborators, value);
            Set("Configuration", configuration);
            Set("ActivityLog", provider.GetRequiredService<LibraryConfigStore>());
            Set("MetadataService", provider.GetRequiredService<AutoTagMetadataService>());
            Set("AutoTagRunner", provider.GetRequiredService<IAutoTagRunner>());
            Set("LibraryOrganizer", provider.GetRequiredService<AutoTagLibraryOrganizer>());
            Set("DownloadMoveService", provider.GetRequiredService<AutoTagDownloadMoveService>());
            Set("QueueRepository", provider.GetRequiredService<DownloadQueueRepository>());
            Set("QuickTagService", provider.GetRequiredService<QuickTagService>());
            Set("PlatformAuthService", provider.GetRequiredService<PlatformAuthService>());
            Set("SettingsService", settings);
            Set("LibraryRepository", provider.GetRequiredService<LibraryRepository>());
            Set("KnownFileIngestionService", provider.GetRequiredService<KnownLibraryFileIngestionService>());
            Set("LibraryScanRunner", provider.GetRequiredService<LibraryScanRunner>());
            Set("QualityScannerService", provider.GetRequiredService<QualityScannerService>());
            Set("DuplicateCleanerService", provider.GetRequiredService<DuplicateCleanerService>());
            Set("LyricsRefreshQueueService", provider.GetRequiredService<LyricsRefreshQueueService>());
            Set("ArtistImageQueueService", provider.GetRequiredService<LibraryArtistImageQueueService>());
            Set("CoverMaintenanceService", provider.GetRequiredService<CoverLibraryMaintenanceService>());
            Set("ProfileResolutionService", provider.GetRequiredService<AutoTagProfileResolutionService>());
            Set("MediaServerRefreshService", provider.GetRequiredService<MediaServerLibraryRefreshService>());
            Set("MediaServerRefreshOutboxService", provider.GetRequiredService<MediaServerRefreshOutboxService>());
            Set("UserPreferencesStore", new UserPreferencesStore(environment, NullLogger<UserPreferencesStore>.Instance));
            Set("ActivitiesRealtime", provider.GetRequiredService<ActivitiesRealtimeService>());
            Set("DownloadEvents", provider.GetRequiredService<IDeezSpoTagListener>());
            Set("Notifications", provider.GetRequiredService<INotificationSink>());

            var service = new AutoTagService(
                environment, NullLogger<AutoTagService>.Instance, collaborators);
            return new Harness(provider, service, configuration, gate);
        }

        private static IAutoTagRunner BuildRunner(IServiceProvider provider)
        {
            var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(
                typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
            void Set(string name, object? value) => typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
                .GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(collaborators, value);
            Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
            Set("ServiceScopeFactory", provider.GetRequiredService<IServiceScopeFactory>());
            Set("ShazamRecognitionService", provider.GetRequiredService<ShazamRecognitionService>());
            Set("ShazamMatcher", new ShazamMatcher(provider.GetRequiredService<ShazamRecognitionService>(),
                NullLogger<ShazamMatcher>.Instance));
            Set("SettingsService", provider.GetRequiredService<DeezSpoTagSettingsService>());
            Set("PlatformRegistry", provider.GetRequiredService<PortedPlatformRegistry>());
            Set("ItunesMatcher", provider.GetService<ItunesMatcher>());
            return new LocalAutoTagRunner(collaborators);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            _provider.Dispose();
        }

        private static T Uninitialized<T>() where T : class
            => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    }

    /// <summary>
    /// Holds a completed runner pass at the service's post-processing seam so a real stop request
    /// can be injected after the audio file was saved but before the service ingests it.
    /// </summary>
    internal sealed class GatedRunner : IAutoTagRunner
    {
        private readonly IAutoTagRunner _inner;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedRunner(IAutoTagRunner inner) => _inner = inner;

        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<AutoTagRunResult> RunAsync(AutoTagRunRequest request, CancellationToken cancellationToken)
        {
            var result = await _inner.RunAsync(request, cancellationToken);
            Ready.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return result;
        }

        public Task<bool> StopAsync(string jobId, CancellationToken cancellationToken)
            => _inner.StopAsync(jobId, cancellationToken);
    }

    /// <summary>Descriptor-only provider fake; no network calls or real credentials are involved.</summary>
    private sealed class FakePlatformDescriptor : IAutoTagPlatform
    {
        public AutoTagPlatformDescriptor Describe()
        {
            var info = new PlatformInfo
            {
                Id = "lifecycle-fake",
                RequiresAuth = false,
                SupportedTags =
                [
                    SupportedTag.Genre,
                    SupportedTag.Style,
                    SupportedTag.Language,
                    SupportedTag.ReleaseDate
                ],
                DownloadTags = []
            };
            return new AutoTagPlatformDescriptor
            {
                Id = info.Id,
                RequiresAuth = false,
                Platform = info,
                SupportedTags = info.SupportedTags,
                DownloadTags = info.DownloadTags
            };
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public TestEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = root;
            AppDataRoot = root;
        }

        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string? AppDataRoot { get; }
    }

    private sealed class TempDataScope : IDisposable
    {
        private readonly string? _data;
        private readonly string? _config;

        public TempDataScope()
        {
            Root = Directory.CreateTempSubdirectory("autotag-consistency-").FullName;
            _data = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
            _config = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Root);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Root);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DISABLE_AUTOMOVE", "false");
        }

        public string Root { get; }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _data);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _config);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DISABLE_AUTOMOVE", null);
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; SQLite pools are cleared by the fixture.
            }
        }
    }
}
