using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class DownloadQueuePreResolutionRepositoryTest
{
    /// <summary>
    /// The pre-resolution window never contains the row that is currently acquiring: a
    /// running row is excluded by the window query itself, so background preparation cannot
    /// duplicate the audio worker's track.
    /// </summary>
    [Fact]
    public async Task PreResolutionWindow_ExcludesTheCurrentlyRunningRow()
    {
        await using var context = CreateContext();
        var current = CreateQueueItem("window-running", "qobuz", "{\"ResolutionStatus\":\"pending\"}");
        var upcoming = CreateQueueItem("window-queued", "qobuz", "{\"ResolutionStatus\":\"pending\"}");
        await context.QueueRepository.EnqueueAsync(current, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(upcoming, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(current.QueueUuid, "running", null, cancellationToken: CancellationToken.None);

        var window = await context.QueueRepository.GetPreResolutionWindowAsync(
            newestFirst: false, 25, CancellationToken.None);

        Assert.DoesNotContain(window, row => row.QueueUuid == current.QueueUuid);
        Assert.Contains(window, row => row.QueueUuid == upcoming.QueueUuid);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeezerResponseConfirmsOnlyPersistedQueueRowsBeforeMatching(bool persisted)
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("visible-before-match", "qobuz", "{\"ResolutionStatus\":\"pending\"}");
        if (persisted)
            await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var type = typeof(DeezSpoTag.Web.Controllers.Api.DeezerDownloadApiController);
        var controller = (Microsoft.AspNetCore.Mvc.ControllerBase)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        type.GetField("_queueRepository", fields)!.SetValue(controller, context.QueueRepository);
        type.GetField("_logger", fields)!.SetValue(controller,
            NullLogger<DeezSpoTag.Web.Controllers.Api.DeezerDownloadApiController>.Instance);
        var accumulatorType = type.GetNestedType("AddWithSettingsAccumulator", System.Reflection.BindingFlags.NonPublic)!;
        var accumulator = Activator.CreateInstance(accumulatorType, nonPublic: true)!;
        ((List<string>)accumulatorType.GetProperty("Queued")!.GetValue(accumulator)!).Add(item.QueueUuid);
        var result = await (Task<Microsoft.AspNetCore.Mvc.IActionResult>)type.GetMethod("BuildAddWithSettingsResultAsync", fields)!
            .Invoke(controller, [Array.Empty<string>(), accumulator, CancellationToken.None])!;
        var response = Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(result);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(response.Value);
        Assert.Equal(persisted ? 200 : 400, response.StatusCode);
        Assert.Equal(persisted, body.GetProperty("success").GetBoolean());
        Assert.False(body.TryGetProperty("deferred", out _));
        if (persisted)
        {
            Assert.Equal(item.QueueUuid, body.GetProperty("downloadId").GetString());
            Assert.Equal(1, body.GetProperty("downloadIds").GetArrayLength());
            var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Equal("queued", stored!.Status);
            Assert.Contains("pending", stored.PayloadJson!, StringComparison.Ordinal);
        }
        else
            Assert.False(body.TryGetProperty("downloadId", out _));
    }

    [Fact]
    public async Task TryUpdateQueuedPayloadIfCurrentAsync_UpdatesPayloadAndEngineWhenPayloadMatches()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("queue-1", "deezer", "{\"SourceUrl\":\"old\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var updated = await context.QueueRepository.TryUpdateQueuedPayloadIfCurrentAsync(
            item.QueueUuid,
            item.PayloadJson,
            "{\"SourceUrl\":\"https://play.qobuz.com/track/123\"}",
            "qobuz",
            cancellationToken: CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(updated);
        Assert.NotNull(stored);
        Assert.Equal("qobuz", stored!.Engine);
        Assert.Contains("qobuz", stored.PayloadJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryUpdateQueuedPayloadIfCurrentAsync_RejectsStalePayload()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("queue-2", "deezer", "{\"SourceUrl\":\"old\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var updated = await context.QueueRepository.TryUpdateQueuedPayloadIfCurrentAsync(
            item.QueueUuid,
            "{\"SourceUrl\":\"different\"}",
            "{\"SourceUrl\":\"new\"}",
            "qobuz",
            cancellationToken: CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.False(updated);
        Assert.NotNull(stored);
        Assert.Equal("deezer", stored!.Engine);
        Assert.Equal(item.PayloadJson, stored.PayloadJson);
    }

    [Fact]
    public async Task TryUpdateQueuedPayloadIfCurrentAsync_UpdatesRunningItemDuringActiveResolution()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("queue-3", "deezer", "{\"SourceUrl\":\"old\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        _ = await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None);

        var updated = await context.QueueRepository.TryUpdateQueuedPayloadIfCurrentAsync(
            item.QueueUuid,
            item.PayloadJson,
            "{\"SourceUrl\":\"new\"}",
            "qobuz",
            cancellationToken: CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(updated);
        Assert.NotNull(stored);
        Assert.Equal("running", stored!.Status);
        Assert.Equal("qobuz", stored.Engine);
        Assert.Contains("new", stored.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DequeueNextAnyAsync_DoesNotClaimPreResolutionItem()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("queue-resolving", "qobuz", "{\"ResolutionStatus\":\"resolving\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        var claimed = await context.QueueRepository.TryUpdateQueuedPayloadIfCurrentAsync(
            item.QueueUuid,
            item.PayloadJson,
            item.PayloadJson!,
            status: "resolving",
            cancellationToken: CancellationToken.None);

        var dequeued = await context.QueueRepository.DequeueNextAnyAsync(
            newestFirst: false,
            CancellationToken.None);

        Assert.True(claimed);
        Assert.Null(dequeued);
    }

    [Fact]
    public async Task TryUpdateQueuedIdentityIfCurrentAsync_PersistsResolvedIdentityColumns()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("queue-identity", "qobuz", "{\"ResolutionStatus\":\"resolving\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        var resolvedPayload = """
            {
              "Engine":"qobuz",
              "Title":"Sahani",
              "Artist":"Davy Waweru, Muthoka",
              "Isrc":"QT3F22565438",
              "DeezerId":"359542303",
              "SpotifyId":"spotify-track",
              "AppleId":"apple-track",
              "QobuzId":"123456",
              "TidalId":"654321",
              "AmazonId":"B0ABC12345",
              "DurationSeconds":205,
              "DestinationFolderId":1,
              "ContentType":"stereo"
            }
            """;
        var identity = item with
        {
            Engine = "qobuz",
            TrackTitle = "Sahani",
            ArtistName = "Davy Waweru, Muthoka",
            Isrc = "QT3F22565438",
            DeezerTrackId = "359542303",
            SpotifyTrackId = "spotify-track",
            AppleTrackId = "apple-track",
            QobuzTrackId = "123456",
            TidalTrackId = "654321",
            AmazonTrackId = "B0ABC12345",
            DurationMs = 205000,
            DestinationFolderId = 1,
            ContentType = "stereo",
            PayloadJson = resolvedPayload
        };

        var updated = await context.QueueRepository.TryUpdateQueuedIdentityIfCurrentAsync(
            identity,
            item.PayloadJson,
            status: "queued",
            error: null,
            cancellationToken: CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(updated);
        Assert.NotNull(stored);
        Assert.Equal("QT3F22565438", stored!.Isrc);
        Assert.Equal("359542303", stored.DeezerTrackId);
        Assert.Equal("spotify-track", stored.SpotifyTrackId);
        Assert.Equal("apple-track", stored.AppleTrackId);
        Assert.Equal("123456", stored.QobuzTrackId);
        Assert.Equal("654321", stored.TidalTrackId);
        Assert.Equal("B0ABC12345", stored.AmazonTrackId);
        Assert.Equal(205000, stored.DurationMs);
        Assert.Equal(1, stored.DestinationFolderId);
    }

    [Fact]
    public async Task EnsureSchemaAsync_BackfillsMissingIdentityColumnsFromPayload()
    {
        await using var context = CreateContext();
        var payloadJson = """
            {
              "Title":"Sahani",
              "Artist":"Davy Waweru, Muthoka",
              "Isrc":"QT3F22565438",
              "DeezerId":"359542303",
              "SpotifyId":"spotify-track",
              "AppleId":"apple-track",
              "QobuzId":"123456",
              "TidalId":"654321",
              "AmazonId":"B0ABC12345",
              "DurationSeconds":205,
              "DestinationFolderId":1,
              "ContentType":"stereo"
            }
            """;
        var item = CreateQueueItem("queue-backfill", "qobuz", payloadJson) with
        {
            TrackTitle = "Sahani",
            ArtistName = "Davy Waweru, Muthoka",
            DurationMs = null,
            DestinationFolderId = null,
            ContentType = null
        };
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var freshRepository = BuildRepository(context.TempRoot, context.QueueDbPath);
        var stored = await freshRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.NotNull(stored);
        Assert.Equal("QT3F22565438", stored!.Isrc);
        Assert.Equal("359542303", stored.DeezerTrackId);
        Assert.Equal("spotify-track", stored.SpotifyTrackId);
        Assert.Equal("apple-track", stored.AppleTrackId);
        Assert.Equal("123456", stored.QobuzTrackId);
        Assert.Equal("654321", stored.TidalTrackId);
        Assert.Equal("B0ABC12345", stored.AmazonTrackId);
        Assert.Equal(205000, stored.DurationMs);
        Assert.Equal(1, stored.DestinationFolderId);
        Assert.Equal("stereo", stored.ContentType);
    }

    private static TestContext CreateContext()
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-preresolution-repository-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(Path.Join(tempRoot, "deezspotag"));
        var queueDbPath = Path.Join(tempRoot, "queue.db");

        var queueRepository = BuildRepository(tempRoot, queueDbPath);
        return new TestContext(tempRoot, queueDbPath, queueRepository);
    }

    private static DownloadQueueRepository BuildRepository(string tempRoot, string queueDbPath)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={queueDbPath}",
                ["DataDirectory"] = tempRoot
            })
            .Build();

        return new DownloadQueueRepository(config, NullLogger<DownloadQueueRepository>.Instance);
    }

    [Fact]
    public async Task ExpectedNegativePersistsUnavailableAcrossRestart()
    {
        await using var context = CreateContext();
        using var configScope = new TestConfigRootScope(context.TempRoot);
        var steps = new[]
        {
            ("step-0", "qobuz", "7"), ("step-1", "tidal", "HI_RES"), ("step-2", "amazon", "ULTRA_HD_FLAC"),
            ("step-3", "qobuz", "6"), ("step-4", "tidal", "LOSSLESS"), ("step-5", "amazon", "HD_FLAC")
        };
        var payload = new JsonObject
        {
            ["FallbackPlan"] = System.Text.Json.JsonSerializer.SerializeToNode(steps.Select(step =>
                new FallbackPlanStep(step.Item1, step.Item2, step.Item3, Array.Empty<string>(), "isrc"))),
            ["RetryGeneration"] = 10
        };

        // No history is hand-written here: the real saved-plan resolver must derive every
        // conclusive step answer from the matrix's typed CompletedEmpty candidates.
        var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        SetPrivateField(service, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        SetPrivateField(service, "_trackIdentityResolver", new CompletedEmptyMatrixResolver());
        SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
        var queuedResolver = new DownloadIntentQueuedPayloadResolver(service);

        var item = CreateQueueItem("expected-negative", "qobuz", payload.ToJsonString());
        var resolution = await queuedResolver.ResolveAsync(item, CancellationToken.None);
        Assert.Equal("unavailable", resolution.Item.Status);
        var resolved = QueuePreResolutionPayload.ParseOrEmpty(resolution.Item.PayloadJson);
        var attempts = System.Text.Json.JsonSerializer.Deserialize<List<FallbackAttempt>>(
            resolved["FallbackHistory"]!.ToJsonString())!;
        Assert.Equal(steps.Length, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal(10, attempt.Generation));
        Assert.All(attempts, attempt => Assert.Equal("unavailable", attempt.ErrorClass));
        // Lookup-stage attribution is additive and survives persistence: it must never be
        // mistaken for the acquisition stage of a known recording whose download failed.
        Assert.All(attempts, attempt => Assert.Equal(FallbackFailureClassifier.LookupStage, attempt.FailureStage));
        Assert.Equal("unavailable", Classify(resolved));

        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.UpdatePayloadAndEngineAsync(
            item.QueueUuid, resolution.Item.Engine, RequirePayloadJson(resolution.Item), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            item.QueueUuid, resolution.Item.Status, resolution.Error, cancellationToken: CancellationToken.None);

        var restarted = BuildRepository(context.TempRoot, context.QueueDbPath);
        var reloaded = await restarted.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal("unavailable", Classify(QueuePreResolutionPayload.ParseOrEmpty(reloaded!.PayloadJson)));
        AssertActivitiesUnavailable(reloaded);

        // One current-generation unanswered step must still flip the persisted row to Failed.
        var unresolved = QueuePreResolutionPayload.ParseOrEmpty(reloaded.PayloadJson);
        var entries = System.Text.Json.JsonSerializer.Deserialize<List<FallbackAttempt>>(unresolved["FallbackHistory"]!.ToJsonString())!;
        entries[2] = entries[2] with { ErrorClass = "identity_unresolved" };
        unresolved["FallbackHistory"] = System.Text.Json.JsonSerializer.SerializeToNode(entries);
        Assert.Equal("failed", Classify(unresolved));
    }

    /// <summary>
    /// Section 9F: the tail of the chain must be driven by a REAL provider HTTP response and
    /// the real matrix, not by a hand-built CompletedEmpty candidate. A native fake-HTTP Deezer
    /// empty answer goes through the production parser, validator, TrackIdentityResolver,
    /// saved-plan resolver, SQLite, a reopened repository, and the Activities payload. Flipping
    /// one current step to an unanswered lookup must then produce Failed, not Unavailable.
    /// </summary>
    [Fact]
    public async Task NativeFakeHttpMatrix_PersistsUnavailableAcrossRestartAndReachesActivities()
    {
        await using var context = CreateContext();
        using var configScope = new TestConfigRootScope(context.TempRoot);
        var steps = new[]
        {
            ("step-0", "deezer", "9"), ("step-1", "deezer", "27")
        };
        var payload = new JsonObject
        {
            ["FallbackPlan"] = System.Text.Json.JsonSerializer.SerializeToNode(steps.Select(step =>
                new FallbackPlanStep(step.Item1, step.Item2, step.Item3, Array.Empty<string>(), "isrc"))),
            ["RetryGeneration"] = 7,
            ["Title"] = "Unrelated Song",
            ["Artist"] = "Unrelated Artist",
            ["Isrc"] = "USZZZ9999999",
            ["DurationMs"] = 180000
        };

        var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        SetPrivateField(service, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        SetPrivateField(service, "_trackIdentityResolver", BuildNativeHttpDeezerMatrix(false));
        SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
        var queuedResolver = new DownloadIntentQueuedPayloadResolver(service);

        var item = CreateQueueItem("native-http-negative", "deezer", payload.ToJsonString());
        var resolution = await queuedResolver.ResolveAsync(item, CancellationToken.None);
        Assert.Equal("unavailable", resolution.Item.Status);

        var resolved = QueuePreResolutionPayload.ParseOrEmpty(resolution.Item.PayloadJson);
        var attempts = System.Text.Json.JsonSerializer.Deserialize<List<FallbackAttempt>>(
            resolved["FallbackHistory"]!.ToJsonString())!;
        Assert.Equal(steps.Length, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal(7, attempt.Generation);
            Assert.Equal("unavailable", attempt.ErrorClass);
        });
        // The matrix really ran: every attempt carries native per-route evidence.
        Assert.All(attempts, attempt => Assert.NotEmpty(attempt.LookupEvidence ?? []));

        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.UpdatePayloadAndEngineAsync(
            item.QueueUuid, resolution.Item.Engine, RequirePayloadJson(resolution.Item), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            item.QueueUuid, resolution.Item.Status, resolution.Error, cancellationToken: CancellationToken.None);

        var restarted = BuildRepository(context.TempRoot, context.QueueDbPath);
        var reloaded = await restarted.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal("unavailable", Classify(QueuePreResolutionPayload.ParseOrEmpty(reloaded!.PayloadJson)));
        AssertActivitiesUnavailable(reloaded);

        // Flip exactly one required NATIVE response (the ISRC read) to a 500 and replay the
        // whole path on a new item. No history is hand-edited: the resolver must derive Failed
        // from the provider's answer, then SQLite/restart must preserve it.
        var failingService = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        SetPrivateField(failingService, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        SetPrivateField(failingService, "_trackIdentityResolver", BuildNativeHttpDeezerMatrix(true));
        SetPrivateField(failingService, "_logger", NullLogger<DownloadIntentService>.Instance);
        var failingPayload = (JsonObject)payload.DeepClone();
        var failingItem = CreateQueueItem("native-http-failed-step", "deezer", failingPayload.ToJsonString());
        var failedResolution = await new DownloadIntentQueuedPayloadResolver(failingService)
            .ResolveAsync(failingItem, CancellationToken.None);
        Assert.Equal("failed", failedResolution.Item.Status);

        await context.QueueRepository.EnqueueAsync(failingItem, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.UpdatePayloadAndEngineAsync(
            failingItem.QueueUuid, failedResolution.Item.Engine, RequirePayloadJson(failedResolution.Item), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            failingItem.QueueUuid, failedResolution.Item.Status, failedResolution.Error, cancellationToken: CancellationToken.None);
        var restartedFailed = BuildRepository(context.TempRoot, context.QueueDbPath);
        var failedReloaded = await restartedFailed.GetByUuidAsync(failingItem.QueueUuid, CancellationToken.None);
        Assert.NotNull(failedReloaded);
        Assert.Equal("failed", Classify(QueuePreResolutionPayload.ParseOrEmpty(failedReloaded!.PayloadJson)));
        var failedPayload = (Dictionary<string, object>)typeof(DeezSpoTag.Web.Controllers.ActivitiesController)
            .GetMethod("BuildQueuePayload", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [failedReloaded, new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", failedPayload["displayOutcome"]);
    }

    /// <summary>
    /// Real Deezer native HTTP (fake handler), real parser and real matrix — no fabricated
    /// CompletedEmpty candidate. Mirrors SixProviderMatrixTest's native Deezer adapter.
    /// </summary>
    private static TrackIdentityResolver BuildNativeHttpDeezerMatrix(bool failIsrcRoute)
    {
        var session = new DeezerSessionManager(NullLogger<DeezerSessionManager>.Instance,
            () => null, () => new NativeEmptyDeezerHandler(failIsrcRoute));
        var client = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(NullLogger<AuthenticatedDeezerService>.Instance,
            client, new NativeEmptyLoginStorage());
        return new TrackIdentityResolver(null!, null!, null!, null!, null!, null!, auth, client, null,
            NullLogger<TrackIdentityResolver>.Instance);
    }

    private sealed class NativeEmptyDeezerHandler(bool failIsrcRoute) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (failIsrcRoute && request.RequestUri!.AbsolutePath.Contains("isrc:", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{\"error\":{\"code\":500,\"message\":\"upstream failure\"}}")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}")
            });
        }
    }

    private sealed class NativeEmptyLoginStorage : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(null);
        public Task SaveLoginCredentialsAsync(LoginData data) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private static void SetPrivateField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void AssertActivitiesUnavailable(DownloadQueueItem item)
    {
        var method = typeof(DeezSpoTag.Web.Controllers.ActivitiesController)
            .GetMethod("BuildQueuePayload", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var payload = (Dictionary<string, object>)method!.Invoke(
            null, [item, new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("unavailable", payload["status"]);
        Assert.True(payload.ContainsKey("failureMessage"));
        Assert.Contains(payload["failureMessage"]!.ToString(), new[]
        {
            "Unavailable among the enabled services", "Quality unavailable", "Session verification needed"
        });
    }

    private sealed class CompletedEmptyMatrixResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken ct)
        {
            var platforms = new[] { "qobuz", "tidal", "amazon", "deezer", "apple", "spotify" };
            var candidates = platforms.Select(platform => new PlatformIdentityCandidate(
                platform, null, null, "central", false, $"{platform}-unresolved",
                LookupStatus: EngineLookupStatus.CompletedEmpty)).ToArray();
            return Task.FromResult(TrackIdentityResolution.Empty(request) with { Candidates = candidates });
        }
    }

    public static IEnumerable<object[]> FrozenCohort()
        // Afro has a single Deezer step with an already-accepted identity; its one-step
        // regional restriction is covered by its own existing regression, not by a
        // uniform all-steps-negative walk.
        => MatrixReliabilityCohortFixture.Items
            .Where(item => !string.Equals(item.QueueUuid, "afro", StringComparison.Ordinal))
            .Select(item => new object[] { item });

    [Theory]
    [MemberData(nameof(FrozenCohort))]
    public async Task FrozenCohort_CompleteNegativesPersistUnavailableAcrossRestart(
        MatrixReliabilityCohortFixture.Item cohortItem)
    {
        await using var context = CreateContext();
        using var configScope = new TestConfigRootScope(context.TempRoot);
        var steps = cohortItem.SavedPlan
            .Select((step, index) => (StepId: $"step-{index}", step.Engine, step.Quality))
            .ToArray();
        var payload = new JsonObject
        {
            ["FallbackPlan"] = System.Text.Json.JsonSerializer.SerializeToNode(steps.Select(step =>
                new FallbackPlanStep(step.StepId, step.Engine, step.Quality, Array.Empty<string>(), "isrc"))),
            ["RetryGeneration"] = 10,
            ["Isrc"] = cohortItem.Isrc,
            ["DeezerId"] = cohortItem.DeezerId,
            ["AppleId"] = cohortItem.AppleId,
            ["SpotifyId"] = cohortItem.SpotifyId
        };

        var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        SetPrivateField(service, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        SetPrivateField(service, "_trackIdentityResolver", new CompletedEmptyMatrixResolver());
        SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
        var queuedResolver = new DownloadIntentQueuedPayloadResolver(service);
        var item = CreateQueueItem(cohortItem.QueueUuid, cohortItem.SavedPlan[0].Engine, payload.ToJsonString());
        var resolution = await queuedResolver.ResolveAsync(item, CancellationToken.None);

        Assert.Equal("unavailable", resolution.Item.Status);
        var resolved = QueuePreResolutionPayload.ParseOrEmpty(resolution.Item.PayloadJson);
        var attempts = System.Text.Json.JsonSerializer.Deserialize<List<FallbackAttempt>>(
            resolved["FallbackHistory"]!.ToJsonString())!;
        Assert.Equal(steps.Length, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal("unavailable", attempt.ErrorClass));

        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.UpdatePayloadAndEngineAsync(
            item.QueueUuid, resolution.Item.Engine, RequirePayloadJson(resolution.Item), CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            item.QueueUuid, resolution.Item.Status, resolution.Error, cancellationToken: CancellationToken.None);

        var restarted = BuildRepository(context.TempRoot, context.QueueDbPath);
        var reloaded = await restarted.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal("unavailable", Classify(QueuePreResolutionPayload.ParseOrEmpty(reloaded!.PayloadJson)));
        AssertActivitiesUnavailable(reloaded);

        // One unanswered current step must flip the frozen cohort row back to Failed.
        var unresolved = QueuePreResolutionPayload.ParseOrEmpty(reloaded.PayloadJson);
        var entries = System.Text.Json.JsonSerializer.Deserialize<List<FallbackAttempt>>(
            unresolved["FallbackHistory"]!.ToJsonString())!;
        entries[0] = entries[0] with { ErrorClass = "identity_unresolved" };
        unresolved["FallbackHistory"] = System.Text.Json.JsonSerializer.SerializeToNode(entries);
        Assert.Equal("failed", Classify(unresolved));
    }

    private static string RequirePayloadJson(DownloadQueueItem item)
        => item.PayloadJson
            ?? throw new InvalidOperationException($"Queue item '{item.QueueUuid}' did not produce payload JSON.");

    private static string Classify(System.Text.Json.Nodes.JsonObject payload)
    {
        var method = typeof(DeezSpoTag.Web.Services.DownloadIntentQueuedPayloadResolver)
            .GetMethod("ResolveResolutionFailureStatus", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        return (string)method!.Invoke(null, [payload, "no enabled source can deliver this recording"])!;
    }

    private static DownloadQueueItem CreateQueueItem(string queueUuid, string engine, string payloadJson)
        => new(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: engine,
            ArtistName: "Artist",
            TrackTitle: queueUuid,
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
            DurationMs: 180000,
            DestinationFolderId: null,
            QualityRank: 50,
            QueueOrder: null,
            ContentType: "stereo",
            Status: "queued",
            PayloadJson: payloadJson,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    // ---------------------------------------------------------------- matrix preparation merge

    private static MatrixPreparationProgress PreparationProgress(
        string qobuzId = "473014411",
        string spotifyId = "3222ZMAYBORbIrPBhc5uoT",
        string? stage = null)
        => new(
            Resolution: TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
                "deezer", "https://www.deezer.com/track/4456225102", "Si Ni Mbegu", "Sailors 254",
                "Si Ni Mbegu", "USA2P2699533", 168000,
                SpotifyId: "3222ZMAYBORbIrPBhc5uoT", DeezerId: "4456225102"))
                with
                {
                    QobuzId = qobuzId,
                    QobuzUrl = string.IsNullOrWhiteSpace(qobuzId) ? null : $"https://play.qobuz.com/track/{qobuzId}",
                    SpotifyId = spotifyId
                },
            MatrixOutcomes: [new MatrixPlatformOutcome("qobuz", MatrixPlatformOutcome.Resolved)],
            Stage: stage);

    [Fact]
    public async Task MergeMatrixPreparationAsync_AppliesIdentityStageAndEvidence()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("prep-valid",
            "qobuz",
            "{\"RecordingStatus\":\"pending\",\"RecordingRevision\":\"rev-a\",\"SpotifyId\":\"3222ZMAYBORbIrPBhc5uoT\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
            item.QueueUuid, "rev-a", PreparationProgress(stage: QueuePreResolutionPayload.OriginalPassComplete),
            CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(applied);
        Assert.NotNull(stored);
        Assert.Equal("473014411", stored!.QobuzTrackId);
        Assert.Equal("queued", stored.Status);
        Assert.Equal("qobuz", stored.Engine);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(stored.PayloadJson);
        Assert.Equal("473014411", payload["QobuzId"]?.ToString());
        Assert.Equal(QueuePreResolutionPayload.OriginalPassComplete, QueuePreResolutionPayload.ReadPreparationStage(payload));
        Assert.Equal("rev-a", QueuePreResolutionPayload.ReadRecordingRevision(payload));
        Assert.Contains(QueuePreResolutionPayload.ReadMatrixOutcomes(payload),
            outcome => outcome.Platform == "qobuz" && outcome.Status == MatrixPlatformOutcome.Resolved);
    }

    [Fact]
    public async Task MergeMatrixPreparationAsync_RejectsStaleRecordingRevision()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("prep-stale", "qobuz",
            "{\"RecordingRevision\":\"rev-current\",\"ResolutionStatus\":\"pending\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
            item.QueueUuid, "rev-outdated", PreparationProgress(), CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.False(applied);
        Assert.Equal(item.PayloadJson, stored!.PayloadJson);
        Assert.Null(stored.QobuzTrackId);
    }

    [Fact]
    public async Task MergeMatrixPreparationAsync_RejectsCanceledAndTerminalConsumers()
    {
        await using var context = CreateContext();
        foreach (var (suffix, status) in new[] { ("canceled", "canceled"), ("completed", "completed"), ("failed", "failed"), ("unavailable", "unavailable") })
        {
            var item = CreateQueueItem("prep-terminal-" + suffix, "qobuz",
                "{\"RecordingRevision\":\"rev-" + suffix + "\",\"ResolutionStatus\":\"pending\"}");
            await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
            await context.QueueRepository.UpdateStatusAsync(item.QueueUuid, status, "test", cancellationToken: CancellationToken.None);

            var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
                item.QueueUuid, "rev-" + suffix, PreparationProgress(), CancellationToken.None);
            var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

            Assert.False(applied);
            Assert.Equal(status, stored!.Status);
            Assert.Null(stored.QobuzTrackId);
        }
    }

    [Fact]
    public async Task MergeMatrixPreparationAsync_RetainsConcurrentAcquisitionState()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("prep-concurrent", "qobuz",
            "{\"RecordingRevision\":\"rev-live\",\"ResolutionStatus\":\"resolved\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        _ = await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None);

        const string acquisitionPayload = """
            {
              "RecordingRevision":"rev-live",
              "ResolutionStatus":"resolved",
              "AcquisitionStage":"downloading_audio",
              "AcquiredAudioPath":"/tmp/staging/track.part",
              "AcquisitionProvider":"qobuz",
              "Progress":42.5,
              "ErrorMessage":"provider still working",
              "DisplayCoverUrl":"https://cdn.example/cover.jpg",
              "DisplayCoverIdentityKey":"isrc:USA2P2699533",
              "FallbackHistory":[{"StepId":"step-0","Status":"failed","ErrorClass":"provider_transient"}]
            }
            """;
        await context.QueueRepository.UpdatePayloadAndEngineAsync(
            item.QueueUuid, "qobuz", acquisitionPayload, CancellationToken.None);

        var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
            item.QueueUuid, "rev-live", PreparationProgress(), CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(applied);
        Assert.Equal("running", stored!.Status);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(stored.PayloadJson);
        Assert.Equal("downloading_audio", payload["AcquisitionStage"]?.ToString());
        Assert.Equal("/tmp/staging/track.part", payload["AcquiredAudioPath"]?.ToString());
        Assert.Equal("https://cdn.example/cover.jpg", payload["DisplayCoverUrl"]?.ToString());
        Assert.Equal("isrc:USA2P2699533", payload["DisplayCoverIdentityKey"]?.ToString());
        Assert.Single(payload["FallbackHistory"]!.AsArray());
        Assert.Equal("473014411", payload["QobuzId"]?.ToString());
        Assert.Equal(42.5, payload["Progress"]!.GetValue<double>());
    }

    [Fact]
    public async Task MergeMatrixPreparationAsync_PreservesExistingIdsAndCase()
    {
        await using var context = CreateContext();
        const string existingSpotify = "3222ZMAYBORbIrPBhc5uoT";
        var item = CreateQueueItem("prep-case", "qobuz",
            "{\"RecordingRevision\":\"rev-case\",\"SpotifyId\":\"" + existingSpotify + "\",\"QobuzId\":\"111111\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
            item.QueueUuid, "rev-case",
            PreparationProgress(qobuzId: "999999", spotifyId: "lowercase-replacement"),
            CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(applied);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(stored!.PayloadJson);
        Assert.Equal(existingSpotify, payload["SpotifyId"]?.ToString());
        Assert.Equal("111111", payload["QobuzId"]?.ToString());
        Assert.Equal("111111", stored.QobuzTrackId);
    }

    [Fact]
    public async Task MergeMatrixPreparationAsync_BindsLegacyCamelCaseIdentitiesToColumns()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("prep-camel", "qobuz",
            "{\"RecordingRevision\":\"rev-camel\",\"qobuzId\":\"888888\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
            item.QueueUuid, "rev-camel", PreparationProgress(qobuzId: ""), CancellationToken.None);
        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.True(applied);
        // The payload only had the legacy camel spelling; the identity column must agree with it.
        Assert.Equal("888888", stored!.QobuzTrackId);
        Assert.Equal("888888",
            QueuePreResolutionPayload.ParseOrEmpty(stored.PayloadJson)["qobuzId"]?.ToString());
    }

    [Fact]
    public async Task FallbackSeedReservation_SecondSameGenerationClaimIsRejectedAndReleaseRestores()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("seed-reserve", "qobuz", "{\"ResolutionStatus\":\"pending\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        Assert.True(await context.QueueRepository.TryClaimFallbackSeedReservationAsync(
            item.QueueUuid, 2, CancellationToken.None));
        // A second consumer for the same generation cannot also claim the slot.
        Assert.False(await context.QueueRepository.TryClaimFallbackSeedReservationAsync(
            item.QueueUuid, 2, CancellationToken.None));
        // A different generation replaces the stale claim.
        Assert.True(await context.QueueRepository.TryClaimFallbackSeedReservationAsync(
            item.QueueUuid, 3, CancellationToken.None));

        var stored = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        Assert.Equal(3, QueuePreResolutionPayload
            .ReadFallbackSeedReservation(QueuePreResolutionPayload.ParseOrEmpty(stored!.PayloadJson))!.Generation);

        // An operational failure releases the claim; the slot is searchable again.
        Assert.True(await context.QueueRepository.ReleaseFallbackSeedReservationAsync(
            item.QueueUuid, 3, CancellationToken.None));
        Assert.True(await context.QueueRepository.TryClaimFallbackSeedReservationAsync(
            item.QueueUuid, 3, CancellationToken.None));
    }

    [Fact]
    public async Task FallbackSeedReservation_TerminalRowsAreNeverClaimed()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("seed-reserve-terminal", "qobuz", "{\"ResolutionStatus\":\"pending\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(item.QueueUuid, "canceled", "test", cancellationToken: CancellationToken.None);

        Assert.False(await context.QueueRepository.TryClaimFallbackSeedReservationAsync(
            item.QueueUuid, 2, CancellationToken.None));
    }

    [Fact]
    public async Task MergeMatrixPreparationAsync_PartialResultsSurviveReopen()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("prep-reopen", "qobuz", "{\"RecordingRevision\":\"rev-reopen\"}");
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        Assert.True(await context.QueueRepository.MergeMatrixPreparationAsync(
            item.QueueUuid, "rev-reopen", PreparationProgress(stage: QueuePreResolutionPayload.MetadataRecoveryComplete),
            CancellationToken.None));

        var reopened = BuildRepository(context.TempRoot, context.QueueDbPath);
        var stored = await reopened.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(stored!.PayloadJson);
        Assert.Equal("473014411", payload["QobuzId"]?.ToString());
        Assert.Equal(QueuePreResolutionPayload.MetadataRecoveryComplete, QueuePreResolutionPayload.ReadPreparationStage(payload));
        Assert.Contains(QueuePreResolutionPayload.ReadMatrixOutcomes(payload),
            outcome => outcome.Platform == "qobuz" && outcome.Status == MatrixPlatformOutcome.Resolved);
    }

    private sealed class TestContext : IAsyncDisposable
    {
        public TestContext(string tempRoot, string queueDbPath, DownloadQueueRepository queueRepository)
        {
            TempRoot = tempRoot;
            QueueDbPath = queueDbPath;
            QueueRepository = queueRepository;
        }

        public string TempRoot { get; }
        public string QueueDbPath { get; }
        public DownloadQueueRepository QueueRepository { get; }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (Directory.Exists(TempRoot))
                {
                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup.
            }

            return ValueTask.CompletedTask;
        }
    }
}
