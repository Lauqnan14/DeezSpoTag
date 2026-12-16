using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Hubs;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A stored public download session that transitions back to usable (silent keep-alive
/// recovery after a gateway reissue, or a completed verification) must release the failed
/// rows that were waiting on exactly that provider, without user action. The coordinator
/// raises StateChanged only on usable/not-usable transitions; the notifier is the bridge.
/// This test observes real blocked queue rows: the transition records the verification
/// epoch, and the guarded requeue transition releases only the recovered provider's row.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class PublicApiSessionRecoveryTriggerTest : IDisposable
{
    private readonly string _root;
    private readonly string? _previousDataRoot;

    public PublicApiSessionRecoveryTriggerTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-recovery-trigger-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataRoot);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public async Task UsableTransition_RecordsTheVerificationEpochAndReleasesWaitingRows()
    {
        var blockedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        SeedUsableSession("amazon", DateTimeOffset.UtcNow.AddMinutes(-1));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
                ["DataDirectory"] = _root
            })
            .Build();
        var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var initial = settings.LoadSettings();
        initial.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(initial);
        var store = new PublicApiSessionVerificationStore(settings);
        var coordinator = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
        var verification = new VerificationRetryService(
            repository, store, settings, new NullActivityLogWriter(),
            NullLogger<VerificationRetryService>.Instance);
        await using var services = new ServiceCollection()
            .AddSingleton(repository)
            .AddSingleton(store)
            .AddSingleton(coordinator)
            .AddSingleton(verification)
            .BuildServiceProvider();
        var logger = new CapturingNotifierLogger();
        var notifier = new DeezerConnectionStateNotifier(
            null!, coordinator, new FakeHubContext(), services, logger);

        await SeedBlockedRowAsync(repository, "amazon", "blocked-amazon", "failed", blockedAt);
        await SeedBlockedRowAsync(repository, "qobuz", "blocked-qobuz", "failed", blockedAt);
        await SeedBlockedRowAsync(repository, "amazon", "canceled-amazon", "canceled", blockedAt);

        Assert.True(
            await coordinator.HasGatewayConfirmedSessionAsync("amazon", CancellationToken.None),
            "Seeded session must read as gateway-confirmed; file: "
            + File.ReadAllText(Path.Join(_root, "amazon", "zarz-signed-session.json")));

        // A not-usable transition is a rejection: it must not record a verification epoch.
        InvokeStateChanged(coordinator, notifier, new("amazon", false, true));
        Assert.Null(store.GetLastVerifiedAtUtc("amazon"));

        // A usable transition (silent recovery or completed verification) records the epoch
        // through the recovery bridge. The sweep is fire-and-forget, so completion is
        // observed by polling the durable store, bounded but not order-dependent.
        InvokeStateChanged(coordinator, notifier, new("amazon", true, false));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (store.GetLastVerifiedAtUtc("amazon") is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        if (store.GetLastVerifiedAtUtc("amazon") is null)
        {
            Assert.Fail(
                "The recovery sweep did not record the verification epoch. Notifier warnings: "
                + string.Join(" | ", logger.Messages));
        }

        // The guarded requeue transition the app performs for a released row: only the
        // recovered provider's blocked row moves; the other provider and the canceled row
        // remain untouched.
        var recoveryOutcome = await verification.OnSessionsVerifiedDetailedAsync(
            new[] { "amazon" },
            async (uuid, epoch, _, token) =>
            {
                var observed = await repository.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await repository.TryRequeueVerifiedRetryAsync(observed, null, null, 3, epoch, token);
            },
            CancellationToken.None);

        Assert.Equal(1, recoveryOutcome.Released);
        Assert.Equal("queued", (await repository.GetByUuidAsync("blocked-amazon"))!.Status);
        Assert.Equal("failed", (await repository.GetByUuidAsync("blocked-qobuz"))!.Status);
        Assert.Equal("canceled", (await repository.GetByUuidAsync("canceled-amazon"))!.Status);
        Assert.Empty(logger.Messages);
    }

    private async Task SeedBlockedRowAsync(
        DownloadQueueRepository repository, string provider, string uuid, string status, DateTimeOffset blockedAt)
    {
        var payload = new JsonObject
        {
            ["Engine"] = provider,
            ["Title"] = "Track " + uuid,
            ["Artist"] = "Artist " + uuid,
            ["FallbackPlan"] = new JsonArray
            {
                new JsonObject
                {
                    ["StepId"] = "step-0",
                    ["Engine"] = provider,
                    ["Quality"] = "27",
                    ["RequiredInputs"] = new JsonArray(),
                    ["ResolutionStrategy"] = "direct_url"
                }
            },
            ["FallbackHistory"] = new JsonArray
            {
                new JsonObject
                {
                    ["StepId"] = "step-0",
                    ["Status"] = "failed",
                    ["ErrorClass"] = "provider_verification_required",
                    ["Detail"] = $"{provider} public download verification is required.",
                    ["Generation"] = 1,
                    ["FailureStage"] = "acquisition",
                    ["RecordedAtUtc"] = blockedAt.ToString("O")
                }
            },
            ["RetryGeneration"] = 1,
            ["AutoIndex"] = 0
        };
        await repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0,
            QueueUuid: uuid,
            Engine: provider,
            ArtistName: "Artist " + uuid,
            TrackTitle: "Track " + uuid,
            Isrc: "ISRC" + Guid.NewGuid().ToString("N")[..10],
            DeezerTrackId: null,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: null,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: null,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: null,
            DestinationFolderId: 1,
            QualityRank: null,
            QueueOrder: null,
            ContentType: "stereo",
            Status: status,
            PayloadJson: payload.ToJsonString(),
            Progress: 0,
            Downloaded: 0,
            Failed: status == "failed" ? 1 : 0,
            Error: status == "failed" ? $"{provider} public download verification is required." : null,
            CreatedAt: blockedAt.AddHours(-1),
            UpdatedAt: blockedAt));
    }

    private sealed class CapturingNotifierLogger : ILogger<DeezerConnectionStateNotifier>
    {
        public List<string> Messages { get; } = new();

        IDisposable ILogger.BeginScope<TState>(TState state) => null!;

        bool ILogger.IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private static void InvokeStateChanged(
        ZarzSignedSessionCoordinator coordinator,
        DeezerConnectionStateNotifier notifier,
        ZarzSessionStateChangedEventArgs args)
    {
        var handler = typeof(DeezerConnectionStateNotifier)
            .GetMethod("HandlePublicDownloadSessionStateChanged", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(handler);
        handler!.Invoke(notifier, [coordinator, args]);
    }

    private void SeedUsableSession(string provider, DateTimeOffset gatewayConfirmedAtUtc)
    {
        var path = Path.Join(_root, provider, "zarz-signed-session.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new ZarzSignedSession
        {
            InstallId = "install-fixture",
            SessionId = "session-fixture",
            SessionSecret = "secret-fixture",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
            GatewayConfirmedAtUtc = gatewayConfirmedAtUtc
        }));
    }

    private sealed class NullActivityLogWriter : IActivityLogWriter
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
    }

    private sealed class FakeHubContext : IHubContext<CrossDeviceSyncHub>
    {
        public IHubClients Clients { get; } = new FakeHubClients();

        public IGroupManager Groups { get; } = new FakeGroupManager();
    }

    private sealed class FakeHubClients : IHubClients
    {
        public IClientProxy All => new FakeClientProxy();

        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new FakeClientProxy();

        public IClientProxy Client(string connectionId) => new FakeClientProxy();

        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new FakeClientProxy();

        public IClientProxy Group(string groupName) => new FakeClientProxy();

        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds)
            => new FakeClientProxy();

        public IClientProxy User(string userId) => new FakeClientProxy();

        public IClientProxy Users(IReadOnlyList<string> userIds) => new FakeClientProxy();

        public IClientProxy Groups(IReadOnlyList<string> groupNames) => new FakeClientProxy();
    }

    private sealed class FakeClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] arguments, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SendToGroupAsync(string groupName, string method, object?[] arguments, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
