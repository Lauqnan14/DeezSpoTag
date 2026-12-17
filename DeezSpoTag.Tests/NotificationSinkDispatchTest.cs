using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationSinkDispatchTest : IDisposable
{
    private readonly string _root;
    private readonly NotificationStore _store;
    private readonly NotificationService _service;
    private readonly RecordingListener _listener = new();

    public NotificationSinkDispatchTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-sink-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        _service = new NotificationService(
            _store,
            new ThrowingHttpClientFactory(),
            _listener,
            NullLogger<NotificationService>.Instance);
    }

    public void Dispose()
    {
        _service.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class RecordingListener : IDeezSpoTagListener
    {
        public int SendCount { get; private set; }
        public System.Collections.Concurrent.ConcurrentQueue<(string Name, object? Payload)> Sent { get; } = new();

        public void Send(string eventName, object? data = null)
        {
            Sent.Enqueue((eventName, data));
            if (eventName == "notificationRaised")
            {
                SendCount++;
            }
        }
    }

    private sealed class ThrowingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => throw new InvalidOperationException("Webhook must not be used when it is disabled.");
    }

    private sealed class RecordingHttpClientFactory : IHttpClientFactory
    {
        private readonly RecordingHandler _handler = new();

        public string? LastBody => _handler.LastBody;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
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

    [Theory]
    [InlineData(null, "OpenWA API key is missing")]
    [InlineData("unreadable-blob", "Saved OpenWA API key cannot be read")]
    public async Task IncompleteOpenWaCredentialDeadLettersWithoutHttpAttempt(string? protectedKey, string expectedReason)
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.OpenWaBaseUrl = "http://192.168.1.10:2785";
        preferences.OpenWaSessionId = "session";
        preferences.OpenWaChatId = "chat";
        preferences.ProtectedOpenWaApiKey = protectedKey;
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        await _service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = _service;
            await sink.RaiseAsync(new NotificationRaiseContext(
                NotificationKinds.DownloadFailed, "Fixture", "Body")
            {
                DedupeKey = "incomplete-credential-fixture"
            });
            NotificationStore.DeliveryStatus? status = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                status = await _store.GetDeliveryStatusAsync();
                if (status.Items.Any(item => item.Status == "dead")) break;
                await Task.Delay(20);
            }

            var row = Assert.Single(status!.Items);
            Assert.Equal("dead", row.Status);
            Assert.Contains(expectedReason, row.LastError, StringComparison.Ordinal);
        }
        finally
        {
            await _service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OutageConfirmationJobInvokesProviderProbeOnce()
    {
        var probes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var service = new NotificationService(
            _store,
            new ThrowingHttpClientFactory(),
            _listener,
            NullLogger<NotificationService>.Instance,
            providerOutageProbe: (slug, _) =>
            {
                probes.Enqueue(slug);
                return Task.CompletedTask;
            });
        await service.ScheduleProviderOutageConfirmationAsync(
            "amazon", "zarz-v2", DateTimeOffset.UtcNow);
        await service.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 0; attempt < 100 && probes.IsEmpty; attempt++)
                await Task.Delay(20);
            Assert.Equal("amazon", Assert.Single(probes));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
        Assert.Empty(await _store.ClaimJobsAsync(10, TimeSpan.FromMinutes(1), "probe-check"));
    }

    [Fact]
    public async Task DuplicateConfirmationEnqueuesCoalesceToOneDurableJobAcrossRetriesAndWorkers()
    {
        var probes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var service = new NotificationService(
            _store,
            new ThrowingHttpClientFactory(),
            _listener,
            NullLogger<NotificationService>.Instance,
            providerOutageProbe: (slug, _) =>
            {
                probes.Enqueue(slug);
                return Task.CompletedTask;
            });
        var due = DateTimeOffset.UtcNow;
        for (var attempt = 0; attempt < 3; attempt++)
            await service.ScheduleProviderOutageConfirmationAsync("amazon", "zarz-v2", due);
        await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.ScheduleProviderOutageConfirmationAsync("amazon", "zarz-v2", due).AsTask()));

        await service.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 0; attempt < 100 && probes.IsEmpty; attempt++)
                await Task.Delay(20);
            await Task.Delay(200);
            Assert.Equal("amazon", Assert.Single(probes));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
        Assert.Empty(await _store.ClaimJobsAsync(10, TimeSpan.FromMinutes(1), "probe-check"));
    }

    [Fact]
    public async Task ProviderConfirmationReconcilerRunsWhenServiceStarts()
    {
        var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new NotificationService(
            _store,
            new ThrowingHttpClientFactory(),
            _listener,
            NullLogger<NotificationService>.Instance,
            providerConfirmationReconciler: _ =>
            {
                reconciled.TrySetResult();
                return Task.CompletedTask;
            });
        await service.StartAsync(CancellationToken.None);
        try
        {
            await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailedConfirmationEnqueueCanBeRetriedAndThenProbesExactlyOnce()
    {
        await _store.LoadPreferencesAsync();
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            using var fixture = connection.CreateCommand();
            fixture.CommandText = """
                CREATE TRIGGER fail_enqueue BEFORE INSERT ON notification_jobs
                BEGIN SELECT RAISE(ABORT, 'private fixture detail'); END;
                """;
            await fixture.ExecuteNonQueryAsync();
        }

        using var failing = new NotificationService(
            _store, new ThrowingHttpClientFactory(), _listener, NullLogger<NotificationService>.Instance);
        var due = DateTimeOffset.UtcNow;
        var error = await Assert.ThrowsAsync<NotificationPersistenceException>(() =>
            failing.ScheduleProviderOutageConfirmationAsync("amazon", "zarz-v2", due).AsTask());
        Assert.DoesNotContain("private", error.ToString(), StringComparison.OrdinalIgnoreCase);

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db")))
        {
            await connection.OpenAsync();
            using var fixture = connection.CreateCommand();
            fixture.CommandText = "DROP TRIGGER fail_enqueue;";
            await fixture.ExecuteNonQueryAsync();
        }

        var probes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var restartedStore = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        using var restarted = new NotificationService(
            restartedStore,
            new ThrowingHttpClientFactory(),
            _listener,
            NullLogger<NotificationService>.Instance,
            providerOutageProbe: (slug, _) =>
            {
                probes.Enqueue(slug);
                return Task.CompletedTask;
            });
        await restarted.ScheduleProviderOutageConfirmationAsync("amazon", "zarz-v2", due);
        await restarted.ScheduleProviderOutageConfirmationAsync("amazon", "zarz-v2", due);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 0; attempt < 100 && probes.IsEmpty; attempt++)
                await Task.Delay(20);
            await Task.Delay(200);
            Assert.Equal("amazon", Assert.Single(probes));
        }
        finally
        {
            await restarted.StopAsync(CancellationToken.None);
        }
    }

    private async Task DrainAsync()
    {
        await _service.StartAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 50 && await _store.GetUnreadCountAsync() == 0; attempt++)
        {
            await Task.Delay(20);
        }
        await _service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SinkRaise_ReachesTheStoreAndPushesInApp()
    {
        INotificationSink sink = _service;
        await sink.RaiseAsync(new NotificationRaiseContext(
            "provider_unhealthy",
            "Tidal provider zarz is unavailable",
            "Provider is rate limited.")
        {
            Severity = "Warning",
            DedupeKey = "provider_unhealthy:tidal:zarz",
            EntityType = "provider",
            EntityId = "zarz",
            Link = "https://example.test/providers/tidal"
        });

        await DrainAsync();

        var entries = await _store.GetAsync();
        var entry = Assert.Single(entries);
        Assert.Equal("provider_unhealthy", entry.Kind);
        Assert.Equal("provider_unhealthy:tidal:zarz", entry.DedupeKey);
        Assert.Equal(NotificationSeverity.Warning, entry.Severity);
        Assert.Equal("provider", entry.EntityType);
        Assert.Equal("zarz", entry.EntityId);
        Assert.Equal("https://example.test/providers/tidal", entry.Link);
        Assert.Equal(1, _listener.SendCount);
    }

    [Fact]
    public async Task SinkRaise_AcceptsDownloadBlocked()
    {
        INotificationSink sink = _service;
        await sink.RaiseAsync(new NotificationRaiseContext(
            "download_blocked",
            "Download parked: staging artifact missing",
            "Completed download abc123 lost its staging artifact.")
        {
            Severity = "Warning",
            DedupeKey = "download_blocked:abc123",
            EntityType = "download",
            EntityId = "abc123"
        });

        await DrainAsync();

        var entry = Assert.Single(await _store.GetAsync());
        Assert.Equal("download_blocked", entry.Kind);
        Assert.Equal(NotificationSeverity.Warning, entry.Severity);
        Assert.Equal(1, _listener.SendCount);
    }

    [Fact]
    public async Task SinkRaise_IgnoresUnknownKinds()
    {
        INotificationSink sink = _service;
        await sink.RaiseAsync(new NotificationRaiseContext("not_a_real_kind", "nope", "nope"));

        await _service.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await _service.StopAsync(CancellationToken.None);

        Assert.Empty(await _store.GetAsync());
        Assert.Equal(0, _listener.SendCount);
    }

    [Fact]
    public async Task RepeatedRaises_CollapseIntoOneUnreadEntry()
    {
        INotificationSink sink = _service;
        for (var index = 0; index < 5; index++)
        {
            await sink.RaiseAsync(new NotificationRaiseContext(
                "download_failed",
                "Download failed: Lil Wayne - Let It All Work Out",
                "All enabled sources were tried.")
            {
                Severity = "Warning",
                DedupeKey = "download_failed:abc123",
                EntityType = "download",
                EntityId = "abc123"
            });
        }

        await DrainAsync();
        await Task.Delay(100);

        var entry = Assert.Single(await _store.GetAsync());
        Assert.Equal("download_failed", entry.Kind);
        Assert.True(entry.OccurrenceCount >= 1);
        Assert.Equal(1, await _store.GetUnreadCountAsync());
    }

    [Fact]
    public async Task WebhookTest_RejectsLoopbackAndLinkLocal_WithoutEverOpeningAConnection()
    {
        // ThrowingHttpClientFactory blows up if PostWebhookAsync ever gets as far as creating an
        // HttpClient, so this proves the SSRF guard rejects the address before any request is
        // attempted rather than merely failing the request afterwards.
        Assert.False(await _service.SendWebhookTestAsync("http://127.0.0.1/notify", CancellationToken.None));
        Assert.False(await _service.SendWebhookTestAsync("http://localhost/notify", CancellationToken.None));
        Assert.False(await _service.SendWebhookTestAsync("http://169.254.169.254/latest/meta-data", CancellationToken.None));
    }

    [Fact]
    public async Task WebhookTest_AllowsPrivateLanAppriseEndpoints()
    {
        var factory = new RecordingHttpClientFactory();
        using var service = new NotificationService(
            _store,
            factory,
            _listener,
            NullLogger<NotificationService>.Instance);

        Assert.True(await service.SendWebhookTestAsync("http://192.168.1.10:8180/notify/deezspotag", CancellationToken.None));
        Assert.False(string.IsNullOrWhiteSpace(factory.LastBody));
    }

    [Fact]
    public async Task WebhookTest_DefaultAppriseMode_RendersTitleAndBodyIntoOneField()
    {
        var factory = new RecordingHttpClientFactory();
        using var service = new NotificationService(
            _store,
            factory,
            _listener,
            NullLogger<NotificationService>.Instance);

        // The reserved .test TLD (RFC 2606) never resolves, and PostWebhookAsync now validates the
        // webhook host against DNS before posting (see OutboundUrlGuard) — use a real, always-
        // resolvable public host so this stays a test of the payload, not of DNS.
        var delivered = await service.SendWebhookTestAsync("http://example.com/notify/deezspotag", CancellationToken.None);

        Assert.True(delivered);
        var body = factory.LastBody;
        Assert.NotNull(body);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(
            "*DeezSpoTag test notification* If you can read this, the webhook is configured correctly.",
            root.GetProperty("body").GetString());
        Assert.False(root.TryGetProperty("title", out _));
        Assert.False(root.TryGetProperty("type", out _));
    }

    [Fact]
    public async Task WebhookTest_NativeAppriseMode_MergesTitleIntoBodyAndSendsType()
    {
        var factory = new RecordingHttpClientFactory();
        using var service = new NotificationService(
            _store,
            factory,
            _listener,
            NullLogger<NotificationService>.Instance);
        var preferences = new NotificationPreferences
        {
            Provider = NotificationTransportProvider.Apprise,
            AppriseMode = ApprisePayloadMode.NativeTitleBody
        };

        var delivered = await service.SendWebhookTestAsync(
            "http://example.com/notify/deezspotag",
            CancellationToken.None,
            preferences);

        Assert.True(delivered);
        using var document = JsonDocument.Parse(factory.LastBody!);
        var root = document.RootElement;
        Assert.Equal(
            "*DeezSpoTag test notification* If you can read this, the webhook is configured correctly.",
            root.GetProperty("body").GetString());
        Assert.Equal("success", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("title", out _));
    }
    [Fact]
    public async Task WebhookTimeoutIsDeliveryFailureWhileCallerCancellationPropagates()
    {
        using var service = new NotificationService(_store, new TimeoutFactory(), _listener,
            NullLogger<NotificationService>.Instance);
        Assert.False(await service.SendWebhookTestAsync("http://192.168.1.10/notify", CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SendWebhookTestAsync("http://192.168.1.10/notify", cancellation.Token));
    }

    [Fact]
    public async Task SlowWebhookDoesNotBlockLaterInAppNotifications()
    {
        var clock = new TestClock();
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify";
        preferences.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        await store.SavePreferencesAsync(preferences);
        var handler = new BlockingHandler();
        using var service = new NotificationService(store, new HandlerFactory(handler), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, "First", "Slow webhook", DedupeKey: "slow"));
            for (var i = 0; i < 200 && !(await store.GetAsync()).Any(e => e.DedupeKey == "slow"); i++) await Task.Delay(10);
            Assert.Contains(await store.GetAsync(), e => e.DedupeKey == "slow");
            clock.Advance(TimeSpan.FromSeconds(61));
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.RaiseAsync(new(NotificationKinds.DownloadFailed, "Second", "Must be visible", DedupeKey: "later"));
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? later = null;
            for (var i = 0; i < 100 && later is null; i++)
            {
                var entries = await store.GetAsync();
                Assert.Contains(entries, item => item.DedupeKey == "slow");
                later = entries.FirstOrDefault(item => item.DedupeKey == "later");
                if (later is null) await Task.Delay(10);
            }

            Assert.NotNull(later);
            Assert.Equal("Must be visible", later!.Body);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    private sealed class TimeoutFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new TimeoutHandler());
    }
    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromException<HttpResponseMessage>(new TaskCanceledException("Simulated HTTP timeout", new TimeoutException()));
    }
    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task SuppressedAnnouncementDoesNotPushAnotherInAppEvent()
    {
        var request = new NotificationRequest(NotificationKinds.AppUpdateAvailable,
            "DeezSpoTag v4 is available", "New release", DedupeKey: "app_update_available:v4");
        Assert.NotNull(await _store.ApplyWorkAsync(new(request, null, false, null)));

        await _service.StartAsync(CancellationToken.None);
        try
        {
            await _service.RaiseAsync(request);
            await Task.Delay(300);

            Assert.Equal(0, _listener.SendCount);
            Assert.Equal(1, Assert.Single(await _store.GetAsync()).OccurrenceCount);
        }
        finally { await _service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task SeparateOutageCyclesProduceSeparateUnreadRecoveries()
    {
        var request = new NotificationRequest(NotificationKinds.ProviderUnhealthy, "Offline", "Provider down", DedupeKey: "provider-cycle");
        var recovery = new NotificationRequest(NotificationKinds.ProviderRecovered, "Online", "Provider up", DedupeKey: "provider-cycle:recovered");
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var offline = await _store.AddOrCoalesceAsync(request, 30);
            Assert.True(offline.IsNewIncident);
            await _store.RemoveAsync([offline.Entry.Id]);
            Assert.True((await _store.AddOrCoalesceAsync(request, 30)).Suppressed);
            await _service.ResolveIncidentAsync("provider-cycle", false, recovery);
            await _service.ResolveIncidentAsync("provider-cycle", false, recovery);
            Assert.Equal(cycle + 1, (await _store.GetAsync()).Count(entry => entry.Kind == NotificationKinds.ProviderRecovered));
        }
        await _store.ClearAsync();
        await _service.ResolveIncidentAsync("provider-cycle", false, recovery);
        Assert.Empty(await _store.GetAsync());
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        public DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan amount) => Interlocked.Add(ref _ticks, amount.Ticks);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task PublicApiEventsProduceOneSummaryPerFixedWindowGroupedByOutcome()
    {
        var clock = new TestClock();
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var listener = new RecordingListener();
        using var service = new NotificationService(store, new ThrowingHttpClientFactory(), listener,
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            async Task RaiseAsync(string kind, string key, string title)
            {
                await service.RaiseAsync(new NotificationRequest(kind, title, title, DedupeKey: key,
                    EntityType: "provider", EntityId: key["provider:".Length..]));
            }

            await RaiseAsync(NotificationKinds.ProviderUnhealthy, "provider:tidal", "Tidal offline");
            await RaiseAsync(NotificationKinds.VerificationRequired, "provider:qobuz", "Qobuz needs verification");
            await RaiseAsync(NotificationKinds.ProviderUnhealthy, "provider:tidal", "Tidal offline repeated");
            for (var attempt = 0; attempt < 100
                && (await store.GetAsync()).Count(entry => entry.Kind == NotificationKinds.ProviderUnhealthy
                    || entry.Kind == NotificationKinds.VerificationRequired) < 2; attempt++)
                await Task.Delay(10);
            clock.Advance(TimeSpan.FromSeconds(4));
            await RaiseAsync(NotificationKinds.ProviderRecovered, "provider:amazon", "Amazon online");
            for (var attempt = 0; attempt < 100
                && !(await store.GetAsync()).Any(entry => entry.Kind == NotificationKinds.ProviderRecovered); attempt++)
                await Task.Delay(10);
            Assert.Empty(listener.Sent.Where(item => item.Name == "summaryToast"));

            clock.Advance(TimeSpan.FromSeconds(5));
            for (var attempt = 0; attempt < 200 && listener.Sent.Count(item => item.Name == "summaryToast") < 1; attempt++)
                await Task.Delay(10);
            var summaries = listener.Sent.Where(item => item.Name == "summaryToast").ToArray();
            using var recovered = JsonDocument.Parse(JsonSerializer.Serialize(summaries[0].Payload));
            Assert.Equal(1, recovered.RootElement.GetProperty("summary").GetProperty("items").GetArrayLength());
            Assert.DoesNotContain("attention", recovered.RootElement.GetProperty("message").GetString()!);
            clock.Advance(TimeSpan.FromSeconds(51));
            for (var attempt = 0; attempt < 200 && listener.Sent.Count(item => item.Name == "summaryToast") < 2; attempt++)
                await Task.Delay(10);
            summaries = listener.Sent.Where(item => item.Name == "summaryToast").ToArray();
            using var problems = JsonDocument.Parse(JsonSerializer.Serialize(summaries[1].Payload));
            Assert.Equal(2, problems.RootElement.GetProperty("summary").GetProperty("items").GetArrayLength());

            await _store.ResolveIncidentAsync("provider:qobuz", manuallyResolved: true);
            clock.Advance(TimeSpan.FromSeconds(10));
            await RaiseAsync(NotificationKinds.ProviderUnhealthy, "provider:qobuz", "Qobuz offline again");
            for (var attempt = 0; attempt < 100
                && !(await store.GetAsync()).Any(entry => entry.Kind == NotificationKinds.ProviderUnhealthy
                    && entry.DedupeKey == "provider:qobuz" && entry.IsOpen); attempt++)
                await Task.Delay(10);
            clock.Advance(TimeSpan.FromSeconds(61));
            for (var attempt = 0; attempt < 200
                && listener.Sent.Count(item => item.Name == "summaryToast") < 3; attempt++)
                await Task.Delay(10);
            Assert.Equal(3, listener.Sent.Count(item => item.Name == "summaryToast"));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task RecoveryThroughTheResolvePathIsGroupedAndRespectsTheInAppChannel()
    {
        var clock = new TestClock();
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var preferences = await store.LoadPreferencesAsync();
        preferences.Events[NotificationKinds.ProviderUnhealthy].InApp = false;
        await store.SavePreferencesAsync(preferences);
        var listener = new RecordingListener();
        using var service = new NotificationService(store, new ThrowingHttpClientFactory(), listener,
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new NotificationRequest(NotificationKinds.ProviderUnhealthy,
                "Tidal offline", "Provider down", DedupeKey: "provider:tidal", EntityType: "provider", EntityId: "tidal"));
            for (var attempt = 0; attempt < 100 && !((await store.GetAsync()).Any()); attempt++) await Task.Delay(10);
            await service.ResolveAsync("provider:tidal", false, "Tidal online", "Provider recovered");
            for (var attempt = 0; attempt < 100
                && !((await store.GetAsync()).Any(entry => entry.Kind == NotificationKinds.ProviderRecovered)); attempt++)
                await Task.Delay(10);
            clock.Advance(TimeSpan.FromSeconds(6));
            await Task.Delay(300);

            Assert.DoesNotContain(listener.Sent, item => item.Name == "summaryToast");
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task LateEventFlushesTheExpiredWindowBeforeStartingTheNext()
    {
        var clock = new TestClock();
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var listener = new RecordingListener();
        using var service = new NotificationService(store, new ThrowingHttpClientFactory(), listener,
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new NotificationRequest(NotificationKinds.ProviderUnhealthy,
                "Tidal offline", "Provider down", DedupeKey: "provider:tidal", EntityType: "provider", EntityId: "tidal"));
            for (var attempt = 0; attempt < 1000 && !listener.Sent.Any(item => item.Name == "notificationRaised"); attempt++)
                await Task.Delay(10);
            clock.Advance(TimeSpan.FromSeconds(61));
            await service.RaiseAsync(new NotificationRequest(NotificationKinds.ProviderUnhealthy,
                "Qobuz offline", "Provider down", DedupeKey: "provider:qobuz", EntityType: "provider", EntityId: "qobuz"));
            // Generous real-time budget: under full-suite parallel load the worker can be
            // starved well past 10s while fake-clock windows still expire instantly.
            for (var attempt = 0; attempt < 3000 && listener.Sent.Count(item => item.Name == "summaryToast") == 0; attempt++)
                await Task.Delay(10);
            using var first = JsonDocument.Parse(JsonSerializer.Serialize(
                listener.Sent.First(item => item.Name == "summaryToast").Payload));
            var firstItems = first.RootElement.GetProperty("summary").GetProperty("items");
            Assert.Equal(1, firstItems.GetArrayLength());
            Assert.Equal("provider:tidal", firstItems[0].GetProperty("label").GetString());

            clock.Advance(TimeSpan.FromSeconds(61));
            for (var attempt = 0; attempt < 3000
                && listener.Sent.Count(item => item.Name == "summaryToast") < 2; attempt++)
                await Task.Delay(10);
            using var second = JsonDocument.Parse(JsonSerializer.Serialize(
                listener.Sent.Last(item => item.Name == "summaryToast").Payload));
            var secondItems = second.RootElement.GetProperty("summary").GetProperty("items");
            Assert.Equal(1, secondItems.GetArrayLength());
            Assert.Equal("provider:qobuz", secondItems[0].GetProperty("label").GetString());
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task AwaitedRaiseCommitsBeforeTheWorkerStartsAndFailsExplicitlyOnShutdown()
    {
        var request = new NotificationRequest(NotificationKinds.DownloadFailed, "Durable", "Body", DedupeKey: "before-start");
        await _service.RaiseAsync(request);
        var restarted = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
        Assert.Single(await restarted.ClaimJobsAsync(1, TimeSpan.FromMinutes(1), "independent-reader"));
        await _service.StopAsync(CancellationToken.None);
        await Assert.ThrowsAsync<NotificationPersistenceException>(() =>
            _service.RaiseAsync(request with { DedupeKey = "after-stop" }).AsTask());
        Assert.Empty(await restarted.ClaimJobsAsync(1, TimeSpan.FromMinutes(1), "independent-reader"));
    }

    [Fact]
    public async Task FailedJobInsertIsReportedWithoutExposingPayloadOrAcknowledgingWork()
    {
        await _store.LoadPreferencesAsync();
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_root, "notifications", "notifications.db"));
        await connection.OpenAsync();
        using var fixture = connection.CreateCommand();
        fixture.CommandText = """
            CREATE TRIGGER fail_enqueue BEFORE INSERT ON notification_jobs
            BEGIN SELECT RAISE(ABORT, 'private fixture detail'); END;
            """;
        await fixture.ExecuteNonQueryAsync();
        var error = await Assert.ThrowsAsync<NotificationPersistenceException>(() =>
            _service.RaiseAsync(new(NotificationKinds.DownloadFailed, "private title", "private payload")).AsTask());
        Assert.DoesNotContain("private", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _store.ClaimJobsAsync(1, TimeSpan.FromMinutes(1), "observer"));
    }

    [Fact]
    public async Task BurstNotificationsAreDurablyAcceptedAndDispatchedInOrder()
    {
        await _service.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 520; i++)
                await _service.RaiseAsync(new(NotificationKinds.DownloadFailed, "Failed", "Track unavailable", DedupeKey: $"burst:{i}"));
            for (var i = 0; i < 1200 && _listener.SendCount < 520; i++) await Task.Delay(20);
            Assert.Equal(520, _listener.SendCount);
        }
        finally { await _service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task TimedOutWebhookKeepsItsRetryAndDoesNotStopTheService()
    {
        var clock = new TestClock();
        var store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance, clock: clock);
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "http://192.168.1.10/notify";
        preferences.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        await store.SavePreferencesAsync(preferences);
        using var service = new NotificationService(store, new TimeoutFactory(), _listener,
            NullLogger<NotificationService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, "Offline", "Provider unavailable", DedupeKey: "timeout-live"));
            for (var i = 0; i < 200 && !(await store.GetAsync()).Any(e => e.DedupeKey == "timeout-live"); i++) await Task.Delay(10);
            Assert.Contains(await store.GetAsync(), e => e.DedupeKey == "timeout-live");
            clock.Advance(TimeSpan.FromSeconds(61));
            NotificationEntry? entry = null;
            for (var i = 0; i < 100; i++)
            {
                entry = (await store.GetAsync()).FirstOrDefault(item => item.EntityType == "public-api"
                    && item.SourceItems!.Any(source => source.Key == "timeout-live"));
                if (entry?.WebhookAttempts > 0) break;
                await Task.Delay(10);
            }
            Assert.NotNull(entry);
            Assert.Equal(1, entry.WebhookAttempts);
            Assert.True(entry.WebhookPending);
            Assert.Equal(0, (await store.GetAsync()).Single(item => item.DedupeKey == "timeout-live").WebhookAttempts);
            Assert.False(service.ExecuteTask!.IsCompleted);
            await service.RaiseAsync(new(NotificationKinds.DownloadFailed, "Later", "Still processes", DedupeKey: "after-timeout"));
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? later = null;
            for (var i = 0; i < 100 && later is null; i++)
            {
                later = (await store.GetAsync()).FirstOrDefault(item => item.DedupeKey == "after-timeout");
                if (later is null) await Task.Delay(10);
            }

            Assert.NotNull(later);
            Assert.Equal("Still processes", later!.Body);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

}
