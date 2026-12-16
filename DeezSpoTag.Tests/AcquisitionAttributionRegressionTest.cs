using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A validated recording whose AUDIO acquisition failed is Failed even when the upstream
/// cause is a generic provider_transient 404. The same class from a catalog lookup is not.
/// The acquisition attempt is produced by the real Amazon download path and the shared
/// failure recorder; no hand-built fallback history is the sole proof.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class AcquisitionAttributionRegressionTest
{
    private const string KnownAsin = "B09B93HVG2";

    private static List<FallbackPlanStep> Plan(params string[] stepIds)
        => stepIds.Select(stepId => new FallbackPlanStep(stepId, "amazon", "ULTRA_HD_FLAC", [], "direct_url")).ToList();

    [Fact]
    public void ProviderTransientAcquisitionWithValidatedIdentityIsFailed()
    {
        var attempts = new List<FallbackAttempt>
        {
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable, "qobuz absent", 36,
                FailureStage: FallbackFailureClassifier.LookupStage),
            new("step-1", "skipped", FallbackFailureClassifier.Unavailable, "tidal absent", 36,
                FailureStage: FallbackFailureClassifier.LookupStage),
            new("step-2", "failed", FallbackFailureClassifier.ProviderTransient,
                "Amazon download API failed with HTTP 404", 36,
                FailureStage: FallbackFailureClassifier.AcquisitionStage,
                ValidatedIdentity: KnownAsin, HttpStatusCode: 404),
            new("step-5", "failed", FallbackFailureClassifier.ProviderTransient,
                "Amazon download API failed with HTTP 404", 36,
                FailureStage: FallbackFailureClassifier.AcquisitionStage,
                ValidatedIdentity: KnownAsin, HttpStatusCode: 404)
        };

        Assert.Equal(DownloadOutcome.Failed,
            FallbackFailureClassifier.ResolveOutcome(Plan("step-0", "step-1", "step-2"), attempts, null, 36));
    }

    [Fact]
    public void ProviderTransientCatalogueLookupIsFailedUntilMatrixExhaustion()
    {
        var attempts = new List<FallbackAttempt>
        {
            new("step-0", "skipped", FallbackFailureClassifier.ProviderTransient,
                "catalog lookup HTTP 404", 36,
                FailureStage: FallbackFailureClassifier.LookupStage, HttpStatusCode: 404)
        };

        // No fourth badge: an unanswered catalogue is Failed, and only the ninth matrix
        // execution elevates it to Unavailable.
        Assert.Equal(DownloadOutcome.Failed,
            FallbackFailureClassifier.ResolveOutcome(Plan("step-0"), attempts, null, 36));
        Assert.Equal(DownloadOutcome.Unavailable,
            FallbackFailureClassifier.ResolveOutcome(Plan("step-0"), attempts, null, 36,
                matrixLookupFailureCount: FallbackFailureClassifier.MatrixLookupMaxExecutions));
    }

    [Fact]
    public void MatrixLookupFailure_OnlyWhenEveryEnabledStepCouldNotAnswer()
    {
        var plan = Plan("step-0", "step-1");
        var catalogueDown = new List<FallbackAttempt>
        {
            new("step-0", "skipped", FallbackFailureClassifier.CatalogLookupFailed, "catalog lookup failed: 500", 36,
                FailureStage: FallbackFailureClassifier.LookupStage),
            new("step-1", "skipped", FallbackFailureClassifier.QualityBelowRequested, "only 16-bit", 36,
                FailureStage: FallbackFailureClassifier.LookupStage)
        };
        Assert.True(FallbackFailureClassifier.IsMatrixLookupFailure(plan, catalogueDown, null, 36));

        var acquisitionFailed = new List<FallbackAttempt>
        {
            new("step-0", "failed", FallbackFailureClassifier.ProviderTransient, "HTTP 404", 36,
                FailureStage: FallbackFailureClassifier.AcquisitionStage, ValidatedIdentity: KnownAsin),
            new("step-1", "skipped", FallbackFailureClassifier.QualityBelowRequested, "only 16-bit", 36,
                FailureStage: FallbackFailureClassifier.LookupStage)
        };
        Assert.False(FallbackFailureClassifier.IsMatrixLookupFailure(plan, acquisitionFailed, null, 36));

        var identityDoubt = new List<FallbackAttempt>
        {
            new("step-0", "skipped", FallbackFailureClassifier.IdentityUnresolved, "ambiguous candidate", 36,
                FailureStage: FallbackFailureClassifier.LookupStage),
            new("step-1", "skipped", FallbackFailureClassifier.QualityBelowRequested, "only 16-bit", 36,
                FailureStage: FallbackFailureClassifier.LookupStage)
        };
        Assert.False(FallbackFailureClassifier.IsMatrixLookupFailure(plan, identityDoubt, null, 36));
    }

    [Fact]
    public void OldGenerationAcquisitionCannotRelabelCurrentLookupFailure()
    {
        var attempts = new List<FallbackAttempt>
        {
            new("step-2", "failed", FallbackFailureClassifier.ProviderTransient, "old acquisition", 12,
                FailureStage: FallbackFailureClassifier.AcquisitionStage, ValidatedIdentity: KnownAsin),
            new("step-0", "skipped", FallbackFailureClassifier.Unresolved, "current lookup unanswered", 36,
                FailureStage: FallbackFailureClassifier.LookupStage)
        };

        Assert.Equal(DownloadOutcome.Failed,
            FallbackFailureClassifier.ResolveOutcome(Plan("step-0", "step-2"), attempts, null, 36));
    }

    [Fact]
    public void UnansweredCurrentStepStillBlocksUnavailableAfterAcquisition()
    {
        var attempts = new List<FallbackAttempt>
        {
            new("step-2", "failed", FallbackFailureClassifier.ProviderTransient, "acquisition", 36,
                FailureStage: FallbackFailureClassifier.AcquisitionStage, ValidatedIdentity: KnownAsin),
            new("step-3", "skipped", FallbackFailureClassifier.Unresolved, "no resolvable URL", 36,
                FailureStage: FallbackFailureClassifier.LookupStage)
        };

        Assert.Equal(DownloadOutcome.Failed,
            FallbackFailureClassifier.ResolveOutcome(Plan("step-2", "step-3"), attempts, null, 36));
    }

    [Fact]
    public void ActivitiesProjection_FatumaAcquisitionIsFailedAndCatalogueTransientIsFailed()
    {
        const string knownIdAcquisition = """
            {
              "FallbackPlan":[
                {"StepId":"step-0","Engine":"qobuz","Quality":"7"},
                {"StepId":"step-1","Engine":"tidal","Quality":"HI_RES"},
                {"StepId":"step-2","Engine":"amazon","Quality":"ULTRA_HD_FLAC"}
              ],
              "FallbackHistory":[
                {"StepId":"step-0","Status":"skipped","ErrorClass":"unavailable","Detail":"absent","Generation":36,"LookupEvidence":null,"FailureStage":"lookup"},
                {"StepId":"step-1","Status":"skipped","ErrorClass":"unavailable","Detail":"absent","Generation":36,"LookupEvidence":null,"FailureStage":"lookup"},
                {"StepId":"step-2","Status":"failed","ErrorClass":"provider_transient","Detail":"Amazon download API failed with HTTP 404","Generation":36,"LookupEvidence":null,"FailureStage":"acquisition","ValidatedIdentity":"B09B93HVG2","HttpStatusCode":404}
              ],
              "RetryGeneration":36,"AmazonId":"B09B93HVG2","LyricsIdentityAmazonId":"B09B93HVG2"
            }
            """;
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var failed = Assert.IsType<Dictionary<string, object>>(method!.Invoke(
            null, [FailureItem("failed", "Amazon was temporarily unavailable.", knownIdAcquisition),
                new DeezSpoTagSettings(), null, null, null])!);
        Assert.Equal("failed", failed["displayOutcome"]);
        Assert.Equal("failed", failed["rawStatus"]);

        var catalogOnly = knownIdAcquisition
            .Replace("\"FailureStage\":\"acquisition\"", "\"FailureStage\":\"lookup\"")
            .Replace("\"ValidatedIdentity\":\"B09B93HVG2\",", string.Empty);
        var catalogFailed = Assert.IsType<Dictionary<string, object>>(method.Invoke(
            null, [FailureItem("failed", "Amazon was temporarily unavailable.", catalogOnly),
                new DeezSpoTagSettings(), null, null, null])!);
        Assert.Equal("failed", catalogFailed["displayOutcome"]);
    }

    [Fact]
    public async Task RealAmazonAcquisition404_RecordsStageCauseAndSurvivesSqliteReopen()
    {
        var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), "fatuma-attribution-" + System.IO.Path.GetRandomFileName());
        System.IO.Directory.CreateDirectory(root);
        try
        {
            using var config = new TestConfigRootScope(root);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={System.IO.Path.Join(root, "queue.db")}",
                ["DataDirectory"] = root
            }).Build();
            var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
            var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            using var services = new ServiceCollection().BuildServiceProvider();
            var listener = new DeezSpoTagListener();
            var retry = new DownloadRetryScheduler(repository, settings, new NullActivityLogWriter(), listener,
                NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
            var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<AmazonQueueItem>(
                repository, new NullActivityLogWriter(), listener, retry, services,
                async (uuid, _, p, ct) =>
                {
                    // Production TryAdvance persists the mutated payload before deciding; our
                    // controlled advance ends the walk but must keep the recorded attempt.
                    await repository.UpdatePayloadAsync(uuid, JsonSerializer.Serialize(p), ct);
                    return false;
                }, p => p.ToQueuePayload(), "amazon", NullLogger.Instance);

            // The exception comes from the production Amazon acquisition path under a
            // controlled HTTP response: generic 404, no provider absence contract.
            var sessions = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
            // Production entry points register the scope first; the seeded session must
            // carry the same fingerprint the downloader's client will present.
            await sessions.RegisterScopeAsync(new ZarzSessionClientOptions(
                "amazon", "Amazon", "amzn@2.3.12", "https://api.zarz.moe/v2", "/dl/amazeamazeamaze", "amazeamazeamaze",
                ZarzSignedSessionContract.BuildBootstrapQuery,
                ZarzSignedSessionContract.ResolveVerificationUrl,
                ZarzSignedSessionContract.ExchangeGrantAsync,
                ZarzSignedSessionContract.RefreshPath), CancellationToken.None);
            await sessions.EnsureSessionAsync("amazon", (_, _) => Task.FromResult(
                new ZarzSessionBootstrapResult(
                    new ZarzSignedSession
                    {
                        InstallId = "fixture", SessionId = "fixture", SessionSecret = "fixture-secret",
                        ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
                    }, null)), CancellationToken.None);
            using var handler = new GenericUpstream404Handler();
            using var client = new HttpClient(handler);
            var downloader = new AmazonDownloadService(
                NullLogger<AmazonDownloadService>.Instance, new Registry(), sessions);
            typeof(AmazonDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(downloader, client);
            var request = new AmazonDownloadRequest
            {
                AmazonId = KnownAsin, TrackName = "Fatuma", ArtistName = "Ethic Entertainment",
                AlbumName = "Album", DurationSeconds = 180, Quality = "HD_FLAC",
                OutputDir = System.IO.Path.Join(root, "downloads"), FilenameFormat = "{artist} - {title}"
            };
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
                downloader.DownloadAsync(request, false, null, null, CancellationToken.None));
            Assert.Equal(HttpStatusCode.NotFound, failure.StatusCode);
            Assert.True(handler.TransferAttempts >= 1);

            var payload = new AmazonQueueItem
            {
                Id = Guid.NewGuid().ToString("N"), SourceService = "amazon",
                SourceUrl = $"https://music.amazon.com/tracks/{KnownAsin}",
                Title = "Fatuma", Artist = "Ethic Entertainment", Album = "Album",
                Isrc = "QZPYN2109553", AmazonId = KnownAsin, Quality = "HD_FLAC",
                ContentType = "stereo", AutoIndex = 0, RetryGeneration = 7,
                FallbackPlan = [new("step-0", "amazon", "HD_FLAC", [], "direct_url")]
            };
            await repository.EnqueueAsync(new DownloadQueueItem(
                Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
                TrackTitle: payload.Title, Isrc: payload.Isrc, DeezerTrackId: null,
                DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
                SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
                AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
                DestinationFolderId: null, QualityRank: null, QueueOrder: null,
                Status: "running", PayloadJson: JsonSerializer.Serialize(payload), Progress: 0,
                Downloaded: 0, Failed: 0, Error: null, CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow));

            await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);

            // Reopen the SQLite row with a fresh repository and deserialize from persisted JSON.
            var reopened = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
            var stored = await reopened.GetByUuidAsync(payload.Id, CancellationToken.None);
            Assert.NotNull(stored);
            var replay = JsonSerializer.Deserialize<AmazonQueueItem>(stored!.PayloadJson!)!;
            var attempt = Assert.Single(replay.FallbackHistory);
            Assert.Equal(FallbackFailureClassifier.ProviderTransient, attempt.ErrorClass);
            Assert.Equal(FallbackFailureClassifier.AcquisitionStage, attempt.FailureStage);
            Assert.Equal(KnownAsin, attempt.ValidatedIdentity);
            Assert.Equal(404, attempt.HttpStatusCode);
            Assert.Null(attempt.ProviderContract); // generic upstream error carries no contract
            Assert.Equal(7, attempt.Generation);

            var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
            var projected = Assert.IsType<Dictionary<string, object>>(method!.Invoke(
                null, [FailureItem("failed", "Amazon was temporarily unavailable.", stored.PayloadJson!),
                    new DeezSpoTagSettings(), null, null, null])!);
            Assert.Equal("failed", projected["displayOutcome"]);
        }
        finally
        {
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UnrelatedPositive_StillResolvesAndDownloadsTheCorrectRecording()
    {
        var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), "fatuma-positive-" + System.IO.Path.GetRandomFileName());
        System.IO.Directory.CreateDirectory(root);
        try
        {
            using var config = new TestConfigRootScope(root);
            var fixture = System.IO.Path.Join(root, "fixture.flac");
            var start = new System.Diagnostics.ProcessStartInfo("ffmpeg")
            {
                RedirectStandardError = true, UseShellExecute = false
            };
            foreach (var argument in new[]
            {
                "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "1", "-c:a", "flac", "-y", fixture
            })
            {
                start.ArgumentList.Add(argument);
            }
            using (var process = System.Diagnostics.Process.Start(start)!)
            {
                var errors = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, await errors);
            }
            var audio = await System.IO.File.ReadAllBytesAsync(fixture);
            var sessions = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
            // Production entry points register the scope first; the seeded session must
            // carry the same fingerprint the downloader's client will present.
            await sessions.RegisterScopeAsync(new ZarzSessionClientOptions(
                "amazon", "Amazon", "amzn@2.3.12", "https://api.zarz.moe/v2", "/dl/amazeamazeamaze", "amazeamazeamaze",
                ZarzSignedSessionContract.BuildBootstrapQuery,
                ZarzSignedSessionContract.ResolveVerificationUrl,
                ZarzSignedSessionContract.ExchangeGrantAsync,
                ZarzSignedSessionContract.RefreshPath), CancellationToken.None);
            await sessions.EnsureSessionAsync("amazon", (_, _) => Task.FromResult(
                new ZarzSessionBootstrapResult(
                    new ZarzSignedSession
                    {
                        InstallId = "fixture", SessionId = "fixture", SessionSecret = "fixture-secret",
                        ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
                    }, null)), CancellationToken.None);
            using var handler = new CanonicalRecoveryHandler(audio);
            using var client = new HttpClient(handler);
            var downloader = new AmazonDownloadService(
                NullLogger<AmazonDownloadService>.Instance, new Registry(), sessions, new CanonicalResolver());
            typeof(AmazonDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(downloader, client);
            // URL-only provenance: no saved ID on the request, so validated canonical
            // recovery remains available. Saved-ID requests never take this path.
            var request = new AmazonDownloadRequest
            {
                AmazonId = string.Empty, ServiceUrl = "https://music.amazon.com/tracks/B000000001",
                TrackName = "Song", ArtistName = "Artist", AlbumName = "Album",
                DurationSeconds = 1, Quality = "HD_FLAC",
                OutputDir = System.IO.Path.Join(root, "downloads"), FilenameFormat = "{artist} - {title}"
            };

            var result = await downloader.DownloadAsync(request, false, null, null, CancellationToken.None);

            Assert.True(System.IO.File.Exists(result));
            Assert.Contains("Artist", System.IO.Path.GetFileName(result));
            Assert.Contains("Song", System.IO.Path.GetFileName(result));
            Assert.Equal(["B000000001", "B000000002"], handler.Asins);
            using var tagged = TagLib.File.Create(result);
            Assert.True(tagged.Properties.Duration.TotalSeconds > 0);
        }
        finally
        {
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    private static DownloadQueueItem FailureItem(string status, string error, string payload) => new(
        Id: 1, QueueUuid: "fatuma-attribution", Engine: "amazon", ArtistName: "Ethic Entertainment",
        TrackTitle: "Fatuma", Isrc: null, DeezerTrackId: null, DeezerAlbumId: null,
        DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null,
        SpotifyArtistId: null, AppleTrackId: null, AppleAlbumId: null,
        AppleArtistId: null, DurationMs: null, DestinationFolderId: null,
        QualityRank: null, QueueOrder: null, ContentType: "stereo",
        FinalizationStatus: null, EnrichmentStatus: null, Status: status,
        PayloadJson: payload, Progress: 0, Downloaded: 0, Failed: 0,
        Error: error, CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow);

    private sealed class GenericUpstream404Handler : HttpMessageHandler
    {
        public int TransferAttempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ticket":"fixture-ticket"}""")
                });
            }
            if (path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal))
            {
                TransferAttempts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":"Upstream request failed"}""")
                });
            }
            throw new InvalidOperationException("Unexpected request to " + request.RequestUri);
        }
    }

    private sealed class CanonicalResolver : IAmazonFallbackTrackResolver
    {
        public Task<AmazonFallbackTrackResolution?> ResolveAmazonCanonicalTrackAsync(
            string amazonId, string title, string artist, string? album, int? durationMs,
            string? isrc, CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(
                new AmazonFallbackTrackResolution("B000000002", "https://music.amazon.com/tracks/B000000002"));

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc, CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(null);

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc, string? amazonId,
            CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(null);
    }

    private sealed class CanonicalRecoveryHandler(byte[] audio) : HttpMessageHandler
    {
        public List<string> Asins { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"ticket":"fixture-ticket"}""") };
            }
            if (path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var asin = body.RootElement.GetProperty("asin").GetString()!;
                Asins.Add(asin);
                return string.Equals(asin, "B000000001", StringComparison.Ordinal)
                    ? new(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent(
                            """{"origin":"provider","code":"TRACK_NOT_FOUND","retryable":false,"retry_mode":"none"}""")
                    }
                    : new(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"audio":{"url":"https://audio.invalid/fixture.flac","codec":"flac"}}""")
                    };
            }
            Assert.Equal("audio.invalid", request.RequestUri.Host);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) };
        }
    }

    private sealed class Registry : DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry
    {
        public Task<IReadOnlyList<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider>> GetProvidersAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider>>(
                [new("fixture", "fixture", "download", "", null, null, true, "ready", null, null, null, null, null, null)]);
        public Task<IReadOnlyList<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider>> CheckEnabledProvidersAsync(CancellationToken ct) => GetProvidersAsync(ct);
        public Task<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider?> SetEnabledAsync(string id, bool enabled, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordSuccessAsync(string id, long ms, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string id, string category, long ms, CancellationToken ct) => Task.CompletedTask;
    }
}
