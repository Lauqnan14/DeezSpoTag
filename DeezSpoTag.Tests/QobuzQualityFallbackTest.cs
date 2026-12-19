using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Qobuz;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Fallback;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class QobuzQualityFallbackTest
{
    [Fact]
    public async Task AudioTransferReportsFirstByteOnlyAfterDataArrives()
    {
        using var input = new MemoryStream([1, 2, 3]);
        using var output = new MemoryStream();
        var firstBytes = 0;
        await DownloadStreamHelper.CopyToAsyncWithProgress(
            input, output, 3, null, CancellationToken.None, onFirstByte: () => firstBytes++);
        Assert.Equal(1, firstBytes);
        Assert.Equal(new byte[] { 1, 2, 3 }, output.ToArray());

        using var emptyInput = new MemoryStream();
        await DownloadStreamHelper.CopyToAsyncWithProgress(
            emptyInput, output, null, null, CancellationToken.None, onFirstByte: () => firstBytes++);
        Assert.Equal(1, firstBytes);

        // A resumed transfer must report its first newly read byte, not wait for offset zero.
        using var resumedInput = new MemoryStream([4, 5]);
        using var resumedOutput = new MemoryStream();
        var resumedFirstBytes = 0;
        await DownloadStreamHelper.CopyToAsyncWithProgress(
            resumedInput, resumedOutput, 4, null, CancellationToken.None, initialBytes: 2,
            onFirstByte: () => resumedFirstBytes++);
        Assert.Equal(1, resumedFirstBytes);
        Assert.Equal(new byte[] { 4, 5 }, resumedOutput.ToArray());
    }

    [Fact]
    public void DownloadedAudio_WithoutEmbeddedIdentityIsNotMarkedVerified()
    {
        var root = Path.Combine(Path.GetTempPath(), "qobuz-untagged-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "audio.wav");
            DeliveredAudioQualityGuardTest.WriteWave(path, 16);
            var method = typeof(QobuzDownloadService).GetMethod("ValidateDownloadedAudioIdentity", BindingFlags.NonPublic | BindingFlags.Static)!;
            var result = method.Invoke(null, new object[] { path,
                new QobuzDownloadRequest { TrackName = "Song", ArtistName = "Artist", Isrc = "USGZ20930467" } })!;
            Assert.True((bool)result.GetType().GetProperty("Success")!.GetValue(result)!);
            Assert.False((bool)result.GetType().GetProperty("Conclusive")!.GetValue(result)!);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DownloadedAudio_WithOneConflictingIsrcIsRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "qobuz-identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "audio.wav");
            DeliveredAudioQualityGuardTest.WriteWave(path, 16);
            using (var audio = TagLib.File.Create(path))
            {
                audio.Tag.Title = "Song";
                audio.Tag.Performers = ["Artist"];
                audio.Tag.ISRC = "USGZ20930468";
                audio.Save();
            }
            using (var saved = TagLib.File.Create(path)) Assert.Equal("USGZ20930468", saved.Tag.ISRC);
            var method = typeof(QobuzDownloadService).GetMethod("ValidateDownloadedAudioIdentity", BindingFlags.NonPublic | BindingFlags.Static)!;
            var result = method.Invoke(null, new object[] { path,
                new QobuzDownloadRequest { TrackName = "Song", ArtistName = "Artist", Isrc = "USGZ20930467" } })!;
            Assert.False((bool)result.GetType().GetProperty("Success")!.GetValue(result)!);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void VerificationAndTerminalEvidence_DoNotBecomeProviderOutages()
    {
        var now = DateTimeOffset.Parse("2026-12-03T04:00:00Z");
        var verification = ZarzSignedSessionContract.ClassifyProviderFailure(
            new InvalidOperationException("Qobuz public download verification is required."), now);
        Assert.True(verification.RequiresVerification);
        Assert.Null(verification.RetryAtUtc);

        var terminal = new HttpRequestException("not found", null, HttpStatusCode.NotFound);
        DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderErrorContract(
            terminal, """{"origin":"provider","code":"TRACK_NOT_FOUND","retryable":false,"retry_mode":"none"}""");
        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(terminal, now);
        Assert.Equal("track_unavailable", decision.FailureClass);
        Assert.Null(decision.HealthCategory);
    }

    [Fact]
    public void RateLimitFailure_CarriesTheServerDeadline()
    {
        var now = DateTimeOffset.Parse("2026-12-03T04:00:00Z");
        var failure = new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests);
        DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderErrorContract(
            failure, """{"origin":"gateway","code":"RATE_LIMITED","retryable":true,"retry_mode":"new_ticket","retry_after_seconds":37}""");
        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(failure, now);

        Assert.Equal("rate_limited", decision.FailureClass);
        Assert.Equal(now.AddSeconds(37), decision.RetryAtUtc);
    }

    [Fact]
    public void ContractLessUpstream404_IsRecordingEvidenceWithoutHealthOrCooldown()
    {
        // A bare upstream 404 (with or without an attached codeless contract) is recording
        // evidence for this identity: no provider-health mutation and no synthetic cooldown.
        // Fallback-level classification of the returned failure stays transient; that is a
        // separate classifier and is asserted in AmazonAcquisitionRootCauseTest.
        var now = DateTimeOffset.Parse("2026-12-03T04:00:00Z");
        var failure = new HttpRequestException(
            "Amazon download API failed with HTTP 404: {\"error\":\"Upstream request failed\"}",
            null, HttpStatusCode.NotFound);
        DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderErrorContract(
            failure, """{"error":"Upstream request failed"}""");

        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(failure, now);

        Assert.Equal("track_unavailable", decision.FailureClass);
        Assert.Null(decision.HealthCategory);
        Assert.Null(decision.RetryAtUtc);

        var unattached = new HttpRequestException(
            "Amazon download API failed with HTTP 404: {\"error\":\"Upstream request failed\"}",
            null, HttpStatusCode.NotFound);
        var unattachedDecision = ZarzSignedSessionContract.ClassifyProviderFailure(unattached, now);

        Assert.Equal("track_unavailable", unattachedDecision.FailureClass);
        Assert.Null(unattachedDecision.HealthCategory);
        Assert.Null(unattachedDecision.RetryAtUtc);
    }

    [Fact]
    public void TimeoutFailure_HasNoSyntheticProviderCooldown()
    {
        var now = DateTimeOffset.Parse("2026-12-03T04:00:00Z");
        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(
            new TimeoutException("provider timed out"), now);

        Assert.Equal("timeout", decision.FailureClass);
        Assert.Equal("timeout", decision.HealthCategory);
        Assert.Null(decision.RetryAtUtc);
    }

    [Fact]
    public void TransientFailure_MinimumRetryDelayIsOneMinuteNotTheThreeSecondFloor()
    {
        var failure = new HttpRequestException(
            "Amazon download API failed with HTTP 404: {\"error\":\"Upstream request failed\"}",
            null, HttpStatusCode.NotFound);

        Assert.Equal(
            TimeSpan.FromMinutes(1),
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.MinimumRetryDelay(failure));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExpiredPreResolvedStream_FreshUrlDeliversTheOriginalAudio(bool personalCredentials, bool savedPersonalStream)
    {
        var root = Path.Combine(Path.GetTempPath(), "qobuz-stream-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var config = new TestConfigRootScope(root);
        try
        {
            var input = Path.Combine(root, "fixture.flac");
            var processInfo = new System.Diagnostics.ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var argument in new[] { "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.2", input })
                processInfo.ArgumentList.Add(argument);
            using (var process = System.Diagnostics.Process.Start(processInfo)!)
            {
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, error);
            }
            var audio = await File.ReadAllBytesAsync(input);
            var handler = new RenewedStreamHandler(audio);
            using var client = new HttpClient(handler);
            var credentials = new CountingCredentials { Personal = personalCredentials };
            var logger = new StageLogger();
            var service = await CreateSignedQualityServiceAsync(credentials, logger);
            foreach (var field in new[] { "_apiClient", "_downloadClient" })
                typeof(QobuzDownloadService).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, client);
            var request = new QobuzDownloadRequest
            {
                TrackUrl = "https://play.qobuz.com/track/74444082", TrackName = "Song", ArtistName = "Artist",
                OutputDir = root, Quality = "6",
                ResolvedQuality = new QobuzQualityResolution(74444082, "6", "6", savedPersonalStream ? "https://personal.invalid/audio" : "https://expired.invalid/audio", 16, 44.1, savedPersonalStream ? "official" : "zarz")
            };
            var path = await service.DownloadByUrlAsync(request, CancellationToken.None);
            Assert.Equal(audio, await File.ReadAllBytesAsync(path));
            Assert.Equal(savedPersonalStream ? new[] { "ticket", "resolve", "fresh" } : new[] { "expired", "ticket", "resolve", "fresh" }, handler.Requests);
            Assert.Equal(0, credentials.Calls);
            using var saved = TagLib.File.Create(path);
            Assert.True(saved.Properties.Duration.TotalSeconds > 0);
            Assert.Equal(16, saved.Properties.BitsPerSample);
            Assert.Equal(44100, saved.Properties.AudioSampleRate);
            Assert.Equal("6", request.Quality);
            Assert.Contains(logger.Messages, message => message.Contains("audio-first-byte elapsedMs=", StringComparison.Ordinal));
            if (!savedPersonalStream)
                Assert.Contains(logger.Messages, message => message.Contains("audio-first-byte missing", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Messages, message => message.Contains("fixture-secret", StringComparison.Ordinal)
                || message.Contains("expired.invalid", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class ValidCredentials : IQobuzCredentialProvider
    {
        public Task<QobuzOfficialCredentials> GetCredentialsAsync(CancellationToken token)
            => Task.FromResult(new QobuzOfficialCredentials("app", "token", "secret"));
    }

    private static async Task<QobuzDownloadService> CreateSignedQualityServiceAsync(
        IQobuzCredentialProvider credentials, ILogger<QobuzDownloadService>? logger = null)
    {
        var coordinator = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
        await coordinator.RegisterScopeAsync(new ZarzSessionClientOptions(
            "qobuz", "Qobuz", "qobuz-web@1.2.21", "https://api.zarz.moe/v2", "/dl/qbz", "qbz",
            ZarzSignedSessionContract.BuildBootstrapQuery,
            ZarzSignedSessionContract.ResolveVerificationUrl,
            ZarzSignedSessionContract.ExchangeGrantAsync,
            ZarzSignedSessionContract.RefreshPath), CancellationToken.None);
        await coordinator.EnsureSessionAsync("qobuz", (_, _) => Task.FromResult(new ZarzSessionBootstrapResult(
            new ZarzSignedSession { InstallId = "fixture", SessionId = "fixture", SessionSecret = "fixture-secret", ExpiresAt = DateTimeOffset.UtcNow.AddHours(3) }, null)), CancellationToken.None);
        var registry = new EmptyQualityProviders { Providers = [new QobuzPublicProvider(
            "zarz", "fixture-" + Guid.NewGuid().ToString("N"), "zarz-v2", "https://api.zarz.moe/v2/dl/qbz", null, null, null,
            true, "online", null, null, null, null, null, null)] };
        return new(logger ?? NullLogger<QobuzDownloadService>.Instance,
            Options.Create(new QobuzApiConfig()), credentials, coordinator, registry);
    }

    private sealed class StageLogger : ILogger<QobuzDownloadService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private sealed class RenewedStreamHandler(byte[] audio) : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "expired.invalid")
            {
                Requests.Add("expired");
                return new(HttpStatusCode.Forbidden);
            }
            if (request.RequestUri.Host == "fresh.invalid")
            {
                Requests.Add("fresh");
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) };
            }
            Assert.Equal("api.zarz.moe", request.RequestUri.Host);
            Assert.True(request.Headers.Contains("X-Zarz-Signature"));
            if (request.RequestUri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal))
            {
                Requests.Add("ticket");
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"ticket\":\"fixture-ticket\"}") };
            }
            Requests.Add("resolve");
            Assert.Equal("/v2/dl/qbz", request.RequestUri.AbsolutePath);
            Assert.Contains("fixture-ticket", request.Headers.GetValues("X-Zarz-Ticket"));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("cd", body.RootElement.GetProperty("quality").GetString());
            Assert.Equal("74444082", body.RootElement.GetProperty("id").GetString());
            return new(HttpStatusCode.OK)
                { Content = new StringContent("{\"url\":\"https://fresh.invalid/audio\",\"bit_depth\":16,\"sampling_rate\":44.1}") };
        }
    }
    [Fact]
    public async Task ExpiredPreResolvedStream_ResumesFreshResolutionAtTheSameQuality()
    {
        var credentials = new CountingCredentials();
        var service = CreateQualityService(credentials);
        using var client = new HttpClient(new ExpiredStreamHandler());
        typeof(QobuzDownloadService).GetField("_downloadClient", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var root = Path.Combine(Path.GetTempPath(), "qobuz-expired-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var request = new QobuzDownloadRequest
            {
                TrackUrl = "https://play.qobuz.com/track/74444082", TrackName = "Song", ArtistName = "Artist",
                OutputDir = root, Quality = "6",
                ResolvedQuality = new QobuzQualityResolution(74444082, "6", "6", "https://expired.invalid/audio", 16, 44.1, "zarz")
            };
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => service.DownloadByUrlAsync(request, CancellationToken.None));
            Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
            Assert.Equal(0, credentials.Calls);
            Assert.Null(request.ResolvedQuality);
            Assert.Equal("6", request.Quality);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SavedPersonalStreamCannotPreemptTheEnabledPublicProviders()
    {
        var method = typeof(QobuzDownloadService).GetMethod("IsReusableResolution", BindingFlags.Static | BindingFlags.NonPublic)!;
        var personal = new QobuzQualityResolution(74444082, "6", "6", "https://personal.invalid/audio", 16, 44.1, "official");
        Assert.False((bool)method.Invoke(null, [personal, 74444082L, "6"])!);
        Assert.True((bool)method.Invoke(null, [personal with { Provider = "zarz" }, 74444082L, "6"])!);
    }

    [Fact]
    public async Task PublicQualityResolutionDoesNotUsePersonalQobuzAcquisition()
    {
        var credentials = new CountingCredentials();
        var service = CreateQualityService(credentials);
        Assert.Null(await service.ResolveQualityAsync(74444082, "6", CancellationToken.None));
        Assert.Equal(0, credentials.Calls);
    }

    private sealed class CountingCredentials : IQobuzCredentialProvider
    {
        public int Calls { get; private set; }
        public bool Personal { get; init; }
        public Task<QobuzOfficialCredentials> GetCredentialsAsync(CancellationToken token)
        {
            Calls++;
            return Personal ? Task.FromResult(new QobuzOfficialCredentials("app", "token", "secret"))
                : Task.FromException<QobuzOfficialCredentials>(new InvalidOperationException("official unavailable"));
        }
    }

    private sealed class ExpiredStreamHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
    }

    [Fact]
    public async Task ResolveQuality_CoolingProviderIsDeferredBeforeRequest()
    {
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(4);
        var registry = new EmptyQualityProviders
        {
            Providers = [new QobuzPublicProvider(
                "zarz", "zarz", "zarz-v2", "https://api.zarz.moe/v2/dl/qbz", null, null, null,
                true, "degraded", null, null, "timeout", "Provider check timed out.", null, retryAt)]
        };
        var service = new QobuzDownloadService(NullLogger<QobuzDownloadService>.Instance, Options.Create(new QobuzApiConfig()),
            new ValidCredentials(), new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance), registry);

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => service.ResolveQualityAsync(74444082, "7", CancellationToken.None));

        Assert.Equal(retryAt, FallbackFailureClassifier.GetRetryAfterUtc(failure));
        Assert.Equal(retryAt, FallbackFailureClassifier.GetDeferredUntilUtc(failure));
    }

    [Fact]
    public async Task ResolveQuality_PreservesPublicRegistryFailure()
    {
        var failure = new HttpRequestException("public registry unavailable", null, HttpStatusCode.ServiceUnavailable);
        var registry = new EmptyQualityProviders { Failure = failure };
        var service = new QobuzDownloadService(NullLogger<QobuzDownloadService>.Instance, Options.Create(new QobuzApiConfig()),
            new ValidCredentials(), new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance), registry);
        var result = await Assert.ThrowsAsync<HttpRequestException>(() => service.ResolveQualityAsync(74444082, "7", CancellationToken.None));
        Assert.Same(failure, result);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
    }

    [Fact]
    public async Task ResolveQuality_CallerCancellationPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = CreateQualityService(new FailingCredentials(new OperationCanceledException(cancellation.Token)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ResolveQualityAsync(74444082, "7", cancellation.Token));
    }

    private static QobuzDownloadService CreateQualityService(IQobuzCredentialProvider credentials)
        => new(NullLogger<QobuzDownloadService>.Instance, Options.Create(new QobuzApiConfig()), credentials,
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance), new EmptyQualityProviders());

    private sealed class FailingCredentials(Exception failure) : IQobuzCredentialProvider
    {
        public Task<QobuzOfficialCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromException<QobuzOfficialCredentials>(failure);
        }
    }

    private sealed class EmptyQualityProviders : IQobuzPublicProviderRegistry
    {
        public Exception? Failure { get; set; }
        public IReadOnlyList<QobuzPublicProvider> Providers { get; set; } = [];
        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken ct)
            => Failure == null ? Task.FromResult(Providers) : Task.FromException<IReadOnlyList<QobuzPublicProvider>>(Failure);
        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken ct) => GetProvidersAsync(ct);
        public Task<QobuzPublicProvider?> SetEnabledAsync(string id, bool enabled, CancellationToken ct) => Task.FromResult<QobuzPublicProvider?>(null);
        public Task RecordSuccessAsync(string id, long ms, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string id, string category, long ms, DateTimeOffset? cooldown, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> IsCoolingDownAsync(string id, CancellationToken ct)
            => Task.FromResult(Providers.Any(provider =>
                string.Equals(provider.Id, id, StringComparison.OrdinalIgnoreCase)
                && provider.CooldownUntil > DateTimeOffset.UtcNow));
    }

    [Fact]
    public void QualityUnknown_DoesNotClaimCatalogQualityIsBelowRequested()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var processor = File.ReadAllText(Path.Join(root, "DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        Assert.Contains("? FallbackFailureClassifier.ProviderQualityUnknown", processor);
        var downloader = File.ReadAllText(Path.Join(root, "DeezSpoTag.Services/Download/Qobuz/QobuzDownloadService.cs"));
        var start = downloader.IndexOf("public async Task<QobuzQualityResolution?> ResolveQualityAsync", StringComparison.Ordinal);
        var end = downloader.IndexOf("private static bool IsReusableResolution", start, StringComparison.Ordinal);
        var quality = downloader[start..end];
        Assert.DoesNotContain("TryResolveOfficialQualityAsync", quality);
        Assert.Contains("failures.Add(attempt.Failure)", quality);
        Assert.Contains("throw new AggregateException", quality);
    }

    [Fact]
    public void QueueFailureMarking_UsesTheSharedEvidenceRuleInsteadOfErrorSubstrings()
    {
        // Terminal status and retry eligibility must come from the saved plan/history
        // evidence rule, not from substring-matching the error text: a timeout that
        // merely mentions "unavailable" must stay failed and retryable, and a confirmed
        // absence must be unavailable without a retry.
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var processor = File.ReadAllText(Path.Join(root, "DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        Assert.Contains("EngineAudioPostDownloadHelper.ResolveTerminalDownloadStatus", processor);
        Assert.DoesNotContain("IsTrackUnavailableFailure", processor, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRequest_UsesOnlyTheCurrentPersistedPlanQuality()
    {
        var request = QobuzRequestBuilder.BuildRequest(
            new QobuzQueueItem
            {
                Title = "Track",
                Artist = "Artist",
                Album = "Album",
                Quality = "27"
            },
            new DeezSpoTagSettings
            {
                Service = "qobuz",
                FallbackBitrate = true,
                QobuzQuality = "6"
            });

        Assert.Equal("27", request.Quality);
        Assert.Null(typeof(QobuzDownloadRequest).GetProperty("AllowQualityFallback"));
        Assert.Null(typeof(QobuzDownloadService).GetMethod(
            "GetQualityFallbackOrder",
            BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void QobuzRuntime_DoesNotReplaceThePersistedPlanQualityFromDownloadCallback()
    {
        var sourcePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task SyncResolvedQualityAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private async Task<QobuzQueueItem?> DeserializeAndStartAsync", methodStart, StringComparison.Ordinal);

        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];
        Assert.Contains("payload.QobuzResolvedQuality = resolvedQuality;", method, StringComparison.Ordinal);
        Assert.DoesNotContain("payload.Quality = resolvedQuality;", method, StringComparison.Ordinal);
    }

    [Fact]
    public void FallbackCoordinator_AdvancesOnlyFromPersistedAutoIndex()
    {
        var sourcePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs"));
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private static int ResolveNextPlanIndex", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private static SourceResolutionRequest", methodStart, StringComparison.Ordinal);

        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];
        Assert.Contains("return request.AutoIndex + 1;", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Math.Max", method, StringComparison.Ordinal);
        Assert.DoesNotContain("FindStepIndex", method, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyQobuzPayload_IsRealignedToItsPersistedPlanStepBeforeValidation()
    {
        var payload = new QobuzQueueItem
        {
            Engine = "qobuz",
            SourceService = "qobuz",
            Quality = "6",
            AutoIndex = 0,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "direct_url"),
                new("step-1", "tidal", "HI_RES", [], "direct_url"),
                new("step-2", "amazon", "ULTRA_HD_FLAC", [], "direct_url"),
                new("step-3", "qobuz", "6", [], "direct_url")
            ]
        };
        var method = typeof(QobuzEngineProcessor).GetMethod(
            "AlignPayloadToPersistedPlanStep",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        method.Invoke(null, [payload]);

        Assert.Equal("7", payload.Quality);
        Assert.Equal(0, payload.AutoIndex);
        Assert.Equal("7", payload.ResolvedQuality);
        Assert.Equal(0, payload.ResolvedAutoIndex);
    }

    [Theory]
    [InlineData(16, 44.1, "6")]
    [InlineData(24, 48, "7")]
    [InlineData(24, 96, "7")]
    [InlineData(32, 192, "27")]
    public void MapCatalogQuality_MapsQobuzMetadataToEngineQuality(int bitDepth, double sampleRate, string expected)
    {
        Assert.Equal(expected, InvokeMapCatalogQuality(bitDepth, sampleRate));
    }

    [Theory]
    [InlineData("27", "6", "6")]
    [InlineData("27", "7", "7")]
    [InlineData("27", "27", "27")]
    [InlineData("7", "27", "7")]
    [InlineData("6", "27", "6")]
    public void SelectQualityWithinCatalogCeiling_UsesCatalogAsMaximumQuality(
        string requested,
        string catalog,
        string expected)
    {
        Assert.Equal(expected, InvokeSelectQualityWithinCatalogCeiling(requested, catalog));
    }

    [Fact]
    public void ToQueuePayload_IncludesQobuzCatalogQualityDecisionFields()
    {
        var payload = new QobuzQueueItem
        {
            Id = "queue-1",
            Title = "Track",
            Artist = "Artist",
            Quality = "6",
            QobuzRequestedQuality = "27",
            QobuzResolvedQuality = "6",
            QobuzMaximumBitDepth = 16,
            QobuzMaximumSamplingRate = 44.1,
            QobuzCatalogQuality = "6",
            QobuzQualityDecisionReason = "catalog_quality_lower_than_requested"
        };

        var json = JsonSerializer.Serialize(payload.ToQueuePayload());

        Assert.Contains("\"qobuzRequestedQuality\":\"27\"", json);
        Assert.Contains("\"qobuzResolvedQuality\":\"6\"", json);
        Assert.Contains("\"qobuzMaximumBitDepth\":16", json);
        Assert.Contains("\"qobuzMaximumSamplingRate\":44.1", json);
        Assert.Contains("\"qobuzCatalogQuality\":\"6\"", json);
        Assert.Contains("\"qobuzQualityDecisionReason\":\"catalog_quality_lower_than_requested\"", json);
    }

    [Fact]
    public void ProviderUnknownPath_AttemptsDownloadAndValidatesDeliveredAudio()
    {
        var sourcePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        var source = File.ReadAllText(sourcePath);
        var unknownBranchStart = source.IndexOf(
            "payload.QobuzQualityDecisionReason = \"provider_quality_unknown_attempt_delivered_guard\";",
            StringComparison.Ordinal);

        Assert.True(unknownBranchStart >= 0);
        var unknownBranchEnd = source.IndexOf(
            "payload.QobuzMaximumBitDepth = resolution.BitDepth",
            unknownBranchStart,
            StringComparison.Ordinal);
        Assert.True(unknownBranchEnd > unknownBranchStart);
        var unknownBranch = source[unknownBranchStart..unknownBranchEnd];

        // Doubt at lookup time is not a reason to refuse the attempt: download at the
        // requested quality and let DeliveredAudioQualityGuard judge the actual bytes.
        Assert.Contains("QobuzQualityDecisionResult.Continue", unknownBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("QobuzQualityDecisionResult.Skip", unknownBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void CatalogQualityBelowCurrentStep_SkipsBeforeAudioTransfer()
    {
        var sourcePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        var source = File.ReadAllText(sourcePath);
        var lowerBranchStart = source.IndexOf("if (lowersRequestedQuality)", StringComparison.Ordinal);
        var lowerBranchEnd = source.IndexOf("request.Quality = selectedQuality;", lowerBranchStart, StringComparison.Ordinal);

        Assert.True(lowerBranchStart >= 0 && lowerBranchEnd > lowerBranchStart);
        var lowerBranch = source[lowerBranchStart..lowerBranchEnd];
        Assert.Contains("QobuzQualityDecisionResult.Skip", lowerBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadOnceAsync", lowerBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("payload.Quality = selectedQuality", lowerBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingCanonicalDestination_IsAdoptedInsteadOfRedownloaded()
    {
        var sourcePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task<string> DownloadOrAdoptExistingAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private async Task<QobuzQualityDecisionResult>", methodStart, StringComparison.Ordinal);

        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];
        Assert.Contains("QobuzExistingFinalDestinationException", method, StringComparison.Ordinal);
        Assert.Contains("TryAdoptExistingAudioAtPath(context.Payload, existing.FilePath)", method, StringComparison.Ordinal);
        Assert.Contains("return DownloadPathResolver.ResolveIoPath(existing.FilePath);", method, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"download_url":"https://audio.test/track.flac","quality_label":"6","bit_depth":16,"sampling_rate":44.1}""", 16, 44.1, "6")]
    [InlineData("""{"data":{"url":"https://audio.test/track.flac","quality_label":"7","bit_depth":24,"sampling_rate":96}}""", 24, 96, "7")]
    [InlineData("""{"url":"https://audio.test/track.flac","quality_label":"27","bit_depth":"24","sampling_rate":"192000"}""", 24, 192, "27")]
    public void ProviderQualityResolution_DrivesThePlanWithoutCatalogLookup(
        string json,
        int expectedBitDepth,
        double expectedSamplingRate,
        string expectedQuality)
    {
        var method = typeof(QobuzDownloadService).GetMethod(
            "TryExtractQualityResolution",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var args = new object?[] { json, "test", 280142894L, "7", "test-provider", null };
        var success = Assert.IsType<bool>(method!.Invoke(null, args));
        var resolution = Assert.IsType<QobuzQualityResolution>(args[5]);

        Assert.True(success);
        Assert.Equal(expectedBitDepth, resolution.BitDepth);
        Assert.Equal(expectedSamplingRate, resolution.SamplingRate);
        Assert.Equal(expectedQuality, resolution.AvailableQualityCode);
        Assert.Equal(expectedQuality, InvokeMapCatalogQuality(resolution.BitDepth, resolution.SamplingRate));
    }

    [Fact]
    public void QobuzProcessor_UsesProviderQualityResolutionAndNotCatalogTrackQuality()
    {
        var sourcePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        var source = File.ReadAllText(sourcePath);

        Assert.Contains("_qobuzDownloader.ResolveQualityAsync(", source, StringComparison.Ordinal);
        Assert.Contains("request.ResolvedQuality = resolution;", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetTrackQuality(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveCatalogQualitySignalAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SixteenBitProviderResult_SkipsHiResButSatisfiesCdLossless()
    {
        const string availableQuality = "6";

        Assert.Equal("6", InvokeSelectQualityWithinCatalogCeiling("7", availableQuality));
        Assert.Equal("6", InvokeSelectQualityWithinCatalogCeiling("6", availableQuality));
        Assert.NotEqual("7", InvokeSelectQualityWithinCatalogCeiling("7", availableQuality));
    }

    [Fact]
    public void ToQueuePayload_IncludesSourceSettingsSnapshot()
    {
        var payload = new QobuzQueueItem
        {
            Id = "queue-1",
            Title = "Track",
            Artist = "Artist",
            Quality = "27",
            SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(new DeezSpoTagSettings
            {
                Service = "custom",
                QobuzQuality = "27",
                FallbackSearch = true,
                DownloadEngineOrder = new DownloadEngineOrderSettings
                {
                    Enabled = true,
                    Engines = new List<DownloadEngineOrderItem>
                    {
                        new()
                        {
                            Engine = "qobuz",
                            Enabled = true,
                            Qualities = new List<DownloadEngineQualityItem>
                            {
                                new() { Quality = "27", Enabled = true }
                            }
                        }
                    }
                }
            })
        };

        var json = JsonSerializer.Serialize(payload.ToQueuePayload());

        Assert.Contains("\"sourceSettingsSnapshot\"", json);
        Assert.Contains("\"Service\":\"custom\"", json);
        Assert.Contains("\"QobuzQuality\":\"27\"", json);
        Assert.Contains("\"FallbackSearch\":true", json);
        Assert.Contains("\"DownloadEngineOrder\"", json);
    }

    private static string InvokeMapCatalogQuality(int bitDepth, double sampleRate)
    {
        var method = typeof(QobuzEngineProcessor).GetMethod(
            "MapCatalogQuality",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var result = method!.Invoke(null, new object[] { bitDepth, sampleRate });
        return Assert.IsType<string>(result);
    }

    private static string InvokeSelectQualityWithinCatalogCeiling(string requested, string catalog)
    {
        var method = typeof(QobuzEngineProcessor).GetMethod(
            "SelectQualityWithinCatalogCeiling",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var result = method!.Invoke(null, new object[] { requested, catalog });
        return Assert.IsType<string>(result);
    }

}
