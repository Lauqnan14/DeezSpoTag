using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using DeezSpoTag.Core.Models.Settings;

namespace DeezSpoTag.Tests;

/// <summary>
/// Behavioral regressions for the Deezer step ordering: account (ARL) authentication
/// and metadata resolution run first; when the account metadata lookup returns null,
/// the public API route gets its single attempt before the fallback plan advances
/// or the item fails. Cancellation and already-acquired audio never trigger it.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class DeezerNullMetadataFallbackTest
{
    [Fact]
    public async Task NullMetadata_PublicAcquisitionSucceeds_CompletesWithoutAdvancing()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack, nextEngine: true);
        await harness.ProcessAsync();

        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(1, harness.Public.AcquireCalls);
        var (status, autoIndex) = await harness.ReadStateAsync();
        Assert.True(status == "completed", $"Queue ended {status}: {(await harness.ReadItemAsync()).Item.Error}");
        Assert.Equal(0, autoIndex);
        var (_, payload) = await harness.ReadItemAsync();
        Assert.True(new FileInfo(payload.FilePath).Length > 0);
    }

    [Fact]
    public async Task NullMetadata_MissingPublicVerification_IsRecordedAgainstDeezer()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack);
        const string reason = "Deezer public download verification is required.";
        harness.Public.ResolveError = new InvalidOperationException(reason);
        await harness.ProcessAsync();

        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(0, harness.Public.AcquireCalls);
        var (item, payload) = await harness.ReadItemAsync();
        Assert.Equal(reason, item.Error);
        Assert.Equal(FallbackFailureClassifier.ProviderVerificationRequired, Assert.Single(payload.FallbackHistory).ErrorClass);
        // The restored queue handoff uses the ordinary bounded retry: the row returns to
        // queued with one attempt consumed and its typed evidence preserved.
        Assert.Equal("queued", item.Status);
        Assert.Equal(1, item.RetryAttemptCount);
    }

    [Fact]
    public async Task NullMetadata_Public503_RecordsProviderFailureAndHonorsRetryDeadline()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack);
        const string contract = """{"code":"PROVIDER_UNAVAILABLE","origin":"provider","retryable":true,"retry_mode":"same_operation"}""";
        var failure = new HttpRequestException(
            $"Deezer download API failed with HTTP 503: {contract} https://cdn.invalid/audio?token=do-not-persist\r\nAuthorization: Bearer secret",
            null,
            HttpStatusCode.ServiceUnavailable);

        var retryAt = DateTimeOffset.UtcNow.AddMinutes(2);
        failure.Data[FallbackFailureClassifier.ProviderRetryAfterUtc] = retryAt;
        FallbackFailureClassifier.AttachProviderErrorContract(failure, contract);
        harness.Public.ResolveError = failure;
        await harness.ProcessAsync();

        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(0, harness.Public.AcquireCalls);
        var (item, payload) = await harness.ReadItemAsync();
        Assert.Equal("queued", item.Status);
        Assert.True(item.RetryNextAtUtc >= retryAt.AddMilliseconds(-1));
        var attempt = Assert.Single(payload.FallbackHistory);
        Assert.Equal("step-0", attempt.StepId);
        Assert.Equal(503, attempt.HttpStatusCode);
        Assert.Equal(FallbackFailureClassifier.ProviderTransient, attempt.ErrorClass);
        Assert.Contains("HTTP 503", attempt.Detail);
        Assert.Contains("PROVIDER_UNAVAILABLE", attempt.Detail);
        Assert.DoesNotContain("do-not-persist", attempt.Detail);
        Assert.DoesNotContain("Bearer secret", attempt.Detail);
        Assert.DoesNotContain('\n', attempt.Detail);
        Assert.DoesNotContain("do-not-persist", item.Error);
        Assert.DoesNotContain("Bearer secret", item.Error);
        Assert.Contains("PROVIDER_UNAVAILABLE", attempt.ProviderContract);
        Assert.Equal(retryAt, attempt.RetryAfterUtc);
        Assert.False(attempt.DeferredBeforeRequest);
        // A real provider failure after dispatched requests consumes one bounded attempt.
        Assert.Equal(1, item.RetryAttemptCount);
    }

    [Fact]
    public async Task PurePublicCooldown_WithoutSavedArl_DefersWithoutConsumingRetryAttempt()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack, authenticated: false);
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var failure = new InvalidOperationException(
            "Deezer public download provider is cooling down until its advertised retry time.");
        FallbackFailureClassifier.AttachProviderDeferral(failure, retryAt);
        harness.Public.ResolveError = failure;
        await harness.ProcessAsync();

        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(0, harness.Public.AcquireCalls);
        var (item, payload) = await harness.ReadItemAsync();
        Assert.Equal("queued", item.Status);
        Assert.True(item.RetryNextAtUtc >= retryAt.AddMilliseconds(-1));
        // No authenticated request was dispatched (no saved ARL to attempt), so the
        // local cooldown stop is a no-cost deferral: budget untouched.
        Assert.Equal(0, item.RetryAttemptCount);
        var attempt = Assert.Single(payload.FallbackHistory);
        Assert.True(attempt.DeferredBeforeRequest);
        Assert.Equal(retryAt, attempt.RetryAfterUtc);
    }

    [Fact]
    public async Task PublicTrackNotFoundContract_TerminalUnavailableWithoutRetry()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack);
        const string contract = """{"code":"TRACK_NOT_FOUND","origin":"provider","retryable":false,"retry_mode":"none"}""";
        var failure = new HttpRequestException(
            $"Deezer download API failed with HTTP 404: {contract}",
            null,
            HttpStatusCode.NotFound);
        FallbackFailureClassifier.AttachProviderErrorContract(failure, contract);
        harness.Public.ResolveError = failure;
        await harness.ProcessAsync();

        Assert.Equal(1, harness.Public.ResolveCalls);
        var (item, payload) = await harness.ReadItemAsync();
        // The only enabled saved step conclusively answered absence: terminal
        // unavailable, never a generic failed download with a fresh retry budget.
        Assert.Equal("unavailable", item.Status);
        Assert.Null(item.RetryNextAtUtc);
        Assert.Equal(0, item.RetryAttemptCount);
        var attempt = Assert.Single(payload.FallbackHistory);
        Assert.Equal(FallbackFailureClassifier.Unavailable, attempt.ErrorClass);
    }

    [Fact]
    public async Task CancelDuringPublicResolution_DoesNotStartAudioTransfer()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack);
        harness.Public.OnResolve = harness.Cancel;
        await harness.ProcessAsync();

        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(0, harness.Public.AcquireCalls);
        var (item, _) = await harness.ReadItemAsync();
        Assert.Equal("canceled", item.Status);
    }

    [Fact]
    public async Task AlreadyAcquiredAudio_DoesNotTriggerPublicAcquisition()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack, acquiredAudio: true);
        await harness.ProcessAsync();
        Assert.Equal(0, harness.Public.ResolveCalls);
        var (status, _) = await harness.ReadStateAsync();
        Assert.True(status == "completed", $"Queue ended {status}: {(await harness.ReadItemAsync()).Item.Error}");
    }

    [Fact]
    public async Task PublicAudio_FinalizationRetry_DoesNotAdvanceOrDownloadAgain()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.EmptyTrack, nextEngine: true);
        harness.Public.FailFinalization = true;
        await harness.ProcessAsync();

        var (item, payload) = await harness.ReadItemAsync();
        Assert.Equal("queued", item.Status);
        Assert.Equal("deezer", item.Engine);
        Assert.Equal(0, payload.AutoIndex);
        Assert.True(payload.AudioAcquired);
        Assert.True(new FileInfo(payload.AcquiredAudioPath).Length > 0);

        harness.Public.FailFinalization = false;
        await harness.ProcessAsync();
        var (status, autoIndex) = await harness.ReadStateAsync();
        Assert.True(status == "completed", $"Queue ended {status}: {(await harness.ReadItemAsync()).Item.Error}");
        Assert.Equal(0, autoIndex);
        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(1, harness.Public.AcquireCalls);
    }

    [Fact]
    public async Task MetadataException_PublicAcquisitionSucceeds_ExactlyOnce()
    {
        using var harness = await Harness.CreateAsync(MetadataMode.Throwing, nextEngine: true);
        await harness.ProcessAsync();
        Assert.Equal(1, harness.Public.ResolveCalls);
        Assert.Equal(1, harness.Public.AcquireCalls);
        var (status, autoIndex) = await harness.ReadStateAsync();
        Assert.True(status == "completed", $"Queue ended {status}: {(await harness.ReadItemAsync()).Item.Error}");
        Assert.Equal(0, autoIndex);
    }

    private enum MetadataMode { EmptyTrack, Throwing }

    private sealed class Harness : IDisposable
    {
        private readonly string _root;
        private readonly TestConfigRootScope _scope;
        private readonly DownloadQueueRepository _repository;
        private readonly DeezerEngineProcessor _processor;
        private readonly string _queueUuid;
        private readonly ServiceProvider _provider;
        private readonly DownloadCancellationRegistry _cancellationRegistry;

        public StubPublicDownloads Public { get; }

        private Harness(string root, TestConfigRootScope scope,
            DownloadQueueRepository repository, DeezerEngineProcessor processor,
            string queueUuid,
            ServiceProvider provider, DownloadCancellationRegistry cancellationRegistry, StubPublicDownloads publicDownloads)
        {
            _root = root;
            _scope = scope;
            _repository = repository;
            _processor = processor;
            _queueUuid = queueUuid;
            _provider = provider;
            _cancellationRegistry = cancellationRegistry;
            Public = publicDownloads;
        }

        public static async Task<Harness> CreateAsync(
            MetadataMode mode, bool acquiredAudio = false, bool nextEngine = false, bool authenticated = true)
        {
            var root = Path.Join(Path.GetTempPath(), "deezer-null-meta-" + Path.GetRandomFileName());
            Directory.CreateDirectory(root);
            var scope = new TestConfigRootScope(root);

            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var settings = settingsService.LoadSettings();
            settings.DownloadLocation = Path.Join(root, "downloads");
            settings.MaxRetries = 2;
            settings.Tags ??= new DeezSpoTag.Core.Models.Settings.TagSettings();
            settings.Tags.Cover = false;
            settings.Tags.Lyrics = false;
            settings.Tags.SyncedLyrics = false;
            settingsService.SaveSettings(settings);

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(root, "queue.db")}",
                ["DataDirectory"] = root
            }).Build();
            var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);

            var fixturePath = Path.Join(root, "fixture.flac");
            await CreateFlacFixtureAsync(fixturePath);

            var publicDownloads = new StubPublicDownloads(fixturePath);

            var services = new ServiceCollection();
            services.AddSingleton<IDeezerPublicDownloadService>(publicDownloads);
            services.AddSingleton(new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance));
            services.AddScoped(_ => publicDownloads.FailFinalization
                ? throw CreateFinalizationFailure()
                : new AudioTagger(NullLogger<AudioTagger>.Instance, settingsService));
            services.AddSingleton(repository);
            var provider = services.BuildServiceProvider();

            var handlerState = new MetadataHandlerState(mode);
            var sessionManager = new DeezerSessionManager(
                NullLogger<DeezerSessionManager>.Instance,
                () => settingsService.LoadSettings(),
                () => new MetadataHandler(handlerState));
            if (authenticated)
            {
                sessionManager.GetType().GetField("<LoggedIn>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(sessionManager, true);
            }
            var deezerClient = new DeezerClient(NullLogger<DeezerClient>.Instance, sessionManager);
            var authenticatedService = new AuthenticatedDeezerService(
                NullLogger<AuthenticatedDeezerService>.Instance, deezerClient, new StubLoginStorage());

            var listener = new DeezSpoTagListener();
            var activityLog = new NullActivityLogWriter();
            var cancellationRegistry = new DownloadCancellationRegistry();
            var retryScheduler = new DownloadRetryScheduler(
                repository, settingsService, activityLog, listener,
                NullLogger<DownloadRetryScheduler>.Instance, cancellationRegistry);
            var deezerApi = new DeezerApiService(NullLogger<DeezerApiService>.Instance);
            var fallbackCoordinator = new EngineFallbackCoordinator(
                repository,
                settingsService,
                new DeezerIsrcResolver(deezerApi, NullLogger<DeezerIsrcResolver>.Instance),
                new EngineFallbackSearchService(null!, NullLogger<EngineFallbackSearchService>.Instance),
                activityLog,
                provider,
                NullLogger<EngineFallbackCoordinator>.Instance);

            var processor = (DeezerEngineProcessor)RuntimeHelpers.GetUninitializedObject(typeof(DeezerEngineProcessor));
            SetField(processor, "_logger", NullLogger<DeezerEngineProcessor>.Instance);
            SetField(processor, "_queueRepository", repository);
            SetField(processor, "_cancellationRegistry", cancellationRegistry);
            SetField(processor, "_settingsService", settingsService);
            SetField(processor, "_listener", listener);
            SetField(processor, "_retryScheduler", retryScheduler);
            SetField(processor, "_fallbackCoordinator", fallbackCoordinator);
            SetField(processor, "_serviceProvider", provider);
            SetField(processor, "_activityLog", activityLog);
            SetField(processor, "_postDownloadTaskScheduler", new StubScheduler());
            SetField(processor, "_deezerClient", deezerClient);
            SetField(processor, "_authenticatedDeezerService", authenticatedService);
            SetField(processor, "_tagSettingsResolver", new StubTagSettingsResolver());
            SetField(processor, "_folderConversionSettingsOverlay", new StubFolderConversionOverlay());

            var queueUuid = Guid.NewGuid().ToString("N");
            var acquiredPath = Path.Join(root, "acquired.flac");
            if (acquiredAudio)
            {
                File.Copy(fixturePath, acquiredPath);
            }

            var payload = new DeezerQueueItem
            {
                DeezerId = "12345",
                Title = "Fixture Track",
                Artist = "Fixture Artist",
                Album = "Fixture Album",
                Quality = "9",
                Bitrate = 9,
                AutoIndex = 0,
                AudioAcquired = acquiredAudio,
                AcquiredAudioPath = acquiredAudio ? acquiredPath : string.Empty,
                FallbackPlan = nextEngine
                    ? [new("step-0", "deezer", "9", [], "direct_url"),
                       new("step-1", "qobuz", "9", [], "direct_url")]
                    : [new("step-0", "deezer", "9", [], "direct_url")]
            };
            var payloadJson = JsonSerializer.Serialize(payload);
            var queueItem = new DownloadQueueItem(
                Id: 0, QueueUuid: queueUuid, Engine: "deezer",
                ArtistName: payload.Artist, TrackTitle: payload.Title,
                Isrc: "ISRCNULLMETA", DeezerTrackId: payload.DeezerId, DeezerAlbumId: null,
                DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
                AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
                DestinationFolderId: null, QualityRank: null, QueueOrder: null,
                ContentType: null, Status: "running", PayloadJson: payloadJson, Progress: 0,
                Downloaded: 0, Failed: 0, Error: null,
                CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow);
            await repository.EnqueueAsync(queueItem);

            return new Harness(root, scope, repository, processor, queueUuid, provider, cancellationRegistry, publicDownloads);
        }

        public void Cancel()
        {
            _cancellationRegistry.MarkUserCanceled(_queueUuid);
            Assert.True(_cancellationRegistry.Cancel(_queueUuid));
        }

        public async Task ProcessAsync()
        {
            var item = await _repository.GetByUuidAsync(_queueUuid, CancellationToken.None);
            await _processor.ProcessQueueItemAsync(Assert.IsType<DownloadQueueItem>(item), new StubQueueContext(), CancellationToken.None);
        }

        public async Task<(string Status, int AutoIndex)> ReadStateAsync()
        {
            var (item, payload) = await ReadItemAsync();
            Assert.Equal("deezer", item.Engine);
            return (item.Status ?? string.Empty, payload.AutoIndex);
        }

        public async Task<(DownloadQueueItem Item, DeezerQueueItem Payload)> ReadItemAsync()
        {
            var item = await _repository.GetByUuidAsync(_queueUuid, CancellationToken.None);
            Assert.NotNull(item);
            var payload = JsonSerializer.Deserialize<DeezerQueueItem>(item!.PayloadJson!)!;
            return (item, payload);
        }

        public void Dispose()
        {
            _provider.Dispose();
            _scope.Dispose();
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private static void SetField(object target, string name, object? value)
            => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

        private static Exception CreateFinalizationFailure()
        {
            var type = typeof(EngineAudioPostDownloadHelper).Assembly.GetType(
                "DeezSpoTag.Services.Download.Shared.DownloadFinalizationException")!;
            return (Exception)Activator.CreateInstance(type,
                "tag_writing", "Audio downloaded; tag writing will be retried.",
                new IOException("Fixture tagger unavailable"))!;
        }

        private static async Task CreateFlacFixtureAsync(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var start = new ProcessStartInfo("ffmpeg")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (var argument in new[]
                     {
                         "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo",
                         "-t", "1", "-c:a", "flac", "-y", path
                     })
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)!;
            await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            Assert.True(File.Exists(path) && new FileInfo(path).Length > 0);
        }
    }

    private sealed class StubTagSettingsResolver : IDownloadTagSettingsResolver
    {
        public Task<TagSettings?> ResolveAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<TagSettings?>(null);

        public Task<DownloadTagProfileSettings?> ResolveProfileAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadTagProfileSettings?>(new(
                new TagSettings { Cover = false, Lyrics = false, SyncedLyrics = false },
                "deezer", null, null));
    }

    private sealed class StubFolderConversionOverlay : IFolderConversionSettingsOverlay
    {
        public Task ApplyAsync(DeezSpoTagSettings settings, long? destinationFolderId, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class StubQueueContext : IDeezerQueueContext
    {
        public bool IsUserPaused(string uuid) => false;
        public Task UpdateWatchlistTrackStatusAsync(string payloadJson, string status, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class StubLoginStorage : ILoginStorageService
    {
        // No saved ARL: EnsureAuthenticatedAsync answers false without dispatching
        // a login request, which is exactly the pure-public-route condition.
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(new LoginData());
        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private sealed class StubScheduler : IPostDownloadTaskScheduler
    {
        public ValueTask EnqueueAsync(string queueUuid, string engine,
            Func<IServiceProvider, CancellationToken, Task> workItem, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public bool TryEnqueue(string queueUuid, string engine,
            Func<IServiceProvider, CancellationToken, Task> workItem) => false;
    }

    private sealed class NullActivityLogWriter : IActivityLogWriter
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
    }

    private sealed class StubPublicDownloads(string fixturePath) : IDeezerPublicDownloadService
    {
        public Exception? ResolveError { get; set; }
        public Action? OnResolve { get; set; }
        public bool FailFinalization { get; set; }
        public int ResolveCalls { get; private set; }
        public int AcquireCalls { get; private set; }

        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ZarzSessionStatus(true, "verified", null, DateTimeOffset.UtcNow));
        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> IsEligibleAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("The queue should use the resolver to determine provider availability.");

        public Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken)
        {
            ResolveCalls++;
            OnResolve?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (ResolveError is not null) throw ResolveError;
            return Task.FromResult(new DeezerPublicDownloadDescriptor(
                "https://cdn.example/media/1/12345/abcdef0123456789.flac",
                RequiresDecryption: false,
                MediaTrackId: trackId,
                SourceFormat: "FLAC"));
        }

        public async Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(
            string trackId, string outputPath, CancellationToken cancellationToken)
        {
            var descriptor = await ResolveDownloadAsync(trackId, cancellationToken);
            var path = await AcquireToFileAsync(descriptor, outputPath, cancellationToken);
            return (path, descriptor);
        }

        public Task<string> AcquireToFileAsync(
            DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
        {
            AcquireCalls++;
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.Copy(fixturePath, outputPath, overwrite: true);
            return Task.FromResult(outputPath);
        }
    }

    private sealed class MetadataHandlerState(MetadataMode mode)
    {
        public HttpResponseMessage Respond(HttpRequestMessage request)
        {
            if (request.RequestUri is not null
                && request.RequestUri.Host.Contains("deezer.com", StringComparison.OrdinalIgnoreCase)
                && request.RequestUri.AbsolutePath.Contains("/track/", StringComparison.OrdinalIgnoreCase))
            {
                return mode == MetadataMode.Throwing
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("""{"error":{"code":800,"message":"no track"}}""", Encoding.UTF8, "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class MetadataHandler(MetadataHandlerState state) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(state.Respond(request));
    }
}
