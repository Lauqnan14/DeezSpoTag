using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Utils;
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
public sealed class DownloadIntentFallbackParityTest
{
    [Theory]
    [InlineData(EngineLookupStatus.CompletedEmpty)]
    [InlineData(EngineLookupStatus.CompletedQualityUnavailable)]
    public void PreparationRetainsDefinitiveNegativeRouteAndCandidateEvidence(EngineLookupStatus status)
    {
        var routes = new[]
        {
            new LookupRouteEvidence("tidal:isrc", true, true, true,
                Candidates: [new LookupCandidateEvidence("tidal:isrc", "wrong-track",
                    LookupCandidateDisposition.DefinitivelyDifferent, "version_mismatch")])
        };
        var request = new TrackIdentityResolutionRequest("deezer", null, "Tena", "Darassa",
            "Tena", "ZA56E2641472", 155000, DeezerId: "4386610211", TargetPlatforms: ["tidal"]);
        var resolution = TrackIdentityResolution.Empty(request) with
        {
            Candidates = [new PlatformIdentityCandidate("tidal", null, null, "tidal-native", false,
                LookupStatus: status, LookupEvidence: routes)]
        };
        var source = new QueueIdentityPreparationRequestSource();
        var progress = source.ToPreparationProgress(resolution, null);
        var payload = new JsonObject();
        QueuePreResolutionPayload.ApplyMatrixPreparation(payload, progress, DateTimeOffset.UtcNow);
        var saved = QueuePreResolutionPayload.ReadMatrixOutcome(payload, "tidal");
        Assert.NotNull(saved);
        var route = Assert.Single(saved!.LookupEvidence!);
        Assert.Equal("tidal:isrc", route.RouteKey);
        Assert.True(route.Completed);
        Assert.True(route.Exhausted);
        Assert.Equal("version_mismatch", Assert.Single(route.Candidates!).Reason);
    }

