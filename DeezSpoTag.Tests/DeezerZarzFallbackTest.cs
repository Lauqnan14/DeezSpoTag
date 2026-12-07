using System;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Exceptions;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Exercises the TrackDownloader Zarz fallback seam in isolation: the ARL gateway
/// route is primary, and the public-API descriptor is only consulted when it fails.
/// </summary>
public sealed class DeezerZarzFallbackTest
{
    [Fact]
    public async Task TryResolveZarz_ReturnsDescriptorAndSetsMediaFallbackId()
    {
        var downloader = CreateDownloader(new StubPublicDownloads(
            (trackId, _) => Task.FromResult(new DeezerPublicDownloadDescriptor(
                "https://cdn.example/media/1/4567/abcdef0123456789.flac", true, "4567", "FLAC"))));
        var track = new Track { Id = "1234" };

        var resolution = await InvokeFallbackAsync(downloader, track);

        Assert.NotNull(resolution);
        Assert.Equal("https://cdn.example/media/1/4567/abcdef0123456789.flac", resolution!.Url);
        Assert.True(resolution!.RequiresDecryption);
        Assert.Equal(4567, track.FallbackID);
    }

    [Fact]
    public async Task TryResolveZarz_VerificationFailure_PropagatesTypedDownloadException()
    {
        var downloader = CreateDownloader(new StubPublicDownloads(
            (_, _) => throw new InvalidOperationException("Deezer public download verification is required.")));
        var track = new Track { Id = "1234" };

        var ex = await Assert.ThrowsAsync<DownloadException>(() => InvokeFallbackAsync(downloader, track));
        Assert.Contains("verification is required", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryResolveZarz_OtherFailure_ReturnsNullPreservingArlOutcome()
    {
        var downloader = CreateDownloader(new StubPublicDownloads(
            (_, _) => throw new HttpRequestException("boom")));
        var track = new Track { Id = "1234" };

        var resolution = await InvokeFallbackAsync(downloader, track);
        Assert.Null(resolution);
    }

    [Theory]
    [InlineData("mapped_but_license_blocked", true)]
    [InlineData("mapped_but_geo_blocked", true)]
    [InlineData("mapped_but_quality_unavailable", true)]
    [InlineData("mapped_but_quality_unavailable_360", true)]
    [InlineData("transient_token_failure", true)]
    [InlineData("transient_network_failure", true)]
    [InlineData("downloadUrlError", false)]
    [InlineData("notEncoded", false)]
    [InlineData("mapping_miss", false)]
    [InlineData(null, false)]
    public void ProcessorPublicFallbackGate_MatchesBitrateSelectionFailures(string? errorId, bool expected)
    {
        // The ARL route throws these bitrate-selection failures (licence, region, quality)
        // before the downloader's public-API URL fallback can run, so the processor must
        // recognise exactly those failures and attempt the public route itself.
        var failure = new DownloadException("test failure", errorId);
        var method = typeof(DeezerEngineProcessor).GetMethod(
            "ShouldTryPublicApiFallback", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ShouldTryPublicApiFallback was not found.");

        var result = method.Invoke(null, [failure]);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShouldAttemptPublicApiFallback_AllowsArlFailuresExceptCancellationAndAcquiredAudio(bool acquired)
    {
        var payload = new DeezerQueueItem
        {
            AudioAcquired = acquired,
            AcquiredAudioPath = acquired ? "/music/song.flac" : string.Empty
        };
        Assert.Equal(!acquired, InvokeShouldAttempt(new DownloadException("quality unavailable", "mapped_but_quality_unavailable"), payload));
        Assert.Equal(!acquired, InvokeShouldAttempt(new HttpRequestException("stream failed"), payload));
        Assert.False(InvokeShouldAttempt(new OperationCanceledException("cancelled"), payload));
    }

    [Fact]
    public void ShouldAttemptPublicApiFallback_DeliveredQualityGuardFailure_TriesPublicApi()
    {
        var guardType = typeof(DeezerEngineProcessor).Assembly.GetType(
            "DeezSpoTag.Services.Download.Shared.DeliveredAudioQualityBelowPlanStepException");
        Assert.NotNull(guardType);
        var failure = Assert.IsAssignableFrom<Exception>(
            Activator.CreateInstance(guardType!, "delivered MP3 below requested FLAC")!);
        Assert.True(InvokeShouldAttempt(failure, new DeezerQueueItem()));
    }

    private static bool InvokeShouldAttempt(Exception failure, DeezerQueueItem payload)
    {
        var method = typeof(DeezerEngineProcessor).GetMethod(
            "ShouldAttemptPublicApiFallback",
            BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            types: [typeof(Exception), typeof(DeezerQueueItem)],
            modifiers: null);
        Assert.NotNull(method);
        return (bool)method!.Invoke(null, [failure, payload])!;
    }

    private static TrackDownloader CreateDownloader(IDeezerPublicDownloadService publicDownloads)
    {
        var downloader = (TrackDownloader)RuntimeHelpers.GetUninitializedObject(typeof(TrackDownloader));
        SetField(downloader, "_logger", NullLogger<TrackDownloader>.Instance);
        SetField(downloader, "_deezerPublicDownloads", publicDownloads);
        return downloader;
    }

    private static void SetField(object target, string name, object? value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed record Resolution(string Url, bool RequiresDecryption);

    private static async Task<Resolution?> InvokeFallbackAsync(TrackDownloader downloader, Track track)
    {
        var method = typeof(TrackDownloader).GetMethod(
            "TryResolveZarzDownloadUrlAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(downloader, [track, CancellationToken.None, true])!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task);
        if (result is null) return null;
        var type = result.GetType();
        return new Resolution(
            (string)type.GetProperty("Url")!.GetValue(result)!,
            (bool)type.GetProperty("RequiresDecryption")!.GetValue(result)!);
    }

    private sealed class StubPublicDownloads(
        Func<string, CancellationToken, Task<DeezerPublicDownloadDescriptor>> resolve) : IDeezerPublicDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ZarzSessionStatus(false, "missing", null, DateTimeOffset.UtcNow));
        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> IsEligibleAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken)
            => resolve(trackId, cancellationToken);
        public Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(string trackId, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string> AcquireToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
