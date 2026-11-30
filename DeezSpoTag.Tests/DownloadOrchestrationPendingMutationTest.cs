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

    public DownloadOrchestrationPendingMutationTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-pending-mutation-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _configScope = new TestConfigRootScope(_tempRoot);
        var queueDbPath = Path.Join(_tempRoot, "queue.db");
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
        var normalize = typeof(DownloadRetryScheduler).GetMethod(
            "NormalizePersistedPlanAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("NormalizePersistedPlanAsync was not found.");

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

        await (Task)normalize.Invoke(scheduler, [payload.Id, CancellationToken.None])!;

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
        await (Task)normalize.Invoke(scheduler, [payload.Id, CancellationToken.None])!;
        var afterSecond = JsonSerializer.Deserialize<DeezerQueueItem>(
            (await _queueRepository.GetByUuidAsync(payload.Id, CancellationToken.None))!.PayloadJson!)!;
        Assert.Equal(2, afterSecond.RetryGeneration);
        Assert.Equal(2, afterSecond.FallbackHistory.Count);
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
