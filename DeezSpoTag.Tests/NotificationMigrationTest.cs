using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationMigrationTest : IDisposable
{
    private readonly string _root;
    private readonly NotificationStore _store;

    public NotificationMigrationTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-notification-migration-" + Path.GetRandomFileName());
        Directory.CreateDirectory(Path.Join(_root, "notifications"));
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task LegacyJsonIsImportedOnceAndKeptAsABackup()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        preferences.WebhookUrl = "http://192.168.1.10:8180/notify/deezspotag";
        var entries = new List<NotificationEntry>
        {
            new()
            {
                Id = "legacy-1", Kind = NotificationKinds.DownloadFailed, DedupeKey = "download_failed:legacy",
                Title = "Legacy failure", ReadUtc = DateTimeOffset.UtcNow.AddDays(-1)
            }
        };
        await WriteLegacyAsync(options, entries, preferences);

        var migrated = await _store.GetAsync();
        var saved = await _store.LoadPreferencesAsync();

        Assert.Single(migrated);
        Assert.Equal("legacy-1", migrated[0].Id);
        Assert.True(saved.Resolve(NotificationKinds.DownloadFailed).Webhook);
        Assert.Equal("http://192.168.1.10:8180/notify/deezspotag", saved.WebhookUrl);
        Assert.True(File.Exists(Path.Join(_root, "notifications", "entries.json.bak")));
        Assert.True(File.Exists(Path.Join(_root, "notifications", "preferences.json.bak")));
        Assert.False(File.Exists(Path.Join(_root, "notifications", "entries.json")));
    }

    [Fact]
    public async Task LegacyPreferencesWithRemovedUrlLoadSafelyAndSaveDropsIt()
    {
        const string key = "legacy-encryption-fixture-key";
        var protectedKey = _store.ProtectOpenWaApiKey(key);
        var legacy = new
        {
            events = new Dictionary<string, object>
            {
                [NotificationKinds.DownloadFailed] = new { inApp = true, webhook = true }
            },
            webhookUrl = "http://192.168.1.10/notify",
            openWaBaseUrl = "http://192.168.1.10:2785",
            openWaSessionId = "legacy-session",
            openWaChatId = "legacy-chat",
            protectedOpenWaApiKey = protectedKey,
            publicAppBaseUrl = "https://old.example.test",
            retentionDays = 45,
            quietHours = new { enabled = true, start = "22:00", end = "07:00" }
        };
        await File.WriteAllTextAsync(
            Path.Join(_root, "notifications", "preferences.json"),
            JsonSerializer.Serialize(legacy, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        var preferences = await reopened.LoadPreferencesAsync();
        Assert.Equal(45, preferences.RetentionDays);
        Assert.True(preferences.Resolve(NotificationKinds.DownloadFailed).Webhook);
        Assert.True(preferences.Resolve(NotificationKinds.DownloadFailed).InApp);
        Assert.Equal("http://192.168.1.10/notify", preferences.WebhookUrl);
        Assert.Equal("http://192.168.1.10:2785", preferences.OpenWaBaseUrl);
        Assert.Equal("legacy-session", preferences.OpenWaSessionId);
        Assert.Equal("legacy-chat", preferences.OpenWaChatId);
        Assert.Equal(key, reopened.ReadOpenWaApiKey(preferences.ProtectedOpenWaApiKey!));
        Assert.True(preferences.QuietHours.Enabled);
        Assert.Equal("22:00", preferences.QuietHours.Start);

        await reopened.SavePreferencesAsync(preferences);
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db"));
        await db.OpenAsync();
        await using var query = db.CreateCommand();
        query.CommandText = "SELECT payload_json FROM notification_preferences LIMIT 1";
        var stored = (string)(await query.ExecuteScalarAsync())!;
        Assert.DoesNotContain("publicAppBaseUrl", stored, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("old.example.test", stored, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MigrationDoesNotDuplicateHistoryOnRestart()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        await WriteLegacyAsync(options,
            [new NotificationEntry { Id = "legacy-1", Kind = NotificationKinds.RunCompleted, DedupeKey = "run", Title = "Done" }],
            NotificationPreferences.CreateDefault());
        Assert.Single(await _store.GetAsync());

        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        await restarted.AddOrCoalesceAsync(
            new NotificationRequest(NotificationKinds.DownloadFailed, "New", "Body", DedupeKey: "new"), 30);

        Assert.Equal(2, (await restarted.GetAsync()).Count);
    }

    [Fact]
    public async Task CorruptLegacyJsonDoesNotReplaceTheDatabaseWithAnEmptyHistory()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        await File.WriteAllTextAsync(Path.Join(_root, "notifications", "entries.json"), "{broken");
        await File.WriteAllTextAsync(
            Path.Join(_root, "notifications", "preferences.json"),
            JsonSerializer.Serialize(NotificationPreferences.CreateDefault(), options));

        var preferences = await _store.LoadPreferencesAsync();
        await _store.AddOrCoalesceAsync(
            new NotificationRequest(NotificationKinds.DownloadFailed, "Still works", "Body", DedupeKey: "fresh"), 30);

        Assert.Equal(30, preferences.RetentionDays);
        Assert.Single(await _store.GetAsync());
        Assert.True(File.Exists(Path.Join(_root, "notifications", "entries.json")), "A corrupt source is left for inspection.");

        await WriteLegacyAsync(options,
            [new NotificationEntry { Id = "repaired", Kind = NotificationKinds.RunCompleted, DedupeKey = "old", Title = "Recovered" }],
            NotificationPreferences.CreateDefault());
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.Equal(2, (await restarted.GetAsync()).Count);
        Assert.Contains(await restarted.GetAsync(), entry => entry.Id == "repaired");
    }

    [Fact]
    public async Task ImportKeepsExhaustedHistoryHeldAndResumesOnlyPendingWork()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify/test";
        var sample = new NotificationEntry
        {
            Id = "pending", Kind = NotificationKinds.RunCompleted, DedupeKey = "pending", Title = "Test",
            WebhookPending = true, WebhookAttempts = 2
        };
        await WriteLegacyAsync(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
            [sample,
                sample with { Id = "exhausted", WebhookPending = false, WebhookAttempts = 4 },
                sample with { Id = "accepted", WebhookPending = false, WebhookDeliveredUtc = DateTimeOffset.UtcNow },
                sample with { Id = "in-app", WebhookPending = false, WebhookAttempts = 0 }],
            preferences);

        var status = await _store.GetDeliveryStatusAsync();
        Assert.Equal(1, status.Pending);
        Assert.Equal(1, status.Dead);
        Assert.Equal(1, status.Delivered);
        Assert.Equal(4, (await _store.GetAsync()).Count);
        Assert.Equal("pending", Assert.Single(await _store.ClaimDeliveriesAsync(8, TimeSpan.FromMinutes(1), "test")).Id);
        Assert.Equal(4, status.Items.Single(row => row.Id == "exhausted").Attempts);
    }

    [Fact]
    public async Task LegacyEntriesWithoutSummaryProvenanceMigrateAdditively()
    {
        await _store.AddOrCoalesceAsync(new NotificationRequest(NotificationKinds.DownloadFailed,
            "Legacy", "Body", DedupeKey: "legacy"), 30);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE notification_entries DROP COLUMN source_items_json;
                DELETE FROM notification_migrations WHERE name = 'entry-summary-provenance-v1';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        var entries = await reopened.GetAsync();
        var legacy = Assert.Single(entries);
        Assert.Equal("Legacy", legacy.Title);
        Assert.Null(legacy.SourceItems);

        await reopened.AddOrCoalesceAsync(new NotificationRequest(NotificationKinds.VerificationRequired,
            "Grouped", "• provider:qobuz — Offline", NotificationSeverity.Warning,
            "verification_required:api-window:legacy", "public-api", "legacy", "/Settings",
            SourceItems: [new NotificationIncidentSnapshot(
                "verification_required:qobuz", "provider:qobuz", "Offline", NotificationKinds.VerificationRequired)]),
            30, true);
        var summary = Assert.Single((await reopened.GetAsync()).Where(e =>
            string.Equals(e.EntityType, "public-api", StringComparison.OrdinalIgnoreCase)));
        Assert.NotNull(summary.SourceItems);
        Assert.Equal("provider:qobuz", Assert.Single(summary.SourceItems!).Title);
    }

    [Fact]
    public async Task LegacyApiDeliveriesWithoutHoldProvenanceKeepTheirOrdinaryRetryState()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify";
        preferences.Events[NotificationKinds.VerificationRequired].Webhook = true;
        var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local);
        preferences.QuietHours = new()
        {
            Enabled = true,
            Start = localNow.AddMinutes(-5).ToString("HH:mm"),
            End = localNow.AddMinutes(5).ToString("HH:mm")
        };
        await _store.SavePreferencesAsync(preferences);
        await _store.AddOrCoalesceAsync(new(NotificationKinds.VerificationRequired,
            "Legacy warning", "Body", DedupeKey: "verification_required:legacy"), 30, true);
        Assert.Equal(1, (await _store.GetDeliveryStatusAsync()).Pending);

        // A row written before the additive quiet-hold migration has no provenance.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var clear = connection.CreateCommand();
            clear.CommandText = "UPDATE notification_deliveries SET quiet_hold_utc = NULL;";
            Assert.Equal(1, await clear.ExecuteNonQueryAsync());
        }

        preferences.QuietHours.Enabled = false;
        await _store.SavePreferencesAsync(preferences);
        var called = false;
        var applied = await _store.ReconcileHeldApiAsync((_, _, _) =>
        {
            called = true;
            throw new InvalidOperationException("Legacy rows must not be reconciled.");
        });
        Assert.Equal(0, applied);
        Assert.False(called);
        Assert.Equal(1, (await _store.GetDeliveryStatusAsync()).Pending);
        Assert.Single(await _store.ClaimDeliveriesAsync(1, TimeSpan.FromMinutes(1), "worker"));
    }

    [Fact]
    public async Task EarlierSqliteOrphanIsHeldOnceRatherThanRoutedToTodaysEndpoint()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.11/notify/current";
        await _store.SavePreferencesAsync(preferences);
        var entry = await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM notification_deliveries;";
            await command.ExecuteNonQueryAsync();
        }

        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        var held = Assert.Single((await reopened.GetDeliveryStatusAsync()).Items);
        Assert.Equal("dead", held.Status);
        Assert.Equal(entry.Entry.Id, held.EntryId);
        Assert.Null(held.ProtectedDestination);
        Assert.False(await reopened.RetryDeliveryAsync(held.Id));
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.Equal(held.Id, Assert.Single((await restarted.GetDeliveryStatusAsync()).Items).Id);
    }

    private Task WriteLegacyAsync(
        JsonSerializerOptions options,
        List<NotificationEntry> entries,
        NotificationPreferences preferences)
        => Task.WhenAll(
            File.WriteAllTextAsync(
                Path.Join(_root, "notifications", "entries.json"),
                JsonSerializer.Serialize(entries, options)),
            File.WriteAllTextAsync(
                Path.Join(_root, "notifications", "preferences.json"),
                JsonSerializer.Serialize(preferences, options)));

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
