using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     Regression scenarios for cancellation routing: every routed engine (Apple, Qobuz, Deezer)
///     invokes its real cancellation entry point, the shared
///     <see cref="EngineAudioPostDownloadHelper.HandleCancellationAsync"/> backs it, and the
///     <see cref="DeezSpoTagApp"/> escape path reuses the same decisions. Each scenario uses a
///     SQLite-backed queue repository and a recording listener.
/// </summary>
public sealed class DownloadEngineCancellationScenariosTest : IDisposable
{
    private readonly string _root;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _config;
    private readonly DownloadQueueRepository _repo;
    private readonly DownloadCancellationRegistry _registry = new();
    private readonly RecordingListener _listener = new();
    private readonly DownloadRetryScheduler _retryScheduler;
    private readonly ServiceProvider _serviceProvider;

    public DownloadEngineCancellationScenariosTest()
    {
        _root = Path.Join(Path.GetTempPath(), "deezspotag-cancel-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
                ["DataDirectory"] = _root
            })
            .Build();
        _repo = new DownloadQueueRepository(_config, NullLogger<DownloadQueueRepository>.Instance);
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        _retryScheduler = new DownloadRetryScheduler(
            _repo, settingsService, new NoopActivityLogWriter(), _listener,
            NullLogger<DownloadRetryScheduler>.Instance, _registry);
        _serviceProvider = new ServiceCollection().BuildServiceProvider();
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<string> EnqueueAsync(string engine)
    {
        var uuid = $"{engine}-{Guid.NewGuid():N}";
        await _repo.EnqueueAsync(NewQueueItem(uuid, engine), CancellationToken.None);
        return uuid;
    }

