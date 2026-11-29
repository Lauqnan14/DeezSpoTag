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
