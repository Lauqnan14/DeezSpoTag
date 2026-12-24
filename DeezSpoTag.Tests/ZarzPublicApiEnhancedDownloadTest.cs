using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TagLib;
using Xunit;
using IOFile = System.IO.File;

namespace DeezSpoTag.Tests;

/// <summary>
/// Task 7 evidence for Amazon and Qobuz: a verified waiting row is released, acquired through the
/// real engine processor with synthetic provider bytes, finalized, enhanced by the real AutoTag
/// pipeline, read back from the physical file, and shown to survive a repository restart without
/// reacquiring. Tidal's equivalent chain is covered by
/// TidalStereoQualitySeparationTest.CombinedPath_VerificationReleaseAcquiresFinalizesAndCompletesEnrichment.
/// No live provider, NAS or account is involved.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class PublicApiEnhancedDownloadTest
{
    [Theory]
    [InlineData("amazon")]
    [InlineData("qobuz")]
    public async Task VerificationThroughRealAcquisitionAndEnhancement_IsStableAfterRestart(string provider)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "zarz-enhanced-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        using var enrichment = new CombinedEnrichmentHandler();
        using var enrichmentClient = new HttpClient(enrichment);
        var matcher = new ItunesMatcher(new ItunesClient(enrichmentClient, NullLogger<ItunesClient>.Instance));
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            root, Path.Join(root, "library"), itunesMatcher: matcher);
        try
        {
            var queueConfig = harness.Configuration;
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = root;
            current.EmbedMaxQualityCover = false;
            var tags = current.Tags ?? new TagSettings();
            tags.Cover = tags.Lyrics = tags.SyncedLyrics = false;
            current.Tags = tags;
            current.SaveArtwork = current.SaveAnimatedArtwork = current.SaveArtworkArtist = false;
            current.SaveLyrics = false;
            current.SyncedLyrics = false;
            current.LrcType = string.Empty;
            settings.SaveSettings(current);

            var fixture = Path.Join(root, "fixture.flac");
            await GenerateFlacAsync(fixture);
            var mediaBytes = await IOFile.ReadAllBytesAsync(fixture);
            var pausedBefore = await SeedRowAsync(queue, provider, "paused-" + provider, "paused", "{}");
            var canceledBefore = await SeedRowAsync(queue, provider, "canceled-" + provider, "canceled", "{}");
            var id = "verified-" + provider;
            List<string>? tidalRequests = null;
            var tidalTrackId = Random.Shared.Next(100000, 999999).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var payload = BuildPayload(provider, id, tidalTrackId);
            if (payload is TidalQueueItem tidalPayload)
            {
                tidalPayload.TidalId = tidalTrackId;
            }
            var json = JsonSerializer.Serialize(payload);
            var waiting = await SeedRowAsync(queue, provider, id, "failed", json);
            await using (var db = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = "UPDATE download_task SET retry_attempt_count = 3, retry_next_at = $due WHERE queue_uuid = $uuid";
                command.Parameters.AddWithValue("$due", DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
                command.Parameters.AddWithValue("$uuid", id);
                await command.ExecuteNonQueryAsync();
            }

            var verificationStore = new PublicApiSessionVerificationStore(settings);
            var verification = new VerificationRetryService(queue, verificationStore,
                settings, new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
            Assert.Equal(1, await verification.OnSessionVerifiedAsync(provider, async (uuid, epoch, providers, token) =>
            {
                var observed = await queue.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await queue.TryRequeueVerifiedRetryAsync(observed, json, provider, 3, epoch, token);
            }));
            Assert.Equal("queued", (await queue.GetByUuidAsync(id))!.Status);

            var services = CreateServices(queue, settings, root);
            var amazonLog = new CapturingLogger<AmazonEngineProcessor>();
            var qobuzLog = new CapturingLogger<QobuzEngineProcessor>();
            var tidalLog = new CapturingLogger<TidalEngineProcessor>();
            var counts = new AcquisitionCounts();
            var amazon = provider == "amazon" ? await CreateAmazonServiceAsync(root, mediaBytes, counts) : null;
            var qobuz = provider == "qobuz" ? await CreateQobuzServiceAsync(root, mediaBytes, counts) : null;
            IQueueEngineProcessor processor = provider switch
            {
                "amazon" => new AmazonEngineProcessor(new EngineProcessorCommonDependencies(services),
                    amazon!, amazonLog),
                "qobuz" => new QobuzEngineProcessor(services, qobuz!, qobuzLog),
                _ => new TidalEngineProcessor(new EngineProcessorCommonDependencies(services),
                    await CreateTidalServiceAsync(root, mediaBytes, tidalTrackId, tidalRequests), tidalLog)
            };
            var processorServices = new ServiceCollection().AddSingleton(processor).BuildServiceProvider();
            var listener = new DeezSpoTagListener();
            var retry = services.GetRequiredService<DownloadRetryScheduler>();
            var registry = services.GetRequiredService<DownloadCancellationRegistry>();
            var appLog = new CapturingLogger<DeezSpoTagApp>();
            var app = new DeezSpoTagApp(appLog,
                new DeezSpoTagApp.Dependencies(settings, listener, retry, queue, registry, new OpenExecutionGate()),
                processorServices);
            var item = (await queue.GetByUuidAsync(id))!;
            try
            {
                await app.ProcessQueueItemAsync(item, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Assert.Fail("ProcessQueueItemAsync threw: " + ex);
            }

            var completed = (await queue.GetByUuidAsync(id))!;
            Assert.True(completed.Status == "completed",
                $"status={completed.Status}, error={completed.Error}, tidalRequests={string.Join(",", tidalRequests ?? [])}, logs={amazonLog.Messages}{qobuzLog.Messages}{tidalLog.Messages}");
            var acquired = ReadFilePath(completed.PayloadJson);
            Assert.True(IOFile.Exists(acquired));
            Assert.Equal(mediaBytes.Length, new FileInfo(acquired).Length);
            using (var before = TagLib.File.Create(acquired))
            {
                Assert.DoesNotContain("Jazz", before.Tag.Genres);
            }

            // Configured enhancement: real orchestration against the real AutoTag harness.
            var profileService = harness.Provider.GetRequiredService<TaggingProfileService>();
            var profiles = await profileService.LoadAsync();
            var profile = profiles.First(item => item.Id == "lifecycle-profile");
            profile.TagConfig.Genre = TagSource.AutoTagPlatform;
            profile.AutoTag.Data["platforms"] = JsonSerializer.SerializeToElement(new[] { "itunes" });
            profile.AutoTag.Data["gapFillTags"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
            profile.AutoTag.Data["overwrite"] = JsonSerializer.SerializeToElement(true);
            profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(false);
            await profileService.SaveAsync(profiles);
            var orchestration = BuildOrchestration(queueConfig, queue, settings, harness, root);
            var pipeline = typeof(DownloadOrchestrationService).GetMethod("RunPipelineAsync",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.NotNull(pipeline);
            var run = (Task<bool>)pipeline!.Invoke(orchestration, new object?[] { CancellationToken.None })!;
            Assert.True(await run);
            Assert.True(enrichment.Requests > 0);

            // Completion released the execution gate and woke the download
            // processor without any further user action.
            Assert.True((await orchestration.EvaluateDownloadGateAsync(CancellationToken.None)).Allowed);
            Assert.Equal(1, ReadPendingWakeCount(orchestration));

            var finalPath = Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories)
                .First(path => !Path.GetFileName(path).Equals("fixture.flac", StringComparison.Ordinal));
            using (var after = TagLib.File.Create(finalPath))
            {
                Assert.Contains("Jazz", after.Tag.Genres);
                Assert.Equal("EnhancedAcquired", after.Tag.Title);
            }
            Assert.Equal("completed", (await queue.GetByUuidAsync(id))!.EnrichmentStatus);

            // Capture the wire/enrichment evidence BEFORE reopening persistence, then prove a
            // fresh object graph does not replay acquisition or enhancement for the completed row.
            var beforeRestart = new RestartEvidence(counts, enrichment.Requests,
                Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories).Length);
            var reopened = new DownloadQueueRepository(queueConfig, NullLogger<DownloadQueueRepository>.Instance);
            var reopenedVerification = new VerificationRetryService(reopened, verificationStore, settings,
                new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
            Assert.Equal(0, await reopenedVerification.RecoverPendingAsync(async (uuid, epoch, providers, token) =>
            {
                var observed = await reopened.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await reopened.TryRequeueVerifiedRetryAsync(observed, null, null, 3, epoch, token);
            }));
            var reopenedFirst = (await reopened.GetByUuidAsync(id))!;
            Assert.Equal("completed", reopenedFirst.Status);
            Assert.Equal("completed", reopenedFirst.EnrichmentStatus);

            // Recreate the session, signed client/service, processor, app and orchestration
            // objects over the reopened repository; this is the restart boundary under test.
            var restartAmazon = provider == "amazon" ? await CreateAmazonServiceAsync(root, mediaBytes, counts) : null;
            var restartQobuz = provider == "qobuz" ? await CreateQobuzServiceAsync(root, mediaBytes, counts) : null;
            var restartServices = CreateServices(reopened, settings, root);
            var restartAmazonLog = new CapturingLogger<AmazonEngineProcessor>();
            var restartQobuzLog = new CapturingLogger<QobuzEngineProcessor>();
            IQueueEngineProcessor restartProcessor = provider switch
            {
                "amazon" => new AmazonEngineProcessor(new EngineProcessorCommonDependencies(restartServices),
                    restartAmazon!, restartAmazonLog),
                _ => new QobuzEngineProcessor(restartServices, restartQobuz!, restartQobuzLog)
            };
            var restartAppLog = new CapturingLogger<DeezSpoTagApp>();
            var restartApp = new DeezSpoTagApp(restartAppLog,
                new DeezSpoTagApp.Dependencies(settings, new DeezSpoTagListener(),
                    restartServices.GetRequiredService<DownloadRetryScheduler>(), reopened,
                    restartServices.GetRequiredService<DownloadCancellationRegistry>(), new OpenExecutionGate()),
                new ServiceCollection().AddSingleton(restartProcessor).BuildServiceProvider());
            var restartOrchestration = BuildOrchestration(queueConfig, reopened, settings, harness, root);
            var idlePipeline = (Task<bool>)typeof(DownloadOrchestrationService)
                .GetMethod("RunPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
                .Invoke(restartOrchestration, new object?[] { CancellationToken.None })!;
            Assert.True(await idlePipeline);

            Assert.Equal(beforeRestart.Tickets, counts.Tickets);
            Assert.Equal(beforeRestart.Descriptors, counts.Descriptors);
            Assert.Equal(beforeRestart.Media, counts.Media);
            Assert.Equal(beforeRestart.EnrichmentRequests, enrichment.Requests);
            Assert.Equal(beforeRestart.Outputs,
                Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories).Length);
            Assert.Equal("completed", (await reopened.GetByUuidAsync(id))!.EnrichmentStatus);
            Assert.Equal("paused", (await reopened.GetByUuidAsync("paused-" + provider))!.Status);
            Assert.Equal("canceled", (await reopened.GetByUuidAsync("canceled-" + provider))!.Status);

            // A genuinely new verified row must take the normal processor path after restart:
            // exactly one ticket, one descriptor, one media transfer, one output and enhancement.
            var secondId = id + "-after-restart";
            var secondPayload = BuildPayload(provider, secondId, tidalTrackId);
            var uniqueResource = Random.Shared.Next(10000000, 99999999).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (secondPayload is AmazonQueueItem secondAmazon) secondAmazon.AmazonId = "B0" + uniqueResource;
            if (secondPayload is QobuzQueueItem secondQobuz) secondQobuz.QobuzId = uniqueResource;
            var secondBase = (EngineQueueItemBase)secondPayload;
            secondBase.FallbackHistory = [new("step-0", "failed", "provider_verification_required",
                "verification required", Generation: 1)];
            secondBase.RetryGeneration = 1;
            secondBase.DestinationFolderId = 2;
            secondBase.Title = "EnhancedAcquiredAfterRestart";
            var secondJson = JsonSerializer.Serialize(secondPayload);
            await SeedRowAsync(reopened, provider, secondId, "failed", secondJson);
            await using (var secondDb = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}"))
            {
                await secondDb.OpenAsync();
                await using var clearVerification = secondDb.CreateCommand();
                clearVerification.CommandText =
                    "UPDATE download_task SET last_public_api_retry_verification_at_utc = NULL WHERE queue_uuid = $uuid";
                clearVerification.Parameters.AddWithValue("$uuid", secondId);
                await clearVerification.ExecuteNonQueryAsync();
            }
            verificationStore.RecordVerified(provider, DateTimeOffset.UtcNow);
            Assert.Equal(1, await reopenedVerification.OnSessionVerifiedAsync(provider, async (uuid, epoch, providers, token) =>
            {
                var observed = await reopened.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await reopened.TryRequeueVerifiedRetryAsync(observed, secondJson, provider, 3, epoch, token);
            }));
            var secondItem = await reopened.GetByUuidAsync(secondId);
            Assert.NotNull(secondItem);
            await restartApp.ProcessQueueItemAsync(secondItem, CancellationToken.None);
            var secondProcessed = (await reopened.GetByUuidAsync(secondId))!;
            Assert.True(secondProcessed.Status == "completed",
                $"status={secondProcessed.Status}, error={secondProcessed.Error}, processorLog={restartAmazonLog.Messages}{restartQobuzLog.Messages}, appLog={restartAppLog.Messages}");
            // Amazon resolves and downloads in one ticketed send; Qobuz intentionally performs a
            // separate quality-resolution ticketed send before its download send.
            var expectedTicketDelta = provider == "amazon" ? 1 : 2;
            Assert.Equal(beforeRestart.Tickets + expectedTicketDelta, counts.Tickets);
            Assert.Equal(beforeRestart.Descriptors + expectedTicketDelta, counts.Descriptors);
            Assert.Equal(beforeRestart.Media + 1, counts.Media);
            Assert.Equal(beforeRestart.Outputs + 1,
                Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories).Length);
            Assert.True(secondProcessed.EnrichmentStatus == "pending",
                $"enrichmentStatus={secondProcessed.EnrichmentStatus}, processorLog={restartAmazonLog.Messages}{restartQobuzLog.Messages}");

            enrichment.TrackTitle = "EnhancedAcquiredAfterRestart";
            var secondPipeline = (Task<bool>)typeof(DownloadOrchestrationService)
                .GetMethod("RunPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
                .Invoke(restartOrchestration, new object?[] { CancellationToken.None })!;
            Assert.True(await secondPipeline);
            Assert.Equal("completed", (await reopened.GetByUuidAsync(secondId))!.EnrichmentStatus);
            Assert.True(enrichment.Requests > beforeRestart.EnrichmentRequests);
            Assert.Equal("completed", (await reopened.GetByUuidAsync(id))!.EnrichmentStatus);
            Assert.Equal(beforeRestart.Tickets + expectedTicketDelta, counts.Tickets);
            Assert.Equal(beforeRestart.Descriptors + expectedTicketDelta, counts.Descriptors);
            Assert.Equal(beforeRestart.Media + 1, counts.Media);
            var taggedFiles = Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories)
                .Where(path => !Path.GetFileName(path).Equals("fixture.flac", StringComparison.Ordinal))
                .Select(path => (Path: path, Tag: TagLib.File.Create(path)))
                .ToArray();
            var secondTagged = taggedFiles.FirstOrDefault(item => item.Tag.Tag.Title == "EnhancedAcquiredAfterRestart");
            Assert.True(secondTagged.Tag is not null,
                $"titles={string.Join(",", taggedFiles.Select(item => item.Tag.Tag.Title))}");
            Assert.Contains("Jazz", secondTagged.Tag!.Tag.Genres);
        }
        finally
        {
            await using (var db = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}"))
            {
                await db.OpenAsync();
                await using var clear = db.CreateCommand();
                clear.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await clear.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// Reproduces the stranded-gate failure: a real SQLite write lock on the library
    /// database across the post-download pipeline must surface as a handled,
    /// retryable failure — gate released, phase reporting the actual stage (never
    /// stuck at Enriching), pending work preserved — and a retry after the lock
    /// clears must complete enrichment/finalization exactly once.
    /// </summary>
    [Fact]
    public async Task PipelineLibraryContentionFailureReleasesGateReportsActualPhaseAndRetryCompletes()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "zarz-repro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        using var enrichment = new CombinedEnrichmentHandler();
        using var enrichmentClient = new HttpClient(enrichment);
        var matcher = new ItunesMatcher(new ItunesClient(enrichmentClient, NullLogger<ItunesClient>.Instance));
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            root, Path.Join(root, "library"), itunesMatcher: matcher);
        SqliteConnection? writeLock = null;
        try
        {
            var queueConfig = harness.Configuration;
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = root;
            current.EmbedMaxQualityCover = false;
            var tags = current.Tags ?? new TagSettings();
            tags.Cover = tags.Lyrics = tags.SyncedLyrics = false;
            current.Tags = tags;
            current.SaveArtwork = current.SaveAnimatedArtwork = current.SaveArtworkArtist = false;
            current.SaveLyrics = false;
            current.SyncedLyrics = false;
            current.LrcType = string.Empty;
            settings.SaveSettings(current);

            var fixture = Path.Join(root, "fixture.flac");
            await GenerateFlacAsync(fixture);
            var mediaBytes = await IOFile.ReadAllBytesAsync(fixture);
            const string provider = "amazon";
            var id = "repro-" + provider;
            var payload = BuildPayload(provider, id, "0");
            var json = JsonSerializer.Serialize(payload);
            await SeedRowAsync(queue, provider, id, "queued", json);

            var services = CreateServices(queue, settings, root);
            var counts = new AcquisitionCounts();
            var amazon = await CreateAmazonServiceAsync(root, mediaBytes, counts);
            IQueueEngineProcessor processor = new AmazonEngineProcessor(
                new EngineProcessorCommonDependencies(services), amazon,
                new CapturingLogger<AmazonEngineProcessor>());
            var processorServices = new ServiceCollection().AddSingleton(processor).BuildServiceProvider();
            var app = new DeezSpoTagApp(new CapturingLogger<DeezSpoTagApp>(),
                new DeezSpoTagApp.Dependencies(settings, new DeezSpoTagListener(),
                    services.GetRequiredService<DownloadRetryScheduler>(), queue,
                    services.GetRequiredService<DownloadCancellationRegistry>(), new OpenExecutionGate()),
                processorServices);
            var item = (await queue.GetByUuidAsync(id))!;
            await app.ProcessQueueItemAsync(item, CancellationToken.None);
            var acquired = (await queue.GetByUuidAsync(id))!;
            Assert.Equal("completed", acquired.Status);

            var profileService = harness.Provider.GetRequiredService<TaggingProfileService>();
            var profiles = await profileService.LoadAsync();
            var profile = profiles.First(item2 => item2.Id == "lifecycle-profile");
            profile.TagConfig.Genre = TagSource.AutoTagPlatform;
            profile.AutoTag.Data["platforms"] = JsonSerializer.SerializeToElement(new[] { "itunes" });
            profile.AutoTag.Data["gapFillTags"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
            profile.AutoTag.Data["overwrite"] = JsonSerializer.SerializeToElement(true);
            profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(false);
            await profileService.SaveAsync(profiles);
            var orchestration = BuildOrchestration(queueConfig, queue, settings, harness, root);

            void SetField(string name, object? value)
                => typeof(DownloadOrchestrationService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(orchestration, value);

            writeLock = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}");
            await writeLock.OpenAsync();
            await using (var begin = writeLock.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                await begin.ExecuteNonQueryAsync();
            }
            await using (var write = writeLock.CreateCommand())
            {
                write.CommandText = "UPDATE folder SET display_name = display_name WHERE id = 1;";
                await write.ExecuteNonQueryAsync();
            }

            SetField("_pipelineRequested", true);
            SetField("_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));
            var pipelineMethod = typeof(DownloadOrchestrationService).GetMethod(
                "TryRunEnrichmentPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pipelineTask = (Task<bool>)pipelineMethod.Invoke(orchestration,
                [DateTimeOffset.UtcNow, false, true, CancellationToken.None])!;
            await Task.Delay(5000);
            // While the pipeline runs, downloads stay blocked and the stage is honest.
            var midGate = await orchestration.EvaluateDownloadGateAsync(CancellationToken.None);
            Assert.False(midGate.Allowed);
            Assert.Equal("post_download_finalization", midGate.ReasonCode);
            Assert.Equal(DownloadOrchestrationService.OrchestrationPhase.Enriching, orchestration.GetStatusSnapshot().Phase);

            // The contention failure is handled inside the pipeline seam, not thrown
            // out of the tick: it returns having released the gate and the lock.
            var finished = await Task.WhenAny(pipelineTask, Task.Delay(TimeSpan.FromSeconds(90)));
            Assert.Same(pipelineTask, finished);
            Assert.True(await pipelineTask);

            var afterGate = await orchestration.EvaluateDownloadGateAsync(CancellationToken.None);
            Assert.True(afterGate.Allowed, $"gate should reopen after the failed pipeline, got {afterGate.ReasonCode}");
            // Actual stage, never a stale Enriching after tagging/finalization ended.
            Assert.NotEqual(DownloadOrchestrationService.OrchestrationPhase.Enriching, orchestration.GetStatusSnapshot().Phase);
            // The download processor was woken by pipeline completion (finally pulse).
            Assert.Equal(1, ReadPendingWakeCount(orchestration));
            // Pending work is preserved, not falsely completed: the failure happened
            // before enrichment could finish, so nothing is marked complete.
            var rowAfterLock = await queue.GetByUuidAsync(id);
            Assert.NotNull(rowAfterLock);
            Assert.NotEqual("completed", rowAfterLock!.EnrichmentStatus);
            Assert.True(rowAfterLock.FinalizationStatus is not ("moved" or "not_required"),
                $"finalization must not be falsely complete after contention, got {rowAfterLock.FinalizationStatus}");

            await using (var commit = writeLock.CreateCommand())
            {
                commit.CommandText = "COMMIT;";
                await commit.ExecuteNonQueryAsync();
            }
            await writeLock.DisposeAsync();
            writeLock = null;

            // Retry after the lock clears: enrichment + finalization complete exactly
            // once, with the physical file moved and tagged, and no duplicate outputs.
            SetField("_pipelineRequested", true);
            SetField("_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));
            var secondTask = (Task<bool>)pipelineMethod.Invoke(orchestration,
                [DateTimeOffset.UtcNow, false, true, CancellationToken.None])!;
            var secondFinished = await Task.WhenAny(secondTask, Task.Delay(TimeSpan.FromSeconds(90)));
            Assert.Same(secondTask, secondFinished);
            Assert.True(await secondTask);
            Assert.True((await orchestration.EvaluateDownloadGateAsync(CancellationToken.None)).Allowed);
            Assert.Equal(DownloadOrchestrationService.OrchestrationPhase.Idle, orchestration.GetStatusSnapshot().Phase);
            var rowFinal = await queue.GetByUuidAsync(id);
            Assert.Equal("completed", rowFinal!.EnrichmentStatus);
            Assert.Equal("verified", rowFinal.FinalizationStatus);
            var outputs = Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories)
                .Where(path => !Path.GetFileName(path).Equals("fixture.flac", StringComparison.Ordinal))
                .ToArray();
            var output = Assert.Single(outputs);
            using (var tagged = TagLib.File.Create(output))
            {
                Assert.Contains("Jazz", tagged.Tag.Genres);
                Assert.Equal("EnhancedAcquired", tagged.Tag.Title);
            }
        }
        finally
        {
            if (writeLock is not null)
            {
                try
                {
                    await using var rollback = writeLock.CreateCommand();
                    rollback.CommandText = "ROLLBACK;";
                    await rollback.ExecuteNonQueryAsync();
                }
                catch { }
                await writeLock.DisposeAsync();
            }
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static int ReadPendingWakeCount(DownloadOrchestrationService orchestration)
    {
        var wakeSignal = typeof(DownloadOrchestrationService).GetField("_queueWakeSignal",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(orchestration)!;
        var pending = wakeSignal.GetType().GetField("_pendingWake",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wakeSignal)!;
        return (int)pending.GetType().GetProperty("CurrentCount")!.GetValue(pending)!;
    }

    private static void SetOrchestrationField(DownloadOrchestrationService orchestration, string name, object? value)
        => typeof(DownloadOrchestrationService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(orchestration, value);

    private static Task<bool> InvokeTryRunEnrichmentPipelineAsync(
        DownloadOrchestrationService orchestration, CancellationToken cancellationToken)
    {
        SetOrchestrationField(orchestration, "_pipelineRequested", true);
        SetOrchestrationField(orchestration, "_queueIdleSince", DateTimeOffset.UtcNow.AddMinutes(-1));
        var method = typeof(DownloadOrchestrationService).GetMethod(
            "TryRunEnrichmentPipelineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task<bool>)method.Invoke(orchestration,
            [DateTimeOffset.UtcNow, false, true, cancellationToken])!;
    }

    private static async Task<SqliteConnection> BeginLibraryWriteLockAsync(string root)
    {
        var connection = new SqliteConnection($"Data Source={Path.Join(root, "library.db")}");
        await connection.OpenAsync();
        await using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }
        await using (var write = connection.CreateCommand())
        {
            write.CommandText = "UPDATE folder SET display_name = display_name WHERE id = 1;";
            await write.ExecuteNonQueryAsync();
        }
        return connection;
    }

    private static async Task ReleaseLibraryWriteLockAsync(SqliteConnection connection)
    {
        try
        {
            await using var commit = connection.CreateCommand();
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// Arranges one acquired, enrichment-pending download over the real queue,
    /// move, ingestion and AutoTag pipeline wiring used by the connected tests.
    /// </summary>
    private static async Task<(DownloadQueueRepository Queue, DownloadOrchestrationService Orchestration, string Id)>
        ArrangeAcquiredAmazonPipelineAsync(
            AutoTagConsistencyLifecycleTest.Harness harness, string root, byte[] mediaBytes)
    {
        var queueConfig = harness.Configuration;
        var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
        var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
        var current = settings.LoadSettings();
        current.DownloadLocation = root;
        current.EmbedMaxQualityCover = false;
        var tags = current.Tags ?? new TagSettings();
        tags.Cover = tags.Lyrics = tags.SyncedLyrics = false;
        current.Tags = tags;
        current.SaveArtwork = current.SaveAnimatedArtwork = current.SaveArtworkArtist = false;
        current.SaveLyrics = false;
        current.SyncedLyrics = false;
        current.LrcType = string.Empty;
        settings.SaveSettings(current);

        const string provider = "amazon";
        var id = "arranged-" + provider;
        var json = JsonSerializer.Serialize(BuildPayload(provider, id, "0"));
        await SeedRowAsync(queue, provider, id, "queued", json);

        var services = CreateServices(queue, settings, root);
        var counts = new AcquisitionCounts();
        var amazon = await CreateAmazonServiceAsync(root, mediaBytes, counts);
        IQueueEngineProcessor processor = new AmazonEngineProcessor(
            new EngineProcessorCommonDependencies(services), amazon,
            new CapturingLogger<AmazonEngineProcessor>());
        var processorServices = new ServiceCollection().AddSingleton(processor).BuildServiceProvider();
        var app = new DeezSpoTagApp(new CapturingLogger<DeezSpoTagApp>(),
            new DeezSpoTagApp.Dependencies(settings, new DeezSpoTagListener(),
                services.GetRequiredService<DownloadRetryScheduler>(), queue,
                services.GetRequiredService<DownloadCancellationRegistry>(), new OpenExecutionGate()),
            processorServices);
        var item = (await queue.GetByUuidAsync(id))!;
        await app.ProcessQueueItemAsync(item, CancellationToken.None);
        Assert.Equal("completed", (await queue.GetByUuidAsync(id))!.Status);

        var profileService = harness.Provider.GetRequiredService<TaggingProfileService>();
        var profiles = await profileService.LoadAsync();
        var profile = profiles.First(item2 => item2.Id == "lifecycle-profile");
        profile.TagConfig.Genre = TagSource.AutoTagPlatform;
        profile.AutoTag.Data["platforms"] = JsonSerializer.SerializeToElement(new[] { "itunes" });
        profile.AutoTag.Data["gapFillTags"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
        profile.AutoTag.Data["overwrite"] = JsonSerializer.SerializeToElement(true);
        profile.AutoTag.Data["forceShazamMatch"] = JsonSerializer.SerializeToElement(false);
        await profileService.SaveAsync(profiles);

        return (queue, BuildOrchestration(queueConfig, queue, settings, harness, root), id);
    }

    [Fact]
    public async Task PipelineCancellationPreservesPendingWorkAndReleasesGate()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "zarz-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        using var enrichment = new CombinedEnrichmentHandler();
        using var enrichmentClient = new HttpClient(enrichment);
        var matcher = new ItunesMatcher(new ItunesClient(enrichmentClient, NullLogger<ItunesClient>.Instance));
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            root, Path.Join(root, "library"), itunesMatcher: matcher);
        SqliteConnection? writeLock = null;
        try
        {
            var fixture = Path.Join(root, "fixture.flac");
            await GenerateFlacAsync(fixture);
            var mediaBytes = await IOFile.ReadAllBytesAsync(fixture);
            var (queue, orchestration, id) = await ArrangeAcquiredAmazonPipelineAsync(harness, root, mediaBytes);

            writeLock = await BeginLibraryWriteLockAsync(root);
            using var cancellation = new CancellationTokenSource();
            var pipelineTask = InvokeTryRunEnrichmentPipelineAsync(orchestration, cancellation.Token);
            await Task.Delay(3000);
            Assert.False((await orchestration.EvaluateDownloadGateAsync(CancellationToken.None)).Allowed);
            cancellation.Cancel();

            var finished = await Task.WhenAny(pipelineTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same(pipelineTask, finished);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipelineTask);

            // Gate released, phase honest, durable pending work preserved untouched.
            Assert.True((await orchestration.EvaluateDownloadGateAsync(CancellationToken.None)).Allowed);
            Assert.NotEqual(DownloadOrchestrationService.OrchestrationPhase.Enriching, orchestration.GetStatusSnapshot().Phase);
            Assert.True(ReadPendingWakeCount(orchestration) >= 1);
            await ReleaseLibraryWriteLockAsync(writeLock);
            writeLock = null;
            var afterCancel = await queue.GetByUuidAsync(id);
            Assert.Equal("pending", afterCancel!.EnrichmentStatus);
            Assert.True(afterCancel.FinalizationStatus is "pending" or "running",
                $"finalization must stay pending-work after cancellation, got {afterCancel.FinalizationStatus}");

            // Retry completes exactly once with no duplicate outputs.
            Assert.True(await InvokeTryRunEnrichmentPipelineAsync(orchestration, CancellationToken.None));
            Assert.Equal("completed", (await queue.GetByUuidAsync(id))!.EnrichmentStatus);
            var outputs = Directory.GetFiles(root, "*.flac", SearchOption.AllDirectories)
                .Where(path => !Path.GetFileName(path).Equals("fixture.flac", StringComparison.Ordinal))
                .ToArray();
            Assert.Single(outputs);
        }
        finally
        {
            if (writeLock is not null)
            {
                try { await ReleaseLibraryWriteLockAsync(writeLock); } catch { await writeLock.DisposeAsync(); }
            }
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task VerificationRecoveryReleasesVerifiedProvidersWhileAnotherProviderStaysUnverified()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "zarz-eligibility-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
            root, Path.Join(root, "library"));
        try
        {
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            foreach (var provider in new[] { "amazon", "tidal", "qobuz" })
            {
                var providerJson = JsonSerializer.Serialize(BuildPayload(provider, "eligibility-" + provider, "12345"));
                await SeedRowAsync(queue, provider, "eligibility-" + provider, "failed", providerJson);
            }

            var store = new PublicApiSessionVerificationStore(settings);
            store.RecordVerified("amazon", DateTimeOffset.UtcNow);
            store.RecordVerified("tidal", DateTimeOffset.UtcNow);
            // Qobuz deliberately remains unverified: it must not disable the
            // otherwise eligible Amazon/Tidal releases, nor be released itself.
            var service = new VerificationRetryService(queue, store, settings,
                new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
            var outcome = await service.RecoverPendingDetailedAsync(async (uuid, epoch, providers, token) =>
            {
                var observed = await queue.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await queue.TryRequeueVerifiedRetryAsync(observed, null, null, 3, epoch, token);
            });

            Assert.Equal(2, outcome.Released);
            Assert.False(outcome.Failed);
            Assert.Equal("queued", (await queue.GetByUuidAsync("eligibility-amazon"))!.Status);
            Assert.Equal("queued", (await queue.GetByUuidAsync("eligibility-tidal"))!.Status);
            Assert.Equal("failed", (await queue.GetByUuidAsync("eligibility-qobuz"))!.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed record RestartEvidence(int Tickets, int Descriptors, int Media, int EnrichmentRequests, int Outputs)
    {
        public RestartEvidence(AcquisitionCounts counts, int enrichmentRequests, int outputs)
            : this(counts.Tickets, counts.Descriptors, counts.Media, enrichmentRequests, outputs) { }
    }

    private static DownloadOrchestrationService BuildOrchestration(
        IConfiguration configuration, DownloadQueueRepository queue, DeezSpoTagSettingsService settings,
        AutoTagConsistencyLifecycleTest.Harness harness, string root)
    {
        var orchestration = CreateOrchestration(configuration, queue, settings, root);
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
        typeof(DownloadOrchestrationService).GetField("_autoTagService", BindingFlags.Instance | BindingFlags.NonPublic)!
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
        return orchestration;
    }

    private static object BuildPayload(string provider, string id, string tidalTrackId) => provider switch
    {
        "amazon" => new AmazonQueueItem
        {
            Id = id, AmazonId = "B0TEST0001", Quality = "HD_FLAC", Title = "EnhancedAcquired",
            Artist = "Fixture", Album = "Fixture", Isrc = "USAAA1234567", DestinationFolderId = 1, ContentType = "stereo",
            FallbackPlan = [new("step-0", "amazon", "HD_FLAC", [], "asin")],
            FallbackHistory = [new("step-0", "failed", "provider_verification_required", "verification required", Generation: 1)],
            RetryGeneration = 1
        },
        "qobuz" => new QobuzQueueItem
        {
            Id = id, QobuzId = "12345", Quality = "6", Title = "EnhancedAcquired",
            Artist = "Fixture", Album = "Fixture", Isrc = "USAAA1234567", DestinationFolderId = 1, ContentType = "stereo",
            QobuzResolutionSource = "provider", QobuzRequestedQuality = "6", QobuzResolvedQuality = "6",
            ResolutionStatus = "resolved",
            FallbackPlan = [new("step-0", "qobuz", "6", [], "qobuz_id")],
            FallbackHistory = [new("step-0", "failed", "provider_verification_required", "verification required", Generation: 1)],
            RetryGeneration = 1
        },
        _ => new TidalQueueItem
        {
            Id = id, TidalId = tidalTrackId, Quality = "LOSSLESS", Title = "EnhancedAcquired",
            Artist = "Fixture", Album = "Fixture", Isrc = "USAAA1234567", DestinationFolderId = 1, ContentType = "stereo",
            FallbackPlan = [new("step-0", "tidal", "LOSSLESS", [], "isrc")],
            FallbackHistory = [new("step-0", "failed", "provider_verification_required", "verification required", Generation: 1)],
            RetryGeneration = 1
        }
    };

    /// <summary>
    /// Connected primary-path proof: a queued row with a saved plan but no current-step ID is
    /// prepared durably by the real shared preparation service, then the real queue worker
    /// acquires it through the provider handler into a physical finalized file, and a fresh
    /// repository reopen keeps the completed row and its file.
    /// </summary>
    /// <summary>
    /// All ten acceptance-dataset tracks go through the real admission persistence primitives
    /// regardless of library-duplicate state: supplied IDs persist with case, blank IDs stay
    /// unresolved, and the ISRC is stored per row.
    /// </summary>
    [Fact]
    public async Task TenTrackDataset_AdmittedThroughRealPrimitivesKeepsSeeds()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "dataset-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        try
        {
            using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                root, Path.Join(root, "library"));
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = root;
            settings.SaveSettings(current);

            var intentService = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetIntentServiceField(intentService, "_settingsService", settings);
            SetIntentServiceField(intentService, "_queueRepository", queue);
            SetIntentServiceField(intentService, "_logger", NullLogger<DownloadIntentService>.Instance);

            var engineSettings = new DeezSpoTagSettings { Service = "custom" };
            engineSettings.DownloadEngineOrder.Enabled = true;
            foreach (var engine in engineSettings.DownloadEngineOrder.Engines)
            {
                engine.Enabled = engine.Engine is "qobuz" or "amazon";
                foreach (var quality in engine.Qualities)
                {
                    quality.Enabled = true;
                }
            }

            var buildContext = typeof(DownloadIntentService)
                .GetMethod("BuildEnqueueItemContext", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(typeof(QobuzQueueItem));
            var insert = typeof(DownloadIntentService)
                .GetMethod("InsertQueueItemAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(typeof(QobuzQueueItem));

            var admitted = 0;
            foreach (var (index, track) in DatasetTracks().Select((track, index) => (index, track)))
            {
                var payload = (QobuzQueueItem)BuildPayload("qobuz", $"dataset-{index:D2}", "0");
                payload.QobuzId = track.QobuzId ?? string.Empty;
                payload.TidalId = track.TidalId ?? string.Empty;
                payload.AmazonId = track.AmazonId ?? string.Empty;
                payload.SpotifyId = track.SpotifyId;
                payload.DeezerId = track.DeezerId;
                payload.Isrc = track.Isrc;
                payload.Title = track.Title;
                payload.Artist = track.Artist;
                payload.ResolutionStatus = "pending";
                payload.FallbackPlan =
                [
                    new("step-0", "qobuz", "6", [], "isrc")
                ];

                var context = buildContext.Invoke(intentService, [payload, null, false, null, engineSettings])!;
                await (Task)insert.Invoke(intentService, [payload, context, "queued", CancellationToken.None])!;
                admitted++;
            }

            Assert.Equal(10, admitted);
            var stored = await queue.GetTasksAsync();
            var datasetRows = stored.Where(row => row.QueueUuid.StartsWith("dataset-", StringComparison.Ordinal)).ToList();
            Assert.Equal(10, datasetRows.Count);
            foreach (var (index, track) in DatasetTracks().Select((track, index) => (index, track)))
            {
                var row = datasetRows.Single(row => row.QueueUuid == $"dataset-{index:D2}");
                var payload = JsonSerializer.Deserialize<QobuzQueueItem>(row.PayloadJson!)!;
                // Supplied IDs persist exactly (case preserved); blanks stay unresolved.
                Assert.Equal(track.SpotifyId, payload.SpotifyId);
                Assert.Equal(track.DeezerId, payload.DeezerId);
                Assert.Equal(track.QobuzId ?? string.Empty, payload.QobuzId);
                Assert.Equal(track.TidalId ?? string.Empty, payload.TidalId);
                Assert.Equal(track.AmazonId ?? string.Empty, payload.AmazonId);
                Assert.Equal(track.Isrc, row.Isrc);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static (string Title, string Artist, string Isrc, string? SpotifyId, string? DeezerId, string? QobuzId, string? TidalId, string? AmazonId)[] DatasetTracks() =>
    [
        ("Natamani", "Mb Dogg, Dunga, Enika", "QZHN82398772", "1XkM4rDtS1Jd5ZYFYRndAI", "2236149137", null, null, null),
        ("Tena", "Darassa, Marioo, Harmonize", "ZA56E2641472", "6EUuuSXbWg7BSsciqvWb8G", "4386610211", null, null, null),
        ("Si Ni Mbegu", "Sailors 254", "USA2P2699533", "3222ZMAYBORbIrPBhc5uoT", "4456225102", null, null, null),
        ("Common Mwananchi", "4Mr Frank White", "QT6EB2521562", "2GOD89bRWHJspmzgLze4CK", "3653028312", null, null, null),
        ("Nimekumiss", "Malkia Karen, Rayvanny", "QZW9K2623329", "1p87oXWjYkmr9keh8s9aI3", "4467821532", null, null, null),
        ("KANAIRO", "Matata", "QTAJG2639832", "6HtmJJTLBprPhsWrEpCKUD", "4466969692", "474717409", "586413275", "B0HVD36X5H"),
        ("Nyanyaburi", "Winyo", "GBF9G2600002", "5Nkr2K5i8CmwJcKIRGQzy4", "4480020502", "476347074", "588022946", "B0HW8PHCBJ"),
        ("Kagawa", "Alikiba", "ZA40S2601567", "6j0yDYJoo9sdTwPJGLsIiu", "4450291131", "472167201", "583926849", "B0HTFDV7X7"),
        ("IZO", "Mbosso, Lava Lava, S2kizzy, Mfana Kah Gogo, Chino Kidd, Deestar ZA", "USA2P2702163", "4yXTXLRObQ6pN95HRQ1OK0", "4478041582", "476077736", "587757851", "B0HW4KTRTS"),
        ("No Wahala", "Lony Bway", "QZW9K2618786", "5a7lHkiJ1WsJT3wmtNsIKA", "4464493702", "474177440", "586074262", "B0HV7SCXWG")
    ];

    /// <summary>
    /// Connected causal proof through the real admission primitives: a row admitted with a
    /// Spotify/Deezer seed and an unresolved Qobuz current step is resolved by the real shared
    /// preparation flight (Qobuz answered while the unrelated Amazon lookup stays blocked),
    /// then the real queue worker acquires it into a physical file. Exactly one Qobuz lookup
    /// serves admission, preparation and the worker; Amazon is never searched.
    /// </summary>
    [Fact]
    public async Task AdmittedSeedRow_DispatchesThroughSharedPreparationWhileUnrelatedCatalogIsBlocked()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "causal-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        try
        {
            using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                root, Path.Join(root, "library"));
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = root;
            current.EmbedMaxQualityCover = false;
            var tags = current.Tags ?? new TagSettings();
            tags.Cover = tags.Lyrics = tags.SyncedLyrics = false;
            current.Tags = tags;
            current.SaveArtwork = current.SaveAnimatedArtwork = current.SaveArtworkArtist = false;
            current.SaveLyrics = false;
            current.SyncedLyrics = false;
            current.LrcType = string.Empty;
            settings.SaveSettings(current);

            var fixture = Path.Join(root, "fixture.flac");
            await GenerateFlacAsync(fixture);
            var mediaBytes = await IOFile.ReadAllBytesAsync(fixture);

            const string preparedId = "777001";
            var id = "causal-qobuz";
            var payload = (QobuzQueueItem)BuildPayload("qobuz", id, "0");
            payload.QobuzId = string.Empty;
            payload.SpotifyId = "6EUuuSXbWg7BSsciqvWb8G";
            payload.DeezerId = "4386610211";
            // The fixture is a 1-second sine wave: the delivered-audio validator compares the
            // recording's expected duration, so the seed must match the fixture.
            payload.DurationSeconds = 1;
            payload.ResolutionStatus = "pending";
            payload.FallbackPlan =
            [
                new("step-0", "qobuz", "6", [], "isrc"),
                new("step-1", "amazon", "HD_FLAC", [], "asin")
            ];
            payload.FallbackHistory = [];
            payload.RetryGeneration = 0;

            // Real admission persistence: the context + insert the enqueue path runs.
            var intentService = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            var resolver = new SeedThenBlockedResolver(preparedId);
            var engineSettings = new DeezSpoTagSettings { Service = "custom" };
            engineSettings.DownloadEngineOrder.Enabled = true;
            foreach (var engine in engineSettings.DownloadEngineOrder.Engines)
            {
                engine.Enabled = engine.Engine is "qobuz" or "amazon";
                foreach (var quality in engine.Qualities)
                {
                    quality.Enabled = true;
                }
            }

            var configuration = harness.Configuration;
            SetIntentServiceField(intentService, "_settingsService", settings);
            SetIntentServiceField(intentService, "_queueRepository", queue);
            SetIntentServiceField(intentService, "_trackIdentityResolver", resolver);
            SetIntentServiceField(intentService, "_logger", NullLogger<DownloadIntentService>.Instance);

            var buildContext = typeof(DownloadIntentService)
                .GetMethod("BuildEnqueueItemContext", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(typeof(QobuzQueueItem));
            var context = buildContext.Invoke(intentService, [payload, null, false, null, engineSettings])!;
            var insert = typeof(DownloadIntentService)
                .GetMethod("InsertQueueItemAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(typeof(QobuzQueueItem));
            await (Task)insert.Invoke(intentService, [payload, context, "queued", CancellationToken.None])!;

            var admitted = await queue.GetByUuidAsync(id)!;
            Assert.NotNull(admitted);
            var admittedPayload = JsonSerializer.Deserialize<QobuzQueueItem>(admitted!.PayloadJson!)!;
            // Admission seeds: supplied IDs preserved (case included), unresolved stays blank.
            Assert.Equal("6EUuuSXbWg7BSsciqvWb8G", admittedPayload.SpotifyId);
            Assert.Equal("4386610211", admittedPayload.DeezerId);
            Assert.Equal(string.Empty, admittedPayload.QobuzId);

            // Real shared preparation owns the row's resolution.
            var preparation = new QueueIdentityPreparationService(
                queue,
                settings,
                new DownloadQueueWakeSignal(),
                new OpenExecutionGate(),
                resolver,
                new QueueIdentityPreparationRequestSource(),
                NullLogger<QueueIdentityPreparationService>.Instance);
            SetIntentServiceField(intentService, "_preparationCoordinator", preparation);
            await preparation.StartAsync(CancellationToken.None);
            try
            {
                // Establish the starting condition: the shared background flight has actually
                // started the unrelated Amazon lookup, so the causal assertions below prove a
                // real in-flight lookup instead of assuming the scheduler ran it.
                await resolver.AmazonStarted.WaitAsync(TimeSpan.FromSeconds(20));

                // The real saved-plan dispatch: joins the shared flight for the current step.
                var savedPlanMethod = typeof(DownloadIntentService).GetMethod(
                    "ResolveQueuedPayloadFromSavedPlanAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var savedPlan = payload.FallbackPlan.ToList();
                var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)savedPlanMethod.Invoke(
                    intentService,
                    [admitted, CreateCausalIntent(), QueuePreResolutionPayload.ParseOrEmpty(admitted.PayloadJson), savedPlan, CancellationToken.None])!;

                Assert.Equal("qobuz", result.Engine);
                Assert.Contains(preparedId, result.SourceUrl, StringComparison.Ordinal);
                // Causal: Qobuz was dispatched while the unrelated Amazon lookup was still
                // held in flight (attempted once, never answered).
                Assert.Equal(1, resolver.AmazonCallCount);
                Assert.False(resolver.AmazonReleased);
                Assert.True(resolver.QobuzCallCount == 1,
                    $"qobuz lookups={resolver.QobuzCallCount} calls={resolver.CallsDescription}");
                var resolvedRow = await queue.GetByUuidAsync(id)!;
                Assert.Equal(preparedId, JsonSerializer.Deserialize<QobuzQueueItem>(resolvedRow!.PayloadJson!)!.QobuzId);
            }
            finally
            {
                // The blocked Amazon lookup is released on every exit path, including
                // assertion failures, so the preparation shutdown never drains a stuck flight.
                resolver.ReleaseAmazon();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await preparation.StopAsync(deadline.Token);
                preparation.Dispose();
            }

            // The queue background service persists the saved-plan result before dispatching;
            // mirror that exact persist so the worker receives the resolved row as in production.
            var resolvedPayloadItem = JsonSerializer.Deserialize<QobuzQueueItem>(
                (await queue.GetByUuidAsync(id))!.PayloadJson!)!;
            resolvedPayloadItem.ResolutionStatus = QueuePreResolutionPayload.Resolved;
            resolvedPayloadItem.ResolvedEngine = "qobuz";
            resolvedPayloadItem.ResolvedSourceUrl = $"https://play.qobuz.com/track/{preparedId}";
            resolvedPayloadItem.ResolvedQuality = "6";
            resolvedPayloadItem.QobuzResolutionSource = "provider";
            resolvedPayloadItem.QobuzRequestedQuality = "6";
            resolvedPayloadItem.QobuzResolvedQuality = "6";
            await queue.UpdatePayloadAndEngineAsync(
                id, "qobuz", JsonSerializer.Serialize(resolvedPayloadItem), CancellationToken.None);

            // Real worker acquires the resolved row into a physical file.
            var services = CreateServices(queue, settings, root);
            // The shared fixture coordinator is uninitialized; this test reaches its failure
            // walk (a real acquisition failure advances the saved plan), so give it the real
            // settings/queue/activity collaborators it needs.
            var coordinator = services.GetRequiredService<EngineFallbackCoordinator>();
            typeof(EngineFallbackCoordinator)
                .GetField("_settingsService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(coordinator, settings);
            typeof(EngineFallbackCoordinator)
                .GetField("_queueRepository", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(coordinator, queue);
            typeof(EngineFallbackCoordinator)
                .GetField("_activityLog", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(coordinator, new NullActivityLogWriter());
            typeof(EngineFallbackCoordinator)
                .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(coordinator, new DeezSpoTag.Services.Download.Shared.Models.NullNotificationSink());
            typeof(EngineFallbackCoordinator)
                .GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(coordinator, NullLogger<EngineFallbackCoordinator>.Instance);
            var counts = new AcquisitionCounts();
            var qobuz = await CreateQobuzServiceAsync(root, mediaBytes, counts);
            var qobuzLog = new CapturingLogger<QobuzEngineProcessor>();
            IQueueEngineProcessor processor = new QobuzEngineProcessor(services, qobuz, qobuzLog);
            var processorServices = new ServiceCollection().AddSingleton(processor).BuildServiceProvider();
            var appLog = new CapturingLogger<DeezSpoTagApp>();
            var app = new DeezSpoTagApp(appLog,
                new DeezSpoTagApp.Dependencies(settings, new DeezSpoTagListener(),
                    services.GetRequiredService<DownloadRetryScheduler>(), queue,
                    services.GetRequiredService<DownloadCancellationRegistry>(), new OpenExecutionGate()),
                processorServices);
            await app.ProcessQueueItemAsync((await queue.GetByUuidAsync(id))!, CancellationToken.None);

            var completed = (await queue.GetByUuidAsync(id))!;
            Assert.True(completed.Status == "completed",
                $"status={completed.Status} error={completed.Error} logs=[app:{appLog.Messages} processor:{qobuzLog.Messages}]");
            var filePath = ReadFilePath(completed.PayloadJson);
            Assert.True(IOFile.Exists(filePath));
            Assert.Equal(mediaBytes.Length, new FileInfo(filePath).Length);
            // Consolidation: admission, preparation and the worker shared one Qobuz lookup;
            // the unrelated Amazon lookup was attempted once and never answered: its durable
            // row outcome stayed Unknown, and cleanup released it only after the assertions
            // above had already proven the dispatch ran while it was still blocked.
            Assert.Equal(1, resolver.QobuzCallCount);
            Assert.Equal(1, resolver.AmazonCallCount);
            var finalPayload = QueuePreResolutionPayload.ParseOrEmpty(completed.PayloadJson);
            var amazonOutcome = QueuePreResolutionPayload.ReadMatrixOutcome(finalPayload, "amazon");
            Assert.True(
                amazonOutcome is null || amazonOutcome.Status == MatrixPlatformOutcome.Unknown,
                $"amazon outcome={amazonOutcome?.Status ?? "missing"}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Opposite execution order: the foreground saved-plan dispatch resolves first, promptly,
    /// while no unrelated lookup has started, and later shared preparation for the same
    /// recording reuses that validated answer without a duplicate Qobuz search.
    /// </summary>
    [Fact]
    public async Task ForegroundSeedDispatch_ResolvesPromptlyAndLaterSharedPreparationReusesIt()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "causal-foreground-first-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        try
        {
            using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                root, Path.Join(root, "library"));
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = root;
            current.EmbedMaxQualityCover = false;
            var tags = current.Tags ?? new TagSettings();
            tags.Cover = tags.Lyrics = tags.SyncedLyrics = false;
            current.Tags = tags;
            current.SaveArtwork = current.SaveAnimatedArtwork = current.SaveArtworkArtist = false;
            current.SaveLyrics = false;
            current.SyncedLyrics = false;
            current.LrcType = string.Empty;
            settings.SaveSettings(current);

            const string preparedId = "777002";
            var id = "foreground-first-qobuz";
            var payload = (QobuzQueueItem)BuildPayload("qobuz", id, "0");
            payload.QobuzId = string.Empty;
            payload.SpotifyId = "6EUuuSXbWg7BSsciqvWb8G";
            payload.DeezerId = "4386610211";
            payload.DurationSeconds = 1;
            payload.ResolutionStatus = "pending";
            payload.FallbackPlan =
            [
                new("step-0", "qobuz", "6", [], "isrc"),
                new("step-1", "amazon", "HD_FLAC", [], "asin")
            ];
            payload.FallbackHistory = [];
            payload.RetryGeneration = 0;
            var admitted = await SeedRowAsync(
                queue, "qobuz", id, "queued", JsonSerializer.Serialize(payload), unverified: false);

            var resolver = new SeedThenBlockedResolver(preparedId);
            Task<TrackIdentityResolution?>? nextStepJoin = null;
            var preparation = new QueueIdentityPreparationService(
                queue,
                settings,
                new DownloadQueueWakeSignal(),
                new OpenExecutionGate(),
                resolver,
                new QueueIdentityPreparationRequestSource(),
                NullLogger<QueueIdentityPreparationService>.Instance);
            var intentService = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetIntentServiceField(intentService, "_settingsService", settings);
            SetIntentServiceField(intentService, "_queueRepository", queue);
            SetIntentServiceField(intentService, "_trackIdentityResolver", resolver);
            SetIntentServiceField(intentService, "_logger", NullLogger<DownloadIntentService>.Instance);
            SetIntentServiceField(intentService, "_preparationCoordinator", preparation);

            try
            {
                // Foreground first: the real saved-plan dispatch resolves the current step
                // with no background preparation running yet.
                var savedPlanMethod = typeof(DownloadIntentService).GetMethod(
                    "ResolveQueuedPayloadFromSavedPlanAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)savedPlanMethod.Invoke(
                    intentService,
                    [admitted, CreateCausalIntent(), QueuePreResolutionPayload.ParseOrEmpty(admitted.PayloadJson), payload.FallbackPlan.ToList(), CancellationToken.None])!;

                Assert.Equal("qobuz", result.Engine);
                Assert.Contains(preparedId, result.SourceUrl, StringComparison.Ordinal);
                // Prompt dispatch: resolved while the unrelated Amazon lookup had not started.
                Assert.Equal(1, resolver.QobuzCallCount);
                Assert.Equal(0, resolver.AmazonCallCount);
                Assert.False(resolver.AmazonReleased);
                // The dispatch persists the resolved ID durably before returning it.
                var resolvedRow = await queue.GetByUuidAsync(id)!;
                Assert.Equal(preparedId, JsonSerializer.Deserialize<QobuzQueueItem>(resolvedRow!.PayloadJson!)!.QobuzId);

                // Later shared preparation continues independently for the same recording: the
                // next step's real coordinator join (the saved-plan walk's surface) reuses the
                // validated Qobuz answer without a duplicate Qobuz search and starts only
                // Amazon. The background window loop itself never re-searches the row: the
                // dispatch's durable merge recorded every platform's outcome, so a later pass
                // prepares nothing that is already answered.
                await preparation.StartAsync(CancellationToken.None);
                var latestRow = await queue.GetByUuidAsync(id, CancellationToken.None);
                var revision = QueuePreResolutionPayload.EnsureRecordingRevision(
                    QueuePreResolutionPayload.ParseOrEmpty(latestRow!.PayloadJson));
                var amazonRequest = new TrackIdentityResolutionRequest(
                    "qobuz", null, "EnhancedAcquired", "Fixture", "Fixture", "USAAA1234567", 1000,
                    TargetPlatforms: ["amazon"]);
                nextStepJoin = preparation.PrepareAsync(amazonRequest, revision, CancellationToken.None);
                await resolver.AmazonStarted.WaitAsync(TimeSpan.FromSeconds(20));

                Assert.Equal(1, resolver.QobuzCallCount);
                Assert.Equal(1, resolver.AmazonCallCount);
                Assert.False(resolver.AmazonReleased);
            }
            finally
            {
                // The blocked Amazon lookup is released on every exit path, including
                // assertion failures, so the later join never drains as a stuck flight.
                resolver.ReleaseAmazon();
                if (nextStepJoin is not null)
                {
                    await nextStepJoin;
                }

                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await preparation.StopAsync(deadline.Token);
                preparation.Dispose();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static DownloadIntent CreateCausalIntent() => new()
    {
        SourceService = "spotify",
        SourceUrl = string.Empty,
        SpotifyId = "6EUuuSXbWg7BSsciqvWb8G",
        DeezerId = "4386610211",
        Title = "Tena",
        Artist = "Darassa, Marioo, Harmonize",
        Album = "Tena",
        Isrc = "ZA56E2641472",
        DurationMs = 1000,
        Quality = "6",
        PreferredEngine = "qobuz"
    };

    private static void SetIntentServiceField(DownloadIntentService service, string name, object value)
        => typeof(DownloadIntentService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, value);

    /// <summary>
    /// Progressive: publishes the validated Qobuz identity through the progress-callback
    /// overload before the unrelated Amazon lookup can block the pass, signals that Amazon
    /// actually started, and keeps Amazon blocked until explicitly released.
    /// </summary>
    private sealed class SeedThenBlockedResolver(string qobuzId) : ITrackIdentityResolver
    {
        private readonly TaskCompletionSource<bool> _amazonGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _amazonStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _qobuzCalls;
        private int _amazonCalls;
        private readonly List<string> _calls = [];

        public int QobuzCallCount => _qobuzCalls;
        public int AmazonCallCount => _amazonCalls;
        public bool AmazonReleased => _amazonGate.Task.IsCompleted;
        public Task AmazonStarted => _amazonStarted.Task;
        public string CallsDescription => string.Join(" | ", _calls);

        public void ReleaseAmazon() => _amazonGate.TrySetResult(true);

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => ResolveAsync(request, null, cancellationToken);

        public async Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
            CancellationToken cancellationToken)
        {
            lock (_calls)
            {
                _calls.Add("[" + string.Join(",", request.TargetPlatforms ?? []) + "]");
            }

            var resolution = TrackIdentityResolution.Empty(request) with
            {
                QobuzId = qobuzId,
                QobuzUrl = $"https://play.qobuz.com/track/{qobuzId}",
                SpotifyId = request.SpotifyId,
                DeezerId = request.DeezerId,
                Isrc = request.Isrc,
                Candidates =
                [
                    new PlatformIdentityCandidate(
                        "qobuz", qobuzId, $"https://play.qobuz.com/track/{qobuzId}", "qobuz-native", true)
                ]
            };
            foreach (var target in request.TargetPlatforms ?? [])
            {
                if (string.Equals(target, "amazon", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _amazonCalls);
                    _amazonStarted.TrySetResult(true);
                    await _amazonGate.Task.WaitAsync(cancellationToken);
                }
                else if (string.Equals(target, "qobuz", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _qobuzCalls);
                    // Publish the validated identity before the unrelated Amazon lookup can
                    // block the pass, so a ready saved-ID step never waits on the matrix tail.
                    if (onValidatedProgress is not null)
                    {
                        await onValidatedProgress(resolution, cancellationToken);
                    }
                }
            }

            return resolution;
        }
    }

    [Fact]
    public async Task PreparedIdentityFlowsThroughTheRealWorkerToAPhysicalFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "prep-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Reset();
        try
        {
            using var harness = await AutoTagConsistencyLifecycleTest.Harness.CreateAsync(
                root, Path.Join(root, "library"));
            var queue = harness.Provider.GetRequiredService<DownloadQueueRepository>();
            var settings = harness.Provider.GetRequiredService<DeezSpoTagSettingsService>();
            var current = settings.LoadSettings();
            current.DownloadLocation = root;
            current.EmbedMaxQualityCover = false;
            var tags = current.Tags ?? new TagSettings();
            tags.Cover = tags.Lyrics = tags.SyncedLyrics = false;
            current.Tags = tags;
            current.SaveArtwork = current.SaveAnimatedArtwork = current.SaveArtworkArtist = false;
            current.SaveLyrics = false;
            current.SyncedLyrics = false;
            current.LrcType = string.Empty;
            settings.SaveSettings(current);

            var fixture = Path.Join(root, "fixture.flac");
            await GenerateFlacAsync(fixture);
            var mediaBytes = await IOFile.ReadAllBytesAsync(fixture);

            const string preparedId = "777001";
            var id = "prepared-qobuz";
            var payload = (QobuzQueueItem)BuildPayload("qobuz", id, "0");
            payload.QobuzId = string.Empty;
            payload.ResolutionStatus = "pending";
            payload.FallbackPlan = [new("step-0", "qobuz", "6", [], "isrc")];
            payload.FallbackHistory = [];
            payload.RetryGeneration = 0;
            await SeedRowAsync(queue, "qobuz", id, "queued", JsonSerializer.Serialize(payload), unverified: false);

            // Real preparation: window planner, request adapter, resolver callback and the
            // transactional identity merge into the queue row.
            var resolver = new PreparedQobuzIdentityResolver(preparedId);
            var preparation = new QueueIdentityPreparationService(
                queue,
                settings,
                new DownloadQueueWakeSignal(),
                new OpenExecutionGate(),
                resolver,
                new QueueIdentityPreparationRequestSource(),
                NullLogger<QueueIdentityPreparationService>.Instance);
            await preparation.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(
                    async () => (await queue.GetByUuidAsync(id, CancellationToken.None))!.QobuzTrackId == preparedId,
                    "preparation to persist the validated Qobuz identity");
            }
            finally
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await preparation.StopAsync(deadline.Token);
                preparation.Dispose();
            }

            // Real worker -> engine processor -> provider handler -> physical file.
            var services = CreateServices(queue, settings, root);
            var counts = new AcquisitionCounts();
            var qobuz = await CreateQobuzServiceAsync(root, mediaBytes, counts);
            IQueueEngineProcessor processor = new QobuzEngineProcessor(
                services, qobuz, new CapturingLogger<QobuzEngineProcessor>());
            var processorServices = new ServiceCollection().AddSingleton(processor).BuildServiceProvider();
            var app = new DeezSpoTagApp(new CapturingLogger<DeezSpoTagApp>(),
                new DeezSpoTagApp.Dependencies(settings, new DeezSpoTagListener(),
                    services.GetRequiredService<DownloadRetryScheduler>(), queue,
                    services.GetRequiredService<DownloadCancellationRegistry>(), new OpenExecutionGate()),
                processorServices);

            await app.ProcessQueueItemAsync((await queue.GetByUuidAsync(id))!, CancellationToken.None);

            var completed = (await queue.GetByUuidAsync(id))!;
            Assert.Equal("completed", completed.Status);
            var filePath = ReadFilePath(completed.PayloadJson);
            Assert.True(IOFile.Exists(filePath));
            Assert.Equal(mediaBytes.Length, new FileInfo(filePath).Length);
            Assert.Equal(1, counts.Media);
            // The prepared identity is what the acquisition handler actually received.
            Assert.True(
                counts.Requests.Any(uri => uri.Contains(preparedId, StringComparison.Ordinal)),
                "prepared ID not observed in acquisition requests: " + string.Join("\n", counts.Requests));
            // One identity search, not a duplicate per worker pass.
            Assert.Equal(1, resolver.CallCount);

            // Stage timings were recorded end-to-end: the row's wait and the real engine's
            // acquisition stages are observable in the shared metrics.
            var stages = DownloadStageMetrics.Snapshot().Select(sample => sample.Stage).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("queue_wait", stages);
            Assert.Contains(stages, stage => stage.StartsWith("acquisition_", StringComparison.Ordinal));

            var reopened = new DownloadQueueRepository(harness.Configuration,
                NullLogger<DownloadQueueRepository>.Instance);
            var reopenedRow = (await reopened.GetByUuidAsync(id))!;
            Assert.Equal("completed", reopenedRow.Status);
            Assert.True(IOFile.Exists(ReadFilePath(reopenedRow.PayloadJson)));
        }
        finally
        {
            DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Reset();
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreeItemBatch_RecoversThroughRealQueueAndSignedClient(bool interactive)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Join(Path.GetTempPath(), "zarz-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var configScope = new TestConfigRootScope(root);
        try
        {
            var fixture = Path.Join(root, "fixture.flac");
            await GenerateFlacAsync(fixture);
            var mediaBytes = await IOFile.ReadAllBytesAsync(fixture);

            var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var current = settings.LoadSettings();
            current.VerificationRetryInitialSweepCompleted = true;
            current.MaxRetries = 3;
            current.DownloadLocation = root;
            settings.SaveSettings(current);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(root, "queue.db")}",
                    ["DataDirectory"] = root
                })
                .Build();
            var queue = new DownloadQueueRepository(config, NullLogger<DownloadQueueRepository>.Instance);

            var blockedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            var ids = new[] { "batch-qobuz-1", "batch-qobuz-2", "batch-qobuz-3" };
            foreach (var id in ids)
            {
                var payload = (QobuzQueueItem)BuildPayload("qobuz", id, "12345");
                payload.QobuzId = (12345 + Array.IndexOf(ids, id)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                payload.Isrc = $"USAAA123456{Array.IndexOf(ids, id)}";
                payload.Title = "Batch " + id;
                payload.Artist = "Batch Artist " + id;
                payload.FallbackHistory =
                [
                    new("step-0", "failed", FallbackFailureClassifier.ProviderVerificationRequired,
                        "verification required", Generation: 1,
                        FailureStage: FallbackFailureClassifier.AcquisitionStage)
                ];
                if (id == ids[0])
                {
                    // An available fallback step stays configured (the recovered provider
                    // serves the file, so the fallback is not consumed).
                    payload.FallbackPlan =
                    [
                        new("step-0", "qobuz", "6", [], "qobuz_id"),
                        new("step-1", "tidal", "LOSSLESS", [], "isrc")
                    ];
                }
                await SeedRowAsync(queue, "qobuz", id, "failed", JsonSerializer.Serialize(payload));
            }
            await SeedRowAsync(queue, "tidal", "batch-tidal", "failed",
                JsonSerializer.Serialize(BuildPayload("tidal", "batch-tidal", "999")));
            await SeedRowAsync(queue, "qobuz", "batch-canceled", "canceled", "{}");
            await SeedRowAsync(queue, "qobuz", "batch-completed", "completed", "{}");

            var sessionDir = Path.Join(root, "qobuz");
            Directory.CreateDirectory(sessionDir);
            var sessionPath = Path.Join(sessionDir, "zarz-signed-session.json");
            if (interactive)
            {
                var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    string.Join('\n', "qobuz", "zarz-v2", "https://api.zarz.moe/v2", "qobuz-web@1.2.21", "extension"))))
                    .ToLowerInvariant();
                IOFile.WriteAllText(sessionPath, JsonSerializer.Serialize(new SignedSession
                {
                    InstallId = "fixture-install", SessionId = "fixture-session", SessionSecret = "fixture-secret",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(2), Generation = 1,
                    BlockedGeneration = 1, BlockedReason = SignedSessionContract.BlockedReasonVerification,
                    ScopeFingerprint = fingerprint
                }));
            }
            else
            {
                IOFile.WriteAllText(sessionPath, JsonSerializer.Serialize(new SignedSession
                {
                    InstallId = "fixture-install", SessionId = "fixture-session", SessionSecret = "fixture-secret",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                }));
            }

            var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
            var handler = new BatchGatewayHandler(mediaBytes, bootstrapReturnsChallenge: interactive);
            var service = new QobuzDownloadService(
                NullLogger<QobuzDownloadService>.Instance,
                Options.Create(new QobuzApiConfig()),
                new FixtureQobuzCredentials(), coordinator, new FixtureQobuzRegistry());
            using var apiClient = new HttpClient(handler);
            using var downloadClient = new HttpClient(handler);
            typeof(QobuzDownloadService).GetField("_apiClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, apiClient);
            typeof(QobuzDownloadService).GetField("_downloadClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, downloadClient);

            var verification = new VerificationRetryService(queue,
                new PublicApiSessionVerificationStore(settings), settings,
                new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
            async Task<bool> Release(string uuid, DateTimeOffset epoch, IReadOnlyCollection<string> _, CancellationToken token)
            {
                var observed = await queue.GetByUuidAsync(uuid, token);
                return observed is not null
                    && await queue.TryRequeueVerifiedRetryAsync(observed, null, null, 3, epoch, token);
            }

            if (interactive)
            {
                var blocked = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.DownloadByUrlAsync(BuildBatchRequest(ids[0], root), CancellationToken.None));
                Assert.Contains("verification is required", blocked.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(1, handler.TotalRequests);

                var verificationUrl = await service.BeginPublicDownloadVerificationAsync(CancellationToken.None);
                Assert.False(string.IsNullOrWhiteSpace(verificationUrl));
                Assert.Equal(2, handler.Bootstraps);
                await service.CompletePublicDownloadVerificationAsync("fixture-grant", CancellationToken.None);
                Assert.Equal(1, handler.Exchanges);
            }

            var releasedCount = await verification.OnSessionVerifiedAsync("qobuz", Release);
            var statusLine = string.Empty;
            foreach (var statusId in new[] { ids[0], ids[1], ids[2], "batch-tidal", "batch-canceled", "batch-completed" })
            {
                statusLine += $"{statusId}={(await queue.GetByUuidAsync(statusId))?.Status};";
            }
            Assert.True(releasedCount == 3, $"released={releasedCount}; {statusLine}");
            foreach (var id in ids)
            {
                var row = (await queue.GetByUuidAsync(id))!;
                Assert.Equal("queued", row.Status);
                var output = await service.DownloadByUrlAsync(BuildBatchRequest(id, root), CancellationToken.None);
                Assert.True(IOFile.Exists(output), $"Missing downloaded file for {id}");
                Assert.True(await queue.UpdateStatusAsync(id, "completed", cancellationToken: CancellationToken.None));
            }

            Assert.Equal(interactive ? 2 : 1, handler.Bootstraps);
            if (interactive) Assert.Equal(1, handler.Exchanges);
            Assert.Equal(3, handler.Tickets);
            Assert.Equal(3, handler.Descriptors);
            Assert.Equal(3, handler.Media);
            Assert.All(handler.TicketSessions, session => Assert.Equal("session-reissued", session));
            Assert.All(handler.DescriptorSessions, session => Assert.Equal("session-reissued", session));
            Assert.All(handler.DescriptorTickets, ticket => Assert.Equal("ticket-batch", ticket));
            Assert.Equal("failed", (await queue.GetByUuidAsync("batch-tidal"))!.Status);
            Assert.Equal("canceled", (await queue.GetByUuidAsync("batch-canceled"))!.Status);
            Assert.Equal("completed", (await queue.GetByUuidAsync("batch-completed"))!.Status);
            Assert.Contains("tidal", (await queue.GetByUuidAsync(ids[0]))!.PayloadJson!, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static QobuzDownloadRequest BuildBatchRequest(string id, string root)
        => new()
        {
            OutputDir = Path.Join(root, "batch"),
            TrackUrl = "https://open.qobuz.com/track/12345",
            Quality = "6",
            QobuzId = "12345",
            TrackName = "Batch " + id,
            ArtistName = "Batch Artist " + id,
            AlbumName = "Batch Album",
            AlbumArtist = "Batch Artist " + id,
            Isrc = "USAAA1234567"
        };

    private sealed class BatchGatewayHandler(byte[] media, bool bootstrapReturnsChallenge) : HttpMessageHandler
    {
        public int Bootstraps;
        public int Exchanges;
        public int Tickets;
        public int Descriptors;
        public int Media;
        public List<string> TicketSessions { get; } = new();
        public List<string> DescriptorSessions { get; } = new();
        public List<string> DescriptorTickets { get; } = new();
        public int TotalRequests => Bootstraps + Exchanges + Tickets + Descriptors + Media;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host == "audio.invalid")
            {
                Media++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(media)
                });
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                Bootstraps++;
                return Task.FromResult(Json(
                    bootstrapReturnsChallenge
                        ? """{"auth_url":"https://auth.example.test/challenge"}"""
                        : ReissuedSessionJson()));
            }
            if (path.EndsWith("/session/exchange", StringComparison.Ordinal))
            {
                Exchanges++;
                return Task.FromResult(Json(ReissuedSessionJson()));
            }
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                Tickets++;
                TicketSessions.Add(Header(request, "X-Zarz-Session"));
                return Task.FromResult(Json("""{"ticket":"ticket-batch"}"""));
            }
            if (path.EndsWith("/dl/qbz", StringComparison.Ordinal))
            {
                Descriptors++;
                DescriptorSessions.Add(Header(request, "X-Zarz-Session"));
                DescriptorTickets.Add(Header(request, "X-Zarz-Ticket"));
                return Task.FromResult(Json(
                    """{"url":"https://audio.invalid/track.flac","bit_depth":24,"sampling_rate":48000,"quality_label":"6"}"""));
            }
            throw new InvalidOperationException($"Unexpected synthetic request: {request.RequestUri}");
        }

        private static string Header(HttpRequestMessage request, string name)
            => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : string.Empty;

        private static string ReissuedSessionJson()
            => $$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{DateTimeOffset.UtcNow.AddHours(5):O}}"}""";

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static async Task<DownloadQueueItem> SeedRowAsync(
        DownloadQueueRepository queue, string engine, string uuid, string status, string payload,
        bool unverified = true)
    {
        await queue.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: engine, ArtistName: "Artist " + uuid,
            TrackTitle: "Track " + uuid,
            Isrc: "ISRC" + Guid.NewGuid().ToString("N")[..10], DeezerTrackId: null, DeezerAlbumId: null,
            DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: 1, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            FinalizationStatus: "pending", EnrichmentStatus: "pending", Status: status,
            PayloadJson: payload, Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow)
        {
            PublicApiUnverifiedWhenQueued = unverified
        }, CancellationToken.None);
        await queue.UpdateStatusAsync(uuid, status);
        return (await queue.GetByUuidAsync(uuid))!;
    }

    private static string ReadFilePath(string payload)
        => JsonDocument.Parse(payload).RootElement.GetProperty("FilePath").GetString()!;

    private static IServiceProvider CreateServices(
        DownloadQueueRepository queue, DeezSpoTagSettingsService settings, string root)
    {
        var scheduler = new ImmediatePostDownloadScheduler();
        var services = new ServiceCollection()
            .AddSingleton(queue)
            .AddSingleton(settings)
            .AddSingleton(new DownloadCancellationRegistry())
            .AddSingleton<IDeezSpoTagListener>(new DeezSpoTagListener())
            .AddSingleton(new DownloadRetryScheduler(queue, settings, new NullActivityLogWriter(),
                new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry()))
            .AddSingleton<EngineFallbackCoordinator>(Uninitialized<EngineFallbackCoordinator>())
            .AddSingleton<IActivityLogWriter>(new NullActivityLogWriter())
            .AddSingleton<IDownloadTagSettingsResolver>(new ProfileTagSettingsResolver())
            .AddSingleton<IFolderConversionSettingsOverlay>(new NoopFolderConversionOverlay())
            .AddSingleton(new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance))
            .AddSingleton<IPostDownloadTaskScheduler>(scheduler)
            .AddSingleton(Uninitialized<LyricsService>())
            .AddSingleton<IHttpClientFactory>(new StubHttpClientFactory())
            .AddSingleton(new ImageDownloader(NullLogger<ImageDownloader>.Instance, new StubHttpClientFactory()))
            .AddSingleton(new AudioTagger(NullLogger<AudioTagger>.Instance, settings))
            .BuildServiceProvider();
        scheduler.Provider = services;
        _ = root;
        return services;
    }

    private static DownloadOrchestrationService CreateOrchestration(
        IConfiguration configuration, DownloadQueueRepository queue, DeezSpoTagSettingsService settings, string root)
    {
        var method = typeof(DownloadOrchestrationPendingMutationTest).GetMethod(
            "CreateOrchestration", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (DownloadOrchestrationService)method!.Invoke(null, [configuration, queue, settings, root])!;
    }

    private static async Task<TidalDownloadService> CreateTidalServiceAsync(
        string root, byte[] media, string trackId, List<string>? requests = null)
    {
        var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        await coordinator.EnsureSessionAsync("tidal", (_, _) => Task.FromResult(
            new SessionBootstrapResult(new SignedSession
            {
                InstallId = "fixture-install", SessionId = "fixture-session",
                SessionSecret = "fixture-secret", ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
            }, null)), CancellationToken.None);
        var registry = new FixtureTidalRegistry();
        var service = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(registry), new FixtureTokenProvider(), coordinator);
        var handler = new TidalFixtureHandler(media, trackId, requests);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(handler));
        return service;
    }

    private static async Task GenerateFlacAsync(string path)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "-v", "error", "-y", "-f", "lavfi", "-i",
                     "sine=frequency=440:duration=1", "-ar", "48000", "-sample_fmt", "s32",
                     "-bits_per_raw_sample", "24", "-c:a", "flac", path })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    private static T Uninitialized<T>() where T : class
        => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private interface ICapturingLog
    {
        string Messages { get; }
    }

    private sealed class CapturingLogger<T> : ILogger<T>, ICapturingLog
    {
        public StringBuilder Messages { get; } = new();
        string ICapturingLog.Messages => Messages.ToString();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => new Scope();
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.AppendLine(formatter(state, exception));
            if (exception is not null) Messages.AppendLine(exception.ToString());
        }
        private sealed class Scope : IDisposable { public void Dispose() { } }
    }

    private sealed class AcquisitionCounts
    {
        public int Tickets;
        public int Descriptors;
        public int Media;
        public List<string> Requests { get; } = new();
    }

    /// <summary>Answers one validated Qobuz identity and counts how many times it searched.</summary>
    private sealed class PreparedQobuzIdentityResolver(string qobuzId) : ITrackIdentityResolver
    {
        private int _calls;

        public int CallCount => _calls;

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = qobuzId,
                QobuzUrl = $"https://play.qobuz.com/track/{qobuzId}",
                Candidates =
                [
                    new PlatformIdentityCandidate(
                        "qobuz", qobuzId, $"https://play.qobuz.com/track/{qobuzId}", "qobuz-native", true)
                ]
            });
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string because, int timeoutMs = 20_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for {because}.");
    }

    private static async Task<AmazonDownloadService> CreateAmazonServiceAsync(
        string root, byte[] media, AcquisitionCounts counts)
    {
        var sessions = await SeededSessionsAsync("amazon");
        var service = new AmazonDownloadService(
            NullLogger<AmazonDownloadService>.Instance, new FixtureAmazonRegistry(), sessions);
        typeof(AmazonDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(new AcquisitionHandler(media, "amazon", counts)));
        return service;
    }

    private static async Task<QobuzDownloadService> CreateQobuzServiceAsync(
        string root, byte[] media, AcquisitionCounts counts)
    {
        var sessions = await SeededSessionsAsync("qobuz");
        var service = new QobuzDownloadService(
            NullLogger<QobuzDownloadService>.Instance,
            Options.Create(new QobuzApiConfig()),
            new FixtureQobuzCredentials(), sessions, new FixtureQobuzRegistry());
        var handler = new AcquisitionHandler(media, "qobuz", counts);
        typeof(QobuzDownloadService).GetField("_apiClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(handler));
        typeof(QobuzDownloadService).GetField("_downloadClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(handler));
        return service;
    }

    private static async Task<SignedSessionCoordinator> SeededSessionsAsync(string provider)
    {
        var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        var options = provider switch
        {
            "amazon" => new SessionClientOptions(
                "amazon", "Amazon", "amzn@2.3.12", "https://api.zarz.moe/v2/", "/dl/amazeamazeamaze", "amazeamazeamaze",
                SignedSessionContract.BuildBootstrapQuery, SignedSessionContract.ResolveVerificationUrl,
                SignedSessionContract.ExchangeGrantAsync, SignedSessionContract.RefreshPath),
            "qobuz" => new SessionClientOptions(
                "qobuz", "Qobuz", "qobuz-web@1.2.21", "https://api.zarz.moe/v2/", "/dl/qbz", "qbz",
                SignedSessionContract.BuildBootstrapQuery, SignedSessionContract.ResolveVerificationUrl,
                SignedSessionContract.ExchangeGrantAsync, SignedSessionContract.RefreshPath),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported seeded provider.")
        };
        await coordinator.RegisterScopeAsync(options, CancellationToken.None);
        await coordinator.EnsureSessionAsync(provider, (_, _) => Task.FromResult(
            new SessionBootstrapResult(new SignedSession
            {
                InstallId = "fixture-install", SessionId = "fixture-session",
                SessionSecret = "fixture-secret", ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
            }, null)), CancellationToken.None);
        return coordinator;
    }

    private sealed class AcquisitionHandler(byte[] media, string provider, AcquisitionCounts counts)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            counts.Requests.Add(request.RequestUri + "\n" + requestBody);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                counts.Tickets++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ticket\":\"fixture-ticket\"}", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith(provider == "amazon" ? "/dl/amazeamazeamaze" : "/dl/qbz", StringComparison.Ordinal))
            {
                counts.Descriptors++;
                var body = provider == "amazon"
                    ? "{\"audio\":{\"url\":\"https://audio.invalid/track.flac\",\"codec\":\"flac\"}}"
                    : "{\"url\":\"https://audio.invalid/track.flac\",\"bit_depth\":24,\"sampling_rate\":48000,\"quality_label\":\"6\"}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
            if (request.RequestUri.Host == "audio.invalid")
            {
                counts.Media++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(media)
                };
            }
            throw new InvalidOperationException($"Unexpected synthetic request: {request.RequestUri}");
        }
    }

    private sealed class FixtureAmazonRegistry : IAmazonPublicProviderRegistry
    {
        public Task<IReadOnlyList<AmazonPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AmazonPublicProvider>>([new AmazonPublicProvider(
                Id: "zarz-api", DisplayName: "zarz", Kind: "zarz-api",
                Endpoint: "https://api.zarz.moe/v2/dl/amazeamazeamaze", HealthEndpoint: null,
                HealthServiceKey: null, Enabled: true, Status: "online", LastCheckedAt: null,
                LastSuccessAt: null, FailureCategory: null, FailureMessage: null,
                ResponseTimeMs: null, CooldownUntil: null, RequiresVerification: true)]);
        public Task<IReadOnlyList<AmazonPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<AmazonPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<AmazonPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FixtureQobuzRegistry : IQobuzPublicProviderRegistry
    {
        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<QobuzPublicProvider>>([new QobuzPublicProvider(
                Id: "zarz-v2", DisplayName: "zarz-v2", Kind: "zarz-v2",
                Endpoint: "https://api.zarz.moe/v2/dl/qbz", Region: null, HealthEndpoint: null,
                HealthServiceKey: null, Enabled: true, Status: "online", LastCheckedAt: null,
                LastSuccessAt: null, FailureCategory: null, FailureMessage: null,
                ResponseTimeMs: null, CooldownUntil: null, RequiresVerification: true)]);
        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<QobuzPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FixtureQobuzCredentials : IQobuzCredentialProvider
    {
        public Task<QobuzOfficialCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException("Public  acquisition must not use personal credentials.");
    }

    private sealed class CombinedEnrichmentHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string TrackTitle { get; set; } = "EnhancedAcquired";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("itunes.apple.com", request.RequestUri!.Host);
            Requests++;
            var body = $$"""
                {"resultCount":1,"results":[{"wrapperType":"track","kind":"song","trackId":991001,
                "collectionId":991010,"artistId":991020,"trackName":"{{TrackTitle}}","artistName":"Fixture",
                "collectionName":"Fixture","primaryGenreName":"Jazz","trackTimeMillis":1000,
                "releaseDate":"2020-01-01T00:00:00Z","trackNumber":1,"trackCount":1,"discNumber":1,"discCount":1}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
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

    private sealed class ProfileTagSettingsResolver : IDownloadTagSettingsResolver
    {
        private static TagSettings Disabled() => new() { Cover = false, Lyrics = false, SyncedLyrics = false };
        public Task<TagSettings?> ResolveAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<TagSettings?>(Disabled());
        public Task<DownloadTagProfileSettings?> ResolveProfileAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadTagProfileSettings?>(new(Disabled(), "tidal", null, null));
    }

    private sealed class NoopFolderConversionOverlay : IFolderConversionSettingsOverlay
    {
        public Task ApplyAsync(DeezSpoTagSettings settings, long? destinationFolderId, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class OpenExecutionGate : IDownloadQueueExecutionGate
    {
        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(true, "open", string.Empty));
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HttpClientHandler());
    }

    private sealed class FixtureTidalRegistry : ITidalPublicProviderRegistry
    {
        private static readonly TidalPublicProvider Provider = new(
            "fixture-zarz", "zarz", "zarz", "https://api.zarz.moe/v2/dl/tid", null, null, true, "online",
            null, null, null, null, null, null, true,
            new TidalPublicProviderCapabilities(false, true, true, true, true));
        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TidalPublicProvider>>([Provider]);
        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<TidalPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<TidalPublicProvider?>(Provider);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FixtureTokenProvider : ITidalAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken) => Task.FromResult("fixture");
        public Task<string> GetCountryCodeAsync(CancellationToken cancellationToken) => Task.FromResult("US");
        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> ValidateCredentialsAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public void Invalidate() { }
    }

    private sealed class TidalFixtureHandler(byte[] media, string trackId, List<string>? requests = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests?.Add(request.RequestUri!.ToString());
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ticket":"fixture-ticket"}""", Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/dl/tid", StringComparison.Ordinal))
            {
                var manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    """{"mimeType":"audio/mp4","codecs":"flac","encryptionType":"NONE","urls":["https://audio.invalid/init.mp4"]}"""));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { manifest }),
                        Encoding.UTF8, "application/json")
                });
            }
            if (request.RequestUri.Host == "audio.invalid")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(media)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[]}""", Encoding.UTF8, "application/json")
            });
        }
    }
}
