using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Server-side homepage cache: a validated snapshot is retained for a day while the
/// background worker owns eight-hour freshness, and a failed refresh never removes it.
/// </summary>
public sealed class HomeCacheRefreshTest
{
    private static readonly FieldInfo HomeCacheField =
        typeof(ApiController).GetField("HomeCache", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly FieldInfo HomeCacheLockField =
        typeof(ApiController).GetField("HomeCacheLock", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo ResolveMethod =
        typeof(ApiController).GetMethod("ResolveHomeCacheResult", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo StoreMethod =
        typeof(ApiController).GetMethod("StoreHomeCacheResult", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo PayloadMethod =
        typeof(ApiController).GetMethod("TryGetHomeCachePayload", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static Dictionary<string, (DateTimeOffset Stamp, object Payload)> HomeCache =>
        (Dictionary<string, (DateTimeOffset Stamp, object Payload)>)HomeCacheField.GetValue(null)!;

    private static object HomeCacheLock => HomeCacheLockField.GetValue(null)!;

    [Fact]
    public void HomeSnapshotIsServedWithinRetentionAndRefreshDoesNotDeleteIt()
    {
        var key = "home:test:" + Guid.NewGuid();
        var payload = new object();
        var cache = HomeCache;
        var cacheLock = HomeCacheLock;
        try
        {
            StoreMethod.Invoke(null, [key, true, payload]);
            Assert.Same(payload, ResolveMethod.Invoke(null, [key, true, false, false, null]));

            // Nine hours old: past the eight-hour freshness window but still retained.
            lock (cacheLock) { cache[key] = (DateTimeOffset.UtcNow.AddHours(-9), payload); }
            Assert.Same(payload, ResolveMethod.Invoke(null, [key, true, false, false, null]));

            // An explicit refresh bypasses the snapshot but must not remove it.
            Assert.Null(ResolveMethod.Invoke(null, [key, true, false, true, null]));
            lock (cacheLock) { Assert.True(cache.ContainsKey(key)); }

            var args = new object?[] { key, null, null };
            Assert.True((bool)PayloadMethod.Invoke(null, args)!);
            Assert.Same(payload, args[2]);

            // Beyond the one-day retention the snapshot is no longer served.
            lock (cacheLock) { cache[key] = (DateTimeOffset.UtcNow.AddHours(-25), payload); }
            Assert.Null(ResolveMethod.Invoke(null, [key, true, false, false, null]));
        }
        finally
        {
            lock (cacheLock) { cache.Remove(key); }
        }
    }

    [Fact]
    public void RefreshRegistryTracksLatestScopeAndPrunesOnlyOldEntries()
    {
        var registry = new HomeCacheRefreshRegistry();
        var first = new HomeCacheRefreshRequest("home:a", "Africa/Nairobi", "user:a");
        registry.Touch(first);
        registry.Touch(first with { TimeZone = "Europe/London" });

        var snapshot = registry.Snapshot();
        Assert.Single(snapshot);
        Assert.Equal("Europe/London", snapshot[0].TimeZone);

        registry.Prune(DateTimeOffset.UtcNow.AddDays(-1));
        Assert.Equal(1, registry.Count);
        registry.Prune(DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task BackgroundRefreshFailureKeepsRetainedHomeSnapshot()
    {
        var scope = "worker:" + Guid.NewGuid();
        var key = $"home:{scope}:default:default";
        var payload = new { sections = Array.Empty<object>() };
        var stamp = DateTimeOffset.UtcNow.AddHours(-9);
        var cache = HomeCache;
        var cacheLock = HomeCacheLock;
        var directory = Path.Combine(Path.GetTempPath(), "home-refresh-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);

        lock (cacheLock) { cache[key] = (stamp, payload); }
        ApiController.HomeRefreshRegistry.Clear();
        ApiController.HomeRefreshRegistry.Touch(new HomeCacheRefreshRequest(key, null, scope));
        try
        {
            var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            typeof(DeezSpoTagSettingsService).GetField("_configFolder", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settings, directory);
            var settingsFile = Path.Combine(directory, "config.json");
            typeof(DeezSpoTagSettingsService).GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settings, settingsFile);
            File.WriteAllText(settingsFile, "{\"deezerCountry\":\"GH\"}");
            // Warm the settings service so the assertion measures the worker, not its first load.
            settings.LoadSettings();

            var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var services = new ServiceCollection()
                .AddSingleton(new ApiController.ApiControllerDependencies
                {
                    Logger = new CapturingLogger<ApiController>(logs),
                    DeezerClient = null!,
                    DeezerGatewayService = new DeezerGatewayService(NullLogger<DeezerGatewayService>.Instance),
                    SettingsService = settings,
                    LoginStorage = null!,
                    LibraryConfigStore = null!,
                    ArtistPageCache = null!,
                    MusicServices = new ApiController.ApiControllerMusicServices(null!, null!, null!, null!, null!, null!, null!),
                    TracklistSongCacheStore = null!,
                    CrossDeviceSyncService = null!,
                    TidalAccessTokenProvider = null!,
                    AudiomackArtistLocation = null!
                })
                .BuildServiceProvider();
            using var worker = new HomeCacheRefreshHostedService(
                services.GetRequiredService<IServiceScopeFactory>(),
                new CapturingLogger<HomeCacheRefreshHostedService>(logs));

            await worker.StartAsync(CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(2));
            await worker.StopAsync(CancellationToken.None);
            Assert.True(logs.Any(line => line.Contains("Error fetching home data")),
                "The background refresh never attempted the tracked scope:\n" + string.Join("\n", logs));

            lock (cacheLock)
            {
                Assert.True(cache.TryGetValue(key, out var retained));
                Assert.Equal(stamp, retained.Stamp);
                Assert.Same(payload, retained.Payload);
            }
        }
        finally
        {
            lock (cacheLock) { cache.Remove(key); }
            ApiController.HomeRefreshRegistry.Clear();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void SpotifyHomeFeedDefaultsToEightHourRefresh()
    {
        Assert.Equal(8, new DeezSpoTagSettings().SpotifyHomeFeedAutoRefreshHours);
    }

    [Fact]
    public async Task EmptyMappedHomeResponseDoesNotReplaceRetainedSnapshot()
    {
        var state = new GatewayState { PageResultsJson = "{\"sections\":[]}" };
        var (controller, directory) = CreateHomeController(state);
        var scope = "empty:" + Guid.NewGuid();
        var key = $"home:{scope}:default:default";
        var payload = new { sections = new object[] { new { title = "Kept" } } };
        var stamp = DateTimeOffset.UtcNow.AddHours(-9);
        var cache = HomeCache;
        var cacheLock = HomeCacheLock;
        lock (cacheLock) { cache[key] = (stamp, payload); }
        try
        {
            var result = await controller.RefreshHomeCacheAsync(new HomeCacheRefreshRequest(key, null, scope), CancellationToken.None);
            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.Same(payload, ok.Value);
            Assert.Equal(1, state.PageRequests);
            lock (cacheLock)
            {
                Assert.Equal(stamp, cache[key].Stamp);
                Assert.Same(payload, cache[key].Payload);
            }
        }
        finally
        {
            lock (cacheLock) { cache.Remove(key); }
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ConcurrentHomeRefreshesShareOneUpstreamFetch()
    {
        var state = new GatewayState { HoldPage = true };
        var (controller, directory) = CreateHomeController(state);
        var scope = "concurrent:" + Guid.NewGuid();
        var key = $"home:{scope}:default:default";
        var payload = new { sections = new object[] { new { title = "Old" } } };
        var cache = HomeCache;
        var cacheLock = HomeCacheLock;
        lock (cacheLock) { cache[key] = (DateTimeOffset.UtcNow.AddHours(-9), payload); }
        try
        {
            var request = new HomeCacheRefreshRequest(key, null, scope);
            var first = controller.RefreshHomeCacheAsync(request, CancellationToken.None);
            var second = controller.RefreshHomeCacheAsync(request, CancellationToken.None);
            await state.PageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            Assert.Equal(1, state.PageRequests);
            state.PageRelease.TrySetResult();
            var results = await Task.WhenAll(first, second);
            Assert.Equal(1, state.PageRequests);
            Assert.All(results, result => Assert.IsType<OkObjectResult>(result));
            lock (cacheLock)
            {
                Assert.NotSame(payload, cache[key].Payload);
                Assert.Same(cache[key].Payload, Assert.IsType<OkObjectResult>(results[0]).Value);
                Assert.Same(cache[key].Payload, Assert.IsType<OkObjectResult>(results[1]).Value);
            }
        }
        finally
        {
            lock (cacheLock) { cache.Remove(key); }
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task GatewayHomePageHonorsCallerCancellation()
    {
        var state = new GatewayState { HoldUntilCancelled = true };
        var gateway = CreateGateway(state);
        using var cts = new CancellationTokenSource();
        var call = gateway.GetHomePageAsync("en", cts.Token);
        await state.PageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static DeezerGatewayService CreateGateway(GatewayState state)
    {
        var sessionManager = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => new StubGatewayHandler(state));
        var gateway = new DeezerGatewayService(NullLogger<DeezerGatewayService>.Instance);
        gateway.SetSessionManager(sessionManager);
        return gateway;
    }

    private static (ApiController Controller, string Directory) CreateHomeController(GatewayState state)
    {
        var directory = Path.Combine(Path.GetTempPath(), "home-controller-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        typeof(DeezSpoTagSettingsService).GetField("_configFolder", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settings, directory);
        var file = Path.Combine(directory, "config.json");
        File.WriteAllText(file, "{\"deezerLanguage\":\"en\"}");
        typeof(DeezSpoTagSettingsService).GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settings, file);
        settings.LoadSettings();

        var controller = new ApiController(new ApiController.ApiControllerDependencies
        {
            Logger = NullLogger<ApiController>.Instance,
            DeezerClient = null!,
            DeezerGatewayService = CreateGateway(state),
            SettingsService = settings,
            LoginStorage = new StubLoginStorage(),
            LibraryConfigStore = null!,
            ArtistPageCache = null!,
            MusicServices = new ApiController.ApiControllerMusicServices(null!, null!, null!, null!, null!, null!, null!),
            TracklistSongCacheStore = null!,
            CrossDeviceSyncService = null!,
            TidalAccessTokenProvider = null!,
            AudiomackArtistLocation = null!
        })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, directory);
    }

    private sealed class GatewayState
    {
        public int PageRequests;
        public bool HoldPage;
        public bool HoldUntilCancelled;
        public string PageResultsJson = "{\"sections\":[{\"title\":\"Discover\",\"layout\":\"row\",\"items\":[{\"id\":\"123\",\"type\":\"track\",\"title\":\"Song\",\"subtitle\":\"Artist\",\"source\":\"deezer\",\"cover\":{\"md5\":\"abc123\",\"type\":\"cover\"}}]}]}";
        public TaskCompletionSource PageStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PageRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class StubGatewayHandler(GatewayState state) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (query["api_token"] is null or "null")
            {
                return Json("{\"results\":{\"checkForm\":\"test-token\"},\"error\":null}");
            }

            Interlocked.Increment(ref state.PageRequests);
            state.PageStarted.TrySetResult();
            if (state.HoldUntilCancelled)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (state.HoldPage)
            {
                await state.PageRelease.Task.WaitAsync(cancellationToken);
            }
            return Json($"{{\"results\":{state.PageResultsJson},\"error\":null}}");
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class StubLoginStorage : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(new LoginData());
        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private sealed class CapturingLogger<T>(System.Collections.Concurrent.ConcurrentQueue<string> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue($"{logLevel}: {formatter(state, exception)} {exception?.GetType().Name}: {exception?.Message}");
    }
}
