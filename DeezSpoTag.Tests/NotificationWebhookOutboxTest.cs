using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationWebhookOutboxTest : IDisposable
{
    private readonly string _root;
    private readonly NotificationStore _store;
    private readonly RecordingListener _listener = new();
    private readonly RecordingHandler _handler = new();

    public NotificationWebhookOutboxTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-outbox-" + Path.GetRandomFileName());
        Directory.CreateDirectory(Path.Join(_root, "notifications"));
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static DateTimeOffset QuietLocalInstant(string wallClock)
        => new(TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(DateTime.Parse(wallClock.TrimEnd('Z'), System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Unspecified),
            TimeZoneInfo.Local));

    private async Task<NotificationStore> QuietStoreAsync(OutageClock clock, bool openWa = false)
    {
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.Provider = openWa ? NotificationTransportProvider.OpenWa : NotificationTransportProvider.GenericWebhook;
        prefs.WebhookUrl = "http://192.168.1.10/notify";
        prefs.OpenWaBaseUrl = "http://192.168.1.10:2785";
        prefs.OpenWaSessionId = "session";
        prefs.OpenWaChatId = "chat";
        prefs.ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("quiet-fixture-key");
        prefs.QuietHours = new() { Enabled = true, Start = "22:00", End = "07:00" };
        foreach (var channel in prefs.Events.Values) channel.Webhook = true;
        await store.SavePreferencesAsync(prefs);
        return store;
    }

    [Fact]
    public async Task QuietHoursKeepRealtimeInAppNotificationsWhileOutboundWaits()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00Z"));
        var store = await QuietStoreAsync(clock);
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await worker.RaiseAsync(new(NotificationKinds.DownloadFailed, "In-app immediately", "Held outbound"));
            await WaitForDeliveryAsync(store, x => x.Pending == 1);
            Assert.Single(await store.GetAsync());
            Assert.Equal(1, await store.GetUnreadCountAsync());
            Assert.True(_listener.SendCount > 0);
            Assert.Null(_handler.LastIdempotencyKey);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietHoursRetainPendingHistoryBeyondRetentionAndKeepExpiredAttemptSafeguards()
    {
        var initialTime = QuietLocalInstant(DateTime.Today.AddDays(-4).AddHours(23).ToString("s"));
        var clock = new OutageClock(initialTime);
        var store = await QuietStoreAsync(clock);
        var first = await store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Older held", "Body", DedupeKey: "old-held"), 1, true);
        clock.Now = initialTime.AddDays(2);
        await store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "New held", "Body", DedupeKey: "new-held"), 1, true);
        Assert.Contains(await store.GetAsync(), e => e.Id == first.Entry.Id);
        Assert.Equal(2, (await store.GetDeliveryStatusAsync()).Pending);
        Assert.Empty(await store.ClaimDeliveriesAsync(2, NotificationStore.DeliveryLease, "worker"));
        clock.Now = initialTime.AddDays(2).AddHours(8);
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.True(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        await store.RecordWebhookAttemptAsync(row.Id, false, TimeSpan.Zero, "worker", clock: clock, duplicateRisk: true);
        // Pending retry already has a real external attempt; quiet deferral cannot reset its TTL.
        clock.Now = initialTime.AddDays(3).AddHours(9);
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var state = await WaitForDeliveryAsync(store, x => x.Dead == 1);
            var expired = state.Items.Single(d => d.Id == row.Id);
            Assert.True(expired.DuplicateRisk);
            Assert.Contains("expired", expired.LastError);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietHoursDeferTestsPersistentlyAndDeliverOnlyAfterTheWindow()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00Z"));
        var store = await QuietStoreAsync(clock);
        using (var initial = new NotificationService(store, new HandlerFactory(_handler), _listener,
                   NullLogger<NotificationService>.Instance, clock))
        {
            var result = await initial.SendProviderTestAsync("http://192.168.1.10/notify", null, CancellationToken.None);
            Assert.False(result.Accepted);
            Assert.Equal(QuietLocalInstant("2026-11-30T07:00:00Z"), result.QueuedUntilUtc);
            Assert.Null(_handler.LastIdempotencyKey);
            Assert.Empty(await store.GetAsync()); // A test is not an in-app incident.
        }
        // More than 24 hours queued, but no external idempotency window started yet.
        clock.Now = QuietLocalInstant("2026-12-01T07:00:00Z");
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        using var worker = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try { Assert.Equal(1, (await WaitForDeliveryAsync(reopened, x => x.Delivered == 1)).Delivered); }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietHoursRecheckClaimedRowsAndPreserveRetryStateAfterScheduleEdits()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T21:00:00Z"));
        var store = await QuietStoreAsync(clock);
        await store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Retry", "Body"), 30, true);
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        clock.Now = QuietLocalInstant("2026-11-29T23:00:00Z");
        Assert.False(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        Assert.Null(Assert.Single((await store.GetDeliveryStatusAsync()).Items).FirstAttemptUtc);
        var prefs = await store.LoadPreferencesAsync();
        prefs.QuietHours.Enabled = false;
        await store.SavePreferencesAsync(prefs);
        row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.True(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        await store.RecordWebhookAttemptAsync(row.Id, false, TimeSpan.Zero, "worker", clock: clock);
        prefs.QuietHours.Enabled = true;
        await store.SavePreferencesAsync(prefs);
        Assert.Empty(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.Equal(1, Assert.Single((await store.GetDeliveryStatusAsync()).Items).Attempts);
        prefs.QuietHours.Enabled = false;
        await store.SavePreferencesAsync(prefs);
        Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
    }

    [Fact]
    public async Task QuietHoursGateEachOpenWaPartAndResumeWithOriginalKeys()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T21:00:00Z"));
        var store = await QuietStoreAsync(clock, openWa: true);
        var entry = await store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Multipart", new string('x', 8000)), 30, true);
        _handler.AfterOpenWaRequest = () => { clock.Now = QuietLocalInstant("2026-11-29T23:00:00Z"); return Task.CompletedTask; };
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var partial = await WaitForDeliveryAsync(store, x => x.Items.Any(d => d.AcceptedParts == 1));
            Assert.Single(_handler.OpenWaRequests);
            Assert.Equal(0, partial.Delivered);
            _handler.AfterOpenWaRequest = null;
            clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
            worker.WakeDelivery();
            await WaitForDeliveryAsync(store, x => x.Delivered == 1);
            Assert.Equal(new[] { entry.Entry.Id + "-1", entry.Entry.Id + "-2", entry.Entry.Id + "-3" },
                _handler.OpenWaRequests.Select(x => x.IdempotencyKey));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task VerificationDuringQuietHoursSuppressesOnlyUnsentOutboundRecoveryAndSurvivesRestart()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00Z"));
        var store = await QuietStoreAsync(clock);
        var first = await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired, "Verify", "Body",
            DedupeKey: "verification_required:qobuz"), 30, true);
        await store.ApplyWorkAsync(new(null, "verification_required:qobuz", false,
            new(NotificationKinds.ProviderRecovered, "Verified", "Ready", DedupeKey: "verification_required:qobuz:recovered")));
        Assert.Equal(1, (await store.GetDeliveryStatusAsync()).Cancelled);
        Assert.Equal(2, (await store.GetAsync()).Count); // Resolved warning and in-app recovery.
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        Assert.Empty(await reopened.ClaimDeliveriesAsync(10, NotificationStore.DeliveryLease, "worker"));
        Assert.Single((await reopened.GetDeliveryStatusAsync()).Items);
    }

    [Fact]
    public async Task VerificationPendingResolutionOrClaimCannotSendAnObsoleteWarning()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T21:00:00Z"));
        var store = await QuietStoreAsync(clock);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired, "Verify", "Body",
            DedupeKey: "verification_required:qobuz"), 30, true);
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        await store.EnqueueJobAsync("resolve", JsonSerializer.Serialize(
            new NotificationService.NotificationWork(null, "verification_required:qobuz", false, null),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.False(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        await store.ResolveIncidentAsync("verification_required:qobuz", false);
        Assert.False(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        Assert.Equal("cancelled", Assert.Single((await store.GetDeliveryStatusAsync()).Items).Status);
    }

    [Fact]
    public async Task VerificationAfterSubmissionPreservesRecoveryAndReadingDoesNotVerify()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T21:00:00Z"));
        var store = await QuietStoreAsync(clock);
        var warning = await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired, "Verify", "Body",
            DedupeKey: "verification_required:tidal"), 30, true);
        await store.MarkReadAsync([warning.Entry.Id]);
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.True(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        await store.RecordWebhookAttemptAsync(row.Id, true, null, "worker", clock: clock);
        clock.Now = QuietLocalInstant("2026-11-29T23:00:00Z");
        await store.ApplyWorkAsync(new(null, "verification_required:tidal", false,
            new(NotificationKinds.ProviderRecovered, "Verified", "Ready", DedupeKey: "verification_required:tidal:recovered")));
        Assert.Equal(0, (await store.GetDeliveryStatusAsync()).Pending);
        clock.Now = clock.GetUtcNow().AddSeconds(5);
        var grouped = Assert.Single(await store.ClaimJobsAsync(1, NotificationStore.JobLease, "group-worker"));
        var work = JsonSerializer.Deserialize<NotificationService.NotificationWork>(grouped.PayloadJson,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.NotNull(await store.ApplyJobAsync(grouped, "group-worker", work, CancellationToken.None));
        Assert.Equal(1, (await store.GetDeliveryStatusAsync()).Pending);
        Assert.Equal(1, (await store.GetDeliveryStatusAsync()).Delivered);
    }

    [Theory]
    [InlineData(NotificationKinds.DownloadFailed)]
    [InlineData(NotificationKinds.VerificationRequired)]
    public async Task QuietHoursHoldClaimsWithoutAttemptsAndResumeAfterRestart(string kind)
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = JsonSerializer.Deserialize<NotificationPreferences>(
            """{"webhookUrl":"http://192.168.1.10/notify","quietHours":{"enabled":true,"start":"22:00","end":"07:00","timeZoneId":"Africa/Nairobi"}}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        await store.SavePreferencesAsync(prefs);
        await store.AddOrCoalesceAsync(new(kind, "Held", "Body"), 30, true);
        Assert.Empty(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        var held = Assert.Single((await store.GetDeliveryStatusAsync()).Items);
        Assert.Equal(0, held.Attempts);
        Assert.Null(held.FirstAttemptUtc);
        Assert.Single(await store.GetAsync());
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00");
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        Assert.Single(await reopened.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
    }

    [Fact]
    public async Task RaisedWebhookCreatesOneDurableDeliveryWithAnIdempotencyKey()
    {
        await EnableWebhookAsync();
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new NotificationRequest(
                NotificationKinds.DownloadFailed, "Persistent failure", "All sources failed",
                NotificationSeverity.Warning, DedupeKey: "outbox:success"));

            for (var i = 0; i < 200 && (await _store.GetDeliveryStatusAsync()).Delivered == 0; i++)
            {
                await Task.Delay(10);
            }

            var status = await _store.GetDeliveryStatusAsync();
            Assert.Equal(1, status.Delivered);
            var delivery = Assert.Single(status.Items);
            Assert.Equal(NotificationKinds.DownloadFailed, delivery.Kind);
            Assert.Contains("Persistent failure", delivery.PayloadJson, StringComparison.Ordinal);
            Assert.Equal(delivery.Id, _handler.LastIdempotencyKey);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietGroupedApiSummaryIsCancelledWhenItsOriginalResolvesBeforeDelivery()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await worker.RaiseAsync(new(NotificationKinds.VerificationRequired,
                "Qobuz needs verification", "Offline", DedupeKey: "verification_required:qobuz",
                EntityType: "provider", EntityId: "qobuz"));
            // Let the job loop open the sixty-second window, then close it on the fake clock.
            await Task.Delay(300);
            clock.Now = QuietLocalInstant("2026-11-29T23:01:01Z");
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? summary = null;
            for (var i = 0; i < 200 && summary is null; i++)
            {
                summary = (await store.GetAsync()).FirstOrDefault(e =>
                    string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase));
                if (summary is null) await Task.Delay(10);
            }
            Assert.NotNull(summary);
            Assert.Contains("provider:qobuz — Offline", summary!.Body, StringComparison.Ordinal);

            var original = Assert.Single((await store.GetAsync()).Where(e => e.DedupeKey == "verification_required:qobuz"));
            await store.ApplyWorkAsync(new(null, original.DedupeKey, false, null));
            Assert.False((await store.GetAsync()).Single(e => e.Id == original.Id).IsOpen);

            clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
            for (var cycle = 0; cycle < 6; cycle++)
            {
                worker.WakeDelivery();
                await Task.Delay(60);
            }

            Assert.Empty(_handler.OpenWaRequests);
            Assert.Equal("cancelled", Assert.Single((await store.GetDeliveryStatusAsync()).Items,
                item => item.EntryId == summary.Id).Status);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietGroupedApiSummaryRebuildsWithoutResolvedProviders()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await worker.RaiseAsync(new(NotificationKinds.VerificationRequired,
                "Qobuz needs verification", "Offline", DedupeKey: "verification_required:qobuz",
                EntityType: "provider", EntityId: "qobuz"));
            await worker.RaiseAsync(new(NotificationKinds.ProviderUnhealthy,
                "Tidal unhealthy", "Timed out", DedupeKey: "provider_unhealthy:tidal",
                EntityType: "provider", EntityId: "tidal"));
            await Task.Delay(300);
            clock.Now = QuietLocalInstant("2026-11-29T23:01:01Z");
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? summary = null;
            for (var i = 0; i < 200 && summary is null; i++)
            {
                summary = (await store.GetAsync()).FirstOrDefault(e =>
                    string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase));
                if (summary is null) await Task.Delay(10);
            }
            Assert.NotNull(summary);
            Assert.Contains("provider:qobuz — Offline", summary!.Body, StringComparison.Ordinal);
            Assert.Contains("provider:tidal — Timed out", summary.Body, StringComparison.Ordinal);

            var qobuz = (await store.GetAsync()).Single(e => e.DedupeKey == "verification_required:qobuz");
            await store.ApplyWorkAsync(new(null, qobuz.DedupeKey, false, null));
            clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
            for (var cycle = 0; cycle < 6; cycle++)
            {
                worker.WakeDelivery();
                await Task.Delay(60);
            }

            var sends = _handler.OpenWaRequests.ToArray();
            var apiSends = sends.Where(send => send.Body.Contains("deezspotag_verification_required", StringComparison.Ordinal)).ToArray();
            var grouped = Assert.Single(apiSends);
            using var document = JsonDocument.Parse(grouped.Body);
            var vars = document.RootElement.GetProperty("vars");
            var body = vars.GetProperty("body").GetString()!;
            Assert.Contains("provider:tidal — Timed out", body, StringComparison.Ordinal);
            Assert.DoesNotContain("provider:qobuz", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Offline", body, StringComparison.Ordinal);
            Assert.DoesNotContain("need attention", body, StringComparison.Ordinal);
            Assert.Contains("provider", vars.GetProperty("title").GetString()!, StringComparison.Ordinal);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("different-incident-id")]
    public async Task ApiSummaryCannotBorrowAnOpenIncidentWhenItsIdentityIsMissingOrDifferent(string? incidentId)
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-30T12:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        const string key = "provider_unhealthy:qobuz";
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy, "Qobuz", "Current outage",
            DedupeKey: key), 30, false);
        // Model a persisted key-only snapshot from before incident-ID provenance was introduced.
        var sources = JsonSerializer.Deserialize<NotificationIncidentSnapshot[]>(JsonSerializer.Serialize(new[] {
            new { Key = key, Title = "Qobuz", Body = "Obsolete outage",
                Kind = NotificationKinds.ProviderUnhealthy, IncidentId = incidentId }
        }))!;
        var summary = await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "1 provider needs attention", "Obsolete outage", DedupeKey: "verification_required:api-window:identity",
            EntityType: "public-api", SourceItems: sources), 30, true);
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        var result = await store.RevalidateGeneratedSummaryAsync(row, "worker");
        Assert.True(result.Cancelled);
        Assert.Equal("cancelled", Assert.Single((await store.GetDeliveryStatusAsync()).Items,
            item => item.EntryId == summary.Entry.Id).Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ApiSummaryDoesNotReuseResolvedIncidentWhenProviderFailsAgain(bool reconciled, bool partial)
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        var qobuzRequest = new NotificationRequest(NotificationKinds.VerificationRequired,
            "provider:qobuz", "OLD outage", DedupeKey: "verification_required:qobuz",
            EntityType: "provider", EntityId: "qobuz");
        var tidalRequest = new NotificationRequest(NotificationKinds.ProviderUnhealthy,
            "provider:tidal", "Still unavailable", DedupeKey: "provider_unhealthy:tidal",
            EntityType: "provider", EntityId: "tidal");
        using var producer = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        if (reconciled)
        {
            await store.AddOrCoalesceAsync(qobuzRequest, 30, true);
            if (partial) await store.AddOrCoalesceAsync(tidalRequest, 30, true);
            clock.Now = QuietLocalInstant("2026-11-30T07:00:00");
            var reconcile = typeof(NotificationService).GetMethod("ReconcileHeldApiAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)reconcile.Invoke(producer, null)!;
        }
        else
        {
            await producer.StartAsync(CancellationToken.None);
            try
            {
                await producer.RaiseAsync(qobuzRequest);
                if (partial) await producer.RaiseAsync(tidalRequest);
                for (var i = 0; i < 200; i++)
                {
                    if ((await store.GetAsync()).Count >= (partial ? 2 : 1)) break;
                    await Task.Delay(10);
                }
                // Entries are persisted just before collection; allow the job callback to finish.
                await Task.Delay(100);
                clock.Now = QuietLocalInstant("2026-11-29T23:01:01");
                for (var i = 0; i < 200; i++)
                {
                    if ((await store.GetAsync()).Any(e => e.EntityType == "public-api")) break;
                    await Task.Delay(10);
                }
            }
            finally { await producer.StopAsync(CancellationToken.None); }
        }
        var entries = await store.GetAsync();
        var summary = Assert.Single(entries.Where(e => e.EntityType == "public-api"));
        var original = Assert.Single(entries.Where(e => e.DedupeKey == qobuzRequest.DedupeKey));
        Assert.Contains("OLD outage", summary.Body, StringComparison.Ordinal);
        await store.ApplyWorkAsync(new(null, original.DedupeKey, false, null));
        var replacement = await store.AddOrCoalesceAsync(qobuzRequest with { Body = "NEW outage" }, 30, false);
        Assert.NotEqual(original.Id, replacement.Entry.Id);
        Assert.False((await store.GetAsync()).Single(e => e.Id == original.Id).IsOpen);

        // Reload persisted provenance, then drive the real outbound worker using a fake transport.
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var persistedSummary = (await reopened.GetAsync()).Single(e => e.Id == summary.Id);
        Assert.Equal(original.Id, Assert.Single(persistedSummary.SourceItems!,
            source => source.Key == qobuzRequest.DedupeKey).IncidentId);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00");
        using var worker = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var status = (await reopened.GetDeliveryStatusAsync()).Items.Single(e => e.EntryId == summary.Id).Status;
                if (status is "cancelled" or "delivered") break;
                worker.WakeDelivery();
                await Task.Delay(15);
            }
            var delivery = Assert.Single((await reopened.GetDeliveryStatusAsync()).Items, e => e.EntryId == summary.Id);
            if (!partial)
            {
                Assert.Equal("cancelled", delivery.Status);
                Assert.Empty(_handler.OpenWaRequests);
            }
            else
            {
                Assert.Equal("delivered", delivery.Status);
                var sent = Assert.Single(_handler.OpenWaRequests);
                using var document = JsonDocument.Parse(sent.Body);
                var body = document.RootElement.GetProperty("vars").GetProperty("body").GetString()!;
                Assert.Contains("provider:tidal — Still unavailable", body, StringComparison.Ordinal);
                Assert.DoesNotContain("qobuz", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("OLD outage", body, StringComparison.Ordinal);
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciledApiSummaryIsCancelledWhenAllOriginalsResolveBeforeDelivery()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "provider:qobuz", "Offline", DedupeKey: "verification_required:qobuz",
            EntityType: "provider", EntityId: "qobuz"), 30, true);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        using var producer = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        var reconcile = typeof(NotificationService).GetMethod("ReconcileHeldApiAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)reconcile.Invoke(producer, null)!;
        var summary = Assert.Single((await store.GetAsync()).Where(e =>
            string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("provider:qobuz — Offline", summary.Body, StringComparison.Ordinal);

        await store.ApplyWorkAsync(new(null, "verification_required:qobuz", false, null));
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var cycle = 0; cycle < 6; cycle++)
            {
                worker.WakeDelivery();
                await Task.Delay(60);
            }
            Assert.Empty(_handler.OpenWaRequests);
            Assert.Equal("cancelled", Assert.Single((await store.GetDeliveryStatusAsync()).Items,
                item => item.EntryId == summary.Id).Status);
            Assert.Empty((await store.GetAsync()).Where(e =>
                e.DedupeKey.StartsWith("verification_required:api-held:", StringComparison.Ordinal)
                && e.Id != summary.Id));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciledApiSummaryRebuildsWhenOneOriginalResolvesBeforeDelivery()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "provider:qobuz", "Offline", DedupeKey: "verification_required:qobuz",
            EntityType: "provider", EntityId: "qobuz"), 30, true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy,
            "provider:tidal", "Timed out", DedupeKey: "provider_unhealthy:tidal",
            EntityType: "provider", EntityId: "tidal"), 30, true);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        using var producer = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        var reconcile = typeof(NotificationService).GetMethod("ReconcileHeldApiAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)reconcile.Invoke(producer, null)!;
        var summary = Assert.Single((await store.GetAsync()).Where(e =>
            string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("provider:tidal — Timed out", summary.Body, StringComparison.Ordinal);

        await store.ApplyWorkAsync(new(null, "verification_required:qobuz", false, null));
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            for (var cycle = 0; cycle < 5; cycle++)
            {
                worker.WakeDelivery();
                await Task.Delay(60);
            }

            var sends = _handler.OpenWaRequests.ToArray();
            var grouped = Assert.Single(sends);
            using var document = JsonDocument.Parse(grouped.Body);
            var vars = document.RootElement.GetProperty("vars");
            var body = vars.GetProperty("body").GetString()!;
            Assert.Contains("provider:tidal — Timed out", body, StringComparison.Ordinal);
            Assert.DoesNotContain("provider:qobuz", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Offline", body, StringComparison.Ordinal);
            Assert.DoesNotContain("still need attention", body, StringComparison.Ordinal);
            Assert.Equal(1, body.Split("provider:tidal", StringSplitOptions.None).Length - 1);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GroupedApiSummaryRevalidationIsIdempotentAcrossWorkersAndRestart()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        using var first = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await first.StartAsync(CancellationToken.None);
        try
        {
            await first.RaiseAsync(new(NotificationKinds.VerificationRequired,
                "provider:qobuz", "Offline", DedupeKey: "verification_required:qobuz",
                EntityType: "provider", EntityId: "qobuz"));
            await Task.Delay(300);
            clock.Now = QuietLocalInstant("2026-11-29T23:01:01Z");
            for (var i = 0; i < 200; i++)
            {
                if ((await store.GetAsync()).Any(e => string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase))) break;
                await Task.Delay(10);
            }
            Assert.Contains((await store.GetAsync()), e => string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase));
        }
        finally { await first.StopAsync(CancellationToken.None); }
        await store.ApplyWorkAsync(new(null, "verification_required:qobuz", false, null));
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        using var workerA = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        using var workerB = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await Task.WhenAll(workerA.StartAsync(CancellationToken.None), workerB.StartAsync(CancellationToken.None));
        try
        {
            for (var cycle = 0; cycle < 6; cycle++)
            {
                workerA.WakeDelivery();
                workerB.WakeDelivery();
                await Task.Delay(50);
            }
            Assert.Empty(_handler.OpenWaRequests);
        }
        finally
        {
            await workerA.StopAsync(CancellationToken.None);
            await workerB.StopAsync(CancellationToken.None);
        }

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        using var restarted = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            restarted.WakeDelivery();
            await Task.Delay(250);
            Assert.Empty(_handler.OpenWaRequests);
            Assert.Empty((await reopened.GetAsync()).Where(e =>
                e.DedupeKey.StartsWith("verification_required:api-held:", StringComparison.Ordinal)));
        }
        finally { await restarted.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GroupedApiSummaryRevalidationFaultBeforeCommitRecoversOnRestart()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        using var producer = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await producer.StartAsync(CancellationToken.None);
        try
        {
            await producer.RaiseAsync(new(NotificationKinds.VerificationRequired,
                "provider:qobuz", "Offline", DedupeKey: "verification_required:qobuz",
                EntityType: "provider", EntityId: "qobuz"));
            await producer.RaiseAsync(new(NotificationKinds.ProviderUnhealthy,
                "provider:tidal", "Timed out", DedupeKey: "provider_unhealthy:tidal",
                EntityType: "provider", EntityId: "tidal"));
            await Task.Delay(300);
            clock.Now = QuietLocalInstant("2026-11-29T23:01:01Z");
            for (var i = 0; i < 200; i++)
            {
                if ((await store.GetAsync()).Any(e => string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase))) break;
                await Task.Delay(10);
            }
            Assert.Contains((await store.GetAsync()), e => string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase));
        }
        finally { await producer.StopAsync(CancellationToken.None); }
        await store.ApplyWorkAsync(new(null, "verification_required:qobuz", false, null));
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.True(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow(), markStarted: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RevalidateGeneratedSummaryAsync(row, "worker", CancellationToken.None,
                () => throw new InvalidOperationException("crash before commit")));
        Assert.Empty(_handler.OpenWaRequests);
        Assert.Contains("provider:qobuz",
            Assert.Single((await store.GetDeliveryStatusAsync()).Items, item => item.Status == "processing").PayloadJson,
            StringComparison.Ordinal);

        clock.Now = clock.GetUtcNow().AddMinutes(3);
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        using var worker = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            var sent = Assert.Single(_handler.OpenWaRequests);
            using var document = JsonDocument.Parse(sent.Body);
            var body = document.RootElement.GetProperty("vars").GetProperty("body").GetString()!;
            Assert.Contains("provider:tidal — Timed out", body, StringComparison.Ordinal);
            Assert.DoesNotContain("provider:qobuz", body, StringComparison.Ordinal);
            Assert.DoesNotContain("need attention", body, StringComparison.Ordinal);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietHeldApiReconciliationSendsExactlyOneSummaryAcrossIdleCycles()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy,
            "Tidal unhealthy", "Tidal offline", DedupeKey: "provider_unhealthy:tidal"), 30, true);
        Assert.Equal(2, (await store.GetDeliveryStatusAsync()).Pending);
        Assert.Empty(_handler.OpenWaRequests);

        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            var deliveryRows = (await store.GetDeliveryStatusAsync()).Items.Count;
            for (var cycle = 0; cycle < 8; cycle++)
            {
                worker.WakeDelivery();
                await Task.Delay(60);
            }

            var sends = _handler.OpenWaRequests.ToArray();
            Assert.Single(sends);
            using var document = JsonDocument.Parse(sends[0].Body);
            var root = document.RootElement;
            Assert.Equal("deezspotag_verification_required", root.GetProperty("templateName").GetString());
            var vars = root.GetProperty("vars");
            Assert.Contains("public API provider", vars.GetProperty("title").GetString()!);
            var body = vars.GetProperty("body").GetString()!;
            Assert.Contains("Qobuz needs verification", body, StringComparison.Ordinal);
            Assert.Contains("Tidal unhealthy", body, StringComparison.Ordinal);
            Assert.DoesNotContain("still need attention", body, StringComparison.Ordinal);
            Assert.Equal(1, body.Split("Qobuz needs verification", StringSplitOptions.None).Length - 1);
            Assert.Equal(1, body.Split("Tidal unhealthy", StringSplitOptions.None).Length - 1);
            Assert.Equal(deliveryRows, (await store.GetDeliveryStatusAsync()).Items.Count);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task NonQuietApiAlertsUseNormalDeliveryAndAreNeverReconciled()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-30T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session";
        preferences.OpenWaChatId = "chat";
        preferences.ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("quiet-fixture-key");
        foreach (var channel in preferences.Events.Values) channel.Webhook = true;
        await store.SavePreferencesAsync(preferences);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy,
            "Tidal unhealthy", "Tidal offline", DedupeKey: "provider_unhealthy:tidal"), 30, true);

        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count < 2; i++) await Task.Delay(15);
            var sends = _handler.OpenWaRequests.ToArray();
            Assert.Equal(2, sends.Length);
            foreach (var send in sends)
            {
                using var document = JsonDocument.Parse(send.Body);
                Assert.DoesNotContain("still need attention",
                    document.RootElement.GetProperty("vars").GetProperty("body").GetString()!, StringComparison.Ordinal);
            }

            var status = await store.GetDeliveryStatusAsync();
            Assert.Equal(2, status.Delivered);
            Assert.Equal(2, status.Items.Count);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task QuietHeldApiReconciliationGroupsBySavedDestinationAndIgnoresGeneratedSummaries()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        var second = await store.LoadPreferencesAsync();
        second.OpenWaBaseUrl = "http://192.168.1.20:2785";
        second.OpenWaSessionId = "session-b";
        second.OpenWaChatId = "chat-b";
        second.ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("key-b");
        await store.SavePreferencesAsync(second);
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy,
            "Tidal unhealthy", "Tidal offline", DedupeKey: "provider_unhealthy:tidal"), 30, true);
        await store.AddOrCoalesceAsync(new NotificationRequest(
            NotificationKinds.VerificationRequired, "1 public API provider still need attention",
            "• Nested Qobuz needs verification", NotificationSeverity.Warning,
            "verification_required:api-held:generated", "public-api", "generated", "/Settings"), 30, true);

        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count < 3; i++) await Task.Delay(15);
            await Task.Delay(250);
            var sends = _handler.OpenWaRequests.ToArray();
            // One existing generated summary is still delivered normally; it must never be
            // folded into, or nested by, the two reconciled destination summaries.
            Assert.Equal(3, sends.Length);
            var bodies = sends.Select(send =>
            {
                using var document = JsonDocument.Parse(send.Body);
                return (send, body: document.RootElement.GetProperty("vars").GetProperty("body").GetString()!);
            }).ToArray();
            Assert.Contains(bodies, item => item.body.Contains("Qobuz needs verification", StringComparison.Ordinal)
                && !item.body.Contains("Nested", StringComparison.Ordinal)
                && item.send.Url.Contains("192.168.1.10:2785", StringComparison.Ordinal)
                && item.send.Key == "quiet-fixture-key");
            Assert.Contains(bodies, item => item.body.Contains("Tidal unhealthy", StringComparison.Ordinal)
                && !item.body.Contains("Nested", StringComparison.Ordinal)
                && item.send.Url.Contains("192.168.1.20:2785", StringComparison.Ordinal)
                && item.send.Key == "key-b");
            Assert.Single(bodies.Where(item => item.body.Contains("Nested", StringComparison.Ordinal)));
            Assert.All(bodies, item => Assert.Equal(0,
                item.body.Split("still need attention", StringSplitOptions.None).Length - 1));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciliationIsIdempotentAcrossTwoWorkersAndRestart()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy,
            "Tidal unhealthy", "Tidal offline", DedupeKey: "provider_unhealthy:tidal"), 30, true);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        using var first = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        using var second = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await Task.WhenAll(first.StartAsync(CancellationToken.None), second.StartAsync(CancellationToken.None));
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            for (var cycle = 0; cycle < 5; cycle++)
            {
                first.WakeDelivery();
                second.WakeDelivery();
                await Task.Delay(50);
            }
            Assert.Single(_handler.OpenWaRequests);
        }
        finally
        {
            await first.StopAsync(CancellationToken.None);
            await second.StopAsync(CancellationToken.None);
        }

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        using var restarted = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(250);
            Assert.Single(_handler.OpenWaRequests);
        }
        finally { await restarted.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciliationFaultBeforeCommitLeavesOriginalsForRecovery()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ReconcileHeldApiAsync((_, _, _) => throw new InvalidOperationException("crash before commit")));
        var status = await store.GetDeliveryStatusAsync();
        Assert.Equal(1, status.Pending);
        Assert.Single((await store.GetAsync()).Where(e => e.Kind == NotificationKinds.VerificationRequired
            && !string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase)));

        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            await Task.Delay(200);
            Assert.Single(_handler.OpenWaRequests);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciliationDurableEnqueueSurvivesRestartWithoutDuplicateSummary()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");

        using var producer = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        var reconcile = typeof(NotificationService).GetMethod("ReconcileHeldApiAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)reconcile.Invoke(producer, null)!;
        Assert.Empty(_handler.OpenWaRequests);
        Assert.Single((await store.GetAsync()).Where(e => string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase)));

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        using var worker = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            await Task.Delay(250);
            Assert.Single(_handler.OpenWaRequests);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciliationRechecksResolutionRecoveriesAndNewQuietIncidents()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Tidal needs verification", "Tidal session expired", DedupeKey: "verification_required:tidal"), 30, true);
        await store.ApplyWorkAsync(new(null, "verification_required:tidal", false, null));
        await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderRecovered,
            "Qobuz recovered", "Ready", DedupeKey: "verification_required:qobuz:recovered"), 30, true);

        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            await Task.Delay(200);
            Assert.Single(_handler.OpenWaRequests);
            using (var document = JsonDocument.Parse(_handler.OpenWaRequests.Single().Body))
            {
                var body = document.RootElement.GetProperty("vars").GetProperty("body").GetString()!;
                Assert.Contains("Qobuz needs verification", body, StringComparison.Ordinal);
                Assert.DoesNotContain("Tidal needs verification", body, StringComparison.Ordinal);
                Assert.DoesNotContain("Qobuz recovered", body, StringComparison.Ordinal);
            }

            clock.Now = QuietLocalInstant("2026-11-30T23:00:00Z");
            await store.AddOrCoalesceAsync(new(NotificationKinds.ProviderUnhealthy,
                "Amazon unhealthy", "Amazon offline", DedupeKey: "provider_unhealthy:amazon"), 30, true);
            clock.Now = QuietLocalInstant("2026-12-01T07:00:00Z");
            worker.WakeDelivery();
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count < 2; i++) await Task.Delay(15);
            var sends = _handler.OpenWaRequests.ToArray();
            Assert.Equal(2, sends.Length);
            using var second = JsonDocument.Parse(sends[1].Body);
            var secondBody = second.RootElement.GetProperty("vars").GetProperty("body").GetString()!;
            Assert.Contains("Amazon unhealthy", secondBody, StringComparison.Ordinal);
            Assert.DoesNotContain("Qobuz needs verification", secondBody, StringComparison.Ordinal);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconciliationLeavesAttemptedAndPartiallyAcceptedRetriesInNormalPath()
    {
        var clock = new OutageClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = await QuietStoreAsync(clock, openWa: true);
        await store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Qobuz needs verification", "Qobuz session expired", DedupeKey: "verification_required:qobuz"), 30, true);
        clock.Now = QuietLocalInstant("2026-11-30T07:00:00Z");
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.True(await store.RecordSendStartedAsync(row.Id, "worker", clock.GetUtcNow()));
        await store.RecordWebhookAttemptAsync(row.Id, false, TimeSpan.Zero, "worker", clock: clock, duplicateRisk: true);

        using var worker = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _handler.OpenWaRequests.Count == 0; i++) await Task.Delay(15);
            await Task.Delay(200);
            Assert.Single(_handler.OpenWaRequests);
            using var document = JsonDocument.Parse(_handler.OpenWaRequests.Single().Body);
            var vars = document.RootElement.GetProperty("vars");
            Assert.Contains("Qobuz needs verification", vars.GetProperty("title").GetString()!, StringComparison.Ordinal);
            Assert.Contains("Qobuz session expired", vars.GetProperty("body").GetString()!, StringComparison.Ordinal);
            Assert.DoesNotContain("still need attention", vars.GetProperty("body").GetString()!, StringComparison.Ordinal);
            Assert.Equal(1, (await store.GetDeliveryStatusAsync()).Items.Count);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task PendingDeliverySurvivesRestartAndIsDeliveredByANewService()
    {
        await EnableWebhookAsync();
        await _store.AddOrCoalesceAsync(
            new NotificationRequest(NotificationKinds.DownloadFailed, "Before restart", "Body", DedupeKey: "outbox:restart"),
            30,
            webhookRequested: true);

        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && (await _store.GetDeliveryStatusAsync()).Delivered == 0; i++)
            {
                await Task.Delay(10);
            }

            Assert.Equal(1, (await _store.GetDeliveryStatusAsync()).Delivered);
            Assert.False((await _store.GetPendingWebhooksAsync()).Any());
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ClaimingADeliveryIsExclusiveUntilItsLeaseExpires()
    {
        await EnableWebhookAsync();
        await _store.AddOrCoalesceAsync(new NotificationRequest(NotificationKinds.DownloadFailed, "A", "B", DedupeKey: "claim:a"), 30, true);
        await _store.AddOrCoalesceAsync(new NotificationRequest(NotificationKinds.DownloadFailed, "C", "D", DedupeKey: "claim:b"), 30, true);

        var first = await _store.ClaimDeliveriesAsync(8, TimeSpan.FromMinutes(2), "worker-a");
        var second = await _store.ClaimDeliveriesAsync(8, TimeSpan.FromMinutes(2), "worker-b");

        Assert.Equal(2, first.Count);
        Assert.Empty(second);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(_root, "notifications", "notifications.db"),
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_deliveries SET lease_until_utc = @past;";
            command.Parameters.AddWithValue("@past", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(2, (await _store.ClaimDeliveriesAsync(8, TimeSpan.FromMinutes(2), "worker-b")).Count);
    }

    [Fact]
    public async Task ExhaustedDeliveryIsDeadLetteredAndCanBeRetriedOnce()
    {
        await EnableWebhookAsync();
        var added = await _store.AddOrCoalesceAsync(
            new NotificationRequest(NotificationKinds.DownloadFailed, "Dead", "Body", DedupeKey: "outbox:dead"),
            30,
            webhookRequested: true);

        await _store.RecordWebhookAttemptAsync(added.Entry.Id, false, TimeSpan.FromSeconds(2));
        await _store.RecordWebhookAttemptAsync(added.Entry.Id, false, TimeSpan.FromSeconds(10));
        await _store.RecordWebhookAttemptAsync(added.Entry.Id, false, null);

        Assert.Equal(1, (await _store.GetDeliveryStatusAsync()).Dead);
        Assert.Empty(await _store.GetPendingWebhooksAsync());
        Assert.True(await _store.RetryDeliveryAsync(added.Entry.Id));
        Assert.False(await _store.RetryDeliveryAsync(added.Entry.Id));
        Assert.Single(await _store.GetPendingWebhooksAsync());
    }

    [Fact]
    public async Task UnsignalledJobsAreRecoveredByANewServiceInstance()
    {
        var store = _store;
        var service = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance);
        await service.RaiseAsync(new NotificationRequest(NotificationKinds.RunCompleted, "Queued", "Body", DedupeKey: "job:recovery"));
        service.Dispose();

        using var restarted = CreateService();
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && _listener.SendCount == 0; i++)
            {
                await Task.Delay(10);
            }

            Assert.Equal(1, _listener.SendCount);
            Assert.Single(await store.GetAsync());
        }
        finally { await restarted.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task OpenWaUsesFrozenDestinationKeyAndPayloadAcrossRotation()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "test/session";
        preferences.OpenWaChatId = "test-chat";
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("original-key");
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        await _store.SavePreferencesAsync(preferences);
        var entry = await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test title",
            new string('x', 5000), DedupeKey: "openwa-multipart"), 30, true);
        preferences.OpenWaBaseUrl = "http://192.168.1.11:2785";
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("rotated-key");
        await _store.SavePreferencesAsync(preferences);

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        using var service = new NotificationService(reopened, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            var status = await WaitForDeliveryAsync(reopened, state => state.Delivered == 1);
            Assert.Equal(2, Assert.Single(status.Items).AcceptedParts);
            var sends = _handler.OpenWaRequests.ToArray();
            Assert.Equal(2, sends.Length);
            for (var i = 0; i < sends.Length; i++)
            {
                var request = sends[i];
                Assert.Equal("original-key", request.Key);
                Assert.Equal("http://192.168.1.10:2785/api/sessions/test%2Fsession/messages/send-template", request.Url);
                Assert.Equal($"{entry.Entry.Id}-{i + 1}", request.IdempotencyKey);
                using var body = JsonDocument.Parse(request.Body);
                Assert.Equal("test-chat", body.RootElement.GetProperty("chatId").GetString());
                Assert.Equal("deezspotag_download_failed", body.RootElement.GetProperty("templateName").GetString());
                var vars = body.RootElement.GetProperty("vars");
                Assert.Equal($"Test title [{i + 1}/2]", vars.GetProperty("title").GetString());
                Assert.Equal(new string('x', i == 0 ? 3500 : 1500), vars.GetProperty("body").GetString());
                Assert.False(body.RootElement.GetProperty("linkPreview").GetBoolean());
            }
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task OpenWaPreviouslyQueuedTextDeliveryKeepsItsEndpointAndPayload()
    {
        var entry = await QueueOpenWaConflictTestAsync(_store);
        const string legacyUrl = "http://192.168.1.10:2785/api/sessions/session/messages/send-text";
        const string legacyPayload = """{"chatId":"test-chat","text":"*Test* Body"}""";
        var preferences = await _store.LoadPreferencesAsync();
        var destination = new NotificationStore.BoundDestination(legacyUrl, NotificationTransportProvider.OpenWa,
            preferences.ProtectedOpenWaApiKey, preferences.ConfigurationRevision);
        var protectedDestination = _store.ProtectOpenWaApiKey(JsonSerializer.Serialize(destination));
        await using (var connection = new SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_deliveries SET protected_destination = @destination, payload_json = @payload WHERE id = @id;";
            command.Parameters.AddWithValue("@destination", protectedDestination);
            command.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(new[] { legacyPayload }));
            command.Parameters.AddWithValue("@id", entry.Entry.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForDeliveryAsync(_store, state => state.Delivered == 1);
            var sent = Assert.Single(_handler.OpenWaRequests);
            Assert.Equal(legacyUrl, sent.Url);
            Assert.Equal(legacyPayload, sent.Body);
            Assert.Equal($"{entry.Entry.Id}-1", sent.IdempotencyKey);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void TransientRetryPersistsBeyondLegacyBudgetButDoesNotExceedTheDeadline()
    {
        var start = DateTimeOffset.UnixEpoch;
        var failure = new NotificationSendResult(NotificationSendOutcome.TransientFailure, 503);
        Assert.Equal(TimeSpan.FromSeconds(5), NotificationService.ResolveRetryDelay(0, start, start, failure, 0));
        Assert.Equal(TimeSpan.FromMinutes(5), NotificationService.ResolveRetryDelay(12, start, start.AddHours(8), failure, 0.9));
        Assert.Equal(TimeSpan.FromSeconds(45), NotificationService.ResolveRetryDelay(0, start, start,
            failure with { RetryAfter = TimeSpan.FromSeconds(45) }, 0));
        Assert.Null(NotificationService.ResolveRetryDelay(12, start, start.AddHours(24), failure, 0));
        Assert.Null(NotificationService.ResolveRetryDelay(0, start, start,
            new(NotificationSendOutcome.Uncertain, Hold: true), 0));
    }

    [Fact]
    public async Task OpenWaResponseLossReusesSameRequestAfterRestartAndHoldsUnknownOutcome()
    {
        var preferences = new NotificationPreferences
        {
            Provider = NotificationTransportProvider.OpenWa,
            OpenWaBaseUrl = "http://192.168.1.10:2785",
            OpenWaSessionId = "session",
            OpenWaChatId = "test-chat",
            ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("test-key")
        };
        await _store.SavePreferencesAsync(preferences);
        var entry = await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
        _handler.SimulateLostThenUnknown = true;
        using (var first = CreateService())
        {
            await first.StartAsync(CancellationToken.None);
            try
            {
                var status = await WaitForDeliveryAsync(_store, state => state.Failed == 1);
                Assert.True(Assert.Single(status.Items).DuplicateRisk);
                Assert.True(Assert.Single(status.Items).NextAttemptUtc > DateTimeOffset.UtcNow);
            }
            finally { await first.StopAsync(CancellationToken.None); }
        }
        await using (var connection = new SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_deliveries SET next_attempt_utc = @past WHERE id = @id;";
            command.Parameters.AddWithValue("@past", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
            command.Parameters.AddWithValue("@id", entry.Entry.Id);
            await command.ExecuteNonQueryAsync();
        }
        using var second = CreateService();
        await second.StartAsync(CancellationToken.None);
        try
        {
            var status = await WaitForDeliveryAsync(_store, state => state.Dead == 1);
            Assert.Equal(0, status.Delivered);
            var sends = _handler.OpenWaRequests.ToArray();
            Assert.Equal(2, sends.Length);
            Assert.Equal(sends[0], sends[1]);
            Assert.False(await _store.RetryDeliveryAsync(entry.Entry.Id));
        }
        finally { await second.StopAsync(CancellationToken.None); }
        Assert.True(await _store.RetryDeliveryAsync(entry.Entry.Id, confirmDuplicateRisk: true));
    }

    [Fact]
    public async Task OpenWaDocumentedInProgressRetriesIdenticalRequestAfterRetryAfter()
    {
        var clock = new OutageClock(DateTimeOffset.UtcNow);
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var entry = await QueueOpenWaConflictTestAsync(store);
        _handler.FirstOpenWaConflict = """{"statusCode":409,"code":"IDEMPOTENCY_KEY_IN_PROGRESS","retryAfterSeconds":45}""";
        using var service = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            var pending = Assert.Single((await WaitForDeliveryAsync(store, status => status.Failed == 1)).Items);
            Assert.Equal(TimeSpan.FromSeconds(45), pending.NextAttemptUtc - clock.GetUtcNow());
            Assert.True(pending.DuplicateRisk);
            clock.Now = pending.NextAttemptUtc;
            service.WakeDelivery();
            var sent = Assert.Single((await WaitForDeliveryAsync(store, status => status.Delivered == 1)).Items);
            Assert.Equal(entry.Entry.Id, sent.EntryId);
            var attempts = _handler.OpenWaRequests.ToArray();
            Assert.Equal(2, attempts.Length);
            Assert.Equal(attempts[0], attempts[1]);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData("""{"statusCode":409,"message":"The message may or may not have been sent"}""")]
    [InlineData("""{"statusCode":409,"code":"UNRECOGNIZED_CONFLICT"}""")]
    [InlineData("not-json")]
    public async Task AmbiguousFirstOpenWaConflictRequiresExplicitDuplicateRiskConfirmation(string body)
    {
        var entry = await QueueOpenWaConflictTestAsync(_store);
        _handler.FirstOpenWaConflict = body;
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            var held = Assert.Single((await WaitForDeliveryAsync(_store, status => status.Dead == 1)).Items);
            Assert.True(held.DuplicateRisk);
            Assert.Equal(409, held.LastHttpStatus);
            Assert.False(await _store.RetryDeliveryAsync(entry.Entry.Id));
            Assert.Single(_handler.OpenWaRequests);
        }
        finally { await service.StopAsync(CancellationToken.None); }
        Assert.True(await _store.RetryDeliveryAsync(entry.Entry.Id, confirmDuplicateRisk: true));
    }

    private static async Task<NotificationStore.AddResult> QueueOpenWaConflictTestAsync(NotificationStore store)
    {
        await store.SavePreferencesAsync(new NotificationPreferences
        {
            Provider = NotificationTransportProvider.OpenWa,
            OpenWaBaseUrl = "http://192.168.1.10:2785",
            OpenWaSessionId = "session",
            OpenWaChatId = "test-chat",
            ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("test-key")
        });
        return await store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
    }

    [Fact]
    public async Task LongOutageResumesAfterRestartWithoutWaitingForWallClock()
    {
        var clock = new OutageClock(DateTimeOffset.UtcNow);
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.WebhookUrl = "http://192.168.1.10/notify";
        await store.SavePreferencesAsync(prefs);
        await store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
        _handler.Unavailable = true;
        using var initial = new NotificationService(store, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await initial.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                var state = await WaitForDeliveryAsync(store,
                    status => status.Failed == 1 && status.Items[0].Attempts == attempt);
                var row = Assert.Single(state.Items);
                Assert.Equal(503, row.LastHttpStatus);
                Assert.InRange(row.NextAttemptUtc - clock.GetUtcNow(), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
                if (attempt < 6)
                {
                    clock.Now = row.NextAttemptUtc.AddSeconds(1);
                    initial.WakeDelivery();
                }
            }
        }
        finally { await initial.StopAsync(CancellationToken.None); }

        clock.Now = clock.GetUtcNow().AddHours(12);
        _handler.Unavailable = false;
        var resumedStore = new NotificationStore(new StubEnvironment(_root),
            NullLogger<NotificationStore>.Instance, clock: clock);
        using var resumed = new NotificationService(resumedStore, new HandlerFactory(_handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await resumed.StartAsync(CancellationToken.None);
        try
        {
            var state = await WaitForDeliveryAsync(resumedStore, status => status.Delivered == 1);
            Assert.Equal(7, Assert.Single(state.Items).Attempts);
        }
        finally { await resumed.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EnabledOutboundWithoutDestinationIsHeldNotSilentlyDiscarded()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        await _store.SavePreferencesAsync(preferences);
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"));
            var status = await WaitForDeliveryAsync(_store, state => state.Dead == 1);
            var row = Assert.Single(status.Items);
            Assert.Contains("destination", row.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Null(_handler.LastIdempotencyKey);
            Assert.Single(await _store.GetAsync());
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task IndependentStoresCannotClaimTheSameDelivery()
    {
        await EnableWebhookAsync();
        await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
        var other = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        await other.LoadPreferencesAsync();
        var claims = await Task.WhenAll(
            Task.Run(() => _store.ClaimDeliveriesAsync(1, TimeSpan.FromMinutes(1), "worker-one")),
            Task.Run(() => other.ClaimDeliveriesAsync(1, TimeSpan.FromMinutes(1), "worker-two")));
        Assert.Single(claims.SelectMany(rows => rows));
    }

    private static async Task<NotificationStore.DeliveryStatus> WaitForDeliveryAsync(
        NotificationStore store, Func<NotificationStore.DeliveryStatus, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = await store.GetDeliveryStatusAsync();
            if (predicate(status))
                return status;
            await Task.Delay(15, timeout.Token);
        }
    }

    private NotificationService CreateService()
        => new(_store, new HandlerFactory(_handler), _listener, NullLogger<NotificationService>.Instance);

    private async Task EnableWebhookAsync()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify";
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        await _store.SavePreferencesAsync(preferences);
    }

    private sealed class RecordingListener : IDeezSpoTagListener
    {
        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);
        public void Send(string eventName, object? data = null) => Interlocked.Increment(ref _sendCount);
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? LastIdempotencyKey { get; private set; }
        public bool SimulateLostThenUnknown { get; set; }
        public string? FirstOpenWaConflict { get; set; }
        public bool Unavailable { get; set; }
        public Func<Task>? AfterOpenWaRequest { get; set; }
        public ConcurrentQueue<(string Url, string Key, string? IdempotencyKey, string Body)> OpenWaRequests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unavailable)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (request.Headers.TryGetValues("Idempotency-Key", out var values))
            {
                LastIdempotencyKey = values.FirstOrDefault();
            }

            if (request.Headers.TryGetValues("X-API-Key", out var keys))
            {
                OpenWaRequests.Enqueue((request.RequestUri!.AbsoluteUri, keys.Single(), LastIdempotencyKey,
                    await request.Content!.ReadAsStringAsync(cancellationToken)));
                if (AfterOpenWaRequest is { } after) await after();
                if (OpenWaRequests.Count == 1 && FirstOpenWaConflict is { } conflict)
                    return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(conflict) };
                if (SimulateLostThenUnknown)
                {
                    if (OpenWaRequests.Count == 1)
                        throw new HttpRequestException("Simulated response loss");
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("""{"error":{"code":"IDEMPOTENCY_OUTCOME_UNKNOWN"}}""")
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"messageId":"fake-id"}}""") };
        }
    }

    [Fact]
    public async Task OpenWaAuthenticationFailureIsPermanent()
    {
        var sender = new NotificationWebhookSender(
            new HandlerFactory(new FixedStatusHandler(HttpStatusCode.Unauthorized)),
            NullLogger.Instance);
        var result = await sender.PostAsync(
            "http://192.168.1.10:2785/api/sessions/session/messages/send-template",
            "{}", "delivery-1", CancellationToken.None, "secret-key");
        Assert.Equal(NotificationSendOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(401, result.HttpStatus);
        Assert.Contains("refused authentication", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppriseHttp424StaysPermanentAndDistinct()
    {
        var sender = new NotificationWebhookSender(
            new HandlerFactory(new FixedStatusHandler((HttpStatusCode)424)),
            NullLogger.Instance);
        var result = await sender.PostAsync(
            "http://192.168.1.10/notify", "{}", null, CancellationToken.None);
        Assert.Equal(NotificationSendOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(424, result.HttpStatus);
        Assert.Contains("HTTP 424", result.Reason, StringComparison.Ordinal);
    }

    private sealed class FixedStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
    }

    private sealed class OutageClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public DateTimeOffset Now { set => Interlocked.Exchange(ref _ticks, value.UtcTicks); }
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }

    private sealed class StubEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public string? AppDataRoot { get; }
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
        public string ApplicationName { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
        public string ContentRootPath { get; set; }
        public string EnvironmentName { get; set; }

        public StubEnvironment(string root)
        {
            AppDataRoot = root;
            ContentRootPath = root;
            WebRootPath = root;
            EnvironmentName = "Test";
            ApplicationName = "DeezSpoTag.Tests";
            ContentRootFileProvider = new NullFileProvider();
            WebRootFileProvider = new NullFileProvider();
        }
    }
}