    private static DownloadQueueItem NewQueueItem(string uuid, string engine, string status = "queued") =>
        new(
            Id: 0,
            QueueUuid: uuid,
            Engine: engine,
            ArtistName: "Artist",
            TrackTitle: "Track",
            Isrc: null,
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
            DestinationFolderId: null,
            QualityRank: null,
            QueueOrder: null,
            ContentType: null,
            Status: status,
            PayloadJson: string.Empty,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private async Task<string?> GetStatusAsync(string uuid) =>
        (await _repo.GetByUuidAsync(uuid, CancellationToken.None))?.Status;

    private async Task InvokeEngineCancelAsync(string engine, string uuid, CancellationToken ct = default)
    {
        switch (engine)
        {
            case "apple":
            {
                var method = typeof(AppleEngineProcessor).GetMethod(
                    "HandleCanceledQueueItemAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var engineObj = CreateAppleProcessor();
                await (Task)method.Invoke(engineObj, new object?[] { NewQueueItem(uuid, engine), null })!;
                break;
            }
            case "qobuz":
            {
                var method = typeof(QobuzEngineProcessor).GetMethod(
                    "HandleCancellationAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var engineObj = CreateQobuzProcessor();
                await (Task)method.Invoke(engineObj, new object?[] { uuid, null, ct })!;
                break;
            }
            case "deezer":
            {
                var method = typeof(DeezerEngineProcessor).GetMethod(
                    "HandleCancellationAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var engineObj = CreateDeezerProcessor();
                await (Task)method.Invoke(engineObj, new object?[] { uuid, null, ct })!;
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(engine));
        }
    }

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

    private object CreateAppleProcessor()
    {
        var engine = RuntimeHelpers.GetUninitializedObject(typeof(AppleEngineProcessor));
        SetField(engine, "_queueRepository", _repo);
        SetField(engine, "_cancellationRegistry", _registry);
        SetField(engine, "_deezspotagListener", _listener);
        SetField(engine, "_retryScheduler", _retryScheduler);
        SetField(engine, "_serviceProvider", _serviceProvider);
        return engine;
    }

    private object CreateQobuzProcessor()
    {
        var engine = RuntimeHelpers.GetUninitializedObject(typeof(QobuzEngineProcessor));
        SetField(engine, "_queueRepository", _repo);
        SetField(engine, "_cancellationRegistry", _registry);
        SetField(engine, "_deezspotagListener", _listener);
        SetField(engine, "_retryScheduler", _retryScheduler);
        SetField(engine, "_serviceProvider", _serviceProvider);
        return engine;
    }

    private object CreateDeezerProcessor()
    {
        var engine = RuntimeHelpers.GetUninitializedObject(typeof(DeezerEngineProcessor));
        SetField(engine, "_queueRepository", _repo);
        SetField(engine, "_cancellationRegistry", _registry);
        SetField(engine, "_listener", _listener);
        SetField(engine, "_retryScheduler", _retryScheduler);
        SetField(engine, "_serviceProvider", _serviceProvider);
        return engine;
    }

    private async Task InvokeSharedCancelAsync(string uuid)
    {
        var context = new EngineAudioPostDownloadHelper.CancellationHandlingContext(
            _repo, _registry, _listener, _retryScheduler, "shared", _serviceProvider);
        await EngineAudioPostDownloadHelper.HandleCancellationAsync(
            uuid, (QobuzQueueItem?)null, context, CancellationToken.None);
    }

    private DeezSpoTagApp GetApp()
    {
        var app = (DeezSpoTagApp)RuntimeHelpers.GetUninitializedObject(typeof(DeezSpoTagApp));
        SetField(app, "_logger", NullLogger<DeezSpoTagApp>.Instance);
        SetField(app, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        SetField(app, "_retryScheduler", _retryScheduler);
        SetField(app, "_queueRepository", _repo);
        SetField(app, "_cancellationRegistry", _registry);
        SetField(app, "_serviceProvider", _serviceProvider);
        SetField(app, "_executionGate", null);
        app.Listener = _listener;
        return app;
    }

    private static async Task InvokeAppCancelAsync(DeezSpoTagApp app, string uuid)
    {
        var method = typeof(DeezSpoTagApp).GetMethod(
            "HandleUnhandledProcessorCancellationAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(app, new object?[] { NewQueueItem(uuid, "qobuz"), new OperationCanceledException("escaped") })!;
    }

    [Fact]
    public async Task SharedHandler_UserCancel_StaysCanceledWithoutScheduledRetries()
    {
        var uuid = await EnqueueAsync("shared");
        _registry.MarkUserCanceled(uuid);
        await InvokeSharedCancelAsync(uuid);

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.Contains(("updateQueue", "canceled"), _listener.QueueEvents);
        Assert.False(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
        Assert.Null(await _repo.DequeueNextAsync("shared", newestFirst: false, CancellationToken.None));
    }

    [Theory]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("deezer")]
    public async Task RoutedEngines_UserCancel_StaysCanceledWithoutScheduledRetries(string engine)
    {
        var uuid = await EnqueueAsync(engine);
        _registry.MarkUserCanceled(uuid);
        await InvokeEngineCancelAsync(engine, uuid);

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.Contains(("updateQueue", "canceled"), _listener.QueueEvents);
        Assert.False(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
        Assert.Null(await _repo.DequeueNextAsync(engine, newestFirst: false, CancellationToken.None));
    }

    [Theory]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("deezer")]
    public async Task RoutedEngines_UserPause_StaysPaused(string engine)
    {
        var uuid = await EnqueueAsync(engine);
        _registry.MarkUserPaused(uuid);
        await InvokeEngineCancelAsync(engine, uuid);

        Assert.Equal("paused", await GetStatusAsync(uuid));
        Assert.Contains(("updateQueue", "paused"), _listener.QueueEvents);
        Assert.Null(await _repo.DequeueNextAsync(engine, newestFirst: false, CancellationToken.None));
    }

    [Theory]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("deezer")]
    public async Task RoutedEngines_CompletedItem_LateCancel_StaysCompleted(string engine)
    {
        var uuid = await EnqueueAsync(engine);
        await _repo.UpdateStatusAsync(uuid, "completed", cancellationToken: CancellationToken.None);
        _registry.MarkUserCanceled(uuid);
        await InvokeEngineCancelAsync(engine, uuid);

        Assert.Equal("completed", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task SharedHandler_CompletedItem_LateCancel_StaysCompleted()
    {
        var uuid = await EnqueueAsync("shared");
        await _repo.UpdateStatusAsync(uuid, "completed", cancellationToken: CancellationToken.None);
        _registry.MarkUserCanceled(uuid);
        await InvokeSharedCancelAsync(uuid);

        Assert.Equal("completed", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task ConcurrentCompletionAndCancellation_KeepsTerminalWinner()
    {
        var uuid = await EnqueueAsync("shared");
        await _repo.UpdateStatusAsync(uuid, "completed", cancellationToken: CancellationToken.None);
        _registry.MarkUserCanceled(uuid);

        var context = new EngineAudioPostDownloadHelper.CancellationHandlingContext(
            _repo, _registry, _listener, _retryScheduler, "shared", _serviceProvider);
        await Task.WhenAll(
            EngineAudioPostDownloadHelper.HandleCancellationAsync(uuid, (QobuzQueueItem?)null, context, CancellationToken.None),
            EngineAudioPostDownloadHelper.HandleCancellationAsync(uuid, (QobuzQueueItem?)null, context, CancellationToken.None));

        Assert.Equal("completed", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task AppEscape_UserCancel_StaysCanceledWithoutRetry()
    {
        var uuid = await EnqueueAsync("qobuz");
        var app = GetApp();
        _registry.MarkUserCanceled(uuid);
        await InvokeAppCancelAsync(app, uuid);

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.False(_registry.WasUserCanceled(uuid));
        Assert.False(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
        Assert.Null(await _repo.DequeueNextAsync("qobuz", newestFirst: false, CancellationToken.None));
    }

    [Fact]
    public async Task AppEscape_UserPause_StaysPausedWithoutRetry()
    {
        var uuid = await EnqueueAsync("qobuz");
        var app = GetApp();
        _registry.MarkUserPaused(uuid);
        await InvokeAppCancelAsync(app, uuid);

        Assert.Equal("paused", await GetStatusAsync(uuid));
        Assert.False(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AppEscape_CompletedItem_LateCancel_StaysCompleted()
    {
        var uuid = await EnqueueAsync("qobuz");
        await _repo.UpdateStatusAsync(uuid, "completed", cancellationToken: CancellationToken.None);
        var app = GetApp();
        _registry.MarkUserCanceled(uuid);
        await InvokeAppCancelAsync(app, uuid);

        Assert.Equal("completed", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task AppEscape_StallTimeout_UsesFailurePolicy()
    {
        var uuid = await EnqueueAsync("qobuz");
        var app = GetApp();
        _registry.MarkTimedOut(uuid);
        await InvokeAppCancelAsync(app, uuid);

        // The existing timeout recovery queues the item for retry (queued status with a
        // scheduled retry recorded); a stall must not read as a user cancellation or pause.
        Assert.Equal("queued", await GetStatusAsync(uuid));
        Assert.True(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Restart_CanceledItem_IsNotRequeued()
    {
        var uuid = await EnqueueAsync("apple");
        _registry.MarkUserCanceled(uuid);
        await InvokeEngineCancelAsync("apple", uuid);

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.Null(await _repo.DequeueNextAsync("apple", newestFirst: false, CancellationToken.None));

        // Simulate a restart: a fresh repository over the same database preserves the
        // cancellation state and does not offer the item for processing again.
        var restartedRepo = new DownloadQueueRepository(_config, NullLogger<DownloadQueueRepository>.Instance);
        Assert.Equal("canceled", (await restartedRepo.GetByUuidAsync(uuid, CancellationToken.None))?.Status);
        Assert.Null(await restartedRepo.DequeueNextAsync("apple", newestFirst: false, CancellationToken.None));
    }

    [Theory]
    [InlineData("apple")]
    [InlineData("qobuz")]
    [InlineData("deezer")]
    public async Task RoutedEngines_AlreadyCancelledToken_StillTransitionsBookkeeping(string engine)
    {
        var uuid = await EnqueueAsync(engine);
        _registry.MarkUserCanceled(uuid);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await InvokeEngineCancelAsync(engine, uuid, cts.Token);

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.Contains(("updateQueue", "canceled"), _listener.QueueEvents);
    }

    [Fact]
    public async Task UpdateStatusUnlessTerminal_RefusesCompletedRows()
    {
        var uuid = await EnqueueAsync("shared");
        await _repo.UpdateStatusAsync(uuid, "completed", cancellationToken: CancellationToken.None);
        Assert.False(await _repo.UpdateStatusUnlessTerminalAsync(uuid, "canceled", cancellationToken: CancellationToken.None));
        Assert.Equal("completed", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task UpdateStatusUnlessTerminal_RefusesUnavailableRows()
    {
        var uuid = await EnqueueAsync("shared");
        await _repo.UpdateStatusAsync(uuid, "unavailable", cancellationToken: CancellationToken.None);
        Assert.False(await _repo.UpdateStatusUnlessTerminalAsync(uuid, "canceled", cancellationToken: CancellationToken.None));
        Assert.Equal("unavailable", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task UpdateStatusUnlessTerminal_WritesQueuedRow()
    {
        var uuid = await EnqueueAsync("shared");
        Assert.True(await _repo.UpdateStatusUnlessTerminalAsync(uuid, "canceled", cancellationToken: CancellationToken.None));
        Assert.Equal("canceled", await GetStatusAsync(uuid));
    }

    [Theory]
    [InlineData("DeezSpoTag.Services.Download.Amazon.AmazonQueueItem", "amazon")]
    [InlineData("DeezSpoTag.Services.Download.Tidal.TidalQueueItem", "tidal")]
    [InlineData("DeezSpoTag.Services.Download.SoundCloud.SoundCloudQueueItem", "soundcloud")]
    [InlineData("DeezSpoTag.Services.Download.Soulseek.SoulseekQueueItem", "soulseek")]
    public async Task SharedPathEngines_UserCancel_StaysCanceled(string payloadTypeName, string engine)
    {
        // The four engines that reach cancellation through EngineQueueProcessorHelper —
        // the actual cancellation entry point — must produce the same user-cancel outcome.
        var helperType = typeof(DeezSpoTag.Services.Download.Soulseek.SoulseekEngineProcessor).Assembly.GetType(
            "DeezSpoTag.Services.Download.Shared.EngineQueueProcessorHelper")!;
        var payloadType = helperType.Assembly.GetType(payloadTypeName)!;
        var depsType = helperType.GetNestedType("ProcessorDeps", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var workContextType = helperType
            .GetNestedType("QueueWorkContext`1", BindingFlags.NonPublic)!
            .MakeGenericType(payloadType);
        var callbacksType = helperType
            .GetNestedType("ProcessorCallbacks`1", BindingFlags.NonPublic)!
            .MakeGenericType(payloadType);

        var uuid = await EnqueueAsync(engine);
        _registry.MarkUserCanceled(uuid);

        var deps = Activator.CreateInstance(depsType, new object?[]
        {
            _repo, _registry,
            new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance),
            _listener, _retryScheduler, _serviceProvider,
            null, null, null, null, NullLogger<DownloadQueueRepository>.Instance,
        });
        var workContext = Activator.CreateInstance(workContextType, new object?[]
        {
            NewQueueItem(uuid, engine),
            null,
            engine,
            deps,
            Activator.CreateInstance(callbacksType),
            new DeezSpoTagSettings(),
            CancellationToken.None,
        });
        var method = helperType
            .GetMethod("HandleCanceledProcessingAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(payloadType);
        await (Task)method.Invoke(null, new object?[] { workContext, new OperationCanceledException("escaped"), CancellationToken.None })!;

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.Contains(("updateQueue", "canceled"), _listener.QueueEvents);
        Assert.False(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task UpdateStatusUnlessTerminal_RefusesCanceledRows_ExceptCanceledTarget()
    {
        var uuid = await EnqueueAsync("shared");
        Assert.True(await _repo.UpdateStatusUnlessTerminalAsync(uuid, "canceled", cancellationToken: CancellationToken.None));
        Assert.Equal("canceled", await GetStatusAsync(uuid));

        // A late pause must not overwrite the durable cancellation.
        Assert.False(await _repo.UpdateStatusUnlessTerminalAsync(uuid, "paused", cancellationToken: CancellationToken.None));
        Assert.Equal("canceled", await GetStatusAsync(uuid));

        // Rewriting as canceled remains allowed (idempotent re-cancel).
        Assert.True(await _repo.UpdateStatusUnlessTerminalAsync(uuid, "canceled", cancellationToken: CancellationToken.None));
        Assert.Equal("canceled", await GetStatusAsync(uuid));
    }

    [Fact]
    public async Task SharedHandler_UserPauseAfterCancel_StaysCanceled()
    {
        var uuid = await EnqueueAsync("shared");
        _registry.MarkUserCanceled(uuid);
        await InvokeSharedCancelAsync(uuid);
        Assert.Equal("canceled", await GetStatusAsync(uuid));

        _registry.MarkUserPaused(uuid);
        await InvokeSharedCancelAsync(uuid);
        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.Null(await _repo.DequeueNextAsync("shared", newestFirst: false, CancellationToken.None));
    }

    [Fact]
    public async Task SharedHandler_OtherBranchWithCancelledToken_CompletesWithoutRescuingCancellation()
    {
        var uuid = await EnqueueAsync("shared");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var context = new EngineAudioPostDownloadHelper.CancellationHandlingContext(
            _repo, _registry, _listener, _retryScheduler, "shared", _serviceProvider);

        // The handler must complete its bookkeeping (status write + retry scheduling) even
        // though the processing token is already cancelled, and must not resurrect the item.
        await EngineAudioPostDownloadHelper.HandleCancellationAsync(uuid, (QobuzQueueItem?)null, context, cts.Token);

        Assert.Equal("cancelled", await GetStatusAsync(uuid));
        Assert.False(await _repo.HasScheduledRetriesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SharedHandler_UserCancel_ClearsPublicApiUnverifiedFlag()
    {
        var uuid = await EnqueueAsync("shared");
        await _repo.MarkPublicApiUnverifiedWhenQueuedAsync(uuid, true, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.True((await _repo.GetPublicApiRetryStampAsync(uuid, CancellationToken.None))!.Value.UnverifiedWhenQueued);

        _registry.MarkUserCanceled(uuid);
        await InvokeSharedCancelAsync(uuid);

        Assert.Equal("canceled", await GetStatusAsync(uuid));
        Assert.False((await _repo.GetPublicApiRetryStampAsync(uuid, CancellationToken.None))!.Value.UnverifiedWhenQueued);
    }

    private sealed class RecordingListener : IDeezSpoTagListener
    {
        public List<string> Events { get; } = new();
        public List<(string EventName, string? Status)> QueueEvents { get; } = new();

        public void Send(string eventName, object? data = null)
        {
            Events.Add(eventName);
            if (eventName == "updateQueue" && data != null)
            {
                var status = data.GetType().GetProperty("status", BindingFlags.Public | BindingFlags.Instance)?.GetValue(data)?.ToString();
                QueueEvents.Add((eventName, status));
            }
        }
    }

    private sealed class NoopActivityLogWriter : IActivityLogWriter
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
    }
}
