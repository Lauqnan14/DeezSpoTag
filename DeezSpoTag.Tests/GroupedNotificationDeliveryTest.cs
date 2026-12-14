using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// End-to-end coverage for grouped outbound summaries: producers -> durable jobs -> entries ->
/// outbox -> OpenWA payloads. No real message is sent; all transports are fakes.
/// </summary>
public sealed class GroupedNotificationDeliveryTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "grouped-notifications-" + Guid.NewGuid().ToString("N"));
    private readonly NotificationStore _store;
    private readonly RecordingHandler _http = new();

    public GroupedNotificationDeliveryTest()
    {
        Directory.CreateDirectory(_root);
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task DownloadFailuresProduceOneOutboundSummaryAndKeepIndividualSidebarRecords()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/outbox";
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.DownloadFailed,
                "One Dance", "Queued uuid one")
            {
                DedupeKey = "download_failed:uuid-one",
                SuppressOutbound = true
            });
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.DownloadFailed,
                "Passionfruit", "Queued uuid two")
            {
                DedupeKey = "download_failed:uuid-two",
                SuppressOutbound = true
            });
            for (var i = 0; i < 100 && (await _store.GetAsync()).Count < 2; i++) await Task.Delay(10);

            await service.RaiseGroupedAsync(new NotificationRequest(
                NotificationKinds.DownloadFailed,
                "2 downloads failed",
                "• One Dance — not found\n• Passionfruit — source unavailable",
                NotificationSeverity.Warning,
                "download_failed:workload:run-1",
                "workload",
                "run-1"),
                ["download_failed:uuid-one", "download_failed:uuid-two"]);

            for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e =>
                     e.DedupeKey == "download_failed:workload:run-1" && e.WebhookPending); i++)
                await Task.Delay(10);

            var entries = await _store.GetAsync();
            var summary = Assert.Single(entries, e => e.DedupeKey == "download_failed:workload:run-1");
            Assert.Contains("One Dance", summary.Body);
            Assert.Contains("Passionfruit", summary.Body);
            Assert.Equal(3, entries.Count);
            var deliveries = await _store.GetDeliveryStatusAsync();
            Assert.True(deliveries.Items.Count >= 1);
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var sent = Assert.Single(_http.Bodies);
            Assert.Contains("deezspotag_download_failed", sent, StringComparison.Ordinal);
            Assert.Contains("One Dance", sent, StringComparison.Ordinal);
            Assert.Contains("Passionfruit", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("Queued uuid one", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void ProducersUseStableGroupedIdentities()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var download = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Services", "DownloadOrchestrationService.cs"));
        Assert.Contains("RaiseGroupedAsync", download, StringComparison.Ordinal);
        Assert.Contains("download_failed:workload:", download, StringComparison.Ordinal);
        var watchlist = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        Assert.Contains("RaiseGroupedAsync", watchlist, StringComparison.Ordinal);
        Assert.Contains("run_completed:{summary.Id}", watchlist, StringComparison.Ordinal);
        Assert.Contains("GetRaisedKeysAsync", watchlist, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepeatedGroupedSummaryKeepsOneDurableEntry()
    {
        using var service = NewService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            var request = new NotificationRequest(
                NotificationKinds.DownloadFailed, "1 failed", "• One — reason",
                NotificationSeverity.Warning, "download_failed:workload:same", "workload", "same");
            await service.RaiseGroupedAsync(request, []);
            await service.RaiseGroupedAsync(request, []);
            for (var i = 0; i < 100 && (await _store.GetAsync()).Count == 0; i++) await Task.Delay(10);
            await Task.Delay(300);
            Assert.Single((await _store.GetAsync()).Where(e => e.DedupeKey == "download_failed:workload:same"));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ApiFailuresWaitSixtySecondsAndSendOnlyOneSummary(bool inApp, bool restart)
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.Provider = NotificationTransportProvider.OpenWa;
        prefs.OpenWaBaseUrl = "http://192.168.1.10:2785";
        prefs.OpenWaSessionId = "session-1"; prefs.OpenWaChatId = "chat-1";
        prefs.ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("fixture-key");
        prefs.QuietHours.Enabled = false;
        foreach (var kind in new[] { NotificationKinds.ProviderUnhealthy, NotificationKinds.VerificationRequired,
                     NotificationKinds.ProviderRecovered })
        { prefs.Events[kind].Webhook = true; prefs.Events[kind].InApp = inApp; }
        await store.SavePreferencesAsync(prefs);
        using var first = new NotificationService(store, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, clock);
        await first.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = first;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.ProviderUnhealthy,
                "Qobuz offline", "Qobuz failed") { DedupeKey = "provider_unhealthy:qobuz" });
            await first.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, "Tidal offline", "Tidal failed",
                DedupeKey: "provider_unhealthy:tidal"));
            for (var i = 0; i < 200 && (await store.GetRaisedKeysAsync(
                     [NotificationKinds.ProviderUnhealthy], DateTimeOffset.MinValue, clock.GetUtcNow())).Count < 2; i++)
                await Task.Delay(10);
            Assert.Equal(2, (await store.GetRaisedKeysAsync(
                [NotificationKinds.ProviderUnhealthy], DateTimeOffset.MinValue, clock.GetUtcNow())).Count);
            Assert.Equal(inApp ? 2 : 0, (await store.GetAsync()).Count);
            await Task.Delay(150);
            Assert.Empty(_http.Bodies);
            Assert.Empty((await store.GetDeliveryStatusAsync()).Items);
            clock.Advance(TimeSpan.FromSeconds(59));
            await Task.Delay(250);
            Assert.Empty(_http.Bodies);
        }
        catch { await first.StopAsync(CancellationToken.None); throw; }
        finally { if (restart) await first.StopAsync(CancellationToken.None); }
        var reopened = restart ? new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock) : store;
        using var second = new NotificationService(reopened, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, clock);
        if (restart) await second.StartAsync(CancellationToken.None);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            for (var i = 0; i < 400 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var payload = Assert.Single(_http.Bodies);
            Assert.Contains("Qobuz failed", payload, StringComparison.Ordinal);
            Assert.Contains("Tidal failed", payload, StringComparison.Ordinal);
            for (var i = 0; i < 4; i++) { first.WakeDelivery(); second.WakeDelivery(); await Task.Delay(60); }
            Assert.Single(_http.Bodies);
            foreach (var delivery in (await reopened.GetDeliveryStatusAsync()).Items)
                Assert.Equal("public-api", (await reopened.GetEntryAsync(delivery.EntryId))!.EntityType);
        }
        finally { await first.StopAsync(CancellationToken.None); if (restart) await second.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolvedApiWarningsGroupRecoveryWithoutIndividualMessages(bool warningSent)
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.Provider = NotificationTransportProvider.OpenWa;
        prefs.OpenWaBaseUrl = "http://192.168.1.10:2785";
        prefs.OpenWaSessionId = "session-1"; prefs.OpenWaChatId = "chat-1";
        prefs.ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("fixture-key");
        prefs.QuietHours.Enabled = false;
        foreach (var kind in new[] { NotificationKinds.ProviderUnhealthy, NotificationKinds.VerificationRequired,
                     NotificationKinds.ProviderRecovered }) prefs.Events[kind].Webhook = true;
        await store.SavePreferencesAsync(prefs);
        using var service = new NotificationService(store, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            foreach (var provider in new[] { "qobuz", "tidal" })
                await service.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, provider + " offline", "Offline",
                    DedupeKey: "provider_unhealthy:" + provider));
            for (var i = 0; i < 200 && (await store.GetAsync()).Count < 2; i++) await Task.Delay(10);
            if (warningSent)
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                for (var i = 0; i < 400 && (await store.GetDeliveryStatusAsync()).Delivered < 1; i++) await Task.Delay(10);
                Assert.Single(_http.Bodies);
            }
            foreach (var provider in new[] { "qobuz", "tidal" })
                await service.ResolveAsync("provider_unhealthy:" + provider, false, provider + " recovered", "Online");
            for (var i = 0; i < 200 && (await store.GetAsync()).Count(e => e.Kind == NotificationKinds.ProviderRecovered) < 2; i++)
                await Task.Delay(10);
            Assert.Equal(warningSent ? 1 : 0, _http.Bodies.Count);
            clock.Advance(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 200 && !(await store.GetAsync()).Any(e => e.Kind == NotificationKinds.ProviderRecovered && e.EntityType == "public-api"); i++)
                await Task.Delay(10);
            if (warningSent)
            {
                for (var i = 0; i < 200 && _http.Bodies.Count < 2; i++) await Task.Delay(10);
                Assert.Equal(2, _http.Bodies.Count);
                var payload = _http.Bodies.Last();
                Assert.Contains("qobuz recovered", payload, StringComparison.Ordinal);
                Assert.Contains("tidal recovered", payload, StringComparison.Ordinal);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                for (var i = 0; i < 200 && !(await store.GetAsync()).Any(e => e.Kind == NotificationKinds.VerificationRequired && e.EntityType == "public-api"); i++)
                    await Task.Delay(10);
                await Task.Delay(250);
                Assert.Empty(_http.Bodies);
            }
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnacceptedApiWarningDoesNotProduceOutboundRecovery(bool attempted)
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.WebhookUrl = "http://192.168.1.10/outbox";
        prefs.QuietHours.Enabled = false;
        foreach (var kind in new[] { NotificationKinds.ProviderUnhealthy, NotificationKinds.VerificationRequired,
                     NotificationKinds.ProviderRecovered }) prefs.Events[kind].Webhook = true;
        await store.SavePreferencesAsync(prefs);
        await store.ApplyWorkAsync(new(new(NotificationKinds.ProviderUnhealthy, "Qobuz offline", "Offline",
            DedupeKey: "provider_unhealthy:qobuz"), null, false, null));
        clock.Advance(TimeSpan.FromSeconds(60));
        await ApplyNextApiSummaryAsync(store);
        if (attempted)
        {
            var warning = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "warning"));
            Assert.True(await store.RecordSendStartedAsync(warning.Id, "warning", clock.GetUtcNow()));
            await store.RecordWebhookAttemptAsync(warning.Id, false, TimeSpan.FromHours(1), "warning",
                "Provider rejected the warning", clock, duplicateRisk: true);
        }
        await store.ApplyWorkAsync(new(null, "provider_unhealthy:qobuz", false,
            new(NotificationKinds.ProviderRecovered, "Qobuz recovered", "Online", DedupeKey: "qobuz:recovered")));
        clock.Advance(TimeSpan.FromSeconds(5));
        await ApplyNextApiSummaryAsync(store);
        Assert.DoesNotContain((await store.GetDeliveryStatusAsync()).Items, delivery => delivery.Kind == NotificationKinds.ProviderRecovered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverySummaryExcludesProviderThatFailsAgainBeforeDelivery(bool partial)
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.WebhookUrl = "http://192.168.1.10/outbox";
        prefs.QuietHours.Enabled = false;
        foreach (var kind in new[] { NotificationKinds.ProviderUnhealthy, NotificationKinds.VerificationRequired,
                     NotificationKinds.ProviderRecovered }) prefs.Events[kind].Webhook = true;
        await store.SavePreferencesAsync(prefs);
        var providers = partial ? new[] { "qobuz", "tidal" } : new[] { "qobuz" };
        foreach (var provider in providers)
            await store.ApplyWorkAsync(new(new(NotificationKinds.ProviderUnhealthy, provider + " offline", "Offline",
                DedupeKey: "provider_unhealthy:" + provider), null, false, null));
        clock.Advance(TimeSpan.FromSeconds(60));
        await ApplyNextApiSummaryAsync(store);
        var warning = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "warning"));
        Assert.True(await store.RecordSendStartedAsync(warning.Id, "warning", clock.GetUtcNow()));
        await store.RecordWebhookAttemptAsync(warning.Id, true, null, "warning", clock: clock);
        foreach (var provider in providers)
        {
            var resolve = new NotificationService.NotificationWork(null, "provider_unhealthy:" + provider, false,
                new(NotificationKinds.ProviderRecovered, provider + " recovered", "Online", DedupeKey: provider + ":recovered"));
            Assert.NotNull(await store.ApplyWorkAsync(resolve));
            Assert.Null(await store.ApplyWorkAsync(resolve));
        }
        clock.Advance(TimeSpan.FromSeconds(5));
        await ApplyNextApiSummaryAsync(store);
        await store.ApplyWorkAsync(new(new(NotificationKinds.ProviderUnhealthy, "qobuz offline again", "Offline again",
            DedupeKey: "provider_unhealthy:qobuz"), null, false, null));
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        Assert.Null(await reopened.ApplyWorkAsync(new(null, "provider_unhealthy:tidal", false,
            new(NotificationKinds.ProviderRecovered, "Repeated recovery", "Online", DedupeKey: "tidal:recovered"))));
        var row = Assert.Single(await reopened.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "recovery"));
        Assert.Equal(NotificationKinds.ProviderRecovered, row.Kind);
        var result = await reopened.RevalidateGeneratedSummaryAsync(row, "recovery");
        Assert.Equal(!partial, result.Cancelled);
        if (partial)
        {
            Assert.NotNull(result.PayloadJson);
            Assert.Contains("tidal recovered", result.PayloadJson!, StringComparison.Ordinal);
            Assert.DoesNotContain("qobuz recovered", result.PayloadJson!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RecoveryWithoutAnOriginalWarningCannotCreateOutboundDelivery()
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.WebhookUrl = "http://192.168.1.10/outbox";
        prefs.QuietHours.Enabled = false;
        prefs.Events[NotificationKinds.ProviderRecovered].Webhook = true;
        await store.SavePreferencesAsync(prefs);
        await store.ApplyWorkAsync(new(new(NotificationKinds.ProviderRecovered, "Qobuz online", "Online",
            DedupeKey: "unlinked-recovery"), null, false, null));
        clock.Advance(TimeSpan.FromSeconds(5));
        await ApplyNextApiSummaryAsync(store);
        Assert.Empty((await store.GetDeliveryStatusAsync()).Items);
    }

    [Fact]
    public async Task HealthAlertsAreGatedByVerifiedSessionAtJobApplicationButVerificationRequiredBypasses()
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var eligible = false;
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance,
            clock: clock, publicApiSessionEligibility: (_, _) => Task.FromResult(eligible));
        await store.SavePreferencesAsync(NotificationPreferences.CreateDefault());

        Assert.Null(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.ProviderUnhealthy, "Amazon provider offline", "Provider is unavailable.",
            NotificationSeverity.Warning, "provider_unhealthy:amazon:zarz-amzn", "provider", "zarz-amzn",
            Platform: "amazon"), null, false, null)));
        Assert.Empty(await store.GetAsync());

        Assert.NotNull(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.VerificationRequired, "Amazon public API needs verification", "Verify the session.",
            NotificationSeverity.ActionRequired, "verification_required:amazon", "platform", "amazon"), null, false, null)));
        Assert.Equal(NotificationKinds.VerificationRequired, Assert.Single(await store.GetAsync()).Kind);

        eligible = true;
        Assert.NotNull(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.ProviderUnhealthy, "Tidal provider offline", "Provider is unavailable.",
            NotificationSeverity.Warning, "provider_unhealthy:tidal:zarz-tidal", "provider", "zarz-tidal",
            Platform: "tidal"), null, false, null)));
    }

    [Fact]
    public async Task GeneratedSummaryRevalidationExcludesProvidersWhoseSessionExpired()
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "amazon", "qobuz" };
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance,
            clock: clock,
            publicApiSessionEligibility: (slug, _) => Task.FromResult(eligible.Contains(slug)));
        var prefs = NotificationPreferences.CreateDefault();
        prefs.WebhookUrl = "http://192.168.1.10/outbox";
        prefs.QuietHours.Enabled = false;
        prefs.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        await store.SavePreferencesAsync(prefs);

        foreach (var (platform, providerId) in new[] { ("amazon", "zarz-amzn"), ("qobuz", "zarz-qbz") })
        {
            Assert.NotNull(await store.ApplyWorkAsync(new(new NotificationRequest(
                NotificationKinds.ProviderUnhealthy, $"{platform} provider offline", $"{platform} fixture body",
                NotificationSeverity.Warning, $"provider_unhealthy:{platform}:{providerId}", "provider", providerId,
                Platform: platform), null, false, null)));
        }
        clock.Advance(TimeSpan.FromSeconds(60));
        await ApplyNextApiSummaryAsync(store);

        eligible.Remove("amazon");
        var row = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        var result = await store.RevalidateGeneratedSummaryAsync(row, "worker");
        Assert.False(result.Cancelled);
        Assert.NotNull(result.PayloadJson);
        Assert.Contains("qobuz fixture body", result.PayloadJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("amazon fixture body", result.PayloadJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrivateDownloadModeSuppressesHealthAlertsAtJobApplicationWhileVerificationAndUnrelatedBypass()
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        // Deezer is selected, but the saved private login is the download route, and the
        // public session is still verified. Health alerts for every public source must be
        // suppressed at durable job application; verification-required and unrelated kinds
        // keep their existing behaviour.
        var eligibility = new PublicApiNotificationEligibility(
            peekUsableSession: (_, _) => Task.FromResult(true),
            selectedSourceSlugs: () => ["deezer"],
            hasPrivateDeezerLogin: _ => Task.FromResult(true));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance,
            clock: clock, publicApiSessionEligibility: eligibility.IsEligibleAsync);
        await store.SavePreferencesAsync(NotificationPreferences.CreateDefault());

        Assert.Null(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.ProviderUnhealthy, "Deezer provider offline", "Provider is unavailable.",
            NotificationSeverity.Warning, "provider_unhealthy:deezer:zarz-dzr", "provider", "zarz-dzr",
            Platform: "deezer"), null, false, null)));
        Assert.Null(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.ProviderRecovered, "Deezer provider recovered", "Online",
            NotificationSeverity.Info, "provider_unhealthy:deezer:zarz-dzr:recovered", "provider", "zarz-dzr",
            Platform: "deezer"), null, false, null)));
        Assert.Empty(await store.GetAsync());

        Assert.NotNull(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.VerificationRequired, "Deezer public API needs verification", "Verify the session.",
            NotificationSeverity.ActionRequired, "verification_required:deezer", "platform", "deezer"), null, false, null)));
        Assert.NotNull(await store.ApplyWorkAsync(new(new NotificationRequest(
            NotificationKinds.DownloadFailed, "Download failed", "Track unavailable",
            NotificationSeverity.Warning, "download_failed:private-mode-fixture", "track", "one"), null, false, null)));
    }

    [Fact]
    public async Task IndividualHealthAlertExpiresBeforeSendingIsCancelledAtPreSendGateButVerificationStillSends()
    {
        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var selected = new List<string> { "amazon" };
        var eligibility = new PublicApiNotificationEligibility(
            peekUsableSession: (_, _) => Task.FromResult(true),
            selectedSourceSlugs: () => selected.ToArray());
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance,
            clock: clock, publicApiSessionEligibility: eligibility.IsEligibleAsync);
        var prefs = NotificationPreferences.CreateDefault();
        prefs.WebhookUrl = "http://192.168.1.10/outbox";
        prefs.QuietHours.Enabled = false;
        prefs.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        prefs.Events[NotificationKinds.VerificationRequired].Webhook = true;
        await store.SavePreferencesAsync(prefs);

        var unhealthy = await store.AddOrCoalesceAsync(new NotificationRequest(
            NotificationKinds.ProviderUnhealthy, "Amazon provider offline", "Provider is unavailable.",
            NotificationSeverity.Warning, "provider_unhealthy:amazon:zarz-amzn", "provider", "zarz-amzn",
            Platform: "amazon"), 30, webhookRequested: true);
        var healthRow = Assert.Single(await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"));
        Assert.Equal(unhealthy.Entry.Id, healthRow.EntryId);

        // The selected mode changes after the alert was queued but before it is sent.
        selected.Clear();
        Assert.False(await store.RecordSendStartedAsync(
            healthRow.Id, "worker", clock.GetUtcNow(), markStarted: false));
        Assert.Equal("cancelled",
            Assert.Single((await store.GetDeliveryStatusAsync()).Items, item => item.Id == healthRow.Id).Status);

        var verification = await store.AddOrCoalesceAsync(new NotificationRequest(
            NotificationKinds.VerificationRequired, "Amazon public API needs verification", "Verify the session.",
            NotificationSeverity.ActionRequired, "verification_required:amazon", "platform", "amazon"), 30, webhookRequested: true);
        var verificationRow = Assert.Single(
            await store.ClaimDeliveriesAsync(1, NotificationStore.DeliveryLease, "worker"),
            row => row.EntryId == verification.Entry.Id);
        Assert.True(await store.RecordSendStartedAsync(
            verificationRow.Id, "worker", clock.GetUtcNow(), markStarted: false));
    }

    private static async Task ApplyNextApiSummaryAsync(NotificationStore store)
    {
        var job = Assert.Single(await store.ClaimJobsAsync(1, NotificationStore.JobLease, "summary"));
        var work = JsonSerializer.Deserialize<NotificationService.NotificationWork>(job.PayloadJson,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.NotNull(await store.ApplyJobAsync(job, "summary", work, CancellationToken.None));
    }

    [Fact]
    public async Task PublicApiGroupedSummaryIsDurable()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/outbox";
        preferences.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        var clock = new SettableClock(QuietLocalInstant("2026-12-03T12:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        using var service = new NotificationService(store, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, "Qobuz unhealthy", "Offline",
                DedupeKey: "provider_unhealthy:qobuz"));
            for (var i = 0; i < 200 && (await store.GetAsync()).Count == 0; i++) await Task.Delay(10);
            clock.Advance(TimeSpan.FromSeconds(61));
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? summary = null;
            for (var i = 0; i < 500 && summary is null; i++)
            {
                summary = (await store.GetAsync()).FirstOrDefault(e => e.EntityType == "public-api");
                if (summary is null) await Task.Delay(10);
            }

            Assert.NotNull(summary);
            Assert.Contains("Qobuz unhealthy", summary!.Body);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void RemovedApplicationUrlIsAbsentFromNotificationRuntime()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var files = new[]
        {
            "DeezSpoTag.Web/Views/Settings/Index.cshtml",
            "DeezSpoTag.Web/Controllers/Api/NotificationsApiController.cs",
            "DeezSpoTag.Web/Services/Notifications/NotificationModels.cs",
            "DeezSpoTag.Web/Services/Notifications/NotificationService.cs"
        };
        foreach (var relative in files)
        {
            var source = File.ReadAllText(Path.Combine(root, relative));
            Assert.DoesNotContain("PublicAppBaseUrl", source, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("publicAppBaseUrl", source, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task GeneratedSixtySecondApiSummaryIsDeliveredOnceAndNeverReconciled()
    {
        var clock = new SettableClock(QuietLocalInstant("2026-11-29T23:00:00"));
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.ProtectedOpenWaApiKey = store.ProtectOpenWaApiKey("fixture-key");
        preferences.QuietHours = new() { Enabled = true, Start = "22:00", End = "07:00" };
        preferences.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        preferences.Events[NotificationKinds.VerificationRequired].Webhook = true;
        await store.SavePreferencesAsync(preferences);

        using var service = new NotificationService(store, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, "Qobuz unhealthy", "Offline",
                DedupeKey: "provider_unhealthy:qobuz"));
            // Give the job loop time to open the sixty-second window, then advance the fake clock.
            await Task.Delay(300);
            clock.Advance(TimeSpan.FromSeconds(61));
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? summary = null;
            for (var i = 0; i < 200 && summary is null; i++)
            {
                summary = (await store.GetAsync()).FirstOrDefault(e =>
                    string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase));
                if (summary is null) await Task.Delay(10);
            }
            Assert.NotNull(summary);
            for (var i = 0; i < 200 && !(await store.GetDeliveryStatusAsync()).Items.Any(d => d.EntryId == summary!.Id); i++)
                await Task.Delay(10);

            clock.Advance(TimeSpan.FromHours(9));
            for (var cycle = 0; cycle < 6; cycle++)
            {
                service.WakeDelivery();
                await Task.Delay(60);
            }
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);

            // Only the grouped warning is delivered. Repeated quiet-hour release cycles
            // must not send an individual warning, nest, or re-announce the summary.
            Assert.Single(_http.Bodies);
            Assert.Single((await store.GetDeliveryStatusAsync()).Items);
            var summaries = _http.Bodies.Select(body => JsonDocument.Parse(body))
                .Where(doc => doc.RootElement.GetProperty("templateName").GetString()
                    == "deezspotag_verification_required")
                .ToArray();
            var sent = Assert.Single(summaries);
            var summaryBody = sent.RootElement.GetProperty("vars").GetProperty("body").GetString()!;
            Assert.Equal("• Qobuz unhealthy — Offline", summaryBody);
            Assert.Equal(0, summaryBody.Split("still need attention", StringSplitOptions.None).Length - 1);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreReviewFindingsAreGroupedAndSkippedAfterReview()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:kenyan urban mix", "Kenyan Urban Mix", [], Kind: "unknown", Fields: ["Genre"]));
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "afro|rnb", "Afro Soul / R&B", ["Afro", "R&B"], Fields: ["Style"]));
        var preferences = NotificationPreferences.CreateDefault();
        await _store.SavePreferencesAsync(preferences);
        var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
        await service.RaiseGenreBatchAsync("run-1", 1, 1, ["unknown:kenyan urban mix", "afro|rnb"]);
        for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e => e.Kind == NotificationKinds.GenreReviewRequired); i++)
            await Task.Delay(10);
        var entry = Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        Assert.Contains("Kenyan Urban Mix", entry.Body);
        Assert.Contains("Afro Soul / R&B", entry.Body);
        Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", entry.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("/AutoTag", entry.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("http", entry.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/AutoTag?tab=autotag-genre-intelligence-panel", entry.Link);
        Assert.Equal("afro|rnb,unknown:kenyan urban mix", entry.EntityId);
        Assert.Equal("genre_review_required:enhancement:run-1:batch:1/1", entry.DedupeKey);

        foreach (var proposal in await genreStore.GetCompositeProposalsAsync("pending"))
            await genreStore.SetCompositeProposalStatusAsync(proposal.Signature, "ignored");

        await service.RaiseGenreBatchAsync("run-2", 1, 1, ["unknown:kenyan urban mix", "afro|rnb"]);
        await Task.Delay(300);
        Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EnhancementBatchFindingsProduceOneAttributedNotificationPerBatch()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:kenyan urban mix", "Kenyan Urban Mix", [], Kind: "unknown", Fields: ["Genre"]));
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "afro|rnb", "Afro Soul / R&B", ["Afro", "R&B"], Fields: ["Style"]));
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:unrelated", "Unrelated", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        await _store.SavePreferencesAsync(preferences);
        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
        await service.RaiseGenreBatchAsync("job-1", 3, 12,
            ["unknown:kenyan urban mix", "afro|rnb", "afro|rnb"]);
        await service.RaiseGenreBatchAsync("job-1", 4, 12, ["unknown:unrelated"]);
        for (var i = 0; i < 200 && (await _store.GetAsync()).Count(e => e.Kind == NotificationKinds.GenreReviewRequired) < 2; i++)
            await Task.Delay(10);

        var entries = (await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired).ToArray();
        Assert.True(entries.Length == 2, string.Join(" | ", entries.Select(e => e.DedupeKey)) + " || all=" + string.Join(" | ", (await _store.GetAsync()).Select(e => e.DedupeKey)));
        var batch3 = Assert.Single(entries, e => e.DedupeKey == "genre_review_required:enhancement:job-1:batch:3/12");
        Assert.Contains("Enhancement batch 3 of 12", batch3.Title, StringComparison.Ordinal);
        Assert.Contains("Kenyan Urban Mix", batch3.Body, StringComparison.Ordinal);
        Assert.Contains("Afro Soul / R&B", batch3.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Unrelated", batch3.Body, StringComparison.Ordinal);
        Assert.Equal(1, batch3.Body.Split("Kenyan Urban Mix", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, batch3.Body.Split("Afro Soul / R&B", StringSplitOptions.None).Length - 1);
        Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", batch3.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("/AutoTag", batch3.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("http", batch3.Body, StringComparison.OrdinalIgnoreCase);
        var batch4 = Assert.Single(entries, e => e.DedupeKey == "genre_review_required:enhancement:job-1:batch:4/12");
        Assert.Contains("Unrelated", batch4.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Kenyan Urban Mix", batch4.Body, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EmptyBatchAndWholeRunCompletionDoNotEmitGenreSummaries()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:pending", "Pending", [], Kind: "unknown"));
        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseGenreBatchAsync("job-2", 1, 2, []);
            // Library-wide Enhancement completion must not repeat the batch summaries.
            await service.RaiseAsync(new(NotificationKinds.RunCompleted, "Run completed", "ok",
                DedupeKey: "run-2")
            {
                SuppressGenreRecap = true
            });
            for (var i = 0; i < 100; i++) await Task.Delay(10);
            Assert.Empty((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReviewedFindingsAreExcludedBeforeDelayedBatchDelivery()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:reviewed", "Reviewed", [], Kind: "unknown"));
        var preferences = NotificationPreferences.CreateDefault();
        await _store.SavePreferencesAsync(preferences);
        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        await service.RaiseGenreBatchAsync("job-3", 1, 1, ["unknown:reviewed"]);
        for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e => e.Kind == NotificationKinds.GenreReviewRequired); i++)
            await Task.Delay(10);
        Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        await service.StopAsync(CancellationToken.None);

        await genreStore.SetCompositeProposalStatusAsync("unknown:reviewed", "ignored");
        using var second = NewService(genreStore);
        await second.StartAsync(CancellationToken.None);
        await second.RaiseGenreBatchAsync("job-4", 1, 1, ["unknown:reviewed"]);
        await Task.Delay(300);
        Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        await second.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task GenreOutboundDeliveryNeedsNoApplicationUrl()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:no-url", "No Url Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseGenreBatchAsync("no-url-job", 1, 1, ["unknown:no-url"]);
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);

            var sent = Assert.Single(_http.Bodies);
            using var document = JsonDocument.Parse(sent);
            var root = document.RootElement;
            Assert.Equal("deezspotag_genre_review_required", root.GetProperty("templateName").GetString());
            Assert.Equal("chat-1", root.GetProperty("chatId").GetString());
            var vars = root.GetProperty("vars");
            Assert.Contains("Enhancement batch 1 of 1", vars.GetProperty("title").GetString()!);
            var body = vars.GetProperty("body").GetString()!;
            Assert.Contains("No Url Value", body, StringComparison.Ordinal);
            Assert.Contains("unrecognised value awaiting classification (Genre)", body, StringComparison.Ordinal);
            Assert.EndsWith("Review these values in DeezSpoTag → Genre Intelligence.", body, StringComparison.Ordinal);
            Assert.DoesNotContain("/AutoTag", body, StringComparison.Ordinal);
            Assert.DoesNotContain("http", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("session-1", sent, StringComparison.Ordinal);

            var entry = Assert.Single((await _store.GetAsync())
                .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
            Assert.Equal("/AutoTag?tab=autotag-genre-intelligence-panel", entry.Link);
            Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", entry.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("/AutoTag", entry.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("http", entry.Body, StringComparison.OrdinalIgnoreCase);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task CompletionRecapCoversOrdinaryRunsOnly(bool libraryWide, int expectedRecaps)
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:recap", "Recap Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
                "Enhancement completed", "done")
            {
                DedupeKey = $"run_completed:recap-{libraryWide}",
                SuppressGenreRecap = libraryWide
            });
            for (var i = 0; i < 200; i++) await Task.Delay(10);
            Assert.Equal(expectedRecaps, (await _store.GetAsync())
                .Count(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreBatchSummaryIsDeliveredOutboundWhileItsFindingsRemainPending()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:kenyan urban mix", "Kenyan Urban Mix", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseGenreBatchAsync("job-5", 2, 8, ["unknown:kenyan urban mix"]);
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var sent = Assert.Single(_http.Bodies);
            Assert.Contains("deezspotag_genre_review_required", sent, StringComparison.Ordinal);
            Assert.Contains("Enhancement batch 2 of 8", sent, StringComparison.Ordinal);
            Assert.Contains("Kenyan Urban Mix", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false, true, 1, "recap-with-run-inapp-off")]
    [InlineData(true, true, 1, "recap-with-all-run-channels-off")]
    [InlineData(true, false, 0, "recap-with-genre-off")]
    public async Task GenreRecapFollowsItsOwnChannelPreferences(
        bool runInApp, bool runWebhook, int expectedEntries, string dedupe)
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:preference", "Preference Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Events[NotificationKinds.RunCompleted].InApp = runInApp;
        preferences.Events[NotificationKinds.RunCompleted].Webhook = runWebhook;
        preferences.Events[NotificationKinds.GenreReviewRequired].InApp = expectedEntries > 0;
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = false;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
                "Run completed", "ok") { DedupeKey = dedupe });
            for (var i = 0; i < 200; i++) await Task.Delay(10);
            Assert.Equal(expectedEntries, (await _store.GetAsync())
                .Count(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreOutboundOnlyRecapUsesItsOwnWebhookChannel()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:outbound-only", "Outbound Only Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.RunCompleted].InApp = false;
        preferences.Events[NotificationKinds.RunCompleted].Webhook = false;
        preferences.Events[NotificationKinds.GenreReviewRequired].InApp = false;
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
                "Run completed", "ok") { DedupeKey = "recap-outbound-only" });
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var sent = Assert.Single(_http.Bodies);
            Assert.Contains("deezspotag_genre_review_required", sent, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(sent);
            var body = document.RootElement.GetProperty("vars").GetProperty("body").GetString()!;
            Assert.Contains("Outbound Only Value", body, StringComparison.Ordinal);
            Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", body, StringComparison.Ordinal);
            Assert.DoesNotContain("/AutoTag", body, StringComparison.Ordinal);
            Assert.DoesNotContain("http", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreRecapIsDurableWhenRunCompletionJobCannotCommit()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:crash-boundary", "Crash Boundary Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        await _store.SavePreferencesAsync(preferences);

        using var producer = NewService(genreStore);
        INotificationSink sink = producer;
        await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
            "Run completed", "ok") { DedupeKey = "crash-boundary-run" });

        var claimed = await _store.ClaimJobsAsync(5, TimeSpan.FromMinutes(2), "other-owner");
        var job = Assert.Single(claimed);
        // Simulate an interruption that prevents the run-completed job from committing.
        var rejected = job with { Id = "wrong-lease-id" };
        await ProcessJobForTest(producer, rejected);

        await producer.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e =>
                     e.Kind == NotificationKinds.GenreReviewRequired); i++)
                await Task.Delay(10);
            var recap = Assert.Single((await _store.GetAsync())
                .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
            Assert.Contains("Crash Boundary Value", recap.Body, StringComparison.Ordinal);
            Assert.DoesNotContain((await _store.GetAsync()), e => e.DedupeKey == "crash-boundary-run");
        }
        finally { await producer.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void TemplateContractIsPublishedInTheRepository()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var doc = File.ReadAllText(Path.Combine(root, "docs", "notifications", "openwa-templates.txt"));
        Assert.Contains("deezspotag_genre_review_required", doc, StringComparison.Ordinal);
        Assert.Contains("*{{title}}*", doc, StringComparison.Ordinal);
        Assert.Contains("*DeezSpoTag · Genre review required*", doc, StringComparison.Ordinal);
        Assert.Contains("POST /api/sessions", doc, StringComparison.Ordinal);
        Assert.DoesNotContain("Public application URL", doc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", doc, StringComparison.Ordinal);
        var ignore = File.ReadAllText(Path.Combine(root, ".gitignore"));
        Assert.Contains("!docs/notifications/openwa-templates.txt", ignore, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedUserGuideTemplatesAndLinksMatchTheAdapterContract()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var guidePath = Path.Combine(root, "docs", "notifications", "openwa-user-guide.md");
        var guide = File.ReadAllText(guidePath);
        var contract = File.ReadAllText(Path.Combine(root, "docs", "notifications", "openwa-templates.txt"));

        // The guide must point at the template contract included in this commit, not the
        // ignored Markdown copy.
        Assert.Contains("(openwa-templates.txt)", guide, StringComparison.Ordinal);
        Assert.Contains("openwa-templates.txt#idempotent-registration-procedure", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("openwa-templates.md", guide, StringComparison.Ordinal);
        var ignore = File.ReadAllText(Path.Combine(root, ".gitignore"));
        Assert.Contains("!docs/notifications/openwa-user-guide.md", ignore, StringComparison.Ordinal);

        var start = guide.IndexOf("```json", StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += "```json".Length;
        var end = guide.IndexOf("```", start, StringComparison.Ordinal);
        Assert.True(end > start);
        using var document = JsonDocument.Parse(guide[start..end]);
        var records = document.RootElement.EnumerateArray().ToArray();
        Assert.Equal(13, records.Length);

        var expectedNames = NotificationKinds.All
            .Select(NotificationTransportAdapter.ResolveOpenWaTemplateName)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var actualNames = records
            .Select(item => item.GetProperty("name").GetString()!)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedNames, actualNames);

        foreach (var record in records)
        {
            Assert.Equal("*{{title}}*\n\n{{body}}", record.GetProperty("body").GetString());
            var header = record.GetProperty("header").GetString()!;
            Assert.StartsWith("*DeezSpoTag · ", header, StringComparison.Ordinal);
            Assert.EndsWith("*", header, StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, record.GetProperty("footer").ValueKind);
        }

        Assert.Contains("deezspotag_genre_review_required", contract, StringComparison.Ordinal);
        Assert.Contains("POST /api/sessions", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("Public application URL", guide, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("publicAppBaseUrl", guide, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Public application URL", contract, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", guide, StringComparison.Ordinal);
        Assert.Contains("60-second", guide, StringComparison.Ordinal);
        Assert.Contains("at most once per resolved incident", guide, StringComparison.Ordinal);
        Assert.Contains("five-second window", guide, StringComparison.Ordinal);
        foreach (var privatePattern in new[] { "192.168.", "session-1", "chat-1", "fixture-key" })
        {
            Assert.DoesNotContain(privatePattern, guide, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenWaGenreTemplateSupportsMultipartAndUsesTheConfiguredName()
    {
        var entry = new NotificationEntry
        {
            Id = "genre-entry",
            Kind = NotificationKinds.GenreReviewRequired,
            DedupeKey = "genre-review",
            Title = "Genres/styles need review",
            Body = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"• Finding {i} — needs review"))
        };
        var payloads = NotificationTransportAdapter.BuildOpenWaPayloads(entry, "chat-1");
        Assert.True(payloads.Count > 1);
        foreach (var payload in payloads)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Assert.Equal("deezspotag_genre_review_required", root.GetProperty("templateName").GetString());
            Assert.Equal("chat-1", root.GetProperty("chatId").GetString());
            Assert.True(root.GetProperty("vars").GetProperty("body").GetString()!.Length <= 3500);
            Assert.False(root.GetProperty("linkPreview").GetBoolean());
        }
    }

    private static DateTimeOffset QuietLocalInstant(string wallClock)
        => new(TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(DateTime.Parse(wallClock.TrimEnd('Z'), System.Globalization.CultureInfo.InvariantCulture),
                DateTimeKind.Unspecified),
            TimeZoneInfo.Local));

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }

    private NotificationService NewService(PersonalGenreStore? genreStore = null)
        => new(_store, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, genreStore: genreStore);

    private PersonalGenreStore NewGenreStore()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={Path.Combine(_root, "genre.db")}"
            }).Build();
        return new PersonalGenreStore(configuration);
    }


    private static Task ProcessJobForTest(NotificationService service, NotificationStore.JobRow job)
        => (Task)typeof(NotificationService).GetMethod("ProcessJobAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, [job, CancellationToken.None])!;

    private sealed class SilentListener : IDeezSpoTagListener
    {
        public void Send(string eventName, object? data = null) { }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        }
    }

    private sealed class StubEnvironment(string root) : IWebHostEnvironment, IAppDataRootOverride
    {
        public string? AppDataRoot => root;
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
