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
        Assert.Equal("queued", persisted.Status);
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

        // The scheduler publishes the generic attempt-boundary event; this checkpoint adds the
        // detailed finalization event. Exactly one of the latter must exist, versioned.
        var notification = Assert.Single(notifications, entry => entry.EventName == "updateQueue"
            && System.Text.Json.JsonSerializer.Serialize(entry.Data).Contains("\"finalizationStage\":\"artwork_prefetch\""));
        Assert.Equal("updateQueue", notification.EventName);
        using var eventData = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(notification.Data));
        Assert.Equal("queued", eventData.RootElement.GetProperty("status").GetString());
        Assert.Equal("artwork_prefetch", eventData.RootElement.GetProperty("finalizationStage").GetString());
        Assert.True(eventData.RootElement.GetProperty("audioAcquired").GetBoolean());
        Assert.Equal(0d, eventData.RootElement.GetProperty("progress").GetDouble());
        Assert.Equal(persisted.ProgressGeneration, eventData.RootElement.GetProperty("progressGeneration").GetInt64());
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
        Assert.Equal("queued", row.Status);
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "cooldown-established"));
        Assert.InRange((await ReadRetrySecondsAsync("cooldown-established")), 55.0, 61.0);
        Assert.NotNull(await _repository.GetEarliestRetryDueUtcAsync(CancellationToken.None));
        // A cooldown-waiting row stays in the QUEUED state, so the queue reports active
        // download work while the cycle is not yet settled.
        Assert.True(await _repository.HasActiveDownloadsAsync(CancellationToken.None));

        // Restart persistence: a fresh repository sees the same durable due date.
        var reopened = new DownloadQueueRepository(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Queue"] = $"Data Source={_queueDb}" }).Build(),
            NullLogger<DownloadQueueRepository>.Instance);
        var restored = (await reopened.GetByUuidAsync("cooldown-established", CancellationToken.None))!;
        Assert.Equal("queued", restored.Status);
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
        Assert.Equal("queued", (await _repository.GetByUuidAsync("actual-429", CancellationToken.None))!.Status);

        await InvokeRateLimitFailureAsync("actual-429", ex);
        // The hard cap stops further scheduling; the row fails terminally (final run over).
        Assert.Equal("failed", (await _repository.GetByUuidAsync("actual-429", CancellationToken.None))!.Status);
        Assert.Equal(1L, await ReadCountAsync("retry_attempt_count", "actual-429"));
    }

    [Fact]
    public async Task CooldownExtendedAfterScheduling_DoesNotExecutePrematurelyAndOtherEnginesProgress()
    {
        await EnqueueAsync("extend-cooldown", status: "failed");
        await EnqueueAsync("other-engine", status: "queued", engine: "deezer");

        // Cooldown grows between deferrals: the due time extends. Each deferral re-enters
        // fresh (pass budget restarts) and the item is not due yet.
        Assert.True(await _scheduler.DeferRetryAsync("extend-cooldown", "first cooldown",
            DateTimeOffset.UtcNow.AddSeconds(20), CancellationToken.None));
        var before = await ReadRetrySecondsAsync("extend-cooldown");
        Assert.True(await _scheduler.DeferRetryAsync("extend-cooldown", "longer cooldown",
            DateTimeOffset.UtcNow.AddSeconds(80), CancellationToken.None));
        var after = await ReadRetrySecondsAsync("extend-cooldown");
        Assert.True(after > before + 40, $"expected extension, before={before}, after={after}");
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "extend-cooldown"));
        Assert.NotNull(await _repository.GetEarliestRetryDueUtcAsync(CancellationToken.None));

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
    public async Task SchedulerRetryTransitions_PublishVersionedZeroProgressEvents()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var events = new List<(string Name, object? Data)>();
        var scheduler = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener((name, data) => events.Add((name, data))),
            NullLogger<DownloadRetryScheduler>.Instance, _registry);

        (string Status, double Progress, long Generation) ReadWaitingEvent(string uuid)
        {
            var match = Assert.Single(events, entry => entry.Name == "updateQueue"
                && System.Text.Json.JsonSerializer.Serialize(entry.Data).Contains($"\"uuid\":\"{uuid}\""));
            using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(match.Data));
            var root = doc.RootElement;
            return (root.GetProperty("status").GetString()!,
                root.GetProperty("progress").GetDouble(),
                root.GetProperty("progressGeneration").GetInt64());
        }

        await EnqueueAsync("evt-schedule", status: "running");
        await _repository.UpdateProgressAsync("evt-schedule", 66, CancellationToken.None);
        Assert.True(await scheduler.ScheduleRetryAsync("evt-schedule", "qobuz", "provider failed", CancellationToken.None));
        var scheduled = ReadWaitingEvent("evt-schedule");
        Assert.Equal("queued", scheduled.Status);
        Assert.Equal(0d, scheduled.Progress);
        Assert.Equal(1L, scheduled.Generation);
        Assert.Equal(1L, (await _repository.GetByUuidAsync("evt-schedule", CancellationToken.None))!.ProgressGeneration);

        await EnqueueAsync("evt-defer", status: "running");
        await _repository.UpdateProgressAsync("evt-defer", 55, CancellationToken.None);
        Assert.True(await scheduler.DeferRetryAsync("evt-defer", "provider cooldown",
            DateTimeOffset.UtcNow.AddMinutes(3), CancellationToken.None));
        var deferred = ReadWaitingEvent("evt-defer");
        Assert.Equal("queued", deferred.Status);
        Assert.Equal(0d, deferred.Progress);
        Assert.Equal(1L, deferred.Generation);

        // Extending the wait republishes a fresh re-entry generation; a rejected deferral publishes nothing.
        events.Clear();
        Assert.True(await scheduler.DeferRetryAsync("evt-defer", "longer cooldown",
            DateTimeOffset.UtcNow.AddMinutes(9), CancellationToken.None));
        Assert.Equal(2L, ReadWaitingEvent("evt-defer").Generation);

        await EnqueueAsync("evt-paused", status: "running");
        Assert.True(await _repository.UpdateStatusAsync("evt-paused", "paused", cancellationToken: CancellationToken.None));
        events.Clear();
        Assert.False(await scheduler.DeferRetryAsync("evt-paused", "late cooldown",
            DateTimeOffset.UtcNow.AddMinutes(3), CancellationToken.None));
        Assert.Empty(events);
    }

    [Fact]
    public async Task DeferRetryAsync_ReentersFreshWhileScheduleRefusalFailsTerminally()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 2; _settings.SaveSettings(settings);
        var events = new List<(string Name, object? Data)>();
        var scheduler = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener((name, data) => events.Add((name, data))),
            NullLogger<DownloadRetryScheduler>.Instance, _registry);

        // An executed row at the cap still re-enters FRESH when a cooldown arrives: deferred
        // retries are first-time queue entries, per the deferred-retries-are-fresh rule.
        await EnqueueAsync("defer-exhausted", status: "running");
        await _repository.SetRetryAttemptCountAsync("defer-exhausted", 2, CancellationToken.None);
        Assert.True(await scheduler.DeferRetryAsync("defer-exhausted", "Deezer public download verification is required.",
            DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None));
        var deferred = (await _repository.GetByUuidAsync("defer-exhausted", CancellationToken.None))!;
        Assert.Equal("queued", deferred.Status);
        Assert.Equal(0, deferred.RetryAttemptCount);
        Assert.NotNull(deferred.RetryNextAtUtc);
        var deferEvent = Assert.Single(events, entry => entry.Name == "updateQueue"
            && System.Text.Json.JsonSerializer.Serialize(entry.Data).Contains("\"defer-exhausted\""));
        using var deferDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(deferEvent.Data));
        Assert.Equal("queued", deferDoc.RootElement.GetProperty("status").GetString());

        // The schedule path terminates at the cap: a real failure with the budget spent is
        // the final run, and the row fails terminally instead of requeueing forever.
        await EnqueueAsync("schedule-exhausted", status: "running");
        await _repository.SetRetryAttemptCountAsync("schedule-exhausted", 2, CancellationToken.None);
        events.Clear();
        Assert.False(await scheduler.ScheduleRetryAsync("schedule-exhausted", "qobuz", "provider failed", CancellationToken.None));
        var scheduleExhausted = (await _repository.GetByUuidAsync("schedule-exhausted", CancellationToken.None))!;
        Assert.Equal("failed", scheduleExhausted.Status);
        Assert.Equal(2, scheduleExhausted.RetryAttemptCount);
        var scheduleFailedEvent = Assert.Single(events, entry => entry.Name == "updateQueue"
            && System.Text.Json.JsonSerializer.Serialize(entry.Data).Contains("\"schedule-exhausted\""));
        using var scheduleFailedDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(scheduleFailedEvent.Data));
        Assert.Equal("failed", scheduleFailedDoc.RootElement.GetProperty("status").GetString());

        // A paused row at/over the cap is not deferral-eligible and must stay paused,
        // never swept into a fresh re-entry or a terminal failure.
        await EnqueueAsync("defer-exhausted-paused", status: "paused");
        await _repository.SetRetryAttemptCountAsync("defer-exhausted-paused", 5, CancellationToken.None);
        events.Clear();
        Assert.False(await scheduler.DeferRetryAsync("defer-exhausted-paused", "late cooldown",
            DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None));
        Assert.Equal("paused", (await _repository.GetByUuidAsync("defer-exhausted-paused", CancellationToken.None))!.Status);
        Assert.Empty(events);
    }

    [Fact]
    public async Task LegacyRetryWaitingRow_MigratesToQueuedWithStatePreserved()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 0; _settings.SaveSettings(settings);
        await EnqueueAsync("legacy-waiting", status: "retry_waiting");
        await using (var db = new SqliteConnection($"Data Source={_queueDb}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_attempt_count = 0, retry_engine = NULL, "
                + "retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", "legacy-waiting");
            await command.ExecuteNonQueryAsync();
        }

        // The compatibility sweep converts rows persisted by the removed retry-waiting
        // lifecycle: they return to the queued state with counter and eligibility preserved,
        // so the upgrade strands nothing and grants no fresh budget.
        Assert.True(await _scheduler.RunRetrySweepAsync());
        var row = (await _repository.GetByUuidAsync("legacy-waiting", CancellationToken.None))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "legacy-waiting"));
        Assert.NotNull(row.RetryNextAtUtc);
        Assert.False(await _scheduler.RunRetrySweepAsync());
    }

    [Fact]
    public async Task DeferredRow_IsDequeuedOnceItsDeadlinePasses()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        await EnqueueAsync("deferred-release", status: "failed");
        Assert.True(await _scheduler.DeferRetryAsync("deferred-release", "cooldown",
            DateTimeOffset.UtcNow.AddSeconds(80), CancellationToken.None));

        // While the cooldown runs, the queued row is not dequeueable and keeps its fresh
        // budget; once the deadline passes the worker dequeues it normally.
        Assert.Null(await _repository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "deferred-release"));
        await using (var db = new SqliteConnection($"Data Source={_queueDb}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", "deferred-release");
            await command.ExecuteNonQueryAsync();
        }

        var due = (await _repository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None))!;
        Assert.Equal("deferred-release", due.QueueUuid);
        Assert.Equal(0L, await ReadCountAsync("retry_attempt_count", "deferred-release"));
    }

    [Fact]
    public async Task ScheduleRetryAsync_RefreshesPlanFromLiveSettings()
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
            ContentType: "stereo", Status: "failed",
            PayloadJson: System.Text.Json.JsonSerializer.Serialize(payload),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));
        await using (var db = new SqliteConnection($"Data Source={_queueDb}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_attempt_count = 0 WHERE queue_uuid = $uuid";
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

        Assert.True(await _scheduler.ScheduleRetryAsync("sweep-refresh", "qobuz", "temporary failure", CancellationToken.None));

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
