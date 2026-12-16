using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The background keep-alive ticks every registered public provider once per pass and
/// isolates failures: one provider's transport error must not starve the others.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class PublicSessionRefreshHostedServiceTest : IDisposable
{
    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private readonly string _root;
    private readonly string? _previousDataRoot;

    public PublicSessionRefreshHostedServiceTest()
    {
        EnvironmentGate.Wait();
        _root = Path.Join(Path.GetTempPath(), "deezspotag-session-refresh-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataRoot);
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        EnvironmentGate.Release();
    }

    [Fact]
    public async Task RefreshAll_CallsEveryRegisteredProviderOnce()
    {
        var amazon = new StubAmazon();
        var qobuz = new StubQobuz();
        var deezer = new StubDeezer();
        var service = CreateService(amazon, qobuz, deezer);

        await service.RefreshAllAsync(CancellationToken.None);

        Assert.Equal(1, amazon.RefreshCalls);
        Assert.Equal(1, qobuz.RefreshCalls);
        Assert.Equal(1, deezer.RefreshCalls);
    }

    [Fact]
    public async Task RefreshAll_OneProviderFailureDoesNotStopOthers()
    {
        var amazon = new StubAmazon { Failure = new HttpRequestException("gateway unreachable") };
        var qobuz = new StubQobuz();
        var deezer = new StubDeezer();
        var service = CreateService(amazon, qobuz, deezer);

        await service.RefreshAllAsync(CancellationToken.None);

        Assert.Equal(1, amazon.RefreshCalls);
        Assert.Equal(1, qobuz.RefreshCalls);
        Assert.Equal(1, deezer.RefreshCalls);
    }

    private PublicSessionRefreshHostedService CreateService(
        StubAmazon amazon, StubQobuz qobuz, StubDeezer deezer, ILogger<PublicSessionRefreshHostedService>? logger = null)
    {
        var tidal = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance, null!, null!,
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance));
        var services = new ServiceCollection();
        services.AddSingleton<IAmazonDownloadService>(amazon);
        services.AddSingleton<IQobuzDownloadService>(qobuz);
        services.AddSingleton<IDeezerPublicDownloadService>(deezer);
        services.AddSingleton(tidal);
        var provider = services.BuildServiceProvider();
        return new PublicSessionRefreshHostedService(
            provider, logger ?? NullLogger<PublicSessionRefreshHostedService>.Instance);
    }

    [Fact]
    public async Task RefreshAll_UnusableSessionLogsWarningNotJustDebug()
    {
        // Regression: keep-alive failures were debug-only, so sessions could lapse while
        // every status surface still claimed "verified" and nothing in the log said so.
        var amazon = new StubAmazon();
        var qobuz = new StubQobuz { RefreshResult = false };
        var deezer = new StubDeezer();
        var logger = new CapturingLogger<PublicSessionRefreshHostedService>();
        var service = CreateService(amazon, qobuz, deezer, logger);

        await service.RefreshAllAsync(CancellationToken.None);

        Assert.Contains(logger.Messages, message =>
            message.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && message.Text.Contains("qobuz", StringComparison.OrdinalIgnoreCase)
            && message.Text.Contains("not usable", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, amazon.RefreshCalls);
        Assert.Equal(1, deezer.RefreshCalls);
    }

    [Fact]
    public async Task RefreshAll_TransientFailureIsLoggedWithoutThrowingAndRetriedNextTick()
    {
        // A transport failure during keep-alive is uncertainty, not a verdict: the tick is
        // abandoned with a visible warning and the next tick retries the same provider.
        var amazon = new StubAmazon { Failure = new HttpRequestException("bootstrap unavailable") };
        var qobuz = new StubQobuz();
        var deezer = new StubDeezer();
        var logger = new CapturingLogger<PublicSessionRefreshHostedService>();
        var service = CreateService(amazon, qobuz, deezer, logger);

        await service.RefreshAllAsync(CancellationToken.None);

        Assert.Contains(logger.Messages, message =>
            message.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && message.Text.Contains("amazon", StringComparison.OrdinalIgnoreCase)
            && message.Text.Contains("failed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, amazon.RefreshCalls);
        Assert.Equal(1, qobuz.RefreshCalls);

        amazon.Failure = null;
        await service.RefreshAllAsync(CancellationToken.None);

        Assert.Equal(2, amazon.RefreshCalls);
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubAmazon : IAmazonDownloadService
    {
        public Exception? Failure { get; set; }
        public int RefreshCalls { get; private set; }

        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        {
            RefreshCalls++;
            if (Failure is not null) throw Failure;
            return Task.FromResult(true);
        }
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<string> DownloadAsync(AmazonDownloadRequest request, bool embedMaxQualityCover,
            DeezSpoTag.Core.Models.Settings.TagSettings? tagSettings, Func<double, double, Task>? progressCallback,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class StubQobuz : IQobuzDownloadService
    {
        public int RefreshCalls { get; private set; }
        public bool RefreshResult { get; set; } = true;

        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        {
            RefreshCalls++;
            return Task.FromResult(RefreshResult);
        }
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<QobuzQualityResolution?> ResolveQualityAsync(long trackId, string qualityCode, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class StubDeezer : IDeezerPublicDownloadService
    {
        public int RefreshCalls { get; private set; }

        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ZarzSessionStatus(true, "verified", null, DateTimeOffset.UtcNow));
        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        {
            RefreshCalls++;
            return Task.FromResult(true);
        }
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<bool> IsEligibleAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(string trackId, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string> AcquireToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