    [Fact]
    public async Task SavedMultiQualitySecondary_ResolvesSelectedTidalAtmosWithoutEnablingStereoLadderQuality()
    {
        var root = Path.Join(Path.GetTempPath(), "secondary-atmos-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new CountingCrossPlatformMatrixResolver());
            var settings = new DeezSpoTagSettings
            {
                MultiQuality = new MultiQualityDownloadSettings
                {
                    Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal",
                    AtmosFallbackEnabled = false
                },
                DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
            };
            settings.DownloadEngineOrder.Enabled = true;
            foreach (var engine in settings.DownloadEngineOrder.Engines)
            {
                engine.Enabled = engine.Engine == "tidal";
                foreach (var quality in engine.Qualities)
                    quality.Enabled = quality.Quality != "DOLBY_ATMOS";
            }

            var sources = DownloadSourceOrder.ResolveMultiQualitySecondaryAtmosSources(settings, "tidal");
            Assert.Equal(["tidal|DOLBY_ATMOS"], sources);
            var intent = CreateUnresolvedIntent();
            intent.TidalId = "557456519";
            var payload = new JsonObject
            {
                ["multiQualityAtmosSecondary"] = true,
                ["contentType"] = "atmos",
                ["qualityBucket"] = "atmos",
                ["autoIndex"] = 0,
                ["sourceSettingsSnapshot"] = System.Text.Json.JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(settings))
            };
            var plan = new List<FallbackPlanStep> { new("atmos-0", "tidal", "DOLBY_ATMOS", [], "mapped_url") };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "tidal" }, intent, payload, plan, CancellationToken.None])!;
            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal("DOLBY_ATMOS", result.Quality);

            payload["multiQualityAtmosSecondary"] = false;
            var explicitAtmos = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "tidal" }, intent, payload, plan, CancellationToken.None])!;
            Assert.Contains(explicitAtmos.FallbackHistory!, attempt => attempt.ErrorClass == "source_disabled");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SavedPlanReusesRejectedMatrixAndEmptyLinksCannotEraseTheProviderTimeout()
    {
        var root = Path.Join(Path.GetTempPath(), "identity-rejection-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingRejectingIdentityResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep> {
                new("step-0", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-1", "amazon", "HD_FLAC", [], "mapped_url") };
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), new JsonObject(), plan, CancellationToken.None])!;
            Assert.Contains("amazon-timeout", result.Error);
            Assert.Equal(1, resolver.CallCount);
            Assert.Null(result.SourceUrl);
            Assert.All(result.FallbackHistory!, attempt => Assert.Equal("provider_timeout", attempt.ErrorClass));
        }
        finally { Directory.Delete(root, true); }
    }


    /// <summary>
    /// A step whose saved (matrix) ID resolved its direct candidate must not wait for
    /// cross-platform matrix completion: the completion lookup does not run at all for
    /// this attempt, and the payload is built from the saved identity.
    /// </summary>
    [Fact]
    public async Task DirectFirstEngineSavedIdSkipsCrossPlatformMatrixCompletion()
    {
        var root = Path.Join(Path.GetTempPath(), "direct-first-matrix-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new ResolvingSpotifyMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "deezer";
            intent.DeezerId = "3466216111";
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal("3466216111", result.DeezerId);
            // The saved Deezer ID alone dispatched this attempt: no completion lookup ran.
            Assert.Equal(0, resolver.CallCount);
            Assert.Equal(string.Empty, intent.SpotifyId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A persisted queue item whose non-Qobuz identity matrix is already complete must not pay a
    /// fresh cross-platform matrix (and its optional Qobuz catalogue search) before a direct
    /// mapped step can be built for acquisition.
    /// </summary>
    [Fact]
    public async Task DirectMappedStepWithCompletePersistedMatrixSkipsCrossPlatformMatrix()
    {
        var root = Path.Join(Path.GetTempPath(), "direct-complete-matrix-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "deezer";
            intent.SourceUrl = "https://www.deezer.com/track/456";
            intent.SpotifyId = "spotify-1";
            intent.DeezerId = "456";
            intent.AppleId = "1853028391";
            intent.TidalId = "557456519";
            intent.AmazonId = "B0HHFY6VL1";
            intent.QobuzId = string.Empty;
            intent.DisplayCoverUrl = "https://example.invalid/cover.jpg";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "deezer", "9", [], "direct_url")
            };
            // Start at the direct Deezer step (the Qobuz step already exhausted in this walk):
            // completing the matrix here would only re-search the missing optional Qobuz id.
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 1 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal("456", result.DeezerId);
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Cross-platform matrix completion is never a prerequisite for a step whose saved
    /// ID already resolved its candidate: even when the completion lookup throws, the
    /// known identity still builds its payload with the saved ID intact.
    /// </summary>
    [Fact]
    public async Task SavedPlanDirectIdSurvivesThrowingMatrixCompletion()
    {
        var root = Path.Join(Path.GetTempPath(), "direct-survives-matrix-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "deezer";
            intent.DeezerId = "3466216111";
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal("3466216111", result.DeezerId);
            Assert.Contains("3466216111", result.SourceUrl!, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task QueuedMatrixIdentityDispatchesWithoutMetadataRefreshOrSeedDiscovery()
    {
        var root = Path.Join(Path.GetTempPath(), "direct-saved-queue-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var settings = settingsService.LoadSettings();
            settings.FallbackSearch = true;
            settingsService.SaveSettings(settings);
            var matrix = new CountingFailingIdentityResolver();
            var service = CreateService(matrix);
            var item = CreateQueueItem() with
            {
                Engine = "tidal",
                Isrc = null,
                PayloadJson = """
                    {
                      "SourceUrl": "https://www.deezer.com/track/456",
                      "TidalId": "557456519",
                      "Album": "Requested Album",
                      "Quality": "LOSSLESS",
                      "FallbackPlan": [
                        {"StepId":"step-0","Engine":"tidal","Quality":"LOSSLESS","RequiredInputs":[],"ResolutionStrategy":"mapped_url"}
                      ]
                    }
                    """
            };

            var result = await service.ResolveQueuedPayloadAsync(item, CancellationToken.None);

            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal("557456519", result.TidalId);
            Assert.Contains("/track/557456519", result.SourceUrl);
            Assert.Equal("LOSSLESS", result.Quality);
            Assert.Null(result.FallbackSeedId);
            Assert.Equal(0, matrix.CallCount);
            var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
            QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);
            Assert.Equal("Requested Album", payload["Album"]?.ToString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A saved Tidal ID is a seed, not completion of the initial matrix: when no matrix
    /// outcomes are recorded yet, the matrix still runs once for the missing Qobuz ID.
    /// Its completed-empty Qobuz outcome skips that step and the walk proceeds to the
    /// saved Tidal ID. Persisting those outcomes protects the retry from another pass.
    /// </summary>
    [Fact]
    public async Task SavedPlan_MissingQobuzIdRunsInitialMatrixThenSkipsToSavedTidalId()
    {
        var root = Path.Join(Path.GetTempPath(), "skip-missing-qobuz-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new TidalOnlyMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.TidalId = "557456519";
            intent.QobuzId = string.Empty;
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "mapped_url")
            };
            var payload = new JsonObject { ["AutoIndex"] = 0 };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal("LOSSLESS", result.Quality);
            Assert.Equal(1, result.AutoIndex);
            Assert.Equal("557456519", result.TidalId);
            Assert.Equal(1, resolver.CallCount);
            Assert.NotNull(result.MatrixOutcomes);
            Assert.Equal(MatrixPlatformOutcome.CompletedEmpty,
                result.MatrixOutcomes!.Single(outcome => outcome.Platform == "qobuz").Status);
            Assert.Equal(MatrixPlatformOutcome.Resolved,
                result.MatrixOutcomes.Single(outcome => outcome.Platform == "tidal").Status);
            var skipped = Assert.Single(result.FallbackHistory!);
            Assert.Equal("step-0", skipped.StepId);
            Assert.Equal(FallbackFailureClassifier.Unavailable, skipped.ErrorClass);

            QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);
            var retryResolver = new CountingFailingIdentityResolver();
            var retryIntent = CreateUnresolvedIntent();
            retryIntent.TidalId = result.TidalId;
            var retry = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(
                CreateService(retryResolver),
                [CreateQueueItem(), retryIntent, payload, plan, CancellationToken.None])!;

            Assert.Null(retry.Error);
            Assert.Equal("tidal", retry.Engine);
            Assert.Equal(0, retryResolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Both a source-platform ID and a Deezer ID can seed the initial matrix. Neither
    /// seed suppresses resolution of the still-missing enabled platforms, and the first
    /// configured step dispatches with its own newly resolved Qobuz ID and URL.
    /// </summary>
    [Fact]
    public async Task SavedPlan_KnownSourceAndDeezerSeedsResolveMissingEnabledPlatforms()
    {
        var root = Path.Join(Path.GetTempPath(), "seeded-cross-platform-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingCrossPlatformMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "spotify";
            intent.SourceUrl = "https://open.spotify.com/track/spotify-seed-1";
            intent.SpotifyId = "spotify-seed-1";
            intent.DeezerId = "1263531492";
            intent.QobuzId = string.Empty;
            intent.TidalId = string.Empty;
            intent.AmazonId = string.Empty;
            intent.DisplayCoverUrl = "https://example.invalid/cover.jpg";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "HI_RES", [], "isrc"),
                new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-3", "deezer", "9", [], "direct_url")
            };
            var payload = new JsonObject { ["AutoIndex"] = 0 };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal(1, resolver.CallCount);
            var request = Assert.Single(resolver.Requests);
            Assert.Equal("spotify-seed-1", request.SpotifyId);
            Assert.Equal("1263531492", request.DeezerId);
            Assert.True(string.IsNullOrWhiteSpace(request.QobuzId));
            Assert.True(string.IsNullOrWhiteSpace(request.TidalId));
            Assert.True(string.IsNullOrWhiteSpace(request.AmazonId));
            Assert.Contains("qobuz", request.TargetPlatforms!);
            Assert.Contains("tidal", request.TargetPlatforms!);
            Assert.Contains("amazon", request.TargetPlatforms!);
            Assert.Contains("deezer", request.TargetPlatforms!);

            Assert.Equal("qobuz", result.Engine);
            Assert.Equal("7", result.Quality);
            Assert.Equal(0, result.AutoIndex);
            Assert.Equal("74444082", result.QobuzId);
            Assert.Equal("557456519", result.TidalId);
            Assert.Equal("B0HHFY6VL1", result.AmazonId);
            Assert.Equal("1263531492", result.DeezerId);
            Assert.Contains("/track/74444082", result.SourceUrl!, StringComparison.Ordinal);
            Assert.NotNull(result.MatrixOutcomes);
            Assert.All(
                new[] { "qobuz", "tidal", "amazon", "deezer" },
                platform => Assert.Equal(
                    MatrixPlatformOutcome.Resolved,
                    result.MatrixOutcomes!.Single(outcome => outcome.Platform == platform).Status));

            QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);
            Assert.Equal("74444082", payload["QobuzId"]?.ToString());
            Assert.Equal("557456519", payload["TidalId"]?.ToString());
            Assert.Equal("B0HHFY6VL1", payload["AmazonId"]?.ToString());
            Assert.NotEmpty(QueuePreResolutionPayload.ReadMatrixOutcomes(payload));

            var retryResolver = new CountingFailingIdentityResolver();
            var retryIntent = CreateUnresolvedIntent();
            retryIntent.SpotifyId = result.SpotifyId;
            retryIntent.DeezerId = result.DeezerId;
            retryIntent.QobuzId = result.QobuzId;
            retryIntent.TidalId = result.TidalId;
            retryIntent.AmazonId = result.AmazonId;
            var retry = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(
                CreateService(retryResolver),
                [CreateQueueItem() with { Engine = "qobuz" }, retryIntent, payload, plan, CancellationToken.None])!;

            Assert.Null(retry.Error);
            Assert.Equal("qobuz", retry.Engine);
            Assert.Equal("7", retry.Quality);
            Assert.Equal(0, retryResolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Regression for the failed live retry: a lone Deezer seed must start the initial
    /// matrix rather than dispatch Deezer immediately. Completed-empty answers for the
    /// earlier Qobuz and Amazon steps are recorded, then Tidal dispatches its own ID.
    /// </summary>
    [Fact]
    public async Task SavedPlan_OnlyDeezerSeedStillResolvesMissingEnabledPlatforms()
    {
        var root = Path.Join(Path.GetTempPath(), "deezer-seed-cross-platform-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingCrossPlatformMatrixResolver(
                acceptQobuz: false, acceptTidal: true, acceptAmazon: false);
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "deezer";
            intent.SourceUrl = "https://www.deezer.com/track/1263531492";
            intent.DeezerId = "1263531492";
            intent.QobuzId = string.Empty;
            intent.TidalId = string.Empty;
            intent.AmazonId = string.Empty;
            intent.DisplayCoverUrl = "https://example.invalid/cover.jpg";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "HI_RES", [], "isrc"),
                new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-3", "deezer", "9", [], "direct_url")
            };
            var payload = new JsonObject { ["AutoIndex"] = 0 };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal(1, resolver.CallCount);
            var request = Assert.Single(resolver.Requests);
            Assert.Equal("1263531492", request.DeezerId);
            Assert.True(string.IsNullOrWhiteSpace(request.QobuzId));
            Assert.True(string.IsNullOrWhiteSpace(request.TidalId));
            Assert.True(string.IsNullOrWhiteSpace(request.AmazonId));

            Assert.Equal("tidal", result.Engine);
            Assert.Equal("HI_RES", result.Quality);
            Assert.Equal(1, result.AutoIndex);
            Assert.Equal("1263531492", result.DeezerId);
            Assert.True(string.IsNullOrWhiteSpace(result.QobuzId));
            Assert.Equal("557456519", result.TidalId);
            Assert.True(string.IsNullOrWhiteSpace(result.AmazonId));
            Assert.Contains("/track/557456519", result.SourceUrl!, StringComparison.Ordinal);
            var skipped = Assert.Single(result.FallbackHistory!);
            Assert.Equal("step-0", skipped.StepId);
            Assert.Equal(FallbackFailureClassifier.Unavailable, skipped.ErrorClass);
            Assert.NotNull(result.MatrixOutcomes);
            Assert.Equal(MatrixPlatformOutcome.CompletedEmpty,
                result.MatrixOutcomes!.Single(outcome => outcome.Platform == "qobuz").Status);
            Assert.Equal(MatrixPlatformOutcome.Resolved,
                result.MatrixOutcomes.Single(outcome => outcome.Platform == "tidal").Status);
            Assert.Equal(MatrixPlatformOutcome.CompletedEmpty,
                result.MatrixOutcomes.Single(outcome => outcome.Platform == "amazon").Status);
            Assert.Equal(MatrixPlatformOutcome.Resolved,
                result.MatrixOutcomes.Single(outcome => outcome.Platform == "deezer").Status);

            QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);
            Assert.Equal("557456519", payload["TidalId"]?.ToString());
            Assert.NotEmpty(QueuePreResolutionPayload.ReadMatrixOutcomes(payload));

            var retryResolver = new CountingFailingIdentityResolver();
            var retryIntent = CreateUnresolvedIntent();
            retryIntent.DeezerId = result.DeezerId;
            retryIntent.TidalId = result.TidalId;
            var retry = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(
                CreateService(retryResolver),
                [CreateQueueItem() with { Engine = "qobuz" }, retryIntent, payload, plan, CancellationToken.None])!;

            Assert.Null(retry.Error);
            Assert.Equal("tidal", retry.Engine);
            Assert.Equal(0, retryResolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Pins the upfront-recording tradeoff: even when the first remaining step already
    /// carries an ID, a missing later enabled step still triggers the single matrix
    /// pass first, so its outcome is recorded on this attempt; dispatch then follows
    /// the configured order starting at the known first step.
    /// </summary>
    [Fact]
    public async Task SavedPlan_FirstStepAlreadyDispatchableDispatchesWithoutMatrixForLaterMissingStep()
    {
        var root = Path.Join(Path.GetTempPath(), "matrix-before-dispatch-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingCrossPlatformMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.TidalId = "557456519";
            intent.QobuzId = string.Empty;
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "tidal", "LOSSLESS", [], "mapped_url"),
                new("step-1", "qobuz", "7", [], "isrc")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "tidal" }, intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal("LOSSLESS", result.Quality);
            Assert.Equal(0, result.AutoIndex);
            // The later missing platform keeps preparing in the shared background flight; the
            // ready Tidal step never waits for it and never runs a competing full matrix.
            Assert.Equal(0, resolver.CallCount);
            Assert.Equal(string.Empty, intent.QobuzId);
            Assert.Null(result.MatrixOutcomes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The metadata identity-recovery stage runs once for still-missing IDs after a retry,
    /// persists its stage marker, and a later retry never searches the same platform again.
    /// </summary>
    [Fact]
    public async Task SavedPlan_MetadataRecoveryRunsOnceForMissingIdsAndIsRetained()
    {
        var root = Path.Join(Path.GetTempPath(), "metadata-recovery-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingAcceptingQobuzResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
            var payload = new JsonObject
            {
                ["RetryGeneration"] = 1,
                ["FallbackPlan"] = System.Text.Json.JsonSerializer.SerializeToNode(plan),
                ["MatrixOutcomes"] = new JsonArray(new JsonObject
                {
                    ["Platform"] = "spotify",
                    ["Status"] = MatrixPlatformOutcome.Resolved
                })
            };
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = string.Empty;

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, intent, payload, plan, CancellationToken.None])!;

            Assert.Equal("qobuz", result.Engine);
            Assert.Equal(1, resolver.CallCount);
            Assert.True(
                resolver.Requests.Count == 1 && resolver.Requests[0].TargetPlatforms!.SequenceEqual(["qobuz"]),
                string.Join(" | ", resolver.Requests.Select(request =>
                    string.Join(",", request.TargetPlatforms ?? []))));
            Assert.Equal(QueuePreResolutionPayload.MetadataRecoveryComplete,
                QueuePreResolutionPayload.ReadPreparationStage(payload));

            // A later retry reloads the row: the known ID dispatches and the stage prevents
            // any recovery search.
            var replayIntent = CreateUnresolvedIntent();
            replayIntent.QobuzId = "74444082";
            var replay = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), replayIntent, payload, plan, CancellationToken.None])!;

            Assert.Equal("qobuz", replay.Engine);
            Assert.Equal(1, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// An operational failure during metadata recovery is not absence: the stage marker is
    /// not written, so a later permitted retry can finish the recovery.
    /// </summary>
    [Fact]
    public async Task SavedPlan_MetadataRecoveryOperationalFailureDoesNotBecomeAbsence()
    {
        var root = Path.Join(Path.GetTempPath(), "metadata-recovery-fail-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new CountingFailingIdentityResolver());
            var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
            var payload = new JsonObject
            {
                ["RetryGeneration"] = 1,
                ["MatrixOutcomes"] = new JsonArray(new JsonObject
                {
                    ["Platform"] = "spotify",
                    ["Status"] = MatrixPlatformOutcome.Resolved
                })
            };
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = string.Empty;

            _ = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, payload, plan, CancellationToken.None])!;

            Assert.False(QueuePreResolutionPayload.IsMetadataRecoveryComplete(payload));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A lower-priority saved ID never overtakes a higher-priority unresolved step: with
    /// Qobuz conclusively unavailable and Tidal unanswered, the Deezer ID is not used.
    /// </summary>
    [Fact]
    public async Task SavedPlan_UnresolvedHigherPriorityStepBlocksALowerPrioritySavedId()
    {
        var root = Path.Join(Path.GetTempPath(), "priority-block-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new ConclusiveQobuzUnresolvedTidalResolver());
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = string.Empty;
            intent.TidalId = string.Empty;
            intent.DeezerId = "3466216111";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "HI_RES", [], "isrc"),
                new("step-2", "deezer", "9", [], "direct_url")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.SourceUrl);
            Assert.NotEqual("deezer", result.Engine);
            Assert.Contains(result.FallbackHistory!, attempt => attempt.StepId == "step-1");
            // The lower-priority Deezer step is walked for evidence but never dispatched.
            Assert.Contains(result.FallbackHistory!, attempt =>
                attempt.StepId == "step-2"
                && (attempt.Detail ?? string.Empty).Contains("blocked behind unresolved", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A ready current step dispatches before metadata recovery: missing unrelated IDs never
    /// delay an approved download.
    /// </summary>
    [Fact]
    public async Task SavedPlan_ReadyCurrentStepIsNotDelayedByMetadataRecovery()
    {
        var root = Path.Join(Path.GetTempPath(), "ready-no-recovery-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingAcceptingQobuzResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = "74444082";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "HI_RES", [], "isrc")
            };
            var payload = new JsonObject
            {
                ["RetryGeneration"] = 1,
                ["MatrixOutcomes"] = new JsonArray(new JsonObject
                {
                    ["Platform"] = "spotify",
                    ["Status"] = MatrixPlatformOutcome.Resolved
                })
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, payload, plan, CancellationToken.None])!;

            Assert.Equal("qobuz", result.Engine);
            // Recovery for the unrelated Tidal ID never ran.
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Atmos is deferred: the new metadata-recovery stage never runs for an Atmos row.</summary>
    [Fact]
    public async Task SavedPlan_MetadataRecoveryDoesNotRunForAtmos()
    {
        var root = Path.Join(Path.GetTempPath(), "atmos-no-recovery-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingAcceptingQobuzResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = string.Empty;
            var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
            var payload = new JsonObject
            {
                ["RetryGeneration"] = 1,
                ["ContentType"] = "atmos",
                ["MatrixOutcomes"] = new JsonArray(new JsonObject
                {
                    ["Platform"] = "spotify",
                    ["Status"] = MatrixPlatformOutcome.Resolved
                })
            };

            _ = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, payload, plan, CancellationToken.None])!;

            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A current step with no identity joins the shared flight and waits only for that
    /// platform: a saved lower-priority Deezer ID cannot overtake the unresolved Qobuz step.
    /// </summary>
    [Fact]
    public async Task SavedPlan_MissingHigherPriorityStepJoinsSharedPreparationWithoutOvertaking()
    {
        var root = Path.Join(Path.GetTempPath(), "shared-prep-overtake-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingCrossPlatformMatrixResolver();
            var service = CreateService(resolver);
            var preparation = new BlockingPreparationCoordinator();
            SetPrivateField(service, "_preparationCoordinator", preparation);
            var intent = CreateUnresolvedIntent();
            intent.DeezerId = "3466216111";
            intent.QobuzId = string.Empty;
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "deezer", "9", [], "direct_url")
            };
            var payload = new JsonObject { ["AutoIndex"] = 0 };

            var pending = (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, payload, plan, CancellationToken.None])!;
            await preparation.WaitUntilRequestedAsync();
            await Task.Delay(200);

            Assert.False(pending.IsCompleted, "Deezer must not overtake the unresolved higher-priority Qobuz step");
            preparation.Release(TrackIdentityResolution.Empty(preparation.LastRequest!) with
            {
                QobuzId = "74444082",
                QobuzUrl = "https://play.qobuz.com/track/74444082",
                Candidates = [new PlatformIdentityCandidate("qobuz", "74444082", "https://play.qobuz.com/track/74444082", "central", true)]
            });

            var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(result.Error);
            Assert.Equal("qobuz", result.Engine);
            Assert.Equal(1, preparation.CallCount);
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The validated identity from the shared flight is merged into the queue row before
    /// dispatch, so a retry or restart reuses it instead of searching again.
    /// </summary>
    [Fact]
    public async Task SavedPlan_SharedPreparationPersistsIdentitiesBeforeDispatch()
    {
        var root = Path.Join(Path.GetTempPath(), "shared-prep-persist-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(root, "queue.db")}",
                    ["DataDirectory"] = root
                }).Build();
            var repository = new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(
                configuration, NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
            var item = CreateQueueItem() with
            {
                QueueUuid = "shared-prep-persist",
                Engine = "qobuz",
                PayloadJson = "{\"RecordingRevision\":\"rev-persist\",\"ResolutionStatus\":\"pending\"}"
            };
            await repository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

            var service = CreateService(new CountingCrossPlatformMatrixResolver());
            SetPrivateField(service, "_queueRepository", repository);
            SetPrivateField(service, "_preparationCoordinator", new ImmediateQobuzPreparationCoordinator());
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = string.Empty;
            var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
            var payload = new JsonObject { ["AutoIndex"] = 0, ["RecordingRevision"] = "rev-persist" };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [item, intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("qobuz", result.Engine);
            var stored = await repository.GetByUuidAsync("shared-prep-persist", CancellationToken.None);
            var storedPayload = QueuePreResolutionPayload.ParseOrEmpty(stored!.PayloadJson);
            Assert.Equal("74444082", storedPayload["QobuzId"]?.ToString());
            Assert.Equal("74444082", stored.QobuzTrackId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// When the initial matrix pass fails recoverably, a known later ID still dispatches,
    /// no outcomes are recorded, and the next attempt legitimately re-runs the pass.
    /// </summary>
    [Fact]
    public async Task SavedPlan_MissingStepMatrixFailureStillDispatchesKnownTidalAndRetriesPass()
    {
        var root = Path.Join(Path.GetTempPath(), "matrix-failure-dispatch-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "mapped_url")
            };
            var payload = new JsonObject { ["AutoIndex"] = 0 };

            DownloadIntent KnownTidalIntent()
            {
                var known = CreateUnresolvedIntent();
                known.TidalId = "557456519";
                known.QobuzId = string.Empty;
                return known;
            }

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, KnownTidalIntent(), payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal("LOSSLESS", result.Quality);
            Assert.Equal(1, result.AutoIndex);
            Assert.Equal("557456519", result.TidalId);
            Assert.Equal(1, resolver.CallCount);
            Assert.Null(result.MatrixOutcomes);
            var skipped = Assert.Single(result.FallbackHistory!);
            Assert.Equal("step-0", skipped.StepId);
            Assert.Contains("Provider unavailable", skipped.Detail);

            var retry = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, KnownTidalIntent(), payload, plan, CancellationToken.None])!;

            Assert.Null(retry.Error);
            Assert.Equal("tidal", retry.Engine);
            Assert.Equal(2, resolver.CallCount);
            Assert.Null(retry.MatrixOutcomes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A missing step that is disabled in the payload's source settings does not trigger
    /// the initial matrix pass; it is recorded as source-disabled and the known Tidal
    /// step dispatches without any catalog lookup.
    /// </summary>
    [Fact]
    public async Task SavedPlan_DisabledMissingStepDoesNotTriggerMatrixPass()
    {
        var root = Path.Join(Path.GetTempPath(), "matrix-disabled-missing-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingCrossPlatformMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.TidalId = "557456519";
            intent.QobuzId = string.Empty;
            var settings = new DeezSpoTagSettings();
            settings.DownloadEngineOrder!.Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "qobuz").Enabled = false;
            var payload = new JsonObject
            {
                ["AutoIndex"] = 0,
                ["SourceSettingsSnapshot"] = System.Text.Json.JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(settings))
            };
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "mapped_url")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal("LOSSLESS", result.Quality);
            Assert.Equal("557456519", result.TidalId);
            Assert.Equal(0, resolver.CallCount);
            var skipped = Assert.Single(result.FallbackHistory!);
            Assert.Equal("step-0", skipped.StepId);
            Assert.Equal("source_disabled", skipped.ErrorClass);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// With no saved IDs at all, the original matrix runs exactly once for the payload:
    /// its typed outcomes are recorded on the result (and persisted), missing platforms
    /// skip without further lookups, and a later dispatch over the persisted payload
    /// runs no matrix attempt at all.
    /// </summary>
    [Fact]
    public async Task SavedPlan_InitialMatrixRunsOnceRecordsOutcomesThenDispatchesSavedIdsOnly()
    {
        var root = Path.Join(Path.GetTempPath(), "matrix-once-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new TidalOnlyMatrixResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "mapped_url")
            };
            var payload = new JsonObject { ["AutoIndex"] = 0 };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("tidal", result.Engine);
            Assert.Equal(1, resolver.CallCount);
            Assert.NotNull(result.MatrixOutcomes);
            Assert.Equal(MatrixPlatformOutcome.CompletedEmpty,
                result.MatrixOutcomes!.Single(outcome => outcome.Platform == "qobuz").Status);
            Assert.Equal(MatrixPlatformOutcome.Resolved,
                result.MatrixOutcomes.Single(outcome => outcome.Platform == "tidal").Status);
            var skipped = Assert.Single(result.FallbackHistory!);
            Assert.Equal("step-0", skipped.StepId);
            Assert.Equal(FallbackFailureClassifier.Unavailable, skipped.ErrorClass);

            QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);
            var retryResolver = new CountingFailingIdentityResolver();
            var retryService = CreateService(retryResolver);
            var retryIntent = CreateUnresolvedIntent();
            retryIntent.TidalId = "557456519";

            var retry = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(retryService,
                [CreateQueueItem(), retryIntent, payload, plan, CancellationToken.None])!;

            Assert.Null(retry.Error);
            Assert.Equal("tidal", retry.Engine);
            Assert.Equal(0, retryResolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class TidalOnlyMatrixResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                TidalId = "557456519",
                Candidates =
                [
                    new PlatformIdentityCandidate("tidal", "557456519",
                        "https://listen.tidal.com/track/557456519", "central", true, null),
                    new PlatformIdentityCandidate("qobuz", null, null, "central", false, "qobuz-unresolved",
                        LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty)
                ]
            });
        }
    }

    private sealed class CountingCrossPlatformMatrixResolver(
        bool acceptQobuz = true,
        bool acceptTidal = true,
        bool acceptAmazon = true) : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }
        public List<TrackIdentityResolutionRequest> Requests { get; } = new();

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
        {
            CallCount++;
            Requests.Add(request);

            var qobuzId = acceptQobuz ? "74444082" : null;
            var qobuzUrl = acceptQobuz ? "https://play.qobuz.com/track/74444082" : null;
            var tidalId = acceptTidal ? "557456519" : null;
            var tidalUrl = acceptTidal ? "https://listen.tidal.com/track/557456519" : null;
            var amazonId = acceptAmazon ? "B0HHFY6VL1" : null;
            var amazonUrl = acceptAmazon ? "https://music.amazon.com/tracks/B0HHFY6VL1" : null;

            PlatformIdentityCandidate Candidate(
                string platform, string? id, string? url, string unresolvedReason)
                => id is not null
                    ? new PlatformIdentityCandidate(platform, id, url, "central", true, null)
                    : new PlatformIdentityCandidate(
                        platform, null, null, "central", false, unresolvedReason,
                        LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty);

            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = qobuzId,
                QobuzUrl = qobuzUrl,
                TidalId = tidalId,
                TidalUrl = tidalUrl,
                AmazonId = amazonId,
                AmazonUrl = amazonUrl,
                Candidates =
                [
                    Candidate("qobuz", qobuzId, qobuzUrl, "qobuz-unresolved"),
                    Candidate("tidal", tidalId, tidalUrl, "tidal-unresolved"),
                    Candidate("amazon", amazonId, amazonUrl, "amazon-unresolved")
                ]
            });
        }
    }

    /// <summary>
    /// A saved (matrix) ID outranks a differing same-engine source URL when the intent
    /// identity is turned into a download URL; when both agree the verbatim source URL
    /// is kept.
    /// </summary>
    [Fact]
    public void SavedIntentIdWinsOverDifferingSameEngineSourceUrl()
    {
        var method = typeof(DownloadIntentService).GetMethod(
            "ResolveSourceUrlFromIntentIdentity", BindingFlags.NonPublic | BindingFlags.Static)!;
        string? Resolve(DownloadIntent intent, string engine)
            => method.Invoke(null, [intent, engine]) as string;

        var deezer = CreateUnresolvedIntent();
        deezer.SourceUrl = "https://www.deezer.com/track/99999";
        deezer.DeezerId = "12345";
        Assert.Equal("https://www.deezer.com/track/12345", Resolve(deezer, "deezer"));

        deezer.DeezerId = "99999";
        Assert.Equal("https://www.deezer.com/track/99999", Resolve(deezer, "deezer"));

        var tidal = CreateUnresolvedIntent();
        tidal.SourceUrl = "https://listen.tidal.com/track/999999999";
        tidal.TidalId = "157768510";
        var tidalUrl = Resolve(tidal, "tidal");
        Assert.Contains("157768510", tidalUrl!, StringComparison.Ordinal);
        Assert.DoesNotContain("999999999", tidalUrl!, StringComparison.Ordinal);

        var apple = CreateUnresolvedIntent();
        apple.SourceUrl = "https://music.apple.com/us/song/other/999999999";
        apple.AppleId = "1853028391";
        var appleUrl = Resolve(apple, "apple");
        Assert.Contains("1853028391", appleUrl!, StringComparison.Ordinal);
        Assert.DoesNotContain("999999999", appleUrl!, StringComparison.Ordinal);
    }

    /// <summary>
    /// Watchlist transfer applies the stored matrix result onto the candidate intent;
    /// the accepted stored ID must reach the saved-plan payload even when the candidate
    /// carried a conflicting ID, without any live matrix call at dispatch.
    /// </summary>
    [Fact]
    public async Task StoredWatchlistMatrixId_EntersSavedPlanPayloadWithoutLiveMatrix()
    {
        var root = Path.Join(Path.GetTempPath(), "stored-watchlist-matrix-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "deezer";
            intent.DeezerId = "111";
            var storedRequest = new TrackIdentityResolutionRequest(
                "deezer", intent.SourceUrl, intent.Title, intent.Artist, intent.Album, intent.Isrc, intent.DurationMs);
            var stored = TrackIdentityResolution.Empty(storedRequest) with
            {
                DeezerId = "999",
                Candidates =
                [
                    new PlatformIdentityCandidate(
                        "deezer", "999", "https://www.deezer.com/track/999", "watchlist-stored-matrix", true)
                ]
            };
            typeof(DownloadIntentService).GetMethod(
                "ApplyStoredIdentityResolution", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [intent, stored]);
            Assert.Equal("999", intent.DeezerId);

            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal("999", result.DeezerId);
            Assert.Contains("999", result.SourceUrl!, StringComparison.Ordinal);
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// A failed optional identity target cannot reject a known download identity: the direct
    /// engine still delivers, and the optional failure stays as recorded evidence only.
    /// </summary>
    [Fact]
    public async Task MatrixOptionalFailureDoesNotRejectKnownDownloadIdentity()
    {
        var root = Path.Join(Path.GetTempPath(), "optional-failure-matrix-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new FailingOptionalYouTubeMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "deezer";
            intent.DeezerId = "3466216111";
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A YouTube-origin saved-plan step that already carries its matrix ID dispatches
    /// that ID directly: the saved-plan walk never re-runs the matrix (or any catalog
    /// lookup) to start acquisition for a step the matrix already resolved.
    /// </summary>
    [Fact]
    public async Task YouTubeSavedIdDispatchesDirectlyWithoutMatrixAttempt()
    {
        var root = Path.Join(Path.GetTempPath(), "one-matrix-attempt-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new ResolvingSpotifyMatrixResolver();
            var service = CreateService(resolver);
            var intent = CreateUnresolvedIntent();
            intent.SourceService = "ytmusic";
            intent.SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
            intent.DeezerId = "3466216111";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "deezer", "9", [], "direct_url"),
                new("step-1", "deezer", "3", [], "direct_url")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal("3466216111", result.DeezerId);
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ApplyStoredIdentityResolution_CopiesPlatformIdsOntoIntent()
    {
        var intent = new DownloadIntent { Title = "Song", Artist = "Artist" };
        var request = new TrackIdentityResolutionRequest(
            SourcePlatform: "spotify", SourceUrl: null, Title: "Song", Artist: "Artist",
            Album: null, Isrc: "ISRC000000001", DurationMs: 180000);
        var resolution = TrackIdentityResolution.Empty(request) with
        {
            SpotifyId = "sp-stored-1",
            DeezerId = "12345",
            TidalId = "tidal-stored-1"
        };

        DownloadIntentService.ApplyStoredIdentityResolution(intent, resolution);

        Assert.Equal("sp-stored-1", intent.SpotifyId);
        Assert.Equal("12345", intent.DeezerId);
        Assert.Equal("tidal-stored-1", intent.TidalId);
    }

    private sealed class ResolvingSpotifyMatrixResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                SpotifyId = "spotify-direct-1",
                Candidates = [new PlatformIdentityCandidate("spotify", "spotify-direct-1",
                    "https://open.spotify.com/track/spotify-direct-1", "central", true, "matched")]
            });
        }
    }

    private sealed class FailingOptionalYouTubeMatrixResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                Candidates = [new PlatformIdentityCandidate("ytmusic", null, null, "central", false,
                    "lookup-failed", FailureClass: FallbackFailureClassifier.ProviderTimeout)]
            });
        }
    }

    private sealed class CountingRejectingIdentityResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(TrackIdentityResolution.Empty(request) with {
                Candidates = [new PlatformIdentityCandidate("amazon", null, null, "amazon-native", false, "amazon-timeout")] });
        }
    }

    [Fact]
    public async Task SavedPlanDoesNotRepeatTheSameFailedIdentityMatrixForEveryQuality()
    {
        var root = Path.Join(Path.GetTempPath(), "identity-attempt-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep> {
                new("step-0", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-1", "amazon", "HD_FLAC", [], "mapped_url") };
            for (var pass = 1; pass <= 2; pass++)
            {
                var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                    [CreateQueueItem(), CreateUnresolvedIntent(), new JsonObject(), plan, CancellationToken.None])!;
                Assert.NotNull(result.Error);
                Assert.Equal(2, result.FallbackHistory!.Count);
                Assert.All(result.FallbackHistory, attempt => Assert.Contains("Provider unavailable", attempt.Detail));
                Assert.Equal(pass, resolver.CallCount); // Retry is fresh; qualities reuse this attempt's matrix.
                Assert.Null(result.SourceUrl);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SavedPlanLastDisabledStepCannotEraseEarlierProviderFailure()
    {
        var root = Path.Join(Path.GetTempPath(), "identity-root-error-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new CountingFailingIdentityResolver());
            var plan = new List<FallbackPlanStep> {
                new("step-0", "amazon", "HD_FLAC", [], "mapped_url"),
                new("step-1", "deezer", "1", [], "direct_url") };
            var settings = new DeezSpoTagSettings();
            settings.DownloadEngineOrder!.Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "amazon").Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "deezer").Enabled = false;
            var payload = new JsonObject { ["SourceSettingsSnapshot"] =
                System.Text.Json.JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(settings)) };
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), payload, plan, CancellationToken.None])!;
            Assert.Contains("Provider unavailable", result.Error);
            Assert.Equal(2, result.FallbackHistory!.Count);
            Assert.Equal("source_disabled", result.FallbackHistory[1].ErrorClass);
            Assert.Null(result.SourceUrl);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task VisibleYouTubePreparationDoesNotMatchBeforeQueueInsertion()
    {
        var root = Path.Join(Path.GetTempPath(), "visible-youtube-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var intent = new DownloadIntent
            {
                SourceService = "ytmusic", SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ",
                Title = "Song", Artist = "Artist", DestinationFolderId = 17,
                DeezerId = "untrusted", Cover = "https://example.invalid/video-still.jpg"
            };
            var method = typeof(DownloadIntentService).GetMethod("PrepareEnqueueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Contains(method.GetParameters(), parameter => parameter.Name == "deferRecordingMatch");
            await (Task)method.Invoke(service, [intent, true, CancellationToken.None, null, true])!;
            Assert.Equal(0, resolver.CallCount);
            Assert.Equal("ytmusic", intent.SourceService);
            Assert.Equal("https://music.youtube.com/watch?v=dQw4w9WgXcQ", intent.SourceUrl);
            Assert.True(string.IsNullOrEmpty(intent.DeezerId));
            Assert.True(string.IsNullOrEmpty(intent.Cover));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// Visible queue admission happens before any matrix HTTP: preparing the visible item
    /// without a queued row makes zero identity-resolver calls and keeps the selected URL.
    /// </summary>
    [Fact]
    public async Task VisibleAdmissionPrecedesMatrixHttp()
    {
        await VisibleYouTubePreparationDoesNotMatchBeforeQueueInsertion();
        var serviceSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "../../../../DeezSpoTag.Web/Services/DownloadIntentService.cs"));
        Assert.Contains("deferRecordingMatch", serviceSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedPlan_ProviderSessionFailureContinuesToNextEnabledService(bool aggregateFailure)
    {
        var root = Path.Join(Path.GetTempPath(), "fallback-pre-resolution-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
            SetPrivateField(service, "_trackIdentityResolver", new FailingAmazonIdentityResolver(aggregateFailure));
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "deezer", SourceUrl = "https://www.deezer.com/track/456",
                DeezerId = "456", Title = "Track", Artist = "Artist", Album = "Album",
                Isrc = "USAAA1234567", Cover = "https://example.invalid/cover.jpg", DurationMs = 180000
            };
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-1", "deezer", "9", [], "direct_url")
            };
            var method = typeof(DownloadIntentService).GetMethod("ResolveQueuedPayloadFromSavedPlanAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var task = (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;
            var result = await task;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal(1, result.AutoIndex);
            Assert.Equal("9", result.Quality);
            Assert.Equal(plan, result.FallbackPlan);
            Assert.NotEmpty(result.FallbackHistory!);
            Assert.Equal("step-0", result.FallbackHistory![0].StepId);
            Assert.Contains("amazon", result.FallbackHistory[0].Detail);
            Assert.Contains("ULTRA_HD_FLAC", result.FallbackHistory[0].Detail);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The original matrix conclusively cannot map the requested album edition, so
    /// Fallback Search finds a Deezer single seed and hands it to the same matrix,
    /// which maps it to Qobuz. The result carries the seed and mapped selection
    /// separately; the requested edition's intent IDs and source URL are untouched.
    /// </summary>
    [Fact]
    public async Task SavedPlan_Exhausted_SeedMapsThroughMatrixToAnotherEngine()
    {
        var root = Path.Join(Path.GetTempPath(), "seed-cross-provider-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var saved = settingsService.LoadSettings();
            saved.FallbackSearch = true;
            settingsService.SaveSettings(saved);

            var matrix = new ConclusiveThenSeedMatrixResolver(acceptQobuz: true, acceptDeezer: false);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", settingsService);
            SetPrivateField(service, "_trackIdentityResolver", matrix);
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
            SetPrivateField(service, "_fallbackSearchService", BuildFallbackSearchService());

            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "spotify", SpotifyId = "sp-1", SourceUrl = string.Empty,
                Title = "Track", Artist = "Artist", Album = "Original Album", Isrc = string.Empty, DurationMs = 180000
            };
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "27", [], "isrc"),
                new("step-1", "deezer", "9", [], "direct_url")
            };
            var method = GetSavedPlanMethod();

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, SeedEligiblePayload(), plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("qobuz", result.Engine);
            Assert.Equal(0, result.AutoIndex);
            Assert.Equal("27", result.Quality);
            // The alternate pass never writes its URL into the requested edition's source.
            Assert.Null(result.SourceUrl);
            Assert.Equal("deezer", result.FallbackSeedCatalog);
            Assert.Equal("777000", result.FallbackSeedId);
            Assert.Equal("The Album", result.FallbackSeedAlbum);
            Assert.Equal("qobuz", result.FallbackSeedMappedEngine);
            Assert.Equal("888000", result.FallbackSeedMappedId);
            Assert.Equal("https://play.qobuz.com/track/888000", result.FallbackSeedMappedUrl);
            Assert.Equal("step-0", result.FallbackSeedMappedStepId);
            Assert.Contains(result.FallbackSeedMappedCandidates!,
                candidate => candidate.Engine == "deezer" && candidate.Id == "777000");
            // The original intent was not mutated by the alternate matrix pass.
            Assert.Equal(string.Empty, intent.DeezerId);
            Assert.Equal(string.Empty, intent.QobuzId);
            Assert.Equal(string.Empty, intent.SourceUrl);
            // The alternate request carried only the seed identity, never the original IDs.
            var seedRequest = matrix.Requests.Last();
            Assert.Equal("777000", seedRequest.DeezerId);
            Assert.Equal("The Album", seedRequest.Album);
            Assert.Null(seedRequest.QobuzId);
            Assert.Contains("qobuz", seedRequest.TargetPlatforms!);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A persisted seed with mapped candidates resumes the mapped dispatch for the
    /// payload's current step without searching catalogs or re-running the matrix.
    /// </summary>
    [Fact]
    public async Task SavedPlan_PersistedSeedMappedSelection_ResumesWithoutSearch()
    {
        var root = Path.Join(Path.GetTempPath(), "seed-resume-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var saved = settingsService.LoadSettings();
            saved.FallbackSearch = true;
            settingsService.SaveSettings(saved);

            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", settingsService);
            SetPrivateField(service, "_trackIdentityResolver", new CountingFailingIdentityResolver());
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
            SetPrivateField(service, "_fallbackSearchService", BuildFallbackSearchService());

            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "spotify", SpotifyId = "sp-1", SourceUrl = string.Empty,
                Title = "Track", Artist = "Artist", Album = "Original Album", Isrc = string.Empty
            };
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };
            var payload = new JsonObject
            {
                ["AutoIndex"] = 0,
                ["RetryGeneration"] = 0,
                ["FallbackSeedCatalog"] = "spotify",
                ["FallbackSeedId"] = "sp-alt",
                ["FallbackSeedUrl"] = "https://open.spotify.com/track/sp-alt",
                ["FallbackSeedTitle"] = "Track",
                ["FallbackSeedArtist"] = "Artist",
                ["FallbackSeedAlbum"] = "The Album",
                ["FallbackSeedGeneration"] = 0,
                ["FallbackSeedTriedKeys"] = new JsonArray("spotify:sp-alt"),
                ["FallbackSeedMappedCandidates"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["Engine"] = "deezer",
                        ["Id"] = "555000",
                        ["Url"] = "https://www.deezer.com/track/555000",
                        ["StepId"] = "step-0",
                        ["Quality"] = "9"
                    }
                },
                ["FallbackSeedAttemptedStepIds"] = new JsonArray("step-0"),
                ["FallbackSeedMappedEngine"] = "deezer",
                ["FallbackSeedMappedId"] = "555000",
                ["FallbackSeedMappedUrl"] = "https://www.deezer.com/track/555000",
                ["FallbackSeedMappedStepId"] = "step-0"
            };
            var method = GetSavedPlanMethod();

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("deezer", result.Engine);
            Assert.Equal(0, result.AutoIndex);
            Assert.Null(result.SourceUrl);
            Assert.Equal("spotify", result.FallbackSeedCatalog);
            Assert.Equal("deezer", result.FallbackSeedMappedEngine);
            Assert.Equal("555000", result.FallbackSeedMappedId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// When the matrix itself delivers the requested edition, the ordinary resolution
    /// wins and no seed selection is attached to the result.
    /// </summary>
    [Fact]
    public async Task SavedPlan_MatrixResolutionWins_LeavesNoSeedSelection()
    {
        var root = Path.Join(Path.GetTempPath(), "seed-matrix-wins-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
            SetPrivateField(service, "_trackIdentityResolver", new MatrixlessIdentityResolver());
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);

            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "spotify", SpotifyId = "sp-1", SourceUrl = string.Empty,
                DeezerId = "456", Title = "Track", Artist = "Artist", Album = "Album", Isrc = string.Empty
            };
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };
            var payload = new JsonObject
            {
                ["AutoIndex"] = 0,
                ["RetryGeneration"] = 0,
                ["FallbackSeedCatalog"] = "deezer",
                ["FallbackSeedId"] = "555000",
                ["FallbackSeedUrl"] = "https://www.deezer.com/track/555000",
                ["FallbackSeedAlbum"] = "The Album",
                ["FallbackSeedGeneration"] = 0
            };
            var method = GetSavedPlanMethod();

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, payload, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("https://www.deezer.com/track/456", result.SourceUrl);
            Assert.Null(result.FallbackSeedCatalog);
            Assert.Null(result.FallbackSeedMappedEngine);
            Assert.Null(result.FallbackSeedMappedId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// With the live Fallback Search switch on and every enabled step conclusively
    /// unmapped, one seed is found and mapped by the matrix; with the switch off the
    /// item fails on the original evidence without any seed search.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavedPlan_Exhausted_SeedFollowsTheLiveSwitch(bool liveSwitchOn)
    {
        var root = Path.Join(Path.GetTempPath(), "seed-exhaustion-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var saved = settingsService.LoadSettings();
            saved.FallbackSearch = liveSwitchOn;
            settingsService.SaveSettings(saved);

            var deezerResolver = new AlternateEditionDeezerResolver();
            var search = new DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService(
                BuildNeverUsedAppleCatalog(),
                NullLogger<DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService>.Instance,
                deezerFallbackTrackResolver: deezerResolver);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", settingsService);
            SetPrivateField(service, "_trackIdentityResolver",
                new ConclusiveThenSeedMatrixResolver(acceptQobuz: false, acceptDeezer: true));
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
            SetPrivateField(service, "_fallbackSearchService", search);

            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "spotify", SpotifyId = "sp-1", SourceUrl = string.Empty,
                Title = "Track", Artist = "Artist", Album = "Original Album", Isrc = string.Empty, DurationMs = 180000
            };
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };
            var method = GetSavedPlanMethod();

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, SeedEligiblePayload(), plan, CancellationToken.None])!;

            if (liveSwitchOn)
            {
                Assert.Null(result.Error);
                Assert.Equal("deezer", result.Engine);
                Assert.Null(result.SourceUrl);
                Assert.Equal("deezer", result.FallbackSeedCatalog);
                Assert.Equal("777000", result.FallbackSeedId);
                Assert.Equal("deezer", result.FallbackSeedMappedEngine);
                Assert.Equal("777000", result.FallbackSeedMappedId);
                Assert.Equal("https://www.deezer.com/track/777000", result.FallbackSeedMappedUrl);
                Assert.Equal(1, deezerResolver.CandidateCallCount);
            }
            else
            {
                Assert.NotNull(result.Error);
                Assert.Null(result.SourceUrl);
                Assert.Null(result.FallbackSeedId);
                Assert.Null(result.FallbackSeedMappedId);
                Assert.Equal("step-0", Assert.Single(result.FallbackHistory!).StepId);
                Assert.Equal(0, deezerResolver.CandidateCallCount);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A seed the matrix cannot map to any enabled step is consumed for the generation:
    /// the item fails on the original evidence, the seed fields persist on the result,
    /// and no seed verdict is added to the requested edition's history.
    /// </summary>
    [Fact]
    public async Task SavedPlan_Exhausted_SeedConsumedWhenMatrixMapsNothing()
    {
        var root = Path.Join(Path.GetTempPath(), "seed-consumed-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var saved = settingsService.LoadSettings();
            saved.FallbackSearch = true;
            settingsService.SaveSettings(saved);

            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", settingsService);
            SetPrivateField(service, "_trackIdentityResolver",
                new ConclusiveThenSeedMatrixResolver(acceptQobuz: false, acceptDeezer: false));
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
            SetPrivateField(service, "_fallbackSearchService", BuildFallbackSearchService());

            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "spotify", SpotifyId = "sp-1", SourceUrl = string.Empty,
                Title = "Track", Artist = "Artist", Album = "Original Album", Isrc = string.Empty, DurationMs = 180000
            };
            // Only a Qobuz step is enabled for download: the Deezer seed must go through
            // the matrix and find a Qobuz ID, and the fake matrix maps neither.
            var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "27", [], "isrc") };
            var method = GetSavedPlanMethod();

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, SeedEligiblePayload(), plan, CancellationToken.None])!;

            Assert.NotNull(result.Error);
            Assert.Null(result.SourceUrl);
            Assert.Equal("deezer", result.FallbackSeedCatalog);
            Assert.Equal("777000", result.FallbackSeedId);
            Assert.Null(result.FallbackSeedMappedId);
            Assert.Empty(result.FallbackSeedMappedCandidates!);
            var answers = result.FallbackHistory!;
            var answer = Assert.Single(answers);
            Assert.Equal("step-0", answer.StepId);
            Assert.Equal(FallbackFailureClassifier.Unavailable, answer.ErrorClass);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// An unanswered original outcome waits for the existing retry path: no seed
    /// search runs while any enabled step's outcome is not conclusive.
    /// </summary>
    [Fact]
    public async Task SavedPlan_Exhausted_TransientOutcomesWaitForRetryWithoutSeedSearch()
    {
        var root = Path.Join(Path.GetTempPath(), "seed-wait-retry-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var saved = settingsService.LoadSettings();
            saved.FallbackSearch = true;
            settingsService.SaveSettings(saved);

            var deezerResolver = new AlternateEditionDeezerResolver();
            var search = new DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService(
                BuildNeverUsedAppleCatalog(),
                NullLogger<DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService>.Instance,
                deezerFallbackTrackResolver: deezerResolver);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetPrivateField(service, "_settingsService", settingsService);
            SetPrivateField(service, "_trackIdentityResolver", new TransientMatrixResolver());
            SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
            SetPrivateField(service, "_fallbackSearchService", search);

            var item = CreateQueueItem();
            var intent = new DownloadIntent
            {
                SourceService = "spotify", SpotifyId = "sp-1", SourceUrl = string.Empty,
                Title = "Track", Artist = "Artist", Album = "Original Album", Isrc = string.Empty, DurationMs = 180000
            };
            var plan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", [], "direct_url") };
            var method = GetSavedPlanMethod();

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [item, intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.NotNull(result.Error);
            Assert.Null(result.FallbackSeedId);
            Assert.Equal(0, deezerResolver.CandidateCallCount);
            var answer = Assert.Single(result.FallbackHistory!);
            Assert.Equal(FallbackFailureClassifier.ProviderTimeout, answer.ErrorClass);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ConclusiveThenSeedMatrixResolver(bool acceptQobuz, bool acceptDeezer) : ITrackIdentityResolver
    {
        public List<TrackIdentityResolutionRequest> Requests { get; } = new();

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var isSeedPass = request.DeezerId == "777000" || request.Album == "The Album";
            if (!isSeedPass)
            {
                return Task.FromResult(TrackIdentityResolution.Empty(request) with
                {
                    Candidates =
                    [
                        new PlatformIdentityCandidate("qobuz", null, null, "central", false, "qobuz-unresolved",
                            LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty),
                        new PlatformIdentityCandidate("deezer", null, null, "central", false, "deezer-unresolved",
                            LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty)
                    ]
                });
            }

            var candidates = new List<PlatformIdentityCandidate>();
            string? qobuzId = null;
            string? qobuzUrl = null;
            if (acceptQobuz)
            {
                qobuzId = "888000";
                qobuzUrl = "https://play.qobuz.com/track/888000";
                candidates.Add(new PlatformIdentityCandidate("qobuz", qobuzId, qobuzUrl, "central", true, null));
            }
            else
            {
                candidates.Add(new PlatformIdentityCandidate("qobuz", null, null, "central", false, "qobuz-unresolved",
                    LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty));
            }

            if (acceptDeezer)
            {
                candidates.Add(new PlatformIdentityCandidate("deezer", "777000",
                    "https://www.deezer.com/track/777000", "central", true, null));
            }
            else
            {
                candidates.Add(new PlatformIdentityCandidate("deezer", null, null, "central", false, "deezer-unresolved",
                    LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty));
            }

            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = qobuzId,
                QobuzUrl = qobuzUrl,
                Candidates = candidates
            });
        }
    }

    private sealed class TransientMatrixResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                Candidates =
                [
                    new PlatformIdentityCandidate("deezer", null, null, "central", false, "deezer-timeout",
                        FailureClass: FallbackFailureClassifier.ProviderTimeout,
                        LookupEvidence:
                        [
                            new LookupRouteEvidence("deezer-native", true, false, false,
                                FallbackFailureClassifier.ProviderTimeout)
                        ])
                ]
            });
    }

    private static DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService BuildFallbackSearchService()
        => new(
            BuildNeverUsedAppleCatalog(),
            NullLogger<DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService>.Instance,
            deezerFallbackTrackResolver: new AlternateEditionDeezerResolver());

    private static DeezSpoTag.Services.Apple.AppleMusicCatalogService BuildNeverUsedAppleCatalog()
        => new(
            new NeverUsedHttpClientFactory(),
            new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance),
            NullLogger<DeezSpoTag.Services.Apple.AppleMusicCatalogService>.Instance,
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

    private sealed class NeverUsedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => throw new InvalidOperationException("The apple catalogue must not be contacted by the Deezer-only seed tests.");
    }

    /// <summary>One alternate-edition candidate for the same recording.</summary>
    private sealed class AlternateEditionDeezerResolver : IDeezerFallbackTrackResolver
    {
        public int CandidateCallCount { get; private set; }

        public Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
            => Task.FromResult<DeezSpoTag.Core.Models.Deezer.ApiTrack?>(null);

        public Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
        {
            CandidateCallCount++;
            return Task.FromResult<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>>(
            [
                new DeezSpoTag.Core.Models.Deezer.ApiTrack
                {
                    Id = "777000",
                    Title = title,
                    Isrc = string.Empty,
                    Duration = 180,
                    Artist = new DeezSpoTag.Core.Models.Deezer.ApiArtist { Name = artist },
                    Album = new DeezSpoTag.Core.Models.Deezer.ApiAlbum { Title = "The Album" }
                }
            ]);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavedPlan_EnforcesSnapshotEngineAndQualityBeforeResolution(bool engineEnabled, bool qualityEnabled)
    {
        var root = Path.Join(Path.GetTempPath(), "fallback-disabled-source-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settings = new DeezSpoTagSettings { Service = "custom" };
            settings.DownloadEngineOrder.Enabled = true;
            var amazon = settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "amazon");
            amazon.Enabled = engineEnabled;
            amazon.Qualities.Single(quality => quality.Quality == "OPUS").Enabled = qualityEnabled;
            var payload = new JsonObject
            {
                ["AutoIndex"] = 0,
                ["SourceSettingsSnapshot"] = System.Text.Json.JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(settings))
            };
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "amazon", "OPUS", [], "mapped_url"),
                new("step-1", "apple", "ALAC", [], "mapped_url")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), payload, plan, CancellationToken.None])!;

            Assert.Equal(1, resolver.CallCount); // All enabled quality steps share one recording lookup.
            Assert.Equal(plan, result.FallbackPlan);
            Assert.Equal(2, result.FallbackHistory!.Count);
            if (!engineEnabled || !qualityEnabled)
                Assert.Contains(result.FallbackHistory, attempt => attempt.StepId == "step-0"
                    && attempt.Status == "skipped" && attempt.ErrorClass == "source_disabled");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SavedPlan_CallerCancellationPropagates()
    {
        var root = Path.Join(Path.GetTempPath(), "fallback-pre-resolution-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var service = CreateService(new CancelingIdentityResolver());
            var method = GetSavedPlanMethod();
            var task = (Task<QueuePreResolutionPayload.ResolutionResult>)method.Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), new JsonObject { ["AutoIndex"] = 0 },
                    new List<FallbackPlanStep> { new("step-0", "amazon", "ULTRA_HD_FLAC", [], "mapped_url") }, cancellation.Token])!;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SavedPlan_WhenEveryProviderFailsReturnsUnavailableAfterVisitingEveryStep()
    {
        var root = Path.Join(Path.GetTempPath(), "fallback-pre-resolution-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-1", "apple", "ALAC", [], "mapped_url")
            };
            var task = (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            var result = await task;

            Assert.NotNull(result.Error);
            Assert.Equal(1, resolver.CallCount);
            Assert.Equal(2, result.FallbackHistory!.Count);
            Assert.All(result.FallbackHistory, attempt => Assert.Contains("Provider unavailable", attempt.Detail));
            var persisted = new JsonObject();
            QueuePreResolutionPayload.ApplyHistory(persisted, result);
            Assert.Equal(2, persisted["FallbackHistory"]!.AsArray().Count);
            Assert.Equal(plan, result.FallbackPlan);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Mary J. Blige", "Hate It Or Love It (Remix)", "FR8GV1829050", "deezer", "https://www.deezer.com/track/123", 236000)]
    [InlineData("Anne-Marie", "Cry", "GBAHS1800090", "apple", "https://music.apple.com/us/album/cry/123?i=456", 271000)]
    [InlineData("Anne-Marie", "Perfect To Me", "GBAHS1800795", "deezer", "https://www.deezer.com/track/789", 288000)]
    public async Task SavedPlan_UnresolvedSourceCannotBecomeApprovedQobuzIdentity(
        string artist, string title, string isrc, string source, string url, int duration)
    {
        var root = Path.Join(Path.GetTempPath(), "identity-handoff-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingFailingIdentityResolver();
            var service = CreateService(resolver);
            var intent = new DownloadIntent { Artist = artist, Title = title, Isrc = isrc, SourceService = source,
                SourceUrl = url, DurationMs = duration, WatchlistOrigin = "playlist" };
            var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "mapped_url") };
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject(), plan, CancellationToken.None])!;
            Assert.NotNull(result.Error);
            Assert.Null(result.SourceUrl);
            Assert.True(string.IsNullOrWhiteSpace(result.QobuzId));
            Assert.Equal(1, resolver.CallCount);
            Assert.Single(result.FallbackHistory!);
            Assert.Contains("Provider unavailable", result.FallbackHistory![0].Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolutionHistorySurvivesExistingPayloadApplication(bool failed)
    {
        var previous = new FallbackAttempt("step-0", "failed", "provider_timeout", "previous request timed out");
        var current = new FallbackAttempt("step-1", "skipped", "identity_unresolved", "qobuz quality=7: missing identity");
        var payload = QueuePreResolutionPayload.ParseOrEmpty(System.Text.Json.JsonSerializer.Serialize(new { FallbackHistory = new[] { previous } }));
        var result = new QueuePreResolutionPayload.ResolutionResult("qobuz", "https://play.qobuz.com/track/74444082", "7", 1,
            null, failed ? "identity_unresolved" : null, FallbackHistory: new[] { current });
        QueuePreResolutionPayload.ApplyHistory(payload, result);
        if (failed) QueuePreResolutionPayload.ApplyFailed(payload, result.Error!, DateTimeOffset.UtcNow);
        else QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);
        QueuePreResolutionPayload.ApplyHistory(payload, result);
        Assert.Equal(2, payload["FallbackHistory"]!.AsArray().Count);
    }

    [Fact]
    public void WatchlistEnqueueRetainsPendingTargetWithoutRequiringAnApprovedIdentity()
    {
        var type = typeof(DownloadIntentService).GetNestedType("EnqueueRoutingState", BindingFlags.NonPublic)!;
        var routing = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object?[] { "qobuz", false, false, new List<string>(), "qobuz", "7", null, false }, null)!;
        var method = typeof(DownloadIntentService).GetMethod("BuildPendingEnqueueTarget", BindingFlags.Static | BindingFlags.NonPublic)!;
        var target = method.Invoke(null, new object[]
        {
            new DownloadIntent { SourceUrl = "https://www.deezer.com/track/789", WatchlistOrigin = "playlist", Isrc = "GBAHS1800795" },
            routing, new DeezSpoTagSettings { Service = "qobuz" }
        })!;
        Assert.Equal("qobuz", target.GetType().GetProperty("Engine")!.GetValue(target));
        var resolution = ((string Engine, string? SourceUrl, string Message, string MappingSource))target.GetType().GetProperty("Resolution")!.GetValue(target)!;
        Assert.Null(resolution.SourceUrl);
        Assert.Equal("queue-pending", resolution.MappingSource);
    }

    [Theory]
    [InlineData("tidal-timeout", "provider_timeout")]
    [InlineData("tidal-error", "catalog_lookup_failed")]
    [InlineData("duration_mismatch", "identity_unresolved")]
    public async Task SavedPlan_PreservesCentralResolverRejectionReason(string reason, string expectedClass)
    {
        var root = Path.Join(Path.GetTempPath(), "central-rejection-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new RejectingIdentityResolver(reason));
            var intent = new DownloadIntent { SourceService = "spotify", SourceUrl = "https://open.spotify.com/track/source",
                Title = "Big Boy", Artist = "The Jackson Five", DurationMs = 176000 };
            var plan = new List<FallbackPlanStep> { new("step-0", "tidal", "LOSSLESS", [], "mapped_url") };
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject(), plan, CancellationToken.None])!;
            Assert.Contains(reason, result.Error);
            var failure = Assert.Single(result.FallbackHistory!);
            Assert.Equal("skipped", failure.Status);
            Assert.Equal(expectedClass, failure.ErrorClass);
            Assert.Contains(reason, failure.Detail);
            Assert.Null(result.SourceUrl);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ResolverError_ClassifiesFromSavedEvidenceInsteadOfStampingUnavailable()
    {
        // A queued item whose saved-plan resolution failed with a mapping timeout is a
        // recoverable failure, not a confirmed catalogue miss: the resolver must leave
        // the row failed (the shared evidence rule decides "unavailable"), so the
        // scheduler keeps retrying it.
        var root = Path.Join(Path.GetTempPath(), "resolver-evidence-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new RejectingIdentityResolver("tidal-timeout"));
            var resolver = new DownloadIntentQueuedPayloadResolver(service);
            var item = CreateQueueItem() with
            {
                Engine = "tidal",
                PayloadJson = """
                    {
                      "FallbackPlan": [
                        {"StepId": "step-0", "Engine": "tidal", "Quality": "LOSSLESS", "RequiredInputs": [], "ResolutionStrategy": "mapped_url"}
                      ]
                    }
                    """
            };

            var resolution = await resolver.ResolveAsync(item, CancellationToken.None);

            Assert.Equal("failed", resolution.Item.Status);
            Assert.NotNull(resolution.Error);
            Assert.Contains("tidal-timeout", resolution.Error, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class RejectingIdentityResolver(string reason) : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken ct)
            => Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                Candidates = new[] { new PlatformIdentityCandidate("tidal", null, null, "tidal-native", false, reason) }
            });
    }

    private static DownloadIntentService CreateService(ITrackIdentityResolver resolver)
    {
        var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        SetPrivateField(service, "_settingsService", new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        SetPrivateField(service, "_trackIdentityResolver", resolver);
        SetPrivateField(service, "_logger", NullLogger<DownloadIntentService>.Instance);
        return service;
    }

    private static MethodInfo GetSavedPlanMethod()
        => typeof(DownloadIntentService).GetMethod("ResolveQueuedPayloadFromSavedPlanAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task SavedPlan_MixedProviderOutcomesStayRecoverableAndKeepEveryCause()
    {
        // Replays the NAS row's six saved outcomes (catalogue 403 / mapping timeout /
        // missing approved URL, two qualities each) through the real saved-plan resolver.
        // None of these classes proves recording absence, so the row must stay recoverable
        // and the joined error must retain every cause instead of the last one only.
        var root = Path.Join(Path.GetTempPath(), "nas-six-outcome-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new MixedProviderRejectionIdentityResolver();
            var service = CreateService(resolver);
            var settings = new DeezSpoTagSettings();
            settings.DownloadEngineOrder.Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "qobuz").Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "tidal").Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "amazon").Enabled = true;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "apple").Enabled = false;
            settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "deezer").Enabled = false;
            var payload = new JsonObject
            {
                ["AutoIndex"] = 0,
                ["Quality"] = "7",
                ["SourceSettingsSnapshot"] = System.Text.Json.JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(settings))
            };
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "HI_RES", [], "isrc"),
                new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
                new("step-3", "qobuz", "6", [], "isrc"),
                new("step-4", "tidal", "LOSSLESS", [], "isrc"),
                new("step-5", "amazon", "HD_FLAC", [], "mapped_url")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem() with { Engine = "qobuz" }, CreateUnresolvedIntent(), payload, plan, CancellationToken.None])!;

            var history = result.FallbackHistory
                ?? throw new InvalidOperationException("The saved-plan result did not retain fallback history.");
            Assert.Equal(
                new[]
                {
                    "catalog_lookup_failed", "provider_timeout", "identity_unresolved",
                    "catalog_lookup_failed", "provider_timeout", "identity_unresolved"
                },
                history.Select(attempt => attempt.ErrorClass).ToArray());
            Assert.Equal(6, history.Count);
            // A rejected anonymous catalogue request must never be recorded as a
            // signed-session/authentication verdict for the step.
            Assert.DoesNotContain(history, attempt => attempt.ErrorClass == "authentication_required");
            // No cause is masked by the last failure (NAS showed only missing_url).
            Assert.Contains("catalog lookup failed", result.Error, StringComparison.Ordinal);
            Assert.Contains("tidal provider timed out", result.Error, StringComparison.Ordinal);
            Assert.Contains("amazon", result.Error, StringComparison.Ordinal);
            // One shared recording lookup for the whole attempt (the identity matrix is
            // recording-level work, independent of the quality steps).
            Assert.Equal(1, resolver.CallCount);
            Assert.Null(result.SourceUrl);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SavedPlan_Catalogue403FailureKeepsRetryEligibilityAndRecovery()
    {
        var root = Path.Join(Path.GetTempPath(), "nas-catalog-403-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var service = CreateService(new ThrowingCatalogue403IdentityResolver());
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "qobuz", "6", [], "isrc")
            };
            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), CreateUnresolvedIntent(), new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            // The anonymous catalogue 403 aggregate classifies as an operational catalogue
            // failure, not as authentication_required, and every step records the cause.
            Assert.Equal(2, result.FallbackHistory!.Count);
            Assert.All(result.FallbackHistory, attempt =>
            {
                Assert.Equal("catalog_lookup_failed", attempt.ErrorClass);
                Assert.Contains("Qobuz catalog lookup failed", attempt.Detail, StringComparison.Ordinal);
                Assert.Contains("403", attempt.Detail, StringComparison.Ordinal);
            });

            // The whole shape stays retry-eligible: the reconstructed failure history is a
            // temporary provider failure, so recovery continues beyond the ordinary attempt
            // budget, and the mixed outcomes do not prove whole-plan unavailability.
            var payload = new JsonObject();
            QueuePreResolutionPayload.ApplyHistory(payload, result);
            var persistedItem = CreateQueueItem() with
            {
                PayloadJson = payload.ToJsonString(),
                Error = result.FallbackHistory[0].Detail
            };
            var retryFailure = (AggregateException)typeof(DeezSpoTagApp)
                .GetMethod("ResolveRetryFailure", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [persistedItem])!;
            Assert.True(FallbackFailureClassifier.IsTemporaryProviderFailure(retryFailure));
            Assert.False(FallbackFailureClassifier.IsPlanUnavailable(plan, result.FallbackHistory));

            // A subsequent attempt whose catalogue lookup succeeds resolves the same
            // saved plan without bypassing the identity safeguards.
            var recoveredService = CreateService(new AcceptingQobuzIdentityResolver());
            SetPrivateField(recoveredService, "_qobuzTrackResolver", CreateValidatedQobuzResolver());
            SetPrivateField(recoveredService, "_activityLog", new NullActivityLogWriter());
            var recovered = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(recoveredService,
                [CreateQueueItem() with { Engine = "qobuz" }, CreateUnresolvedIntent(), new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;
            Assert.Null(recovered.Error);
            Assert.Equal("qobuz", recovered.Engine);
            Assert.Equal("7", recovered.Quality);
            Assert.Equal(0, recovered.AutoIndex);
            Assert.False(string.IsNullOrWhiteSpace(recovered.SourceUrl));
            Assert.False(string.IsNullOrWhiteSpace(recovered.QobuzId));
        }
        finally { Directory.Delete(root, true); }
    }

    private static QobuzTrackResolver CreateValidatedQobuzResolver()
    {
        var track = new DeezSpoTag.Core.Models.Qobuz.QobuzTrack
        {
            Id = 74444082, Title = "Track", ISRC = "USAAA1234567", Duration = 180,
            Performer = new DeezSpoTag.Core.Models.Qobuz.QobuzArtist { Name = "Artist" },
            Album = new DeezSpoTag.Core.Models.Qobuz.QobuzAlbum { Title = "Album" }
        };
        return new QobuzTrackResolver(new ValidatedQobuzMetadataService(track),
            Microsoft.Extensions.Options.Options.Create(new QobuzApiConfig
            {
                DefaultStore = "us-en",
                PreferredStores = new List<string> { "us-en" }
            }),
            NullLogger<QobuzTrackResolver>.Instance);
    }

    private sealed class ValidatedQobuzMetadataService(DeezSpoTag.Core.Models.Qobuz.QobuzTrack track) : IQobuzMetadataService
    {
        public Task<QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct) => Task.FromResult<QobuzTrack?>(track);
        public Task<QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct) => Task.FromResult<QobuzAlbum?>(null);
        public Task<QobuzArtist?> FindArtistByName(string name, CancellationToken ct) => Task.FromResult<QobuzArtist?>(null);
        public Task<List<QobuzTrack>> SearchTracks(string query, CancellationToken ct) => Task.FromResult(new List<QobuzTrack> { track });
        public Task<List<QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct) => Task.FromResult(new List<QobuzTrack>());
        public Task<List<QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct) => Task.FromResult(new List<QobuzTrack>());
        public Task<List<QobuzAlbum>> SearchAlbums(string query, CancellationToken ct) => Task.FromResult(new List<QobuzAlbum>());
        public Task<List<QobuzArtist>> SearchArtists(string query, CancellationToken ct) => Task.FromResult(new List<QobuzArtist>());
        public Task<QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct) => Task.FromResult<QobuzArtist?>(null);
        public Task<List<QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct) => Task.FromResult(new List<QobuzAlbum>());
        public Task<QobuzTrack?> GetTrack(int trackId, CancellationToken ct) => Task.FromResult<QobuzTrack?>(track);
        public Task<List<QobuzTrack>> GetAlbumPageTracks(string url, CancellationToken ct) => Task.FromResult(new List<QobuzTrack>());
    }

    private sealed class MixedProviderRejectionIdentityResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
        {
            CallCount++;
            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                Candidates =
                [
                    new PlatformIdentityCandidate("qobuz", null, null, "qobuz-native", false, "qobuz-error"),
                    new PlatformIdentityCandidate("tidal", null, null, "tidal-native", false, "tidal-timeout"),
                    new PlatformIdentityCandidate("amazon", null, null, "amazon-native", false, "amazon-unresolved")
                ]
            });
        }
    }

    private sealed class ThrowingCatalogue403IdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
            => Task.FromException<TrackIdentityResolution>(new AggregateException(
                "Qobuz catalog lookup failed",
                new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).",
                    null, System.Net.HttpStatusCode.Forbidden)));
    }

    /// <summary>
    /// The dispatch decision is released by the current step's validated identity, not by the
    /// completion of unrelated catalog work: preparation answers Qobuz while another platform
    /// is still in flight, and the walk dispatches Qobuz before that work finishes.
    /// </summary>
    [Fact]
    public async Task SavedPlan_DispatchesTheCurrentStepBeforeAnUnrelatedCatalogFinishes()
    {
        var root = Path.Join(Path.GetTempPath(), "causal-dispatch-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var resolver = new CountingCrossPlatformMatrixResolver();
            var service = CreateService(resolver);
            var preparation = new CausalPreparationCoordinator();
            SetPrivateField(service, "_preparationCoordinator", preparation);
            var intent = CreateUnresolvedIntent();
            intent.QobuzId = string.Empty;
            intent.DeezerId = "3466216111";
            var plan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "deezer", "9", [], "direct_url")
            };

            var result = await (Task<QueuePreResolutionPayload.ResolutionResult>)GetSavedPlanMethod().Invoke(service,
                [CreateQueueItem(), intent, new JsonObject { ["AutoIndex"] = 0 }, plan, CancellationToken.None])!;

            Assert.Null(result.Error);
            Assert.Equal("qobuz", result.Engine);
            // The unrelated catalog task was still running when Qobuz was dispatched.
            Assert.True(preparation.UnrelatedCatalogStillRunning);
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CausalPreparationCoordinator : IQueueIdentityPreparationCoordinator
    {
        public bool UnrelatedCatalogStillRunning { get; private set; }

        public void Wake()
        {
        }

        public Task<TrackIdentityResolution?> PrepareAsync(
            TrackIdentityResolutionRequest request,
            string recordingRevision,
            CancellationToken callerToken)
        {
            // The unrelated Amazon lookup is still pending when Qobuz is handed back.
            UnrelatedCatalogStillRunning = true;
            return Task.FromResult<TrackIdentityResolution?>(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = "74444082",
                QobuzUrl = "https://play.qobuz.com/track/74444082",
                Candidates =
                [
                    new PlatformIdentityCandidate("qobuz", "74444082", "https://play.qobuz.com/track/74444082", "central", true)
                ]
            });
        }
    }

    /// <summary>Qobuz is a conclusive negative; Tidal has no answer at all.</summary>
    private sealed class ConclusiveQobuzUnresolvedTidalResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                Candidates =
                [
                    new PlatformIdentityCandidate(
                        "qobuz", null, null, "qobuz-native", false,
                        Reason: "no matching qobuz recording",
                        LookupStatus: EngineLookupStatus.CompletedEmpty)
                ]
            });
    }

    private sealed class CountingAcceptingQobuzResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }
        public TrackIdentityResolutionRequest? LastRequest { get; private set; }
        public List<TrackIdentityResolutionRequest> Requests { get; } = new();

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            Requests.Add(request);
            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = "74444082",
                QobuzUrl = "https://play.qobuz.com/track/74444082",
                Candidates =
                [
                    new PlatformIdentityCandidate("qobuz", "74444082", "https://play.qobuz.com/track/74444082", "qobuz-native", true)
                ]
            });
        }
    }

    private sealed class BlockingPreparationCoordinator : IQueueIdentityPreparationCoordinator
    {
        private readonly TaskCompletionSource<bool> _requested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<TrackIdentityResolution?> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount { get; private set; }
        public TrackIdentityResolutionRequest? LastRequest { get; private set; }

        public void Wake()
        {
        }

        public Task<TrackIdentityResolution?> PrepareAsync(
            TrackIdentityResolutionRequest request,
            string recordingRevision,
            CancellationToken callerToken)
        {
            CallCount++;
            LastRequest = request;
            _requested.TrySetResult(true);
            return _release.Task.WaitAsync(callerToken);
        }

        public Task WaitUntilRequestedAsync() => _requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Release(TrackIdentityResolution resolution) => _release.TrySetResult(resolution);
    }

    private sealed class ImmediateQobuzPreparationCoordinator : IQueueIdentityPreparationCoordinator
    {
        public void Wake()
        {
        }

        public Task<TrackIdentityResolution?> PrepareAsync(
            TrackIdentityResolutionRequest request,
            string recordingRevision,
            CancellationToken callerToken)
            => Task.FromResult<TrackIdentityResolution?>(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = "74444082",
                QobuzUrl = "https://play.qobuz.com/track/74444082",
                Candidates = [new PlatformIdentityCandidate("qobuz", "74444082", "https://play.qobuz.com/track/74444082", "central", true)]
            });
    }

    private sealed class AcceptingQobuzIdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken token)
            => Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                Isrc = request.Isrc,
                QobuzUrl = "https://play.qobuz.com/track/74444082",
                Candidates =
                [
                    new PlatformIdentityCandidate("qobuz", "74444082", "https://play.qobuz.com/track/74444082", "qobuz-native", true, null)
                ]
            });
    }

    /// <summary>
    /// An item past its first retry whose metadata identity recovery completed - the state
    /// alternative-release discovery requires. Used only by tests that exercise seed discovery.
    /// </summary>
    private static JsonObject SeedEligiblePayload() => new()
    {
        ["AutoIndex"] = 0,
        // Retry 1 is metadata recovery; alternative-release search starts at retry 2.
        ["RetryGeneration"] = 2,
        ["IdentityPreparationStage"] = QueuePreResolutionPayload.MetadataRecoveryComplete
    };

    private static DownloadIntent CreateUnresolvedIntent() => new()
    {
        SourceService = "spotify", SourceUrl = string.Empty, Title = "Track", Artist = "Artist",
        Album = "Album", Isrc = "USAAA1234567", DurationMs = 180000
    };

    private static DownloadQueueItem CreateQueueItem() => new(
        Id: 0, QueueUuid: "saved-plan-test", Engine: "amazon", ArtistName: "Artist",
        TrackTitle: "Track", Isrc: "USAAA1234567", DeezerTrackId: "456",
        DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
        SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
        AppleAlbumId: null, AppleArtistId: null, DurationMs: 180000,
        DestinationFolderId: null, QualityRank: null, QueueOrder: null,
        Status: "queued", PayloadJson: null, Progress: 0, Downloaded: 0,
        Failed: 0, Error: null, CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow)
    {
        // A generation-2 payload is two consumed retries: the persisted row carries them.
        RetryAttemptCount = 2
    };

    private static void SetPrivateField(object instance, string name, object value)
        => typeof(DownloadIntentService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private sealed class FailingAmazonIdentityResolver(bool aggregateFailure) : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromException<TrackIdentityResolution>(aggregateFailure
                ? new AggregateException("catalog lookup failed", new InvalidOperationException("Amazon Music metadata session could not be initialized."))
                : new InvalidOperationException("Amazon Music metadata session could not be initialized."));
    }

    private sealed class CancelingIdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromCanceled<TrackIdentityResolution>(cancellationToken);
    }

    private sealed class MatrixlessIdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(TrackIdentityResolution.Empty(request));
    }

    private sealed class CountingFailingIdentityResolver : ITrackIdentityResolver
    {
        public int CallCount { get; private set; }

        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromException<TrackIdentityResolution>(new HttpRequestException("Provider unavailable"));
        }
    }

    [Fact]
    public void ResolveFallbackPlanSources_UsesRequestedTargetQuality_ForAutoService()
    {
        var settings = CreateAutoSettings();

        var resolved = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            new List<string> { "qobuz|6", "tidal|LOSSLESS", "apple|ALAC", "deezer|3" },
            "qobuz",
            "3",
            strict: false,
            includeDeezer: true);

        Assert.Equal("deezer|3", resolved[0]);
        Assert.Contains("deezer|3", resolved);
        Assert.Contains("deezer|1", resolved);
        Assert.DoesNotContain("qobuz|6", resolved);
    }

    [Fact]
    public void ResolveFallbackPlanSources_PreservesCrossEngineOrder_WhenAvailabilityIsKnown()
    {
        var settings = CreateAutoSettings();
        var resolved = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            new List<string> { "qobuz|6", "tidal|LOSSLESS", "apple|ALAC", "deezer|3" },
            "qobuz",
            requestedQuality: null,
            strict: false,
            includeDeezer: true);

        Assert.Contains("qobuz|6", resolved);
        Assert.Contains("tidal|LOSSLESS", resolved);
        Assert.Contains("apple|ALAC", resolved);
        Assert.Contains("deezer|3", resolved);
    }

    /// <summary>
    ///     An inactive Soulseek drops out of a resolved plan without reordering what remains.
    /// </summary>
    [Fact]
    public void AnIneligibleSoulseekIsOmittedWithoutReorderingTheRestOfThePlan()
    {
        var settings = CreateAutoSettings();
        var persisted = new List<string> { "qobuz|6", "tidal|LOSSLESS", "apple|ALAC", "soulseek|FLAC", "deezer|3" };

        var withSoulseek = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings, persisted, "qobuz", requestedQuality: null, strict: false, includeDeezer: true,
            soulseekEligible: true);

        var withoutSoulseek = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings, persisted, "qobuz", requestedQuality: null, strict: false, includeDeezer: true,
            soulseekEligible: false);

        Assert.DoesNotContain(withoutSoulseek, step => step.StartsWith("soulseek|", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            withSoulseek.Where(step => !step.StartsWith("soulseek|", StringComparison.OrdinalIgnoreCase)),
            withoutSoulseek);
    }

    /// <summary>
    ///     An inactive Soulseek contributes no step to an auto-mode plan, and takes nothing else with it.
    /// </summary>
    [Fact]
    public void AnIneligibleSoulseekIsAbsentFromAnAutoModePlan()
    {
        var settings = CreateAutoSettings();

        var eligible = DownloadSourceOrder.ResolveQualityAutoSources(
            settings, includeDeezer: true, targetQuality: null, soulseekEligible: true);
        var ineligible = DownloadSourceOrder.ResolveQualityAutoSources(
            settings, includeDeezer: true, targetQuality: null, soulseekEligible: false);

        Assert.Contains(eligible, step => step.StartsWith("soulseek|", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ineligible, step => step.StartsWith("soulseek|", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(ineligible);
    }

    /// <summary>
    ///     An explicitly-selected Soulseek step produces no Soulseek sources when there is no verified login.
    /// </summary>
    [Fact]
    public void APinnedSoulseekStepYieldsNothingWhileInactive()
    {
        // `engine` is honoured only when the service is explicitly set, so force it here: this is the
        // reader who picked Soulseek from the picker, which is the path a pinned step can travel.
        var settings = CreateAutoSettings();
        settings.Service = "soulseek";

        var sources = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            new List<string> { "soulseek|FLAC" },
            "soulseek",
            requestedQuality: "FLAC",
            strict: true,
            includeDeezer: true,
            soulseekEligible: false);

        // The one engine the reader picked contributes nothing, and no substitute appears in its place: a
        // pinned request must never become work on a different engine.
        Assert.Empty(sources);
    }

    [Fact]
    public void NormalizeEnqueueSettings_DoesNotForceFallbackBitrate_ForAutoService()
    {
        var settings = new DeezSpoTagSettings
        {
            Service = "auto",
            FallbackBitrate = false
        };

        InvokeNormalizeEnqueueSettings(settings);

        Assert.False(settings.FallbackBitrate);
    }

    [Fact]
    public void PrioritizeFallbackSourcesByHealth_KeepsCanonicalOrder_ForAutoService()
    {
        var settings = CreateAutoSettings();
        var tracker = new DownloadApiHealthTracker();
        tracker.ReportSuccess("qobuz");
        var sources = new List<string>
        {
            "qobuz|27",
            "tidal|HI_RES_LOSSLESS",
            "apple|ALAC",
            "qobuz|7",
            "qobuz|6"
        };

        var resolved = InvokePrioritizeFallbackSourcesByHealth(
            sources,
            settings,
            allowCrossEngineFallback: true,
            engine: "qobuz",
            tracker);

        Assert.Equal(sources, resolved);
    }

    [Fact]
    public void ResolveVisibleQueueEngine_UsesCustomOrderBeforeRecommendationSeedSource()
    {
        var settings = CreateCustomQobuzOnlySettings();
        var intent = new DownloadIntent
        {
            PreferredEngine = "auto",
            SourceService = "deezer",
            SourceUrl = "https://www.deezer.com/track/123",
            DeezerId = "123",
            Title = "Seed Track",
            Artist = "Seed Artist"
        };

        var engine = InvokeResolveVisibleQueueEngine(intent, settings, isPodcastIntent: false);

        Assert.Equal("qobuz", engine);
    }

    [Fact]
    public void ResolvePreferredQuality_UsesFirstEnabledCustomQuality()
    {
        var settings = CreateCustomQobuzOnlySettings();

        var quality = InvokeResolvePreferredQuality(settings, "qobuz");

        Assert.Equal("7", quality);
    }

    private static DeezSpoTagSettings CreateAutoSettings()
    {
        return new DeezSpoTagSettings
        {
            Service = "auto",
            QobuzQuality = "6",
            TidalQuality = "LOSSLESS",
            MaxBitrate = 3,
            AppleMusic = new AppleMusicSettings
            {
                PreferredAudioProfile = "ALAC"
            }
        };
    }

    private static DeezSpoTagSettings CreateCustomQobuzOnlySettings()
    {
        var settings = CreateAutoSettings();
        settings.QobuzQuality = "27";
        settings.DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault();
        settings.DownloadEngineOrder.Enabled = true;

        var qobuz = settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "qobuz");
        foreach (var quality in qobuz.Qualities)
        {
            quality.Enabled = quality.Quality == "7" || quality.Quality == "6";
        }

        foreach (var engine in settings.DownloadEngineOrder.Engines.Where(engine => engine.Engine != "qobuz"))
        {
            engine.Enabled = false;
        }

        return settings;
    }

    private static void InvokeNormalizeEnqueueSettings(DeezSpoTagSettings settings)
    {
        var method = typeof(DownloadIntentService).GetMethod(
            "NormalizeEnqueueSettings",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        method!.Invoke(null, new object[] { settings });
    }

    private static List<string> InvokePrioritizeFallbackSourcesByHealth(
        List<string> sources,
        DeezSpoTagSettings settings,
        bool allowCrossEngineFallback,
        string engine,
        IDownloadApiHealthTracker tracker)
    {
        var method = typeof(DownloadIntentService).GetMethod(
            "PrioritizeFallbackSourcesByHealth",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = method!.Invoke(null, new object[] { sources, settings, allowCrossEngineFallback, engine, tracker });
        Assert.NotNull(result);
        return Assert.IsAssignableFrom<List<string>>(result);
    }

    private static string InvokeResolveVisibleQueueEngine(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        bool isPodcastIntent)
    {
        var method = typeof(DownloadIntentService).GetMethod(
            "ResolveVisibleQueueEngine",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = method!.Invoke(null, new object[] { intent, settings, isPodcastIntent });
        return Assert.IsType<string>(result);
    }

    private static string? InvokeResolvePreferredQuality(DeezSpoTagSettings settings, string engine)
    {
        var method = typeof(DownloadIntentService).GetMethod(
            "ResolvePreferredQuality",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = method!.Invoke(null, new object[] { settings, engine });
        return Assert.IsType<string>(result);
    }
}
