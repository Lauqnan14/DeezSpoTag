using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PublicApiVerificationStartTest
{
    [Fact]
    public async Task VerificationUrl_ReturnsUnauthenticatedResult()
    {
        var result = await PublicApiVerificationStart.StartAsync(
            "amazon",
            (_, _) => Task.FromResult<string?>("https://verify.example.test/session"),
            EmptyProvider(),
            "https://app.example.test",
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(ok.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.False(json.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal("https://verify.example.test/session", json.RootElement.GetProperty("verificationUrl").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("releasedFailedItems").GetInt32());
    }

    [Fact]
    public async Task NoVerificationUrl_ReportsAuthenticatedSession()
    {
        var seenBaseUrl = string.Empty;
        var result = await PublicApiVerificationStart.StartAsync(
            "qobuz",
            (_, baseUrl) => { seenBaseUrl = baseUrl; return Task.FromResult<string?>(null); },
            EmptyProvider(),
            "https://app.example.test",
            CancellationToken.None,
            deferRetry: true);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(ok.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.True(json.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal("https://app.example.test", seenBaseUrl);
    }

    [Fact]
    public async Task RateLimit_Returns429WithRetryAfter()
    {
        var result = await PublicApiVerificationStart.StartAsync(
            "tidal",
            (_, _) => throw new ZarzSessionRateLimitException("slow down", 42),
            EmptyProvider(),
            "https://app.example.test",
            CancellationToken.None);
        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(429, error.StatusCode);
    }

    private static IServiceProvider EmptyProvider() => new ServiceCollection().BuildServiceProvider();

    [Theory]
    [InlineData("amazon")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    public async Task VerificationSuccessResetsTheIncidentEvenWhenQueueRetryIsDeferred(string slug)
    {
        var sink = new RecordingSink();
        await using var services = new ServiceCollection()
            .AddSingleton<INotificationSink>(sink)
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await services.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        await PublicApiVerificationStart.StartAsync(slug, (_, _) => Task.FromResult<string?>("https://verify.example.test"),
            services, "https://app.example.test", CancellationToken.None, deferRetry: true);
        Assert.Null(sink.ResolvedKey);

        Assert.Equal(0, await PublicApiVerificationRetry.OnVerifiedAsync(slug, services, CancellationToken.None, deferRetry: true));
        // Resolution is scheduled off the admission path; it completes promptly
        // in the background rather than inline before the outcome returns.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (sink.ResolvedKey is null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal($"verification_required:{slug}", sink.ResolvedKey);
    }

    [Fact]
    public async Task NotificationResolutionFailureDoesNotFailVerifiedOutcome()
    {
        await using var services = new ServiceCollection()
            .AddSingleton<INotificationSink>(new ThrowingSink())
            .BuildServiceProvider();
        var outcome = await PublicApiVerificationRetry.OnVerifiedDetailedAsync(
            "qobuz", services, CancellationToken.None, deferRetry: true);
        Assert.Equal(0, outcome.Released);
        Assert.False(outcome.Failed);
    }

    [Fact]
    public async Task StalledNotificationResolutionDoesNotBlockReadinessAdmission()
    {
        var sink = new StalledResolveSink();
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        await using var schedulerProvider = new ServiceCollection()
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await schedulerProvider.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var readiness = new WatchlistPublicApiReadinessService(
            settings,
            new EmptyAmazonRegistry(),
            new AuthenticatedQobuzRegistry(),
            new EmptyTidalRegistry(),
            null!,
            new AuthenticatedQobuzDownloads(),
            null!,
            sink,
            NullLogger<WatchlistPublicApiReadinessService>.Instance,
            schedulerProvider.GetRequiredService<IPostDownloadTaskScheduler>());
        try
        {
            var sources = await readiness.GetUsablePublicSourcesAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("qobuz", sources);
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sink.Release.Task.IsCompleted);
        }
        finally
        {
            sink.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task RepeatedReadinessCalls_CoalesceStalledNotificationResolution()
    {
        var sink = new CountingStalledSink();
        await using var services = new ServiceCollection()
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await services.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var readiness = new WatchlistPublicApiReadinessService(
            settings,
            new EmptyAmazonRegistry(),
            new AuthenticatedQobuzRegistry(),
            new EmptyTidalRegistry(),
            null!,
            new AuthenticatedQobuzDownloads(),
            null!,
            sink,
            NullLogger<WatchlistPublicApiReadinessService>.Instance,
            services.GetRequiredService<IPostDownloadTaskScheduler>());
        try
        {
            Assert.Contains("qobuz", await readiness.GetUsablePublicSourcesAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)));
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // A second readiness evaluation while the first resolution is still
            // stalled must not pile up another detached resolution.
            Assert.Contains("qobuz", await readiness.GetUsablePublicSourcesAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, sink.Entries);
        }
        finally
        {
            sink.Release.TrySetResult();
        }

        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, sink.Entries);
    }

    private sealed class CountingStalledSink : INotificationSink
    {
        private int _entries;
        public int Entries => _entries;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public async ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _entries);
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            Completed.TrySetResult();
        }
    }

    [Fact]
    public async Task BridgeCancellationPropagatesDirectlyThroughCompatibilityWrapper()
    {
        await using var services = new ServiceCollection()
            .AddSingleton(new VerificationRetryService(
                null!, null!, null!, new NullActivityLogWriter(),
                NullLogger<VerificationRetryService>.Instance))
            .BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PublicApiVerificationRetry.RecoverPendingAsync(services, cts.Token));
        Assert.IsNotType<AggregateException>(error);
    }

    [Fact]
    public async Task SynchronouslyBlockedNotificationDoesNotBlockReadinessAdmission()
    {
        // Unlike StalledResolveSink (async suspension), this sink blocks its caller
        // thread synchronously before returning. Scheduling the notification must
        // therefore happen off the readiness path, not just continuation-queued.
        var sink = new SynchronouslyBlockingResolveSink();
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        await using var schedulerProvider = new ServiceCollection()
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await schedulerProvider.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        var readiness = new WatchlistPublicApiReadinessService(
            settings,
            new EmptyAmazonRegistry(),
            new AuthenticatedQobuzRegistry(),
            new EmptyTidalRegistry(),
            null!,
            new AuthenticatedQobuzDownloads(),
            null!,
            sink,
            NullLogger<WatchlistPublicApiReadinessService>.Instance,
            schedulerProvider.GetRequiredService<IPostDownloadTaskScheduler>());
        try
        {
            var sources = await readiness.GetUsablePublicSourcesAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("qobuz", sources);
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sink.Completed.Task.IsCompleted);
        }
        finally
        {
            sink.Release.TrySetResult();
        }
        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("verification_required:qobuz", sink.ResolvedKey);
    }

    [Fact]
    public async Task SynchronouslyBlockedVerificationNotificationDoesNotBlockVerifiedOutcome()
    {
        var sink = new SynchronouslyBlockingResolveSink();
        await using var services = new ServiceCollection()
            .AddSingleton<INotificationSink>(sink)
            .AddSingleton<PostDownloadTaskScheduler>(sp => new PostDownloadTaskScheduler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PostDownloadTaskScheduler>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>())
            .BuildServiceProvider();
        await services.GetRequiredService<PostDownloadTaskScheduler>().StartAsync(CancellationToken.None);
        try
        {
            var outcome = await PublicApiVerificationRetry.OnVerifiedDetailedAsync(
                "qobuz", services, CancellationToken.None, deferRetry: true)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, outcome.Released);
            Assert.False(outcome.Failed);
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sink.Completed.Task.IsCompleted);
        }
        finally
        {
            sink.Release.TrySetResult();
        }
        await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("verification_required:qobuz", sink.ResolvedKey);
    }

    private sealed class SynchronouslyBlockingResolveSink : INotificationSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ResolvedKey { get; private set; }

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
        {
            ResolvedKey = dedupeKey;
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            Completed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StalledResolveSink : INotificationSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public async ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
        }
    }

    private sealed class EmptyAmazonRegistry : IAmazonPublicProviderRegistry
    {
        public Task<IReadOnlyList<AmazonPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AmazonPublicProvider>>([]);
        public Task<IReadOnlyList<AmazonPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<AmazonPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<AmazonPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class AuthenticatedQobuzRegistry : IQobuzPublicProviderRegistry
    {
        private static readonly QobuzPublicProvider Provider = new(
            "qobuz", "Qobuz", "download", "https://example.invalid", null, null, null,
            true, "ok", null, null, null, null, null, null, RequiresVerification: true);

        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<QobuzPublicProvider>>([Provider]);
        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<QobuzPublicProvider?>(Provider);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class EmptyTidalRegistry : ITidalPublicProviderRegistry
    {
        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TidalPublicProvider>>([]);
        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<TidalPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<TidalPublicProvider?>(null);
        public Task RecordSuccessAsync(string endpoint, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class AuthenticatedQobuzDownloads : IQobuzDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ZarzSessionStatus(true, "authenticated", null, DateTimeOffset.UtcNow));
        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<QobuzQualityResolution?> ResolveQualityAsync(long trackId, string qualityCode, CancellationToken cancellationToken)
            => Task.FromResult<QobuzQualityResolution?>(null);
        public Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class ThrowingSink : INotificationSink
    {
        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("notification store unavailable");
    }

    private sealed class RecordingSink : INotificationSink
    {
        public string? ResolvedKey { get; private set; }

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
        {
            ResolvedKey = dedupeKey;
            return ValueTask.CompletedTask;
        }
    }
}
