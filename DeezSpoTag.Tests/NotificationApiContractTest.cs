using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationApiContractTest : IDisposable
{
    private readonly string _root;
    private readonly NotificationStore _store;
    private readonly NotificationService _service;
    private readonly NotificationsApiController _controller;

    public NotificationApiContractTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-notify-api-" + Path.GetRandomFileName());
        Directory.CreateDirectory(Path.Join(_root, "notifications"));
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        _service = new NotificationService(_store, new NullClientFactory(), new DeezSpoTagListener(),
            NullLogger<NotificationService>.Instance);
        _controller = new NotificationsApiController(_store, _service, NullLogger<NotificationsApiController>.Instance);
    }

    public void Dispose()
    {
        _service.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   ", "whitespace")]
    [InlineData("not a url", "malformed")]
    [InlineData("https://music.example.test", "formerly valid")]
    public async Task StalePublicApplicationUrlJsonIsIgnoredByRealInputBinding(string value, string description)
    {
        var json = $$"""
            {"provider":"openwa","openWaBaseUrl":"http://192.168.1.10:2785","openWaSessionId":"session-1",
             "openWaChatId":"chat-1","openWaApiKey":"private-key","publicAppBaseUrl":"{{value}}"}
            """;
        var request = await BindJsonAsync(json);

        var saved = Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request));
        var jsonResponse = System.Text.Json.JsonSerializer.Serialize(saved.Value);
        Assert.DoesNotContain("publicAppBaseUrl", jsonResponse, StringComparison.OrdinalIgnoreCase);
        var stored = System.Text.Json.JsonSerializer.Serialize(await _store.LoadPreferencesAsync());
        Assert.DoesNotContain("publicAppBaseUrl", stored, StringComparison.OrdinalIgnoreCase);
        var preferences = await _store.LoadPreferencesAsync();
        Assert.Equal("http://192.168.1.10:2785", preferences.OpenWaBaseUrl);
        Assert.Equal("session-1", preferences.OpenWaSessionId);
        Assert.Equal("chat-1", preferences.OpenWaChatId);
        Assert.Equal("private-key", _store.ReadOpenWaApiKey(preferences.ProtectedOpenWaApiKey!));
    }

    [Fact]
    public async Task OpenWaPreferencesBindWithoutApplicationUrlAndReadBackExactly()
    {
        var request = await BindJsonAsync("""
            {"provider":"openwa","openWaBaseUrl":" http://192.168.1.10:2785 ",
             "openWaSessionId":" session-1 ","openWaChatId":"chat-1","openWaApiKey":"private-key",
             "retentionDays":60,"quietHours":{"enabled":true,"start":"22:00","end":"07:00"}}
            """);

        var saved = Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request));
        var response = System.Text.Json.JsonSerializer.Serialize(saved.Value);
        Assert.DoesNotContain("publicAppBaseUrl", response, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("http://192.168.1.10:2785", response, StringComparison.Ordinal);
        Assert.Contains("session-1", response, StringComparison.Ordinal);
        Assert.Contains("hasOpenWaChatId\":true", response, StringComparison.Ordinal);
        Assert.Contains("hasOpenWaApiKey\":true", response, StringComparison.Ordinal);
        Assert.DoesNotContain("private-key", response, StringComparison.Ordinal);

        var readBack = System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await _controller.GetPreferences()).Value);
        Assert.DoesNotContain("publicAppBaseUrl", readBack, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RetentionDays\":60", readBack, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("22:00", readBack, StringComparison.Ordinal);
        var preferences = await _store.LoadPreferencesAsync();
        Assert.Equal("http://192.168.1.10:2785", preferences.OpenWaBaseUrl);
        Assert.Equal("session-1", preferences.OpenWaSessionId);
        Assert.Equal("chat-1", preferences.OpenWaChatId);
        Assert.Equal("private-key", _store.ReadOpenWaApiKey(preferences.ProtectedOpenWaApiKey!));
        Assert.Equal(60, preferences.RetentionDays);
        Assert.True(preferences.QuietHours.Enabled);
    }

    private static async Task<NotificationsApiController.NotificationPreferencesRequest> BindJsonAsync(string json)
    {
        var formatter = new Microsoft.AspNetCore.Mvc.Formatters.SystemTextJsonInputFormatter(
            new Microsoft.AspNetCore.Mvc.JsonOptions(),
            NullLogger<Microsoft.AspNetCore.Mvc.Formatters.SystemTextJsonInputFormatter>.Instance);
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var metadata = new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider()
            .GetMetadataForType(typeof(NotificationsApiController.NotificationPreferencesRequest));
        var context = new Microsoft.AspNetCore.Mvc.Formatters.InputFormatterContext(
            httpContext, "request", new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary(),
            metadata, (stream, encoding) => new StreamReader(stream, encoding));
        var result = await formatter.ReadRequestBodyAsync(context, System.Text.Encoding.UTF8);
        Assert.False(result.HasError);
        return Assert.IsType<NotificationsApiController.NotificationPreferencesRequest>(result.Model);
    }

    [Fact]
    public async Task QuietHoursTestApiReportsQueuedRatherThanProviderAccepted()
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local);
        await _controller.SavePreferences(new(null, "http://192.168.1.10/notify", "genericWebhook", null, null,
            QuietHours: new() { Enabled = true, Start = now.AddMinutes(-5).ToString("HH:mm"),
                End = now.AddMinutes(5).ToString("HH:mm") }));
        var response = Assert.IsType<OkObjectResult>(await _controller.TestWebhook(CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.Serialize(response.Value);
        Assert.Contains("\"queued\":true", json);
        Assert.Contains("\"accepted\":false", json);
        Assert.Contains("resumeAtUtc", json);
        Assert.Single((await _store.GetDeliveryStatusAsync()).Items);
    }

    [Fact]
    public async Task QuietHoursInvalidPatchDoesNotReplaceSavedSettings()
    {
        var good = new NotificationsApiController.NotificationPreferencesRequest(null, null, null, null, null,
            QuietHours: new() { Enabled = true, Start = "22:00", End = "07:00" });
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(good));
        Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(good with
        { QuietHours = new() { Enabled = true, Start = "22:00", End = "22:00" } }));
        Assert.Equal("07:00", (await _store.LoadPreferencesAsync()).QuietHours.End);
        await _controller.SavePreferences(new(null, null, null, null, 60));
        Assert.True((await _store.LoadPreferencesAsync()).QuietHours.Enabled);
    }

    [Fact]
    public async Task OpenWaKeyRemainsEncryptedInPreferencesAndDeliveriesAcrossRestart()
    {
        const string key = "quiet-encryption-fixture-key";
        var saved = Assert.IsType<OkObjectResult>(await _controller.SavePreferences(new(null, null, "openwa", null, null,
            "http://192.168.1.10:2785", "session", "chat", key)));
        var prefs = await _store.LoadPreferencesAsync();
        Assert.NotEqual(key, prefs.ProtectedOpenWaApiKey);
        var api = System.Text.Json.JsonSerializer.Serialize(saved.Value);
        Assert.DoesNotContain(key, api);
        Assert.DoesNotContain(prefs.ProtectedOpenWaApiKey!, api);
        await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Fixture", "Body"), 30, true);
        var row = Assert.Single((await _store.GetDeliveryStatusAsync()).Items);
        Assert.DoesNotContain(key, row.ProtectedDestination!);
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Join(_root, "notifications", "notifications.db")}");
        await db.OpenAsync();
        await using var query = db.CreateCommand();
        query.CommandText = "SELECT payload_json FROM notification_preferences LIMIT 1";
        var stored = (string)(await query.ExecuteScalarAsync())!;
        Assert.DoesNotContain(key, stored);
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.Equal(key, reopened.ReadOpenWaApiKey((await reopened.LoadPreferencesAsync()).ProtectedOpenWaApiKey!));
        Assert.Equal(key, reopened.ReadOpenWaApiKey(reopened.ReadDeliveryDestination(row)!.ProtectedApiKey!));
    }

    [Fact]
    public async Task QuietHoursPreferencesRoundTripWithoutEnablingByDefault()
    {
        var before = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await _controller.GetPreferences()).Value);
        Assert.Contains("quietHours", before);
        var request = System.Text.Json.JsonSerializer.Deserialize<NotificationsApiController.NotificationPreferencesRequest>(
            """{"quietHours":{"enabled":true,"start":"22:00","end":"07:00","timeZoneId":"Africa/Nairobi"}}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var result = Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request));
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("22:00", json);
        Assert.DoesNotContain("timeZoneId", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("07:00", json);
    }

    [Fact]
    public void EventCatalogExposesEveryKnownKindWithItsLabel()
    {
        var result = Assert.IsType<OkObjectResult>(_controller.GetEventCatalog());
        var events = Assert.IsAssignableFrom<IEnumerable<object>>(result.Value);
        Assert.Equal(NotificationKinds.All.Count, events.Count());
    }

    [Fact]
    public async Task DeliveryStatusAndRetryAreExposed()
    {
        var result = Assert.IsType<OkObjectResult>(await _controller.GetDeliveries());
        Assert.NotNull(result.Value);
        Assert.IsType<NotFoundObjectResult>(await _controller.RetryDelivery("missing-id"));

        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify/test";
        await _store.SavePreferencesAsync(preferences);
        var added = await _store.AddOrCoalesceAsync(
            new NotificationRequest(NotificationKinds.DownloadFailed, "Dead letter", "Body", DedupeKey: "api:dead"),
            30,
            webhookRequested: true);
        await _store.RecordWebhookAttemptAsync(added.Entry.Id, false, null);
        Assert.IsType<OkObjectResult>(await _controller.RetryDelivery(added.Entry.Id));
    }

    [Fact]
    public async Task UnknownKindsInPreferencesAreRejectedRatherThanSilentlyIgnored()
    {
        var request = new NotificationsApiController.NotificationPreferencesRequest(
            new Dictionary<string, NotificationsApiController.NotificationChannelRequest>
            {
                ["not_a_kind"] = new(true, false)
            },
            null, null, null, null);

        var result = Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(request));
        Assert.Contains("not_a_kind", result.Value?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenWaSettingsRejectMissingFieldsPreserveBlankSecretsAndOmitThemFromResponses()
    {
        var request = new NotificationsApiController.NotificationPreferencesRequest(
            null, null, "openwa", null, null, "http://192.168.1.10:2785", "session-a", "private-chat", null);
        Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(request));
        var saved = Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request with { OpenWaApiKey = "private-key" }));
        var json = System.Text.Json.JsonSerializer.Serialize(saved.Value);
        Assert.Contains("openwa", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-key", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-chat", json, StringComparison.Ordinal);
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request with { OpenWaChatId = "", OpenWaApiKey = "" }));
        var preferences = await _store.LoadPreferencesAsync();
        Assert.Equal("private-chat", preferences.OpenWaChatId);
        Assert.NotEqual("private-key", preferences.ProtectedOpenWaApiKey);
        Assert.Equal("private-key", _store.ReadOpenWaApiKey(preferences.ProtectedOpenWaApiKey!));
    }

    [Fact]
    public async Task PreferencesReportOpenWaCredentialStatusWithoutExposingTheKey()
    {
        var fresh = System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await _controller.GetPreferences()).Value);
        Assert.Contains("\"openWaApiKeyStatus\":\"missing\"", fresh, StringComparison.Ordinal);
        Assert.Contains("\"openWaConfigured\":false", fresh, StringComparison.Ordinal);
        Assert.Contains("\"hasOpenWaApiKey\":false", fresh, StringComparison.Ordinal);

        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(
            new(null, null, "openwa", null, null, "http://192.168.1.10:2785", "session-a", "chat-a", "private-key")));
        var configured = System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await _controller.GetPreferences()).Value);
        Assert.Contains("\"openWaApiKeyStatus\":\"configured\"", configured, StringComparison.Ordinal);
        Assert.Contains("\"openWaConfigured\":true", configured, StringComparison.Ordinal);
        Assert.Contains("\"hasOpenWaApiKey\":true", configured, StringComparison.Ordinal);
        Assert.DoesNotContain("private-key", configured, StringComparison.Ordinal);

        var preferences = await _store.LoadPreferencesAsync();
        preferences.ProtectedOpenWaApiKey = "unreadable-blob";
        await _store.SavePreferencesAsync(preferences);
        var unreadable = System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await _controller.GetPreferences()).Value);
        Assert.Contains("\"openWaApiKeyStatus\":\"unreadable\"", unreadable, StringComparison.Ordinal);
        Assert.Contains("\"openWaConfigured\":false", unreadable, StringComparison.Ordinal);
        Assert.Contains("\"hasOpenWaApiKey\":false", unreadable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PartialOpenWaSaveNamesMissingFieldsAndPreservesSavedPreferences()
    {
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(
            new(null, null, "openwa", null, null, "http://192.168.1.10:2785", "session-a", "chat-a", "private-key")));

        var rejected = Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(
            new(null, null, "openwa", null, null, "", "session-b", null, null)));
        Assert.Contains("valid OpenWA base URL and session ID", rejected.Value?.ToString(), StringComparison.Ordinal);
        var preserved = await _store.LoadPreferencesAsync();
        Assert.Equal("http://192.168.1.10:2785", preserved.OpenWaBaseUrl);
        Assert.Equal("session-a", preserved.OpenWaSessionId);

        preserved.ProtectedOpenWaApiKey = null;
        await _store.SavePreferencesAsync(preserved);
        var missingKey = Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(
            new(null, null, "openwa", null, null, null, null, null, null)));
        Assert.Contains("an OpenWA API key", missingKey.Value?.ToString(), StringComparison.Ordinal);

        preserved.ProtectedOpenWaApiKey = "unreadable-blob";
        await _store.SavePreferencesAsync(preserved);
        var unreadableKey = Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(
            new(null, null, "openwa", null, null, null, null, null, null)));
        Assert.Contains("replacement OpenWA API key", unreadableKey.Value?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisconnectWorksWhenSavedKeyCannotBeRead()
    {
        var preferences = await _store.LoadPreferencesAsync();
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session-a";
        preferences.OpenWaChatId = "chat-a";
        preferences.ProtectedOpenWaApiKey = "unreadable-blob";
        await _store.SavePreferencesAsync(preferences);

        Assert.IsType<OkObjectResult>(await _controller.DisconnectOpenWa());
        var disconnected = await _store.LoadPreferencesAsync();
        Assert.Empty(disconnected.OpenWaBaseUrl);
        Assert.Empty(disconnected.OpenWaSessionId);
        Assert.Empty(disconnected.OpenWaChatId);
        Assert.Null(disconnected.ProtectedOpenWaApiKey);
    }

    [Fact]
    public async Task OutageTimingSettingsRoundTripAndValidate()
    {
        var saved = Assert.IsType<OkObjectResult>(await _controller.SavePreferences(
            new(null, null, null, null, null, OutageGraceMinutes: 7, RecoveryStabilityMinutes: 3)));
        var json = System.Text.Json.JsonSerializer.Serialize(saved.Value);
        Assert.Contains("\"outageGraceMinutes\":7", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"recoveryStabilityMinutes\":3", json, StringComparison.OrdinalIgnoreCase);
        var preferences = await _store.LoadPreferencesAsync();
        Assert.Equal(7, preferences.OutageGraceMinutes);
        Assert.Equal(3, preferences.RecoveryStabilityMinutes);

        Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(
            new(null, null, null, null, null, OutageGraceMinutes: -1)));
        Assert.IsType<BadRequestObjectResult>(await _controller.SavePreferences(
            new(null, null, null, null, null, RecoveryStabilityMinutes: 1441)));
        Assert.Equal(7, (await _store.LoadPreferencesAsync()).OutageGraceMinutes);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("processing")]
    [InlineData("failed")]
    [InlineData("dead")]
    public async Task CredentialRemovalCancelsBoundWorkAndPreservesOtherDestinations(string status)
    {
        var request = new NotificationsApiController.NotificationPreferencesRequest(
            null, null, "openwa", null, null, "http://192.168.1.10:2785", "session-a", "private-chat", "private-key");
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request));
        var delivery = await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request with { OpenWaApiKey = "other-private-key" }));
        var unrelated = await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Other", "Body", DedupeKey: "unrelated-removal-fixture"), 30, true);
        // Saving the same key again produces a different encrypted envelope.
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_deliveries SET status = @status, lease_owner = 'fixture-worker' WHERE entry_id = @id";
            command.Parameters.AddWithValue("@status", status);
            command.Parameters.AddWithValue("@id", delivery.Entry.Id);
            await command.ExecuteNonQueryAsync();
        }
        Assert.IsType<OkObjectResult>(await _controller.DisconnectOpenWa());
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        var disconnected = await reopened.LoadPreferencesAsync();
        Assert.Null(disconnected.ProtectedOpenWaApiKey);
        Assert.Empty(disconnected.OpenWaBaseUrl);
        Assert.Empty(disconnected.OpenWaSessionId);
        Assert.Empty(disconnected.OpenWaChatId);
        var rows = (await reopened.GetDeliveryStatusAsync()).Items;
        var cancelled = Assert.Single(rows, row => row.EntryId == delivery.Entry.Id);
        Assert.Equal("cancelled", cancelled.Status);
        Assert.Null(cancelled.ProtectedDestination);
        Assert.False(await reopened.RecordSendStartedAsync(cancelled.Id, "fixture-worker", DateTimeOffset.UtcNow));
        var other = Assert.Single(rows, row => row.EntryId == unrelated.Entry.Id);
        Assert.Equal("pending", other.Status);
        Assert.NotNull(other.ProtectedDestination);
        Assert.IsType<OkObjectResult>(await _controller.DisconnectOpenWa());
    }

    [Fact]
    public async Task DisconnectCancelsAlreadyClaimedSummaryWithoutRevivingSavedDestination()
    {
        var request = new NotificationsApiController.NotificationPreferencesRequest(
            null, null, "openwa", null, null, "http://192.168.1.10:2785", "session-a", "private-chat", "private-key");
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(request));
        var preferences = await _store.LoadPreferencesAsync();
        preferences.Events[NotificationKinds.ProviderUnhealthy] = new NotificationChannelPreference { InApp = true, Webhook = true };
        await _store.SavePreferencesAsync(preferences);
        await _store.ApplyWorkAsync(new NotificationService.NotificationWork(
            new NotificationRequest(NotificationKinds.ProviderUnhealthy, "Offline", "Provider offline",
                DedupeKey: "provider:disconnect-fixture"), null, false, null));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE notification_jobs SET next_attempt_utc = '2000-01-01T00:00:00.0000000+00:00'";
            await command.ExecuteNonQueryAsync();
        }
        var claimed = Assert.Single(await _store.ClaimJobsAsync(10, TimeSpan.FromMinutes(1), "disconnect-worker"));
        var work = System.Text.Json.JsonSerializer.Deserialize<NotificationService.NotificationWork>(
            claimed.PayloadJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.IsType<OkObjectResult>(await _controller.DisconnectOpenWa());
        Assert.Null(await _store.ApplyJobAsync(claimed, "disconnect-worker", work, CancellationToken.None));
        Assert.Empty((await _store.GetDeliveryStatusAsync()).Items);
        Assert.Single(await _store.GetAsync());
    }

    [Fact]
    public async Task DisconnectClearsPartialConnectionWithoutSavedKey()
    {
        var preferences = await _store.LoadPreferencesAsync();
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "partial-session";
        preferences.OpenWaChatId = "partial-chat";
        await _store.SavePreferencesAsync(preferences);
        Assert.IsType<OkObjectResult>(await _controller.DisconnectOpenWa());
        var reopened = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        var saved = await reopened.LoadPreferencesAsync();
        Assert.Empty(saved.OpenWaBaseUrl);
        Assert.Empty(saved.OpenWaSessionId);
        Assert.Empty(saved.OpenWaChatId);
        Assert.Null(saved.ProtectedOpenWaApiKey);
        Assert.IsType<OkObjectResult>(await _controller.SavePreferences(
            new NotificationsApiController.NotificationPreferencesRequest(null, null, "openwa", null, null)));
    }

    [Fact]
    public async Task HeldDeliverySurvivesDismissalAndReassignmentCreatesANewIdentity()
    {
        var entry = await _store.AddOrCoalesceAsync(new(NotificationKinds.DownloadFailed, "Test", "Body"), 30, true);
        await _store.RecordWebhookAttemptAsync(entry.Entry.Id, false, null, duplicateRisk: true);
        await _store.ClearAsync();
        Assert.Empty(await _store.GetAsync());
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.11/notify/private-token";
        await _store.SavePreferencesAsync(preferences);

        Assert.IsType<ConflictObjectResult>(await _controller.ReassignDelivery(entry.Entry.Id));
        Assert.IsType<OkObjectResult>(await _controller.ReassignDelivery(entry.Entry.Id, confirmDuplicateRisk: true));
        var status = await _store.GetDeliveryStatusAsync();
        var replacement = Assert.Single(status.Items, item => item.Status == "pending");
        var original = Assert.Single(status.Items, item => item.Status == "cancelled");
        Assert.Equal(entry.Entry.Id, replacement.EntryId);
        Assert.NotEqual(original.Id, replacement.Id);
        Assert.Empty(await _store.GetAsync());
        var response = Assert.IsType<OkObjectResult>(await _controller.GetDeliveries());
        var json = System.Text.Json.JsonSerializer.Serialize(response.Value);
        Assert.DoesNotContain("private-token", json, StringComparison.Ordinal);
        Assert.DoesNotContain("PayloadJson", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NotificationEndpointsRequireAuthenticationAndAntiforgeryForBrowserWrites()
    {
        var controller = typeof(NotificationsApiController);
        Assert.NotEmpty(controller.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: true));
        Assert.NotEmpty(controller.GetCustomAttributes(typeof(DeezSpoTag.Web.Filters.ApiTokenAwareValidateAntiforgeryAttribute), inherit: true));
        Assert.DoesNotContain(controller.GetMethods().SelectMany(method =>
            method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), inherit: true)), _ => true);
    }

    private sealed class NullClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new NullHandler());
    }

    private sealed class NullHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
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
