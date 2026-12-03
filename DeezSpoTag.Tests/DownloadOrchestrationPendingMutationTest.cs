using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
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

    // ---- Task 5: a future retry is not active acquisition and must not starve enrichment ----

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
            Status: "retry_waiting", PayloadJson: JsonSerializer.Serialize(new { AudioAcquired = false }),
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

    private Task<bool> InvokeRetrySweepAsync(bool hasPendingEnrichment)
    {
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "TryRunRetrySweepAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task<bool>)method.Invoke(_orchestration,
            new object[] { false, hasPendingEnrichment, CancellationToken.None })!;
    }

    [Fact]
    public async Task FutureRetryDoesNotReportWorkOrResetTheIdleCountdown()
    {
        await SeedFutureRetryAsync("future-retry-idle");
        var idle = DateTimeOffset.UtcNow.AddSeconds(-7);
        SetOrchestrationField(_orchestration, "_queueIdleSince", idle);
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: false));

        Assert.Equal(idle, GetOrchestrationField<DateTimeOffset?>(_orchestration, "_queueIdleSince"));
        Assert.Equal("retry_waiting", (await _queueRepository.GetByUuidAsync("future-retry-idle", CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task IdleOrchestratorWithScheduledRetriesKeepsTheRetryWakeCadence()
    {
        await SeedFutureRetryAsync("future-retry-wake");
        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: false));
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "GetNextWakeDelay", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var pendingDelay = (TimeSpan)method.Invoke(_orchestration, null)!;

        Assert.InRange(pendingDelay, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        Assert.Equal("retry_waiting", (await _queueRepository.GetByUuidAsync("future-retry-wake"))!.Status);
        await _queueRepository.ClearRetryScheduleAsync("future-retry-wake", resetAttempts: false);
        await _queueRepository.UpdateStatusAsync("future-retry-wake", "failed", "retry cleared");
        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: false));
        var idleDelay = (TimeSpan)method.Invoke(_orchestration, null)!;
        Assert.InRange(idleDelay, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task PendingEnrichmentAtTheCycleBoundaryDefersTheRetrySweep()
    {
        await SeedFutureRetryAsync("future-retry-enrichment");
        var idle = DateTimeOffset.UtcNow.AddSeconds(-7);
        SetOrchestrationField(_orchestration, "_queueIdleSince", idle);
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: true));

        Assert.Equal(idle, GetOrchestrationField<DateTimeOffset?>(_orchestration, "_queueIdleSince"));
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
        await SeedRowAsync("due-retry", "retry_waiting");
        Assert.True(await _queueRepository.ScheduleRetryAsync("due-retry", "qobuz", "temporary failure", 3));
        await MakeDueAsync("due-retry", DateTimeOffset.UtcNow.AddMinutes(-1));
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        // An unrelated paused row must not make the orchestration report active acquisition work.
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeHasActiveAcquisitionWorkAsync());

        // At the active cycle boundary pending enrichment owns the idle countdown.
        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: true));
        Assert.Equal("retry_waiting", (await _queueRepository.GetByUuidAsync("due-retry"))!.Status);

        // Once enrichment completes, the deferred retry is released exactly once.
        Assert.True(await InvokeRetrySweepAsync(hasPendingEnrichment: false));
        Assert.Equal("queued", (await _queueRepository.GetByUuidAsync("due-retry"))!.Status);
        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: false));

        var paused = (await _queueRepository.GetByUuidAsync("paused-unrelated"))!;
        Assert.Equal("paused", paused.Status);
        Assert.Equal(0, paused.RetryAttemptCount);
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
        Assert.True(await _queueRepository.ScheduleRetryAsync("paused-own", "qobuz", "earlier failure", 3));
        await MakeDueAsync("paused-own", DateTimeOffset.UtcNow.AddMinutes(-1));
        await _queueRepository.UpdateStatusAsync("paused-own", "paused", cancellationToken: CancellationToken.None);

        Assert.DoesNotContain("paused-own", await _queueRepository.GetDueRetryQueueUuidsAsync(CancellationToken.None));
        Assert.False(await InvokeHasActiveDownloadWorkAsync());
        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: false));
        var row = (await _queueRepository.GetByUuidAsync("paused-own"))!;
        Assert.Equal("paused", row.Status);
        Assert.Equal(1, row.RetryAttemptCount);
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
    public async Task CombinedPath_PausedAndCanceledSurviveVerificationRecoveryAndRestart()
    {
        await SeedRowAsync("combined-paused", "paused");
        await SeedRowAsync("combined-canceled", "canceled");
        await SeedRowAsync("combined-waiting", "retry_waiting", VerificationEvidencePayload());
        await SetRetryColumnsAsync("combined-waiting", 3, DateTimeOffset.UtcNow.AddHours(1));
        SetOrchestrationField(_orchestration, "_pipelineRequested", true);

        var pausedBefore = (await _queueRepository.GetByUuidAsync("combined-paused"))!;
        var canceledBefore = (await _queueRepository.GetByUuidAsync("combined-canceled"))!;
        Assert.False(await InvokeHasActiveAcquisitionWorkAsync());
        Assert.False(await InvokeRetrySweepAsync(hasPendingEnrichment: true));

        var (service, store) = CreateVerificationService();
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedVerificationRelease(3)));
        var released = (await _queueRepository.GetByUuidAsync("combined-waiting"))!;
        Assert.Equal("queued", released.Status);
        Assert.Equal(3, released.RetryAttemptCount);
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
        await SeedRowAsync("combined-above-cap", "retry_waiting", VerificationEvidencePayload());
        await SetRetryColumnsAsync("combined-above-cap", 1768, DateTimeOffset.UtcNow.AddMinutes(-1));
        await SeedRowAsync("combined-finalization", "failed", FinalizationOnlyPayload());
        await SetRetryColumnsAsync("combined-finalization", 3, null);

        await InvokeRetrySweepAsync(hasPendingEnrichment: false);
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
            .AddSingleton<INotificationSink>(new NullNotificationSink())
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
