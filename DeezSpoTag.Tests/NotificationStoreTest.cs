using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationStoreTest : IDisposable
{
    [Theory]
    [InlineData("22:00", "07:00", "Africa/Nairobi", "2026-11-29T18:59:00Z", null)]
    [InlineData("22:00", "07:00", "Africa/Nairobi", "2026-11-29T19:00:00Z", "2026-11-30T04:00:00Z")]
    [InlineData("22:00", "07:00", "Africa/Nairobi", "2026-11-30T03:59:00Z", "2026-11-30T04:00:00Z")]
    [InlineData("22:00", "07:00", "Africa/Nairobi", "2026-11-30T04:00:00Z", null)]
    [InlineData("09:00", "17:00", "UTC", "2026-11-29T09:00:00Z", "2026-11-29T17:00:00Z")]
    [InlineData("09:00", "17:00", "UTC", "2026-11-29T17:00:00Z", null)]
    [InlineData("00:00", "01:30", "America/New_York", "2026-11-01T05:45:00Z", "2026-11-01T06:30:00Z")]
    [InlineData("00:00", "01:30", "America/New_York", "2026-11-01T06:30:00Z", null)]
    [InlineData("01:00", "02:30", "America/New_York", "2026-03-08T06:30:00Z", "2026-03-08T07:00:00Z")]
    public void QuietHoursUseSystemTimezoneAndRealDstBoundaries(string start, string end, string zone, string now, string? expected)
    {
        var quiet = new NotificationQuietHours { Enabled = true, Start = start, End = end };
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected), quiet.ResumeUtc(DateTimeOffset.Parse(now), TimeZoneInfo.FindSystemTimeZoneById(zone)));
    }

    [Theory]
    [InlineData("", "07:00")]
    [InlineData("22:00", "22:00")]
    [InlineData("25:00", "07:00")]
    public void QuietHoursRejectInvalidEnabledSchedules(string start, string end)
        => Assert.Throws<ArgumentException>(() => new NotificationQuietHours
        { Enabled = true, Start = start, End = end }.Validate());

    [Fact]
    public void QuietHoursDefaultToNinePmThroughEightAmInContainerTimezone()
    {
        var preferences = System.Text.Json.JsonSerializer.Deserialize<NotificationPreferences>(
            """{"QuietHours":{"Start":"","End":"","TimeZoneId":"Pacific/Honolulu"}}""")!;
        preferences.EnsureDefaults();
        Assert.Equal("21:00", preferences.QuietHours.Start);
        Assert.Equal("08:00", preferences.QuietHours.End);
        preferences.QuietHours.Enabled = true;
        var localNight = new DateTime(2026, 11, 29, 21, 0, 0, DateTimeKind.Unspecified);
        var nightUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localNight, TimeZoneInfo.Local));
        var morningUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localNight.Date.AddDays(1).AddHours(8), TimeZoneInfo.Local));
        Assert.Equal(morningUtc, preferences.QuietHours.ResumeUtc(nightUtc));
        Assert.Null(preferences.QuietHours.ResumeUtc(nightUtc.AddMinutes(-1)));
        Assert.Null(preferences.QuietHours.ResumeUtc(morningUtc));
        Assert.DoesNotContain("TimeZoneId", System.Text.Json.JsonSerializer.Serialize(preferences.QuietHours));
    }

    [Fact]
    public void QuietHoursAreDisabledForExistingPreferences()
        => Assert.Null(NotificationPreferences.CreateDefault().QuietHours.ResumeUtc(DateTimeOffset.UtcNow));

    [Fact]
    public async Task VerifiedSessionCancelsUnsentWarningButKeepsNewExpiryAndOtherProviders()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify";
        await _store.SavePreferencesAsync(preferences);
        var warning = new NotificationRequest(NotificationKinds.VerificationRequired, "Verify", "Body",
            DedupeKey: "verification_required:qobuz");
        var first = await _store.AddOrCoalesceAsync(warning, 30, true);
        await _store.AddOrCoalesceAsync(warning with { DedupeKey = "verification_required:tidal" }, 30, true);
        await _store.ResolveIncidentAsync(warning.DedupeKey!, false);
        var deliveries = (await _store.GetDeliveryStatusAsync()).Items;
        Assert.Equal("cancelled", deliveries.Single(d => d.EntryId == first.Entry.Id).Status);
        Assert.Equal("pending", deliveries.Single(d => d.EntryId != first.Entry.Id).Status);
        Assert.False((await _store.GetAsync()).Single(e => e.Id == first.Entry.Id).IsOpen);
        var next = await _store.AddOrCoalesceAsync(warning, 30, true);
        Assert.True(next.IsNewIncident);
        Assert.NotEqual(first.Entry.Id, next.Entry.Id);
        Assert.Equal("pending", (await _store.GetDeliveryStatusAsync()).Items.Single(d => d.EntryId == next.Entry.Id).Status);
    }

    [Theory]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    [InlineData("amazon")]
    public async Task Verification_RemainsOneIncidentAfterReadClearAndRestart(string platform)
    {
        var request = new NotificationRequest(NotificationKinds.VerificationRequired,
            "Verification needed", "Verify in Settings", NotificationSeverity.ActionRequired,
            $"verification_required:{platform}");
        var first = await _store.AddOrCoalesceAsync(request, 1);
        await _store.MarkReadAsync([first.Entry.Id]);
        var repeated = await _store.AddOrCoalesceAsync(request, 1);
        Assert.False(repeated.IsNewIncident);
        Assert.True(repeated.Suppressed);
        Assert.Equal(1, repeated.Entry.OccurrenceCount);
        Assert.True(repeated.Entry.IsOpen);
        await _store.RemoveAsync([first.Entry.Id]);
        Assert.Empty(await _store.GetAsync());
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.False((await restarted.AddOrCoalesceAsync(request, 1)).IsNewIncident);
        Assert.Empty(await restarted.GetAsync());
        Assert.Equal(0, await restarted.GetUnreadCountAsync());
        await restarted.ResolveIncidentAsync(request.DedupeKey!, false);
        Assert.True((await restarted.AddOrCoalesceAsync(request, 1)).IsNewIncident);
        Assert.Single(await restarted.GetAsync());
    }

    [Fact]
    public async Task Verification_ClearAllKeepsDeduplicationUntilVerified()
    {
        var request = new NotificationRequest(NotificationKinds.VerificationRequired,
            "Verify", "Verify", DedupeKey: "verification_required:qobuz");
        await _store.AddOrCoalesceAsync(request, 30);
        await _store.MarkAllReadAsync();
        Assert.False((await _store.AddOrCoalesceAsync(request, 30)).IsNewIncident);
        await _store.ClearAsync();
        Assert.False((await _store.AddOrCoalesceAsync(request, 30)).IsNewIncident);
        Assert.Empty(await _store.GetAsync());
    }

    [Fact]
    public void Verification_DismissedIncidentSurvivesRetentionAndEntryLimit()
    {
        var stale = DateTimeOffset.UtcNow.AddDays(-60);
        var pending = new NotificationEntry { Id = "pending", Kind = NotificationKinds.VerificationRequired,
            DedupeKey = "verification_required:qobuz", Title = "Verify", ReadUtc = stale,
            DismissedUtc = stale, CreatedUtc = stale, LastSeenUtc = stale };
        var entries = Enumerable.Range(0, 500).Select(index => new NotificationEntry {
            Id = index.ToString(), Kind = NotificationKinds.RunCompleted, DedupeKey = index.ToString(), Title = "Run"
        }).ToList();
        entries.Add(pending);
        var retained = NotificationStore.Prune(entries, 1);
        Assert.Contains(pending, retained);
        Assert.Equal(500, retained.Count);
    }

    private readonly string _root;
    private readonly NotificationStore _store;

    public NotificationStoreTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-notifications-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class StubEnvironment : IWebHostEnvironment, DeezSpoTag.Web.Services.IAppDataRootOverride
    {
        public string? AppDataRoot { get; }

        public StubEnvironment(string root)
        {
            AppDataRoot = root;
            ContentRootPath = root;
            WebRootPath = root;
            EnvironmentName = "Test";
            ApplicationName = "DeezSpoTag.Tests";
            ContentRootFileProvider = new Microsoft.Extensions.FileProviders.NullFileProvider();
            WebRootFileProvider = new Microsoft.Extensions.FileProviders.NullFileProvider();
        }

        public string WebRootPath { get; set; }
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; }
        public string ApplicationName { get; set; }
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; }
        public string ContentRootPath { get; set; }
        public string EnvironmentName { get; set; }
    }

    private static NotificationRequest Request(string dedupeKey, string title = "Provider is rate limited")
        => new(
            NotificationKinds.ProviderUnhealthy,
            title,
            "zarz is cooling down.",
            NotificationSeverity.Warning,
            dedupeKey);

    [Fact]
    public async Task AddOrCoalesce_CollapsesRepeatsOfTheSameUnreadEvent()
    {
        var request = new NotificationRequest(NotificationKinds.DownloadFailed, "Download failed", "No sources worked.");
        await _store.AddOrCoalesceAsync(request, 30);
        await _store.AddOrCoalesceAsync(request, 30);
        var third = await _store.AddOrCoalesceAsync(request, 30);

        var entries = await _store.GetAsync();
        Assert.Single(entries);
        Assert.Equal(3, third.Entry.OccurrenceCount);
        Assert.Equal(1, await _store.GetUnreadCountAsync());
    }

    [Fact]
    public async Task AddOrCoalesce_StartsANewEntry_AfterTheEarlierOneWasRead()
    {
        var request = new NotificationRequest(NotificationKinds.DownloadFailed, "Download failed", "No sources worked.");
        var first = await _store.AddOrCoalesceAsync(request, 30);
        await _store.MarkReadAsync([first.Entry.Id]);

        await _store.AddOrCoalesceAsync(request, 30);

        var entries = await _store.GetAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal(1, await _store.GetUnreadCountAsync());
        Assert.Single(entries, entry => entry.IsOpen);
    }

    [Fact]
    public async Task DistinctDedupeKeys_AreNotCollapsed()
    {
        await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        await _store.AddOrCoalesceAsync(Request("provider_unhealthy:other"), 30);

        Assert.Equal(2, (await _store.GetAsync()).Count);
    }

    [Fact]
    public async Task MarkAllRead_ClearsTheUnreadCount()
    {
        await _store.AddOrCoalesceAsync(Request("a"), 30);
        await _store.AddOrCoalesceAsync(Request("b"), 30);

        Assert.Equal(2, await _store.MarkAllReadAsync());
        Assert.Equal(0, await _store.GetUnreadCountAsync());
    }

    [Fact]
    public async Task Clear_RemovesReadAndUnreadNotifications()
    {
        var read = await _store.AddOrCoalesceAsync(Request("read"), 30);
        await _store.AddOrCoalesceAsync(Request("unread"), 30);
        await _store.MarkReadAsync([read.Entry.Id]);

        Assert.Equal(2, await _store.ClearAsync());

        Assert.Empty(await _store.GetAsync());
        Assert.Equal(0, await _store.GetUnreadCountAsync());
    }

    [Fact]
    public async Task GetAsync_HidesEntriesForAKindWithInAppTurnedOff()
    {
        await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);

        var preferences = await _store.LoadPreferencesAsync();
        preferences.Events[NotificationKinds.ProviderUnhealthy] = new NotificationChannelPreference
        {
            InApp = false,
            Webhook = true
        };
        await _store.SavePreferencesAsync(preferences);

        // Storage still keeps the entry (webhook dedupe needs the history); only the in-app view,
        // which the notifications panel reads, must hide it once "in-app" is switched off.
        Assert.Empty(await _store.GetAsync());
        Assert.Equal(0, await _store.GetUnreadCountAsync());
    }

    [Fact]
    public async Task OnlyTheFirstRaiseOpensAnIncident()
    {
        var first = await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        var second = await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);

        Assert.True(first.IsNewIncident);
        Assert.False(second.IsNewIncident);
    }

    [Fact]
    public async Task OfflineAlertsStaySuppressedAfterMarkReadClearAndRestart()
    {
        var first = await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        await _store.MarkReadAsync([first.Entry.Id]);

        var afterRead = await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);

        Assert.True(afterRead.Suppressed);
        Assert.Equal(first.Entry.LastSeenUtc, afterRead.Entry.LastSeenUtc);
        Assert.True(afterRead.Entry.IsOpen);
        Assert.Equal(0, await _store.GetUnreadCountAsync());
        Assert.Equal(1, await _store.ClearAsync());
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.True((await restarted.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 1, webhookRequested: true)).Suppressed);
        Assert.Empty(await restarted.GetAsync());
        Assert.Empty(await restarted.GetPendingWebhooksAsync());
    }

    [Fact]
    public async Task ResolvingClosesTheIncidentSoALaterFailureOpensANewOne()
    {
        await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        var resolved = await _store.ResolveIncidentAsync("provider_unhealthy:zarz", manuallyResolved: false);

        Assert.True(resolved.HadOpenIncident);

        var reopened = await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        Assert.True(reopened.IsNewIncident);
    }

    [Fact]
    public async Task ResolvingWithNoOpenIncidentReportsNothingToAnnounce()
    {
        var resolved = await _store.ResolveIncidentAsync("provider_unhealthy:never-failed", manuallyResolved: false);

        Assert.False(resolved.HadOpenIncident);
    }

    [Fact]
    public async Task ManualResolutionIsRecordedOnTheIncident()
    {
        await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        await _store.ResolveIncidentAsync("provider_unhealthy:zarz", manuallyResolved: true);

        var entry = Assert.Single(await _store.GetAsync());
        Assert.True(entry.ManuallyResolved);
        Assert.False(entry.IsOpen);
    }

    [Fact]
    public async Task MarkAllReadDoesNotResolveAnOfflineIncident()
    {
        await _store.AddOrCoalesceAsync(Request("provider_unhealthy:zarz"), 30);
        Assert.Equal(1, await _store.MarkAllReadAsync());

        var entry = Assert.Single(await _store.GetAsync());
        Assert.True(entry.IsOpen);
        Assert.True(entry.IsRead);
        Assert.False(entry.ManuallyResolved);
    }

    [Fact]
    public void Prune_KeepsUnreadForever_AndDropsReadPastRetention()
    {
        var stale = DateTimeOffset.UtcNow.AddDays(-90);
        var entries = new List<NotificationEntry>
        {
            new() { Id = "unread-old", Kind = NotificationKinds.DownloadFailed, DedupeKey = "1", Title = "t", CreatedUtc = stale, LastSeenUtc = stale },
            new() { Id = "read-old", Kind = NotificationKinds.DownloadFailed, DedupeKey = "2", Title = "t", CreatedUtc = stale, LastSeenUtc = stale, ReadUtc = stale },
            new() { Id = "read-recent", Kind = NotificationKinds.DownloadFailed, DedupeKey = "3", Title = "t", ReadUtc = DateTimeOffset.UtcNow }
        };

        var kept = NotificationStore.Prune(entries, 30).Select(entry => entry.Id).ToList();

        Assert.Contains("unread-old", kept);
        Assert.Contains("read-recent", kept);
        Assert.DoesNotContain("read-old", kept);
    }

    [Fact]
    public async Task Preferences_DefaultInAppOnAndWebhookOff_ForEveryKind()
    {
        var preferences = await _store.LoadPreferencesAsync();

        Assert.Equal(NotificationKinds.All.Count, preferences.Events.Count);
        Assert.All(NotificationKinds.All, kind =>
        {
            Assert.True(preferences.Resolve(kind).InApp, $"{kind} should default to in-app on.");
            Assert.False(preferences.Resolve(kind).Webhook, $"{kind} should default to webhook off.");
        });
        Assert.Equal(NotificationTransportProvider.Apprise, preferences.ResolvedProvider);
        Assert.Equal(ApprisePayloadMode.UniversalCompatibility, preferences.ResolvedApprisePayloadMode);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("https://ntfy.sh/my-secret-topic", "https://ntfy.sh/••••")]
    [InlineData("https://ntfy.sh", "https://ntfy.sh")]
    [InlineData("https://discord.com/api/webhooks/123/token", "https://discord.com/••••")]
    [InlineData("not a url", "••••••••")]
    public void BuildWebhookPreview_RedactsThePathSoTheTokenNeverReachesTheBrowser(string url, string? expected)
    {
        var preferences = new NotificationPreferences { WebhookUrl = url };

        Assert.Equal(expected, preferences.BuildWebhookPreview());
    }

    [Fact]
    public async Task Preferences_SeedNewKindsOnLoad_WithoutDiscardingExistingChoices()
    {
        var saved = await _store.LoadPreferencesAsync();
        saved.Events[NotificationKinds.DownloadFailed].Webhook = true;
        saved.Events.Remove(NotificationKinds.RunCompleted);
        await _store.SavePreferencesAsync(saved);

        var reloaded = await _store.LoadPreferencesAsync();

        Assert.True(reloaded.Resolve(NotificationKinds.DownloadFailed).Webhook);
        Assert.True(reloaded.Events.ContainsKey(NotificationKinds.RunCompleted));
        Assert.False(reloaded.Resolve(NotificationKinds.RunCompleted).Webhook);
    }
    [Fact]
    public async Task PendingWebhookSurvivesRestartAndExhaustedDeliveryRequiresExplicitRetry()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify/test";
        await _store.SavePreferencesAsync(preferences);
        var request = Request("pending-delivery");
        var added = await _store.AddOrCoalesceAsync(request, 30, webhookRequested: true);
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.Equal(added.Entry.Id, Assert.Single(await restarted.GetPendingWebhooksAsync()).Id);
        await restarted.RecordWebhookAttemptAsync(added.Entry.Id, false, TimeSpan.FromSeconds(2));
        var pending = Assert.Single(await restarted.GetPendingWebhooksAsync());
        Assert.Equal(1, pending.WebhookAttempts);
        Assert.True(pending.WebhookNextAttemptUtc > DateTimeOffset.UtcNow);
        await restarted.RecordWebhookAttemptAsync(added.Entry.Id, false, null);
        Assert.Empty(await restarted.GetPendingWebhooksAsync());
        var repeated = await restarted.AddOrCoalesceAsync(request, 30, webhookRequested: true);
        Assert.False(repeated.IsNewIncident);
        Assert.False(repeated.Entry.WebhookPending);
        Assert.Equal(2, repeated.Entry.WebhookAttempts);
        Assert.True(await restarted.RetryDeliveryAsync(added.Entry.Id));
        Assert.Equal(0, Assert.Single(await restarted.GetPendingWebhooksAsync()).WebhookAttempts);
        await restarted.RecordWebhookAttemptAsync(added.Entry.Id, true, null);
        var deliveredRepeat = await restarted.AddOrCoalesceAsync(request, 30, webhookRequested: true);
        Assert.False(deliveredRepeat.Entry.WebhookPending);
        Assert.NotNull(deliveredRepeat.Entry.WebhookDeliveredUtc);
    }

    [Fact]
    public async Task SqliteHistorySurvivesALegacyJsonFileWrittenLater()
    {
        await _store.AddOrCoalesceAsync(Request("original"), 30);
        await File.WriteAllTextAsync(Path.Join(_root, "notifications", "entries.json"), "{broken");

        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        await restarted.AddOrCoalesceAsync(Request("new"), 30);

        Assert.Equal(2, (await restarted.GetAsync()).Count);
    }

    [Fact]
    public async Task AtomicStoreWritesLeaveNoTemporaryFilesAndPreferencesRemainReadable()
    {
        await _store.AddOrCoalesceAsync(Request("original"), 30);
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Events[NotificationKinds.ProviderUnhealthy].InApp = false;
        await _store.SavePreferencesAsync(preferences);
        Assert.False((await _store.LoadPreferencesAsync()).Resolve(NotificationKinds.ProviderUnhealthy).InApp);
        Assert.Empty(Directory.GetFiles(Path.Join(_root, "notifications"), "*.tmp"));
        Assert.Empty(await _store.GetAsync());
    }

    [Fact]
    public async Task UpdateReminderWaits48HoursAcrossClearAndRestartEvenIfTheReleaseChanges()
    {
        var request = new NotificationRequest(NotificationKinds.AppUpdateAvailable,
            "DeezSpoTag v2 is available", "New release", DedupeKey: "app_update_available:v2");
        var newer = request with { DedupeKey = "app_update_available:v3", Title = "DeezSpoTag v3 is available" };
        var clock = new ReminderClock { Now = DateTimeOffset.UtcNow };
        var start = clock.Now;
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        await store.PatchPreferencesAsync(preferences =>
        {
            preferences.Events[NotificationKinds.AppUpdateAvailable].Webhook = true;
            return preferences;
        });

        Assert.NotNull(await store.ApplyWorkAsync(new(request, null, false, null)));
        await store.ClearAsync();
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        clock.Now = start.AddHours(48).AddTicks(-1);
        Assert.Null(await restarted.ApplyWorkAsync(new(request, null, false, null)));
        Assert.Null(await restarted.ApplyWorkAsync(new(newer, null, false, null)));
        Assert.Empty(await restarted.GetAsync());
        Assert.Equal(1, (await restarted.GetDeliveryStatusAsync()).Pending);

        clock.Now = start.AddHours(48);
        Assert.NotNull(await restarted.ApplyWorkAsync(new(request, null, false, null)));
        Assert.Null(await restarted.ApplyWorkAsync(new(newer, null, false, null)));
        var entry = Assert.Single(await restarted.GetAsync());
        Assert.Equal(start.AddHours(48), entry.CreatedUtc);
        Assert.Equal(1, entry.OccurrenceCount);
        Assert.Equal(2, (await restarted.GetDeliveryStatusAsync()).Pending);
    }

    private sealed class ReminderClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task InflatedOneTimeCountsAreRepairedOnStartup()
    {
        var request = new NotificationRequest(NotificationKinds.AppUpdateAvailable,
            "DeezSpoTag v3 is available", "New release", DedupeKey: "app_update_available:v3");
        var added = await _store.AddOrCoalesceAsync(request, 30);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(_root, "notifications", "notifications.db"),
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_entries SET occurrence_count = 4 WHERE id = @id;";
            command.Parameters.AddWithValue("@id", added.Entry.Id);
            await command.ExecuteNonQueryAsync();
        }

        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);

        Assert.Equal(1, Assert.Single(await restarted.GetAsync()).OccurrenceCount);
        await restarted.ClearAsync();
        Assert.Null(await restarted.ApplyWorkAsync(new(request, null, false, null)));
        Assert.Empty(await restarted.GetAsync());
    }

    [Theory]
    [InlineData(NotificationKinds.DownloadFailed, true)]
    [InlineData(NotificationKinds.ProviderUnhealthy, false)]
    [InlineData(NotificationKinds.VerificationRequired, false)]
    public async Task OnlyNonStickyIncidentsReopenAfterTheTimeWindow(string kind, bool reopens)
    {
        var request = Request("stale") with { Kind = kind };
        var first = await _store.AddOrCoalesceAsync(request, 30);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(_root, "notifications", "notifications.db"),
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_entries SET last_seen_utc = @old WHERE id = @id;";
            command.Parameters.AddWithValue("@old", DateTimeOffset.UtcNow.AddDays(-2).ToString("O"));
            command.Parameters.AddWithValue("@id", first.Entry.Id);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(reopens ? 1 : 0, await _store.CloseStaleIncidentsAsync());
        var repeated = await _store.AddOrCoalesceAsync(request, 30);

        Assert.Equal(reopens, repeated.IsNewIncident);
        Assert.Equal(!reopens, repeated.Suppressed);
        Assert.Equal(reopens ? 2 : 1, (await _store.GetAsync()).Count);
    }

    [Fact]
    public void PendingDeliveryIsNotPrunedBeforeItHasBeenAttempted()
    {
        var pending = new NotificationEntry { Id = "delivery", Kind = NotificationKinds.ProviderUnhealthy,
            DedupeKey = "pending", Title = "Pending", WebhookPending = true,
            ReadUtc = DateTimeOffset.UtcNow.AddDays(-90), LastSeenUtc = DateTimeOffset.UtcNow.AddDays(-90) };
        var entries = Enumerable.Range(0, 500).Select(index => new NotificationEntry {
            Id = index.ToString(), Kind = NotificationKinds.RunCompleted, DedupeKey = index.ToString(), Title = "Run"
        }).ToList();
        entries.Add(pending);
        Assert.Contains(pending, NotificationStore.Prune(entries, 1));
    }

    [Fact]
    public async Task ClearingAnAlertDismissesItsPresentationButKeepsPendingWebhookDelivery()
    {
        var request = Request("pending-clear");
        var added = await _store.AddOrCoalesceAsync(request, 30, webhookRequested: true);

        await _store.RemoveAsync([added.Entry.Id]);

        // The alert is gone from the panel, but its external delivery must still be owed.
        Assert.Single(await _store.GetPendingWebhooksAsync());
        Assert.Empty(await _store.GetAsync());

        await _store.RecordWebhookAttemptAsync(added.Entry.Id, delivered: true, retryDelay: null);

        Assert.Empty(await _store.GetPendingWebhooksAsync());
        // Dismissed presentation stays dismissed after delivery; it must not resurface.
        Assert.Empty(await _store.GetAsync());
    }

    [Fact]
    public async Task ClearAllKeepsPendingWebhookDeliveryOwed()
    {
        await _store.AddOrCoalesceAsync(Request("pending-clear-all"), 30, webhookRequested: true);
        await _store.AddOrCoalesceAsync(Request("plain-unread"), 30);

        var removed = await _store.ClearAsync();
        Assert.Equal(2, removed);
        Assert.Single(await _store.GetPendingWebhooksAsync());
        Assert.Empty(await _store.GetAsync());
    }

    [Fact]
    public async Task PatchPreferences_PreservesIndependentConcurrentChanges()
    {
        var first = _store.PatchPreferencesAsync(preferences =>
        {
            preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
            return preferences;
        });
        var second = _store.PatchPreferencesAsync(preferences =>
        {
            preferences.RetentionDays = 60;
            return preferences;
        });
        await Task.WhenAll(first, second);

        var saved = await _store.LoadPreferencesAsync();
        Assert.True(saved.Events[NotificationKinds.DownloadFailed].Webhook, "The event patch must survive a concurrent retention patch.");
        Assert.Equal(60, saved.RetentionDays);
    }

    [Fact]
    public async Task FailedRecoveryWriteRollsBackIncidentClosureAndKeepsTheJobForReplay()
    {
        var original = Request("atomic-recovery");
        await _store.AddOrCoalesceAsync(original, 30);
        await _store.EnqueueJobAsync("resolve", "{}");
        var job = Assert.Single(await _store.ClaimJobsAsync(1, TimeSpan.FromMinutes(1), "worker"));
        var recovery = new NotificationRequest(NotificationKinds.ProviderRecovered, "Recovered", "Up", DedupeKey: "recovered");
        var work = new NotificationService.NotificationWork(null, original.DedupeKey, false, recovery);

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = Path.Join(_root, "notifications", "notifications.db") }.ToString());
        await connection.OpenAsync();
        await using var trigger = connection.CreateCommand();
        trigger.CommandText = """
            CREATE TRIGGER prevent_recovery BEFORE INSERT ON notification_entries
            WHEN NEW.kind = 'provider_recovered' BEGIN SELECT RAISE(ABORT, 'injected failure'); END;
            """;
        await trigger.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<SqliteException>(() => _store.ApplyJobAsync(job, "worker", work, default));
        Assert.True(Assert.Single(await _store.GetAsync()).IsOpen);

        trigger.CommandText = "DROP TRIGGER prevent_recovery;";
        await trigger.ExecuteNonQueryAsync();
        Assert.Null(await _store.ApplyJobAsync(job, "wrong-owner", work, default));
        Assert.NotNull(await _store.ApplyJobAsync(job, "worker", work, default));
        Assert.Null(await _store.ApplyJobAsync(job, "worker", work, default));
        var entries = await _store.GetAsync();
        Assert.Single(entries, entry => entry.Kind == NotificationKinds.ProviderRecovered);
        Assert.False(Assert.Single(entries, entry => entry.Kind == NotificationKinds.ProviderUnhealthy).IsOpen);
    }

}
