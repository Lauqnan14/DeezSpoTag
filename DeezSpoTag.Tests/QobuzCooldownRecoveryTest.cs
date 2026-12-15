using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Task 5/2: proven cooldown recovery through the REAL Qobuz native HTTP client, the real
/// Qobuz processor failure path, the real retry scheduler and a real SQLite queue. HTTP and
/// time are controlled; no live provider request is made. A unique origin per test isolates
/// the production in-memory per-origin cooldown hint.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class QobuzCooldownRecoveryTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "qobuz-cooldown-" + Path.GetRandomFileName());
    private readonly TestConfigRootScope _configScope;
    private readonly DownloadQueueRepository _repository;
    private readonly DeezSpoTagSettingsService _settings;
    private readonly DownloadCancellationRegistry _registry;
    private readonly DownloadRetryScheduler _scheduler;
    private readonly CooldownHandler _handler;
    private readonly QobuzApiClient _client;
    private readonly QobuzEngineProcessor _processor;
    private readonly string _queueDb;

    public QobuzCooldownRecoveryTest()
    {
        Directory.CreateDirectory(_root);
        _configScope = new TestConfigRootScope(_root);
        _queueDb = Path.Join(_root, "queue.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = $"Data Source={_queueDb}",
            ["DataDirectory"] = _root
        }).Build();
        _repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        _settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        _registry = new DownloadCancellationRegistry();
        _scheduler = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance, _registry);

        _handler = new CooldownHandler();
        var config = Options.Create(new QobuzApiConfig
        {
            AppId = "test",
            SearchAppSecret = "test-secret",
            DefaultStore = "us-en",
            BaseUrl = $"https://qobuz-cooldown-{Guid.NewGuid():N}.test"
        });
        _client = new QobuzApiClient(new HttpClient(_handler), new MemoryCache(new MemoryCacheOptions()), config);

        // The processor is built from the real type with its real collaborator instances; only
        // the collaborator fields this failure path touches are populated (the rest are unused).
        _processor = (QobuzEngineProcessor)RuntimeHelpers.GetUninitializedObject(typeof(QobuzEngineProcessor));
        SetField("_queueRepository", _repository);
        SetField("_retryScheduler", _scheduler);
        SetField("_activityLog", new NullActivityLogWriter());
        SetField("_logger", NullLogger<QobuzEngineProcessor>.Instance);
        SetField("_serviceProvider", new ServiceCollection().BuildServiceProvider());
    }

    private void SetField(string name, object? value)
        => typeof(QobuzEngineProcessor).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_processor, value);

    private async Task InvokeRateLimitFailureAsync(string uuid, Exception ex)
    {
        var payload = new QobuzQueueItem { Id = uuid, Engine = "qobuz", Quality = "7" };
        var method = typeof(QobuzEngineProcessor).GetMethod(
            "MarkRateLimitFailureAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(_processor, new object?[] { uuid, payload, ex })!;
    }

    private static QobuzQueueItem Item(string uuid, string engine = "qobuz") => new()
    {
        Id = uuid, Engine = engine, SourceService = engine, Title = "Track " + uuid, Artist = "Artist " + uuid, Isrc = string.Empty, Quality = "7"
    };

    private async Task EnqueueAsync(string uuid, string status = "queued", string engine = "qobuz")
        => await _repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: engine, ArtistName: "Artist " + uuid, TrackTitle: "Track " + uuid,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null,
            DurationMs: null, DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            ContentType: "stereo", Status: status,
            PayloadJson: System.Text.Json.JsonSerializer.Serialize(Item(uuid, engine)),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));

    private static HttpResponseMessage TooManyRequests(int retryAfterSeconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(string.Empty)
        };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return response;
    }

    [Fact]
    public async Task FinalizationFailure_PersistsTypedCheckpointAndSchedulesTheSameRetry()
    {
        var settings = _settings.LoadSettings();
        settings.MaxRetries = 1;
        _settings.SaveSettings(settings);
        await EnqueueAsync("finalization-checkpoint", status: "failed");

        const string retainedPath = "/library/staging/retained.flac";
        var payload = new QobuzQueueItem
        {
            Id = "finalization-checkpoint",
            Engine = "qobuz",
            Quality = "27",
            AudioAcquired = true,
            AcquiredAudioPath = retainedPath,
            AcquiredEngine = "qobuz",
            AcquiredDeliveredQuality = "27",
            FinalizationStage = "pending",
            FallbackPlan =
            [
                new DeezSpoTag.Services.Download.Fallback.FallbackPlanStep(
                    "step-0", "qobuz", "27", [], "direct_url")
            ],
            FallbackHistory =
            [
                new DeezSpoTag.Services.Download.Fallback.FallbackAttempt(
                    "step-0", "failed", "provider_timeout", "earlier attempt")
            ]
        };
        await _repository.UpdatePayloadAsync(
            "finalization-checkpoint", System.Text.Json.JsonSerializer.Serialize(payload), CancellationToken.None);

        var notifications = new List<(string EventName, object? Data)>();
        var listener = new DeezSpoTagListener((eventName, data) => notifications.Add((eventName, data)));
        var scheduler = new DownloadRetryScheduler(
            _repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, _registry);
        var assembly = typeof(EngineAudioPostDownloadHelper).Assembly;
        var checkpointType = assembly.GetType("DeezSpoTag.Services.Download.Shared.DownloadLifecycleCheckpoint")
            ?? throw new InvalidOperationException("Download lifecycle checkpoint was not found.");
        var contextType = checkpointType.GetNestedType(
            "DownloadFinalizationFailureContext", BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Finalization failure context was not found.");
        var failureType = assembly.GetType("DeezSpoTag.Services.Download.Shared.DownloadFinalizationException")
            ?? throw new InvalidOperationException("Finalization failure type was not found.");
        var failure = Activator.CreateInstance(
            failureType,
            "artwork_prefetch",
            "Audio downloaded; waiting to retry required album artwork.",
            new InvalidOperationException("artwork prefetch failed", new IOException("cover stream closed")))
            ?? throw new InvalidOperationException("Finalization failure could not be created.");
        var context = Activator.CreateInstance(
            contextType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [_repository, scheduler, listener, "finalization-checkpoint", "qobuz", payload, failure],
            culture: null)
            ?? throw new InvalidOperationException("Finalization failure context could not be created.");
        var persist = checkpointType.GetMethod("PersistFinalizationFailureAsync", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Finalization failure persistence was not found.");

        await (Task)(persist.Invoke(null, [context, CancellationToken.None])
            ?? throw new InvalidOperationException("Finalization failure persistence did not return a task."));

        var persisted = await _repository.GetByUuidAsync("finalization-checkpoint", CancellationToken.None)
            ?? throw new InvalidOperationException("Finalization retry row was not persisted.");
        Assert.Equal("retry_waiting", persisted.Status);
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "finalization-checkpoint"));
        var persistedPayload = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(
            persisted.PayloadJson ?? throw new InvalidOperationException("Finalization retry payload was not persisted."))
            ?? throw new InvalidOperationException("Finalization retry payload could not be deserialized.");
        Assert.True(persistedPayload.AudioAcquired);
        Assert.Equal(retainedPath, persistedPayload.AcquiredAudioPath);
        Assert.Equal("artwork_prefetch", persistedPayload.FinalizationStage);
        Assert.Equal("cover stream closed", persistedPayload.FinalizationError);
        Assert.Equal("cover stream closed", persistedPayload.FinalizationInnerError);
        Assert.Equal("artwork prefetch failed", persistedPayload.PrefetchedArtworkError);
        Assert.NotNull(persistedPayload.FinalizationRetryAtUtc);
        var attempt = Assert.Single(persistedPayload.FallbackHistory);
        Assert.Equal("step-0", attempt.StepId);
        Assert.Equal("provider_timeout", attempt.ErrorClass);

        var notification = Assert.Single(notifications);
        Assert.Equal("updateQueue", notification.EventName);
        using var eventData = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(notification.Data));
        Assert.Equal("retry_waiting", eventData.RootElement.GetProperty("status").GetString());
        Assert.Equal("artwork_prefetch", eventData.RootElement.GetProperty("finalizationStage").GetString());
        Assert.True(eventData.RootElement.GetProperty("audioAcquired").GetBoolean());
    }

    [Fact]
    public async Task EstablishedCooldownBeforeDispatch_SendsNoHttpRequestAndConsumesNoAttempt()
    {
        await EnqueueAsync("cooldown-established", status: "failed");
        // A real 429 with Retry-After establishes the production origin cooldown hint.
        _handler.Enqueue(() => TooManyRequests(60));
        var first = await Assert.ThrowsAsync<HttpRequestException>(
            () => _client.SearchTracksAsync("anything", 10, 0, CancellationToken.None));
        Assert.Equal(1, _handler.RequestCount);

        // A second dispatch during that cooldown is refused by the client before SendAsync.
        var deferred = await Assert.ThrowsAsync<HttpRequestException>(
            () => _client.SearchTracksAsync("anything", 10, 0, CancellationToken.None));
        Assert.Equal(1, _handler.RequestCount); // no new HTTP request
        Assert.True(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetDeferredUntilUtc(deferred) > DateTimeOffset.UtcNow);
        Assert.Null(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetDeferredUntilUtc(first));

        await InvokeRateLimitFailureAsync("cooldown-established", deferred);

        var row = (await _repository.GetByUuidAsync("cooldown-established", CancellationToken.None))!;
        Assert.Equal("retry_waiting", row.Status);
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "cooldown-established"));
        Assert.InRange((await ReadRetrySecondsAsync("cooldown-established")), 55.0, 61.0);
        Assert.Empty(await _repository.GetDueRetryQueueUuidsAsync(CancellationToken.None));
        Assert.False(await _repository.HasActiveDownloadsAsync(CancellationToken.None));

        // Restart persistence: a fresh repository sees the same durable due date.
        var reopened = new DownloadQueueRepository(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Queue"] = $"Data Source={_queueDb}" }).Build(),
            NullLogger<DownloadQueueRepository>.Instance);
        var restored = (await reopened.GetByUuidAsync("cooldown-established", CancellationToken.None))!;
        Assert.Equal("retry_waiting", restored.Status);
        Assert.InRange((await ReadRetrySecondsAsync("cooldown-established")), 55.0, 61.0);
    }

    [Fact]
    public async Task ActualHttp429_StillConsumesAnAttemptAndObeysTheHardCap()
    {
        await EnqueueAsync("actual-429", status: "failed");
        var settings = _settings.LoadSettings();
        settings.MaxRetries = 1;
        _settings.SaveSettings(settings);

        // A real 429 response with Retry-After is an attempted failure: it consumes an attempt.
        _handler.Enqueue(() => TooManyRequests(2));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => _client.SearchTracksAsync("anything", 10, 0, CancellationToken.None));
        Assert.Null(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetDeferredUntilUtc(ex));
        Assert.NotNull(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetRetryAfterUtc(ex));

        await InvokeRateLimitFailureAsync("actual-429", ex);
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "actual-429"));
        Assert.Equal("retry_waiting", (await _repository.GetByUuidAsync("actual-429", CancellationToken.None))!.Status);

        await InvokeRateLimitFailureAsync("actual-429", ex);
        // The hard cap stops further scheduling; the row is no longer retry_waiting.
        Assert.NotEqual("retry_waiting", (await _repository.GetByUuidAsync("actual-429", CancellationToken.None))!.Status);
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "actual-429"));
    }

    [Fact]
    public async Task CooldownExtendedAfterScheduling_DoesNotExecutePrematurelyAndOtherEnginesProgress()
    {
        await EnqueueAsync("extend-cooldown", status: "failed");
        await EnqueueAsync("other-engine", status: "queued", engine: "deezer");

        Assert.True(await _repository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("extend-cooldown", "qobuz", "real failure", 3,
                MinimumDelay: TimeSpan.FromSeconds(20)), CancellationToken.None));
        var before = await ReadRetrySecondsAsync("extend-cooldown");

        // Cooldown grows between scheduling and execution: the due time extends, the attempt
        // budget is untouched, and the item is not due yet.
        Assert.True(await _scheduler.DeferRetryAsync("extend-cooldown", "longer cooldown",
            DateTimeOffset.UtcNow.AddSeconds(80), CancellationToken.None));
        var after = await ReadRetrySecondsAsync("extend-cooldown");
        Assert.True(after > before + 40, $"expected extension, before={before}, after={after}");
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "extend-cooldown"));
        Assert.Empty(await _repository.GetDueRetryQueueUuidsAsync(CancellationToken.None));

        // A cooldown on qobuz does not block another eligible saved engine from progressing.
        var next = await _repository.DequeueNextAsync("deezer", newestFirst: false, CancellationToken.None);
        Assert.NotNull(next);
        Assert.Equal("other-engine", next!.QueueUuid);
    }

    [Fact]
    public async Task PausedAndCancelledRowsSurviveLateDeferralThroughTheScheduler()
    {
        await EnqueueAsync("late-pause", status: "running");
        await EnqueueAsync("late-cancel", status: "running");
        Assert.True(await _repository.UpdateStatusAsync("late-pause", "paused", cancellationToken: CancellationToken.None));
        Assert.True(await _repository.UpdateStatusAsync("late-cancel", "canceled", cancellationToken: CancellationToken.None));

        Assert.False(await _scheduler.DeferRetryAsync("late-pause", "late cooldown",
            DateTimeOffset.UtcNow.AddSeconds(60), CancellationToken.None));
        Assert.False(await _scheduler.DeferRetryAsync("late-cancel", "late cooldown",
            DateTimeOffset.UtcNow.AddSeconds(60), CancellationToken.None));

        Assert.Equal("paused", (await _repository.GetByUuidAsync("late-pause", CancellationToken.None))!.Status);
        Assert.Equal("canceled", (await _repository.GetByUuidAsync("late-cancel", CancellationToken.None))!.Status);
        Assert.False(await _repository.HasScheduledRetriesAsync(CancellationToken.None));
        Assert.Null(await _repository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
    }

    [Fact]
    public async Task DueCountZeroCooldownHold_AtZeroCapResumesOnceWithoutConsumingAnAttempt()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 0; _settings.SaveSettings(settings);
        await EnqueueAsync("zero-cap-cooldown", status: "retry_waiting");
        await using (var db = new SqliteConnection($"Data Source={_queueDb}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_attempt_count = 0, retry_engine = NULL, "
                + "retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", "zero-cap-cooldown");
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(await _scheduler.RunRetrySweepAsync());
        var row = (await _repository.GetByUuidAsync("zero-cap-cooldown", CancellationToken.None))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "zero-cap-cooldown"));
        Assert.Null(row.RetryNextAtUtc);
        Assert.Empty(await _repository.GetDueRetryQueueUuidsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ExtendingReservedRetry_AdmitsOnceWithoutIncrementingOrRescheduling()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        await EnqueueAsync("extend-admission", status: "retry_waiting");
        Assert.True(await _repository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("extend-admission", "qobuz", "real failure", 3,
                MinimumDelay: TimeSpan.FromSeconds(20)), CancellationToken.None));
        Assert.True(await _scheduler.DeferRetryAsync("extend-admission", "longer cooldown",
            DateTimeOffset.UtcNow.AddSeconds(80), CancellationToken.None));
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "extend-admission"));
        await using (var db = new SqliteConnection($"Data Source={_queueDb}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", "extend-admission");
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(await _scheduler.RunRetrySweepAsync());
        var row = (await _repository.GetByUuidAsync("extend-admission", CancellationToken.None))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "extend-admission"));
        Assert.Null(row.RetryNextAtUtc);
        Assert.Empty(await _repository.GetDueRetryQueueUuidsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DueRetrySweep_RefreshesPlanFromLiveSettings()
    {
        var settings = _settings.LoadSettings();
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = Item("sweep-refresh");
        payload.Quality = "7";
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "direct_url"),
            new("step-1", "amazon", "HD_FLAC", [], "direct_url")
        ];
        var oldOrder = DownloadEngineOrderSettings.CreateDefault();
        oldOrder.Enabled = true;
        foreach (var engine in oldOrder.Engines)
        {
            if (engine.Engine == "deezer") engine.Enabled = false;
        }

        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(
            new DeezSpoTagSettings
            {
                Service = "custom",
                FallbackBitrate = true,
                DownloadEngineOrder = oldOrder
            });
        await _repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: "sweep-refresh", Engine: "qobuz", ArtistName: "Artist", TrackTitle: "Track",
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null,
            DurationMs: null, DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            ContentType: "stereo", Status: "retry_waiting",
            PayloadJson: System.Text.Json.JsonSerializer.Serialize(payload),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));
        await using (var db = new SqliteConnection($"Data Source={_queueDb}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_attempt_count = 1, retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", "sweep-refresh");
            await command.ExecuteNonQueryAsync();
        }

        var live = _settings.LoadSettings();
        var liveOrder = DownloadEngineOrderSettings.CreateDefault();
        liveOrder.Enabled = true;
        foreach (var engine in liveOrder.Engines)
        {
            if (engine.Engine != "deezer") continue;
            engine.Enabled = true;
            foreach (var quality in engine.Qualities)
            {
                quality.Enabled = quality.Quality == "9";
            }
        }

        live.Service = "custom";
        live.FallbackBitrate = true;
        live.DownloadEngineOrder = liveOrder;
        _settings.SaveSettings(live);

        Assert.True(await _scheduler.RunRetrySweepAsync());

        var row = (await _repository.GetByUuidAsync("sweep-refresh", CancellationToken.None))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal("qobuz", row.Engine);
        var retriedPayload = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(row.PayloadJson!);
        Assert.NotNull(retriedPayload);
        Assert.Contains(retriedPayload!.FallbackPlan, step =>
            step.Engine == "deezer" && step.Quality == "9");
        Assert.Equal(1, retriedPayload.RetryGeneration);
        Assert.Equal(0, retriedPayload.AutoIndex);
    }

    private async Task<double> ReadRetrySecondsAsync(string uuid)
    {
        await using var db = new SqliteConnection($"Data Source={_queueDb}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT (julianday(retry_next_at) - julianday('now')) * 86400.0 FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", uuid);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? -1 : Convert.ToDouble(value);
    }

    private async Task<long> ReadCountAsync(string column, string uuid)
    {
        await using var db = new SqliteConnection($"Data Source={_queueDb}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = $"SELECT {column} FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", uuid);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    void IDisposable.Dispose()
    {
        _configScope.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class CooldownHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public int RequestCount;

        public void Enqueue(Func<HttpResponseMessage> response) => _responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RequestCount);
            if (_responses.Count == 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
            }
            return Task.FromResult(_responses.Dequeue()());
        }
    }
}
