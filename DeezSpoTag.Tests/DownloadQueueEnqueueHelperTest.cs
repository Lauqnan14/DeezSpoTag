using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using DeezSpoTag.Services.Download.Deezer;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Core.Models.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class DownloadQueueEnqueueHelperTest
{
    [Fact]
    public async Task DisabledLastSecondaryAtmosEngine_ManualRetryPersistsEmptyPlanWithoutRequeue()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreateDisabledSecondaryAtmosPayload(context, "disabled-secondary-manual");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        Assert.False(await app.RetryDownloadAsync(payload.Id));
        var row = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("failed", row.Status);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(row.PayloadJson!)!.AsObject();
        Assert.Empty(DownloadExecutionPlan.Read(saved));
        Assert.Equal(2, QueueSourceSettingsSnapshot.ReadRetryGeneration(saved));
        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(saved)!;
        Assert.False(snapshot.DownloadEngineOrder!.Engines.Single(engine => engine.Engine == "tidal").Enabled);
    }

    [Fact]
    public async Task DisabledLastSecondaryAtmosEngine_ScheduledRetryPersistsEmptyPlanWithoutRequeue()
    {
        await using var context = await CreateContextAsync();
        var payload = CreateDisabledSecondaryAtmosPayload(context, "disabled-secondary-scheduled");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "running"), CancellationToken.None);
        var scheduler = new DownloadRetryScheduler(context.QueueRepository, context.SettingsService,
            new NullActivityLogWriter(), new DeezSpoTagListener(null),
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());

        Assert.False(await scheduler.ScheduleRetryAsync(payload.Id, "tidal", "temporary failure"));
        var row = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.NotEqual("queued", row.Status);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(row.PayloadJson!)!.AsObject();
        Assert.Empty(DownloadExecutionPlan.Read(saved));
        Assert.Equal(2, QueueSourceSettingsSnapshot.ReadRetryGeneration(saved));
        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(saved)!;
        Assert.False(snapshot.DownloadEngineOrder!.Engines.Single(engine => engine.Engine == "tidal").Enabled);
    }

    [Fact]
    public async Task DisabledLastSecondaryAtmosEngine_DeferredRetryTerminatesExecutingRowWithoutSchedule()
    {
        await using var context = await CreateContextAsync();
        var payload = CreateDisabledSecondaryAtmosPayload(context, "disabled-secondary-deferred");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "downloading"), CancellationToken.None);
        var scheduler = new DownloadRetryScheduler(context.QueueRepository, context.SettingsService,
            new NullActivityLogWriter(), new DeezSpoTagListener(null),
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());

        Assert.False(await scheduler.DeferRetryAsync(payload.Id, "temporary", DateTimeOffset.UtcNow.AddMinutes(5)));
        var row = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("failed", row.Status);
        Assert.Null(row.RetryNextAtUtc);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(row.PayloadJson!)!.AsObject();
        Assert.Empty(DownloadExecutionPlan.Read(saved));
        Assert.Equal(2, QueueSourceSettingsSnapshot.ReadRetryGeneration(saved));
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("canceled")]
    public async Task BlockedRetry_RejectsPausedOrCanceledRowsWithoutChangingTheirPayload(string status)
    {
        await using var context = await CreateContextAsync();
        var payload = CreateDisabledSecondaryAtmosPayload(context, "disabled-secondary-" + status);
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, status), CancellationToken.None);
        var (app, _) = CreateApp(context);
        var before = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        var prepared = System.Text.Json.Nodes.JsonNode.Parse(before.PayloadJson!)!.AsObject();
        DownloadExecutionPlan.RefreshPersistedRetryPlan(prepared, context.SettingsService.LoadSettings(),
            preserveAcquiredAudio: false, out _);

        Assert.False(await context.QueueRepository.TryUpdateBlockedRetryPayloadAsync(
            before, prepared.ToJsonString()));
        Assert.False(await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring));
        var after = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal(status, after.Status);
        Assert.Equal(before.PayloadJson, after.PayloadJson);
    }

    [Fact]
    public async Task BlockedRetry_RejectsStalePayloadAndStatusCompareAndSwap()
    {
        await using var context = await CreateContextAsync();
        var payload = CreateDisabledSecondaryAtmosPayload(context, "disabled-secondary-race");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "running"), CancellationToken.None);
        var before = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        var prepared = System.Text.Json.Nodes.JsonNode.Parse(before.PayloadJson!)!.AsObject();
        DownloadExecutionPlan.RefreshPersistedRetryPlan(prepared, context.SettingsService.LoadSettings(),
            preserveAcquiredAudio: false, out _);
        await context.QueueRepository.UpdateStatusAsync(payload.Id, "paused");
        Assert.False(await context.QueueRepository.TryUpdateBlockedRetryPayloadAsync(
            before, prepared.ToJsonString()));
        await context.QueueRepository.UpdateStatusAsync(payload.Id, "running");
        await context.QueueRepository.UpdatePayloadAsync(payload.Id, "{\"newer\":true}");
        var winner = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.False(await context.QueueRepository.TryUpdateBlockedRetryPayloadAsync(
            before, prepared.ToJsonString()));
        var after = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal(winner.PayloadJson, after.PayloadJson);
        Assert.Contains("\"newer\":true", after.PayloadJson, StringComparison.Ordinal);
    }

    private static QobuzQueueItem CreateDisabledSecondaryAtmosPayload(TestContext context, string uuid)
    {
        var old = context.SettingsService.LoadSettings();
        old.MultiQuality = new MultiQualityDownloadSettings
        {
            Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal"
        };
        old.DownloadEngineOrder.Enabled = true;
        foreach (var engine in old.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engine.Engine == "tidal";
            foreach (var quality in engine.Qualities)
                quality.Enabled = quality.Quality != "DOLBY_ATMOS";
        }
        var payload = CreatePayload(uuid);
        payload.Engine = "tidal";
        payload.ContentType = "atmos";
        payload.Quality = "DOLBY_ATMOS";
        payload.QualityBucket = "atmos";
        payload.MultiQualityAtmosSecondary = true;
        payload.FallbackPlan = [new("step-0", "tidal", "DOLBY_ATMOS", [], "mapped_url")];
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(old);
        payload.RetryGeneration = 1;
        old.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "tidal").Enabled = false;
        context.SettingsService.SaveSettings(old);
        return payload;
    }
    [Fact]
    public async Task EnqueueWithDedupAsync_ReturnsQueueDuplicate_WhenMatchingItemIsQueued()
    {
        await using var context = await CreateContextAsync();
        var payload = CreatePayload("queued-1");

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            payload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(outcome.AlreadyQueued);
        Assert.Equal("queue_duplicate", outcome.ReasonCode);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_DoesNotAutoRequeueCancelledDuplicate()
    {
        await using var context = await CreateContextAsync();
        var payload = CreatePayload("cancelled-dup-1");

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            payload.Id,
            "canceled",
            cancellationToken: CancellationToken.None);

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            payload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(outcome.AlreadyQueued);
        Assert.Equal("queue_duplicate", outcome.ReasonCode);

        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("canceled", persisted!.Status, ignoreCase: true);
    }

    [Fact]
    public async Task RetryDownloadAsync_MonitoringOrigin_CannotRequeueCancelledRow()
    {
        await using var context = await CreateContextAsync();
        var (app, registry) = CreateApp(context);
        var payload = CreatePayload("monitoring-cancelled-retry");
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);
        await app.CancelDownloadAsync(payload.Id);
        Assert.True(registry.WasUserCanceled(payload.Id));

        // Monitoring is an automatic origin: it must lose to the durable cancellation
        // and must not rewrite the cancelled row's payload, engine or cancel mark.
        var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring);

        Assert.False(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("canceled", persisted!.Status, ignoreCase: true);
        var restoredPayload = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(persisted.PayloadJson!);
        Assert.NotNull(restoredPayload);
        Assert.Equal(1, restoredPayload!.AutoIndex);
        Assert.Single(restoredPayload.FallbackHistory);
        Assert.Equal("qobuz", persisted.Engine, ignoreCase: true);
        Assert.True(registry.WasUserCanceled(payload.Id));
    }

    [Fact]
    public async Task RetryDownloadAsync_ClearsStaleResolutionFieldsFromThePreviousFailure()
    {
        // A direct retry must not carry the previous failure's resolution record: the stale
        // ResolutionError would be preferred over a fresh failure's message when the next
        // attempt fails (EngineAudioPostDownloadHelper prefers payload.ResolutionError), and
        // a stale ResolutionStatus makes the row look still-failed while it is queued again.
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreatePayload("stale-resolution-retry");
        payload.AutoIndex = 1;
        payload.ResolutionStatus = "failed";
        payload.ResolutionError = "qobuz catalog lookup failed: 403 (Forbidden)";
        payload.ResolvedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4);
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring);

        Assert.True(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        var retriedPayload = JsonSerializer.Deserialize<QobuzQueueItem>(persisted!.PayloadJson!);
        Assert.NotNull(retriedPayload);
        Assert.True(string.IsNullOrWhiteSpace(retriedPayload!.ResolutionError), $"ResolutionError survived the retry: {retriedPayload.ResolutionError}");
        Assert.True(string.IsNullOrWhiteSpace(retriedPayload.ResolutionStatus), $"ResolutionStatus survived the retry: {retriedPayload.ResolutionStatus}");
        Assert.Null(retriedPayload.ResolvedAtUtc);
    }

    [Fact]
    public async Task RetryDownloadAsync_WakesTheProcessorOnlyAfterThePreparedStateIsPersisted()
    {
        // The requeue flips the row to queued and pulses the queue wake signal. A processor
        // waking on that signal must never observe the pre-retry payload (stale engine,
        // stale AutoIndex, stale fallback history) or the pre-retry artifacts.
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreatePayload("wake-race-retry");
        payload.AutoIndex = 2;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "direct_url"),
            new("step-1", "amazon", "HD_FLAC", [], "mapped_url"),
            new("step-2", "deezer", "9", [], "direct_url")
        ];
        payload.FallbackHistory = [new("step-2", "skipped", "provider_timeout", "deezer timed out")];
        payload.ResolutionError = "deezer mapping timed out";
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);
        await context.QueueRepository.UpdateEngineAsync(payload.Id, "deezer", CancellationToken.None);

        var observedStale = new List<string>();
        void OnQueueStateChanged(DownloadQueueRepository.QueueStateChangedEvent change)
        {
            if (!string.Equals(change.QueueUuid, payload.Id, StringComparison.Ordinal))
            {
                return;
            }

            // Read the row through a synchronous connection: blocking on an async call inside
            // this event handler is banned by the source guardrails.
            string? status = null;
            string? payloadJson = null;
            string? engine = null;
            using var db = new SqliteConnection($"Data Source={Path.Join(context.TempRoot, "queue.db")}");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT status, payload, engine FROM download_task WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", payload.Id);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                status = reader.GetString(0);
                payloadJson = reader.IsDBNull(1) ? null : reader.GetString(1);
                engine = reader.IsDBNull(2) ? null : reader.GetString(2);
            }

            if (payloadJson is null || !string.Equals(status, "queued", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var wakePayload = JsonSerializer.Deserialize<QobuzQueueItem>(payloadJson)!;
            if (wakePayload.AutoIndex != 0
                || wakePayload.FallbackHistory.Count != 0
                || !string.IsNullOrWhiteSpace(wakePayload.ResolutionError))
            {
                observedStale.Add($"payload (autoIndex={wakePayload.AutoIndex}, history={wakePayload.FallbackHistory.Count}, resolutionError={wakePayload.ResolutionError})");
            }

            if (!string.Equals(engine, "qobuz", StringComparison.OrdinalIgnoreCase))
            {
                observedStale.Add($"engine ({engine})");
            }
        }

        DownloadQueueRepository.QueueStateChanged += OnQueueStateChanged;
        try
        {
            var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring);
            Assert.True(accepted);
        }
        finally
        {
            DownloadQueueRepository.QueueStateChanged -= OnQueueStateChanged;
        }

        Assert.True(observedStale.Count == 0, $"The processor was woken with stale state: {string.Join("; ", observedStale)}");
    }

    [Fact]
    public async Task RetryDownloadAsync_ClearsTheStaleRetryScheduleBeforeWakingTheProcessor()
    {
        // The stale-schedule cleanup must land BEFORE the queued notification: a processor
        // woken by the signal may fail and schedule a fresh retry before the retry method
        // finishes, and a cleanup that runs afterwards would erase that fresh schedule and
        // strand the row in retry_waiting without a due time.
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreatePayload("wake-retry-clear");
        payload.AutoIndex = 0;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);
        // An earlier failure left a stale retry schedule pending on the row.
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(payload.Id, "qobuz", "earlier failure", 3));

        void OnQueueStateChanged(DownloadQueueRepository.QueueStateChangedEvent change)
        {
            if (!string.Equals(change.QueueUuid, payload.Id, StringComparison.Ordinal)
                || !string.Equals(change.Status, "queued", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Simulate a processor that wakes on the signal, runs, fails and schedules a new
            // retry before the retry method continues past the requeue. Mirroring the
            // scheduler's UPDATE through a synchronous connection keeps the event handler
            // free of blocking waits (banned by the source guardrails).
            using var db = new SqliteConnection($"Data Source={Path.Join(context.TempRoot, "queue.db")}");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE download_task
                SET status = 'retry_waiting',
                    progress = 0,
                    downloaded = 0,
                    failed = 0,
                    retry_next_at = $retryNextAt,
                    retry_reason = $reason,
                    retry_engine = $engine,
                    error = $reason,
                    updated_at = CURRENT_TIMESTAMP
                WHERE queue_uuid = $uuid;
                """;
            command.Parameters.AddWithValue("$retryNextAt", DateTime.UtcNow.AddMinutes(30).ToString("O"));
            command.Parameters.AddWithValue("$reason", "fresh failure after the wake");
            command.Parameters.AddWithValue("$engine", "qobuz");
            command.Parameters.AddWithValue("$uuid", payload.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        DownloadQueueRepository.QueueStateChanged += OnQueueStateChanged;
        try
        {
            var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring);
            Assert.True(accepted);
        }
        finally
        {
            DownloadQueueRepository.QueueStateChanged -= OnQueueStateChanged;
        }

        var row = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(row);
        await using (var db = new SqliteConnection($"Data Source={Path.Join(context.TempRoot, "queue.db")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT retry_next_at, status FROM download_task WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", payload.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.False(reader.IsDBNull(0),
                "The fresh retry schedule scheduled after the wake must survive the retry's own cleanup.");
            Assert.Equal("retry_waiting", reader.GetString(1), ignoreCase: true);
        }
    }

    [Fact]
    public async Task RetryDownloadAsync_VerificationRecoveryWithoutEpochIsRejectedWithoutMutation()
    {
        await using var context = await CreateContextAsync();
        var settings = context.SettingsService.LoadSettings();
        settings.MaxRetries = 3;
        context.SettingsService.SaveSettings(settings);
        var (app, _) = CreateApp(context);
        var payload = CreatePayload("verification-budget");
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(payload, "failed"), CancellationToken.None);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            // Each pass executes and fails again before the next requeue, exactly the real lifecycle.
            Assert.True(await context.QueueRepository.UpdateStatusAsync(payload.Id, "failed", $"failure {attempt}"));
            Assert.True(await context.QueueRepository.ScheduleRetryAsync(payload.Id, "qobuz", $"failure {attempt}", 3));
        }
        await context.QueueRepository.UpdateStatusAsync(payload.Id, "failed", "retry cap exhausted");
        var before = (await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None))!;
        Assert.Equal(3, before.RetryAttemptCount);

        // Without a verified epoch there is no verification authority: the call must be rejected
        // and must not lower the durable counter, clear the schedule or touch the saved payload.
        Assert.False(await app.RetryDownloadAsync(payload.Id, verificationRecovery: true));

        var after = (await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None))!;
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.RetryAttemptCount, after.RetryAttemptCount);
        Assert.Equal(before.PayloadJson, after.PayloadJson);
        Assert.Equal(before.Engine, after.Engine);
        Assert.Equal(before.Error, after.Error);
        Assert.Equal(before.RetryNextAtUtc, after.RetryNextAtUtc);
        Assert.Equal(before.RetryReason, after.RetryReason);
        Assert.Null(await ReadVerificationEpochAsync(context, payload.Id));
    }

    [Fact]
    public async Task RetryDownloadAsync_MonitoringOrigin_RequeuesFailedItem()
    {
        await using var context = await CreateContextAsync();
        var (app, registry) = CreateApp(context);
        var payload = CreatePayload("monitoring-failed-retry");
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring);

        Assert.True(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("queued", persisted!.Status, ignoreCase: true);
        Assert.Equal("qobuz", persisted.Engine, ignoreCase: true);
        Assert.False(registry.WasUserCanceled(payload.Id));
    }

    [Fact]
    public async Task RetryDownloadAsync_ManualRequeueOfCancelledItem_ClearsCancellation()
    {
        await using var context = await CreateContextAsync();
        var (app, registry) = CreateApp(context);
        var payload = CreatePayload("manual-cancelled-retry");
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);
        await app.CancelDownloadAsync(payload.Id);
        Assert.True(registry.WasUserCanceled(payload.Id));

        // Manual retry is the only origin allowed to leave the cancelled state.
        var accepted = await app.RetryDownloadAsync(payload.Id);

        Assert.True(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("queued", persisted!.Status, ignoreCase: true);
        Assert.False(registry.WasUserCanceled(payload.Id));
    }

    [Fact]
    public async Task RetryDownloadAsync_FailedItem_RefreshesPlanFromLiveSettings()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreatePayload("failed-refresh");
        payload.Quality = "7";
        payload.AutoIndex = 1;
        payload.RetryGeneration = 2;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "direct_url"),
            new("step-1", "amazon", "HD_FLAC", [], "direct_url")
        ];
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(
            CreateCustomDeezerSettings(deezerEnabled: false));
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        SaveCustomDeezerFlacSettings(context);

        var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring);

        Assert.True(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        var retriedPayload = JsonSerializer.Deserialize<QobuzQueueItem>(persisted!.PayloadJson!);
        Assert.NotNull(retriedPayload);
        Assert.Equal(0, retriedPayload!.AutoIndex);
        Assert.Equal(3, retriedPayload.RetryGeneration);
        Assert.Contains(retriedPayload.FallbackPlan, step =>
            step.Engine == "deezer" && step.Quality == "9");
        Assert.DoesNotContain(retriedPayload.FallbackPlan, step =>
            step.Engine == "deezer" && step.Quality is "3" or "1");
        var deezerSnapshot = retriedPayload.SourceSettingsSnapshot.DownloadEngineOrder!.Engines
            .Single(engine => engine.Engine == "deezer");
        Assert.True(deezerSnapshot.Enabled);
    }

    [Fact]
    public async Task RetryDownloadAsync_CancelledItemManualRetry_RefreshesPlanFromLiveSettings()
    {
        await using var context = await CreateContextAsync();
        var (app, registry) = CreateApp(context);
        var payload = CreatePayload("cancelled-refresh");
        payload.Quality = "7";
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "direct_url"),
            new("step-1", "amazon", "HD_FLAC", [], "direct_url")
        ];
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(
            CreateCustomDeezerSettings(deezerEnabled: false));
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);
        await app.CancelDownloadAsync(payload.Id);
        Assert.True(registry.WasUserCanceled(payload.Id));

        SaveCustomDeezerFlacSettings(context);

        var accepted = await app.RetryDownloadAsync(payload.Id);

        Assert.True(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("queued", persisted!.Status, ignoreCase: true);
        var retriedPayload = JsonSerializer.Deserialize<QobuzQueueItem>(persisted.PayloadJson!);
        Assert.NotNull(retriedPayload);
        Assert.Contains(retriedPayload!.FallbackPlan, step =>
            step.Engine == "deezer" && step.Quality == "9");
    }

    [Fact]
    public async Task RetryDownloadAsync_FinalizationFailure_PreservesSavedPlan()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreatePayload("finalization-preserve");
        payload.Quality = "6";
        payload.FallbackPlan = [new("step-0", "qobuz", "6", [], "direct_url")];
        payload.AudioAcquired = true;
        payload.AcquiredAudioPath = Path.Join(context.TempRoot, "acquired.flac");
        await File.WriteAllBytesAsync(payload.AcquiredAudioPath, [1, 2, 3], CancellationToken.None);
        payload.FinalizationStage = "Tagging";
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        SaveCustomDeezerFlacSettings(context);

        var accepted = await app.RetryDownloadAsync(payload.Id);

        Assert.True(accepted);
        var persisted = await context.QueueRepository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        var retriedPayload = JsonSerializer.Deserialize<QobuzQueueItem>(persisted!.PayloadJson!);
        Assert.NotNull(retriedPayload);
        Assert.Equal(["qobuz|6"], retriedPayload!.FallbackPlan
            .Select(step => $"{step.Engine}|{step.Quality}"));
        Assert.Equal(0, retriedPayload.RetryGeneration);
    }

    private static DeezSpoTagSettings CreateCustomDeezerSettings(bool deezerEnabled)
    {
        var order = DownloadEngineOrderSettings.CreateDefault();
        order.Enabled = true;
        var deezer = order.Engines.Single(engine => engine.Engine == "deezer");
        deezer.Enabled = deezerEnabled;
        foreach (var quality in deezer.Qualities)
        {
            quality.Enabled = quality.Quality == "9";
        }

        return new DeezSpoTagSettings
        {
            Service = "custom",
            FallbackBitrate = true,
            DownloadEngineOrder = order
        };
    }

    private static void SaveCustomDeezerFlacSettings(TestContext context)
    {
        var settings = context.SettingsService.LoadSettings();
        var live = CreateCustomDeezerSettings(deezerEnabled: true);
        settings.Service = live.Service;
        settings.FallbackBitrate = live.FallbackBitrate;
        settings.DownloadEngineOrder = live.DownloadEngineOrder;
        context.SettingsService.SaveSettings(settings);
    }

    // ---- Task 5: combined verification-recovery path through the real app ----

    private static QobuzQueueItem CreateVerificationPayload(string uuid)
    {
        var payload = CreatePayload(uuid);
        payload.Title = "Verification " + uuid;
        payload.Artist = "Artist " + uuid;
        payload.QobuzId = uuid;
        payload.SourceUrl = "https://play.qobuz.com/track/" + uuid;
        payload.Isrc = "US" + Guid.NewGuid().ToString("N")[..10];
        payload.Quality = "27";
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory =
        [
            new("step-0", "failed", FallbackFailureClassifier.ProviderVerificationRequired, "qobuz verification required", Generation: 1)
        ];
        payload.RetryGeneration = 1;
        return payload;
    }

    private async Task SetRetryColumnsAsync(
        TestContext context, string uuid, int count, DateTimeOffset? due)
    {
        await using var db = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET retry_attempt_count = $count, retry_next_at = $due WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$due", (object?)due?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> ReadVerificationEpochAsync(TestContext context, string uuid)
    {
        await using var db = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT last_public_api_retry_verification_at_utc FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", uuid);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    [Fact]
    public async Task RetryDownloadAsync_VerificationEpoch_ReleasesFailedRowOnceThenReopens()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreateVerificationPayload("combined-waiting");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);
        await SetRetryColumnsAsync(context, payload.Id, 3, DateTimeOffset.UtcNow.AddHours(1));
        var epoch = DateTimeOffset.UtcNow;

        Assert.True(await app.RetryDownloadAsync(payload.Id, epoch, new[] { "qobuz" }, verificationRecovery: true));
        var released = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", released.Status);
        // The verified release is a fresh first-time entry: the pass budget restarts.
        Assert.Equal(0, released.RetryAttemptCount);
        Assert.Equal("qobuz", released.Engine);
        Assert.Contains("qobuz", released.PayloadJson!, StringComparison.OrdinalIgnoreCase);
        var consumed = await ReadVerificationEpochAsync(context, payload.Id);
        Assert.False(string.IsNullOrWhiteSpace(consumed));

        // Repeating the same epoch cannot replay the release.
        Assert.False(await app.RetryDownloadAsync(payload.Id, epoch, new[] { "qobuz" }, verificationRecovery: true));
        Assert.Equal(consumed, await ReadVerificationEpochAsync(context, payload.Id));

        // A later genuine failure followed by a later verification authorizes one more attempt.
        await context.QueueRepository.UpdateStatusAsync(payload.Id, "failed", "provider verification required");
        Assert.True(await app.RetryDownloadAsync(payload.Id, epoch.AddSeconds(2), new[] { "qobuz" }, verificationRecovery: true));
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync(payload.Id))!.Status);
        Assert.NotEqual(consumed, await ReadVerificationEpochAsync(context, payload.Id));
    }

    [Fact]
    public async Task RetryDownloadAsync_VerificationEpoch_GrantsFreshEntryAndKeepsPausedRowsUnchanged()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var exhausted = CreateVerificationPayload("combined-exhausted");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(exhausted, "failed"), CancellationToken.None);
        await SetRetryColumnsAsync(context, exhausted.Id, 1768, null);
        var paused = CreateVerificationPayload("combined-paused");
        paused.Title = "Paused " + paused.Id;
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(paused, "paused"), CancellationToken.None);
        var epoch = DateTimeOffset.UtcNow;

        Assert.True(await app.RetryDownloadAsync(exhausted.Id, epoch, new[] { "qobuz" }, verificationRecovery: true));
        // Fresh first-time entry: the historical counter is not carried into the new cycle.
        Assert.Equal(0, (await context.QueueRepository.GetByUuidAsync(exhausted.Id))!.RetryAttemptCount);
        Assert.False(await app.RetryDownloadAsync(paused.Id, epoch, new[] { "qobuz" }, verificationRecovery: true));
        Assert.Equal("paused", (await context.QueueRepository.GetByUuidAsync(paused.Id))!.Status);
        Assert.Null(await ReadVerificationEpochAsync(context, paused.Id));
        Assert.False(await app.RetryDownloadAsync(exhausted.Id, epoch, new[] { "qobuz" }, verificationRecovery: true));
    }

    [Fact]
    public async Task VerificationRelease_RejectsWhenEvidenceChangesBeforeAcceptance()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreateVerificationPayload("changed-evidence");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "retry_waiting"), CancellationToken.None);
        await SetRetryColumnsAsync(context, payload.Id, 3, DateTimeOffset.UtcNow.AddMinutes(-1));
        var store = new PublicApiSessionVerificationStore(context.SettingsService);
        var service = new VerificationRetryService(context.QueueRepository, store, context.SettingsService,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        var changed = CreateVerificationPayload(payload.Id);
        changed.FallbackHistory = [new("step-0", "failed", "provider_timeout", "unrelated failure")];
        var changedJson = JsonSerializer.Serialize(changed);

        var released = await service.OnSessionVerifiedAsync("qobuz", async (uuid, epoch, providers, token) =>
        {
            // Deterministic intervening change: the validated evidence is replaced by a valid
            // plan with no verification failure between the service check and guarded acceptance.
            await context.QueueRepository.UpdatePayloadAsync(uuid, changedJson, token);
            return await app.RetryDownloadAsync(uuid, epoch, providers, verificationRecovery: true, cancellationToken: token);
        });

        Assert.Equal(0, released);
        var row = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("retry_waiting", row.Status);
        Assert.Null(await ReadVerificationEpochAsync(context, payload.Id));
        Assert.Equal(3, row.RetryAttemptCount);
    }

    [Fact]
    public async Task VerificationRelease_RejectsWhenEligibleProviderChangesBeforeAcceptance()
    {
        await using var context = await CreateContextAsync();
        var (app, _) = CreateApp(context);
        var payload = CreateVerificationPayload("provider-change");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "retry_waiting"), CancellationToken.None);
        await SetRetryColumnsAsync(context, payload.Id, 3, DateTimeOffset.UtcNow.AddMinutes(-1));
        var store = new PublicApiSessionVerificationStore(context.SettingsService);
        var service = new VerificationRetryService(context.QueueRepository, store, context.SettingsService,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        var tidalEvidence = JsonSerializer.Serialize(new
        {
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = "tidal", Quality = "LOSSLESS", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "direct_url" }
            },
            FallbackHistory = new[]
            {
                new { StepId = "step-0", Status = "failed", ErrorClass = FallbackFailureClassifier.ProviderVerificationRequired, Detail = "tidal verification required", Generation = 1 }
            },
            RetryGeneration = 1
        });

        var released = await service.OnSessionVerifiedAsync("qobuz", async (uuid, epoch, providers, token) =>
        {
            // Eligibility was validated for Qobuz, then the row is rewritten to require Tidal.
            await context.QueueRepository.UpdateEngineAsync(uuid, "tidal");
            await context.QueueRepository.UpdatePayloadAsync(uuid, tidalEvidence, token);
            return await app.RetryDownloadAsync(uuid, epoch, providers, verificationRecovery: true, cancellationToken: token);
        });

        Assert.Equal(0, released);
        var row = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("retry_waiting", row.Status);
        Assert.Null(await ReadVerificationEpochAsync(context, payload.Id));
    }

    private static (DeezSpoTagApp App, DownloadCancellationRegistry Registry) CreateApp(TestContext context)
        => CreateApp(context, new AlwaysClosedExecutionGate());

    private static (DeezSpoTagApp App, DownloadCancellationRegistry Registry) CreateApp(
        TestContext context, IDownloadQueueExecutionGate gate, DownloadQueueWakeSignal? wake = null,
        IServiceProvider? serviceProviderOverride = null)
    {
        var cancellationRegistry = new DownloadCancellationRegistry();
        var listener = new DeezSpoTagListener(null);
        var retryScheduler = new DownloadRetryScheduler(
            context.QueueRepository,
            context.SettingsService,
            new NullActivityLogWriter(),
            listener,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DownloadRetryScheduler>.Instance,
            cancellationRegistry);
        var app = new DeezSpoTagApp(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTagApp>.Instance,
            new DeezSpoTagApp.Dependencies(
                context.SettingsService,
                listener,
                retryScheduler,
                context.QueueRepository,
                cancellationRegistry,
                gate,
                wake),
            serviceProviderOverride ?? context.ServiceProvider);
        return (app, cancellationRegistry);
    }

    private sealed class AlwaysOpenExecutionGate : IDownloadQueueExecutionGate
    {
        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(true, "open", string.Empty));
    }

    /// <summary>
    /// Keeps the queue processor from dequeuing so these tests observe the persisted
    /// requeue state instead of racing the live download worker.
    /// </summary>
    private sealed class AlwaysClosedExecutionGate : IDownloadQueueExecutionGate
    {
        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(false, "closed", "test harness"));
    }

    [Fact]
    public async Task RetryDownloadAsync_PulsesQueueWakeAfterDurableRequeue()
    {
        await using var context = await CreateContextAsync();
        var wake = new DownloadQueueWakeSignal();
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), wake);
        var payload = CreatePayload("wake-after-requeue");
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        Assert.True(await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Monitoring));
        await wake.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync(payload.Id))!.Status);
    }

    [Fact]
    public async Task RetryDownloadAsync_WatchlistUpdateFailureDoesNotRejectCommittedRetry()
    {
        await using var context = await CreateContextAsync();
        var missingLibraryDb = Path.Join(context.TempRoot, "missing-directory", "library.db");
        var libraryConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={missingLibraryDb}"
            }).Build();
        var libraryRepository = new LibraryRepository(libraryConfig, NullLogger<LibraryRepository>.Instance);
        await using var libraryServices = new ServiceCollection().AddSingleton(libraryRepository).BuildServiceProvider();
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), serviceProviderOverride: libraryServices);

        var payload = CreatePayload("watchlist-update-failure");
        payload.WatchlistSource = "youtube";
        payload.WatchlistPlaylistId = "playlist-1";
        payload.WatchlistTrackId = "track-1";
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        Assert.True(await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Manual));
        var persisted = (await context.QueueRepository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", persisted.Status);
    }

    [Fact]
    public async Task RetryDownloadAsync_StalledWatchlistUpdateDoesNotDelayAdmissionOrWake()
    {
        await using var context = await CreateContextAsync();
        var libraryDbPath = Path.Join(context.TempRoot, "library.db");
        var libraryConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={libraryDbPath}"
            }).Build();
        var libraryRepository = new LibraryRepository(libraryConfig, NullLogger<LibraryRepository>.Instance);
        await using var libraryServices = new ServiceCollection()
            .AddSingleton(libraryRepository)
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await libraryServices.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var wake = new DownloadQueueWakeSignal();
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), wake, libraryServices);

        var payload = CreatePayload("watchlist-update-stalled");
        payload.WatchlistSource = "youtube";
        payload.WatchlistPlaylistId = "playlist-1";
        payload.WatchlistTrackId = "track-1";
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        // Stall watchlist writes with a real SQLite write lock on the library DB.
        // The retry's durable housekeeping must continue in the background without
        // delaying admission or the processor wake.
        await using var lockConnection = new SqliteConnection($"Data Source={libraryDbPath}");
        await lockConnection.OpenAsync();
        await using (var begin = lockConnection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }
        await using (var write = lockConnection.CreateCommand())
        {
            write.CommandText = """
                INSERT OR IGNORE INTO playlist_watch_track (source, source_id, track_source_id, status, updated_at)
                VALUES ('watchlist-lock', 'watchlist-lock', 'watchlist-lock', 'pending', CURRENT_TIMESTAMP);
                """;
            await write.ExecuteNonQueryAsync();
        }

        var stopwatch = Stopwatch.StartNew();
        var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Manual)
            .WaitAsync(TimeSpan.FromSeconds(2));
        stopwatch.Stop();

        Assert.True(accepted);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"retry waited for the stalled watchlist update: {stopwatch.Elapsed}");
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync(payload.Id))!.Status);
        await wake.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);

        await using (var commit = lockConnection.CreateCommand())
        {
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        }

        // Durable housekeeping lands after the stall clears.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        string? watchlistStatus = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var poll = new SqliteConnection($"Data Source={libraryDbPath}");
            await poll.OpenAsync();
            await using var query = poll.CreateCommand();
            query.CommandText = """
                SELECT status FROM playlist_watch_track
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            watchlistStatus = await query.ExecuteScalarAsync() as string;
            if (watchlistStatus == "queued") break;
            await Task.Delay(50);
        }
        Assert.Equal("queued", watchlistStatus);
    }

    [Fact]
    public async Task RetryDownloadAsync_DelayedQueuedHousekeepingDoesNotOverwriteNewerCanceledWatchlistState()
    {
        await using var context = await CreateContextAsync();
        var libraryDbPath = Path.Join(context.TempRoot, "library.db");
        var libraryConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={libraryDbPath}"
            }).Build();
        var libraryRepository = new LibraryRepository(libraryConfig, NullLogger<LibraryRepository>.Instance);
        await using var libraryServices = new ServiceCollection()
            .AddSingleton(libraryRepository)
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await libraryServices.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), serviceProviderOverride: libraryServices);

        var payload = CreatePayload("watchlist-update-delayed-queued");
        payload.WatchlistSource = "youtube";
        payload.WatchlistPlaylistId = "playlist-1";
        payload.WatchlistTrackId = "track-1";
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        // Pause the delayed "queued" housekeeping on a real SQLite write lock, then
        // commit the newer canceled watchlist state inside that same lock
        // transaction before releasing it. The delayed update must not overwrite it.
        await using var lockConnection = new SqliteConnection($"Data Source={libraryDbPath}");
        await lockConnection.OpenAsync();
        await using (var begin = lockConnection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }

        Assert.True(await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Manual)
            .WaitAsync(TimeSpan.FromSeconds(2)));

        await using (var newer = lockConnection.CreateCommand())
        {
            newer.CommandText = """
                INSERT OR REPLACE INTO playlist_watch_track (source, source_id, track_source_id, status, updated_at)
                VALUES ('youtube', 'playlist-1', 'track-1', 'canceled', CURRENT_TIMESTAMP);
                """;
            await newer.ExecuteNonQueryAsync();
        }
        await using (var commit = lockConnection.CreateCommand())
        {
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        }

        // Observe long enough for the delayed housekeeping to run against the
        // released lock; every read must keep showing the newer canceled state.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var poll = new SqliteConnection($"Data Source={libraryDbPath}");
            await poll.OpenAsync();
            await using var query = poll.CreateCommand();
            query.CommandText = """
                SELECT status FROM playlist_watch_track
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            var status = await query.ExecuteScalarAsync() as string;
            Assert.Equal("canceled", status);
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task UpdatePlaylistWatchTrackStatusIfUnchanged_SameTimestampNewerFailureWins()
    {
        await using var context = await CreateContextAsync();
        var libraryDbPath = Path.Join(context.TempRoot, "library.db");
        var libraryConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={libraryDbPath}"
            }).Build();
        var repository = new LibraryRepository(libraryConfig, NullLogger<LibraryRepository>.Instance);

        Assert.True(await repository.UpdatePlaylistWatchTrackStatusAsync(
            "youtube", "playlist-1", "track-1", "failed", CancellationToken.None));
        var captured = await repository.GetPlaylistWatchTrackVersionAsync(
            "youtube", "playlist-1", "track-1", CancellationToken.None);
        Assert.Equal("failed", captured.Status);
        Assert.True(captured.Version >= 1);

        // A newer failure at the very same timestamp text still bumps the
        // version, so the stale captured version must be rejected atomically.
        await using (var conn = new SqliteConnection($"Data Source={libraryDbPath}"))
        {
            await conn.OpenAsync();
            await using var bump = conn.CreateCommand();
            bump.CommandText = """
                UPDATE playlist_watch_track
                SET status = 'failed', updated_at = @capturedUpdatedAt, version = version + 1
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            bump.Parameters.AddWithValue("@capturedUpdatedAt", captured.UpdatedAtUtc);
            await bump.ExecuteNonQueryAsync();
        }

        Assert.False(await repository.UpdatePlaylistWatchTrackStatusIfUnchangedAsync(
            "youtube", "playlist-1", "track-1", "queued",
            captured.Status, captured.UpdatedAtUtc, captured.Version, CancellationToken.None));
        var afterStale = await repository.GetPlaylistWatchTrackVersionAsync(
            "youtube", "playlist-1", "track-1", CancellationToken.None);
        Assert.Equal("failed", afterStale.Status);
        Assert.Equal(captured.Version + 1, afterStale.Version);
        Assert.Equal(captured.UpdatedAtUtc, afterStale.UpdatedAtUtc);

        // A legitimate retry capturing the current version applies cleanly.
        Assert.True(await repository.UpdatePlaylistWatchTrackStatusIfUnchangedAsync(
            "youtube", "playlist-1", "track-1", "queued",
            afterStale.Status, afterStale.UpdatedAtUtc, afterStale.Version, CancellationToken.None));
        Assert.Equal("queued", (await repository.GetPlaylistWatchTrackVersionAsync(
            "youtube", "playlist-1", "track-1", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task RetryDownloadAsync_LegitimateRetryFromFailedWatchlistStateAppliesQueued()
    {
        await using var context = await CreateContextAsync();
        var libraryDbPath = Path.Join(context.TempRoot, "library.db");
        var libraryConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={libraryDbPath}"
            }).Build();
        var libraryRepository = new LibraryRepository(libraryConfig, NullLogger<LibraryRepository>.Instance);
        await using var libraryServices = new ServiceCollection()
            .AddSingleton(libraryRepository)
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await libraryServices.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), serviceProviderOverride: libraryServices);

        var payload = CreatePayload("watchlist-retry-from-failed");
        payload.WatchlistSource = "youtube";
        payload.WatchlistPlaylistId = "playlist-1";
        payload.WatchlistTrackId = "track-1";
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);
        Assert.True(await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
            "youtube", "playlist-1", "track-1", "failed", CancellationToken.None));

        Assert.True(await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Manual)
            .WaitAsync(TimeSpan.FromSeconds(2)));

        // The older failed watchlist state is the state being retried from, so the
        // delayed "queued" housekeeping must apply (not be guard-blocked).
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        string? watchlistStatus = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var poll = new SqliteConnection($"Data Source={libraryDbPath}");
            await poll.OpenAsync();
            await using var query = poll.CreateCommand();
            query.CommandText = """
                SELECT status FROM playlist_watch_track
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            watchlistStatus = await query.ExecuteScalarAsync() as string;
            if (watchlistStatus == "queued") break;
            await Task.Delay(50);
        }
        Assert.Equal("queued", watchlistStatus);
    }

    [Fact]
    public async Task RetryDownloadAsync_DelayedQueuedHousekeepingDoesNotOverwriteNewerFailedWatchlistState()
    {
        await using var context = await CreateContextAsync();
        var libraryDbPath = Path.Join(context.TempRoot, "library.db");
        var libraryConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={libraryDbPath}"
            }).Build();
        var libraryRepository = new LibraryRepository(libraryConfig, NullLogger<LibraryRepository>.Instance);
        await using var libraryServices = new ServiceCollection()
            .AddSingleton(libraryRepository)
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await libraryServices.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), serviceProviderOverride: libraryServices);

        var payload = CreatePayload("watchlist-newer-failure");
        payload.WatchlistSource = "youtube";
        payload.WatchlistPlaylistId = "playlist-1";
        payload.WatchlistTrackId = "track-1";
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        // Seed the older failed watchlist state through the real repository
        // writer (fractional updated_at), at a well-known value.
        Assert.True(await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
            "youtube", "playlist-1", "track-1", "failed", CancellationToken.None));
        await using (var seed = new SqliteConnection($"Data Source={libraryDbPath}"))
        {
            await seed.OpenAsync();
            await using var pin = seed.CreateCommand();
            pin.CommandText = """
                UPDATE playlist_watch_track SET updated_at = '2000-01-01 00:00:00.000'
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            await pin.ExecuteNonQueryAsync();
        }

        // Pause the delayed housekeeping on a real write lock. Admission captures
        // the old (failed, 2000-…) version; inside the lock we then commit a
        // NEWER failure (distinct version) before releasing it. The queue row
        // stays queued throughout, so only the atomic version guard can save it.
        await using var lockConnection = new SqliteConnection($"Data Source={libraryDbPath}");
        await lockConnection.OpenAsync();
        await using (var begin = lockConnection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }
        Assert.True(await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Manual)
            .WaitAsync(TimeSpan.FromSeconds(2)));
        await using (var newer = lockConnection.CreateCommand())
        {
            // Mirror the real repository writer: fractional updated_at from the
            // same wall clock, still inside the same second as the captured
            // version would have been under second-resolution timestamps.
            newer.CommandText = """
                UPDATE playlist_watch_track
                SET status = 'failed', updated_at = strftime('%Y-%m-%d %H:%M:%f', 'now'), version = version + 1
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            await newer.ExecuteNonQueryAsync();
        }
        await using (var commit = lockConnection.CreateCommand())
        {
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        }

        string? expectedVersion;
        await using (var read = new SqliteConnection($"Data Source={libraryDbPath}"))
        {
            await read.OpenAsync();
            await using var query = read.CreateCommand();
            query.CommandText = """
                SELECT status || '@' || updated_at || '@' || version FROM playlist_watch_track
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            expectedVersion = await query.ExecuteScalarAsync() as string;
        }
        Assert.StartsWith("failed@", expectedVersion);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var poll = new SqliteConnection($"Data Source={libraryDbPath}");
            await poll.OpenAsync();
            await using var query = poll.CreateCommand();
            query.CommandText = """
                SELECT status || '@' || updated_at || '@' || version FROM playlist_watch_track
                WHERE source = 'youtube' AND source_id = 'playlist-1' AND track_source_id = 'track-1';
                """;
            var version = await query.ExecuteScalarAsync() as string;
            Assert.Equal(expectedVersion, version);
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task RetryDownloadAsync_BlockingListenerSendDoesNotDelayWakeOrReturn()
    {
        await using var context = await CreateContextAsync();
        await using var schedulerServices = new ServiceCollection()
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await schedulerServices.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var wake = new DownloadQueueWakeSignal();
        var (app, _) = CreateApp(context, new AlwaysClosedExecutionGate(), wake, schedulerServices);
        var blockingListener = new BlockingListener();
        app.Listener = blockingListener;

        var payload = CreatePayload("retry-blocking-listener");
        payload.AutoIndex = 1;
        payload.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "failed"), CancellationToken.None);

        var accepted = await app.RetryDownloadAsync(payload.Id, origin: QueueRequeueOrigin.Manual)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(accepted);
        await blockingListener.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await wake.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync(payload.Id))!.Status);

        blockingListener.Release();
    }

    private sealed class BlockingListener : DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener
    {
        private readonly ManualResetEventSlim _gate = new(false);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.Set();

        public void Send(string eventName, object? data = null)
        {
            Entered.TrySetResult();
            _gate.Wait(TimeSpan.FromSeconds(30));
        }

        public void SendAddedToQueue(object data) => Send("updateQueue", data);
        public void SendTrackProgress(string uuid, string title, int trackIndex, string trackTitle, string state) => Send("trackProgress", null);
    }

    private sealed class BlockingExecutionGate(
        TaskCompletionSource entered, Task release) : IDownloadQueueExecutionGate
    {
        public async Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return new DownloadQueueExecutionDecision(true, "open", "test harness");
        }
    }

    [Fact]
    public async Task RetryDownloadAsync_AdmitsSecondRetryWhileProcessorIsStalled()
    {
        await using var context = await CreateContextAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, _) = CreateApp(context, new BlockingExecutionGate(entered, release.Task));

        var first = CreatePayload("stalled-retry-first");
        first.AutoIndex = 1;
        first.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        first.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        var second = CreatePayload("stalled-retry-second");
        second.Title = "Second Stalled Track";
        second.Artist = "Second Artist";
        second.AlbumArtist = "Second Artist";
        second.Album = "Second Album";
        second.Isrc = "USSECOND0002";
        second.QobuzId = "124";
        second.SourceUrl = "https://play.qobuz.com/track/124";
        second.AutoIndex = 1;
        second.FallbackPlan = [new("step-0", "qobuz", "27", [], "direct_url")];
        second.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "qobuz timed out")];
        Assert.NotNull(await context.QueueRepository.EnqueueAsync(CreateQueueItem(first, "failed"), CancellationToken.None));
        Assert.NotNull(await context.QueueRepository.EnqueueAsync(CreateQueueItem(second, "failed"), CancellationToken.None));

        var processor = app.StartQueueAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopwatch = Stopwatch.StartNew();
        var firstAccepted = await app.RetryDownloadAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(2));
        var secondAccepted = await app.RetryDownloadAsync(second.Id).WaitAsync(TimeSpan.FromSeconds(2));
        stopwatch.Stop();

        Assert.True(firstAccepted);
        Assert.True(secondAccepted,
            $"first={firstAccepted} second={secondAccepted} firstStatus={(await context.QueueRepository.GetByUuidAsync(first.Id))?.Status} secondStatus={(await context.QueueRepository.GetByUuidAsync(second.Id))?.Status}");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"retry waited for the stalled processor: {stopwatch.Elapsed}");
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync(first.Id))!.Status);
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync(second.Id))!.Status);

        release.TrySetResult();
        await processor.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StartQueueAsync_ProcessesQueuedDownloadsOneAtATime()
    {
        await using var context = await CreateContextAsync();
        var settings = context.SettingsService.LoadSettings();
        settings.MaxConcurrentDownloads = 3;
        context.SettingsService.SaveSettings(settings);

        var processor = new BlockingRecordingProcessor(context.QueueRepository);
        using var services = new ServiceCollection()
            .AddSingleton<IQueueEngineProcessor>(processor)
            .BuildServiceProvider();
        var (app, _) = CreateApp(context, new AlwaysOpenExecutionGate(), serviceProviderOverride: services);

        var payloads = new[]
        {
            CreateDeezerPayload("sequential-1", "Sequential One", "dz-seq-1"),
            CreateDeezerPayload("sequential-2", "Sequential Two", "dz-seq-2"),
            CreateDeezerPayload("sequential-3", "Sequential Three", "dz-seq-3")
        };
        foreach (var payload in payloads)
        {
            Assert.NotNull(await context.QueueRepository.EnqueueAsync(
                CreateQueueItem(payload, "queued"), CancellationToken.None));
        }

        var running = app.StartQueueAsync();
        await processor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(5));

        // Give any additional workers a chance to (incorrectly) enter a second download
        // while the first is still blocked in the processor.
        await Task.Delay(300);
        Assert.Equal(1, processor.EnteredCount);
        Assert.Equal(1, processor.MaxActive);

        processor.ReleaseAll();
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, processor.MaxActive);
        Assert.Equal(3, processor.CompletedCount);
        foreach (var payload in payloads)
        {
            Assert.Equal("completed", (await context.QueueRepository.GetByUuidAsync(payload.Id))!.Status);
        }
    }

    private sealed class BlockingRecordingProcessor(DownloadQueueRepository repository) : IQueueEngineProcessor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _maxActive;
        private int _entered;
        private int _completed;

        public string Engine => "deezer";
        public Task FirstEntered => _firstEntered.Task;
        public int EnteredCount => Volatile.Read(ref _entered);
        public int MaxActive => Volatile.Read(ref _maxActive);
        public int CompletedCount => Volatile.Read(ref _completed);

        public void ReleaseAll() => _release.TrySetResult();

        public async Task ProcessQueueItemAsync(
            DownloadQueueItem item,
            IDeezerQueueContext context,
            CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            int observed;
            while ((observed = Volatile.Read(ref _maxActive)) < active
                && Interlocked.CompareExchange(ref _maxActive, active, observed) != observed)
            {
            }

            Interlocked.Increment(ref _entered);
            _firstEntered.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(cancellationToken);
                await repository.UpdateStatusAsync(
                    item.QueueUuid, "completed", cancellationToken: cancellationToken);
                Interlocked.Increment(ref _completed);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_DoesNotAutoRehydrateFailedDuplicate()
    {
        await using var context = await CreateContextAsync();
        var existingPayload = CreatePayload("failed-stale-output-1");
        existingPayload.Isrc = "USAT20900265";
        existingPayload.FilePath = Path.Join(context.TempRoot, "downs", "Smash", "Mega Freestyle Box", "Smash - Crazy for Love.flac");
        existingPayload.Files = new List<Dictionary<string, object>>
        {
            new()
            {
                ["path"] = existingPayload.FilePath,
                ["albumPath"] = Path.GetDirectoryName(existingPayload.FilePath)!,
                ["artistPath"] = Path.GetDirectoryName(Path.GetDirectoryName(existingPayload.FilePath)!)!
            }
        };

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(existingPayload, "failed"), CancellationToken.None);
        await context.QueueRepository.UpdateFinalDestinationsAsync(
            existingPayload.Id,
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [existingPayload.FilePath] = Path.Join(context.TempRoot, "library", "Smash", "Mega Freestyle Box", "Smash - Crazy for Love.flac")
            }),
            JsonSerializer.Serialize(existingPayload),
            CancellationToken.None);

        var replacementPayload = CreatePayload("new-request-id");
        replacementPayload.Title = "Day Dreaming (feat. Akon, Snoop Dogg & T.I.)";
        replacementPayload.Artist = "DJ Drama";
        replacementPayload.Album = "Gangsta Grillz: The Album Vol. 2";
        replacementPayload.Isrc = existingPayload.Isrc;

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            replacementPayload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(outcome.AlreadyQueued);
        Assert.Equal("queue_duplicate", outcome.ReasonCode);
        Assert.Equal(existingPayload.Id, outcome.QueueUuid);

        var persisted = await context.QueueRepository.GetByUuidAsync(existingPayload.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("failed", persisted!.Status, ignoreCase: true);
        Assert.Equal("Shared Artist", persisted.ArtistName);
        Assert.Equal("Shared Track", persisted.TrackTitle);
        Assert.NotNull(persisted.FinalDestinationsJson);

        Assert.False(string.IsNullOrWhiteSpace(persisted.PayloadJson));
        var payload = JsonSerializer.Deserialize<QobuzQueueItem>(persisted.PayloadJson!);
        Assert.NotNull(payload);
        Assert.Equal(existingPayload.Id, payload!.Id);
        Assert.Equal("Shared Artist", payload.Artist);
        Assert.Equal("Shared Track", payload.Title);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_ReturnsRecentlyDownloaded_WhenMatchingItemCompleted()
    {
        await using var context = await CreateContextAsync();
        var payload = CreatePayload("completed-1");
        payload.FilePath = Path.Join(context.TempRoot, "downloads", "Shared Artist", "Shared Track.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(payload.FilePath)!);
        await File.WriteAllTextAsync(payload.FilePath, "audio", CancellationToken.None);

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            payload.Id,
            "completed",
            cancellationToken: CancellationToken.None);

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            payload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(outcome.AlreadyQueued);
        Assert.Equal("queue_duplicate", outcome.ReasonCode);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_BlocksCompletedDuplicateWhenPayloadFileWasDeleted()
    {
        await using var context = await CreateContextAsync();
        var payload = CreatePayload("completed-deleted-1");
        payload.FilePath = Path.Join(context.TempRoot, "downloads", "Shared Artist", "Shared Track.flac");

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            payload.Id,
            "completed",
            cancellationToken: CancellationToken.None);

        var retryPayload = CreatePayload("completed-deleted-2");
        retryPayload.FilePath = payload.FilePath;
        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            retryPayload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(outcome.AlreadyQueued);
        Assert.Equal("queue_duplicate", outcome.ReasonCode);
        Assert.Equal(payload.Id, outcome.QueueUuid);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_AllowsSameTrackInDifferentDestinationFolder()
    {
        await using var context = await CreateContextAsync();
        var firstPayload = CreatePayload("dest-queued-1", destinationFolderId: 101);
        var secondPayload = CreatePayload("dest-queued-2", destinationFolderId: 202);

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(firstPayload, "queued"), CancellationToken.None);

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            secondPayload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.False(outcome.AlreadyQueued);

        var queuedItems = await context.QueueRepository.GetTasksAsync(firstPayload.Engine, CancellationToken.None);
        Assert.Equal(2, queuedItems.Count);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_PersistsDestinationFolderIdAcrossRepositoryInstances()
    {
        await using var context = await CreateContextAsync();
        var payload = CreatePayload("dest-persist-1", destinationFolderId: 909);

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(payload, "queued"), CancellationToken.None);

        var restartedRepository = BuildRepository(context.TempRoot, context.QueueDbPath);
        var persisted = await restartedRepository.GetByUuidAsync(payload.Id, CancellationToken.None);

        Assert.NotNull(persisted);
        Assert.Equal(payload.DestinationFolderId, persisted!.DestinationFolderId);
    }

    [Fact]
    public async Task EnqueueAsync_ReturnsNull_WhenInsertIsIgnoredByQueueUuidConstraint()
    {
        await using var context = await CreateContextAsync();
        var existingPayload = CreatePayload("insert-ignore-1");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(existingPayload, "queued"), CancellationToken.None);

        var conflictingPayload = CreatePayload("insert-ignore-1");
        conflictingPayload.Artist = "Different Artist";
        conflictingPayload.Title = "Different Track";

        var result = await context.QueueRepository.EnqueueAsync(CreateQueueItem(conflictingPayload, "queued"), CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_ReturnsQueueDuplicate_WhenInsertIsIgnored()
    {
        await using var context = await CreateContextAsync();
        var existingPayload = CreatePayload("helper-ignore-1");
        await context.QueueRepository.EnqueueAsync(CreateQueueItem(existingPayload, "queued"), CancellationToken.None);

        var conflictingPayload = CreatePayload("helper-ignore-1");
        conflictingPayload.Artist = "Different Artist";
        conflictingPayload.Title = "Different Track";

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            conflictingPayload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.True(outcome.AlreadyQueued);
        Assert.Equal("queue_duplicate", outcome.ReasonCode);
    }

    [Fact]
    public async Task EnqueueWithDedupAsync_AllowsDifferentTracksWithSharedAlbumAndArtistIds()
    {
        await using var context = await CreateContextAsync();
        var firstPayload = CreateDeezerPayload("deezer-shared-1", "First Track", "dz-track-1");
        var secondPayload = CreateDeezerPayload("deezer-shared-2", "Second Track", "dz-track-2");

        await context.QueueRepository.EnqueueAsync(CreateQueueItem(firstPayload, "queued"), CancellationToken.None);

        var outcome = await DownloadQueueEnqueueHelper.EnqueueWithDedupAsync(
            secondPayload,
            context.QueueRepository,
            context.DedupeService,
            context.SettingsService,
            context.ServiceProvider,
            CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.False(outcome.AlreadyQueued);

        var queuedItems = await context.QueueRepository.GetTasksAsync(firstPayload.Engine, CancellationToken.None);
        Assert.Equal(2, queuedItems.Count);
    }

    private static async Task<TestContext> CreateContextAsync()
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-download-queue-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);

        var queueDb = Path.Join(tempRoot, "queue.db");
        var queueRepository = BuildRepository(tempRoot, queueDb);
        var libraryDb = Path.Join(tempRoot, "library.db");
        var libraryConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={libraryDb}"
            })
            .Build();
        var libraryDbService = new LibraryDbService(libraryConfiguration, NullLogger<LibraryDbService>.Instance);
        await libraryDbService.EnsureSchemaAsync(CancellationToken.None);
        var libraryRepository = new LibraryRepository(libraryConfiguration, NullLogger<LibraryRepository>.Instance);
        var dedupeService = new DownloadDedupeService(
            queueRepository,
            libraryRepository,
            NullLogger<DownloadDedupeService>.Instance,
            new PassthroughLocalTrackAmbiguityResolver());
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(tempRoot, "config"));
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.DownloadLocation = Path.Join(tempRoot, "library");
        settings.TracknameTemplate = "%artist% - %title%";
        settingsService.SaveSettings(settings);
        var serviceProvider = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance))
            .AddSingleton<IDownloadTagSettingsResolver>(new TestDownloadTagSettingsResolver())
            .BuildServiceProvider();
        return new TestContext(tempRoot, queueDb, queueRepository, dedupeService, settingsService, serviceProvider, previousConfigDir);
    }

    private static DownloadQueueRepository BuildRepository(string tempRoot, string queueDbPath)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={queueDbPath}",
                ["DataDirectory"] = tempRoot
            })
            .Build();

        return new DownloadQueueRepository(config, NullLogger<DownloadQueueRepository>.Instance);
    }

    private static QobuzQueueItem CreatePayload(string queueUuid, long? destinationFolderId = null)
    {
        return new QobuzQueueItem
        {
            Id = queueUuid,
            Title = "Shared Track",
            Artist = "Shared Artist",
            Album = "Shared Album",
            AlbumArtist = "Shared Artist",
            Cover = "",
            Quality = "27",
            SourceUrl = "https://play.qobuz.com/track/123",
            QobuzId = "123",
            DestinationFolderId = destinationFolderId,
            ContentType = string.Empty,
            DurationSeconds = 0
        };
    }

    private static DownloadQueueItem CreateQueueItem(QobuzQueueItem payload, string status)
    {
        return new DownloadQueueItem(
            Id: 0,
            QueueUuid: payload.Id,
            Engine: payload.Engine,
            ArtistName: payload.Artist,
            TrackTitle: payload.Title,
            Isrc: payload.Isrc,
            DeezerTrackId: payload.DeezerId,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: payload.SpotifyId,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: payload.AppleId,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: null,
            DestinationFolderId: payload.DestinationFolderId,
            QualityRank: null,
            QueueOrder: null,
            ContentType: payload.ContentType,
            Status: status,
            PayloadJson: JsonSerializer.Serialize(payload),
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    private static DeezerQueueItem CreateDeezerPayload(string queueUuid, string title, string deezerTrackId)
    {
        return new DeezerQueueItem
        {
            Id = queueUuid,
            Title = title,
            Artist = "Shared Artist",
            Album = "Shared Album",
            AlbumArtist = "Shared Artist",
            DeezerId = deezerTrackId,
            DeezerAlbumId = "dz-album-1",
            DeezerArtistId = "dz-artist-1",
            SourceUrl = "https://www.deezer.com/track/123",
            DestinationFolderId = 303,
            ContentType = "stereo",
            DurationSeconds = 0
        };
    }

    private static DownloadQueueItem CreateQueueItem(DeezerQueueItem payload, string status)
    {
        return new DownloadQueueItem(
            Id: 0,
            QueueUuid: payload.Id,
            Engine: payload.Engine,
            ArtistName: payload.Artist,
            TrackTitle: payload.Title,
            Isrc: payload.Isrc,
            DeezerTrackId: payload.DeezerId,
            DeezerAlbumId: payload.DeezerAlbumId,
            DeezerArtistId: payload.DeezerArtistId,
            SpotifyTrackId: payload.SpotifyId,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: payload.AppleId,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: null,
            DestinationFolderId: payload.DestinationFolderId,
            QualityRank: null,
            QueueOrder: null,
            ContentType: payload.ContentType,
            Status: status,
            PayloadJson: JsonSerializer.Serialize(payload),
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    private sealed class TestContext : IAsyncDisposable
    {
        public TestContext(
            string tempRoot,
            string queueDbPath,
            DownloadQueueRepository queueRepository,
            DownloadDedupeService dedupeService,
            DeezSpoTagSettingsService settingsService,
            ServiceProvider serviceProvider,
            string? previousConfigDir)
        {
            TempRoot = tempRoot;
            QueueDbPath = queueDbPath;
            QueueRepository = queueRepository;
            DedupeService = dedupeService;
            SettingsService = settingsService;
            ServiceProvider = serviceProvider;
            PreviousConfigDir = previousConfigDir;
        }

        public string TempRoot { get; }
        public string QueueDbPath { get; }
        public DownloadQueueRepository QueueRepository { get; }
        public DownloadDedupeService DedupeService { get; }
        public DeezSpoTagSettingsService SettingsService { get; }
        public ServiceProvider ServiceProvider { get; }
        private string? PreviousConfigDir { get; }

        public ValueTask DisposeAsync()
        {
            try
            {
                ServiceProvider.Dispose();
                Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", PreviousConfigDir);
                if (Directory.Exists(TempRoot))
                {
                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup.
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestDownloadTagSettingsResolver : IDownloadTagSettingsResolver
    {
        private static readonly DownloadTagProfileSettings Profile = new(
            new TagSettings(),
            "follow-download-engine",
            new FolderStructureSettings(),
            null,
            new DownloadProfileRuntimeOverrides(
                TracknameTemplate: "%artist% - %title%",
                SaveArtwork: null,
                SaveAnimatedArtwork: null,
                AnimatedArtworkFormats: null,
                DlAlbumcoverForPlaylist: null,
                SaveArtworkArtist: null,
                CoverImageTemplate: null,
                ArtistImageTemplate: null,
                LocalArtworkFormat: null,
                EmbedMaxQualityCover: null,
                JpegImageQuality: null));

        public Task<TagSettings?> ResolveAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<TagSettings?>(Profile.TagSettings);

        public Task<DownloadTagProfileSettings?> ResolveProfileAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadTagProfileSettings?>(Profile);
    }
}
