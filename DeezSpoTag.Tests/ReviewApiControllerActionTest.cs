using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Review;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Review-tab actions on real files with a real review store: disregarding
/// moves the audio AND its sidecars (retry-safe), returning refuses incomplete
/// routing and rolls back a group whose staging did not complete.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class ReviewApiControllerActionTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "review-actions-" + Guid.NewGuid().ToString("N"));
    private readonly TestConfigRootScope _scope;
    private readonly DeezSpoTagSettingsService _settings;
    private readonly ReviewStore _store;
    private readonly ReviewApiController _controller;

    public ReviewApiControllerActionTest()
    {
        _scope = new TestConfigRootScope(_root);
        _settings = new(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = _settings.LoadSettings();
        settings.ReviewFolderPath = Path.Join(_root, "review");
        settings.DownloadLocation = Path.Join(_root, "staging");
        _settings.SaveSettings(settings);
        _store = new ReviewStore(
            Path.Join(_root, "review-store", "review.db"),
            NullLogger<ReviewStore>.Instance);
        _controller = new ReviewApiController(
            _store,
            null!,
            _settings,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            NullLogger<ReviewApiController>.Instance);
    }

    private (ReviewStore.ReviewItem Item, string Audio, string AlbumDir) CreatePendingItem(
        string artist = "Artist",
        string album = "Album")
    {
        var albumDir = Path.Join(_root, "review", artist, album);
        Directory.CreateDirectory(albumDir);
        var audio = Path.Join(albumDir, "song.flac");
        File.WriteAllText(audio, "audio");
        File.WriteAllText(Path.Join(albumDir, "song.lrc"), "lyrics");
        File.WriteAllText(Path.Join(albumDir, "cover.jpg"), "cover");
        var item = _store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Status = ReviewStore.StatusPending,
            Reason = "flagged",
            ReviewPath = audio
        });
        return (item, audio, albumDir);
    }

    [Fact]
    public void Disregard_MovesSidecarsWithAudioIntoDeleteFolder()
    {
        var (item, audio, albumDir) = CreatePendingItem();

        var result = _controller.Disregard(item.Id);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(ReviewStore.StatusDisregarded, _store.GetById(item.Id)!.Status);
        Assert.True(File.Exists(Path.Join(_root, "review", "delete", "Artist", "Album", "song.flac")));
        Assert.True(File.Exists(Path.Join(_root, "review", "delete", "Artist", "Album", "song.lrc")),
            "the sidecar moves into the delete folder with its audio");
        Assert.False(File.Exists(audio));
        Assert.True(File.Exists(Path.Join(albumDir, "cover.jpg")),
            "shared artwork is not a track sidecar and stays in Review");
    }

    [Fact]
    public void Disregard_RetryAfterFailedSidecarMove_CompletesBundle()
    {
        var (item, audio, albumDir) = CreatePendingItem();

        // Record the exact disregard destinations before simulating an attempt
        // interrupted after publishing the audio but before its sidecar.
        var deleteAlbumDir = Path.Join(_root, "review", "delete", "Artist", "Album");
        var plan = ReviewRouting.BuildTrackRelocationPlan(audio, deleteAlbumDir);
        var plannedAudioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        var plannedAudio = plannedAudioOperation.DestinationPath;
        _store.SetDisregardPlan(item.Id, ReviewRouting.SerializeMovePlan(plan));
        Directory.CreateDirectory(deleteAlbumDir);
        File.Move(audio, plannedAudio);
        File.WriteAllText(plannedAudioOperation.PublicationMarkerPath, "");

        var result = _controller.Disregard(item.Id);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(ReviewStore.StatusDisregarded, _store.GetById(item.Id)!.Status);
        Assert.True(File.Exists(Path.Join(deleteAlbumDir, "song.lrc")),
            "the retry moves the remaining sidecar next to the recorded audio destination");
        Assert.False(File.Exists(Path.Join(albumDir, "song.lrc")));
    }

    [Fact]
    public void Disregard_FailingSidecarMove_LeavesRowPendingForRetry()
    {
        var (item, audio, albumDir) = CreatePendingItem();

        var deleteAlbumDir = Path.Join(_root, "review", "delete", "Artist", "Album");
        var plan = ReviewRouting.BuildTrackRelocationPlan(audio, deleteAlbumDir);
        var plannedSidecar = plan.Operations.Single(operation => operation.Kind == "sidecar").DestinationPath;
        _store.SetDisregardPlan(item.Id, ReviewRouting.SerializeMovePlan(plan));

        // A foreign file occupies the planned sidecar destination, so the
        // recorded sidecar transfer must fail without overwriting it.
        Directory.CreateDirectory(deleteAlbumDir);
        File.WriteAllText(plannedSidecar, "foreign sidecar");

        var result = _controller.Disregard(item.Id);

        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(500, error.StatusCode);
        Assert.Equal(ReviewStore.StatusPending, _store.GetById(item.Id)!.Status);
        Assert.Equal("foreign sidecar", File.ReadAllText(plannedSidecar));
        Assert.True(File.Exists(Path.Join(albumDir, "song.lrc")),
            "a failed sidecar move is never reported as completed");

        // Clearing the foreign obstruction lets the recorded retry finish.
        File.Delete(plannedSidecar);
        Assert.IsType<OkObjectResult>(_controller.Disregard(item.Id));
        Assert.Equal(ReviewStore.StatusDisregarded, _store.GetById(item.Id)!.Status);
        Assert.True(File.Exists(plannedSidecar));
        Assert.False(File.Exists(Path.Join(albumDir, "song.lrc")));
    }

    [Fact]
    public async Task ReturnBatch_RejectsItemStillRouting()
    {
        var (item, audio, _) = CreatePendingItem();
        _store.UpdateStatus(item.Id, ReviewStore.StatusPending, ReviewStore.StatusRouting);

        var result = await _controller.ReturnBatch(
            new ReviewApiController.ReviewReturnBatchRequest
            {
                Items = [new ReviewApiController.ReviewReturnBatchItemRequest { Id = item.Id }]
            },
            CancellationToken.None);

        var unprocessable = Assert.IsType<UnprocessableEntityObjectResult>(result);
        var serialized = JsonSerializer.Serialize(unprocessable.Value);
        Assert.Contains("still being moved into the review folder", serialized, StringComparison.Ordinal);
        Assert.True(File.Exists(audio), "routing items are never staged");
        Assert.Equal(ReviewStore.StatusRouting, _store.GetById(item.Id)!.Status);
    }

    [Fact]
    public async Task StageAndStartGroupAsync_GroupThatCannotStart_RollsBackAudioAndSidecars()
    {
        var (item, audio, albumDir) = CreatePendingItem();
        var stagingRoot = Path.Join(_root, "staging");
        var destinationRoot = Path.Join(_root, "destination");
        Directory.CreateDirectory(destinationRoot);
        var reviewRoot = Path.Join(_root, "review");

        var controllerType = typeof(ReviewApiController);
        var returnPlanType = controllerType.GetNestedType("ReturnPlan", BindingFlags.NonPublic)!;
        var validatedType = controllerType.GetNestedType("ValidatedReturnItem", BindingFlags.NonPublic)!;
        var returnPlan = Activator.CreateInstance(
            returnPlanType,
            item,
            (long?)1,
            null,
            null,
            null,
            null,
            null)!;
        var profile = new TaggingProfile { Id = "profile-1", Name = "Profile One" };
        var validated = Activator.CreateInstance(validatedType, returnPlan, (long)1, destinationRoot, profile, "auto")!;
        var group = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(validatedType))!;
        group.Add(validated);

        var method = controllerType.GetMethod("StageAndStartGroupAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)method.Invoke(_controller, [group, stagingRoot, reviewRoot])!;
        task.GetAwaiter().GetResult();
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var resultType = result.GetType();
        var item1Field = resultType.GetField("Item1")
            ?? throw new Xunit.Sdk.XunitException(
                $"Tuple type {resultType.FullName} exposes fields: {string.Join(", ", resultType.GetFields().Select(f => f.Name))}");
        var job = item1Field.GetValue(result);
        var statusCode = (int)resultType.GetField("Item3")!.GetValue(result)!;
        var errors = ((System.Collections.IEnumerable)resultType.GetField("Item2")!.GetValue(result)!)
            .Cast<object>()
            .Select(error => (string)error.GetType().GetField("Item2")!.GetValue(error)!)
            .ToList();

        Assert.Null(job);
        Assert.Equal(500, statusCode);
        Assert.NotEmpty(errors);

        // The staged audio and its sidecar are back in Review and the row is
        // still pending: nothing was left half-staged.
        Assert.True(File.Exists(audio));
        Assert.True(File.Exists(Path.Join(albumDir, "song.lrc")));
        Assert.Equal(ReviewStore.StatusPending, _store.GetById(item.Id)!.Status);
        Assert.False(Directory.GetFiles(stagingRoot, "*", SearchOption.AllDirectories)
            .Any(path => !path.EndsWith("song.flac", StringComparison.Ordinal)
                && !path.EndsWith("song.lrc", StringComparison.Ordinal)),
            "no staging leftovers remain after the rollback");
    }

    [Fact]
    public async Task Return_SingleReturn_RejectsItemStillRouting()
    {
        var (item, audio, _) = CreatePendingItem();
        _store.UpdateStatus(item.Id, ReviewStore.StatusPending, ReviewStore.StatusRouting);

        var result = await _controller.Return(item.Id, null, CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var serialized = JsonSerializer.Serialize(conflict.Value);
        Assert.Contains("still being moved into the review folder", serialized, StringComparison.Ordinal);
        Assert.True(File.Exists(audio));
        Assert.Equal(ReviewStore.StatusRouting, _store.GetById(item.Id)!.Status);
    }

    [Fact]
    public void Disregard_RecordedPlanWithDeleteFolderCollision_PairsSidecarsWithSuffixedAudio()
    {
        var (item, audio, _) = CreatePendingItem();
        var deleteAlbumDir = Path.Join(_root, "review", "delete", "Artist", "Album");
        Directory.CreateDirectory(deleteAlbumDir);
        var foreign = Path.Join(deleteAlbumDir, "song.flac");
        File.WriteAllText(foreign, "foreign audio already in delete folder");

        var plan = ReviewRouting.BuildTrackRelocationPlan(audio, deleteAlbumDir);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        Assert.Equal(Path.Join(deleteAlbumDir, "song (1).flac"), audioOperation.DestinationPath);
        _store.SetDisregardPlan(item.Id, ReviewRouting.SerializeMovePlan(plan));

        // Simulate an attempt interrupted after publishing the suffixed audio
        // but before its sidecar moved: the retry must use the recorded plan.
        File.Move(audio, audioOperation.DestinationPath);
        File.WriteAllText(audioOperation.PublicationMarkerPath, "");

        Assert.IsType<OkObjectResult>(_controller.Disregard(item.Id));
        var persisted = _store.GetById(item.Id)!;
        Assert.Equal(ReviewStore.StatusDisregarded, persisted.Status);
        Assert.Equal(audioOperation.DestinationPath, persisted.DisregardPath);
        Assert.True(File.Exists(Path.Join(deleteAlbumDir, "song (1).lrc")),
            "the sidecar lands beside the recorded suffixed audio");
        Assert.Equal("foreign audio already in delete folder", File.ReadAllText(foreign));
    }

    [Fact]
    public async Task StageAndStartGroupAsync_RetryAfterAdmissionReusesExistingJobWithoutNewStaging()
    {
        var (item, audio, _) = CreatePendingItem();
        var buildJobId = typeof(ReviewApiController).GetMethod(
            "BuildReturnJobId",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var jobId = (string)buildJobId.Invoke(null, [new[] { item.Id }, 1L, "profile-1", "auto"])!;
        var stagingRoot = Path.Join(_root, "staging");
        var destinationRoot = Path.Join(_root, "destination");
        Directory.CreateDirectory(destinationRoot);
        var reviewRoot = Path.Join(_root, "review");

        // Simulate the crash after the job was admitted: files staged, job id
        // persisted as intent, row still pending (MarkReturned never ran).
        var stagingDirectory = Path.Join(stagingRoot, "review-return", item.Id);
        var stagingPlan = ReviewRouting.BuildTrackRelocationPlan(audio, stagingDirectory);
        var stagingAudio = stagingPlan.Operations.Single(operation => operation.Kind == "audio").DestinationPath;
        _store.SetReturnPlan(item.Id, ReviewRouting.SerializeMovePlan(stagingPlan), stagingAudio);
        Assert.True(ReviewRouting.ExecuteMovePlan(stagingPlan, NullLogger.Instance));
        _store.SetReturnJobIntent(item.Id, jobId);

        var autoTag = (AutoTagService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        var jobsField = typeof(AutoTagService).GetField("_jobs", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var jobs = (System.Collections.Concurrent.ConcurrentDictionary<string, AutoTagJob>)Activator.CreateInstance(jobsField.FieldType)!;
        jobs[jobId] = new AutoTagJob
        {
            Id = jobId,
            Status = AutoTagLiterals.RunningStatus,
            ResumeConfigJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["targetFiles"] = new[] { stagingAudio }
            })
        };
        jobsField.SetValue(autoTag, jobs);
        var controller = new ReviewApiController(
            _store,
            null!,
            _settings,
            autoTag,
            null!,
            null!,
            null!,
            null!,
            null!,
            NullLogger<ReviewApiController>.Instance);

        var controllerType = typeof(ReviewApiController);
        var returnPlanType = controllerType.GetNestedType("ReturnPlan", BindingFlags.NonPublic)!;
        var validatedType = controllerType.GetNestedType("ValidatedReturnItem", BindingFlags.NonPublic)!;
        var returnPlan = Activator.CreateInstance(returnPlanType, item, (long?)1, null, null, null, null, null)!;
        var profile = new TaggingProfile { Id = "profile-1", Name = "Profile One" };
        var validated = Activator.CreateInstance(validatedType, returnPlan, (long)1, destinationRoot, profile, "auto")!;
        var group = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(validatedType))!;
        group.Add(validated);

        var method = controllerType.GetMethod("StageAndStartGroupAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)method.Invoke(controller, [group, stagingRoot, reviewRoot])!;
        task.GetAwaiter().GetResult();
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var resultType = result.GetType();
        var returnedJob = resultType.GetField("Item1")!.GetValue(result) as AutoTagJob;
        var statusCode = (int)resultType.GetField("Item3")!.GetValue(result)!;

        Assert.NotNull(returnedJob);
        Assert.Equal(jobId, returnedJob!.Id);
        Assert.Equal(200, statusCode);
        var persisted = _store.GetById(item.Id)!;
        Assert.Equal(ReviewStore.StatusReturned, persisted.Status);
        Assert.Equal(jobId, persisted.ReturnJobId);
        Assert.True(File.Exists(stagingAudio), "the already-staged audio stays where the admitted job expects it");
        Assert.False(File.Exists(audio));
    }

    [Fact]
    public void Disregard_MissingAudioWithoutRecordedPlan_RefusesWithoutGuessing()
    {
        var (item, audio, albumDir) = CreatePendingItem();
        File.Delete(audio);

        var result = _controller.Disregard(item.Id);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal(ReviewStore.StatusPending, _store.GetById(item.Id)!.Status);
        Assert.True(File.Exists(Path.Join(albumDir, "song.lrc")),
            "no file is moved when the destination cannot be known exactly");
        Assert.False(Directory.Exists(Path.Join(_root, "review", "delete")));
    }

    [Fact]
    public void Disregard_RetryAfterPlanFullyExecuted_SettlesAsDisregarded()
    {
        var (item, audio, _) = CreatePendingItem();
        var deleteAlbumDir = Path.Join(_root, "review", "delete", "Artist", "Album");
        var plan = ReviewRouting.BuildTrackRelocationPlan(audio, deleteAlbumDir);
        _store.SetDisregardPlan(item.Id, ReviewRouting.SerializeMovePlan(plan));

        // Simulate a crash after the whole recorded plan executed (markers
        // cleared) but before the row was marked disregarded.
        Assert.True(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal(ReviewStore.StatusPending, _store.GetById(item.Id)!.Status);

        Assert.IsType<OkObjectResult>(_controller.Disregard(item.Id));
        var persisted = _store.GetById(item.Id)!;
        Assert.Equal(ReviewStore.StatusDisregarded, persisted.Status);
        Assert.True(File.Exists(Path.Join(deleteAlbumDir, "song.flac")));
        Assert.True(File.Exists(Path.Join(deleteAlbumDir, "song.lrc")));
    }

    [Fact]
    public void Disregard_LegacyReport_RidesInRecordedPlanAndSharesCollisionSuffix()
    {
        var (item, audio, _) = CreatePendingItem();
        var report = Path.ChangeExtension(audio, ".review.txt");
        File.WriteAllText(report, "report");

        var deleteAlbumDir = Path.Join(_root, "review", "delete", "Artist", "Album");
        Directory.CreateDirectory(deleteAlbumDir);
        var foreignReport = Path.Join(deleteAlbumDir, "song.review.txt");
        File.WriteAllText(foreignReport, "foreign report");

        var result = _controller.Disregard(item.Id);

        Assert.IsType<OkObjectResult>(result);
        var persisted = _store.GetById(item.Id)!;
        Assert.Equal(ReviewStore.StatusDisregarded, persisted.Status);

        // The report collided at the unsuffixed name, so the whole bundle —
        // audio, sidecar, and report — shares the (1) suffix decision.
        Assert.Equal(Path.Join(deleteAlbumDir, "song (1).flac"), persisted.DisregardPath);
        Assert.Equal("audio", File.ReadAllText(Path.Join(deleteAlbumDir, "song (1).flac")));
        Assert.Equal("lyrics", File.ReadAllText(Path.Join(deleteAlbumDir, "song (1).lrc")));
        Assert.Equal("report", File.ReadAllText(Path.Join(deleteAlbumDir, "song (1).review.txt")));
        Assert.Equal("foreign report", File.ReadAllText(foreignReport));
        Assert.False(File.Exists(report));
    }

    [Fact]
    public async Task StageAndStartGroupAsync_OneItemCannotStage_RollsBackWholeGroupAndAdmitsNothing()
    {
        var (item1, audio1, albumDir1) = CreatePendingItem("Artist One", "Album One");
        var (item2, audio2, albumDir2) = CreatePendingItem("Artist Two", "Album Two");
        var stagingRoot = Path.Join(_root, "staging");
        var destinationRoot = Path.Join(_root, "destination");
        Directory.CreateDirectory(destinationRoot);
        var reviewRoot = Path.Join(_root, "review");

        // Item 2's staging directory path is occupied by a regular file, so
        // its bundle cannot be staged at all.
        var blockedStagingDir = Path.Join(stagingRoot, "review-return", item2.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(blockedStagingDir)!);
        File.WriteAllText(blockedStagingDir, "not a directory");

        var group = BuildValidatedGroup([item1, item2], destinationRoot);
        var (job, _, _) = await InvokeStageAndStartGroupAsync(_controller, group, stagingRoot, reviewRoot);

        Assert.Null(job);

        // All-or-nothing: item 1 was staged successfully, then rolled back;
        // item 2 never left Review. Both rows are pending with no intent.
        Assert.True(File.Exists(audio1));
        Assert.True(File.Exists(Path.Join(albumDir1, "song.lrc")));
        Assert.True(File.Exists(audio2));
        Assert.True(File.Exists(Path.Join(albumDir2, "song.lrc")));
        foreach (var item in new[] { item1, item2 })
        {
            var persisted = _store.GetById(item.Id)!;
            Assert.Equal(ReviewStore.StatusPending, persisted.Status);
            Assert.True(string.IsNullOrWhiteSpace(persisted.ReturnJobId),
                "no return intent survives a failed group admission");
        }
    }

    [Fact]
    public void RecoverReturnAdmissions_PersistedInterruptedJobWithMatchingTargets_MarksReturnedAfterRestart()
    {
        var (item, _, _) = CreatePendingItem();
        var stagingRoot = Path.Join(_root, "staging");
        var stagingAudio = StageForRecovery(item, stagingRoot);
        const string jobId = "revret-restart-recovery";
        _store.SetReturnJobIntent(item.Id, jobId);

        var jobsDir = Path.Join(_root, "restart-jobs");
        WritePersistedJobFile(jobsDir, jobId, AutoTagLiterals.InterruptedStatus, [stagingAudio]);

        // A fresh service instance (simulated process restart) loads the
        // persisted job from disk and controller recovery finishes the row,
        // because the job's stored targets exactly cover the staged file.
        var controller = CreateControllerWith(CreateFreshAutoTagService(jobsDir));
        InvokeRecoverReturnAdmissions(controller);

        var persisted = _store.GetById(item.Id)!;
        Assert.Equal(ReviewStore.StatusReturned, persisted.Status);
        Assert.Equal(jobId, persisted.ReturnJobId);
        Assert.True(File.Exists(stagingAudio), "the staged file stays where the admitted job expects it");
    }

    [Fact]
    public void RecoverReturnAdmissions_PersistedJobWithMismatchedTargets_LeavesRowPending()
    {
        var (item, _, _) = CreatePendingItem();
        var stagingRoot = Path.Join(_root, "staging");
        var stagingAudio = StageForRecovery(item, stagingRoot);
        const string jobId = "revret-restart-mismatch";
        _store.SetReturnJobIntent(item.Id, jobId);

        var jobsDir = Path.Join(_root, "restart-jobs");
        WritePersistedJobFile(
            jobsDir,
            jobId,
            AutoTagLiterals.InterruptedStatus,
            [Path.Join(_root, "elsewhere", "song.flac")]);

        var controller = CreateControllerWith(CreateFreshAutoTagService(jobsDir));
        InvokeRecoverReturnAdmissions(controller);

        var persisted = _store.GetById(item.Id)!;
        Assert.Equal(ReviewStore.StatusPending, persisted.Status);
        Assert.Equal(jobId, persisted.ReturnJobId);
        Assert.True(File.Exists(stagingAudio));
    }

    [Fact]
    public void RecoverReturnAdmissions_GroupJobTargetsCoverRemainingPendingSiblings()
    {
        var (item1, _, _) = CreatePendingItem("Artist One", "Album One");
        var (item2, _, _) = CreatePendingItem("Artist Two", "Album Two");
        var stagingRoot = Path.Join(_root, "staging");
        var stagingAudio1 = StageForRecovery(item1, stagingRoot);
        var stagingAudio2 = StageForRecovery(item2, stagingRoot);
        const string jobId = "revret-restart-group";
        foreach (var item in new[] { item1, item2 })
        {
            _store.SetReturnJobIntent(item.Id, jobId);
        }

        // One sibling was already marked returned before the crash.
        _store.MarkReturned(item1.Id, jobId, stagingAudio1);

        var jobsDir = Path.Join(_root, "restart-jobs");
        WritePersistedJobFile(jobsDir, jobId, AutoTagLiterals.RunningStatus, [stagingAudio1, stagingAudio2]);

        var controller = CreateControllerWith(CreateFreshAutoTagService(jobsDir));
        InvokeRecoverReturnAdmissions(controller);

        Assert.Equal(ReviewStore.StatusReturned, _store.GetById(item2.Id)!.Status);
        Assert.True(File.Exists(stagingAudio2));
    }

    private string StageForRecovery(ReviewStore.ReviewItem item, string stagingRoot)
    {
        var stagingDirectory = Path.Join(stagingRoot, "review-return", item.Id);
        var stagingPlan = ReviewRouting.BuildTrackRelocationPlan(item.ReviewPath, stagingDirectory);
        var stagingAudio = stagingPlan.Operations.Single(operation => operation.Kind == "audio").DestinationPath;
        _store.SetReturnPlan(item.Id, ReviewRouting.SerializeMovePlan(stagingPlan), stagingAudio);
        Assert.True(ReviewRouting.ExecuteMovePlan(stagingPlan, NullLogger.Instance));
        return stagingAudio;
    }

    private void WritePersistedJobFile(string jobsDir, string jobId, string status, IReadOnlyList<string> targets)
    {
        Directory.CreateDirectory(jobsDir);
        var job = new AutoTagJob
        {
            Id = jobId,
            Status = status,
            RootPath = Path.Join(_root, "staging"),
            Trigger = AutoTagLiterals.ManualTrigger,
            RunIntent = AutoTagLiterals.RunIntentManualEnrichment,
            ProfileId = "profile-1",
            DestinationFolderId = 1,
            ResumeConfigJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["targetFiles"] = targets,
                ["includeSubfolders"] = true,
                ["moveSuccess"] = true,
                ["moveSuccessPath"] = Path.Join(_root, "destination")
            }),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            LastActivityAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        };
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        File.WriteAllText(Path.Join(jobsDir, jobId + ".json"), JsonSerializer.Serialize(job, options));
    }

    private AutoTagService CreateFreshAutoTagService(string jobsDir)
    {
        var service = (AutoTagService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        void Set(string name, object value) => typeof(AutoTagService)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, value);
        Set("_logger", NullLogger<AutoTagService>.Instance);
        Set("_jobs", new System.Collections.Concurrent.ConcurrentDictionary<string, AutoTagJob>());
        Set("_admissionClaims", new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        Set("_activeJobIds", new System.Collections.Concurrent.ConcurrentDictionary<string, byte>());
        Set("_activeJobStages", new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        Set("_lastActivityLines", new System.Collections.Concurrent.ConcurrentDictionary<string, string>());
        Set("_stuckRecoveryJobs", new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        Set("_jobCancellationSources", new System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.CancellationTokenSource>(StringComparer.OrdinalIgnoreCase));
        Set("_lastRunIndexUpdateUtc", new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
        Set("_lastJobFullSaveUtc", new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
        Set("_archivedRunSummariesCacheLock", new object());
        Set("_runIndexLock", new object());
        Set("_jobsDir", jobsDir);
        Set("_historyDir", Path.Join(_root, "history"));
        Set("_workersHistoryDir", Path.Join(_root, "workers-history"));
        Set("_runtimeConfigDir", Path.Join(_root, "runtime"));
        Set("_lastConfigPath", Path.Join(_root, "last-config.json"));
        Set("_lastJobPath", Path.Join(_root, "last-job.json"));
        Set("_runIndexPath", Path.Join(_root, "run-index.json"));
        Set("_jsonOptions", new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        });
        Set("_jsonCompactOptions", new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            PropertyNameCaseInsensitive = true
        });
        return service;
    }

    private ReviewApiController CreateControllerWith(AutoTagService autoTag) => new(
        _store,
        null!,
        _settings,
        autoTag,
        null!,
        null!,
        null!,
        null!,
        null!,
        NullLogger<ReviewApiController>.Instance);

    private static void InvokeRecoverReturnAdmissions(ReviewApiController controller)
        => typeof(ReviewApiController)
            .GetMethod("RecoverReturnAdmissions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(controller, null);

    private static System.Collections.IList BuildValidatedGroup(
        IReadOnlyList<ReviewStore.ReviewItem> items,
        string destinationRoot)
    {
        var controllerType = typeof(ReviewApiController);
        var returnPlanType = controllerType.GetNestedType("ReturnPlan", BindingFlags.NonPublic)!;
        var validatedType = controllerType.GetNestedType("ValidatedReturnItem", BindingFlags.NonPublic)!;
        var group = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(validatedType))!;
        foreach (var item in items)
        {
            var returnPlan = Activator.CreateInstance(
                returnPlanType, item, (long?)1, null, null, null, null, null)!;
            var profile = new TaggingProfile { Id = "profile-1", Name = "Profile One" };
            group.Add(Activator.CreateInstance(validatedType, returnPlan, (long)1, destinationRoot, profile, "auto")!);
        }

        return group;
    }

    private (AutoTagJob? Job, List<string> Errors, int StatusCode) InvokeStageAndStartGroup(
        ReviewApiController controller,
        System.Collections.IList group,
        string stagingRoot,
        string reviewRoot)
    {
        var method = typeof(ReviewApiController)
            .GetMethod("StageAndStartGroupAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)method.Invoke(controller, [group, stagingRoot, reviewRoot])!;
        task.GetAwaiter().GetResult();
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var job = result.GetType().GetField("Item1")!.GetValue(result) as AutoTagJob;
        var errors = ((System.Collections.IEnumerable)result.GetType().GetField("Item2")!.GetValue(result)!)
            .Cast<object>()
            .Select(error => (string)error.GetType().GetField("Item2")!.GetValue(error)!)
            .ToList();
        var statusCode = (int)result.GetType().GetField("Item3")!.GetValue(result)!;
        return (job, errors, statusCode);
    }

    private async Task<(AutoTagJob? Job, List<string> Errors, int StatusCode)> InvokeStageAndStartGroupAsync(
        ReviewApiController controller,
        System.Collections.IList group,
        string stagingRoot,
        string reviewRoot)
        => await Task.Run(() => InvokeStageAndStartGroup(controller, group, stagingRoot, reviewRoot));

    public void Dispose()
    {
        _scope.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
