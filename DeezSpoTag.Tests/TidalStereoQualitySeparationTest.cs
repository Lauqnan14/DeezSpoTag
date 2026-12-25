using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class TidalStereoQualitySeparationTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredDownloadIdentityLookupUsesTheMandatoryCatalogDeadline(bool required)
    {
        using var handler = new SlowVerifiedCatalogHandler();
        var tidal = CreateRegionalService(handler, "US");
        var resolver = new DeezSpoTag.Web.Services.TrackIdentityResolver(
            null!, null!, tidal, null!, null!, null!, null!, null!, null,
            NullLogger<DeezSpoTag.Web.Services.TrackIdentityResolver>.Instance);
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "shazam", null, "Song", "Artist", "Album", "USGZ20930467", 178000,
            TargetPlatforms: ["tidal"], RequiredPlatforms: required ? ["tidal"] : null);
        var result = await resolver.ResolveAsync(request, CancellationToken.None);
        if (required)
        {
            Assert.Equal("812345678902", result.TidalId);
            Assert.Contains(result.Candidates, candidate => candidate.Accepted && candidate.Platform == "tidal");
        }
        else
        {
            Assert.Null(result.TidalId);
            Assert.Contains(result.Candidates, candidate => candidate.Reason == "tidal-timeout");
        }
    }

    private sealed class SlowVerifiedCatalogHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Delay(TimeSpan.FromSeconds(4), token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"items":[{"id":812345678902,"title":"Song","isrc":"USGZ20930467","duration":178,"artist":{"name":"Artist"},"artists":[{"name":"Artist"}],"album":{"title":"Album"}}]}""") };
        }
    }

    [Fact]
    public async Task NativeTidalAlbumNumbersReachDownloadTaggingMetadata()
    {
        using var handler = new ManifestRefreshHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":812345678955,"title":"Song","artist":{"name":"Artist"},"album":{"title":"Album"},"duration":180,"trackNumber":4,"volumeNumber":2}""")
        });
        var service = CreateRegionalService(handler, "US");
        var metadata = await service.ResolveTrackMetadataAsync("812345678955", CancellationToken.None);
        Assert.NotNull(metadata);
        Assert.Equal(4, metadata.GetType().GetProperty("TrackNumber")?.GetValue(metadata));
        using var provider = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
        var track = new DeezSpoTag.Core.Models.Track { Source = "tidal", SourceId = "812345678955", TrackNumber = 37 };
        await new DeezSpoTag.Web.Services.CatalogDownloadMetadataResolver("tidal", provider)
            .ResolveTrackAsync(track, new DeezSpoTagSettings(), CancellationToken.None);
        Assert.Equal(4, track.TrackNumber);
        Assert.Equal(2, track.DiscNumber);
    }

    [Fact]
    public async Task TidalRetainedConversion_RetriesOfflineWithoutDownloadingAudioAgain()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), $"tidal-retained-live-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH");
        using var config = new TestConfigRootScope(directory);
        try
        {
            var fixture = Path.Combine(directory, "fixture.flac");
            await GenerateTestFlacAsync(fixture);
            var mp4 = Path.Combine(directory, "fixture.m4a");
            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-y", "-i", fixture, "-c:a", "copy", "-strict", "-2", "-f", "mp4", mp4 }) start.ArgumentList.Add(argument);
            using (var process = Process.Start(start)!)
            {
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, await error);
            }
            using var server = new SegmentTestServer(new Dictionary<string, byte[]> { ["init"] = await File.ReadAllBytesAsync(mp4) }, false);
            server.Start();
            var manifestRequests = 0;
            using var client = new HttpClient(new ManifestRefreshHandler(_ =>
            {
                manifestRequests++;
                var manifest = System.Text.Json.JsonSerializer.Serialize(new
                { mimeType = "audio/mp4", codecs = "flac", encryptionType = "NONE", urls = new[] { server.Url("init") } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                { manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)) })) };
            }));
            var authentication = new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" };
            var service = await CreateSignedDownloadServiceAsync(client, authentication);
            var method = typeof(TidalDownloadService).GetMethod("DownloadByUrlAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var request = new TidalDownloadRequest { TidalId = "123456788", OutputDir = directory, TrackName = "Retained", ArtistName = "Fixture", AlbumName = "Fixture", Quality = "LOSSLESS", DurationSeconds = 1 };
            Task<string> Download() => (Task<string>)method.Invoke(service,
                [request, "https://listen.tidal.com/track/123456788", null, CancellationToken.None])!;
            var brokenConverter = Path.Combine(directory, "unavailable-converter");
            await File.WriteAllTextAsync(brokenConverter, "#!/bin/sh\nif [ \"$1\" = \"-version\" ]; then exit 0; fi\necho simulated-conversion-failure >&2\nexit 1\n");
            File.SetUnixFileMode(brokenConverter, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", brokenConverter);
            var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(Download);
            Assert.Contains("complete source retained", failure.Message);
            Assert.Single(Directory.GetFiles(directory, "*.m4a.tmp"));
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", previous);
            authentication.SessionToken = "";
            var output = await service.DownloadAsync(request, false, null, null, CancellationToken.None);
            using var tagged = TagLib.File.Create(output);
            Assert.True(tagged.Properties.Duration.TotalSeconds > 0);
            Assert.True(tagged.Properties.BitsPerSample >= 16);
            Assert.Equal(1, manifestRequests);
            Assert.Equal(1, server.RequestCount("init"));
            Assert.Empty(Directory.GetFiles(directory, "*.m4a.tmp"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", previous);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TidalRetainedConversion_ProbeFailureIsCategorizedThenResumesOffline()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), $"tidal-probe-retained-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH");
        using var config = new TestConfigRootScope(directory);
        try
        {
            var fixture = Path.Combine(directory, "fixture.flac");
            await GenerateTestFlacAsync(fixture);
            var mp4 = Path.Combine(directory, "fixture.m4a");
            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-y", "-i", fixture, "-c:a", "copy", "-strict", "-2", "-f", "mp4", mp4 }) start.ArgumentList.Add(argument);
            using (var process = Process.Start(start)!)
            {
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, await error);
            }
            using var server = new SegmentTestServer(new Dictionary<string, byte[]> { ["init"] = await File.ReadAllBytesAsync(mp4) }, false);
            server.Start();
            var manifestRequests = 0;
            using var client = new HttpClient(new ManifestRefreshHandler(_ =>
            {
                manifestRequests++;
                var manifest = System.Text.Json.JsonSerializer.Serialize(new
                { mimeType = "audio/mp4", codecs = "flac", encryptionType = "NONE", urls = new[] { server.Url("init") } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                { manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)) })) };
            }));
            var authentication = new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" };
            var service = await CreateSignedDownloadServiceAsync(client, authentication);
            var method = typeof(TidalDownloadService).GetMethod("DownloadByUrlAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var request = new TidalDownloadRequest { TidalId = "923456781", OutputDir = directory, TrackName = "RetainedProbe", ArtistName = "Fixture", AlbumName = "Fixture", Quality = "LOSSLESS", DurationSeconds = 1 };
            Task<string> Download() => (Task<string>)method.Invoke(service,
                [request, "https://listen.tidal.com/track/923456781", null, CancellationToken.None])!;

            // A configured converter that passes the version probe but fails the conversion
            // exercises retained-audio recovery and the precise persisted conversion cause.
            var brokenConverter = Path.Combine(directory, "failing-converter");
            await File.WriteAllTextAsync(brokenConverter, "#!/bin/sh\nif [ \"$1\" = \"-version\" ]; then exit 0; fi\necho simulated-conversion-failure >&2\nexit 1\n");
            File.SetUnixFileMode(brokenConverter, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", brokenConverter);
            var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(Download);
            Assert.Contains("complete source retained", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("simulated-conversion-failure", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not installed", failure.Message, StringComparison.OrdinalIgnoreCase);
            var retained = Assert.Single(Directory.GetFiles(directory, "*.m4a.tmp"));
            var sourceBytes = await File.ReadAllBytesAsync(retained);

            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", previous);
            authentication.SessionToken = "";
            var output = await service.DownloadAsync(request, false, null, null, CancellationToken.None);
            using var tagged = TagLib.File.Create(output);
            Assert.True(tagged.Properties.Duration.TotalSeconds > 0);
            Assert.True(tagged.Properties.BitsPerSample >= 16);
            Assert.Equal(1, manifestRequests);
            Assert.Equal(1, server.RequestCount("init"));
            Assert.True(sourceBytes.Length > 0, "retained source must survive the failed probe");
            Assert.Empty(Directory.GetFiles(directory, "*.m4a.tmp"));
            Assert.Single(Directory.GetFiles(directory, "*.flac", SearchOption.AllDirectories)
                .Where(path => !string.Equals(Path.GetFileName(path), "fixture.flac", StringComparison.Ordinal)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", previous);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CombinedPath_VerificationReleaseAcquiresFinalizesAndCompletesEnrichment()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), $"tidal-combined-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH");
        using var configRoot = new TestConfigRootScope(directory);
        using var enrichmentHandler = new CombinedEnrichmentHandler();
        using var enrichmentClient = new HttpClient(enrichmentHandler);
        var enrichmentMatcher = new ItunesMatcher(new ItunesClient(enrichmentClient, NullLogger<ItunesClient>.Instance));
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            directory, libraryRoot: Path.Join(directory, "library"), itunesMatcher: enrichmentMatcher);
        try
        {
            // Real SQLite queue with an unrelated paused and canceled row that must stay intact.
            var queueDb = Path.Join(directory, "library.db");
            var queueConfig = harness.Configuration;
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var initialSettings = settings.LoadSettings();
            initialSettings.DownloadLocation = directory;
            initialSettings.EmbedMaxQualityCover = false;
            var tagSettings = initialSettings.Tags ?? new TagSettings();
            tagSettings.Cover = false;
            tagSettings.Lyrics = false;
            tagSettings.SyncedLyrics = false;
            initialSettings.Tags = tagSettings;
            initialSettings.SaveArtwork = false;
            initialSettings.SaveAnimatedArtwork = false;
            initialSettings.SaveArtworkArtist = false;
            initialSettings.SaveLyrics = false;
            initialSettings.LrcType = string.Empty;
            initialSettings.SyncedLyrics = false;
            settings.SaveSettings(initialSettings);
            // Synthetic provider bytes and a local media server are prepared before release so
            // the processor can acquire and prefetch artwork without any live provider call.
            var fixture = Path.Combine(directory, "fixture.flac");
            await GenerateTestFlacAsync(fixture);
            var mp4 = Path.Combine(directory, "fixture.m4a");
            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-y", "-i", fixture, "-c:a", "copy", "-strict", "-2", "-f", "mp4", mp4 }) start.ArgumentList.Add(argument);
            using (var process = Process.Start(start)!)
            {
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, await error);
            }
            using var coverImage = new Image<Rgba32>(1, 1);
            using var coverStream = new MemoryStream();
            await coverImage.SaveAsPngAsync(coverStream);
            using (var verifyCover = await Image.LoadAsync(new MemoryStream(coverStream.ToArray())))
            {
                Assert.Equal(1, verifyCover.Width);
            }
            using var server = new SegmentTestServer(new Dictionary<string, byte[]>
            {
                ["init"] = await File.ReadAllBytesAsync(mp4),
                ["cover"] = coverStream.ToArray()
            }, false);
            server.Start();
            var waitingId = "combined-acquire-wait";
            var trackId = "777000" + Random.Shared.Next(100000, 999999).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var queuedPayload = new TidalQueueItem
            {
                Id = waitingId,
                TidalId = trackId,
                Engine = "tidal",
                Quality = "LOSSLESS",
                Title = "CombinedAcquired",
                Artist = "Fixture",
                Album = "Fixture",
                Cover = server.Url("cover"),
                FallbackPlan = [new("step-0", "tidal", "LOSSLESS", [], "isrc")],
                FallbackHistory = [new("step-0", "failed", "provider_verification_required", "verification required", Generation: 1)],
                RetryGeneration = 1
            };
            var verificationPayload = JsonSerializer.Serialize(queuedPayload);
            var preparedPayload = verificationPayload;
            await SeedQueueRowAsync(queue, "combined-paused", "paused", "{}");
            await SeedQueueRowAsync(queue, "combined-canceled", "canceled", "{}");
            await SeedQueueRowAsync(queue, waitingId, "failed", verificationPayload);
            await using (var db = new SqliteConnection($"Data Source={queueDb}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = "UPDATE download_task SET retry_attempt_count = 3, retry_next_at = $due WHERE queue_uuid = $uuid";
                command.Parameters.AddWithValue("$due", DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
                command.Parameters.AddWithValue("$uuid", waitingId);
                await command.ExecuteNonQueryAsync();
            }
            var pausedBefore = (await queue.GetByUuidAsync("combined-paused"))!;
            var canceledBefore = (await queue.GetByUuidAsync("combined-canceled"))!;

            // Verification releases the waiting row once through the guarded transition.
            var store = new PublicApiSessionVerificationStore(settings);
            var verification = new VerificationRetryService(queue, store, settings,
                new DeezSpoTag.Services.Download.NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
            Assert.Equal(1, await verification.OnSessionVerifiedAsync("tidal", async (uuid, epoch, providers, token) =>
            {
                var observed = await queue.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await queue.TryRequeueVerifiedRetryAsync(observed, preparedPayload, "tidal", 3, epoch, token);
            }));
            Assert.Equal("queued", (await queue.GetByUuidAsync(waitingId))!.Status);

            var catalogHandler = new CombinedCatalogHandler(trackId, () => server.Url("init"));
            using var client = new HttpClient(catalogHandler);
            var authentication = new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" };
            var tidal = await CreateSignedDownloadServiceAsync(client, authentication);

            // Drive the released queue item through the real processor dispatch and the real
            // Tidal engine processor (synthetic HTTP only at the provider boundary).
            var registry = new DownloadCancellationRegistry();
            var listener = new DeezSpoTagListener();
            var retry = new DownloadRetryScheduler(queue, settings, new DeezSpoTag.Services.Download.NullActivityLogWriter(),
                listener, NullLogger<DownloadRetryScheduler>.Instance, registry);
            var processorLogger = new CapturingLogger<TidalEngineProcessor>();
            var processor = CreateRealTidalProcessor(queue, settings, registry, listener, retry, tidal,
                harness.Provider.GetRequiredService<LibraryRepository>(), processorLogger);
            var processorServices = new ServiceCollection()
                .AddSingleton<IQueueEngineProcessor>(processor)
                .BuildServiceProvider();
            var app = new DeezSpoTagApp(NullLogger<DeezSpoTagApp>.Instance,
                new DeezSpoTagApp.Dependencies(settings, listener, retry, queue, registry, new OpenExecutionGate()),
                processorServices);
            await app.ProcessQueueItemAsync((await queue.GetByUuidAsync(waitingId, CancellationToken.None))!, CancellationToken.None);
            var processedState = (await queue.GetByUuidAsync(waitingId, CancellationToken.None))!;
            var acquired = processedState.PayloadJson is not null
                && System.Text.Json.Nodes.JsonNode.Parse(processedState.PayloadJson) is System.Text.Json.Nodes.JsonObject payload
                ? (payload["FilePath"] ?? payload["filePath"])?.ToString() ?? string.Empty
                : string.Empty;
            Assert.True(File.Exists(acquired), $"coverRequests={server.RequestCount("cover")} initRequests={server.RequestCount("init")} acquired={acquired} status={processedState.Status} error={processedState.Error} logs={processorLogger.Messages}");
            Assert.True(string.IsNullOrWhiteSpace(processedState.Error), $"coverRequests={server.RequestCount("cover")} initRequests={server.RequestCount("init")} status={processedState.Status} error={processedState.Error} logs={processorLogger.Messages}");
            Assert.Equal("completed", processedState.Status);
            Assert.Equal(1, catalogHandler.ManifestRequests);
            Assert.Equal(1, server.RequestCount("init"));

            // Configure the canonical profile before the pipeline discovers its work. Only
            // the provider HTTP response is synthetic; matching, writing and ingestion are real.
            using (var beforeEnrichment = TagLib.File.Create(acquired))
            {
                Assert.DoesNotContain("Jazz", beforeEnrichment.Tag.Genres);
                Assert.Equal("CombinedAcquired", beforeEnrichment.Tag.Title);
            }
            var profileService = harness.Provider.GetRequiredService<TaggingProfileService>();
            var profiles = await profileService.LoadAsync();
            var profile = profiles.First(item => item.Id == "lifecycle-profile");
            profile.TagConfig.Genre = TagSource.AutoTagPlatform;
            profile.AutoTag.Data["platforms"] = JsonSerializer.SerializeToElement(new[] { "itunes" });
            profile.AutoTag.Data["gapFillTags"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
            profile.AutoTag.Data["overwrite"] = JsonSerializer.SerializeToElement(true);
            profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(false);
            await profileService.SaveAsync(profiles);
            var pipelineSettings = settings.LoadSettings();
            pipelineSettings.DownloadLocation = directory;
            settings.SaveSettings(pipelineSettings);
            var createOrchestration = typeof(DownloadOrchestrationPendingMutationTest)
                .GetMethod("CreateOrchestration", BindingFlags.Static | BindingFlags.NonPublic)!;
            var orchestration = (DownloadOrchestrationService)createOrchestration.Invoke(
                null, [queueConfig, queue, settings, directory])!;
            void UseHarnessDependency<T>(string fieldName)
            {
                var dependency = harness.Provider.GetService(typeof(T));
                if (dependency is not null)
                {
                    typeof(DownloadOrchestrationService)
                        .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(orchestration, dependency);
                }
            }
            typeof(DownloadOrchestrationService)
                .GetField("_autoTagService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(orchestration, harness.Service);
            UseHarnessDependency<AutoTagProfileResolutionService>("_profileResolutionService");
            UseHarnessDependency<KnownLibraryFileIngestionService>("_knownFileIngestionService");
            typeof(DownloadOrchestrationService)
                .GetField("_downloadMoveService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(orchestration, new AutoTagDownloadMoveService(queue, settings,
                    harness.Provider.GetRequiredService<LibraryRepository>(),
                    harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                    harness.Provider.GetRequiredService<QuickTagService>(), NullLogger<AutoTagDownloadMoveService>.Instance));
            UseHarnessDependency<LibraryRepository>("_libraryRepository");
            UseHarnessDependency<LibraryConfigStore>("_configStore");
            UseHarnessDependency<AutoTagConfigBuilder>("_configBuilder");
            UseHarnessDependency<DeezSpoTagSettingsService>("_settingsService");
            var runPipeline = typeof(DownloadOrchestrationService)
                .GetMethod("RunPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using var pipelineDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Assert.True(await (Task<bool>)runPipeline.Invoke(orchestration, [pipelineDeadline.Token])!);
            var pipelineState = (await queue.GetByUuidAsync(waitingId, CancellationToken.None))!;
            Assert.Equal("completed", pipelineState.EnrichmentStatus);
            Assert.True(enrichmentHandler.Requests > 0, "the pipeline must obtain real fixture metadata");
            var flacOutput = Assert.Single(Directory.GetFiles(directory, "*.flac", SearchOption.AllDirectories)
                .Where(path => !string.Equals(Path.GetFileName(path), "fixture.flac", StringComparison.Ordinal)));

            await using (var db = new SqliteConnection($"Data Source={queueDb}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = @"SELECT COUNT(*) FROM download_task
                    WHERE queue_uuid = $uuid AND (lower(status) = 'retry_waiting' OR lower(enrichment_status) = 'pending')";
                command.Parameters.AddWithValue("$uuid", waitingId);
                Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync()));
                command.CommandText = "SELECT enrichment_status FROM download_task WHERE queue_uuid = $uuid";
                var enrichmentStatus = Convert.ToString(await command.ExecuteScalarAsync());
                Assert.Equal("completed", enrichmentStatus, ignoreCase: true);
            }
            using (var tagged = TagLib.File.Create(flacOutput))
            {
                // The genre was absent before enrichment; this readback proves a physical change.
                Assert.Equal("CombinedAcquired", tagged.Tag.Title);
                Assert.Equal("Fixture", tagged.Tag.Album);
                Assert.Contains("Jazz", tagged.Tag.Genres);
            }

            // Restart: a fresh repository and service must not replay the release or reacquire.
            var reopened = new DownloadQueueRepository(queueConfig, NullLogger<DownloadQueueRepository>.Instance);
            var reopenedVerification = new VerificationRetryService(reopened, store, settings,
                new DeezSpoTag.Services.Download.NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
            Assert.Equal(0, await reopenedVerification.RecoverPendingAsync(async (uuid, epoch, providers, token) =>
            {
                var observed = await reopened.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await reopened.TryRequeueVerifiedRetryAsync(observed, null, null, 3, epoch, token);
            }));
            Assert.Equal("completed", (await reopened.GetByUuidAsync(waitingId))!.Status);
            var pausedAfter = (await reopened.GetByUuidAsync("combined-paused"))!;
            var canceledAfter = (await reopened.GetByUuidAsync("combined-canceled"))!;
            Assert.Equal(pausedBefore.Status, pausedAfter.Status);
            Assert.Equal(pausedBefore.Error, pausedAfter.Error);
            Assert.Equal(pausedBefore.RetryAttemptCount, pausedAfter.RetryAttemptCount);
            Assert.DoesNotContain("provider_verification_required", pausedAfter.PayloadJson!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(canceledBefore.Status, canceledAfter.Status);
            Assert.Equal(canceledBefore.Error, canceledAfter.Error);
            Assert.Equal(canceledBefore.RetryAttemptCount, canceledAfter.RetryAttemptCount);
            Assert.DoesNotContain("provider_verification_required", canceledAfter.PayloadJson!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, catalogHandler.ManifestRequests);
            Assert.Equal(1, server.RequestCount("init"));
            Assert.Single(Directory.GetFiles(directory, "*.flac", SearchOption.AllDirectories)
                .Where(path => !string.Equals(Path.GetFileName(path), "fixture.flac", StringComparison.Ordinal)));
            Assert.Empty(Directory.GetFiles(directory, "*.m4a.tmp"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", previous);
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ImmediatePostDownloadScheduler : IPostDownloadTaskScheduler
    {
        public IServiceProvider? Provider { get; set; }

        public ValueTask EnqueueAsync(string queueUuid, string engine,
            Func<IServiceProvider, CancellationToken, Task> workItem, CancellationToken cancellationToken = default)
            => new(workItem(Provider!, cancellationToken));

        public bool TryEnqueue(string queueUuid, string engine,
            Func<IServiceProvider, CancellationToken, Task> workItem)
        {
            _ = workItem(Provider!, CancellationToken.None);
            return true;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public StringBuilder Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
            => new Scope();

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.AppendLine(formatter(state, exception));
            if (exception is not null) Messages.AppendLine(exception.ToString());
        }

        private sealed class Scope : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new HttpClient(new HttpClientHandler());
    }

    private sealed class ProfileTagSettingsResolver : IDownloadTagSettingsResolver
    {
        private static TagSettings DisabledTags() => new()
        {
            Cover = false,
            Lyrics = false,
            SyncedLyrics = false
        };

        public Task<TagSettings?> ResolveAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<TagSettings?>(DisabledTags());

        public Task<DownloadTagProfileSettings?> ResolveProfileAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadTagProfileSettings?>(new DownloadTagProfileSettings(
                DisabledTags(), "tidal", null, null));
    }

    private sealed class NoopFolderConversionOverlay : IFolderConversionSettingsOverlay
    {
        public Task ApplyAsync(DeezSpoTagSettings settings, long? destinationFolderId, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private static T Uninitialized<T>() where T : class
        => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static TidalEngineProcessor CreateRealTidalProcessor(
        DownloadQueueRepository queue,
        DeezSpoTagSettingsService settings,
        DownloadCancellationRegistry registry,
        DeezSpoTagListener listener,
        DownloadRetryScheduler retry,
        TidalDownloadService tidal,
        LibraryRepository library,
        ILogger<TidalEngineProcessor> logger)
    {
        var postDownloadScheduler = new ImmediatePostDownloadScheduler();
        var services = new ServiceCollection()
            .AddSingleton(queue)
            .AddSingleton(settings)
            .AddSingleton(registry)
            .AddSingleton<IDeezSpoTagListener>(listener)
            .AddSingleton(retry)
            .AddSingleton<IActivityLogWriter>(new DeezSpoTag.Services.Download.NullActivityLogWriter())
            .AddSingleton(Uninitialized<EngineFallbackCoordinator>())
            .AddSingleton<IDownloadTagSettingsResolver>(new ProfileTagSettingsResolver())
            .AddSingleton<IFolderConversionSettingsOverlay>(new NoopFolderConversionOverlay())
            .AddSingleton(new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(postDownloadScheduler)
            .AddSingleton(Uninitialized<LyricsService>())
            .AddSingleton<IHttpClientFactory>(new StubHttpClientFactory())
            .AddSingleton(new ImageDownloader(NullLogger<ImageDownloader>.Instance, new StubHttpClientFactory()))
            .AddSingleton(new AudioTagger(NullLogger<AudioTagger>.Instance, settings))
            .AddSingleton(tidal)
            .BuildServiceProvider();
        postDownloadScheduler.Provider = services;
        return new TidalEngineProcessor(
            new EngineProcessorCommonDependencies(services),
            tidal,
            logger);
    }

    private sealed class CombinedEnrichmentHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("itunes.apple.com", request.RequestUri!.Host);
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {"resultCount":1,"results":[{"wrapperType":"track","kind":"song","trackId":991001,
                "collectionId":991010,"artistId":991020,"trackName":"CombinedAcquired","artistName":"Fixture",
                "collectionName":"Fixture","primaryGenreName":"Jazz","trackTimeMillis":1000,
                "releaseDate":"2020-01-01T00:00:00Z","trackNumber":1,"trackCount":1,"discNumber":1,"discCount":1}]}
                """, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class OpenExecutionGate : IDownloadQueueExecutionGate
    {
        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(true, "open", string.Empty));
    }

    private static async Task SeedQueueRowAsync(
        DownloadQueueRepository queue, string uuid, string status, string payload)
        => await queue.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: "tidal", ArtistName: "Artist " + uuid, TrackTitle: "Track " + uuid,
            Isrc: "ISRC" + Guid.NewGuid().ToString("N")[..10], DeezerTrackId: null, DeezerAlbumId: null,
            DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: 1, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            FinalizationStatus: "pending", EnrichmentStatus: "pending", Status: status,
            PayloadJson: payload, Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow)
        {
            PublicApiUnverifiedWhenQueued = true
        }, CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TidalExpiredAsset_RefreshesOnceWithoutChangingRecordingOrQuality(bool stillExpired)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"tidal-expiry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        using var config = new TestConfigRootScope(directory);
        try
        {
            var fixture = Path.Combine(directory, "fixture.flac");
            await GenerateTestFlacAsync(fixture);
            using var server = new SegmentTestServer(new Dictionary<string, byte[]> { ["init"] = await File.ReadAllBytesAsync(fixture) }, false)
            { RejectMedia2 = true };
            server.Start();
            var requests = 0;
            using var client = new HttpClient(new ManifestRefreshHandler(request =>
            {
                requests++;
                Assert.Equal("/v2/dl/tid", request.RequestUri!.AbsolutePath);
                var manifest = System.Text.Json.JsonSerializer.Serialize(new
                {
                    mimeType = "audio/flac", codecs = "flac", encryptionType = "NONE",
                    urls = new[] { server.Url(requests == 1 || stillExpired ? "media-2" : "init") }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                    { manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)) }))
                };
            }, "123456789"));
            var service = await CreateSignedDownloadServiceAsync(client,
                new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" });
            var download = service.DownloadAsync(new TidalDownloadRequest
            {
                TidalId = "123456789", ServiceUrl = "https://listen.tidal.com/track/987654321",
                OutputDir = directory, TrackName = "Fixture", ArtistName = "Fixture", AlbumName = "Fixture",
                Quality = "LOSSLESS", DurationSeconds = 1
            }, false, null, null, CancellationToken.None);
            if (stillExpired)
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await download);
                var forbidden = Assert.IsType<HttpRequestException>(failure.InnerException);
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            }
            else
            {
                Assert.Equal(await File.ReadAllBytesAsync(fixture), await File.ReadAllBytesAsync(await download));
            }
            Assert.Equal(2, requests);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task<TidalDownloadService> CreateSignedDownloadServiceAsync(HttpClient http, ITidalAccessTokenProvider authentication)
    {
        var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        await coordinator.RegisterScopeAsync(new SessionClientOptions(
            "tidal", "Tidal", "tidal-web@1.2.5", "https://api.zarz.moe/v2", "/dl/tid", "tid",
            SignedSessionContract.BuildBootstrapQuery,
            SignedSessionContract.ResolveVerificationUrl,
            SignedSessionContract.ExchangeGrantAsync,
            SignedSessionContract.RefreshPath), CancellationToken.None);
        await coordinator.EnsureSessionAsync("tidal", (_, _) => Task.FromResult(new SessionBootstrapResult(
            new SignedSession { InstallId = "fixture", SessionId = "fixture", SessionSecret = "fixture-secret", ExpiresAt = DateTimeOffset.UtcNow.AddHours(3) }, null)), CancellationToken.None);
        var registry = new EmptyTidalPublicProviderRegistry { Providers = [new TidalPublicProvider(
            "fixture-" + Guid.NewGuid().ToString("N"), "zarz", "zarz", "https://api.zarz.moe/v2/dl/tid", null, null, true, "online", null, null, null, null, null, null,
            true, new TidalPublicProviderCapabilities(false, true, true, true, true))] };
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(registry), authentication, coordinator);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, http);
        return service;
    }

    [Fact]
    public async Task AcquisitionBudgetTimeout_PreservesTypedCauseInsteadOfNoManifest()
    {
        var root = Path.Join(Path.GetTempPath(), "tidal-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var config = new TestConfigRootScope(root);
        try
        {
            var timeout = new TimeoutException("Stream resolution budget exhausted.");
            using var client = new HttpClient(new ManifestRefreshHandler(request =>
                request.RequestUri!.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ticket":"fixture"}""") }
                    : throw timeout));
            var service = await CreateSignedDownloadServiceAsync(client, new UnauthenticatedTidalAccessTokenProvider());
            var failure = await Assert.ThrowsAsync<TimeoutException>(() => service.DownloadAsync(
                new TidalDownloadRequest { TidalId = "812345678989", Quality = "LOSSLESS", OutputDir = root },
                false, null, null, CancellationToken.None));
            Assert.Same(timeout, failure);
            Assert.Equal(FallbackFailureClassifier.ProviderTimeout, FallbackFailureClassifier.Classify(failure));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("DOLBY_ATMOS")]
    [InlineData("LOSSLESS")]
    public async Task DescriptorRateLimit_PreservesAdvertisedRetryInstant(string quality)
    {
        var root = Path.Join(Path.GetTempPath(), "tidal-retry-after-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var config = new TestConfigRootScope(root);
        try
        {
            using var client = new HttpClient(new StubHttpMessageHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ticket":"fixture"}""") };
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"Too many requests","code":"RATE_LIMITED","retryable":false}""")
                };
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(37));
                return response;
            }));
            var service = await CreateSignedDownloadServiceAsync(client, new UnauthenticatedTidalAccessTokenProvider());
            var before = DateTimeOffset.UtcNow;
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(
                new TidalDownloadRequest { TidalId = "247387560", Quality = quality, OutputDir = root },
                false, null, null, CancellationToken.None));

            Assert.Equal(FallbackFailureClassifier.ProviderRateLimited, FallbackFailureClassifier.Classify(failure));
            var retryAt = FallbackFailureClassifier.GetRetryAfterUtc(failure);
            Assert.NotNull(retryAt);
            Assert.InRange(retryAt.Value, before.AddSeconds(37), DateTimeOffset.UtcNow.AddSeconds(38));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AcquisitionCallerCancellation_IsNotChangedToTimeoutOrNoManifest()
    {
        var root = Path.Join(Path.GetTempPath(), "tidal-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var config = new TestConfigRootScope(root);
        using var cancellation = new CancellationTokenSource();
        try
        {
            using var client = new HttpClient(new ManifestRefreshHandler(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }));
            var service = await CreateSignedDownloadServiceAsync(client, new UnauthenticatedTidalAccessTokenProvider());
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadAsync(
                new TidalDownloadRequest { TidalId = "812345678990", Quality = "LOSSLESS", OutputDir = root },
                false, null, null, cancellation.Token));
            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(failure.CancellationToken.IsCancellationRequested);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class CombinedCatalogHandler(string trackId, Func<string> mediaUrl) : DelegatingHandler(new HttpClientHandler())
    {
        public int ManifestRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.zarz.moe")
            {
                if (request.Headers.Contains("X-Zarz-Signature")
                    && uri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ticket\":\"fixture-ticket\"}")
                    };
                }
                ManifestRequests++;
                var manifest = JsonSerializer.Serialize(new
                {
                    mimeType = "audio/mp4", codecs = "flac", encryptionType = "NONE", urls = new[] { mediaUrl() }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest))
                    }))
                };
            }
            if (uri.Host == "api.tidal.com")
            {
                var track = JsonSerializer.Serialize(new
                {
                    id = long.Parse(trackId),
                    title = "CombinedAcquired",
                    isrc = "USAAA1234567",
                    duration = 1,
                    artist = new { name = "Fixture" },
                    album = new { title = "Fixture" },
                    audioQuality = "LOSSLESS",
                    audioModes = new[] { "STEREO" }
                });
                var body = uri.AbsolutePath.Contains("/tracks/", StringComparison.Ordinal)
                    ? track
                    : "{\"items\":[" + track + "]}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class ManifestRefreshHandler(Func<HttpRequestMessage, HttpResponseMessage> manifest, string? expectedTrackId = null) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "api.zarz.moe")
            {
                Assert.True(request.Headers.Contains("X-Zarz-Signature"));
                if (request.RequestUri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ticket\":\"fixture-ticket\"}") };
                Assert.Contains("fixture-ticket", request.Headers.GetValues("X-Zarz-Ticket"));
                using var payload = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal("LOSSLESS", payload.RootElement.GetProperty("quality").GetString());
                if (expectedTrackId is not null) Assert.Equal(expectedTrackId, payload.RootElement.GetProperty("id").GetString());
                return manifest(request);
            }
            return request.RequestUri.Host == "api.tidal.com" ? manifest(request) : await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task TidalConversionFailure_PreservesTheCompleteInputForRetry()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"tidal-conversion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var input = Path.Combine(directory, "complete-source.m4a.tmp");
        var output = Path.Combine(directory, "output.flac");
        await File.WriteAllBytesAsync(input, [1, 2, 3, 4]);
        try
        {
            var convert = typeof(TidalDownloadService).GetMethod("ConvertTempToFlacAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await (Task)convert.Invoke(null, [input, output, CancellationToken.None])!);
            Assert.True(File.Exists(input));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(input));
            Assert.False(File.Exists(output));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task TidalDashSegments_RetainCompletedSegmentsAcrossFailedAttempts()
    {
        using var server = new SegmentTestServer(simulateFailures: false) { RejectMedia2 = true };
        var siblingsCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeMedia2Response = siblingsCompleted.Task;
        server.Start();
        var directory = Path.Combine(Path.GetTempPath(), $"tidal-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, "audio.bin");
        try
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => InvokeSegmentDownloadAsync(server, output, ["init", "media-1", "media-2"], (progress, _) =>
            {
                if (progress > 60) siblingsCompleted.TrySetResult();
                return Task.CompletedTask;
            }));
            // Let successful parallel siblings settle before checking their retained output.
            server.RejectMedia2 = false;
            await InvokeSegmentDownloadAsync(server, output, ["init", "media-1", "media-2"]);
            Assert.Equal("INIT-ONE-TWO", await File.ReadAllTextAsync(output));
            Assert.Equal(1, server.RequestCount("init"));
            Assert.Equal(1, server.RequestCount("media-1"));
            Assert.Equal(2, server.RequestCount("media-2"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopiedIsrc_CannotOverrideAConflictingSongTitle(bool discoveryOnly)
    {
        using var handler = new StaleTrackHandler(HttpStatusCode.NotFound);
        var service = CreateRegionalService(handler, "US");
        if (discoveryOnly)
            Assert.Null(await service.ResolveTrackUrlAsync("An Entirely Different Song", "Artist", "USGZ20930467", 178, CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveTrackUrlForQualityAsync(
                new TidalTrackUrlResolutionRequest(null, "An Entirely Different Song", "Artist", "Album",
                    "USGZ20930467", 178, "LOSSLESS"), CancellationToken.None));
    }

    [Theory]
    [InlineData("US", "ZA", "US,ZA")]
    [InlineData("GB", "GB", "GB")]
    [InlineData("ZA", "FR", "ZA,GB,FR")]
    public async Task EmptyIsrcSearch_UsesBoundedMarketsInOrder(string configured, string found, string expected)
    {
        using var handler = new RegionalCatalogHandler(found);
        var service = CreateRegionalService(handler, configured);
        var method = typeof(TidalDownloadService).GetMethod("SearchTracksByIsrcAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, new object?[] { "USGZ20930467", 25, CancellationToken.None, null })!;
        await task;
        Assert.Equal(expected.Split(','), handler.Countries);
        Assert.Single((System.Collections.IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!);
    }

    [Fact]
    public async Task RegionalLosslessRecording_DoesNotSatisfyHiResRequest()
    {
        using var handler = new RegionalCatalogHandler("ZA");
        var service = CreateRegionalService(handler, "US");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveTrackUrlForQualityAsync(
            new TidalTrackUrlResolutionRequest(null, "Song", "Artist", "Album", "USGZ20930467", 178, "HI_RES_LOSSLESS"),
            CancellationToken.None));
        Assert.Contains("quality_below_requested", failure.Message);
    }

    [Fact]
    public async Task EmptyIsrcSearch_StopsAfterTheApprovedMarkets()
    {
        using var handler = new RegionalCatalogHandler("DE");
        var service = CreateRegionalService(handler, "US");
        var method = typeof(TidalDownloadService).GetMethod("SearchTracksByIsrcAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, new object?[] { "USGZ20930467", 25, CancellationToken.None, null })!;
        await task;
        Assert.Empty((System.Collections.IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!);
        Assert.Equal(new[] { "US", "ZA", "GB", "FR" }, handler.Countries);
    }

    [Fact]
    public async Task CatalogAccessFailure_DoesNotRotateMarkets()
    {
        using var handler = new RegionalCatalogHandler("ZA", HttpStatusCode.Forbidden);
        var service = CreateRegionalService(handler, "US");
        await Assert.ThrowsAsync<HttpRequestException>(() => service.ResolveTrackUrlForQualityAsync(
            new TidalTrackUrlResolutionRequest(null, "Song", "Artist", "Album", "USGZ20930467", 178, "LOSSLESS"),
            CancellationToken.None));
        Assert.Equal(new[] { "US" }, handler.Countries);
    }

    [Fact]
    public async Task MissingKnownId_UsesRegionalCatalogBeforeDeclaringMissing()
    {
        using var handler = new RegionalCatalogHandler("ZA");
        var service = CreateRegionalService(handler, "US");
        var track = await service.ResolveTrackMetadataAsync("812345678902", CancellationToken.None);
        Assert.NotNull(track);
        Assert.Equal("USGZ20930467", track.Isrc);
        Assert.Equal(new[] { "US", "ZA" }, handler.Countries);
    }

    private static TidalDownloadService CreateRegionalService(HttpMessageHandler handler, string country)
    {
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider { CountryCode = country },
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, new HttpClient(handler, false));
        return service;
    }


    /// <summary>
    /// Native quality details may only speak for the candidate they were fetched for: a
    /// native answer whose ISRC or duration contradicts the search candidate belongs to a
    /// different recording, and its quality is never borrowed onto the candidate.
    /// </summary>
    [Fact]
    public async Task NativeQualityIsNotBorrowedWhenTheNativeDetailsContradictTheCandidate()
    {
        var handler = new ConflictingNativeHandler();
        var service = CreateRegionalService(handler, "US");
        var trackType = typeof(TidalDownloadService).GetNestedType(
            "TidalTrack", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object CreateTrack(long id, string isrc, int duration)
        {
            var track = System.Activator.CreateInstance(trackType)!;
            trackType.GetProperty("Id")!.SetValue(track, id);
            trackType.GetProperty("Isrc")!.SetValue(track, isrc);
            trackType.GetProperty("Duration")!.SetValue(track, duration);
            trackType.GetProperty("Title")!.SetValue(track, "Track " + id);
            return track;
        }
        var listType = typeof(List<>).MakeGenericType(trackType);
        var tracks = (System.Collections.IList)System.Activator.CreateInstance(listType)!;
        tracks.Add(CreateTrack(999, "USAAA1234567", 200));
        tracks.Add(CreateTrack(888, "USAAA1234567", 200));
        var hydrate = typeof(TidalDownloadService).GetMethod(
            "HydrateCatalogQualityAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)hydrate.Invoke(service, [tracks, CancellationToken.None])!;

        var agreeing = tracks.Cast<object>().First(track => (long)trackType.GetProperty("Id")!.GetValue(track)! == 999);
        var conflicting = tracks.Cast<object>().First(track => (long)trackType.GetProperty("Id")!.GetValue(track)! == 888);
        Assert.Equal("LOSSLESS", trackType.GetProperty("AudioQuality")!.GetValue(agreeing) as string);
        Assert.Null(trackType.GetProperty("CatalogQualityFailure")!.GetValue(agreeing));
        // The contradictory native answer was recorded, and the candidate's tier stayed unknown.
        Assert.Equal("", trackType.GetProperty("AudioQuality")!.GetValue(conflicting) as string);
        Assert.NotNull(trackType.GetProperty("CatalogQualityFailure")!.GetValue(conflicting));
    }


    /// <summary>
    /// Eight is a batch/work bound, not a permanent exclusion: candidates beyond the first
    /// batch still earn their native quality tier, and only a deadline the caller enforces
    /// decides how far the hydration reaches.
    /// </summary>
    [Fact]
    public async Task CandidatesBeyondTheFirstHydrationBatch_StillEarnTheirNativeQuality()
    {
        var handler = new SequentialNativeHandler();
        var service = CreateRegionalService(handler, "US");
        var trackType = typeof(TidalDownloadService).GetNestedType(
            "TidalTrack", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var listType = typeof(List<>).MakeGenericType(trackType);
        var tracks = (System.Collections.IList)System.Activator.CreateInstance(listType)!;
        for (var id = 900L; id < 910; id++)
        {
            var track = System.Activator.CreateInstance(trackType)!;
            trackType.GetProperty("Id")!.SetValue(track, id);
            trackType.GetProperty("Isrc")!.SetValue(track, "USAAA1234567");
            trackType.GetProperty("Duration")!.SetValue(track, 200);
            trackType.GetProperty("Title")!.SetValue(track, "Track " + id);
            tracks.Add(track);
        }
        var hydrate = typeof(TidalDownloadService).GetMethod(
            "HydrateCatalogQualityAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)hydrate.Invoke(service, [tracks, CancellationToken.None])!;

        foreach (var track in tracks.Cast<object>())
        {
            Assert.Equal("LOSSLESS", trackType.GetProperty("AudioQuality")!.GetValue(track) as string);
            Assert.Null(trackType.GetProperty("CatalogQualityFailure")!.GetValue(track));
        }
    }

    private sealed class SequentialNativeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/tracks/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("{}") });
            }

            var id = request.RequestUri.AbsolutePath[(request.RequestUri.AbsolutePath.LastIndexOf('/') + 1)..];
            var body = "{\"id\":" + id + ",\"title\":\"Track " + id + "\",\"isrc\":\"USAAA1234567\",\"duration\":200,\"audioQuality\":\"LOSSLESS\"}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(body) });
        }
    }


    /// <summary>
    /// Eight is a hydration batch bound, not a permanent exclusion: through the full
    /// metadata lookup, a quality-compatible candidate beyond the first batch is still
    /// hydrated and selected within the same search.
    /// </summary>
    [Fact]
    public async Task FullLookup_SelectsAQualityCandidateBeyondTheFirstHydrationBatch()
    {
        var entries = new List<string>();
        for (var index = 1; index <= 10; index++)
        {
            entries.Add("{\"type\":\"tracks\",\"id\":\"" + index + "\",\"attributes\":{\"title\":\"Pop Bottles\",\"isrc\":\"USCM50700260\",\"duration\":205}}");
        }
        var catalogBody = "{\"data\":[" + string.Join(",", entries) + "]}";
        var nativeRequests = new List<long>();
        var nativeHandler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var id = long.Parse(path[(path.LastIndexOf('/') + 1)..]);
            lock (nativeRequests)
            {
                nativeRequests.Add(id);
            }
            // The first nine candidates are below the requested tier; only the tenth
            // carries the LOSSLESS answer the request needs.
            var quality = id == 10 ? "LOSSLESS" : "HIGH";
            var body = "{\"id\":" + id + ",\"title\":\"Pop Bottles\",\"artist\":{\"name\":\"Birdman\"},"
                + "\"album\":{\"id\":509,\"title\":\"5 * Stunna\"},\"isrc\":\"USCM50700260\",\"duration\":205,"
                + "\"audioQuality\":\"" + quality + "\",\"audioModes\":[\"STEREO\"]}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var v2Handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogBody) });
        var catalog = new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
            new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(v2Handler)) { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<DeezSpoTag.Integrations.Tidal.TidalTargetCredentials?>(
                new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials("app-token", "US")));
        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" },
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            catalog);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(nativeHandler, false));

        var search = typeof(TidalDownloadService).GetMethod(
            "SearchTrackByMetadataWithIsrcForQualityAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)search.Invoke(service,
            ["Pop Bottles", "Birdman", "5 * Stunna", "USCM50700260", 205, "LOSSLESS", CancellationToken.None])!;
        await task;
        var track = task.GetType().GetProperty("Result")!.GetValue(task)!;

        Assert.Equal(10L, (long)track.GetType().GetProperty("Id")!.GetValue(track)!);
        Assert.Contains(10L, nativeRequests);
    }


    /// <summary>
    /// A completed Tidal catalogue search whose catalogue carries nothing for the
    /// recording is a conclusive scoped absence answer, distinct from identity rejection
    /// and never a provider outage: the shared classifier reads it as unavailability for
    /// the saved step that ran the search.
    /// </summary>
    [Fact]
    public async Task CompletedEmptyCatalogSearch_ClassifiesAsScopedUnavailability()
    {
        var v2Handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") });
        var catalog = new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
            new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(v2Handler)) { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<DeezSpoTag.Integrations.Tidal.TidalTargetCredentials?>(
                new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials("app-token", "US")));
        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" },
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            catalog);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }), false));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ResolveTrackUrlForQualityAsync(
                new TidalTrackUrlResolutionRequest(null, "Absent Song", "Absent Artist", "Album",
                    "USXXX9999999", 200, "LOSSLESS"), CancellationToken.None));

        Assert.Contains("completed_empty_search", failure.Message, StringComparison.Ordinal);
        Assert.Equal(
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Unavailable,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(failure));
    }

    private sealed class ConflictingNativeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.Contains("/tracks/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("{}") });
            }

            var body = path.EndsWith("/tracks/999", StringComparison.Ordinal)
                ? "{\"id\":999,\"title\":\"Track 999\",\"isrc\":\"USAAA1234567\",\"duration\":200,\"audioQuality\":\"LOSSLESS\"}"
                : "{\"id\":888,\"title\":\"A Different Recording\",\"isrc\":\"XXOTHER00000\",\"duration\":250,\"audioQuality\":\"HIRES_LOSSLESS\"}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(body) });
        }
    }

    private sealed class RegionalCatalogHandler(string found, HttpStatusCode? error = null) : HttpMessageHandler
    {
        public List<string> Countries { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var country = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["countryCode"]!;
            Countries.Add(country);
            if (error.HasValue) return Task.FromResult(new HttpResponseMessage(error.Value));
            var isTrack = request.RequestUri.AbsolutePath.Contains("/tracks/", StringComparison.Ordinal);
            const string track = "{\"id\":812345678902,\"title\":\"Song\",\"isrc\":\"USGZ20930467\",\"duration\":178,\"artist\":{\"name\":\"Artist\"},\"album\":{\"title\":\"Album\"},\"audioQuality\":\"LOSSLESS\"}";
            var status = isTrack && country != found ? HttpStatusCode.NotFound : HttpStatusCode.OK;
            var body = isTrack ? (country == found ? track : "{}") : (country == found ? "{\"items\":[" + track + "]}" : "{\"items\":[]}");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task QualityCompatibleExactRecording_DoesNotPerformBroadSearches()
    {
        using var handler = new StaleTrackHandler(HttpStatusCode.NotFound);
        using var client = new HttpClient(handler);
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()), new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var result = await service.ResolveTrackUrlForQualityAsync(
            new TidalTrackUrlResolutionRequest(null, "Song", "Artist", "Album", "USGZ20930467", 178, "LOSSLESS"),
            CancellationToken.None);
        Assert.Equal("https://listen.tidal.com/track/39565351", result);
        Assert.Equal(1, handler.Searches);
    }

    [Theory]
    [InlineData("za", "ZA")]
    [InlineData("GB", "GB")]
    [InlineData("invalid", "US")]
    public async Task PublicCatalog_UsesConfiguredCountryWithoutRequiringLogin(string configured, string expected)
    {
        using var handler = new CountryCaptureHandler();
        using var client = new HttpClient(handler);
        var tokens = new UnauthenticatedTidalAccessTokenProvider { CountryCode = configured };
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()), tokens,
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var method = typeof(TidalDownloadService).GetMethod("SearchTracksViaPublicApiAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, new object[] { "Song Artist", 25, CancellationToken.None })!;
        Assert.Equal(new[] { expected }, handler.Countries);
        Assert.Equal(0, tokens.AuthenticationRequests);
    }

    [Fact]
    public async Task TrackMetadataCache_DoesNotReuseAnotherMarketsResult()
    {
        using var handler = new CountryCaptureHandler();
        using var client = new HttpClient(handler);
        var tokens = new UnauthenticatedTidalAccessTokenProvider();
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()), tokens,
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        Assert.Equal("US Song", (await service.ResolveTrackMetadataAsync("812345678901", CancellationToken.None))?.Title);
        tokens.CountryCode = "ZA";
        Assert.Equal("ZA Song", (await service.ResolveTrackMetadataAsync("812345678901", CancellationToken.None))?.Title);
        Assert.Equal(new[] { "US", "ZA" }, handler.Countries);
    }

    private sealed class CountryCaptureHandler : HttpMessageHandler
    {
        public List<string> Countries { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var country = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["countryCode"] ?? "";
            Countries.Add(country);
            var body = request.RequestUri.AbsolutePath.Contains("/tracks/", StringComparison.Ordinal)
                ? System.Text.Json.JsonSerializer.Serialize(new { id = 812345678901L, title = country + " Song", duration = 178, artist = new { name = "Artist" } })
                : "{\"items\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(403, false)]
    public async Task PersistedTrackLookup_NeverSearchesForAnotherTrackWhenSavedIdFails(int status, bool isNotFound)
    {
        using var handler = new StaleTrackHandler((HttpStatusCode)status);
        using var client = new HttpClient(handler);
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(), new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var task = service.ResolveTrackUrlForQualityAsync(
            new TidalTrackUrlResolutionRequest("157768510", "Song", "Artist", "Album",
                "USGZ20930467", 178, "LOSSLESS"), CancellationToken.None);
        // The supplied ID is the identity authority: a missing saved track answers
        // "unresolved" for that ID and must never fall through to a metadata search
        // that returns a different track.
        if (isNotFound)
        {
            Assert.Null(await task);
            Assert.Equal(0, handler.Searches);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => task);
            Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
            Assert.Equal(0, handler.Searches);
        }
    }

    [Fact]
    public async Task PersistedTrackLookup_QualityMismatchDoesNotSearchForAnotherTrack()
    {
        using var handler = new QualityMismatchTrackHandler();
        using var client = new HttpClient(handler);
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(), new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);

        // The saved track validates as this recording but cannot satisfy Hi-Res: the
        // step stays unresolved for the saved ID instead of searching for another one.
        // Unique track ID: the by-ID metadata cache is process-wide.
        var result = await service.ResolveTrackUrlForQualityAsync(
            new TidalTrackUrlResolutionRequest("157768521", "Song", "Artist", "Album",
                "USGZ20930467", 178, "HI_RES"), CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, handler.Searches);
    }

    [Fact]
    public async Task QualityFacts_CapturedFromSavedTrack_AnswerStereoTiers()
    {
        using var handler = new QualityMismatchTrackHandler();
        using var client = new HttpClient(handler);
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(), new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);

        // Unique track ID: the by-ID metadata cache is process-wide.
        var facts = await service.GetQualityFactsByIdAsync(157768522, CancellationToken.None);

        Assert.NotNull(facts);
        Assert.Equal("LOSSLESS", facts!.AudioQuality);
        Assert.Contains("STEREO", facts.AudioModes);
        Assert.False(TidalDownloadService.QualityFactsCanSatisfy(facts, "HI_RES"));
        Assert.True(TidalDownloadService.QualityFactsCanSatisfy(facts, "LOSSLESS"));
    }

    [Fact]
    public async Task SavedTidalIdStep_DoesNotSearchCatalogEvenWithFallbackSearchOn()
    {
        using var handler = new StaleTrackHandler(HttpStatusCode.NotFound);
        using var client = new HttpClient(handler);
        var tidalService = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(), new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tidalService, client);
        var search = new EngineFallbackSearchService(null!,
            NullLogger<EngineFallbackSearchService>.Instance, tidalDownloadService: tidalService);
        var request = new EngineFallbackSearchRequest(
            "tidal", "", string.Empty, string.Empty, string.Empty, "157768510", string.Empty,
            "USGZ20930467", "Song", "Artist", "Album", 178000, string.Empty, "LOSSLESS",
            "stereo", string.Empty, string.Empty, null, string.Empty, true);

        var result = await search.ResolveAsync(request, CancellationToken.None);

        Assert.Equal("https://listen.tidal.com/track/157768510", result.ResolvedUrl);
        Assert.Equal(0, handler.TrackLookups);
        Assert.Equal(0, handler.Searches);
    }

    [Fact]
    public async Task SavedTidalIdWinsOverDifferingSameEngineSourceUrl()
    {
        using var handler = new StaleTrackHandler(HttpStatusCode.NotFound);
        using var client = new HttpClient(handler);
        var tidalService = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(), new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tidalService, client);
        var search = new EngineFallbackSearchService(null!,
            NullLogger<EngineFallbackSearchService>.Instance, tidalDownloadService: tidalService);
        var request = new EngineFallbackSearchRequest(
            "tidal", "https://listen.tidal.com/track/999999999", string.Empty, string.Empty, string.Empty, "157768510", string.Empty,
            "USGZ20930467", "Song", "Artist", "Album", 178000, string.Empty, "LOSSLESS",
            "stereo", string.Empty, string.Empty, null, string.Empty, true);

        var result = await search.ResolveAsync(request, CancellationToken.None);

        Assert.Equal("https://listen.tidal.com/track/157768510", result.ResolvedUrl);
        Assert.Equal(0, handler.TrackLookups);
        Assert.Equal(0, handler.Searches);
    }

    private sealed class StaleTrackHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Searches { get; private set; }
        public int TrackLookups { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Any by-ID track path (trailing numeric segment) gets the configured
            // status; search paths are counted separately.
            var path = request.RequestUri!.AbsolutePath;
            var lastSegment = path.TrimEnd('/').Split('/').Last();
            if (path.Contains("/tracks/", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(lastSegment, out _))
            {
                TrackLookups++;
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
            }
            Searches++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                "{\"items\":[{\"id\":39565351,\"title\":\"Song\",\"isrc\":\"USGZ20930467\",\"duration\":178,\"artist\":{\"name\":\"Artist\"},\"album\":{\"title\":\"Album\"},\"audioQuality\":\"LOSSLESS\",\"audioModes\":[\"STEREO\"]}]}") });
        }
    }

    private sealed class QualityMismatchTrackHandler : HttpMessageHandler
    {
        public int Searches { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            var lastSegment = path.TrimEnd('/').Split('/').Last();
            if (path.Contains("/tracks/", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(lastSegment, out var requestedTrackId))
            {
                // The saved recording itself, at CD quality only: valid identity,
                // insufficient for a Hi-Res request. Any other request is a search
                // (or album listing) that must never happen for this saved ID. The
                // requested ID is echoed so tests can use unique IDs and never share
                // the process-wide track-metadata cache across scenarios.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    "{\"id\":" + requestedTrackId + ",\"title\":\"Song\",\"isrc\":\"USGZ20930467\",\"duration\":178,\"artist\":{\"name\":\"Artist\"},\"album\":{\"id\":123,\"title\":\"Album\"},\"audioQuality\":\"LOSSLESS\",\"audioModes\":[\"STEREO\"]}") });
            }
            Searches++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                "{\"items\":[{\"id\":39565351,\"title\":\"Song\",\"isrc\":\"USGZ20930467\",\"duration\":178,\"artist\":{\"name\":\"Artist\"},\"album\":{\"title\":\"Album\"},\"audioQuality\":\"HIRES_LOSSLESS\",\"audioModes\":[\"STEREO\"]}]}") });
        }
    }

    [Fact]
    public async Task PublicTrackSearchPaginatesWithoutExceedingProviderPageLimit()
    {
        var requests = new List<(int Limit, int Offset)>();
        using var client = new HttpClient(new SearchPageHandler(requests));
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(), new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var method = typeof(TidalDownloadService).GetMethod("SearchTracksViaPublicApiAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, new object[] { "Song Artist", 100, CancellationToken.None })!;
        await task;
        var tracks = (System.Collections.ICollection)task.GetType().GetProperty("Result")!.GetValue(task)!;
        Assert.Equal(100, tracks.Count);
        Assert.Equal(new[] { (50, 0), (50, 50) }, requests);
    }

    [Fact]
    public void FfmpegVersionProbeDrainsLargeOutputWithoutReportingExecutableMissing()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(Path.GetTempPath(), "tool-version-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(path, "#!/bin/sh\ndd if=/dev/zero bs=1024 count=128 2>/dev/null\nprintf '\\n'\ndd if=/dev/zero bs=1024 count=128 >&2 2>/dev/null\nprintf '\\n' >&2\nexit 0\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.True(DeezSpoTag.Services.Download.Shared.Utils.ExternalToolResolver.TryExecuteVersion(path));
        }
        finally { File.Delete(path); }
    }

    // ---- Task 4: typed FFmpeg probe outcomes and retained finalization ----

    private static (bool Success, string? Path, string? Code, string Diagnostic) Probe(string executable)
    {
        var method = typeof(DeezSpoTag.Services.Download.Shared.Utils.ExternalToolResolver)
            .GetMethod("ProbeVersion", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("ProbeVersion was not found.");
        var result = method.Invoke(null, [executable])!;
        var type = result.GetType();
        return (
            (bool)type.GetProperty("IsSuccess")!.GetValue(result)!,
            (string?)type.GetProperty("Path")!.GetValue(result),
            type.GetProperty("FailureCode")!.GetValue(result)?.ToString(),
            (string)type.GetProperty("Diagnostic")!.GetValue(result)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToolProbe_PathPermissionDenialPreservesLaterExecutableSearch(bool laterExecutable)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "tool-path-permission-" + Guid.NewGuid().ToString("N"));
        var deniedDirectory = Directory.CreateDirectory(Path.Combine(root, "denied")).FullName;
        var executableDirectory = Directory.CreateDirectory(Path.Combine(root, "executable")).FullName;
        var command = "review-tool-" + Guid.NewGuid().ToString("N");
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var denied = Path.Combine(deniedDirectory, command);
            File.WriteAllText(denied, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(denied, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (laterExecutable)
            {
                var executable = Path.Combine(executableDirectory, command);
                File.WriteAllText(executable, "#!/bin/sh\nexit 0\n");
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator,
                deniedDirectory, executableDirectory, previousPath));

            var result = Probe(command);

            Assert.Equal(laterExecutable, result.Success);
            Assert.Equal(laterExecutable ? null : "PermissionDenied", result.Code);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ToolProbe_MissingBareCommandReportsNotFound()
    {
        var missing = "definitely-not-a-real-command-" + Guid.NewGuid().ToString("N");
        var probed = Probe(missing);

        Assert.False(probed.Success);
        Assert.Equal("NotFound", probed.Code);
    }

    [Fact]
    public void ToolProbe_DistinguishesAbsencePermissionExitAndTimeout()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "tool-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var missing = Probe(Path.Combine(root, "absent"));
            Assert.False(missing.Success);
            Assert.Equal("NotFound", missing.Code);

            var noExec = Path.Combine(root, "no-exec");
            File.WriteAllText(noExec, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(noExec, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var denied = Probe(noExec);
            Assert.False(denied.Success);
            Assert.Equal("PermissionDenied", denied.Code);

            var failing = Path.Combine(root, "failing");
            File.WriteAllText(failing, "#!/bin/sh\necho probe-failed >&2\nexit 3\n");
            File.SetUnixFileMode(failing, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var failed = Probe(failing);
            Assert.False(failed.Success);
            Assert.Equal("NonZeroExit", failed.Code);
            Assert.Contains("probe-failed", failed.Diagnostic, StringComparison.Ordinal);

            var hanging = Path.Combine(root, "hanging");
            File.WriteAllText(hanging, "#!/bin/sh\nif [ \"$1\" = \"-version\" ]; then sleep 30; fi\nexit 0\n");
            File.SetUnixFileMode(hanging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var timedOut = Probe(hanging);
            Assert.False(timedOut.Success);
            Assert.Equal("TimedOut", timedOut.Code);

            var working = Path.Combine(root, "working");
            File.WriteAllText(working, "#!/bin/sh\ndd if=/dev/zero bs=1024 count=64 2>/dev/null\ndd if=/dev/zero bs=1024 count=64 >&2 2>/dev/null\nexit 0\n");
            File.SetUnixFileMode(working, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var ok = Probe(working);
            Assert.True(ok.Success);
            Assert.Equal(working, ok.Path);
            Assert.Null(ok.Code);
            Assert.True(ok.Diagnostic.Length <= 4096, "probe diagnostics must be bounded");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ToolProbe_InheritingChildCannotExtendTheBoundedProbe()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "tool-probe-inherit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // The direct child exits successfully immediately but leaves a grandchild holding the
            // inherited stdout pipe. Waiting for pipe drainage must not extend the 3s probe bound.
            var script = Path.Combine(root, "inherit");
            File.WriteAllText(script, "#!/bin/sh\nif [ \"$1\" = \"-version\" ]; then (sleep 6; echo held-open) & exit 0; fi\nexit 0\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var stopwatch = Stopwatch.StartNew();
            var probed = Probe(script);
            stopwatch.Stop();
            Assert.False(probed.Success);
            Assert.Equal("TimedOut", probed.Code);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(6),
                $"probe took {stopwatch.ElapsedMilliseconds} ms, code={probed.Code}");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ToolProbe_TerminatesInheritedDescendantsOnTimeout()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "tool-probe-descendant-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var pidFile = Path.Combine(root, "descendant.pid");
        var marker = Path.Combine(root, "descendant.done");
        try
        {
            var script = Path.Combine(root, "inherit");
            File.WriteAllText(script,
                $"#!/bin/sh\nif [ \"$1\" = \"-version\" ]; then (trap '' HUP; sleep 30; echo done > {marker}) & echo $! > {pidFile}; exit 0; fi\nexit 0\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var probed = Probe(script);
            Assert.Equal("TimedOut", probed.Code);
            Assert.True(File.Exists(pidFile), "the descendant must have been observed");
            var pid = int.Parse(File.ReadAllText(pidFile).Trim());

            for (var attempt = 0; attempt < 20 && IsAlive(pid); attempt++) Thread.Sleep(100);
            Assert.False(IsAlive(pid), $"descendant {pid} still alive after the probe timed out; stat={ReadStat(pid)}");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string ReadStat(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/stat"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "<gone>"; }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            var stat = ReadStat(pid);
            if (stat == "<gone>") return false;
            var state = stat[(stat.LastIndexOf(')') + 2)..];
            return state.Length > 0 && state[0] != 'Z';
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    [Fact]
    public void ResolveExecutableResult_DoesNotTryTheSecondaryOverrideAfterPrimaryFails()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "tool-override-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var primary = Environment.GetEnvironmentVariable("DEEZSPOTAG_TESTTOOL_PATH");
        var secondary = Environment.GetEnvironmentVariable("TESTTOOL_PATH");
        try
        {
            var working = Path.Combine(root, "working-testtool");
            File.WriteAllText(working, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(working, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_TESTTOOL_PATH", Path.Combine(root, "absent-primary"));
            Environment.SetEnvironmentVariable("TESTTOOL_PATH", working);

            var method = typeof(DeezSpoTag.Services.Download.Shared.Utils.ExternalToolResolver)
                .GetMethod("ResolveExecutableResult", BindingFlags.Public | BindingFlags.Static)!;
            var result = method.Invoke(null, ["testtool"])!;
            var type = result.GetType();
            Assert.False((bool)type.GetProperty("IsSuccess")!.GetValue(result)!);
            Assert.Null(type.GetProperty("Path")!.GetValue(result));
            var attempts = (System.Collections.IEnumerable)type.GetProperty("Attempts")!.GetValue(result)!;
            var diagnostics = attempts.Cast<object>()
                .Select(attempt => attempt.GetType().GetProperty("Diagnostic")?.GetValue(attempt)?.ToString() ?? string.Empty)
                .ToArray();
            Assert.Contains(diagnostics, diagnostic => diagnostic.Contains("absent-primary", StringComparison.Ordinal));
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Contains(working, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_TESTTOOL_PATH", primary);
            Environment.SetEnvironmentVariable("TESTTOOL_PATH", secondary);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FfmpegProbeFailureMessages_AreAccurate()
    {
        var resolverType = typeof(DeezSpoTag.Services.Download.Shared.Utils.ExternalToolResolver);
        var describe = typeof(TidalDownloadService).GetMethod(
            "DescribeFfmpegProbeFailure", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DescribeFfmpegProbeFailure was not found.");
        var resultType = resolverType.GetNestedType("ToolProbeResult", BindingFlags.Public)!;
        var failureFactory = resultType.GetMethod("Failure", BindingFlags.Public | BindingFlags.Static)!;
        var codeType = resolverType.GetNestedType("ToolProbeFailureCode", BindingFlags.Public)!;

        string Message(string code, string detail)
        {
            var probe = failureFactory.Invoke(null, [Enum.Parse(codeType, code), detail])!;
            return (string)describe.Invoke(null, [probe])!;
        }

        Assert.Contains("probe timed out", Message("TimedOut", "detail"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("was not found", Message("NotFound", "detail"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("denied permission", Message("PermissionDenied", "detail"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be started", Message("StartFailed", "detail"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("exited unsuccessfully", Message("NonZeroExit", "detail"), StringComparison.OrdinalIgnoreCase);
        Assert.All(new[] { "TimedOut", "NotFound", "PermissionDenied", "StartFailed", "NonZeroExit" },
            code => Assert.Contains("complete source retained", Message(code, "detail"), StringComparison.OrdinalIgnoreCase));
    }

    private sealed class SearchPageHandler(List<(int Limit, int Offset)> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var limit = int.Parse(query["limit"]!); var offset = int.Parse(query["offset"]!);
            requests.Add((limit, offset));
            if (limit > 50) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                { Content = new StringContent("{\"userMessage\":\"Too big page, max page size is [50]\"}") });
            var tracks = Enumerable.Range(offset + 1, limit).Select(id => new { id, title = "Song", isrc = "USGZ20930467", duration = 176,
                artist = new { name = "Artist" } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { items = tracks })) });
        }
    }

    [Theory]
    [InlineData("Creepin' (with The Weeknd & 21 Savage)", "Creepin'", null, "21 Savage", "Metro Boomin", "HEROES & VILLAINS", 221, 221, true)]
    [InlineData("Cry Baby", "Cry Baby", null, "David Guetta", "Clean Bandit", "Cry Baby", 157, 157, true)]
    [InlineData("Will You Still Love Me Tomorrow (Digitally Remastered: 1999)", "Will You Still Love Me Tomorrow", "Digitally Remastered: 1999", "Dionne Warwick", "Dionne Warwick", "The Definitive Collection", 330, 330, true)]
    [InlineData("Ananipenda (Remix)", "Ananipenda", null, "Platform", "Platform", "Ananipenda (Remix)", 289, 290, true)]
    [InlineData("Ananipenda (Remix)", "Ananipenda", null, "Platform", "Platform", "Ananipenda (Remix)", 289, 320, false)]
    [InlineData("Ananipenda (Live)", "Ananipenda", null, "Platform", "Platform", "Ananipenda (Live)", 289, 290, false)]
    [InlineData("Ananipenda", "Ananipenda", "Remix", "Platform", "Platform", "Ananipenda", 289, 290, false)]
    public void TidalExactRecording_UsesAllCreditsAndVersionWithoutAcceptingDifferentVariants(
        string sourceTitle, string title, string? version, string sourceArtist, string primaryArtist,
        string album, int expectedDuration, int duration, bool accepted)
    {
        var method = typeof(TidalDownloadService).GetMethod("ValidateResolvedTrack", BindingFlags.Static | BindingFlags.NonPublic)!;
        var json = System.Text.Json.JsonSerializer.Serialize(new { id = 343424218, title, version, isrc = "ZA56E2415566", duration,
            artist = new { name = primaryArtist }, artists = new[] { new { name = primaryArtist }, new { name = sourceArtist } },
            album = new { title = album.Replace(" (Remix)", "") } });
        var track = System.Text.Json.JsonSerializer.Deserialize(json, method.GetParameters()[0].ParameterType)!;
        var result = (DeezSpoTag.Services.Matching.TrackCandidateValidationResult)method.Invoke(null,
            new object[] { track, sourceTitle, sourceArtist, album, "ZA56E2415566", expectedDuration })!;
        Assert.Equal(accepted, result.Accepted);
    }

    [Fact]
    public void TidalReadinessRemainsObservationalAndRefreshStaysAtDownloadBoundary()
    {
        var source = File.ReadAllText(Path.Join(FindRepoRoot(), "DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs"));
        var start = source.IndexOf("public Task<bool> HasPublicDownloadSessionAsync", StringComparison.Ordinal);
        var end = source.IndexOf("public Task<bool> PeekPublicDownloadSessionAsync", start, StringComparison.Ordinal);
        var readiness = source[start..end];
        // Tidal's readiness methods now delegate to the one shared signed client; there is no
        // second transport implementation to keep in sync with the other two providers.
        Assert.Contains("_zarz.HasUsableSessionAsync", readiness);
        Assert.Contains("_zarz.PeekUsableSessionAsync", source);
        Assert.DoesNotContain("EnsureSessionAsync", readiness);
        Assert.DoesNotContain("Bootstrap", readiness);
        Assert.DoesNotContain("Refresh", readiness);
        Assert.Contains("_zarz = new SessionClient", source);
        Assert.Contains("_zarz.SendSignedRequestAsync", source);
        // The shared client owns the only signed-request transport, so the delegation above is
        // the sole occurrence in the service source: Tidal keeps no second implementation.
        Assert.Equal(1, source.Split("SendSignedRequestAsync").Length - 1);
        Assert.DoesNotContain("private static string Base64UrlNoPadding", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TidalMatchingLosslessRecordingReportsQualityMismatchDespiteUnrelatedHiResResults(bool unrelatedHiRes)
    {
        var items = new List<object>
        {
            new { id = 39565351, title = "Big Boy", isrc = "USGZ20930467", duration = 178,
                artist = new { name = "The Jackson 5" }, audioQuality = "LOSSLESS", audioModes = new[] { "STEREO" } }
        };
        if (unrelatedHiRes)
            items.Add(new { id = 123, title = "Other Song", isrc = "USGZ20930468", duration = 178,
                artist = new { name = "Other Artist" }, audioQuality = "HI_RES_LOSSLESS", audioModes = new[] { "STEREO" },
                mediaMetadata = new { tags = new[] { "HIRES_LOSSLESS" } } });
        using var client = new HttpClient(new CatalogResponseHandler(HttpStatusCode.OK,
            System.Text.Json.JsonSerializer.Serialize(new { items })));
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()), new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var method = typeof(TidalDownloadService).GetMethod("SearchTrackByMetadataWithIsrcForQualityAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, new object[]
            { "Big Boy", "The Jackson Five", "The First Recordings", "USGZ20930467", 176, "HI_RES", CancellationToken.None })!;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await task);
        Assert.Contains("quality_below_requested", failure.Message);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task TidalCatalogFailure_PreservesStatusInsteadOfReturningEmpty(int status)
    {
        var handler = new CatalogResponseHandler((HttpStatusCode)status, "{}");
        var task = InvokeCatalogRequest(handler, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => task);
        Assert.Equal((HttpStatusCode)status, failure.StatusCode);
        Assert.Contains("catalog lookup failed", failure.Message);
    }

    [Fact]
    public async Task TidalCatalogSuccessfulEmptyResponse_IsDistinctFromFailedAccess()
    {
        var result = await InvokeCatalogRequest(new CatalogResponseHandler(HttpStatusCode.OK, "{\"items\":[]}"), CancellationToken.None);
        Assert.NotNull(result);
    }

    [Fact]
    public async Task TidalCatalogCallerCancellation_RemainsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeCatalogRequest(
            new CatalogResponseHandler(HttpStatusCode.OK, "{}"), cancellation.Token));
    }

    private static async Task<object?> InvokeCatalogRequest(HttpMessageHandler handler, CancellationToken ct)
    {
        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        using var client = new HttpClient(handler);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, client);
        var method = typeof(TidalDownloadService).GetMethod("SendTidalPublicJsonOrDefaultAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(object));
        return await (Task<object?>)method.Invoke(service,
            new object?[] { "https://catalog.invalid/search", (Action<Exception>)(_ => { }), ct, null })!;
    }

    private sealed class CatalogResponseHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public void TidalValidation_AcceptsBigBoyExactIsrcWithVerifiedArtistAlias()
    {
        var track = BuildTidalTrack("STEREO", "LOSSLESS");
        var type = track.GetType();
        type.GetProperty("Id")!.SetValue(track, 39565351L);
        type.GetProperty("Title")!.SetValue(track, "Big Boy");
        type.GetProperty("Isrc")!.SetValue(track, "USGZ20930467");
        type.GetProperty("Duration")!.SetValue(track, 178);
        var artistType = type.GetProperty("Artist")!.PropertyType;
        var artist = Activator.CreateInstance(artistType)!;
        artistType.GetProperty("Name")!.SetValue(artist, "The Jackson 5");
        type.GetProperty("Artist")!.SetValue(track, artist);
        var method = typeof(TidalDownloadService).GetMethod("ValidateResolvedTrack", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = (DeezSpoTag.Services.Matching.TrackCandidateValidationResult)method.Invoke(null,
            new object[] { track, "Big Boy", "The Jackson Five", "The First Recordings", "USGZ20930467", 176 })!;
        Assert.True(result.Accepted);
    }

    [Fact]
    public void TidalAtmosValidation_FailsClosedWhenFfprobeCannotConfirmAtmos()
    {
        var source = File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs")));
        var methodStart = source.IndexOf("private static bool IsAtmosDurationAcceptable", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private static bool TryReadFfprobeAtmosAudio", methodStart, StringComparison.Ordinal);
        var method = source[methodStart..methodEnd];

        Assert.Contains("if (!TryReadFfprobeAtmosAudio", method, StringComparison.Ordinal);
        Assert.Contains("return false;", method, StringComparison.Ordinal);
        Assert.DoesNotContain("return true;\n        }", method, StringComparison.Ordinal);
    }

    [Fact]
    public void TidalProviderStagesAndDirectAssets_HaveBoundedTransientRetries()
    {
        var source = File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs")));

        Assert.Contains("MaxProviderStageAttempts", source, StringComparison.Ordinal);
        Assert.Contains("ExecuteProviderJsonStageWithRetryAsync", source, StringComparison.Ordinal);
        Assert.Contains("FetchProviderTextWithRetryAsync", source, StringComparison.Ordinal);
        Assert.Contains("ResolveProviderRetryDelay", source, StringComparison.Ordinal);
        Assert.Contains("response.Headers.RetryAfter", source, StringComparison.Ordinal);
        Assert.Contains("Tidal audio asset download produced a zero-byte file", source, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("LOW", "LOW")]
    [InlineData("HIGH", "HIGH")]
    [InlineData("LOSSLESS", "LOSSLESS")]
    [InlineData("HI_RES", "HI_RES")]
    [InlineData("HI_RES_LOSSLESS", "HI_RES_LOSSLESS")]
    [InlineData("MAX_HI_RES", "HI_RES_LOSSLESS")]
    [InlineData("ATMOS", "DOLBY_ATMOS")]
    [InlineData("DOLBY_ATMOS", "DOLBY_ATMOS")]
    public void TidalRequestBuilder_PreservesDistinctFallbackTier(string inputQuality, string expectedQueueQuality)
    {
        var item = new TidalQueueItem { Quality = inputQuality };
        var settings = new DeezSpoTagSettings { TidalQuality = "LOSSLESS" };

        var request = TidalRequestBuilder.BuildRequest(item, settings);

        Assert.Equal(expectedQueueQuality, request.Quality);
    }

    [Fact]
    public void TidalRequestBuilder_UsesConfiguredTidalQualityWhenPayloadHasNoQuality()
    {
        var item = new TidalQueueItem();
        var settings = new DeezSpoTagSettings { TidalQuality = "HI_RES" };

        var request = TidalRequestBuilder.BuildRequest(item, settings);

        Assert.Equal("HI_RES", request.Quality);
    }

    [Fact]
    public void TidalUnmappedDownload_PerformsQualityAwareCatalogResolutionBeforeManifestAcquisition()
    {
        var source = File.ReadAllText(Path.Join(
            FindRepoRoot(),
            "DeezSpoTag.Services",
            "Download",
            "Tidal",
            "TidalDownloadService.cs"));
        var qualityResolution = source.IndexOf(
            "tidalUrl = await ResolveTrackUrlForQualityAsync(",
            StringComparison.Ordinal);
        var manifestAcquisition = source.IndexOf(
            "return await DownloadByUrlAsync(",
            qualityResolution,
            StringComparison.Ordinal);

        Assert.True(qualityResolution >= 0);
        Assert.True(manifestAcquisition > qualityResolution);
        Assert.Contains("if (!IsTidalAtmosRequest(request))", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TidalFallbackResolution_UsesTheActiveStepsQuality()
    {
        var source = File.ReadAllText(Path.Join(
            FindRepoRoot(),
            "DeezSpoTag.Services",
            "Download",
            "Fallback",
            "EngineFallbackCoordinator.cs"));

        Assert.Contains(
            "Quality = step.Quality ?? context.ResolutionRequest.Quality",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TidalManifestRouting_UsesOnlyEnabledPublicProvidersForAudio()
    {
        var source = File.ReadAllText(Path.Join(FindRepoRoot(), "DeezSpoTag.Services", "Download", "Tidal", "TidalDownloadService.cs"));
        var start = source.IndexOf("private async Task<IReadOnlyList<string>> GetDownloadUrlCandidatesAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private static string BuildProviderManifestCacheKey", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var routing = source[start..end];
        Assert.Contains("_providerSource.GetRotatedProviderRecordsAsync(cancellationToken)", routing, StringComparison.Ordinal);
        Assert.Contains("FetchManifestFromProviderAsync(provider, trackId, quality, cancellationToken)", routing, StringComparison.Ordinal);
        Assert.Contains("adapter.AcquireManifestAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("HasAuthenticatedSessionAsync", routing, StringComparison.Ordinal);
        Assert.DoesNotContain("FetchManifestFromAuthenticatedApiAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TryFetchManifestFromCredentialApiAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TidalDashSegments_RetryIndependentlyAndMergeInManifestOrder()
    {
        using var server = new SegmentTestServer();
        server.Start();
        var outputDirectory = Path.Join(Path.GetTempPath(), $"deezspotag-tidal-segments-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputDirectory);
        var outputPath = Path.Join(outputDirectory, "combined.bin");

        try
        {
            var service = new TidalDownloadService(
                NullLogger<TidalDownloadService>.Instance,
                new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
                new UnauthenticatedTidalAccessTokenProvider(),
                new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
            var method = typeof(TidalDownloadService).GetMethod(
                "DownloadSegmentsAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);

            var task = Assert.IsAssignableFrom<Task>(method.Invoke(
                service,
                [
                    new[]
                    {
                        server.Url("init"),
                        server.Url("media-1"),
                        server.Url("media-2")
                    },
                    outputPath,
                    null,
                    CancellationToken.None
                ]));
            await task;

            Assert.Equal("INIT-ONE-TWO", await File.ReadAllTextAsync(outputPath));
            Assert.Equal(1, server.RequestCount("init"));
            Assert.Equal(2, server.RequestCount("media-1"));
            Assert.Equal(2, server.RequestCount("media-2"));
            Assert.Empty(Directory.GetDirectories(outputDirectory, "*.segments-*"));
        }
        finally
        {
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task TidalDashSegments_ProduceTaggableAudioWithoutDroppingWrittenMetadata()
    {
        var outputDirectory = Path.Join(Path.GetTempPath(), $"deezspotag-tidal-tags-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputDirectory);
        var sourcePath = Path.Join(outputDirectory, "source.flac");
        var outputPath = Path.Join(outputDirectory, "downloaded.flac");

        try
        {
            await GenerateTestFlacAsync(sourcePath);
            var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
            var firstBoundary = sourceBytes.Length / 3;
            var secondBoundary = firstBoundary * 2;
            var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["init"] = sourceBytes[..firstBoundary],
                ["media-1"] = sourceBytes[firstBoundary..secondBoundary],
                ["media-2"] = sourceBytes[secondBoundary..]
            };

            using var server = new SegmentTestServer(payloads, simulateFailures: false);
            server.Start();
            await InvokeSegmentDownloadAsync(
                server,
                outputPath,
                ["init", "media-1", "media-2"]);

            Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(outputPath));

            using (var tagFile = TagLib.File.Create(outputPath))
            {
                tagFile.Tag.Title = "Segment Download Title";
                tagFile.Tag.Performers = ["Primary Artist", "Featured Artist"];
                tagFile.Tag.AlbumArtists = ["Album Artist"];
                tagFile.Tag.Album = "Segment Download Album";
                tagFile.Tag.Genres = ["Hip-Hop", "R&B"];
                tagFile.Tag.Track = 7;
                tagFile.Tag.TrackCount = 12;
                tagFile.Tag.Disc = 1;
                tagFile.Tag.DiscCount = 2;
                tagFile.Tag.Year = 2026;
                tagFile.Tag.Comment = "Tidal segment metadata verification";
                tagFile.Save();
            }

            using var verified = TagLib.File.Create(outputPath);
            Assert.Equal("Segment Download Title", verified.Tag.Title);
            Assert.Equal(new[] { "Primary Artist", "Featured Artist" }, verified.Tag.Performers);
            Assert.Equal(new[] { "Album Artist" }, verified.Tag.AlbumArtists);
            Assert.Equal("Segment Download Album", verified.Tag.Album);
            Assert.Equal(new[] { "Hip-Hop", "R&B" }, verified.Tag.Genres);
            Assert.Equal(7u, verified.Tag.Track);
            Assert.Equal(12u, verified.Tag.TrackCount);
            Assert.Equal(1u, verified.Tag.Disc);
            Assert.Equal(2u, verified.Tag.DiscCount);
            Assert.Equal(2026u, verified.Tag.Year);
            Assert.Equal("Tidal segment metadata verification", verified.Tag.Comment);
            Assert.True(verified.Properties.Duration > TimeSpan.Zero);
        }
        finally
        {
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData("LOSSLESS", "LOSSLESS")]
    [InlineData("HI_RES", "HI_RES")]
    [InlineData("HI_RES_LOSSLESS", "HI_RES_LOSSLESS")]
    public void TidalApiRequestQuality_PreservesStereoFallbackStep(string inputQuality, string expectedRequestQuality)
    {
        var type = typeof(DeezSpoTag.Services.Download.QualityCatalog).Assembly.GetType(
            "DeezSpoTag.Services.Download.Shared.TidalStereoQuality",
            throwOnError: true)!;
        var method = type.GetMethod(
            "ToTidalRequestQuality",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [typeof(string)],
            modifiers: null)!;

        var requestQuality = (string)method.Invoke(null, [inputQuality])!;

        Assert.Equal(expectedRequestQuality, requestQuality);
    }

    [Theory]
    [InlineData("HI_RES", "audio/mp4", "mp4a.40.2", 44100, 0)]
    [InlineData("HI_RES", "audio/flac", "flac", 44100, 16)]
    [InlineData("HI_RES_LOSSLESS", "audio/flac", "flac", 96000, 24)]
    [InlineData("LOSSLESS", "audio/flac", "flac", 96000, 24)]
    public void TidalManifestGate_RejectsWrongStereoQualityBeforeDownload(
        string requestedQuality,
        string mimeType,
        string codec,
        int sampleRate,
        int bitDepth)
    {
        var exception = Assert.Throws<TargetInvocationException>(() =>
            EnsureManifestMatchesRequest(
                BuildDashManifestCandidate(mimeType, codec, sampleRate, bitDepth),
                requestedQuality));

        Assert.Contains("Tidal manifest quality mismatch", exception.InnerException?.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("LOSSLESS", "audio/flac", "flac", 44100, 16)]
    [InlineData("HI_RES", "audio/flac", "flac", 96000, 24)]
    [InlineData("HI_RES_LOSSLESS", "audio/flac", "flac", 192000, 24)]
    public void TidalManifestGate_AcceptsMatchingStereoQualityBeforeDownload(
        string requestedQuality,
        string mimeType,
        string codec,
        int sampleRate,
        int bitDepth)
    {
        EnsureManifestMatchesRequest(
            BuildDashManifestCandidate(mimeType, codec, sampleRate, bitDepth),
            requestedQuality);
    }

    private static void EnsureManifestMatchesRequest(string candidate, string requestedQuality)
    {
        var method = typeof(TidalDownloadService).GetMethod(
            "EnsureTidalManifestMatchesRequestedQuality",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        method.Invoke(null, [candidate, requestedQuality, false]);
    }

    // Regression coverage for a real production failure: track 328353593 ("Been looking for
    // you" by EMDA), confirmed stereo via the provider's own response (audioMode="STEREO",
    // codecs="flac"), was rejected with "provider returned Tidal Dolby Atmos" purely because
    // its CDN-signed media segment token -- a long, effectively random base64 auth string --
    // happened to contain the substring "joc". IsAtmosManifest scans the raw decoded manifest
    // text for Atmos signals (see TidalManifestGate_DetectsGenuineAtmosManifestViaRepresentationId
    // below for why it has to), but must redact the URL-bearing DASH attributes first so a
    // token's coincidental substring can't trigger a false positive. A stereo manifest whose
    // token happens to contain an Atmos-looking substring must still be accepted for a
    // stereo/Hi-Res request.
    [Fact]
    public void TidalManifestGate_IgnoresAtmosLookingSubstringInsideCdnSignedSegmentToken()
    {
        var manifest = BuildDashManifestCandidateWithSegmentToken(
            "audio/flac", "flac", 96000, 24, "abcJOCdef1234SignedTokenValue");

        EnsureManifestMatchesRequest(manifest, "HI_RES");
    }

    // Regression coverage for the real Atmos manifest structure captured live from the 
    // provider for Tidal track 360943742 ("Espresso" by Sabrina Carpenter, a genuine Dolby Atmos
    // release, captured 2026-08-07): mimeType="audio/mp4" and codecs="ec-3" carry NO Atmos
    // signal at all -- the only indicator anywhere on that manifest is the DASH Representation's
    // id="EAC3_JOC" attribute. An earlier version of this fix (removing RawText scanning
    // entirely to fix the false positive above) would have made IsAtmosManifest return false for
    // every genuine Atmos manifest, since neither MimeType nor Codecs ever carries the signal.
    // IsAtmosManifest must still scan RawText (with URLs redacted) to catch this.
    [Fact]
    public void TidalManifestGate_DetectsGenuineAtmosManifestViaRepresentationId()
    {
        var manifest = BuildAtmosDashManifestCandidate();

        Assert.True(InvokeIsAtmosManifest(manifest));
    }

    // Regression coverage for the resolution-time counterpart to the manifest-gate tests
    // above: Tidal represents an Atmos master as a distinct track ID from its stereo
    // counterpart, but tags it with the same quality-tier tags (e.g. HIRES_LOSSLESS) as its
    // underlying encode. A track whose audioModes is ["DOLBY_ATMOS"] must never be accepted
    // for a stereo/Hi-Res/Lossless request just because its tags look hi-res -- otherwise the
    // Atmos ID gets persisted as the resolved identity, and the mismatch only surfaces later,
    // at download time, once the provider actually returns Atmos content for a stereo ask.
    [Theory]
    [InlineData("DOLBY_ATMOS", "HIRES_LOSSLESS", "HI_RES", false)]
    [InlineData("DOLBY_ATMOS", "HIRES_LOSSLESS", "HI_RES_LOSSLESS", false)]
    [InlineData("DOLBY_ATMOS", "HIRES_LOSSLESS", "LOSSLESS", false)]
    [InlineData("DOLBY_ATMOS", "LOSSLESS", "LOW", false)]
    [InlineData("DOLBY_ATMOS", "HIRES_LOSSLESS", "DOLBY_ATMOS", true)]
    [InlineData("DOLBY_ATMOS", "HIRES_LOSSLESS", "ATMOS", true)]
    [InlineData("STEREO", "HIRES_LOSSLESS", "HI_RES", true)]
    [InlineData("STEREO", "HIRES_LOSSLESS", "DOLBY_ATMOS", false)]
    public void TidalTrackCanSatisfyQuality_NeverAcceptsAnAtmosOnlyTrackForAStereoRequest(
        string audioMode,
        string tag,
        string requestedQuality,
        bool expected)
    {
        var track = BuildTidalTrack(audioMode, tag);
        var method = typeof(TidalDownloadService).GetMethod(
            "TidalTrackCanSatisfyQuality",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var result = (bool)method.Invoke(null, [track, requestedQuality])!;

        Assert.Equal(expected, result);
    }

    [Fact]
    public void AtmosOnlyTidalIdentity_ResolvesStereoCounterpartInsteadOfFailingTheJob()
    {
        var source = File.ReadAllText(Path.Join(
            FindRepoRoot(),
            "DeezSpoTag.Services",
            "Download",
            "Tidal",
            "TidalDownloadService.cs"));
        var fallbackSearch = File.ReadAllText(Path.Join(
            FindRepoRoot(),
            "DeezSpoTag.Services",
            "Download",
            "Fallback",
            "EngineFallbackSearchService.cs"));

        Assert.Contains("TryResolveStereoCounterpartAsync", source, StringComparison.Ordinal);
        Assert.Contains("GetAlbumTracksAsync", source, StringComparison.Ordinal);
        Assert.Contains("IsTidalAtmosOnlyTrack", source, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "&& !string.Equals(request.Engine, TidalEngine, StringComparison.OrdinalIgnoreCase)",
            fallbackSearch,
            StringComparison.Ordinal);
    }

    private static object BuildTidalTrack(string audioMode, string tag)
    {
        var trackType = typeof(TidalDownloadService).GetNestedType("TidalTrack", BindingFlags.NonPublic)!;
        var json = $$"""
            {
                "id": 328353593,
                "title": "Been looking for you",
                "audioQuality": "LOSSLESS",
                "audioModes": ["{{audioMode}}"],
                "mediaMetadata": { "tags": ["{{tag}}"] }
            }
            """;
        return System.Text.Json.JsonSerializer.Deserialize(json, trackType)!;
    }

    /// <summary>
    /// The v2 catalogue mapper must carry the recording's quality tier (and audio modes) into the
    /// candidate. Dropping them left AudioQuality empty and the gate rejected every tier - the
    /// regression that stranded all Tidal candidates during identity resolution.
    /// </summary>
    [Theory]
    [InlineData("HI_RES_LOSSLESS", "HI_RES_LOSSLESS", true)]
    [InlineData("HI_RES_LOSSLESS", "HI_RES", true)]
    [InlineData("HI_RES_LOSSLESS", "LOSSLESS", true)]
    [InlineData("LOSSLESS", "LOSSLESS", true)]
    [InlineData("LOSSLESS", "HIGH", true)]
    [InlineData("LOSSLESS", "HI_RES", false)]
    [InlineData("HIGH", "HIGH", true)]
    [InlineData("HIGH", "LOSSLESS", false)]
    [InlineData("LOW", "LOW", true)]
    [InlineData("LOW", "HIGH", false)]
    public void CatalogMappedTrackRetainsItsQualityTierForTheGate(
        string catalogAudioQuality,
        string requestedQuality,
        bool expected)
    {
        var catalogTrack = new TidalCatalogTrack(
            "34354727", "Pop Bottles", "Birdman", "5 _ Stunna", 260000, "USCM50700260",
            AudioQuality: catalogAudioQuality,
            AudioModes: ["STEREO"]);
        var mapper = typeof(TidalDownloadService).GetMethod(
            "FromCatalogTrack", BindingFlags.NonPublic | BindingFlags.Static)!;
        var mapped = mapper.Invoke(null, [catalogTrack])!;
        var gate = typeof(TidalDownloadService).GetMethod(
            "TidalTrackCanSatisfyQuality", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(expected, (bool)gate.Invoke(null, [mapped, requestedQuality])!);
    }

    [Fact]
    public void CatalogMappedTrackRetainsItsAtmosMode()
    {
        var catalogTrack = new TidalCatalogTrack(
            "1275886", "Pop Bottles", "Birdman", "5 _ Stunna", 260000, "USCM50700260",
            AudioQuality: "HI_RES_LOSSLESS",
            AudioModes: ["DOLBY_ATMOS"]);
        var mapper = typeof(TidalDownloadService).GetMethod(
            "FromCatalogTrack", BindingFlags.NonPublic | BindingFlags.Static)!;
        var mapped = mapper.Invoke(null, [catalogTrack])!;
        var gate = typeof(TidalDownloadService).GetMethod(
            "TidalTrackCanSatisfyQuality", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.True((bool)gate.Invoke(null, [mapped, "DOLBY_ATMOS"])!);
        Assert.False((bool)gate.Invoke(null, [mapped, "LOSSLESS"])!);
    }

    /// <summary>
    /// The live v2 catalogue carries no audioQuality/audioModes, so the mapper alone cannot
    /// answer the gate. This reproduces the exact regression: a v2 ISRC response with no
    /// quality attributes plus a native details answer of LOSSLESS must yield a candidate the
    /// quality gate accepts for a LOSSLESS request - not the false "quality below requested"
    /// verdict that stranded every Tidal candidate.
    /// </summary>
    [Fact]
    public async Task CatalogCandidatesHydrateQualityFromNativeDetailsBeforeTheGate()
    {
        const string v2IsrcResponse = """
            {"data":[{"type":"tracks","id":"1275886","attributes":{"title":"Pop Bottles (Main)","isrc":"USCM50700260","duration":205}},
                     {"type":"tracks","id":"34354727","attributes":{"title":"Pop Bottles","isrc":"USCM50700260","duration":205}}]}
            """;
        const string nativeDetailsResponse = """
            {"id":1275886,"title":"Pop Bottles (Main)","artist":{"name":"Birdman"},"artists":[{"name":"Birdman"},{"name":"Lil Wayne"}],
             "album":{"id":509,"title":"5 * Stunna"},"isrc":"USCM50700260","duration":205,
             "audioQuality":"LOSSLESS","audioModes":["STEREO"],"mediaMetadata":{"tags":["LOSSLESS"]}}
            """;

        var nativeRequests = 0;
        var nativeHandler = new StubHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref nativeRequests);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(nativeDetailsResponse) };
        });
        var v2Handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v2IsrcResponse) });

        var catalog = new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
            new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(v2Handler)) { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<DeezSpoTag.Integrations.Tidal.TidalTargetCredentials?>(
                new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials("app-token", "US")));

        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" },
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            catalog);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(nativeHandler));

        var search = typeof(TidalDownloadService).GetMethod(
            "SearchTrackByMetadataWithIsrcForQualityAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)search.Invoke(service,
            ["Pop Bottles", "Birdman", "5 * Stunna", "USCM50700260", 205, "LOSSLESS", CancellationToken.None])!;
        await task;
        var track = task.GetType().GetProperty("Result")!.GetValue(task)!;
        Assert.True(nativeRequests > 0, "quality must be hydrated before the requested-quality gate");
        var gate = typeof(TidalDownloadService).GetMethod("TidalTrackCanSatisfyQuality", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal("LOSSLESS", track.GetType().GetProperty("AudioQuality")!.GetValue(track));
        Assert.True((bool)gate.Invoke(null, [track, "LOSSLESS"])!);

    }

    [Fact]
    public async Task RecordingLookupDoesNotSpendItsDeadlineHydratingUnrelatedQualityCandidates()
    {
        const string catalogBody = """
            {"data":[{"type":"tracks","id":"812345679994","attributes":{"title":"Unrelated","isrc":"USCM50700261","duration":178}},
                     {"type":"tracks","id":"812345679993","attributes":{"title":"Song","isrc":"USCM50700260","duration":178}}]}
            """;
        using var http = new HttpClient(new SelectiveNativeDetailsHandler());
        var catalog = new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
            new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(new StubHttpMessageHandler(_ =>
                new(HttpStatusCode.OK) { Content = new StringContent(catalogBody) }))) { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<TidalTargetCredentials?>(new("app", "US")));
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()), new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance), catalog);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, http);
        var resolver = new DeezSpoTag.Web.Services.TrackIdentityResolver(
            null!, null!, service, null!, null!, null!, null!, null!, null,
            NullLogger<DeezSpoTag.Web.Services.TrackIdentityResolver>.Instance);
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "shazam", null, "Song", "Artist", "Album", "USCM50700260", 178000,
            TargetPlatforms: ["tidal"], RequiredPlatforms: ["tidal"]);
        var result = await resolver.ResolveAsync(request, CancellationToken.None);
        Assert.Equal("812345679993", result.TidalId);
        Assert.Contains(result.Candidates, candidate => candidate.Accepted && candidate.Platform == "tidal");
    }

    private sealed class SelectiveNativeDetailsHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/812345679993", StringComparison.Ordinal))
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                {"id":812345679993,"title":"Song","isrc":"USCM50700260","duration":178,
                 "artist":{"name":"Artist"},"artists":[{"name":"Artist"}],"album":{"title":"Album"},"audioQuality":"LOSSLESS","audioModes":["STEREO"]}
                """) };
        }
    }

    [Fact]
    public async Task CatalogQualityLookupFailureDoesNotProveUnavailableQuality()
    {
        const string body = """
            {"data":[{"type":"tracks","id":"812345679991","attributes":{"title":"Song","isrc":"USCM50700260","duration":205}}]}
            """;
        using var nativeHttp = new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.Forbidden)));
        var catalog = new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
            new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(new StubHttpMessageHandler(_ =>
                new(HttpStatusCode.OK) { Content = new StringContent(body) }))) { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<TidalTargetCredentials?>(new("app-token", "US")));
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance), catalog);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, nativeHttp);
        var method = typeof(TidalDownloadService).GetMethod("SearchTrackByMetadataWithIsrcForQualityAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => (Task)method.Invoke(service,
            ["Song", "Artist", "Album", "USCM50700260", 205, "LOSSLESS", CancellationToken.None])!);
        Assert.DoesNotContain("quality_below_requested", error.Message, StringComparison.Ordinal);
        Assert.Contains("catalog lookup failed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Forbidden, Assert.IsType<HttpRequestException>(error).StatusCode);
    }

    [Fact]
    public async Task PublicAcquisitionDoesNotUsePersonalTidalPlayback()
    {
        var credentials = new UnauthenticatedTidalAccessTokenProvider { SessionToken = "personal-token" };
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()), credentials,
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        using var http = new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.Unauthorized)));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, http);
        var method = typeof(TidalDownloadService).GetMethod("GetDownloadUrlCandidatesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)method.Invoke(service,
            [812345679992L, new TidalDownloadRequest { Quality = "LOSSLESS" }, CancellationToken.None])!);
        Assert.Contains("pool is empty", error.Message);
        Assert.Equal(0, credentials.AuthenticationRequests);
    }

    [Fact]
    public async Task CoolingTidalProvider_IsDeferredBeforeAnyManifestRequest()
    {
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(4);
        var registry = new EmptyTidalPublicProviderRegistry
        {
            Providers =
            [
                new TidalPublicProvider(
                    "zarz", "zarz", "zarz", "https://api.zarz.moe/v2/dl/tid", null, null,
                    true, "degraded", null, null, "timeout", "Provider check timed out.", null, retryAt)
            ]
        };
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(registry),
            new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        var method = typeof(TidalDownloadService).GetMethod("GetDownloadUrlCandidatesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)method.Invoke(service,
            [812345679992L, new TidalDownloadRequest { Quality = "LOSSLESS" }, CancellationToken.None])!);

        Assert.Contains("cooling down until", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(retryAt, FallbackFailureClassifier.GetRetryAfterUtc(error));
        Assert.Equal(retryAt, FallbackFailureClassifier.GetDeferredUntilUtc(error));
    }

    [Fact]
    public async Task ExpiredSessionBootstrapTransportFailure_SecondProviderStillResolves()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "deezspotag-tidal-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        try
        {
            using var scope = new TestConfigRootScope(rootPath);
            var registry = new EmptyTidalPublicProviderRegistry
            {
                Providers =
                [
                    ProbeProvider("zarz-1"),
                    ProbeProvider("zarz-2")
                ]
            };
            var service = await CreateTidalProbeServiceAsync(rootPath, registry, bootstrapTransportFailures: 1);
            var request = new TidalDownloadRequest { Quality = "LOSSLESS" };

            var candidates = await InvokeGetDownloadUrlCandidatesAsync(service, 812345679993L, request);

            Assert.Single(candidates);
            Assert.Equal("zarz-2", request.ResolvedPublicProviderId);
            Assert.Contains(("zarz-1", "transient"), registry.RecordedFailures);
        }
        finally
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    [Fact]
    public async Task ExpiredSessionBootstrapTransportFailure_SoleProvider_SurfacesTransientFailure()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "deezspotag-tidal-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        try
        {
            using var scope = new TestConfigRootScope(rootPath);
            var registry = new EmptyTidalPublicProviderRegistry
            {
                Providers = [ProbeProvider("zarz-1")]
            };
            var service = await CreateTidalProbeServiceAsync(rootPath, registry, bootstrapTransportFailures: int.MaxValue);

            var error = await Assert.ThrowsAsync<HttpRequestException>(
                () => InvokeGetDownloadUrlCandidatesAsync(service, 812345679994L, new TidalDownloadRequest { Quality = "LOSSLESS" }));

            Assert.Contains("bootstrap transport unavailable", error.Message, StringComparison.Ordinal);
            Assert.Contains(("zarz-1", "transient"), registry.RecordedFailures);
        }
        finally
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    private static TidalPublicProvider ProbeProvider(string id) => new(
        id, id, "zarz", "https://api.zarz.moe/v2/dl/tid", null, null,
        true, "online", null, null, null, null, null, null,
        RequiresVerification: true);

    private static async Task<TidalDownloadService> CreateTidalProbeServiceAsync(
        string rootPath,
        EmptyTidalPublicProviderRegistry registry,
        int bootstrapTransportFailures)
    {
        var options = new SessionClientOptions(
            "tidal", "Tidal", "tidal-web@1.2.5", "https://api.zarz.moe/v2", "/dl/tid", "tid",
            SignedSessionContract.BuildBootstrapQuery,
            SignedSessionContract.ResolveVerificationUrl,
            SignedSessionContract.ExchangeGrantAsync,
            SignedSessionContract.RefreshPath);
        var seedCoordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        await seedCoordinator.RegisterScopeAsync(options, CancellationToken.None);
        await seedCoordinator.EnsureSessionAsync("tidal", (_, _) => Task.FromResult(
            new SessionBootstrapResult(new SignedSession
            {
                InstallId = "fixture-install", SessionId = "fixture-session",
                SessionSecret = "fixture-secret", ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
            }, null)), CancellationToken.None);
        var sessionPath = Path.Join(rootPath, "tidal", "zarz-signed-session.json");
        var stored = JsonSerializer.Deserialize<SignedSession>(await File.ReadAllTextAsync(sessionPath))!;
        stored.ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1);
        await File.WriteAllTextAsync(sessionPath, JsonSerializer.Serialize(stored));

        var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        await coordinator.RegisterScopeAsync(options, CancellationToken.None);
        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(registry),
            new UnauthenticatedTidalAccessTokenProvider(),
            coordinator);
        var bootstrapCalls = 0;
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                if (bootstrapCalls <= bootstrapTransportFailures)
                {
                    throw new HttpRequestException("bootstrap transport unavailable");
                }
                var expiry = DateTimeOffset.UtcNow.AddHours(5).ToString("o");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{expiry}}"}""",
                        Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ticket_id":"fixture-ticket"}""", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/dl/tid", StringComparison.Ordinal))
            {
                var manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    """{"mimeType":"audio/mp4","codecs":"flac","encryptionType":"NONE","urls":["https://audio.invalid/init.mp4"]}"""));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { manifest }), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(handler, disposeHandler: false));
        return service;
    }

    private static async Task<IReadOnlyList<string>> InvokeGetDownloadUrlCandidatesAsync(
        TidalDownloadService service, long trackId, TidalDownloadRequest request)
    {
        var method = typeof(TidalDownloadService).GetMethod(
            "GetDownloadUrlCandidatesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return await (Task<IReadOnlyList<string>>)method.Invoke(
            service, [trackId, request, CancellationToken.None])!;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    /// <summary>
    /// The live defect: the request says "Pop Bottles (feat. Lil Wayne)" and Tidal names the
    /// same recording "Pop Bottles (Main)" (same ISRC, artists and duration, LOSSLESS). The
    /// strict recording-title guard must accept an exact-ISRC candidate whose only difference
    /// is that neutral primary-edit label - while still rejecting a genuinely different edit.
    /// </summary>
    [Fact]
    public async Task ExactIsrcCandidateWithNeutralMainLabelIsAcceptedAndRemixStillRejected()
    {
        const string v2IsrcResponse = """
            {"data":[{"type":"tracks","id":"1275886","attributes":{"title":"Pop Bottles (Main)","isrc":"USCM50700260","duration":205}},
                     {"type":"tracks","id":"3672640","attributes":{"title":"Pop Bottles (Remix)","isrc":"USCM50700260","duration":205}}]}
            """;
        const string nativeMain = """
            {"id":1275886,"title":"Pop Bottles (Main)","artist":{"name":"Birdman"},"artists":[{"name":"Birdman"},{"name":"Lil Wayne"}],
             "album":{"id":509,"title":"5 * Stunna"},"isrc":"USCM50700260","duration":205,
             "audioQuality":"LOSSLESS","audioModes":["STEREO"],"mediaMetadata":{"tags":["LOSSLESS"]}}
            """;

        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var body = request.RequestUri!.AbsolutePath.Contains("/v2/")
                ? v2IsrcResponse
                : nativeMain;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }

        var catalog = new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
            new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(new StubHttpMessageHandler(Respond)))
                { SkipPacing = true, MaxAttempts = 1 },
            _ => Task.FromResult<DeezSpoTag.Integrations.Tidal.TidalTargetCredentials?>(
                new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials("app-token", "US")));

        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" },
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            catalog);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(new StubHttpMessageHandler(Respond)));

        var resolveForQuality = typeof(TidalDownloadService).GetMethod(
            "SearchTrackByMetadataWithIsrcForQualityAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)resolveForQuality.Invoke(service,
            ["Pop Bottles (feat. Lil Wayne)", "Birdman", "5 * Stunna", "USCM50700260", 205, "LOSSLESS", CancellationToken.None])!;
        await task;
        var matched = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var trackType = typeof(TidalDownloadService).GetNestedType("TidalTrack", BindingFlags.NonPublic)!;

        Assert.Equal(1275886L, (long)trackType.GetProperty("Id")!.GetValue(matched)!);

        // Control: the same ISRC but the catalogue offers only a "(Live)" edit - a genuinely
        // different recording. The strict variant guard must still reject it.
        const string v2LiveOnly = """
            {"data":[{"type":"tracks","id":"3672640","attributes":{"title":"Pop Bottles (Live)","isrc":"USCM50700260","duration":205}}]}
            """;
        HttpResponseMessage RespondLive(HttpRequestMessage request)
            => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("/v2/") ? v2LiveOnly : nativeMain) };
        var liveOnlyService = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider { SessionToken = "local-fixture" },
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
                new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(new StubHttpMessageHandler(RespondLive)))
                    { SkipPacing = true, MaxAttempts = 1 },
                _ => Task.FromResult<DeezSpoTag.Integrations.Tidal.TidalTargetCredentials?>(
                    new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials("app-token", "US"))));
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(liveOnlyService, new HttpClient(new StubHttpMessageHandler(RespondLive)));

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            var liveTask = (Task)resolveForQuality.Invoke(liveOnlyService,
                ["Pop Bottles (feat. Lil Wayne)", "Birdman", "5 * Stunna", "USCM50700260", 205, "LOSSLESS", CancellationToken.None])!;
            return liveTask;
        });
        Assert.Contains("identity_unresolved", rejected.Message, StringComparison.Ordinal);
    }

    private static string BuildDashManifestCandidate(
        string mimeType,
        string codec,
        int sampleRate,
        int bitDepth)
    {
        var bitDepthAttribute = bitDepth > 0 ? $" bitDepth=\"{bitDepth}\"" : string.Empty;
        var manifest = $"""
            <MPD>
              <Period>
                <AdaptationSet mimeType="{mimeType}" contentType="audio">
                  <Representation bandwidth="1000000" codecs="{codec}" audioSamplingRate="{sampleRate}"{bitDepthAttribute}>
                    <SegmentTemplate initialization="https://media.example/init.mp4" media="https://media.example/segment-$Number$.m4s" startNumber="1">
                      <SegmentTimeline><S d="1" /></SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        return "MANIFEST:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest));
    }

    private static string BuildDashManifestCandidateWithSegmentToken(
        string mimeType,
        string codec,
        int sampleRate,
        int bitDepth,
        string segmentToken)
    {
        var bitDepthAttribute = bitDepth > 0 ? $" bitDepth=\"{bitDepth}\"" : string.Empty;
        var manifest = $"""
            <MPD>
              <Period>
                <AdaptationSet mimeType="{mimeType}" contentType="audio">
                  <Representation bandwidth="1000000" codecs="{codec}" audioSamplingRate="{sampleRate}"{bitDepthAttribute}>
                    <SegmentTemplate initialization="https://media.example/init.mp4?token={segmentToken}" media="https://media.example/segment-$Number$.m4s?token={segmentToken}" startNumber="1">
                      <SegmentTimeline><S d="1" /></SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        return "MANIFEST:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest));
    }

    // Mirrors the structure of the live  Atmos DASH manifest captured for track 360943742:
    // mimeType="audio/mp4", codecs="ec-3", and a Representation id="EAC3_JOC" -- the only
    // Atmos-indicating attribute on the whole document -- alongside CDN-signed init/media URLs
    // carrying an opaque, non-"joc" token (so this test can't accidentally pass for the wrong
    // reason).
    private static string BuildAtmosDashManifestCandidate()
    {
        const string manifest = """
            <?xml version='1.0' encoding='UTF-8'?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011"><Period id="0"><AdaptationSet id="0" contentType="audio" mimeType="audio/mp4" lang="und" group="main" segmentAlignment="true"><Representation id="EAC3_JOC" codecs="ec-3" bandwidth="769208" audioSamplingRate="48000"><SegmentTemplate timescale="48000" initialization="https://sp-ad-fa.audio.tidal.com/mediatracks/abc123.mp4?token=1786133899~L21lZGlhdHJhY2tz" media="https://sp-ad-fa.audio.tidal.com/mediatracks/abc123/$Number$.mp4?token=1786133899~L21lZGlhdHJhY2tz" startNumber="1"><SegmentTimeline><S d="192000" r="42"/><S d="167424"/></SegmentTimeline></SegmentTemplate></Representation></AdaptationSet></Period></MPD>
            """;
        return "MANIFEST:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest));
    }

    private static bool InvokeIsAtmosManifest(string candidate)
    {
        var parseManifest = typeof(TidalDownloadService).GetMethod(
            "ParseManifest",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var manifest = parseManifest.Invoke(null, [candidate]);

        var isAtmosManifest = typeof(TidalDownloadService).GetMethod(
            "IsAtmosManifest",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (bool)isAtmosManifest.Invoke(null, [manifest])!;
    }

    private static string FindRepoRoot()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (Directory.Exists(Path.Join(directory, "DeezSpoTag.Services"))
                && Directory.Exists(Path.Join(directory, "DeezSpoTag.Tests")))
            {
                return directory;
            }

            directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static async Task InvokeSegmentDownloadAsync(
        SegmentTestServer server,
        string outputPath,
        IReadOnlyList<string> paths,
        Func<double, double, Task>? progress = null)
    {
        var service = new TidalDownloadService(
            NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new EmptyTidalPublicProviderRegistry()),
            new UnauthenticatedTidalAccessTokenProvider(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        var method = typeof(TidalDownloadService).GetMethod(
            "DownloadSegmentsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var urls = paths.Select(server.Url).ToArray();
        var task = Assert.IsAssignableFrom<Task>(method.Invoke(
            service,
            [urls, outputPath, progress, CancellationToken.None]));
        await task;
    }

    private static async Task GenerateTestFlacAsync(string outputPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("lavfi");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("sine=frequency=440:duration=1");
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add("flac");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add(outputPath);

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var error = await errorTask;
        Assert.True(process.ExitCode == 0, error);
        Assert.True(new FileInfo(outputPath).Length > 0);
    }

    private sealed class SegmentTestServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Dictionary<string, int> _requestCounts = new(StringComparer.Ordinal);
        private readonly IReadOnlyDictionary<string, byte[]>? _payloads;
        private readonly bool _simulateFailures;
        private Task? _acceptLoop;
        public bool RejectMedia2 { get; set; }
        public Task? BeforeMedia2Response { get; set; }

        public SegmentTestServer(
            IReadOnlyDictionary<string, byte[]>? payloads = null,
            bool simulateFailures = true)
        {
            _payloads = payloads;
            _simulateFailures = simulateFailures;
        }

        public void Start()
        {
            _listener.Start();
            _acceptLoop = AcceptLoopAsync(_shutdown.Token);
        }

        public string Url(string path)
            => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}";

        public int RequestCount(string path)
        {
            lock (_requestCounts)
            {
                return _requestCounts.GetValueOrDefault(path);
            }
        }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                _ = HandleAsync(client, cancellationToken);
            }
        }

        private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(
                    stream,
                    Encoding.ASCII,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024,
                    leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(cancellationToken);
                string? line;
                do
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                while (!string.IsNullOrEmpty(line));

                var path = requestLine?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .ElementAtOrDefault(1)?
                    .TrimStart('/') ?? string.Empty;
                int count;
                lock (_requestCounts)
                {
                    count = _requestCounts.GetValueOrDefault(path) + 1;
                    _requestCounts[path] = count;
                }

                if (RejectMedia2 && path == "media-2")
                {
                    if (BeforeMedia2Response != null) await BeforeMedia2Response.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    await WriteResponseAsync(stream, "403 Forbidden", [], string.Empty, cancellationToken);
                    return;
                }

                if (_simulateFailures && path == "media-1" && count == 1)
                {
                    await WriteResponseAsync(stream, "503 Service Unavailable", [], "Retry-After: 0\r\n", cancellationToken);
                    return;
                }

                if (_simulateFailures && path == "media-2" && count == 1)
                {
                    await WriteResponseAsync(stream, "200 OK", [], string.Empty, cancellationToken);
                    return;
                }

                var payload = _payloads?.GetValueOrDefault(path)
                    ?? Encoding.UTF8.GetBytes(path switch
                    {
                        "init" => "INIT-",
                        "media-1" => "ONE-",
                        "media-2" => "TWO",
                        _ => "UNKNOWN"
                    });
                await WriteResponseAsync(stream, "200 OK", payload, string.Empty, cancellationToken);
            }
        }

        private static async Task WriteResponseAsync(
            Stream stream,
            string status,
            byte[] payload,
            string extraHeaders,
            CancellationToken cancellationToken)
        {
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n{extraHeaders}\r\n");
            await stream.WriteAsync(headers, cancellationToken);
            if (payload.Length > 0)
            {
                await stream.WriteAsync(payload, cancellationToken);
            }

            await stream.FlushAsync(cancellationToken);
        }

        public void Dispose()
        {
            _shutdown.Cancel();
            _listener.Stop();
            _shutdown.Dispose();
        }
    }

    private sealed class EmptyTidalPublicProviderRegistry : ITidalPublicProviderRegistry
    {
        public IReadOnlyList<TidalPublicProvider> Providers { get; init; } = [];
        public List<(string ProviderId, string Category)> RecordedFailures { get; } = [];
        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult(Providers);

        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);

        public Task<TidalPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<TidalPublicProvider?>(null);

        public Task RecordSuccessAsync(string endpoint, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, CancellationToken cancellationToken)
        {
            RecordedFailures.Add((endpoint, category));
            return Task.CompletedTask;
        }

        public Task RecordFailureAsync(
            string endpoint,
            string category,
            long responseTimeMs,
            DateTimeOffset? cooldownUntil,
            CancellationToken cancellationToken)
        {
            RecordedFailures.Add((endpoint, category));
            return Task.CompletedTask;
        }
    }

    private sealed class UnauthenticatedTidalAccessTokenProvider : ITidalAccessTokenProvider
    {
        public string CountryCode { get; set; } = "US";
        public int AuthenticationRequests { get; private set; }
        public string SessionToken { get; set; } = string.Empty;
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
        {
            AuthenticationRequests++;
            return Task.FromResult(SessionToken);
        }

        public Task<string> GetCountryCodeAsync(CancellationToken cancellationToken)
            => Task.FromResult(CountryCode);

        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken cancellationToken)
            => Task.FromResult(!string.IsNullOrEmpty(SessionToken));

        public Task<bool> ValidateCredentialsAsync(CancellationToken cancellationToken)
            => Task.FromResult(false);

        public void Invalidate()
        {
        }
    }
}
