using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Core.Models.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class DownloadOrchestrationPendingMutationTest : IDisposable
{
    private readonly string _tempRoot;
    private readonly TestConfigRootScope _configScope;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DownloadOrchestrationService _orchestration;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly string _queueDbPath;

    public DownloadOrchestrationPendingMutationTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-pending-mutation-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _configScope = new TestConfigRootScope(_tempRoot);
        var queueDbPath = Path.Join(_tempRoot, "queue.db");
        _queueDbPath = queueDbPath;
        var libraryDbPath = Path.Join(_tempRoot, "library.db");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={queueDbPath}",
                ["ConnectionStrings:Library"] = $"Data Source={libraryDbPath}",
                ["DataDirectory"] = _tempRoot
            })
            .Build();
        new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance)
            .EnsureSchemaAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        _queueRepository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        _settingsService = settingsService;
        var settings = settingsService.LoadSettings();
        settings.DownloadLocation = _tempRoot;
        settingsService.SaveSettings(settings);
        _orchestration = CreateOrchestration(configuration, _queueRepository, settingsService, _tempRoot);
    }

    [Fact]
    public async Task ActiveProcessorBlocksIdleEvenWhenTheDatabaseHasNoActiveDownloads()
    {
        var registry = new DownloadCancellationRegistry();
        using var processor = new CancellationTokenSource();
        registry.Register("still-finishing-artwork", processor);
        var field = typeof(DownloadOrchestrationService).GetField(
            "_cancellationRegistry", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(_orchestration, registry);
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "HasActiveDownloadWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        Assert.False(await _queueRepository.HasActiveDownloadsAsync());
        var active = await (Task<bool>)method!.Invoke(_orchestration, new object[] { CancellationToken.None })!;
        Assert.True(active);
        // Cancellation requests do not release ownership before the processor's finally block exits.
        processor.Cancel();
        Assert.True(await (Task<bool>)method.Invoke(_orchestration, new object[] { CancellationToken.None })!);
        registry.Remove("still-finishing-artwork");
        Assert.False(await (Task<bool>)method.Invoke(_orchestration, new object[] { CancellationToken.None })!);

        // Genuine acquisition/resolution rows count even without a registered processor;
        // held rows and paused rows do not.
        await SeedRowAsync("running-owner", "running");
        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        await _queueRepository.UpdateStatusAsync("running-owner", "paused", cancellationToken: CancellationToken.None);
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
        await SeedRowAsync("resolving-owner", "resolving");
        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        await _queueRepository.UpdateStatusAsync("resolving-owner", "enhancement_held", cancellationToken: CancellationToken.None);
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
    }

    [Fact]
    public async Task HasPendingPostDownloadEnrichmentAsync_DoesNotMutateCompletedPendingRows()
    {
        var queueUuid = "pending-no-mutate";
        var audioPath = Path.Join(_tempRoot, "Artist", "Pending.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(audioPath)!);
        await File.WriteAllTextAsync(audioPath, "audio");
        var payload = JsonSerializer.Serialize(new
        {
            filePath = audioPath,
            AudioAcquired = true,
            DestinationFolderId = 5
        });
        await _queueRepository.EnqueueAsync(
            new DownloadQueueItem(
                Id: 0,
                QueueUuid: queueUuid,
                Engine: "qobuz",
                ArtistName: "Artist",
                TrackTitle: "Pending",
                Isrc: null,
                DeezerTrackId: null,
                DeezerAlbumId: null,
                DeezerArtistId: null,
                SpotifyTrackId: null,
                SpotifyAlbumId: null,
                SpotifyArtistId: null,
                AppleTrackId: null,
                AppleAlbumId: null,
                AppleArtistId: null,
                DurationMs: null,
                DestinationFolderId: 5,
                QualityRank: null,
                QueueOrder: null,
                ContentType: "stereo",
                FinalizationStatus: "pending",
                EnrichmentStatus: "pending",
                Status: "completed",
                PayloadJson: payload,
                Progress: 100,
                Downloaded: 1,
                Failed: 0,
                Error: null,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow),
            CancellationToken.None);

        var before = await _queueRepository.GetByUuidAsync(queueUuid, CancellationToken.None);
        Assert.NotNull(before);

        var hasPending = await InvokeHasPendingAsync();

        var after = await _queueRepository.GetByUuidAsync(queueUuid, CancellationToken.None);
        Assert.True(hasPending);
        Assert.NotNull(after);
        Assert.Equal(before!.Status, after!.Status);
        Assert.Equal(before.EnrichmentStatus, after.EnrichmentStatus);
        Assert.Equal(before.FinalizationStatus, after.FinalizationStatus);
        Assert.Equal(before.DestinationFolderId, after.DestinationFolderId);
        Assert.Equal(before.PayloadJson, after.PayloadJson);
        Assert.Equal(before.Error, after.Error);
    }

    // ---- Pending retries remain download work until released and settled ----

    private static void SetOrchestrationField(DownloadOrchestrationService orchestration, string name, object? value)
        => typeof(DownloadOrchestrationService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(orchestration, value);

    private static T? GetOrchestrationField<T>(DownloadOrchestrationService orchestration, string name)
        => (T?)typeof(DownloadOrchestrationService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(orchestration);

    private async Task SeedFutureRetryAsync(string queueUuid)
    {
        await _queueRepository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: queueUuid, Engine: "qobuz", ArtistName: "Artist", TrackTitle: "Track", Isrc: null,
            DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null,
            SpotifyArtistId: null, AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            Status: "queued", PayloadJson: JsonSerializer.Serialize(new { AudioAcquired = false }),
            Progress: 0, Downloaded: 0, Failed: 1, Error: "temporary provider failure",
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
        await using var db = new SqliteConnection($"Data Source={Path.Join(_tempRoot, "queue.db")}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET retry_next_at = $due WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$due", DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        command.Parameters.AddWithValue("$uuid", queueUuid);
        await command.ExecuteNonQueryAsync();
    }

    private Task<bool> InvokeRetrySweepAsync(bool hasRunnableDownloads = false)
    {
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "TryRunRetrySweepAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task<bool>)method.Invoke(_orchestration,
            new object[] { hasRunnableDownloads, CancellationToken.None })!;
    }

    [Fact]
    public async Task FutureRetryKeepsDownloadWorkActiveWithoutReleasingItEarly()
    {
        await SeedFutureRetryAsync("future-retry-idle");
        var idle = DateTimeOffset.UtcNow.AddSeconds(-7);
        SetOrchestrationField(_orchestration, "_queueIdleSince", idle);
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeRetrySweepAsync());

        Assert.Equal(idle, GetOrchestrationField<DateTimeOffset?>(_orchestration, "_queueIdleSince"));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("future-retry-idle", CancellationToken.None))!.Status);
        await _queueRepository.UpdateStatusAsync("future-retry-idle", "failed", "retry exhausted");
        await _queueRepository.ClearRetryScheduleAsync("future-retry-idle", resetAttempts: false);
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
    }

    [Fact]
    public async Task IdleOrchestratorWithScheduledRetriesKeepsTheRetryWakeCadence()
    {
        await SeedFutureRetryAsync("future-retry-wake");
        Assert.False(await InvokeRetrySweepAsync());
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "GetNextWakeDelay", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var pendingDelay = (TimeSpan)method.Invoke(_orchestration, null)!;

        Assert.InRange(pendingDelay, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("future-retry-wake"))!.Status);
        await _queueRepository.ClearRetryScheduleAsync("future-retry-wake", resetAttempts: false);
        await _queueRepository.UpdateStatusAsync("future-retry-wake", "failed", "retry cleared");
        Assert.False(await InvokeRetrySweepAsync());
        var idleDelay = (TimeSpan)method.Invoke(_orchestration, null)!;
        Assert.InRange(idleDelay, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task PendingEnrichmentCannotStartDuringAFutureRetry()
    {
        await SeedFutureRetryAsync("future-retry-enrichment");
        var idle = DateTimeOffset.UtcNow.AddSeconds(-7);
        SetOrchestrationField(_orchestration, "_queueIdleSince", idle);
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeRetrySweepAsync());

        Assert.Equal(idle, GetOrchestrationField<DateTimeOffset?>(_orchestration, "_queueIdleSince"));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("future-retry-enrichment"))!.Status);
    }

    [Fact]
    public async Task RetryWaitingBlocksEnrichmentUntilTerminalThenRestartsIdleCountdown()
    {
        await SeedFutureRetryAsync("retry-before-enrichment");
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);
        SetOrchestrationField(_orchestration, "_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));

        var active = await InvokeHasActiveDownloadWorkAsync();
        Assert.True(active);
        var run = typeof(DownloadOrchestrationService).GetMethod(
            "TryRunEnrichmentPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(await (Task<bool>)run.Invoke(_orchestration,
            [DateTimeOffset.UtcNow, active, true, CancellationToken.None])!);
        Assert.Equal(DownloadOrchestrationService.OrchestrationPhase.Downloading,
            GetOrchestrationField<DownloadOrchestrationService.OrchestrationPhase>(_orchestration, "_phase"));

        await _queueRepository.UpdateStatusAsync("retry-before-enrichment", "failed", "retries exhausted");
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
        var now = DateTimeOffset.UtcNow;
        SetOrchestrationField(_orchestration, "_wasQueueActive", true);
        var update = typeof(DownloadOrchestrationService).GetMethod(
            "UpdateQueueActivityState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        update.Invoke(_orchestration, [now, false]);
        Assert.Equal(now, GetOrchestrationField<DateTimeOffset?>(_orchestration, "_queueIdleSince"));
        Assert.True(await (Task<bool>)run.Invoke(_orchestration,
            [now, false, true, CancellationToken.None])!);
        Assert.Equal(DownloadOrchestrationService.OrchestrationPhase.EnrichmentCountdown,
            GetOrchestrationField<DownloadOrchestrationService.OrchestrationPhase>(_orchestration, "_phase"));
    }

    [Fact]
    public async Task ProcessorOwnershipKeepsFailedRowActiveUntilRetryIsPersisted()
    {
        await SeedRowAsync("retry-being-arranged", "failed");
        var registry = new DownloadCancellationRegistry();
        using var processor = new CancellationTokenSource();
        registry.Register("retry-being-arranged", processor);
        SetOrchestrationField(_orchestration, "_cancellationRegistry", registry);

        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        Assert.True(await _queueRepository.ScheduleRetryAsync(
            "retry-being-arranged", "qobuz", "temporary failure", 3));
        registry.Remove("retry-being-arranged");
        Assert.True(await InvokeHasActiveDownloadWorkAsync());

        await _queueRepository.UpdateStatusAsync("retry-being-arranged", "failed", "retries exhausted");
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("retry_waiting")]
    public async Task DueScheduledEnhancementStartsOnlyAfterPendingRetryBecomesTerminal(string pendingStatus)
    {
        using var context = await CreateConnectedPipelineAsync();
        var repository = context.Harness.Provider.GetRequiredService<LibraryRepository>();
        Assert.NotNull(await repository.UpdateFolderAutoTagEnabledAsync(1, true));
        var defaultsStore = context.Harness.Provider.GetRequiredService<AutoTagDefaultsStore>();
        var defaults = await defaultsStore.LoadAsync();
        await defaultsStore.SaveAsync(defaults with
        {
            LibrarySchedules = new Dictionary<string, string> { ["1"] = "1d" }
        });
        var schedulePath = (string)typeof(DownloadOrchestrationService)
            .GetField("_enhancementSchedulePath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(context.Orchestration)!;
        await File.WriteAllTextAsync(schedulePath, JsonSerializer.Serialize(new
        {
            lastRunByFolderId = new Dictionary<string, DateTimeOffset>
            {
                ["1"] = DateTimeOffset.UtcNow.AddDays(-2)
            }
        }));
        var profiles = context.Harness.Provider.GetRequiredService<TaggingProfileService>();
        var savedProfiles = await profiles.LoadAsync();
        savedProfiles.First(profile => profile.Id == "lifecycle-profile").AutoTag.Data["gapFillTags"] =
            JsonSerializer.SerializeToElement(new[] { "genre" });
        await profiles.SaveAsync(savedProfiles);

        var settings = context.Harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
        var retrySettings = settings.LoadSettings();
        retrySettings.MaxRetries = 1;
        settings.SaveSettings(retrySettings);
        var scheduler = new DownloadRetryScheduler(
            context.Queue, settings, new NullActivityLogWriter(), new DeezSpoTagListener(),
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        await context.Queue.UpdateStatusAsync(context.QueueUuid, "failed", "first attempt failed");
        Assert.True(await scheduler.ScheduleRetryAsync(
            context.QueueUuid, "qobuz", "temporary failure", TimeSpan.FromHours(1)));
        if (pendingStatus == "retry_waiting")
        {
            await context.Queue.UpdateStatusAsync(context.QueueUuid, pendingStatus);
        }
        SetOrchestrationField(context.Orchestration, "_pipelineRequested", false);
        var scheduled = typeof(DownloadOrchestrationService).GetMethod(
            "RunScheduledEnhancementIfDueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var targetsMethod = typeof(DownloadOrchestrationService).GetMethod(
            "ResolveEnhancementTargetsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var targetTask = (Task)targetsMethod.Invoke(context.Orchestration,
            [DateTimeOffset.UtcNow, CancellationToken.None])!;
        await targetTask;
        var targets = ((System.Collections.IEnumerable)targetTask.GetType().GetProperty("Result")!.GetValue(targetTask)!)
            .Cast<object>().ToArray();
        var dueTarget = Assert.Single(targets);
        Assert.True((bool)dueTarget.GetType().GetProperty("IsDue")!.GetValue(dueTarget)!);

        try
        {
            SetOrchestrationField(context.Orchestration, "_enhancementResumeAwaitingPipelineCompletion", true);
            await (Task)scheduled.Invoke(context.Orchestration, [CancellationToken.None])!;
            Assert.Null(context.Harness.Service.TryGetLastJobId());
            Assert.True(GetOrchestrationField<bool>(
                context.Orchestration, "_enhancementResumeAwaitingPipelineCompletion"));
            SetOrchestrationField(context.Orchestration, "_enhancementResumeAwaitingPipelineCompletion", false);

            // Advance the cooldown, then let the queue claim the final execution.
            if (pendingStatus == "retry_waiting")
            {
                await context.Queue.UpdateStatusAsync(context.QueueUuid, "queued");
            }
            await context.Queue.ClearRetryScheduleAsync(context.QueueUuid, resetAttempts: false);
            var claimed = await context.Queue.DequeueNextAnyAsync(newestFirst: false);
            Assert.Equal(context.QueueUuid, claimed?.QueueUuid);
            await context.Queue.UpdateStatusAsync(context.QueueUuid, "failed", "final attempt failed");
            Assert.False(await scheduler.ScheduleRetryAsync(
                context.QueueUuid, "qobuz", "final attempt failed"));
            var terminal = await context.Queue.GetByUuidAsync(context.QueueUuid);
            Assert.Equal("failed", terminal?.Status);
            var activeMethod = typeof(DownloadOrchestrationService).GetMethod(
                "HasActiveDownloadWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.False(await (Task<bool>)activeMethod.Invoke(
                context.Orchestration, [CancellationToken.None])!);
            await (Task)scheduled.Invoke(context.Orchestration, [CancellationToken.None])!;

            var jobId = context.Harness.Service.TryGetLastJobId();
            Assert.False(string.IsNullOrWhiteSpace(jobId));
            Assert.Equal(AutoTagLiterals.ScheduleTrigger, context.Harness.Service.GetJob(jobId!)?.Trigger);
        }
        finally
        {
            context.Harness.RunnerGate?.Release();
        }
    }


    /// <summary>
    /// An automatic retry restarts the saved plan under a new execution generation while
    /// every prior attempt stays in the payload as diagnostic history: stale terminal
    /// answers can neither block the retried walk's steps nor mark the item unavailable
    /// from a generation that already finished. Legacy payloads without a generation bump
    /// to one on their first retry.
    /// </summary>
    [Fact]
    public async Task RetryNormalization_PreservesAttemptHistoryUnderANewGeneration()
    {
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var scheduler = new DownloadRetryScheduler(
            _queueRepository,
            settingsService,
            new NullActivityLogWriter(),
            new DeezSpoTagListener(),
            NullLogger<DownloadRetryScheduler>.Instance,
            new DownloadCancellationRegistry());
        var prepare = typeof(DownloadRetryScheduler).GetMethod(
            "PreparePersistedRetryPlanAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PreparePersistedRetryPlanAsync was not found.");

        async Task ApplyPreparationAsync(string uuid)
        {
            var current = (await _queueRepository.GetByUuidAsync(uuid, CancellationToken.None))!;
            var task = (Task)prepare.Invoke(scheduler, [current, CancellationToken.None])!;
            await task;
            var prepared = task.GetType().GetProperty("Result")!.GetValue(task)!;
            var preparedPayload = (string?)prepared.GetType().GetProperty("PayloadJson")!.GetValue(prepared);
            var preparedEngine = (string?)prepared.GetType().GetProperty("Engine")!.GetValue(prepared);
            await _queueRepository.UpdatePayloadAndEngineAsync(uuid, preparedEngine!, preparedPayload!, CancellationToken.None);
        }

        var payload = new DeezerQueueItem
        {
            Id = Guid.NewGuid().ToString("N"), Engine = "deezer", SourceService = "deezer",
            SourceUrl = "https://www.deezer.com/track/123", Title = "Track", Artist = "Artist",
            Album = "Album", Isrc = "USAAA1234567", DeezerId = "456", Quality = "9",
            ContentType = "stereo", AutoIndex = 0,
            FallbackPlan =
            [
                new("step-0", "deezer", "9", [], "direct_url"),
                new("step-1", "qobuz", "7", [], "isrc")
            ],
            FallbackHistory =
            [
                new FallbackAttempt("step-0", "failed", FallbackFailureClassifier.QualityBelowRequested,
                    "deezer quality=9: below request", 0),
                new FallbackAttempt("step-1", "failed", FallbackFailureClassifier.Unavailable,
                    "qobuz quality=7: recording absent", 0)
            ]
        };
        await _queueRepository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
            TrackTitle: payload.Title, Isrc: payload.Isrc, DeezerTrackId: payload.DeezerId,
            DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
            AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            Status: "retry_waiting", PayloadJson: JsonSerializer.Serialize(payload), Progress: 0,
            Downloaded: 0, Failed: 1, Error: "prior failure", CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow));

        // The finished generation answered every saved step conclusively.
        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, 0));

        await ApplyPreparationAsync(payload.Id);

        var stored = JsonSerializer.Deserialize<DeezerQueueItem>(
            (await _queueRepository.GetByUuidAsync(payload.Id, CancellationToken.None))!.PayloadJson!)!;
        Assert.Equal(1, stored.RetryGeneration);
        // The diagnostics survive: both prior attempts remain in the payload.
        Assert.Equal(2, stored.FallbackHistory.Count);
        Assert.All(stored.FallbackHistory, attempt => Assert.Equal(0, attempt.Generation));
        // The retried generation has no evidence yet: stale answers cannot decide it.
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            stored.FallbackPlan, stored.FallbackHistory, stored.SourceSettingsSnapshot, stored.RetryGeneration));
        Assert.Empty(FallbackFailureClassifier.CurrentGenerationAttempts(
            stored.FallbackHistory, stored.RetryGeneration));

        // A later retry moves to the next generation and still keeps every earlier attempt.
        await ApplyPreparationAsync(payload.Id);
        var afterSecond = JsonSerializer.Deserialize<DeezerQueueItem>(
            (await _queueRepository.GetByUuidAsync(payload.Id, CancellationToken.None))!.PayloadJson!)!;
        Assert.Equal(2, afterSecond.RetryGeneration);
        Assert.Equal(2, afterSecond.FallbackHistory.Count);
    }

    // ---- Task 1: paused/held rows are not active acquisition ----

    private Task<bool> InvokeHasActiveDownloadWorkAsync()
    {
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "HasActiveDownloadWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task<bool>)method.Invoke(_orchestration, new object[] { CancellationToken.None })!;
    }

    private Task<bool> InvokeHasActiveAcquisitionWorkAsync()
    {
        var method = typeof(DownloadQueueRepository).GetMethod(
            "HasActiveAcquisitionWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("HasActiveAcquisitionWorkAsync was not found.");
        return (Task<bool>)method.Invoke(_queueRepository, new object[] { CancellationToken.None })!;
    }

    private async Task SeedRowAsync(string uuid, string status, string? payload = null)
    {
        await _queueRepository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: "qobuz", ArtistName: "Artist " + uuid, TrackTitle: "Track " + uuid,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            Status: status, PayloadJson: payload ?? JsonSerializer.Serialize(new { AudioAcquired = false }),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
    }

    private async Task MakeDueAsync(string uuid, DateTimeOffset due)
    {
        await using var db = new SqliteConnection($"Data Source={Path.Join(_tempRoot, "queue.db")}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET retry_next_at = $due WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$due", due.ToString("O"));
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task PausedRowDoesNotBlockEnrichmentAndDueRetryProgress()
    {
        await SeedRowAsync("paused-unrelated", "paused");
        await SeedRowAsync("completed-pending", "completed", JsonSerializer.Serialize(new
        {
            AudioAcquired = true,
            file_path = Path.Join(_tempRoot, "Artist", "Pending.flac"),
            DestinationFolderId = 5
        }));
        await SeedRowAsync("due-retry", "failed");
        Assert.True(await _queueRepository.ScheduleRetryAsync("due-retry", "qobuz", "temporary failure", 3));
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        // The paused row is excluded; the requeued failure is unfinished download work.
        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        Assert.True(await InvokeHasActiveAcquisitionWorkAsync());

        // Pending enrichment cannot start while a requeued failure waits for its next pass.
        Assert.False(await InvokeRetrySweepAsync());
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("due-retry"))!.Status);
        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeRetrySweepAsync(hasRunnableDownloads: true));
        await _queueRepository.UpdateStatusAsync("due-retry", "failed", "retry exhausted");
        Assert.False(await InvokeHasActiveDownloadWorkAsync());

        var paused = (await _queueRepository.GetByUuidAsync("paused-unrelated"))!;
        Assert.Equal("paused", paused.Status);
        Assert.Equal(0, paused.RetryAttemptCount);
    }

    [Fact]
    public async Task FailedAttemptRequeuesAsQueuedAndRunsAfterEveryUntriedFile()
    {
        // A file that failed its first attempt returns to the queued state immediately, but
        // the worker's pass ordering (lowest attempt count first) must never let it overtake
        // files still awaiting their first attempt.
        await SeedRowAsync("failed-first", "failed");
        Assert.True(await _queueRepository.ScheduleRetryAsync("failed-first", "qobuz", "temporary failure", 3));
        var requeued = (await _queueRepository.GetByUuidAsync("failed-first"))!;
        Assert.Equal("queued", requeued.Status);
        Assert.Equal(1, requeued.RetryAttemptCount);
        Assert.Null(requeued.RetryNextAtUtc);

        await SeedRowAsync("untried-later", "queued");
        await SeedRowAsync("untried-not-ready", "queued",
            JsonSerializer.Serialize(new { AudioAcquired = false, ResolutionStatus = "resolving" }));

        var first = (await _queueRepository.DequeueNextAnyAsync(newestFirst: false))!;
        Assert.Equal("untried-later", first.QueueUuid);
        await _queueRepository.UpdateStatusAsync("untried-later", "completed", cancellationToken: CancellationToken.None);

        var second = (await _queueRepository.DequeueNextAnyAsync(newestFirst: false))!;
        Assert.Equal("failed-first", second.QueueUuid);
    }

    [Fact]
    public async Task FinalFailureAfterMaxRetriesStaysFailedWithoutAutomaticRelease()
    {
        await SeedRowAsync("final-run", "failed");
        await _queueRepository.SetRetryAttemptCountAsync("final-run", 3, CancellationToken.None);

        // MaxRetries=3 keeps the current semantics: the initial attempt plus three retries.
        // With the counter spent, scheduling is refused and the row stays failed; no sweep,
        // timer, or verification cycle re-releases it automatically.
        Assert.False(await _queueRepository.ScheduleRetryAsync("final-run", "qobuz", "provider failed", 3));
        var final = (await _queueRepository.GetByUuidAsync("final-run"))!;
        Assert.Equal("failed", final.Status);
        Assert.Equal(3, final.RetryAttemptCount);
        Assert.False(await InvokeRetrySweepAsync());
        Assert.Equal("failed", (await _queueRepository.GetByUuidAsync("final-run"))!.Status);
    }

    [Fact]
    public async Task FailedAttemptRequeuesImmediatelyBeforeEnrichment()
    {
        var uuids = Enumerable.Range(0, 17)
            .Select(index => $"overdue-retry-{index}")
            .ToArray();
        foreach (var uuid in uuids)
        {
            await SeedRowAsync(uuid, "failed");
            // Each failure returns to the queued state right away; no sweep releases it.
            Assert.True(await _queueRepository.ScheduleRetryAsync(uuid, "qobuz", "provider failed", 3));
        }
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeRetrySweepAsync());
        foreach (var uuid in uuids)
        {
            var item = (await _queueRepository.GetByUuidAsync(uuid))!;
            Assert.Equal("queued", item.Status);
            Assert.Equal(1, item.RetryAttemptCount);
        }
        Assert.True(await InvokeHasActiveDownloadWorkAsync());
        foreach (var uuid in uuids)
        {
            await _queueRepository.UpdateStatusAsync(uuid, "failed", "retries exhausted");
        }
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
    }

    [Fact]
    public async Task HeldBatchDoesNotCountAsActiveAcquisition()
    {
        await SeedRowAsync("held-batch", "enhancement_held");
        await SeedRowAsync("held-prepared", "prepared");
        Assert.False(await InvokeHasActiveAcquisitionWorkAsync());

        await SeedRowAsync("resolving-row", "resolving");
        Assert.True(await InvokeHasActiveAcquisitionWorkAsync());
    }

    [Fact]
    public async Task PausedRowDoesNotReleaseItsOwnDownload()
    {
        await SeedRowAsync("paused-own", "paused");

        // A paused row is never requeued automatically: pausing must survive any failure
        // bookkeeping that races it, and the sweep never touches it either.
        Assert.False(await _queueRepository.ScheduleRetryAsync("paused-own", "qobuz", "earlier failure", 3));
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeRetrySweepAsync());
        var row = (await _queueRepository.GetByUuidAsync("paused-own"))!;
        Assert.Equal("paused", row.Status);
        Assert.Equal(0, row.RetryAttemptCount);
    }

    // ---- Task 5: combined recovery path with real SQLite and synthetic verification ----

    private static string VerificationEvidencePayload() => JsonSerializer.Serialize(new
    {
        FallbackPlan = new[]
        {
            new { StepId = "step-0", Engine = "qobuz", Quality = "27", RequiredInputs = System.Array.Empty<string>(), ResolutionStrategy = "direct_url" }
        },
        FallbackHistory = new[]
        {
            new { StepId = "step-0", Status = "failed", ErrorClass = FallbackFailureClassifier.ProviderVerificationRequired, Detail = "verification required", Generation = 1 }
        },
        RetryGeneration = 1
    });

    private static string FinalizationOnlyPayload() => JsonSerializer.Serialize(new
    {
        AudioAcquired = true,
        AcquiredAudioPath = "/cache/retained.m4a",
        FinalizationStage = "audio_conversion",
        FallbackPlan = new[]
        {
            new { StepId = "step-0", Engine = "qobuz", Quality = "27", RequiredInputs = System.Array.Empty<string>(), ResolutionStrategy = "direct_url" }
        }
    });

    private async Task SetRetryColumnsAsync(string uuid, int count, DateTimeOffset? due)
    {
        await using var db = new SqliteConnection($"Data Source={_queueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET retry_attempt_count = $count, retry_next_at = $due WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$due", (object?)due?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> ReadEpochAsync(string uuid)
    {
        await using var db = new SqliteConnection($"Data Source={_queueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT last_public_api_retry_verification_at_utc FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", uuid);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    private Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> GuardedVerificationRelease(int cap)
        => async (uuid, epoch, providers, token) =>
        {
            var observed = await _queueRepository.GetByUuidAsync(uuid, token);
            return observed is not null
                && await _queueRepository.TryRequeueVerifiedRetryAsync(observed, null, null, cap, epoch, token);
        };

    private (VerificationRetryService Service, PublicApiSessionVerificationStore Store) CreateVerificationService()
    {
        var store = new PublicApiSessionVerificationStore(_settingsService);
        return (new VerificationRetryService(_queueRepository, store, _settingsService,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance), store);
    }

    [Fact]
    public async Task PendingVerificationRecoveryProgressesWhileDownloadsAreRunnable()
    {
        await SeedRowAsync("runnable-recovery", "failed", VerificationEvidencePayload());
        await SetRetryColumnsAsync("runnable-recovery", 3, DateTimeOffset.UtcNow.AddHours(1));
        var (_, store) = CreateVerificationService();
        store.RecordVerified("qobuz", DateTimeOffset.UtcNow);

        Assert.True(await InvokeRetrySweepAsync(hasRunnableDownloads: true));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("runnable-recovery"))!.Status);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = $"Data Source={_queueDbPath}"
        }).Build();
        var reopened = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        var reopenedVerification = new VerificationRetryService(reopened, store, _settingsService,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, reopenedVerification.RecoverPendingAsync((_, _, _, _) => Task.FromResult(false)).Result);
        Assert.Equal("queued", (await reopened.GetByUuidAsync("runnable-recovery"))!.Status);
    }

    [Fact]
    public async Task CombinedPath_PausedAndCanceledSurviveVerificationRecoveryAndRestart()
    {
        await SeedRowAsync("combined-paused", "paused");
        await SeedRowAsync("combined-canceled", "canceled");
        await SeedRowAsync("combined-waiting", "failed", VerificationEvidencePayload());
        await SetRetryColumnsAsync("combined-waiting", 3, DateTimeOffset.UtcNow.AddHours(1));
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        var pausedBefore = (await _queueRepository.GetByUuidAsync("combined-paused"))!;
        var canceledBefore = (await _queueRepository.GetByUuidAsync("combined-canceled"))!;
        Assert.False(await InvokeHasActiveAcquisitionWorkAsync());
        Assert.False(await InvokeRetrySweepAsync());

        var (service, store) = CreateVerificationService();
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedVerificationRelease(3)));
        var released = (await _queueRepository.GetByUuidAsync("combined-waiting"))!;
        Assert.Equal("queued", released.Status);
        // A verification release is a fresh first-time queue entry: the pass budget restarts.
        Assert.Equal(0, released.RetryAttemptCount);
        Assert.False(string.IsNullOrWhiteSpace(await ReadEpochAsync("combined-waiting")));

        var pausedAfter = (await _queueRepository.GetByUuidAsync("combined-paused"))!;
        var canceledAfter = (await _queueRepository.GetByUuidAsync("combined-canceled"))!;
        Assert.Equal(pausedBefore.Status, pausedAfter.Status);
        Assert.Equal(pausedBefore.PayloadJson, pausedAfter.PayloadJson);
        Assert.Equal(canceledBefore.Status, canceledAfter.Status);
        Assert.Equal(canceledBefore.PayloadJson, canceledAfter.PayloadJson);

        // Restart with a fresh repository/service but the same durable verification store.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = $"Data Source={_queueDbPath}"
        }).Build();
        var reopened = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        var reopenedService = new VerificationRetryService(reopened, store, _settingsService,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await reopenedService.RecoverPendingAsync(async (uuid, epoch, providers, token) =>
        {
            var observed = await reopened.GetByUuidAsync(uuid, token);
            return observed is not null
                && await reopened.TryRequeueVerifiedRetryAsync(observed, null, null, 3, epoch, token);
        }));
        Assert.Equal("queued", (await reopened.GetByUuidAsync("combined-waiting"))!.Status);
    }

    [Fact]
    public async Task CombinedPath_AboveCapExhaustionThenOneVerificationRecovery()
    {
        var settings = _settingsService.LoadSettings(); settings.MaxRetries = 3; _settingsService.SaveSettings(settings);
        // An exhausted public row persists as failed with its historical counter; the sweep
        // never touches failed rows, and only a relevant verified provider releases it.
        await SeedRowAsync("combined-above-cap", "failed", VerificationEvidencePayload());
        await SetRetryColumnsAsync("combined-above-cap", 1768, null);
        await SeedRowAsync("combined-finalization", "failed", FinalizationOnlyPayload());
        await SetRetryColumnsAsync("combined-finalization", 3, null);

        Assert.False(await InvokeRetrySweepAsync());
        var exhausted = (await _queueRepository.GetByUuidAsync("combined-above-cap"))!;
        Assert.Equal("failed", exhausted.Status);
        Assert.Equal(1768, exhausted.RetryAttemptCount);
        Assert.Null(exhausted.RetryNextAtUtc);

        var (service, _) = CreateVerificationService();
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedVerificationRelease(3)));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("combined-above-cap"))!.Status);
        Assert.Equal("failed", (await _queueRepository.GetByUuidAsync("combined-finalization"))!.Status);
        Assert.Null(await ReadEpochAsync("combined-finalization"));

        await Task.Delay(5);
        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", GuardedVerificationRelease(3)));
        Assert.Equal(0, await service.RecoverPendingAsync(GuardedVerificationRelease(3)));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("combined-above-cap"))!.Status);
    }

    // ---- Queued downloads must resume after enrichment/finalization settles ----

    private Task<bool> InvokeTryRunEnrichmentPipelineAsync(
        DownloadOrchestrationService orchestration, CancellationToken cancellationToken)
    {
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "TryRunEnrichmentPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("TryRunEnrichmentPipelineAsync was not found.");
        return (Task<bool>)method.Invoke(orchestration,
            [DateTimeOffset.UtcNow, false, true, cancellationToken])!;
    }

    private static DownloadQueueWakeSignal GetWakeSignal(DownloadOrchestrationService orchestration)
        => (DownloadQueueWakeSignal)typeof(DownloadOrchestrationService).GetField(
            "_queueWakeSignal", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(orchestration)!;

    [Fact]
    public async Task EnrichmentPipelineFailure_ReleasesGateWakesProcessorAndLeavesEnrichingPhase()
    {
        // Controlled failure: the real AutoTag service reports no running jobs, but profile
        // resolution runs over a library repository whose database directory does not
        // exist, so preparing the pipeline faults with a SQLite failure after the phase
        // has been set to Enriching. The pipeline boundary must still release the
        // execution gate, wake the download processor and report the actual
        // (non-Enriching) stage instead of stranding the phase.
        var failureRoot = Path.Join(_tempRoot, "pipeline-failure");
        Directory.CreateDirectory(failureRoot);
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            failureRoot, libraryRoot: Path.Join(failureRoot, "library"));
        SetOrchestrationField(_orchestration, "_autoTagService", harness.Service);
        var brokenProfileResolution = new AutoTagProfileResolutionService(
            harness.Provider.GetRequiredService<TaggingProfileService>(),
            harness.Provider.GetRequiredService<AutoTagDefaultsStore>(),
            new LibraryRepository(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={Path.Join(failureRoot, "missing-dir", "library.db")}"
                }).Build(),
                NullLogger<LibraryRepository>.Instance),
            NullLogger<AutoTagProfileResolutionService>.Instance);
        SetOrchestrationField(_orchestration, "_profileResolutionService", brokenProfileResolution);
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);
        SetOrchestrationField(_orchestration, "_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.True(await InvokeTryRunEnrichmentPipelineAsync(_orchestration, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.NotEqual(
            DownloadOrchestrationService.OrchestrationPhase.Enriching,
            _orchestration.GetStatusSnapshot().Phase);
        Assert.True((await _orchestration.EvaluateDownloadGateAsync()).Allowed);

        var wakeStartedAt = DateTimeOffset.UtcNow;
        await GetWakeSignal(_orchestration).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(DateTimeOffset.UtcNow - wakeStartedAt < TimeSpan.FromSeconds(2),
            "the download processor wake signal was not pulsed after the pipeline faulted");
    }

    [Fact]
    public async Task IngestAndVerify_HousekeepingFailureDoesNotDiscardVerifiedResult()
    {
        // The outbox is genuinely absent from this provider (the controlled dependency
        // failure). Ingestion and DB verification succeed, so the verified summary must
        // be returned instead of throwing from the post-verification housekeeping, and
        // the identity-refresh work must be retained directly in the outbox table.
        var directory = Path.Join(_tempRoot, "ingest-housekeeping-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            directory, libraryRoot: Path.Join(directory, "library"));
        var filePath = Path.Join(directory, "library", "House Artist", "House Album", "House Track.flac");
        await CreateTaggedFlacAsync(filePath, "House Track", "House Artist", "House Album");

        var ingestion = new KnownLibraryFileIngestionService(
            harness.Provider.GetRequiredService<LibraryRepository>(),
            harness.Provider.GetRequiredService<LibraryConfigStore>(),
            harness.Provider.GetRequiredService<LocalLibraryScanner>(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<KnownLibraryFileIngestionService>.Instance);

        var summary = await ingestion.IngestAndVerifyAsync(
            new Dictionary<long, List<string>> { [1] = [filePath] },
            CancellationToken.None);

        Assert.True(summary.IsComplete, $"missing={string.Join(",", summary.MissingFilePaths)}");
        var ids = await harness.Provider.GetRequiredService<LibraryRepository>()
            .GetTrackIdsByFilePathsAsync([filePath], CancellationToken.None);
        Assert.NotEmpty(ids);

        // The refresh work itself is not dropped with the missing outbox service:
        // direct durable outbox rows exist for every known media-server target.
        var outboxCounts = await harness.Provider.GetRequiredService<LibraryRepository>()
            .GetMediaServerRefreshOutboxCountsAsync(CancellationToken.None);
        Assert.Equal(3, outboxCounts.Pending);
    }

    [Fact]
    public async Task VerificationRecovery_WithTwoVerifiedProviders_ReleasesOnlyTheirItems()
    {
        var (service, store) = CreateVerificationService();
        await SeedProviderFailedRowAsync("provider-amazon", "amazon");
        await SeedProviderFailedRowAsync("provider-tidal", "tidal");
        await SeedProviderFailedRowAsync("provider-qobuz", "qobuz");
        foreach (var uuid in new[] { "provider-amazon", "provider-tidal", "provider-qobuz" })
        {
            await SetRetryColumnsAsync(uuid, 3, DateTimeOffset.UtcNow.AddHours(1));
        }

        await Task.Delay(10);
        store.RecordVerified("amazon");
        store.RecordVerified("tidal");
        // Qobuz deliberately has no verification record: its session requires verification.

        var outcome = await service.RecoverPendingDetailedAsync(GuardedVerificationRelease(3));

        Assert.Equal(2, outcome.Released);
        Assert.False(outcome.Failed);
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("provider-amazon"))!.Status);
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("provider-tidal"))!.Status);
        Assert.Equal("failed", (await _queueRepository.GetByUuidAsync("provider-qobuz"))!.Status);
    }

    [Fact]
    public async Task RecoverPending_WhenReadinessLoaderThrows_RemainsPendingAndReportsFailure()
    {
        var (service, store) = CreateVerificationService();
        await SeedProviderFailedRowAsync("loader-failure", "qobuz");
        await SetRetryColumnsAsync("loader-failure", 3, DateTimeOffset.UtcNow.AddHours(1));
        await Task.Delay(10);
        store.RecordVerified("qobuz");

        await using var providers = new ServiceCollection()
            .AddSingleton(_queueRepository)
            .AddSingleton(_settingsService)
            .AddSingleton(service)
            .AddSingleton(new WatchlistPublicApiReadinessService(
                _settingsService,
                new EmptyAmazonRegistry(),
                new ThrowingQobuzRegistry(),
                new EmptyTidalRegistry(),
                null!,
                null!,
                null!,
                null,
                NullLogger<WatchlistPublicApiReadinessService>.Instance))
            .BuildServiceProvider();

        var outcome = await PublicApiVerificationRetry.RecoverPendingDetailedAsync(providers, CancellationToken.None);

        Assert.Equal(0, outcome.Released);
        Assert.True(outcome.Failed);
        Assert.Equal("failed", (await _queueRepository.GetByUuidAsync("loader-failure", CancellationToken.None))!.Status);
    }

    private sealed class ThrowingQobuzRegistry : IQobuzPublicProviderRegistry
    {
        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("readiness loader unavailable");
        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("readiness loader unavailable");
        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<QobuzPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }



    private async Task SeedProviderFailedRowAsync(string uuid, string engine)
    {
        var payload = JsonSerializer.Serialize(new
        {
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = engine, Quality = "27", RequiredInputs = System.Array.Empty<string>(), ResolutionStrategy = "direct_url" }
            },
            FallbackHistory = new[]
            {
                new { StepId = "step-0", Engine = engine, Status = "failed", ErrorClass = FallbackFailureClassifier.ProviderVerificationRequired, Detail = "verification required", Generation = 1 }
            },
            RetryGeneration = 1
        });
        await _queueRepository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: engine, ArtistName: "Artist", TrackTitle: "Track " + uuid,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            Status: "failed", PayloadJson: payload,
            Progress: 0, Downloaded: 0, Failed: 1, Error: "verification required",
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
    }

    [Fact]
    public async Task ConnectedPipeline_EnrichmentFinalizationResumesQueuedDownloads()
    {
        using var context = await CreateConnectedPipelineAsync();
        try
        {
            using var pipelineCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var pipelineTask = InvokeTryRunEnrichmentPipelineAsync(context.Orchestration, pipelineCancellation.Token);
            await context.Harness.RunnerGate!.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30), pipelineCancellation.Token);

            // Tagging has ended and the job is held in post-processing: downloads stay
            // blocked for execution (manual queueing remains allowed), and the reported
            // stage is still the actual Enriching stage.
            Assert.Equal(
                DownloadOrchestrationService.OrchestrationPhase.Enriching,
                context.Orchestration.GetStatusSnapshot().Phase);
            Assert.False((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);
            Assert.True((await context.Orchestration.EvaluateManualQueueGateAsync()).Allowed);

            // Downloads queued while enrichment owns the files.
            await SeedQueuedDownloadAsync(context.Queue, "connected-amazon", "amazon");
            await SeedQueuedDownloadAsync(context.Queue, "connected-tidal", "tidal");

            context.Harness.RunnerGate.Release();
            Assert.True(await pipelineTask.WaitAsync(TimeSpan.FromSeconds(90), pipelineCancellation.Token));

            var phaseAfter = context.Orchestration.GetStatusSnapshot().Phase;
            var rowAfter = (await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.NotEqual(
                DownloadOrchestrationService.OrchestrationPhase.Enriching,
                phaseAfter);
            Assert.True(
                phaseAfter == DownloadOrchestrationService.OrchestrationPhase.Idle
                || (rowAfter.FinalizationStatus is "verified" or "not_required"
                    && phaseAfter == DownloadOrchestrationService.OrchestrationPhase.Downloading),
                $"phase={phaseAfter} enrichment={rowAfter.EnrichmentStatus} finalization={rowAfter.FinalizationStatus} error={rowAfter.Error} files=[{string.Join(",", Directory.GetFiles(context.Directory, "*.flac", SearchOption.AllDirectories))}] logs=[{string.Join(" | ", context.Harness.Provider.GetRequiredService<LibraryConfigStore>().GetLogs().TakeLast(12).Select(log => log.Message))}]");
            Assert.True((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);

            var wakeStartedAt = DateTimeOffset.UtcNow;
            await context.WakeSignal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.True(DateTimeOffset.UtcNow - wakeStartedAt < TimeSpan.FromSeconds(2),
                "the download processor wake signal was not pulsed after finalization");

            // Resumed acquisition: the first queued download is dequeuable without user action.
            var dequeued = await context.Queue.DequeueNextWithPublicEngineLimitAsync(
                ["amazon", "tidal", "qobuz"], newestFirst: false, CancellationToken.None);
            Assert.NotNull(dequeued);
            Assert.Equal("connected-amazon", dequeued!.QueueUuid);

            // Physical and persisted finalization evidence.
            Assert.True(context.EnrichmentHandler.Requests > 0, "enrichment never consulted the provider fixture");
            var finalFile = Assert.Single(Directory.GetFiles(Path.Join(context.Directory, "library"), "*.flac", SearchOption.AllDirectories));
            Assert.False(File.Exists(context.StagingPath), "the staging file should have moved exactly once");
            using (var tagged = TagLib.File.Create(finalFile))
            {
                Assert.Equal("ConnectedTitle", tagged.Tag.Title);
                Assert.Contains("ConnectedGenre", tagged.Tag.Genres);
            }
            var library = context.Harness.Provider.GetRequiredService<LibraryRepository>();
            Assert.NotEmpty(await library.GetTrackIdsByFilePathsAsync([finalFile], CancellationToken.None));

            var row = (await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.Equal("completed", row.EnrichmentStatus);
            Assert.True(row.FinalizationStatus is "verified" or "not_required",
                $"finalization={row.FinalizationStatus} finalDestinations={row.FinalDestinationsJson} payload={row.PayloadJson} logs=[{string.Join(" | ", context.Harness.Provider.GetRequiredService<LibraryConfigStore>().GetLogs().TakeLast(10).Select(log => log.Message))}]");
        }
        finally
        {
            context.Harness.RunnerGate?.Release();
        }
    }

    [Fact]
    public async Task ConnectedPipeline_IngestionFailurePreservesPendingAndReleasesGate()
    {
        // Controlled ingestion contention/failure: the ingestion repository points at a
        // database inside a directory that does not exist, so every library read fails
        // immediately. Finalization must leave durable pending work (not a false
        // completion) and must not strand the gate or the Enriching phase.
        using var context = await CreateConnectedPipelineAsync((directory, harness) =>
            new KnownLibraryFileIngestionService(
                new LibraryRepository(
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Library"] = $"Data Source={Path.Join(directory, "missing-dir", "library.db")}"
                    }).Build(),
                    NullLogger<LibraryRepository>.Instance),
                harness.Provider.GetRequiredService<LibraryConfigStore>(),
                harness.Provider.GetRequiredService<LocalLibraryScanner>(),
                harness.Provider,
                NullLogger<KnownLibraryFileIngestionService>.Instance));
        try
        {
            using var pipelineCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var pipelineTask = InvokeTryRunEnrichmentPipelineAsync(context.Orchestration, pipelineCancellation.Token);
            await context.Harness.RunnerGate!.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30), pipelineCancellation.Token);
            Assert.False((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);
            context.Harness.RunnerGate.Release();

            var pipelineResult = await pipelineTask.WaitAsync(TimeSpan.FromSeconds(90), pipelineCancellation.Token);
            var rowDiagnostic = (await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.True(pipelineResult,
                $"enrichment={rowDiagnostic.EnrichmentStatus} finalization={rowDiagnostic.FinalizationStatus} error={rowDiagnostic.Error} stagingExists={File.Exists(context.StagingPath)} files=[{string.Join(",", Directory.GetFiles(context.Directory, "*.flac", SearchOption.AllDirectories))}] logs=[{string.Join(" | ", context.Harness.Provider.GetRequiredService<LibraryConfigStore>().GetLogs().TakeLast(8).Select(log => log.Message))}]");

            Assert.NotEqual(
                DownloadOrchestrationService.OrchestrationPhase.Enriching,
                context.Orchestration.GetStatusSnapshot().Phase);
            Assert.True((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);

            var row = (await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.Equal("completed", row.EnrichmentStatus);
            Assert.Equal("pending", row.FinalizationStatus);

            // The move itself happened exactly once; ingestion was never verified.
            var finalFile = Assert.Single(Directory.GetFiles(Path.Join(context.Directory, "library"), "*.flac", SearchOption.AllDirectories));
            Assert.False(File.Exists(context.StagingPath));

            // Full orchestration recovery with completely fresh instances over the
            // reopened persistence: no manual ingestion beforehand — the rerun
            // pipeline itself must verify the already-moved destination, mark the
            // row verified, persist completion markers, and move nothing again.
            using var harness2 = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                context.Directory, libraryRoot: Path.Join(context.Directory, "library"), reuseData: true);
            var reopenedQueue = new DownloadQueueRepository(
                harness2.Configuration, NullLogger<DownloadQueueRepository>.Instance);
            var requestsBeforeRerun = context.EnrichmentHandler.Requests;
            var harnessSettings = harness2.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            using var freshOrchestration = CreateOrchestration(
                harness2.Configuration, reopenedQueue, harnessSettings, context.Directory);
            void UseHarnessDependency<T>(string fieldName)
            {
                var dependency = harness2.Provider.GetService(typeof(T));
                if (dependency is not null)
                {
                    typeof(DownloadOrchestrationService)
                        .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(freshOrchestration, dependency);
                }
            }

            typeof(DownloadOrchestrationService)
                .GetField("_autoTagService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(freshOrchestration, harness2.Service);
            UseHarnessDependency<AutoTagProfileResolutionService>("_profileResolutionService");
            UseHarnessDependency<KnownLibraryFileIngestionService>("_knownFileIngestionService");
            typeof(DownloadOrchestrationService)
                .GetField("_downloadMoveService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(freshOrchestration, new AutoTagDownloadMoveService(reopenedQueue, harnessSettings,
                    harness2.Provider.GetRequiredService<LibraryRepository>(),
                    harness2.Provider.GetRequiredService<IServiceScopeFactory>(),
                    harness2.Provider.GetRequiredService<QuickTagService>(), NullLogger<AutoTagDownloadMoveService>.Instance));
            UseHarnessDependency<LibraryRepository>("_libraryRepository");
            UseHarnessDependency<LibraryConfigStore>("_configStore");
            UseHarnessDependency<AutoTagConfigBuilder>("_configBuilder");
            UseHarnessDependency<DeezSpoTagSettingsService>("_settingsService");
            SetOrchestrationField(freshOrchestration, "_pipelineRequested", true);
            SetOrchestrationField(freshOrchestration, "_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));
            using var rerunCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var rerun = await InvokeTryRunEnrichmentPipelineAsync(freshOrchestration, rerunCancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(90), rerunCancellation.Token);
            Assert.True(rerun);

            var recoveredRow = (await reopenedQueue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.Equal("completed", recoveredRow.EnrichmentStatus);
            Assert.Equal("verified", recoveredRow.FinalizationStatus);
            Assert.True((await freshOrchestration.EvaluateDownloadGateAsync()).Allowed);
            Assert.NotEqual(
                DownloadOrchestrationService.OrchestrationPhase.Enriching,
                freshOrchestration.GetStatusSnapshot().Phase);

            // Completion markers persisted on the fresh instance: the row no longer
            // reports pending work, enrichment was not replayed, and no duplicate
            // move happened.
            var markerMethod = typeof(DownloadOrchestrationService).GetMethod(
                "BuildCompletionMarker", BindingFlags.Static | BindingFlags.NonPublic)!;
            var marker = (string?)markerMethod.Invoke(null, [recoveredRow]);
            Assert.False(string.IsNullOrWhiteSpace(marker));
            var markers = (Dictionary<string, DateTimeOffset>)typeof(DownloadOrchestrationService).GetField(
                "_processedCompletionByQueueItem", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(freshOrchestration)!;
            Assert.Contains(marker!, markers.Keys);
            var markerFile = Path.Join(context.Directory, "autotag", "processed-completions.json");
            Assert.True(File.Exists(markerFile), "persisted completion markers file is missing");
            Assert.Contains(marker!, await File.ReadAllTextAsync(markerFile));
            var hasPendingMethod = typeof(DownloadOrchestrationService).GetMethod(
                "HasPendingPostDownloadEnrichmentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.False(await (Task<bool>)hasPendingMethod.Invoke(
                freshOrchestration, [CancellationToken.None])!);
            Assert.Equal(requestsBeforeRerun, context.EnrichmentHandler.Requests);
            Assert.Single(Directory.GetFiles(Path.Join(context.Directory, "library"), "*.flac", SearchOption.AllDirectories));
            Assert.False(File.Exists(context.StagingPath));
        }
        finally
        {
            context.Harness.RunnerGate?.Release();
        }
    }

    [Fact]
    public async Task ConnectedPipeline_CancellationPreservesPendingAndReleasesGateAfterJobEnds()
    {
        using var context = await CreateConnectedPipelineAsync();
        try
        {
            using var pipelineCancellation = new CancellationTokenSource();
            var pipelineTask = InvokeTryRunEnrichmentPipelineAsync(context.Orchestration, pipelineCancellation.Token);
            await context.Harness.RunnerGate!.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await pipelineCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pipelineTask);

            // The AutoTag job itself is still held by the runner gate, so it remains an
            // active writer: execution stays blocked until that job actually ends.
            Assert.False((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);

            context.Harness.RunnerGate.Release();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (DateTimeOffset.UtcNow < deadline
                   && !(await context.Orchestration.EvaluateDownloadGateAsync()).Allowed)
            {
                await Task.Delay(50);
            }

            Assert.True((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);
            Assert.NotEqual(
                DownloadOrchestrationService.OrchestrationPhase.Enriching,
                context.Orchestration.GetStatusSnapshot().Phase);

            // Reopen persistence: pending work survives, is not falsely completed, and the
            // staging file was neither moved nor duplicated.
            var reopened = new DownloadQueueRepository(context.Harness.Configuration, NullLogger<DownloadQueueRepository>.Instance);
            var row = (await reopened.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.Equal("completed", row.Status);
            Assert.NotEqual("completed", row.EnrichmentStatus);
            Assert.NotEqual("not_required", row.EnrichmentStatus);
            Assert.Equal("pending", row.FinalizationStatus);
            Assert.True(File.Exists(context.StagingPath));
            Assert.Single(Directory.GetFiles(context.Directory, "*.flac", SearchOption.AllDirectories));
        }
        finally
        {
            context.Harness.RunnerGate?.Release();
        }
    }

    [Fact]
    public async Task ConnectedPipeline_CrashAfterMoveMarkingBeforeIngestionVerificationRecovers()
    {
        // Crash window: the move service already moved the file, persisted final
        // destinations and marked the row "moved", and enrichment completed — but
        // the process died before orchestration verified ingestion. Completed
        // enrichment alone must not strand this row as finalized: the pipeline
        // must re-enter, verify ingestion of the destination, and only then mark
        // the row verified, without replaying enrichment or moving anything again.
        using var context = await CreateConnectedPipelineAsync();
        try
        {
            var destinationPath = Path.Join(
                context.Directory, "library", "ConnectedArtist", "ConnectedAlbum", "fixture.flac");
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Move(context.StagingPath, destinationPath);
            await context.Queue.SetEnrichmentStatusAsync(context.QueueUuid, "completed", CancellationToken.None);
            await context.Queue.UpdateFinalDestinationsAsync(
                context.QueueUuid,
                JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    [context.StagingPath] = destinationPath
                }),
                cancellationToken: CancellationToken.None);
            await context.Queue.MarkMoveSucceededAsync(context.QueueUuid, CancellationToken.None);

            var library = context.Harness.Provider.GetRequiredService<LibraryRepository>();
            Assert.Empty(await library.GetTrackIdsByFilePathsAsync([destinationPath], CancellationToken.None));
            var crashed = (await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.Equal("completed", crashed.EnrichmentStatus);
            Assert.Equal("moved", crashed.FinalizationStatus);

            using var pipelineCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var pipelineResult = await InvokeTryRunEnrichmentPipelineAsync(context.Orchestration, pipelineCancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(90), pipelineCancellation.Token);
            Assert.True(pipelineResult,
                $"finalization={(await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!.FinalizationStatus} " +
                $"files=[{string.Join(",", Directory.GetFiles(context.Directory, "*.flac", SearchOption.AllDirectories))}] " +
                $"logs=[{string.Join(" | ", context.Harness.Provider.GetRequiredService<LibraryConfigStore>().GetLogs().TakeLast(10).Select(log => log.Message))}]");

            var recovered = (await context.Queue.GetByUuidAsync(context.QueueUuid, CancellationToken.None))!;
            Assert.Equal("completed", recovered.EnrichmentStatus);
            Assert.Equal("verified", recovered.FinalizationStatus);
            Assert.NotEmpty(await library.GetTrackIdsByFilePathsAsync([destinationPath], CancellationToken.None));
            Assert.Equal(0, context.EnrichmentHandler.Requests);
            Assert.Single(Directory.GetFiles(Path.Join(context.Directory, "library"), "*.flac", SearchOption.AllDirectories));
            Assert.False(File.Exists(context.StagingPath));
            Assert.True((await context.Orchestration.EvaluateDownloadGateAsync()).Allowed);
        }
        finally
        {
            context.Harness.RunnerGate?.Release();
        }
    }

    private async Task SeedQueuedDownloadAsync(DownloadQueueRepository queue, string uuid, string engine)
    {
        await queue.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: engine, ArtistName: "Queued", TrackTitle: "Track " + uuid,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: 1, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            Status: "queued", PayloadJson: JsonSerializer.Serialize(new { AudioAcquired = false }),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
    }

    private static async Task CreateTaggedFlacAsync(string path, string title = "ConnectedTitle", string artist = "ConnectedArtist", string album = "ConnectedAlbum")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-c:a", "flac", "-y", path
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var errorTask = process!.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var error = await errorTask;
        Assert.True(process.ExitCode == 0, error);
        Assert.True(new FileInfo(path).Length > 0);

        using var file = TagLib.File.Create(path);
        file.Tag.Title = title;
        file.Tag.Performers = [artist];
        file.Tag.AlbumArtists = [artist];
        file.Tag.Album = album;
        file.Save();
    }

    private sealed class ConnectedEnrichmentHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("itunes.apple.com", request.RequestUri!.Host);
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {"resultCount":1,"results":[{"wrapperType":"track","kind":"song","trackId":991001,
                "collectionId":991010,"artistId":991020,"trackName":"ConnectedTitle","artistName":"ConnectedArtist",
                "collectionName":"ConnectedAlbum","primaryGenreName":"ConnectedGenre","trackTimeMillis":1000,
                "releaseDate":"2020-01-01T00:00:00Z","trackNumber":1,"trackCount":1,"discNumber":1,"discCount":1}]}
                """, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ConnectedPipelineContext : IDisposable
    {
        public required DownloadOrchestrationService Orchestration { get; init; }
        public required AutoTagConsistencyLifecycleTest.Harness Harness { get; init; }
        public required DownloadQueueRepository Queue { get; init; }
        public required string Directory { get; init; }
        public required string StagingPath { get; init; }
        public required string QueueUuid { get; init; }
        public required DownloadQueueWakeSignal WakeSignal { get; init; }
        public required ConnectedEnrichmentHandler EnrichmentHandler { get; init; }
        public required HttpClient EnrichmentClient { get; init; }
        public required TestConfigRootScope ConfigScope { get; init; }

        public void Dispose()
        {
            Orchestration.Dispose();
            EnrichmentClient.Dispose();
            Harness.Dispose();
            ConfigScope.Dispose();
        }
    }

    private async Task<ConnectedPipelineContext> CreateConnectedPipelineAsync(
        Func<string, AutoTagConsistencyLifecycleTest.Harness, KnownLibraryFileIngestionService>? ingestionOverride = null)
    {
        var directory = Path.Join(_tempRoot, "connected-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var configScope = new TestConfigRootScope(directory);
        var handler = new ConnectedEnrichmentHandler();
        var enrichmentClient = new HttpClient(handler);
        var matcher = new ItunesMatcher(new ItunesClient(enrichmentClient, NullLogger<ItunesClient>.Instance));
        var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            directory, libraryRoot: Path.Join(directory, "library"), gatedRunner: true, itunesMatcher: matcher);
        try
        {
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var currentSettings = settings.LoadSettings();
            currentSettings.DownloadLocation = directory;
            currentSettings.EmbedMaxQualityCover = false;
            currentSettings.SaveArtwork = false;
            currentSettings.SaveArtworkArtist = false;
            currentSettings.SaveLyrics = false;
            currentSettings.LrcType = string.Empty;
            currentSettings.SyncedLyrics = false;
            var tagSettings = currentSettings.Tags ?? new TagSettings();
            tagSettings.Cover = false;
            tagSettings.Lyrics = false;
            tagSettings.SyncedLyrics = false;
            currentSettings.Tags = tagSettings;
            settings.SaveSettings(currentSettings);

            var profileService = harness.Provider.GetRequiredService<TaggingProfileService>();
            var profiles = await profileService.LoadAsync();
            var profile = profiles.First(item => item.Id == "lifecycle-profile");
            profile.TagConfig.Genre = TagSource.AutoTagPlatform;
            profile.AutoTag.Data["platforms"] = JsonSerializer.SerializeToElement(new[] { "itunes" });
            profile.AutoTag.Data["gapFillTags"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
            profile.AutoTag.Data["overwrite"] = JsonSerializer.SerializeToElement(true);
            profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(false);
            await profileService.SaveAsync(profiles);

            var stagingPath = Path.Join(directory, "ConnectedArtist", "ConnectedAlbum", "fixture.flac");
            await CreateTaggedFlacAsync(stagingPath);
            var queueUuid = "connected-acquired";
            await queue.EnqueueAsync(new DownloadQueueItem(
                Id: 0, QueueUuid: queueUuid, Engine: "deezer", ArtistName: "ConnectedArtist",
                TrackTitle: "ConnectedTitle", Isrc: null, DeezerTrackId: null, DeezerAlbumId: null,
                DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
                AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
                DestinationFolderId: 1, QualityRank: null, QueueOrder: null, ContentType: "stereo",
                FinalizationStatus: "pending", EnrichmentStatus: "pending", Status: "completed",
                PayloadJson: JsonSerializer.Serialize(new
                {
                    filePath = stagingPath,
                    AudioAcquired = true,
                    DestinationFolderId = 1
                }),
                Progress: 100, Downloaded: 1, Failed: 0, Error: null,
                CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);

            var orchestration = CreateOrchestration(harness.Configuration, queue, settings, directory);
            void UseHarnessDependency<T>(string fieldName, object? replacement = null)
            {
                var dependency = replacement ?? harness.Provider.GetService(typeof(T));
                if (dependency is not null)
                {
                    typeof(DownloadOrchestrationService)
                        .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(orchestration, dependency);
                }
            }

            typeof(DownloadOrchestrationService)
                .GetField("_autoTagService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(orchestration, harness.Service);
            UseHarnessDependency<AutoTagProfileResolutionService>("_profileResolutionService");
            UseHarnessDependency<KnownLibraryFileIngestionService>(
                "_knownFileIngestionService",
                ingestionOverride?.Invoke(directory, harness));
            typeof(DownloadOrchestrationService)
                .GetField("_downloadMoveService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(orchestration, new AutoTagDownloadMoveService(queue, settings,
                    harness.Provider.GetRequiredService<LibraryRepository>(),
                    harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                    harness.Provider.GetRequiredService<QuickTagService>(), NullLogger<AutoTagDownloadMoveService>.Instance));
            UseHarnessDependency<LibraryRepository>("_libraryRepository");
            UseHarnessDependency<LibraryConfigStore>("_configStore");
            UseHarnessDependency<AutoTagConfigBuilder>("_configBuilder");
            UseHarnessDependency<DeezSpoTagSettingsService>("_settingsService");
            SetOrchestrationField(orchestration, "_pipelineRequested", true);
            SetOrchestrationField(orchestration, "_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));

            return new ConnectedPipelineContext
            {
                Orchestration = orchestration,
                Harness = harness,
                Queue = queue,
                Directory = directory,
                StagingPath = stagingPath,
                QueueUuid = queueUuid,
                WakeSignal = GetWakeSignal(orchestration),
                EnrichmentHandler = handler,
                EnrichmentClient = enrichmentClient,
                ConfigScope = configScope
            };
        }
        catch
        {
            enrichmentClient.Dispose();
            harness.Dispose();
            configScope.Dispose();
            throw;
        }
    }

    [Fact]
    public async Task IngestAndVerify_DoubleHousekeepingFailureReportsIncompleteHousekeeping()
    {
        // Both the media-server outbox enqueue and its direct fallback fail (the
        // outbox table is dropped): the tracks are still verified in the library,
        // but the summary must report incomplete housekeeping instead of silently
        // dropping the refresh work, so durable callers keep the item pending.
        var directory = Path.Join(_tempRoot, "ingest-housekeeping-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            directory, libraryRoot: Path.Join(directory, "library"));
        await using (var db = new SqliteConnection($"Data Source={Path.Join(directory, "library.db")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS media_server_refresh_outbox";
            await command.ExecuteNonQueryAsync();
        }

        var filePath = Path.Join(directory, "library", "House Artist", "House Album", "House Track.flac");
        await CreateTaggedFlacAsync(filePath, "House Track", "House Artist", "House Album");
        var providers = new ServiceCollection()
            .AddSingleton(Uninitialized<MediaServerRefreshOutboxService>())
            .BuildServiceProvider();
        var ingestion = new KnownLibraryFileIngestionService(
            harness.Provider.GetRequiredService<LibraryRepository>(),
            harness.Provider.GetRequiredService<LibraryConfigStore>(),
            harness.Provider.GetRequiredService<LocalLibraryScanner>(),
            providers,
            NullLogger<KnownLibraryFileIngestionService>.Instance);

        var summary = await ingestion.IngestAndVerifyAsync(
            new Dictionary<long, List<string>> { [1] = [filePath] },
            CancellationToken.None);

        Assert.Empty(summary.MissingFilePaths);
        Assert.True(summary.HousekeepingIncomplete);
        Assert.False(summary.IsComplete);
        Assert.NotEmpty(await harness.Provider.GetRequiredService<LibraryRepository>()
            .GetTrackIdsByFilePathsAsync([filePath], CancellationToken.None));
    }

    [Fact]
    public async Task NormalizeOnReopen_ExemptsVerifiedRowsButReopensMovedIdentityRows()
    {
        await SeedFinalizationRowAsync("norm-verified", "verified", "{\"staging/a.flac\":\"library/a.flac\"}");
        await SeedFinalizationRowAsync("norm-moved", "moved", "{\"staging/b.flac\":\"library/b.flac\"}");
        await SeedFinalizationRowAsync("norm-identity", "moved", "{\"library/c.flac\":\"library/c.flac\"}");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = $"Data Source={_queueDbPath}"
        }).Build();
        var reopened = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        // First read forces schema normalization on the reopened repository.
        Assert.NotNull(await reopened.GetByUuidAsync("norm-verified", CancellationToken.None));

        // "verified" is the only exemption: it is written solely after ingestion
        // verification. Interrupted-after-movement "moved" rows stay recoverable
        // pending work even though enrichment completed, and identity-only
        // destination maps are reopened outright.
        Assert.Equal("verified", (await reopened.GetByUuidAsync("norm-verified", CancellationToken.None))!.FinalizationStatus);
        Assert.Equal("moved", (await reopened.GetByUuidAsync("norm-moved", CancellationToken.None))!.FinalizationStatus);
        var identity = (await reopened.GetByUuidAsync("norm-identity", CancellationToken.None))!;
        Assert.Equal("pending", identity.FinalizationStatus);
        Assert.Equal("pending", identity.EnrichmentStatus);

        var candidates = (await reopened.GetPostDownloadRecoveryCandidatesAsync(CancellationToken.None))
            .Select(candidate => candidate.QueueUuid)
            .ToList();
        Assert.Contains("norm-moved", candidates);
        Assert.DoesNotContain("norm-verified", candidates);
    }

    private async Task SeedFinalizationRowAsync(string uuid, string moveStatus, string finalDestinationsJson)
    {
        await _queueRepository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: "deezer", ArtistName: "Artist", TrackTitle: "Track " + uuid,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: 5, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            FinalizationStatus: moveStatus, EnrichmentStatus: "completed", Status: "completed",
            PayloadJson: JsonSerializer.Serialize(new
            {
                filePath = "staging/" + uuid + ".flac",
                AudioAcquired = true,
                DestinationFolderId = 5
            }),
            Progress: 100, Downloaded: 1, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
        await using var db = new SqliteConnection($"Data Source={_queueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET final_destinations_json = $json WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$json", finalDestinationsJson);
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task CloseAlreadyMovedDestination_VerifiesIngestionBeforeSettling()
    {
        // Rows interrupted after movement whose payload no longer resolves as a
        // resumable staging source reach the already-finalized close branch. A
        // destination file on disk alone must not settle them: ingestion is
        // verified first, and only then is the row marked verified. Rows whose
        // destination folder is unknown to the library stay pending.
        var harnessRoot = Path.Join(Path.GetTempPath(), "deezspotag-close-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(harnessRoot);
        try
        {
            using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                harnessRoot, libraryRoot: Path.Join(harnessRoot, "library"));
            SetOrchestrationField(_orchestration, "_knownFileIngestionService",
                harness.Provider.GetRequiredService<KnownLibraryFileIngestionService>());
            SetOrchestrationField(_orchestration, "_downloadMoveService",
                new AutoTagDownloadMoveService(
                    _queueRepository,
                    harness.Provider.GetRequiredService<DeezSpoTagSettingsService>(),
                    harness.Provider.GetRequiredService<LibraryRepository>(),
                    harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                    harness.Provider.GetRequiredService<QuickTagService>(),
                    NullLogger<AutoTagDownloadMoveService>.Instance));

            var verifiedDestination = Path.Join(harnessRoot, "library", "Close Artist", "Close Album", "Close Track.flac");
            await CreateTaggedFlacAsync(verifiedDestination, "Close Track", "Close Artist", "Close Album");
            var unverifiedDestination = Path.Join(harnessRoot, "library", "Close Artist", "Close Album", "Other Track.flac");
            await CreateTaggedFlacAsync(unverifiedDestination, "Other Track", "Close Artist", "Close Album");

            await SeedAlreadyMovedRowAsync("close-verified", destinationFolderId: 1, verifiedDestination);
            await SeedAlreadyMovedRowAsync("close-unverified", destinationFolderId: 999, unverifiedDestination);

            var closeMethod = typeof(DownloadOrchestrationService).GetMethod(
                "CloseCompletedItemsWithoutStagingFilesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pending = new List<DownloadQueueItem>
            {
                (await _queueRepository.GetByUuidAsync("close-verified", CancellationToken.None))!,
                (await _queueRepository.GetByUuidAsync("close-unverified", CancellationToken.None))!
            };
            var remaining = await (Task<List<DownloadQueueItem>>)closeMethod.Invoke(
                _orchestration, [pending, _tempRoot, CancellationToken.None])!;

            var verifiedRow = (await _queueRepository.GetByUuidAsync("close-verified", CancellationToken.None))!;
            Assert.Equal("verified", verifiedRow.FinalizationStatus);
            Assert.Equal("completed", verifiedRow.EnrichmentStatus);
            Assert.NotEmpty(await harness.Provider.GetRequiredService<LibraryRepository>()
                .GetTrackIdsByFilePathsAsync([verifiedDestination], CancellationToken.None));
            Assert.DoesNotContain(remaining, item => item.QueueUuid == "close-verified");

            var unverifiedRow = (await _queueRepository.GetByUuidAsync("close-unverified", CancellationToken.None))!;
            Assert.Equal("moved", unverifiedRow.FinalizationStatus);
            Assert.Contains(remaining, item => item.QueueUuid == "close-unverified");
        }
        finally
        {
            try { Directory.Delete(harnessRoot, recursive: true); }
            catch { /* Best effort. */ }
        }
    }

    private async Task SeedAlreadyMovedRowAsync(string uuid, long destinationFolderId, string destinationPath)
    {
        var stagingPath = Path.Join(_tempRoot, "staging", uuid + ".flac");
        await _queueRepository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: "deezer", ArtistName: "Close Artist", TrackTitle: "Track " + uuid,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: destinationFolderId, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            FinalizationStatus: "moved", EnrichmentStatus: "completed", Status: "completed",
            PayloadJson: JsonSerializer.Serialize(new
            {
                filePath = stagingPath,
                AudioAcquired = true,
                DestinationFolderId = destinationFolderId
            }),
            Progress: 100, Downloaded: 1, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
        await _queueRepository.UpdateFinalDestinationsAsync(
            uuid,
            JsonSerializer.Serialize(new Dictionary<string, string> { [stagingPath] = destinationPath }),
            cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task IngestAndVerify_MissingRequiredOutputRemainsIncomplete()
    {
        var directory = Path.Join(_tempRoot, "ingest-partial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            directory, libraryRoot: Path.Join(directory, "library"));
        var presentPath = Path.Join(directory, "library", "Partial Artist", "Partial Album", "Present.flac");
        var missingPath = Path.Join(directory, "library", "Partial Artist", "Partial Album", "Missing.flac");
        await CreateTaggedFlacAsync(presentPath, "Present", "Partial Artist", "Partial Album");
        await CreateTaggedFlacAsync(missingPath, "Missing", "Partial Artist", "Partial Album");
        File.Delete(missingPath);

        var ingestion = harness.Provider.GetRequiredService<KnownLibraryFileIngestionService>();
        var summary = await ingestion.IngestAndVerifyAsync(
            new Dictionary<long, List<string>> { [1] = [presentPath, missingPath] },
            CancellationToken.None);

        Assert.False(summary.IsComplete);
        Assert.Contains(missingPath, summary.MissingFilePaths);
        Assert.Contains(presentPath, summary.IngestedFilePaths);

        // Restoring the missing output lets the same verification complete
        // without duplicating the already-ingested track.
        await CreateTaggedFlacAsync(missingPath, "Missing", "Partial Artist", "Partial Album");
        var recovered = await ingestion.IngestAndVerifyAsync(
            new Dictionary<long, List<string>> { [1] = [presentPath, missingPath] },
            CancellationToken.None);
        Assert.True(recovered.IsComplete, $"missing={string.Join(",", recovered.MissingFilePaths)}");
        var ids = await harness.Provider.GetRequiredService<LibraryRepository>()
            .GetTrackIdsByFilePathsAsync([presentPath, missingPath], CancellationToken.None);
        Assert.Equal(2, ids.Count);
    }

    [Fact]
    public async Task CloseAlreadyMovedDestination_PartialDestinationSetStaysPendingUntilRestored()
    {
        var harnessRoot = Path.Join(Path.GetTempPath(), "deezspotag-close-partial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(harnessRoot);
        try
        {
            using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                harnessRoot, libraryRoot: Path.Join(harnessRoot, "library"));
            SetOrchestrationField(_orchestration, "_knownFileIngestionService",
                harness.Provider.GetRequiredService<KnownLibraryFileIngestionService>());
            SetOrchestrationField(_orchestration, "_downloadMoveService",
                new AutoTagDownloadMoveService(
                    _queueRepository,
                    harness.Provider.GetRequiredService<DeezSpoTagSettingsService>(),
                    harness.Provider.GetRequiredService<LibraryRepository>(),
                    harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                    harness.Provider.GetRequiredService<QuickTagService>(),
                    NullLogger<AutoTagDownloadMoveService>.Instance));

            var presentDestination = Path.Join(harnessRoot, "library", "Close Artist", "Close Album", "Present.flac");
            var missingDestination = Path.Join(harnessRoot, "library", "Close Artist", "Close Album", "Missing.flac");
            await CreateTaggedFlacAsync(presentDestination, "Present", "Close Artist", "Close Album");

            var stagingOne = Path.Join(_tempRoot, "staging", "close-partial-one.flac");
            var stagingTwo = Path.Join(_tempRoot, "staging", "close-partial-two.flac");
            await _queueRepository.EnqueueAsync(new DownloadQueueItem(
                Id: 0, QueueUuid: "close-partial", Engine: "deezer", ArtistName: "Close Artist", TrackTitle: "Partial",
                Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
                SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
                AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
                DestinationFolderId: 1, QualityRank: null, QueueOrder: null, ContentType: "stereo",
                FinalizationStatus: "moved", EnrichmentStatus: "completed", Status: "completed",
                PayloadJson: JsonSerializer.Serialize(new
                {
                    filePath = stagingOne,
                    AudioAcquired = true,
                    DestinationFolderId = 1
                }),
                Progress: 100, Downloaded: 1, Failed: 0, Error: null,
                CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
            await _queueRepository.UpdateFinalDestinationsAsync(
                "close-partial",
                JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    [stagingOne] = presentDestination,
                    [stagingTwo] = missingDestination
                }),
                cancellationToken: CancellationToken.None);

            var closeMethod = typeof(DownloadOrchestrationService).GetMethod(
                "CloseCompletedItemsWithoutStagingFilesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            async Task<List<DownloadQueueItem>> InvokeCloseAsync()
            {
                var pending = new List<DownloadQueueItem>
                {
                    (await _queueRepository.GetByUuidAsync("close-partial", CancellationToken.None))!
                };
                return await (Task<List<DownloadQueueItem>>)closeMethod.Invoke(
                    _orchestration, [pending, _tempRoot, CancellationToken.None])!;
            }

            // One of two required destinations is missing: no false verification.
            var remaining = await InvokeCloseAsync();
            Assert.Contains(remaining, item => item.QueueUuid == "close-partial");
            Assert.Equal("moved", (await _queueRepository.GetByUuidAsync("close-partial", CancellationToken.None))!.FinalizationStatus);

            // Restoring the missing output settles the row on the next cycle,
            // without duplicating the already-ingested destination track.
            await CreateTaggedFlacAsync(missingDestination, "Missing", "Close Artist", "Close Album");
            remaining = await InvokeCloseAsync();
            Assert.DoesNotContain(remaining, item => item.QueueUuid == "close-partial");
            var settled = (await _queueRepository.GetByUuidAsync("close-partial", CancellationToken.None))!;
            Assert.Equal("verified", settled.FinalizationStatus);
            Assert.Equal("completed", settled.EnrichmentStatus);
            var ids = await harness.Provider.GetRequiredService<LibraryRepository>()
                .GetTrackIdsByFilePathsAsync([presentDestination, missingDestination], CancellationToken.None);
            Assert.Equal(2, ids.Count);
        }
        finally
        {
            try { Directory.Delete(harnessRoot, recursive: true); }
            catch { /* Best effort. */ }
        }
    }

    public void Dispose()
    {
        _orchestration.Dispose();
        _configScope.Dispose();
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best effort.
        }
    }

    private Task<bool> InvokeHasPendingAsync()
    {
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "HasPendingPostDownloadEnrichmentAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("HasPendingPostDownloadEnrichmentAsync was not found.");
        return (Task<bool>)method.Invoke(_orchestration, [CancellationToken.None])!;
    }

    private sealed class EmptyAmazonRegistry : IAmazonPublicProviderRegistry
    {
        public Task<IReadOnlyList<AmazonPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AmazonPublicProvider>>([]);
        public Task<IReadOnlyList<AmazonPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<AmazonPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<AmazonPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class AuthenticatedQobuzRegistry : IQobuzPublicProviderRegistry
    {
        private static readonly QobuzPublicProvider Provider = new(
            "qobuz", "Qobuz", "download", "https://example.invalid", null, null, null,
            true, "ok", null, null, null, null, null, null, RequiresVerification: true);

        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<QobuzPublicProvider>>([Provider]);
        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<QobuzPublicProvider?>(Provider);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class AuthenticatedQobuzDownloads : IQobuzDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ZarzSessionStatus(true, "authenticated", null, DateTimeOffset.UtcNow));
        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<QobuzQualityResolution?> ResolveQualityAsync(long trackId, string qualityCode, CancellationToken cancellationToken)
            => Task.FromResult<QobuzQualityResolution?>(null);
        public Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class EmptyTidalRegistry : ITidalPublicProviderRegistry
    {
        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TidalPublicProvider>>([]);
        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<TidalPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<TidalPublicProvider?>(null);
        public Task RecordSuccessAsync(string endpoint, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class PermissiveExecutionGate : IDownloadQueueExecutionGate
    {
        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(true, "open", "test harness"));
    }

    private static DownloadOrchestrationService CreateOrchestration(
        IConfiguration configuration,
        DownloadQueueRepository queueRepository,
        DeezSpoTagSettingsService settingsService,
        string contentRoot)
    {
        var cancellationRegistry = new DownloadCancellationRegistry();
        var retryScheduler = new DownloadRetryScheduler(
            queueRepository,
            settingsService,
            new NullActivityLogWriter(),
            new DeezSpoTagListener(),
            NullLogger<DownloadRetryScheduler>.Instance,
            cancellationRegistry);
        var recoveryRuntime = new DownloadQueueRecoveryRuntime(
            retryScheduler,
            new NullActivityLogWriter(),
            new DeezSpoTagListener());
        var recoveryService = new DownloadQueueRecoveryService(
            queueRepository,
            cancellationRegistry,
            recoveryRuntime,
            settingsService,
            NullLogger<DownloadQueueRecoveryService>.Instance);
        var libraryRepository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        var environment = new StubWebHostEnvironment(contentRoot);
        var configStore = new LibraryConfigStore(
            libraryRepository,
            NullLogger<LibraryConfigStore>.Instance,
            environment);
        var services = new ServiceCollection()
            .AddSingleton(cancellationRegistry)
            .AddSingleton<DeezSpoTagApp>(sp => new DeezSpoTagApp(
                NullLogger<DeezSpoTagApp>.Instance,
                new DeezSpoTagApp.Dependencies(
                    settingsService,
                    new DeezSpoTagListener(),
                    retryScheduler,
                    queueRepository,
                    cancellationRegistry,
                    new PermissiveExecutionGate()),
                sp))
            .AddSingleton<INotificationSink>(new NullNotificationSink())
            .AddSingleton(new WatchlistPublicApiReadinessService(
                settingsService,
                new EmptyAmazonRegistry(),
                new AuthenticatedQobuzRegistry(),
                new EmptyTidalRegistry(),
                null!,
                new AuthenticatedQobuzDownloads(),
                null!,
                null,
                NullLogger<WatchlistPublicApiReadinessService>.Instance))
            .AddSingleton(queueRepository)
            .AddSingleton(recoveryService)
            .AddSingleton(libraryRepository)
            .AddSingleton(Uninitialized<AutoTagService>())
            .AddSingleton(Uninitialized<AutoTagDownloadMoveService>())
            .AddSingleton(settingsService)
            .AddSingleton(new AutoTagConfigBuilder())
            .AddSingleton(Uninitialized<AutoTagProfileResolutionService>())
            .AddSingleton(Uninitialized<KnownLibraryFileIngestionService>())
            .AddSingleton(Uninitialized<MediaServerRefreshOutboxService>())
            .AddSingleton(retryScheduler)
            .AddSingleton(new VerificationRetryService(
                queueRepository,
                new PublicApiSessionVerificationStore(settingsService),
                settingsService,
                new NullActivityLogWriter(),
                NullLogger<VerificationRetryService>.Instance))
            .AddSingleton(Uninitialized<TrackAnalysisBackgroundService>())
            .AddSingleton(new VibeAnalysisSettingsStore(
                environment,
                configuration,
                NullLogger<VibeAnalysisSettingsStore>.Instance))
            .AddSingleton(configStore)
            .AddSingleton<IDeezSpoTagListener>(new DeezSpoTagListener())
            .AddSingleton(new BackgroundWorkCoordinator())
            .AddSingleton(new DownloadQueueWakeSignal())
            .AddSingleton<IConfiguration>(configuration)
            .BuildServiceProvider();

        return new DownloadOrchestrationService(
            services,
            environment,
            NullLogger<DownloadOrchestrationService>.Instance);
    }

    private static T Uninitialized<T>()
        where T : class
        => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class StubWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRootPath;
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }
}
