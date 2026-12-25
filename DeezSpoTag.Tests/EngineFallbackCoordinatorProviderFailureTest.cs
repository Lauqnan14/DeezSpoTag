using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class EngineFallbackCoordinatorProviderFailureTest : IDisposable
{
    [Theory]
    [InlineData(" track_unavailable ", FallbackFailureClassifier.Unavailable)]
    [InlineData(" quality_unavailable ", FallbackFailureClassifier.QualityBelowRequested)]
    public void ProviderContract_NormalizationSurvivesFailureClassification(string code, string expected)
    {
        var body = JsonSerializer.Serialize(new { origin = " Provider ", code, retryable = false, retry_mode = " NONE " });
        var failure = new HttpRequestException("Provider HTTP 404", null, HttpStatusCode.NotFound);
        FallbackFailureClassifier.AttachProviderErrorContract(failure, body);
        Assert.Equal(expected, FallbackFailureClassifier.Classify(failure));
    }

    private readonly string _root = Path.Join(Path.GetTempPath(), "fallback-provider-" + Path.GetRandomFileName());

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task SecondaryAtmosTransientAcquisition_RequeuesSelectedTidalStep(int status)
    {
        var settings = _settings.LoadSettings();
        settings.MaxRetries = 3;
        settings.MultiQuality = new MultiQualityDownloadSettings
        {
            Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal", AtmosFallbackEnabled = false
        };
        settings.DownloadEngineOrder.Enabled = true;
        foreach (var engine in settings.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engine.Engine == "tidal";
            foreach (var quality in engine.Qualities)
                quality.Enabled = quality.Quality == "LOSSLESS";
        }
        _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.Engine = "tidal";
        payload.Quality = "DOLBY_ATMOS";
        payload.ContentType = "atmos";
        payload.QualityBucket = "atmos";
        payload.MultiQualityAtmosSecondary = true;
        payload.TidalId = "247387560";
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(settings);
        payload.FallbackPlan = [new("step-0", "tidal", "DOLBY_ATMOS", [], "mapped_url")];
        payload.FallbackHistory.Clear();
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var coordinator = BuildCoordinator(new ThrowingAmazonResolver(false));
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (uuid, engine, p, ct) => coordinator.TryAdvanceAsync(uuid, engine, p, ct),
            p => p.ToQueuePayload(), "tidal", NullLogger.Instance);
        var failure = new HttpRequestException("Synthetic provider response", null, (HttpStatusCode)status);
        var retryAt = DateTimeOffset.UtcNow.AddSeconds(37);
        FallbackFailureClassifier.AttachProviderRetryAfterUtc(failure, retryAt);

        await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);

        var row = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(1, row.RetryAttemptCount);
        Assert.True(row.RetryNextAtUtc >= retryAt);
        var saved = JsonSerializer.Deserialize<QobuzQueueItem>(row.PayloadJson!)!;
        Assert.Equal("tidal", Assert.Single(saved.FallbackPlan).Engine);
        Assert.Equal("DOLBY_ATMOS", saved.FallbackPlan[0].Quality);
        var attempt = Assert.Single(saved.FallbackHistory);
        Assert.Equal(status, attempt.HttpStatusCode);
        Assert.Equal(FallbackFailureClassifier.AcquisitionStage, attempt.FailureStage);
        Assert.Equal(retryAt, attempt.RetryAfterUtc);
    }

    [Fact]
    public void SecondaryAtmosCooldown_UsesSelectedRouteWithoutClaimingRecordingAbsence()
    {
        var settings = _settings.LoadSettings();
        settings.MultiQuality = new MultiQualityDownloadSettings
        {
            Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal", AtmosFallbackEnabled = false
        };
        settings.DownloadEngineOrder.Enabled = true;
        var tidal = settings.DownloadEngineOrder.Engines.Find(engine => engine.Engine == "tidal")!;
        tidal.Enabled = true;
        tidal.Qualities.Find(quality => quality.Quality == "DOLBY_ATMOS")!.Enabled = false;
        var now = DateTimeOffset.UtcNow;
        var until = now.AddSeconds(37);
        var plan = new List<FallbackPlanStep> { new("step-0", "tidal", "DOLBY_ATMOS", [], "mapped_url") };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "failed", "provider_rate_limited", "provider cooldown", Generation: 0,
                FailureStage: "acquisition", ValidatedIdentity: "247387560", RetryAfterUtc: until, DeferredBeforeRequest: true)
        };
        Assert.True(FallbackFailureClassifier.TryGetDeferredRetryUntil(plan, history,
            QueueSourceSettingsSnapshot.Capture(settings), 0, now, out var actual,
            multiQualityAtmosSecondary: true, contentType: "atmos", qualityBucket: "atmos"));
        Assert.Equal(until, actual);
    }

    [Fact]
    public async Task WrappedAcquisitionBudgetTimeout_RecordsCausalDetailThroughQueuePersistence()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 1; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.FallbackPlan = [new("step-0", "tidal", "LOSSLESS", [], "direct_url")];
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            async (uuid, _, p, ct) =>
            {
                await _repository.UpdatePayloadAsync(uuid, JsonSerializer.Serialize(p), ct);
                return false;
            }, p => p.ToQueuePayload(), "tidal", NullLogger.Instance);
        var failure = new InvalidOperationException("All enabled Tidal download providers failed to return a usable manifest.",
            new TimeoutException("Stream resolution budget exhausted."));
        await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);
        var row = (await _repository.GetByUuidAsync(payload.Id))!;
        var replay = JsonSerializer.Deserialize<QobuzQueueItem>(row.PayloadJson!)!;
        var attempt = Assert.Single(replay.FallbackHistory);
        Assert.Equal(FallbackFailureClassifier.ProviderTimeout, attempt.ErrorClass);
        Assert.Equal(FallbackFailureClassifier.AcquisitionStage, attempt.FailureStage);
        Assert.Contains("Stream resolution budget exhausted.", attempt.Detail);
        Assert.Contains("Stream resolution budget exhausted.", row.Error);
        Assert.DoesNotContain("usable manifest", attempt.Detail);
        Assert.Equal("queued", row.Status);
        Assert.Equal(1, row.RetryAttemptCount);
    }

    [Fact]
    public void WrappedParserBudget_RemainsInternalInsteadOfProviderTimeout()
    {
        var failure = new InvalidOperationException("Tidal manifest failed",
            new System.Text.RegularExpressions.RegexMatchTimeoutException("manifest", ".*", TimeSpan.FromMilliseconds(1)));
        Assert.Equal(FallbackFailureClassifier.InternalParserFailure, FallbackFailureClassifier.Classify(failure));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquisitionDiagnostics_DoNotPersistUntrustedTimeoutProse_AndKeepResolutionSummary(bool summary)
    {
        var payload = BuildPayload();
        payload.FallbackPlan = [new("step-0", "tidal", "LOSSLESS", [], "direct_url")];
        payload.ResolutionError = summary ? "Tidal (LOSSLESS) timed out." : "";
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            async (uuid, _, p, ct) =>
            {
                await _repository.UpdatePayloadAsync(uuid, JsonSerializer.Serialize(p), ct);
                return false;
            }, p => p.ToQueuePayload(), "tidal", NullLogger.Instance);
        var failure = new InvalidOperationException("wrapper",
            new InvalidOperationException("manifest wrapper",
                new TimeoutException("https://cdn.invalid/secret?token=do-not-persist")));
        await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);
        var row = (await _repository.GetByUuidAsync(payload.Id))!;
        var attempt = Assert.Single(JsonSerializer.Deserialize<QobuzQueueItem>(row.PayloadJson!)!.FallbackHistory);
        Assert.Equal(FallbackFailureClassifier.ProviderTimeout, attempt.ErrorClass);
        Assert.DoesNotContain("do-not-persist", attempt.Detail);
        Assert.DoesNotContain("budget exhausted", attempt.Detail);
        Assert.Equal(summary ? payload.ResolutionError : attempt.Detail, row.Error);
    }
    private readonly TestConfigRootScope _configScope;
    private readonly DownloadQueueRepository _repository;
    private readonly DeezSpoTagSettingsService _settings;

    public EngineFallbackCoordinatorProviderFailureTest()
    {
        Directory.CreateDirectory(_root);
        _configScope = new TestConfigRootScope(_root);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
            ["DataDirectory"] = _root
        }).Build();
        _repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        _settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
    }

    [Fact]
    public async Task TemporaryProviderFailure_StaysRecoverableButHonorsTheAttemptCap()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 1; _settings.SaveSettings(settings);
        var payload = BuildPayload(); payload.FallbackPlan = [new("step-0", "qobuz", "7", [], "isrc")]; payload.Quality = "7";
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);
        var failure = new HttpRequestException("Provider HTTP 503", null, HttpStatusCode.ServiceUnavailable);

        // One bounded retry is allowed (initial + MaxRetries = 2 executions). The failure
        // requeues the row immediately in the queued state, gated by the provider's
        // temporary-outage window; the pass ordering spaces attempts.
        await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);
        var requeued = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", requeued.Status);
        Assert.Equal(1, requeued.RetryAttemptCount);
        Assert.NotNull(requeued.RetryNextAtUtc);

        // The next failure is beyond the cap: the final run is over and the row fails, but it
        // remains a recoverable temporary failure rather than a fabricated unavailability.
        await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);
        Assert.Equal("failed", (await _repository.GetByUuidAsync(payload.Id))!.Status);
        Assert.True(FallbackFailureClassifier.IsTemporaryProviderFailure(failure));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminalFailure_AllUsableStepsDeferred_DoesNotConsumeRetryBudget(bool allStepsDeferred)
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 1; _settings.SaveSettings(settings);
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(3);
        var payload = BuildPayload();
        payload.Engine = "tidal";
        payload.SourceService = "tidal";
        payload.Quality = "LOSSLESS";
        payload.AutoIndex = 1;
        payload.FallbackPlan =
        [
            new("step-0", "amazon", "HD_FLAC", [], "mapped_url"),
            new("step-1", "tidal", "LOSSLESS", [], "mapped_url")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.ProviderTransient,
                "amazon HD_FLAC: Amazon provider is cooling down until its advertised retry time.",
                RetryAfterUtc: retryAt, DeferredBeforeRequest: allStepsDeferred)
        ];
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "tidal", NullLogger.Instance);
        var failure = new InvalidOperationException(
            "No Tidal download provider is currently available: zarz cooling down until 04:03:00 UTC (Provider check timed out.)");
        FallbackFailureClassifier.AttachProviderDeferral(failure, retryAt);

        await EngineAudioPostDownloadHelper.HandleFailureAsync(failure, payload.Id, payload, context, CancellationToken.None);

        var row = (await _repository.GetByUuidAsync(payload.Id))!;
        // A deferral holds the row QUEUED with a future eligibility instant. A generation
        // whose every usable step stopped before dispatch re-enters fresh (nothing consumed);
        // a real failed step inside the generation requeues through the bounded budget.
        Assert.Equal("queued", row.Status);
        Assert.Equal(allStepsDeferred ? 0 : 1, row.RetryAttemptCount);
        Assert.NotNull(row.RetryNextAtUtc);
        Assert.True(row.RetryNextAtUtc!.Value > DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.True(row.RetryNextAtUtc.Value < DateTimeOffset.UtcNow.AddMinutes(4));
    }

    [Fact]
    public async Task NasSixOutcomeFailureStaysRecoverableAndHonorsAttemptCap()
    {
        // Mirrors the NAS stranded row: six skipped outcomes (catalogue 403 / mapping
        // timeout / missing URL, two qualities each) with no step proving absence. The
        // reconstructed failure history is a temporary provider failure, so the row stays
        // recoverable and the due sweep restarts the saved plan from step-0. The attempt
        // budget is a hard cap: no provider-recovery bypass schedules retries forever.
        var payload = BuildPayload();
        payload.Engine = "amazon";
        payload.SourceService = "amazon";
        payload.Quality = "HD_FLAC";
        payload.AutoIndex = 5;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
            new("step-3", "qobuz", "6", [], "isrc"),
            new("step-4", "tidal", "LOSSLESS", [], "isrc"),
            new("step-5", "amazon", "HD_FLAC", [], "mapped_url")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", "catalog_lookup_failed", "qobuz quality=7: qobuz catalog lookup failed: 403 (Forbidden)"),
            new("step-1", "skipped", "provider_timeout", "tidal quality=HI_RES: Unable to resolve mapping for requested engine. tidal provider timed out: tidal-timeout"),
            new("step-2", "skipped", "identity_unresolved", "amazon quality=ULTRA_HD_FLAC: missing_url"),
            new("step-3", "skipped", "catalog_lookup_failed", "qobuz quality=6: qobuz catalog lookup failed: 403 (Forbidden)"),
            new("step-4", "skipped", "provider_timeout", "tidal quality=LOSSLESS: Unable to resolve mapping for requested engine. tidal provider timed out: tidal-timeout"),
            new("step-5", "skipped", "identity_unresolved", "amazon quality=HD_FLAC: missing_url")
        ];
        await EnqueueAsync(payload);
        await _repository.UpdateStatusAsync(payload.Id, "failed", "amazon quality=ULTRA_HD_FLAC: missing_url");

        var item = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(item);
        var retryFailure = (AggregateException)typeof(DeezSpoTagApp)
            .GetMethod("ResolveRetryFailure", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [item])!;
        Assert.True(FallbackFailureClassifier.IsTemporaryProviderFailure(retryFailure));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(payload.FallbackPlan, payload.FallbackHistory));

        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());

        // Two attempts are already spent, so this third retry is still inside the cap.
        await using (var db = new SqliteConnection($"Data Source={Path.Join(_root, "queue.db")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_attempt_count = 2 WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", payload.Id);
            await command.ExecuteNonQueryAsync();
        }
        Assert.True(await retry.ScheduleRetryAsync(payload.Id, "amazon", item.Error ?? "missing_url"));
        var requeued = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", requeued.Status);
        Assert.Equal(3, requeued.RetryAttemptCount);

        // The counter is at the cap: scheduling is refused and the row stays queued — its
        // final pass (the fourth execution) is still owed. Only a real failure of that pass
        // ends the cycle terminally.
        Assert.False(await retry.ScheduleRetryAsync(payload.Id, "amazon", item.Error ?? "missing_url"));
        Assert.Equal("queued", (await _repository.GetByUuidAsync(payload.Id))!.Status);

        // The final pass runs and fails: the run is over, the row fails terminally, and no
        // sweep or timer releases it again.
        Assert.True(await _repository.UpdateStatusAsync(payload.Id, "failed", "final pass failed", cancellationToken: CancellationToken.None));
        Assert.False(await retry.ScheduleRetryAsync(payload.Id, "amazon", item.Error ?? "missing_url"));
        var finalRow = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("failed", finalRow.Status);
        Assert.Equal(3, finalRow.RetryAttemptCount);

        // The compatibility sweep has nothing to migrate and must not release a failed row.
        Assert.False(await retry.RunRetrySweepAsync());
        Assert.Equal("failed", (await _repository.GetByUuidAsync(payload.Id))!.Status);

        var verificationService = new VerificationRetryService(
            _repository,
            new PublicApiSessionVerificationStore(_settings),
            _settings,
            new NullActivityLogWriter(),
            NullLogger<VerificationRetryService>.Instance);
        var prepareMethod = typeof(DownloadRetryScheduler).GetMethod(
            "PreparePersistedRetryPlanAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Equal(1, await verificationService.OnSessionVerifiedAsync("qobuz",
            async (uuid, epoch, _, token) =>
            {
                var observed = await _repository.GetByUuidAsync(uuid, token);
                if (observed is null) return false;
                var preparedTask = (System.Threading.Tasks.Task)prepareMethod.Invoke(retry, [observed, token])!;
                await preparedTask;
                var preparation = preparedTask.GetType().GetProperty("Result")!.GetValue(preparedTask)!;
                var preparedPayload = (string?)preparation.GetType().GetProperty("PayloadJson")!.GetValue(preparation);
                var preparedEngine = (string?)preparation.GetType().GetProperty("Engine")!.GetValue(preparation);
                return await _repository.TryRequeueVerifiedRetryAsync(
                    observed, preparedPayload, preparedEngine, 3, epoch, token);
            }));
        var verifiedRelease = await _repository.GetByUuidAsync(payload.Id);
        Assert.Equal("queued", verifiedRelease!.Status);
        Assert.Equal("qobuz", verifiedRelease.Engine);
        var restarted = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(verifiedRelease.PayloadJson!);
        Assert.NotNull(restarted);
        Assert.Equal(0, restarted!.AutoIndex);
        Assert.Equal("qobuz", restarted.Engine);
        // The retry restarts the saved plan under a new generation; every prior attempt
        // stays as diagnostic history instead of being erased.
        Assert.Equal(6, restarted.FallbackHistory.Count);
        // The saved plan was refreshed twice under live settings — once at the schedule-time
        // requeue and once at the verified release — so the generation advanced by two.
        Assert.Equal(2, restarted.RetryGeneration);
        Assert.All(restarted.FallbackHistory, attempt => Assert.Equal(0, attempt.Generation));
    }

    [Fact]
    public async Task ExhaustedDownload_KeepsEveryAttemptInActivityAndDockerLogs()
    {
        var payload = BuildPayload();
        payload.AutoIndex = 2;
        payload.FallbackHistory =
        [
            new("step-0", "failed", "provider_transient", "first diagnostic"),
            new("step-1", "skipped", "authentication_required", "second diagnostic")
        ];
        await EnqueueAsync(payload);
        var capture = new CapturingDownloadLog();
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            amazonFallbackTrackResolver: new ThrowingAmazonResolver(false));
        var coordinator = new EngineFallbackCoordinator(_repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance), search, capture, logger: capture);
        Assert.False(await coordinator.TryAdvanceAsync(payload.Id, "deezer", payload, CancellationToken.None));
        foreach (var detail in new[] { "first diagnostic", "second diagnostic" })
        {
            Assert.Contains(capture.Activity, line => line.Contains(detail, StringComparison.Ordinal));
            Assert.Contains(capture.Docker, line => line.Contains(detail, StringComparison.Ordinal));
        }
    }

    private sealed class CapturingDownloadLog : IActivityLogWriter, Microsoft.Extensions.Logging.ILogger<EngineFallbackCoordinator>
    {
        public List<string> Activity { get; } = [];
        public List<string> Docker { get; } = [];
        public void Info(string message) => Activity.Add(message);
        public void Warn(string message) => Activity.Add(message);
        public void Error(string message) => Activity.Add(message);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Docker.Add(formatter(state, exception));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task PreDownloadResolution_UsesSavedOutcomesAndPreservesProviderBackoff(bool rateLimited, bool includeHistory)
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload(); payload.ResolutionStatus = "pending";
        payload.FallbackHistory = payload.FallbackPlan.ConvertAll(step => new FallbackAttempt(step.StepId, "skipped", "unavailable", "Confirmed unavailable"));
        if (rateLimited) payload.FallbackHistory[0] = new("step-0", "skipped", "provider_rate_limited", "HTTP 429 retry_after=600");
        if (!includeHistory) payload.FallbackHistory.Clear();
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().AddSingleton<IQueuedDownloadPayloadResolver>(
            new RecordedPayloadResolver(JsonSerializer.Serialize(payload), rateLimited ? (includeHistory ? "Qobuz rate-limited the request." : "Qobuz HTTP 429") : "All selected sources had no copy."))
            .BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var cancellation = new DownloadCancellationRegistry();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, cancellation);
        var app = new DeezSpoTagApp(NullLogger<DeezSpoTagApp>.Instance,
            new DeezSpoTagApp.Dependencies(_settings, listener, retry, _repository, cancellation, null!), services);
        var before = DateTimeOffset.UtcNow;
        await app.ProcessQueueItemAsync((await _repository.GetByUuidAsync(payload.Id))!);
        Assert.Equal(rateLimited ? "queued" : "unavailable", (await _repository.GetByUuidAsync(payload.Id))!.Status);
        if (rateLimited)
        {
            await using var db = new SqliteConnection($"Data Source={Path.Join(_root, "queue.db")}");
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT retry_next_at FROM download_task WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", payload.Id);
            Assert.True(DateTimeOffset.Parse((string)(await command.ExecuteScalarAsync())!) >= before.AddSeconds(includeHistory ? 599 : 899));
        }
    }

    private sealed class RecordedPayloadResolver(string payload, string error) : IQueuedDownloadPayloadResolver
    {
        public Task<QueuedDownloadPayloadResolution> ResolveAsync(DownloadQueueItem item, CancellationToken token)
            => Task.FromResult(new QueuedDownloadPayloadResolution(item with { PayloadJson = payload, Status = "unavailable" }, error));
    }

    [Theory]
    [InlineData(false, true, "unavailable", true)]
    [InlineData(true, true, "queued", true)]
    [InlineData(false, false, "queued", true)]
    [InlineData(false, false, "queued", false)]
    public async Task FinalStatus_RequiresConfirmedOutcomesForEverySavedEngineQuality(bool transient, bool allStepsKnown, string expected, bool savedSelection)
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.FallbackPlan = [new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "LOSSLESS", [], "isrc"), new("step-2", "amazon", "HD_FLAC", [], "isrc")];
        payload.Quality = "7";
        payload.ResolutionError = transient ? "Track not found." : "Qobuz (7), Tidal (LOSSLESS), Amazon (HD_FLAC) had no copy.";
        if (allStepsKnown) payload.FallbackHistory = [new("step-1", "failed", "unavailable", "Confirmed missing recording"),
            new("step-2", "failed", "quality_below_requested", "Actual audio was below requested quality")];
        if (!savedSelection) { payload.FallbackPlan.Clear(); payload.ResolutionError = "Track not found."; }
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);
        var message = transient ? "Provider HTTP 503" : "HTTP 404: {\"code\":\"TRACK_UNAVAILABLE\",\"retryable\":false,\"retry_mode\":\"none\"}";
        await EngineAudioPostDownloadHelper.HandleFailureAsync(new HttpRequestException(message, null,
            transient ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound), payload.Id, payload, context, CancellationToken.None);
        var row = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal(expected, row.Status);
        // A requeued transient failure carries its provider backoff window as a future
        // eligibility instant, which the pending-retry gate counts; a terminal row has none.
        if (expected == "unavailable")
        {
            Assert.False(await retry.HasPendingRetriesAsync());
        }
    }

    [Fact]
    public async Task FinalStatus_DisabledStepTimeout_DoesNotHideConfirmedAbsence()
    {
        // The saved selection enabled qobuz 27 + tidal HI_RES; deezer 9 was disabled
        // afterwards. Both enabled steps conclusively missed; the disabled step's last
        // outcome is a timeout. The saved-selection evidence rule must mark the item
        // unavailable (no retry), matching what the monitor button and the failure
        // message then show.
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "deezer", "9", [], "direct_url")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", "unavailable", "Confirmed missing recording"),
            new("step-1", "skipped", "unavailable", "Confirmed missing recording"),
            new("step-2", "skipped", "provider_timeout", "deezer provider timed out")
        ];
        payload.SourceSettingsSnapshot = new QueueSourceSettingsSnapshot
        {
            DownloadEngineOrder = new DownloadEngineOrderSettings
            {
                Enabled = true,
                Engines =
                [
                    new DownloadEngineOrderItem { Engine = "qobuz", Qualities = [new DownloadEngineQualityItem { Quality = "27" }] },
                    new DownloadEngineOrderItem { Engine = "tidal", Qualities = [new DownloadEngineQualityItem { Quality = "HI_RES" }] }
                ]
            }
        };
        payload.ResolutionError = "tidal quality=HI_RES: confirmed unavailable";
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);
        await EngineAudioPostDownloadHelper.HandleFailureAsync(
            new HttpRequestException(
                "HTTP 404: {\"code\":\"TRACK_UNAVAILABLE\",\"retryable\":false,\"retry_mode\":\"none\"}",
                null, HttpStatusCode.NotFound), payload.Id, payload, context, CancellationToken.None);
        Assert.Equal("unavailable", (await _repository.GetByUuidAsync(payload.Id))!.Status);
        Assert.False(await retry.HasPendingRetriesAsync());
    }

    [Fact]
    public async Task FinalStatus_MixedProviderOutcomes_StayFailedWithProviderRecovery()
    {
        // Pin: the NAS six-outcome shape (two catalogue 403s, two mapping timeouts, two
        // unresolved identities) is not evidence of absence - the item stays failed and
        // provider recovery keeps retry eligibility.
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
            new("step-3", "qobuz", "6", [], "isrc"),
            new("step-4", "tidal", "LOSSLESS", [], "isrc"),
            new("step-5", "amazon", "HD_FLAC", [], "mapped_url")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", "catalog_lookup_failed", "qobuz catalog lookup failed: 403 (Forbidden)"),
            new("step-1", "skipped", "provider_timeout", "tidal provider timed out"),
            new("step-2", "skipped", "identity_unresolved", "missing_url"),
            new("step-3", "skipped", "catalog_lookup_failed", "qobuz catalog lookup failed: 403 (Forbidden)"),
            new("step-4", "skipped", "provider_timeout", "tidal provider timed out"),
            new("step-5", "skipped", "identity_unresolved", "missing_url")
        ];
        payload.ResolutionError = "amazon quality=ULTRA_HD_FLAC: missing_url";
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "amazon", NullLogger.Instance);
        await EngineAudioPostDownloadHelper.HandleFailureAsync(
            new HttpRequestException("HTTP 404", null, HttpStatusCode.NotFound), payload.Id, payload, context,
            CancellationToken.None);
        // The scheduler immediately requeues a failed row into the queued state, gated by the
        // provider window; the durable agreement to check is: never unavailable, and retry
        // work remains pending.
        var requeued = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.NotEqual("unavailable", requeued.Status);
        Assert.Equal("queued", requeued.Status);
        Assert.True(await retry.HasPendingRetriesAsync());
    }

    [Fact]
    public async Task FinalStatus_VerificationBlocked_UsesOrdinaryBoundedRetry()
    {
        // The restored queue handoff treats a verification-blocked generation like any other
        // provider failure: one bounded retry is consumed and the row returns to queued.
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);

        await EngineAudioPostDownloadHelper.HandleFailureAsync(
            new InvalidOperationException("Qobuz public download verification is required."), payload.Id, payload,
            context, CancellationToken.None);

        var failed = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", failed.Status);
        Assert.Equal(1, failed.RetryAttemptCount);
        Assert.Null(failed.RetryNextAtUtc);
        // The typed evidence lives on the in-memory payload the failure recorder mutated;
        // the durable release path re-derives it from the persisted attempt history.
        Assert.Contains(payload.FallbackHistory, attempt =>
            attempt.ErrorClass == FallbackFailureClassifier.ProviderVerificationRequired);
    }

    [Fact]
    public async Task FinalStatus_MixedVerificationBlockAndRealFailure_KeepsTheBoundedRetry()
    {
        // One blocked provider beside one real failure is a real failed attempt: the mixed
        // generation keeps the normal bounded retry, exactly like the deferral rule.
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.FallbackHistory =
        [
            new("step-0", "failed", "provider_verification_required", "qobuz verification required", Generation: 1),
            new("step-1", "failed", "provider_transient", "amazon dropped the stream", Generation: 1)
        ];
        payload.RetryGeneration = 1;
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);

        await EngineAudioPostDownloadHelper.HandleFailureAsync(
            new AggregateException(
                new InvalidOperationException("Qobuz public download verification is required."),
                new HttpRequestException("Amazon Music request failed with HTTP 503: transient")),
            payload.Id, payload, context, CancellationToken.None);

        var requeued = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", requeued.Status);
        Assert.True(await retry.HasPendingRetriesAsync());
    }

    [Fact]
    public void ExhaustionMessage_UnresolvedSearchIsNotDescribedAsHavingNoCopy()
    {
        // "unresolved" is a failed peer search, not a confirmed catalogue absence; the
        // sentence must not claim the provider had no copy of the track.
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", "unresolved", "No peer with a copy was found"),
            new("step-1", "skipped", "provider_timeout", "tidal provider timed out")
        ];

        var message = (string)typeof(EngineFallbackCoordinator)
            .GetMethod("BuildExhaustionMessage", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [payload, "tidal"])!;

        Assert.DoesNotContain("had no copy", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Qobuz", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tidal", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExhaustionMessage_KeepsEveryEnabledProviderDiagnostic()
    {
        var payload = BuildPayload();
        payload.SourceSettingsSnapshot = new QueueSourceSettingsSnapshot();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", "catalog_lookup_failed", "qobuz catalog lookup failed: 403 (Forbidden)"),
            new("step-1", "skipped", "provider_timeout", "tidal provider timed out"),
            new("step-2", "skipped", "identity_unresolved", "amazon missing_url")
        ];

        var message = (string)typeof(EngineFallbackCoordinator)
            .GetMethod("BuildExhaustionMessage", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [payload, "amazon"])!;

        Assert.Contains("could not access its catalog", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not approve a matching track identity", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QobuzTemporaryOutage_BeyondTheAttemptBudget_IsNotRescheduled()
    {
        // A temporary outage past the attempt cap must not schedule another retry. The row
        // stays recoverable (temporary provider failure, no conclusive absence) but the cap
        // is a hard bound; deferred recovery is handled by the verification-aware path.
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        await EnqueueAsync(payload);
        await using (var db = new SqliteConnection($"Data Source={Path.Join(_root, "queue.db")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE download_task SET retry_attempt_count = 99 WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", payload.Id);
            await command.ExecuteNonQueryAsync();
        }

        var processor = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(QobuzEngineProcessor));
        SetProcessorField(processor, "_queueRepository", _repository);
        SetProcessorField(processor, "_retryScheduler",
            new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), new DeezSpoTagListener(),
                NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry()));
        SetProcessorField(processor, "_activityLog", new NullActivityLogWriter());
        SetProcessorField(processor, "_serviceProvider", new ServiceCollection().BuildServiceProvider());
        SetProcessorField(processor, "_logger", NullLogger<QobuzEngineProcessor>.Instance);
        SetProcessorField(processor, "_deezspotagListener", new DeezSpoTagListener());

        var failure = new HttpRequestException("Qobuz download stream failed: HTTP 503 (Service Unavailable).",
            null, HttpStatusCode.ServiceUnavailable);
        await (System.Threading.Tasks.Task)typeof(QobuzEngineProcessor)
            .GetMethod("MarkFinalFailureAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(processor, [payload.Id, payload, failure])!;

        Assert.False(await ((DownloadRetryScheduler)GetProcessorField(processor, "_retryScheduler")!).HasPendingRetriesAsync());
        Assert.NotEqual("retry_waiting", (await _repository.GetByUuidAsync(payload.Id))!.Status);
        Assert.True(FallbackFailureClassifier.IsTemporaryProviderFailure(failure));
    }

    private static void SetProcessorField(object processor, string name, object? value)
        => typeof(QobuzEngineProcessor)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(processor, value);

    private static object? GetProcessorField(object processor, string name)
        => typeof(QobuzEngineProcessor)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(processor);

    [Fact]
    public async Task RecoveryFlow_FailedItemCompletesOnTheSameRowOnceRecordingBecomesObtainable()
    {
        // End-to-end proof on one row: a mixed-outcome failure (no step proved absence) keeps
        // provider recovery scheduling retries; the due sweep requeues the SAME queue row and
        // restarts the saved plan; the real processor pipeline then downloads actual audio (a
        // TagLib-parseable FLAC delivered by the fake provider) and the same row completes with
        // its artifacts, and no retry stays pending. The test never writes the completed status
        // itself: completion comes out of QobuzEngineProcessor.ProcessQueueItemAsync, the same
        // download → quality-guard → tag-writing → completion path production runs.
        var settings = _settings.LoadSettings();
        settings.MaxRetries = 3;
        settings.DownloadLocation = Path.Join(_root, "library");
        settings.SaveLyrics = true;
        settings.SyncedLyrics = true;
        settings.SaveArtwork = true;
        settings.SaveAnimatedArtwork = false;
        settings.SaveArtworkArtist = false;
        settings.Tags.Cover = true;
        settings.LyricsFallbackEnabled = false;
        _settings.SaveSettings(settings);
        Directory.CreateDirectory(settings.DownloadLocation);

        var payload = BuildPayload();
        payload.Engine = "amazon";
        payload.SourceService = "amazon";
        payload.Quality = "HD_FLAC";
        payload.AutoIndex = 2;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "6", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "amazon", "ULTRA_HD_FLAC", [], "mapped_url")
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", "catalog_lookup_failed", "qobuz catalog lookup failed: 403 (Forbidden)"),
            new("step-1", "skipped", "provider_timeout", "tidal provider timed out"),
            new("step-2", "skipped", "identity_unresolved", "amazon missing_url")
        ];
        await EnqueueAsync(payload);
        await _repository.UpdateStatusAsync(payload.Id, "failed", "amazon quality=ULTRA_HD_FLAC: missing_url");

        var listener = new DeezSpoTagListener();
        var registry = new DownloadCancellationRegistry();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, registry);
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "amazon", NullLogger.Instance);
        await EngineAudioPostDownloadHelper.HandleFailureAsync(
            new HttpRequestException("HTTP 404", null, HttpStatusCode.NotFound), payload.Id, payload, context,
            CancellationToken.None);

        // The requeue restarts the saved plan from step-0 directly on the SAME row; no
        // release sweep is involved anymore.
        var requeued = await _repository.GetByUuidAsync(payload.Id);
        Assert.Equal("queued", requeued!.Status);
        Assert.Equal(payload.Id, requeued.QueueUuid);
        Assert.Equal("qobuz", requeued.Engine);
        Assert.True(await retry.HasPendingRetriesAsync());

        // The recording becomes obtainable: drive the REAL processor with a provider that
        // delivers actual audio - a real encoder-produced FLAC containing audio frames, not
        // just metadata blocks. The row must complete through the actual pipeline.
        var fakeDownloader = new FakeQobuzDownloadService(
            _root, RealEncodedFlacBytes(), "[00:01.00]Captured lyric line\n", new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        using var scopeServices = BuildProcessorScope(listener);
        using var prefetchScheduler = new PostDownloadTaskScheduler(
            scopeServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PostDownloadTaskScheduler>.Instance);
        await prefetchScheduler.StartAsync(CancellationToken.None);
        var processor = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(QobuzEngineProcessor));
        SetProcessorField(processor, "_queueRepository", _repository);
        SetProcessorField(processor, "_cancellationRegistry", registry);
        SetProcessorField(processor, "_settingsService", _settings);
        SetProcessorField(processor, "_deezspotagListener", listener);
        SetProcessorField(processor, "_retryScheduler", retry);
        SetProcessorField(processor, "_qobuzDownloader", fakeDownloader);
        SetProcessorField(processor, "_serviceProvider", scopeServices);
        SetProcessorField(processor, "_fallbackCoordinator", null);
        SetProcessorField(processor, "_activityLog", new NullActivityLogWriter());
        SetProcessorField(processor, "_lyricsService", null);
        SetProcessorField(processor, "_postDownloadTaskScheduler", prefetchScheduler);
        SetProcessorField(processor, "_folderConversionSettingsOverlay", new StubFolderConversionOverlay());
        SetProcessorField(processor, "_tagSettingsResolver", new StubDownloadTagSettingsResolver());
        SetProcessorField(processor, "_logger", NullLogger<QobuzEngineProcessor>.Instance);

        await ((QobuzEngineProcessor)processor).ProcessQueueItemAsync(requeued, CancellationToken.None);

        // The same queue row completed on its own: the provider actually delivered audio, the
        // row reports the download, and no retry remains pending.
        var afterProcessing = await _repository.GetByUuidAsync(payload.Id);
        Assert.True(fakeDownloader.DownloadCount == 1,
            $"The processor never downloaded: row status={afterProcessing?.Status}, error={afterProcessing?.Error}");
        var completed = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(completed);
        Assert.Equal(payload.Id, completed!.QueueUuid);
        Assert.True(string.Equals("completed", completed.Status, StringComparison.OrdinalIgnoreCase),
            $"The row did not complete: status={completed.Status}, error={completed.Error}");
        Assert.Equal(100, completed.Progress);
        Assert.Equal(1, completed.Downloaded);
        Assert.False(await retry.HasPendingRetriesAsync());

        // The delivered audio is real and survived the finalization (tag writing) on disk: the
        // file exists, keeps the FLAC magic, still parses via TagLib with the delivered
        // CD-quality properties, and contains actual audio frames beyond the metadata blocks.
        Assert.NotNull(fakeDownloader.LastWrittenPath);
        Assert.True(File.Exists(fakeDownloader.LastWrittenPath));
        var finalBytes = await File.ReadAllBytesAsync(fakeDownloader.LastWrittenPath!);
        Assert.Equal("fLaC", System.Text.Encoding.ASCII.GetString(finalBytes, 0, 4));
        using var parsed = TagLib.File.Create(fakeDownloader.LastWrittenPath!);
        Assert.Equal(44100, parsed.Properties.AudioSampleRate);
        Assert.Equal(16, parsed.Properties.BitsPerSample);
        Assert.True(parsed.Properties.Duration > TimeSpan.Zero);
        Assert.True(ContainsFlacAudioFrame(finalBytes),
            "The delivered FLAC must contain actual audio frames, not only metadata blocks.");
        Assert.Contains(settings.DownloadLocation, fakeDownloader.LastWrittenPath!, StringComparison.Ordinal);
        Assert.Equal("Track", parsed.Tag.Title);
        Assert.Equal("Artist", parsed.Tag.FirstPerformer ?? string.Join(",", parsed.Tag.AlbumArtists));
        Assert.Equal("Album", parsed.Tag.Album);
        Assert.Equal("HD_FLAC", payload.Quality);
        var destinationDirectory = Path.GetDirectoryName(fakeDownloader.LastWrittenPath!)!;
        var lrcPath = Path.Join(destinationDirectory, "proof.lrc");
        var coverPath = Path.Join(destinationDirectory, "proof.jpg");
        Assert.True(File.Exists(lrcPath), "The captured lyric sidecar must survive finalization at the destination.");
        Assert.True(File.Exists(coverPath), "The captured artwork sidecar must survive finalization at the destination.");
        Assert.Contains("Captured lyric line", await File.ReadAllTextAsync(lrcPath));
    }

    [Fact]
    public async Task LaterEnabledEngineDeliversAfterEarlierStepSkippedWithoutId()
    {
        // The first saved step has no matrix ID, so it is skipped without a lookup. The
        // REAL fallback coordinator must advance the row to the later Qobuz step, and
        // only then does the real processor download, validate delivered quality and
        // finalize. No transition is hand-written.
        var settings = _settings.LoadSettings();
        settings.MaxRetries = 3;
        settings.FallbackSearch = true;
        settings.DownloadLocation = Path.Join(_root, "library-later-engine");
        settings.SaveLyrics = true;
        settings.SyncedLyrics = true;
        settings.SaveArtwork = true;
        settings.SaveAnimatedArtwork = false;
        settings.SaveArtworkArtist = false;
        settings.Tags.Cover = true;
        settings.LyricsFallbackEnabled = false;
        _settings.SaveSettings(settings);
        Directory.CreateDirectory(settings.DownloadLocation);

        var payload = BuildPayload();
        payload.Engine = "qobuz";
        payload.SourceService = "qobuz";
        payload.Quality = "27";
        payload.AutoIndex = 0;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
            new("step-2", "qobuz", "6", [], "isrc")
        ];
        payload.FallbackHistory = [];
        await EnqueueAsync(payload);

        var failingResolver = new ThrowingAmazonResolver(httpFailure: true);
        var coordinator = BuildCoordinator(failingResolver);
        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);
        Assert.True(advanced, "Skipping the ID-less earlier step must advance the saved plan.");
        Assert.Equal(0, failingResolver.CallCount);
        Assert.Equal("qobuz", payload.Engine);
        Assert.Equal(2, payload.AutoIndex);
        var queued = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(queued);
        Assert.Equal("qobuz", queued!.Engine);

        var listener = new DeezSpoTagListener();
        var registry = new DownloadCancellationRegistry();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, registry);
        var fakeDownloader = new FakeQobuzDownloadService(
            _root, RealEncodedFlacBytes(), "[00:01.00]Captured lyric line\n", new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        using var scopeServices = BuildProcessorScope(listener);
        using var prefetchScheduler = new PostDownloadTaskScheduler(
            scopeServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PostDownloadTaskScheduler>.Instance);
        await prefetchScheduler.StartAsync(CancellationToken.None);
        var processor = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(QobuzEngineProcessor));
        SetProcessorField(processor, "_queueRepository", _repository);
        SetProcessorField(processor, "_cancellationRegistry", registry);
        SetProcessorField(processor, "_settingsService", _settings);
        SetProcessorField(processor, "_deezspotagListener", listener);
        SetProcessorField(processor, "_retryScheduler", retry);
        SetProcessorField(processor, "_qobuzDownloader", fakeDownloader);
        SetProcessorField(processor, "_serviceProvider", scopeServices);
        SetProcessorField(processor, "_fallbackCoordinator", coordinator);
        SetProcessorField(processor, "_activityLog", new NullActivityLogWriter());
        SetProcessorField(processor, "_lyricsService", null);
        SetProcessorField(processor, "_postDownloadTaskScheduler", prefetchScheduler);
        SetProcessorField(processor, "_folderConversionSettingsOverlay", new StubFolderConversionOverlay());
        SetProcessorField(processor, "_tagSettingsResolver", new StubDownloadTagSettingsResolver());
        SetProcessorField(processor, "_logger", NullLogger<QobuzEngineProcessor>.Instance);

        await ((QobuzEngineProcessor)processor).ProcessQueueItemAsync(queued!, CancellationToken.None);

        var completed = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(completed);
        Assert.Equal(1, fakeDownloader.DownloadCount);
        Assert.True(string.Equals("completed", completed!.Status, StringComparison.OrdinalIgnoreCase),
            $"The later engine did not complete the row: status={completed.Status}, error={completed.Error}");
        Assert.Equal(100, completed.Progress);
        Assert.Equal("qobuz", completed.Engine);
        Assert.Equal("6", payload.Quality);
        Assert.False(await retry.HasPendingRetriesAsync());

        Assert.NotNull(fakeDownloader.LastWrittenPath);
        Assert.True(File.Exists(fakeDownloader.LastWrittenPath));
        var finalBytes = await File.ReadAllBytesAsync(fakeDownloader.LastWrittenPath!);
        Assert.Equal("fLaC", System.Text.Encoding.ASCII.GetString(finalBytes, 0, 4));
        Assert.True(ContainsFlacAudioFrame(finalBytes));
        using var parsed = TagLib.File.Create(fakeDownloader.LastWrittenPath!);
        Assert.Equal(44100, parsed.Properties.AudioSampleRate);
        Assert.Equal(16, parsed.Properties.BitsPerSample);
        Assert.True(parsed.Properties.Duration > TimeSpan.Zero);
        Assert.Equal("Track", parsed.Tag.Title);
        Assert.Equal("Artist", parsed.Tag.FirstPerformer ?? string.Join(",", parsed.Tag.AlbumArtists));
        var destinationDirectory = Path.GetDirectoryName(fakeDownloader.LastWrittenPath!)!;
        Assert.True(File.Exists(Path.Join(destinationDirectory, "proof.lrc")));
        Assert.True(File.Exists(Path.Join(destinationDirectory, "proof.jpg")));
    }

    /// <summary>
    /// A genuine FLAC-encoded 0.1 s stereo tone (44.1 kHz, 16-bit), produced by FFmpeg's FLAC
    /// encoder. Unlike a hand-built metadata-only placeholder, it carries a real audio frame
    /// (frame sync 0xFF 0xF8 at its audio section), so delivery proves playable audio, and the
    /// production tag writer exercises the same TagLib read/write path it does in production.
    /// </summary>
    private static byte[] RealEncodedFlacBytes()
        => Convert.FromBase64String(RealEncodedFlacBase64);

    private static bool ContainsFlacAudioFrame(byte[] flac)
    {
        // FLAC frame headers begin with the 14-bit sync code 11111111 111111xx; the fixed/
        // variable blocking-strategy bit yields 0xF8 (fixed) or 0xF9 (variable) as the second
        // byte. Search past the mandatory STREAMINFO block (bytes 0-7).
        for (var index = 8; index < flac.Length - 1; index++)
        {
            if (flac[index] == 0xFF && flac[index + 1] is 0xF8 or 0xF9)
            {
                return true;
            }
        }

        return false;
    }

        private const string RealEncodedFlacBase64 =
            """
            ZkxhQwAAACISABIAAATQAATQCsRC8AAAETqn4Skya1vFrImnvuJ36HQkBAAALg0AAABMYXZmNjAuMTYuMTAwAQAAABUAAABlbmNv
            ZGVyPUxhdmY2MC4xNi4xMDCBACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD/+HmIABE5vU4AAAC1AWkCHQLOA3wEJwTO5qPnHm3+07W3U17o
            QDNElYAczMmSEyZOZmcyTQk4eZJknmS5DchmUk5OTOyZM5CeTkkmSZJYZMmZMmZkh8JfM/Pk85CXJJZJJSTw5Q5k5JMmTJksySzk
            uZNMh5OfISpkzlMlMyzMzJlMMM0kkzCUkzCeGUpPJCykpOTzhNkOySeScyckhPhPJyZMzmZOZJ5JyfJMlJYZyTknJkpJMzCZmE5M
            yZIc5JzJKc5Jck58zz8k8pnk5OknOSSSknMyckzMklOScmcNyE6ZPw8yGsJzJklKEMmZOZJzPJJnJkzJ0yfk50k+Zpk0yZzJKFJk
            smQnMkh5JKSdCTmZOcpCfMnyVJnnDLDJ0hNw5nycOZJnJMkoTw8mGz4Z5mc7JOZMzkmwlkh5JJphPhOQmkkyeTJMmcyySznkyzk7
            JmfknkyZpk5mSTyQnOGkyZJlKYT5CfJLOHOQsyachyZLCbJDmZJJPOTMzknJMycuT4Zh0klk/NJ8kynITNIZySk4SeThPhmSchwp
            MnM/J2E+STTMMzJZJMnJMwmeQyTJmZkhPSHklJk55Oc8mc5ySkk4ZsmGUyTmcnJkyTDMyyTJz5LJ/Dnk+GcnCaZOQ8MzISWSTJyf
            ITM5knM5k5OYTpmbkkmmTkmeSk4TmSWTMnhySdJA9MmTwyyQ7MmpIbJM8kyc8mZkyGScycnJCZM8meGcnmSS8k8ymZ5JlOTzJMnk
            zJDOZJ5DySeEzySch8Oc5yfkOc88JmfJMMykkyck8nmYc5zkszPMnOZmcyT0JMJkzknCcyeYaQzISckOyTOTOTzmkzOZNKczyczM
            mSEyZOZmcyTQk4eZJknmS5DchmUk5OTOyZKEyfJySTJMksMmTMmTMyQ+EvmfnyechLkkskkpJ4cocyckmTJkyWZJZyXMmmQ8nPkJ
            UyZymSmZZmZkymGGaSSZhKSZhPDKUnkhZSUnJ5wmyHZJPJOZOSQnwnk5MmZzMnMM8J5PkmSksM5JyTkyUkmZhMzCcmZMkOck5klO
            ckuSSnJM8/JPKZ5OTpJzkkkpJzMnJMzJJTknJnDchOmT8PMhrCcyZJShDJmTmSczySZyZMydMn5OdJPmaZNMmcyShSZLJkJzJIeS
            SknQk5mTnKQnzJ8lSZ5wywydITcOZ8nDmSZyTJKE8PJhs+GeZnOyTmTM5JsJZIeSSaYT4TkJpJMnkyTJnMsks55Ms5OyZn5J5Mma
            ZOZkk8kJzhpMmSZSmE+QnySzhzkLMmnIcmSwmyQ5mSSTzkzM5JyTMnLk+GYdJJZPzSfJMpyEzSGckpOEnk4T4ZknIcKTJzPydhPk
            k0zDMyWSTJyTMJnkMkyZmZIT0h5JSZOeTnPJnOckpJOGbJhlMk5nJyZMkwzMskyc+Syfw55PhnJwmmTkPDMyElkkycnyEzOZJzOZ
            OTmE6Zm5JJpk5JnkpOE5klkzJ4cknSQPTJk8MskOzJqSGyTPJMnPJmZMhknMnJyQmTPJnhnJ5kkvJPMpmeSZTk8yTJ5MyQzmSeEu
            STwmeSTkPhznOT8hznnhMz5JhmUkmTknk8zDnOclmZ5k5zMzmSehJhMmck4TmTzDSGZCTkh2SZyZyec0mZzJpTAAAAAmxQ==
            """;

    private ServiceProvider BuildProcessorScope(DeezSpoTagListener listener)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_repository);
        services.AddSingleton<IDeezSpoTagListener>(listener);
        services.AddSingleton(new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance));
        services.AddSingleton(new AudioTagger(NullLogger<AudioTagger>.Instance, _settings));
        return services.BuildServiceProvider();
    }

    private sealed class FakeQobuzDownloadService(
        string rootPath, byte[] audioBytes, string? sidecarLyrics = null, byte[]? sidecarCover = null) : IQobuzDownloadService
    {
        public int DownloadCount { get; private set; }
        public string? LastWrittenPath { get; private set; }

        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(
            CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task<QobuzQualityResolution?> ResolveQualityAsync(
            long trackId, string qualityCode, CancellationToken cancellationToken)
            => Task.FromResult<QobuzQualityResolution?>(
                new QobuzQualityResolution(trackId, qualityCode, qualityCode, "https://fake.invalid/audio.flac", 16, 44.1, "qobuz"));

        public async Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken)
        {
            DownloadCount++;
            var outputDir = string.IsNullOrWhiteSpace(request.OutputDir) ? Path.Join(rootPath, "staging") : request.OutputDir;
            Directory.CreateDirectory(outputDir);
            var path = Path.Join(outputDir, "proof.flac");
            await File.WriteAllBytesAsync(path, audioBytes, cancellationToken);
            if (sidecarLyrics is not null)
            {
                await File.WriteAllTextAsync(Path.Join(outputDir, "proof.lrc"), sidecarLyrics, cancellationToken);
            }
            if (sidecarCover is not null)
            {
                await File.WriteAllBytesAsync(Path.Join(outputDir, "proof.jpg"), sidecarCover, cancellationToken);
            }
            LastWrittenPath = path;
            return path;
        }
    }

    private sealed class StubFolderConversionOverlay : IFolderConversionSettingsOverlay
    {
        public Task ApplyAsync(DeezSpoTagSettings settings, long? destinationFolderId, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    /// <summary>
    /// Production always resolves a download profile for the destination folder; an empty
    /// profile stands in for the default one the app would resolve.
    /// </summary>
    private sealed class StubDownloadTagSettingsResolver : IDownloadTagSettingsResolver
    {
        public Task<TagSettings?> ResolveAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<TagSettings?>(null);

        public Task<DownloadTagProfileSettings?> ResolveProfileAsync(long? destinationFolderId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadTagProfileSettings?>(
                new DownloadTagProfileSettings(new TagSettings { Cover = false }, null, null, null));
    }

    [Fact]
    public async Task RecoveryFlow_CancellationDuringProviderRecoveryStaysFinalUntilManualRequeue()
    {
        // The user cancels while the item waits for provider recovery: the sweep must not
        // revive it, and only the manual origin may leave the cancelled state (proven at the
        // app level by RetryDownloadAsync_ManualRequeueOfCancelledItem_ClearsCancellation).
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.FallbackPlan = [new("step-0", "qobuz", "7", [], "isrc")];
        payload.FallbackHistory = [];
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new DownloadCancellationRegistry();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance, registry);
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), new DeezSpoTagListener(), retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);
        await EngineAudioPostDownloadHelper.HandleFailureAsync(
            new HttpRequestException("Provider HTTP 503", null, HttpStatusCode.ServiceUnavailable),
            payload.Id, payload, context, CancellationToken.None);
        Assert.Equal("queued", (await _repository.GetByUuidAsync(payload.Id))!.Status);

        // Durable cancellation, mirroring CancelDownloadAsync's write-first ordering.
        registry.MarkUserCanceled(payload.Id);
        Assert.True(await _repository.UpdateStatusAsync(payload.Id, "canceled"));

        // The compatibility sweep must not revive a cancelled row.
        await retry.RunRetrySweepAsync();
        var cancelled = await _repository.GetByUuidAsync(payload.Id);
        Assert.Equal("canceled", cancelled!.Status);
        Assert.True(registry.WasUserCanceled(payload.Id));
    }

    private async Task MakeRetryDueAsync(string queueUuid)
    {
        await using var db = new SqliteConnection($"Data Source={Path.Join(_root, "queue.db")}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", queueUuid);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task RateLimitedDownload_IsDurablyRequeuedAfterItsAdvertisedDelay()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var payload = BuildPayload(); payload.FallbackPlan = [new("step-0", "qobuz", "7", [], "isrc")]; payload.Quality = "7";
        await EnqueueAsync(payload);
        using var services = new ServiceCollection().BuildServiceProvider();
        var listener = new DeezSpoTagListener();
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var context = new EngineAudioPostDownloadHelper.FailureHandlingContext<QobuzQueueItem>(
            _repository, new NullActivityLogWriter(), listener, retry, services,
            (_, _, _, _) => Task.FromResult(false), p => p.ToQueuePayload(), "qobuz", NullLogger.Instance);
        var before = DateTimeOffset.UtcNow;
        await EngineAudioPostDownloadHelper.HandleFailureAsync(new SessionRateLimitException("Qobuz rate limited", 600),
            payload.Id, payload, context, CancellationToken.None);
        var requeued = (await _repository.GetByUuidAsync(payload.Id))!;
        Assert.Equal("queued", requeued.Status);
        await using (var db = new SqliteConnection($"Data Source={Path.Join(_root, "queue.db")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT retry_next_at FROM download_task WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$uuid", payload.Id);
            Assert.True(DateTimeOffset.Parse((string)(await command.ExecuteScalarAsync())!) >= before.AddSeconds(599));
            command.CommandText = "UPDATE download_task SET retry_next_at = '2000-01-01T00:00:00Z' WHERE queue_uuid = $uuid";
            await command.ExecuteNonQueryAsync();
        }

        // The advertised-delay wait is a queued row with an eligibility instant; once due the
        // worker dequeues it — no release sweep is involved.
        var due = (await _repository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None))!;
        Assert.Equal(payload.Id, due.QueueUuid);
        Assert.Equal("running", (await _repository.GetByUuidAsync(payload.Id))!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticRetryRestartsRefreshedPlanUnlessAudioWasAlreadyAcquired(bool acquired)
    {
        var payload = BuildPayload();
        payload.Engine = "amazon"; payload.Quality = "ULTRA_HD_FLAC"; payload.AutoIndex = 1;
        payload.ResolutionStatus = "resolved"; payload.ResolvedEngine = "amazon"; payload.ResolvedAutoIndex = 1;
        payload.FallbackHistory = [new("step-0", "skipped", "provider_timeout", "temporary catalog timeout")];
        if (acquired)
        {
            var audio = Path.Join(_root, "acquired.flac");
            await File.WriteAllBytesAsync(audio, new byte[] { 1, 2, 3 });
            payload.AudioAcquired = true; payload.AcquiredAudioPath = audio;
        }
        await EnqueueAsync(payload);
        Assert.True(await _repository.UpdateStatusAsync(payload.Id, "failed", "upstream API failed"));
        var retry = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(), new DeezSpoTagListener(),
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        // The requeue applies the plan refresh itself: non-acquired rows restart from the
        // first enabled step under current settings; acquired audio keeps its engine/index.
        Assert.True(await retry.ScheduleRetryAsync(payload.Id, "amazon", "upstream API failed"));
        var item = await _repository.GetByUuidAsync(payload.Id);
        var saved = JsonSerializer.Deserialize<QobuzQueueItem>(item!.PayloadJson!)!;
        Assert.Equal("queued", item.Status);
        Assert.Equal(acquired ? "amazon" : "qobuz", item.Engine);
        Assert.Equal(acquired ? 1 : 0, saved.AutoIndex);
        Assert.Equal(acquired ? "resolved" : "pending", saved.ResolutionStatus);
        // Prior attempt diagnostics survive the retried walk: the history is preserved and
        // the new walk decides from its own generation. Acquired audio is never renormalized:
        // it keeps its saved plan. Without acquired audio the plan is refreshed from live
        // settings, anchored on the saved first step (qobuz 27) and including every enabled
        // step from there down.
        Assert.Single(saved.FallbackHistory);
        Assert.Equal(acquired ? 0 : 1, saved.RetryGeneration);
        if (acquired)
        {
            Assert.Equal(3, saved.FallbackPlan.Count);
        }
        else
        {
            Assert.Equal("qobuz", saved.FallbackPlan[0].Engine);
            Assert.Equal("27", saved.FallbackPlan[0].Quality);
            Assert.Contains(saved.FallbackPlan, step =>
                step.Engine == "amazon" && step.Quality == "ULTRA_HD_FLAC");
            Assert.Contains(saved.FallbackPlan, step =>
                step.Engine == "deezer" && step.Quality == "9");
            Assert.True(saved.FallbackPlan.Count > 3);
        }
        Assert.Equal("stereo", saved.ContentType);
        if (acquired) Assert.Equal(payload.AcquiredAudioPath, saved.AcquiredAudioPath);
    }

    [Fact]
    public void LiveSourceCannotAcceptStudioVariant()
    {
        var source = new TrackMatchSource(null, "Song (Live)", "Artist", null, 180000);
        var candidate = new TrackMatchCandidate("provider-live-1", null, "Song", "Artist", null, 180000);
        var validation = TrackCandidateValidator.Validate(source, candidate);

        Assert.False(validation.Accepted);
        Assert.Equal(LookupCandidateDisposition.DefinitivelyDifferent,
            FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, true));
    }

    [Fact]
    public async Task TidalExhaustedDifferentRecordingsProduceCompletedEmpty()
    {
        var service = TidalWithRows("""
            {"data":[{"type":"tracks","id":"99887766","attributes":{
              "title":"Other Song","artist":"Other Artist","isrc":"USZZZ9999999","duration":180}}],
              "meta":{"total":1}}
            """);

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.True(FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence) == EngineLookupStatus.CompletedEmpty,
            string.Join(" | ", lookup.Evidence.Select(route =>
                $"{route.RouteKey}:c={route.Completed}:e={route.Exhausted}:f={route.FailureClass}:"
                + string.Join(",", (route.Candidates ?? []).Select(c => $"{c.Disposition}/{c.Reason}")))));
        Assert.Contains(lookup.Evidence.SelectMany(route => route.Candidates ?? []),
            candidate => candidate.Disposition == LookupCandidateDisposition.DefinitivelyDifferent);
    }

    [Fact]
    public async Task TidalUnresolvedPlausibleRecordingPreventsCompletedEmpty()
    {
        var service = TidalWithRows("""
            {"data":[{"type":"tracks","id":"99887766","attributes":{
              "title":"Song","artist":"Artist"}}],
              "meta":{"total":1}}
            """);

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.Equal(EngineLookupStatus.Failed,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
        Assert.Contains(lookup.Evidence.SelectMany(route => route.Candidates ?? []),
            candidate => candidate.Disposition == LookupCandidateDisposition.Unresolved);
    }

    [Fact]
    public async Task TidalEmpty200WithoutNativeTotalDoesNotProveAbsence()
    {
        // The captured live ISRC/search lookups are exactly this shape: HTTP 200, zero rows,
        // no native total. Until the provider's completion semantics are established, that is
        // an unanswered lookup -- never a completed absence.
        var service = TidalWithRows("""{"data":[]}""");

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
        var tidalRoutes = lookup.Evidence.Where(route => route.RouteKey.StartsWith("tidal:v2-", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(tidalRoutes);
        Assert.All(tidalRoutes, route => Assert.False(route.Exhausted));
    }

    [Fact]
    public async Task TidalEmpty200WithNativeZeroTotalIsConclusive()
    {
        // Only a provider-supplied authoritative total may close an empty native filter.
        var service = TidalWithRows("""{"data":[],"meta":{"total":0}}""");

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
    }

    [Fact]
    public async Task TidalPositiveIsrcControlResolvesThroughTheNativeRoute()
    {
        // Positive control for the filter: a response carrying the exact ISRC must resolve.
        var service = TidalWithRows("""
            {"data":[{"type":"tracks","id":"12345","attributes":{
              "title":"Song","artist":"Artist","isrc":"USABC1234567","duration":180}}],
             "meta":{"total":1}}
            """);

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Contains("12345", lookup.Value ?? string.Empty);
    }

    [Fact]
    public async Task TidalNextPagePositiveIsDiscoveredAndResolves()
    {
        var service = TidalWithPages(
            """{"data":[{"type":"tracks","id":"99887766","attributes":{"title":"Other","artist":"Other","isrc":"USZZZ9999999","duration":180}}],"meta":{"total":2},"links":{"next":"https://openapi.tidal.com/v2/searchResults?offset=1"}}""",
            """{"data":[{"type":"tracks","id":"12345","attributes":{"title":"Song","artist":"Artist","isrc":"USABC1234567","duration":180}}],"meta":{"total":2}}""");

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Contains("12345", lookup.Value ?? string.Empty);
    }

    [Fact]
    public async Task TidalSecondPageFailureDoesNotBecomeAnAbsence()
    {
        var handler = new TidalPagingHandler(
            """{"data":[],"meta":{"total":2},"links":{"next":"https://openapi.tidal.com/v2/tracks?offset=1"}}""",
            HttpStatusCode.InternalServerError, "upstream");
        var service = TidalWithHandler(handler);

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
    }

    private static TidalDownloadService TidalWithPages(params string[] bodies)
        => TidalWithHandler(new TidalPagingHandler(bodies));

    private static TidalDownloadService TidalWithHandler(HttpMessageHandler handler)
    {
        var transport = new DeezSpoTag.Integrations.TargetApiTransport(
            new HttpClient(handler)) { SkipPacing = true, MaxAttempts = 1 };
        var catalog = new TidalCatalogClient(transport,
            _ => Task.FromResult<TidalTargetCredentials?>(new TidalTargetCredentials("token", "US")));
        return new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new TidalRegistryStub()), new TidalTokenStub(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance), catalog);
    }

    private sealed class TidalPagingHandler(params string[] bodies) : HttpMessageHandler
    {
        private int _index;
        public int Calls => Volatile.Read(ref _index);
        public List<string> Hosts { get; } = new();
        private readonly HttpStatusCode[] _statuses = bodies.Select(_ => HttpStatusCode.OK).ToArray();

        public TidalPagingHandler(string first, HttpStatusCode status, string error) : this(first)
        {
            _statuses[0] = status;
            _error = error;
        }

        private string? _error;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Hosts) Hosts.Add(request.RequestUri!.Host);
            var index = Math.Min(_index++, bodies.Length - 1);
            var content = index == 0 && _error is not null ? _error : bodies[index];
            return Task.FromResult(new HttpResponseMessage(_statuses[index]) { Content = new StringContent(content) });
        }
    }

    [Fact]
    public async Task TidalNextLinkOnForeignHostIsNotFollowed()
    {
        var handler = new TidalPagingHandler(
            """{"data":[],"meta":{"total":2},"links":{"next":"https://foreign.example/v2/tracks?offset=1"}}""",
            """{"data":[{"type":"tracks","id":"1","attributes":{"title":"Next","artist":"A","isrc":"USABC1234567","duration":180}}]}""");
        var service = TidalWithHandler(handler);

        var lookup = await service.ResolveTrackIdentityLookupAsync(
            "Song", "Artist", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.DoesNotContain("foreign.example", handler.Hosts);
        Assert.All(lookup.Evidence.Where(route => route.RouteKey.StartsWith("tidal:v2-", StringComparison.Ordinal)),
            route => Assert.False(route.Exhausted));
    }

    [Fact]
    public async Task MatrixTidalResolution_CapturesQualityFactsForAcceptedTrack()
    {
        var service = TidalWithRows("""
            {"data":[{"type":"tracks","id":"157768540","attributes":{
              "title":"Song","isrc":"USGZ20930467","duration":178},
              "relationships":{
                "artists":{"data":[{"type":"artists","id":"artist-1"}]},
                "albums":{"data":[{"type":"albums","id":"album-1"}]}}}],
             "included":[
               {"type":"artists","id":"artist-1","attributes":{"name":"Artist"}},
               {"type":"albums","id":"album-1","attributes":{"title":"Album"}}],
             "meta":{"total":1}}
            """);
        typeof(TidalDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new HttpClient(new NativeTidalTrackHandler("""
                {"id":157768540,"title":"Song","isrc":"USGZ20930467","duration":178,
                 "artist":{"name":"Artist"},"album":{"id":123,"title":"Album"},
                 "audioQuality":"LOSSLESS","audioModes":["STEREO"],
                 "mediaMetadata":{"tags":["LOSSLESS"]}}
                """)));
        var resolver = new DeezSpoTag.Web.Services.TrackIdentityResolver(null!, null!, service, null!, null!, null!, null!, null!, null,
            NullLogger<DeezSpoTag.Web.Services.TrackIdentityResolver>.Instance);
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "apple", "", "Song", "Artist", "Album", "USGZ20930467", 178000,
            TargetPlatforms: ["tidal"]);

        var result = await resolver.ResolveAsync(request, CancellationToken.None);

        Assert.Equal("157768540", result.TidalId);
        Assert.Equal("LOSSLESS", result.TidalAudioQuality);
        Assert.Contains("LOSSLESS", result.TidalMediaTags!);
        Assert.Contains("STEREO", result.TidalAudioModes!);
    }

    private sealed class NativeTidalTrackHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private static TidalDownloadService TidalWithRows(string body)
    {
        var transport = new DeezSpoTag.Integrations.TargetApiTransport(
            new HttpClient(new TidalRowsHandler(body))) { SkipPacing = true, MaxAttempts = 1 };
        var catalog = new TidalCatalogClient(transport,
            _ => Task.FromResult<TidalTargetCredentials?>(new TidalTargetCredentials("token", "US")));
        return new TidalDownloadService(NullLogger<TidalDownloadService>.Instance,
            new TidalApiProviderSource(new TidalRegistryStub()), new TidalTokenStub(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance), catalog);
    }

    private sealed class TidalRowsHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private sealed class TidalTokenStub : ITidalAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("token");
        public Task<string> GetCountryCodeAsync(CancellationToken ct) => Task.FromResult("US");
        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ValidateCredentialsAsync(CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() { }
    }

    private sealed class TidalRegistryStub : ITidalPublicProviderRegistry
    {
        public IReadOnlyList<TidalPublicProvider> Providers => [];
        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TidalPublicProvider>>([]);
        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken ct) => GetProvidersAsync(ct);
        public Task<TidalPublicProvider?> SetEnabledAsync(string id, bool enabled, CancellationToken ct) => Task.FromResult<TidalPublicProvider?>(null);
        public Task RecordSuccessAsync(string endpoint, long ms, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long ms, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string endpoint, string category, long ms, DateTimeOffset? until, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// An enabled step whose matrix ID is missing is skipped without any catalog
    /// lookup, and the walk proceeds to the later enabled step carrying a saved ID.
    /// </summary>
    [Fact]
    public async Task MissingMatrixIdAdvancesToLaterEnabledServiceWithoutCatalogLookup()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var payload = BuildPayload();
        await EnqueueAsync(payload);
        var amazon = new ThrowingAmazonResolver(httpFailure: false);
        var coordinator = BuildCoordinator(amazon);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal("deezer", payload.Engine);
        Assert.Equal("9", payload.Quality);
        Assert.Equal(2, payload.AutoIndex);
        Assert.Equal(0, amazon.CallCount);
        Assert.Contains(payload.FallbackHistory, attempt => attempt.StepId == "step-1" && attempt.Status == "skipped");
        var skipped = Assert.Single(payload.FallbackHistory, attempt => attempt.StepId == "step-1");
        Assert.Equal(FallbackFailureClassifier.IdentityUnresolved, skipped.ErrorClass);
        Assert.Contains("no matrix ID", skipped.Detail, StringComparison.OrdinalIgnoreCase);
        var saved = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(saved);
        Assert.Equal("deezer", saved.Engine);
        Assert.Equal("queued", saved.Status);
        var persisted = JsonSerializer.Deserialize<QobuzQueueItem>(saved.PayloadJson!);
        Assert.NotNull(persisted);
        Assert.Contains(persisted.FallbackHistory, attempt => attempt.StepId == "step-1" && attempt.Status == "skipped");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavedPlanEnforcesSnapshotEngineAndQualityBeforeProviderLookup(bool engineEnabled, bool qualityEnabled)
    {
        // The snapshot's engine/quality enablement is checked before any dispatch work:
        // a disabled step records source_disabled, and an enabled step without a matrix
        // ID is skipped without a provider lookup.
        var settings = new DeezSpoTagSettings { Service = "custom", FallbackBitrate = true, FallbackSearch = true };
        settings.DownloadEngineOrder.Enabled = true;
        var amazon = settings.DownloadEngineOrder.Engines.Find(engine => engine.Engine == "amazon")!;
        amazon.Enabled = engineEnabled;
        amazon.Qualities.Find(quality => quality.Quality == "OPUS")!.Enabled = qualityEnabled;
        var payload = BuildPayload();
        payload.FallbackPlan[1] = new("step-1", "amazon", "OPUS", [], "mapped_url");
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(settings);
        await EnqueueAsync(payload);
        var resolver = new ThrowingAmazonResolver(false);

        Assert.True(await BuildCoordinator(resolver).TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None));

        var enabled = engineEnabled && qualityEnabled;
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal("deezer", payload.Engine);
        Assert.Equal(2, payload.AutoIndex);
        Assert.Equal("step-2", payload.FallbackPlan[2].StepId);
        if (!enabled)
            Assert.Contains(payload.FallbackHistory, attempt => attempt.StepId == "step-1"
                && attempt.Status == "skipped" && attempt.ErrorClass == "source_disabled");
        else
            Assert.Contains(payload.FallbackHistory, attempt => attempt.StepId == "step-1"
                && attempt.Status == "skipped"
                && attempt.ErrorClass == FallbackFailureClassifier.IdentityUnresolved);
    }

    [Theory]
    [InlineData(true, true, "tidal", true)]
    [InlineData(false, true, "tidal", false)]
    [InlineData(true, false, "tidal", false)]
    [InlineData(true, true, "amazon", false)]
    public async Task MultiQualityAtmosSecondary_CoordinatorOnlyAdvancesSelectedEnabledProvider(
        bool provenance, bool engineEnabled, string stepEngine, bool expected)
    {
        var settings = _settings.LoadSettings();
        settings.MultiQuality = new MultiQualityDownloadSettings
        {
            Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal", AtmosFallbackEnabled = false
        };
        settings.DownloadEngineOrder.Enabled = true;
        foreach (var engine in settings.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engineEnabled && engine.Engine == "tidal";
            foreach (var quality in engine.Qualities)
                quality.Enabled = quality.Quality != "DOLBY_ATMOS";
        }
        var payload = BuildPayload();
        payload.ContentType = "atmos";
        payload.QualityBucket = "atmos";
        payload.MultiQualityAtmosSecondary = provenance;
        payload.TidalId = "557456519";
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(settings);
        payload.FallbackPlan =
        [
            new("step-0", "apple", "ATMOS", [], "isrc"),
            new("step-1", stepEngine, "DOLBY_ATMOS", [], "mapped_url")
        ];
        await EnqueueAsync(payload);

        var advanced = await BuildCoordinator(new ThrowingAmazonResolver(false))
            .TryAdvanceAsync(payload.Id, "apple", payload, CancellationToken.None);
        Assert.False(advanced);
        if (expected)
        {
            Assert.Contains(payload.FallbackHistory, attempt =>
                attempt.StepId == "step-1" && attempt.ErrorClass == "provider_manifest_unavailable");
        }
        else
            Assert.Contains(payload.FallbackHistory, attempt =>
                attempt.StepId == "step-1" && attempt.ErrorClass == "source_disabled");
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var payload = BuildPayload();
        await EnqueueAsync(payload);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var coordinator = BuildCoordinator(new CancelingAmazonResolver(cancellation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, cancellation.Token));
    }

    [Fact]
    public async Task RepositoryFailurePropagates()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = "Data Source=/dev/null/queue.db",
            ["DataDirectory"] = _root
        }).Build();
        var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        var payload = BuildPayload();
        payload.AutoIndex = 1;
        var coordinator = BuildCoordinator(new ThrowingAmazonResolver(false), repository);

        await Assert.ThrowsAsync<IOException>(() =>
            coordinator.TryAdvanceAsync(payload.Id, "amazon", payload, CancellationToken.None));
    }

    [Fact]
    public async Task SavedPlanDispatchesPersistedTidalIdWithoutAnIsrcOrCatalogService()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.Isrc = string.Empty;
        payload.TidalId = "125064025";
        payload.FallbackPlan[1] = new("step-1", "tidal", "LOSSLESS", [], "mapped_url");
        await EnqueueAsync(payload);
        // A missing resolver would be logged as an enrichment failure if called.
        var log = new CapturingDownloadLog();
        var coordinator = new EngineFallbackCoordinator(_repository, _settings,
            null!, BuildFallbackSearchService(), log);

        Assert.True(await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None));

        var saved = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(saved);
        Assert.Equal("tidal", saved.Engine);
        var persisted = JsonSerializer.Deserialize<QobuzQueueItem>(saved.PayloadJson!)!;
        Assert.Equal("125064025", persisted.TidalId);
        Assert.Equal("LOSSLESS", persisted.Quality);
        Assert.Equal(1, persisted.AutoIndex);
        Assert.Empty(persisted.FallbackSeedId);
        Assert.DoesNotContain(log.Activity, message => message.Contains("ISRC enrichment", StringComparison.Ordinal));
    }

    /// <summary>
    /// A matrix engine with no approved ID is skipped from its recorded outcome alone:
    /// no catalog lookup runs for it, and the walk advances to the next enabled step
    /// carrying a saved ID, at that step's quality.
    /// </summary>
    [Fact]
    public async Task FallbackWalk_MissingMatrixIdSkipsWithoutSearchAndAdvancesToSavedIdStep()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var payload = BuildPayload();
        payload.SourceUrl = "https://www.deezer.com/track/456";
        payload.QobuzId = string.Empty;
        payload.TidalId = "557456519";
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "qobuz", "6", [], "isrc"),
            new("step-2", "tidal", "LOSSLESS", [], "mapped_url")
        ];
        payload.MatrixOutcomes =
        [
            new MatrixPlatformOutcome("qobuz", MatrixPlatformOutcome.CompletedEmpty),
            new MatrixPlatformOutcome("tidal", MatrixPlatformOutcome.Resolved)
        ];
        await EnqueueAsync(payload);
        var amazon = new ThrowingAmazonResolver(false);
        var coordinator = BuildCoordinator(amazon);

        Assert.True(await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None));

        Assert.Equal("tidal", payload.Engine);
        Assert.Equal("LOSSLESS", payload.Quality);
        Assert.Equal(2, payload.AutoIndex);
        Assert.Equal("557456519", payload.TidalId);
        var skipped = Assert.Single(payload.FallbackHistory, attempt => attempt.StepId == "step-1");
        Assert.Equal("skipped", skipped.Status);
        Assert.Equal(FallbackFailureClassifier.Unavailable, skipped.ErrorClass);
        Assert.Empty(payload.FallbackSeedId);
        var saved = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(saved);
        var persisted = JsonSerializer.Deserialize<QobuzQueueItem>(saved.PayloadJson!)!;
        Assert.Contains(persisted.MatrixOutcomes, outcome =>
            outcome.Platform == "qobuz" && outcome.Status == MatrixPlatformOutcome.CompletedEmpty);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("999999999999999999999999999999")]
    public async Task InvalidTidalIdFailsOpenWhenNoEngineIsWired(string tidalId)
    {
        var service = BuildFallbackSearchService();

        var result = await service.ResolveAsync(
            BuildFallbackSearchRequest("tidal", tidalId),
            CancellationToken.None);

        // The metadata-resolution path stays reachable; with no Tidal engine wired the
        // route fails open with its manifest cause instead of a generic unresolved.
        Assert.Null(result.ResolvedUrl);
        Assert.Equal(EngineLookupStatus.Failed, result.Status);
        Assert.Equal(FallbackFailureClassifier.ProviderManifestUnavailable, result.FailureClass);
    }

    [Fact]
    public async Task EmptyTidalIdWithSearchDisabled_FallsThroughUnresolved()
    {
        var service = BuildFallbackSearchService();

        var result = await service.ResolveAsync(
            BuildFallbackSearchRequest("tidal", tidalId: ""),
            CancellationToken.None);

        // No saved identity and search disabled: the tidal branch never runs, and the
        // walk records the legacy unresolved identity for the step.
        Assert.Null(result.ResolvedUrl);
        Assert.Equal(EngineLookupStatus.Resolved, result.Status);
        Assert.Equal("unresolved", result.ResolutionSource);
    }

    [Fact]
    public async Task ManualSoulseekPeerSelectionCannotAdvanceEvenWithAnOldCrossEnginePlan()
    {
        var payload = new SoulseekQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            SourceService = "soulseek",
            SourceUrl = "https://www.deezer.com/track/123",
            Artist = "Selected Artist",
            Title = "Selected Track",
            Quality = "FLAC",
            SoulseekUsername = "selected-peer",
            SoulseekRemotePath = "Album/Selected Track.flac",
            SoulseekQualityCode = "FLAC",
            AutoIndex = 0,
            FallbackPlan =
            [
                new("step-0", "soulseek", "FLAC", [], "mapped_url"),
                new("step-1", "deezer", "9", [], "direct_url")
            ]
        };

        var advanced = await BuildCoordinator(new ThrowingAmazonResolver(false))
            .TryAdvanceAsync(payload.Id, "soulseek", payload, CancellationToken.None);

        Assert.False(advanced);
        Assert.Equal("soulseek", payload.Engine);
        Assert.Equal("FLAC", payload.Quality);
        Assert.Empty(payload.FallbackHistory);
    }

    [Fact]
    public async Task FailedManualSoulseekPeerSelectionIsNotAutomaticallyRetried()
    {
        var payload = new SoulseekQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            SourceService = "soulseek",
            Artist = "Selected Artist",
            Title = "Selected Track",
            Quality = "FLAC",
            SoulseekUsername = "selected-peer",
            SoulseekRemotePath = "Album/Selected Track.flac",
            SoulseekQualityCode = "FLAC"
        };
        await _repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
            TrackTitle: payload.Title, Isrc: null, DeezerTrackId: null,
            DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
            AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            Status: "failed", PayloadJson: JsonSerializer.Serialize(payload), Progress: 0,
            Downloaded: 0, Failed: 1, Error: "selected file failed", CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow));
        // Recreate the repository as a restarted process would: the selected peer, path and quality must
        // come back from durable queue JSON, not from an object retained in memory.
        var reopened = new DownloadQueueRepository(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
                ["DataDirectory"] = _root
            })
            .Build(), NullLogger<DownloadQueueRepository>.Instance);
        var saved = await reopened.GetByUuidAsync(payload.Id);
        Assert.NotNull(saved);
        var restored = JsonSerializer.Deserialize<SoulseekQueueItem>(saved.PayloadJson!);
        Assert.NotNull(restored);
        Assert.Equal("selected-peer", restored.SoulseekUsername);
        Assert.Equal("Album/Selected Track.flac", restored.SoulseekRemotePath);
        Assert.Equal("FLAC", restored.SoulseekQualityCode);
        Assert.True(SoulseekPinnedCandidatePolicy.IsManualSelection(restored));

        var retry = new DownloadRetryScheduler(
            reopened, _settings, new NullActivityLogWriter(), new DeezSpoTagListener(),
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());

        var scheduled = await retry.ScheduleRetryAsync(payload.Id, "soulseek", "selected file failed");

        Assert.False(scheduled);
        Assert.False(await _repository.HasScheduledRetriesAsync());

        // A legacy persisted retry-waiting row for a manual selection must not come back
        // queued either: the compatibility sweep settles it as failed.
        var legacy = await SeedDueRetryAsync("legacy-soulseek-selection", 1, retryEngine: "soulseek",
            due: DateTimeOffset.UtcNow.AddMinutes(-1), payloadJson: JsonSerializer.Serialize(payload));
        Assert.Equal("retry_waiting", legacy.Status);

        Assert.True(await retry.RunRetrySweepAsync());
        Assert.Equal("failed", (await _repository.GetByUuidAsync("legacy-soulseek-selection"))!.Status);
        Assert.False(await _repository.HasScheduledRetriesAsync());
    }

    [Theory]
    // Requested single, seed finds the same song on an album.
    [InlineData("Track - Single", "The Album")]
    // Requested album track, seed finds the same song on a single.
    [InlineData("The Album", "Track - Single")]
    public async Task FallbackWalk_Exhausted_FindsSeedWithoutAdvancingDownloadStep(string requestedAlbum, string candidateAlbum)
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.RetryGeneration = 2;
        payload.IdentityPreparationStage = QueuePreResolutionPayload.MetadataRecoveryComplete;
        payload.Title = "Track";
        payload.Artist = "Artist";
        payload.Album = requestedAlbum;
        payload.DurationSeconds = 200;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.MatrixOutcomes =
        [
            new MatrixPlatformOutcome("deezer", MatrixPlatformOutcome.CompletedEmpty)
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 2)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver(candidateAlbum);
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // The recorded matrix outcome conclusively rejects the requested edition on
        // Deezer without another lookup; only then does seed discovery accept the
        // other-edition copy. The seed is persisted for the shared matrix pending
        // resolution: no download step advances, no mapped selection exists yet, and
        // the requested edition's SourceUrl/IDs/tags are untouched.
        Assert.True(advanced);
        Assert.Equal(1, deezerResolver.CallCount);
        Assert.Equal("qobuz", payload.Engine);
        Assert.Equal(0, payload.AutoIndex);
        Assert.Equal("https://play.qobuz.com/track/123", payload.SourceUrl);
        Assert.Equal(string.Empty, payload.DeezerId);
        Assert.Equal("deezer", payload.FallbackSeedCatalog);
        Assert.Equal("999001", payload.FallbackSeedId);
        Assert.Equal("https://www.deezer.com/track/999001", payload.FallbackSeedUrl);
        Assert.Equal(candidateAlbum, payload.FallbackSeedAlbum);
        Assert.Equal("deezer:999001", Assert.Single(payload.FallbackSeedTriedKeys));
        Assert.Empty(payload.FallbackSeedMappedCandidates);
        Assert.Equal(string.Empty, payload.FallbackSeedMappedEngine);
        Assert.Equal(requestedAlbum, payload.Album);
        Assert.Equal("Track", payload.Title);

        var saved = await _repository.GetByUuidAsync(payload.Id);
        Assert.NotNull(saved);
        Assert.Equal("qobuz", saved!.Engine);
        Assert.Equal("queued", saved.Status);
        var persisted = JsonSerializer.Deserialize<QobuzQueueItem>(saved.PayloadJson!)!;
        Assert.Equal(string.Empty, persisted!.DeezerId);
        Assert.Equal("deezer", persisted.FallbackSeedCatalog);
        Assert.Equal("999001", persisted.FallbackSeedId);
        Assert.Equal("https://www.deezer.com/track/999001", persisted.FallbackSeedUrl);
        Assert.Equal("deezer:999001", Assert.Single(persisted.FallbackSeedTriedKeys));
        Assert.Equal("https://play.qobuz.com/track/123", persisted.SourceUrl);
    }

    [Fact]
    public async Task FallbackWalk_Seed_NeverRepeatsAnAlreadyTriedSeed()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.RetryGeneration = 2;
        payload.IdentityPreparationStage = QueuePreResolutionPayload.MetadataRecoveryComplete;
        payload.Album = "Original Album";
        payload.DurationSeconds = 200;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.FallbackSeedTriedKeys = ["deezer:999001"];
        payload.MatrixOutcomes =
        [
            new MatrixPlatformOutcome("deezer", MatrixPlatformOutcome.CompletedEmpty)
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 2)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver("The Album", "Another Album");
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // The already-tried seed is excluded and the next verified catalog candidate
        // becomes this generation's single seed.
        Assert.True(advanced);
        Assert.Equal("999002", payload.FallbackSeedId);
        Assert.Equal("https://www.deezer.com/track/999002", payload.FallbackSeedUrl);
        Assert.Equal(2, payload.FallbackSeedTriedKeys.Count);
        Assert.Contains("deezer:999001", payload.FallbackSeedTriedKeys);
        Assert.Contains("deezer:999002", payload.FallbackSeedTriedKeys);
        Assert.Equal(string.Empty, payload.DeezerId);
    }

    [Fact]
    public async Task FallbackWalk_Seed_LiveSwitchGatesSeedNotTheSavedSnapshot()
    {
        // The saved switch governs the matrix walk itself; seed discovery follows
        // today's (off) switch even though the item was queued while the switch was on.
        var savedSwitch = new DeezSpoTagSettings { FallbackSearch = true };
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = false;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.Album = "Original Album";
        payload.DurationSeconds = 200;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(savedSwitch);
        payload.MatrixOutcomes =
        [
            new MatrixPlatformOutcome("deezer", MatrixPlatformOutcome.CompletedEmpty)
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 0)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver("The Album");
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // The recorded matrix outcome conclusively answered the Deezer step without a
        // lookup, and seed discovery never ran under the live (off) switch.
        Assert.False(advanced);
        Assert.Equal(0, deezerResolver.CallCount);
        Assert.Equal(string.Empty, payload.FallbackSeedCatalog);
        Assert.Equal(string.Empty, payload.FallbackSeedId);
        Assert.Empty(payload.FallbackSeedTriedKeys);
    }

    [Fact]
    public async Task FallbackWalk_Seed_SavedOffWalkUnanswered_WaitsEvenWhenLiveOn()
    {
        var savedSwitch = new DeezSpoTagSettings { FallbackSearch = false };
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.Album = "Original Album";
        payload.DurationSeconds = 200;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(savedSwitch);
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 0)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver("The Album");
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // With the saved search off the walk never searched Deezer, so its outcome is
        // unanswered rather than confirmed unavailability: seed discovery waits.
        Assert.False(advanced);
        Assert.Equal(0, deezerResolver.CallCount);
        Assert.Equal(string.Empty, payload.FallbackSeedId);
    }

    [Fact]
    public async Task FallbackWalk_Seed_LiveOnSeedsAfterConclusiveHistoryEvenWhenSavedOff()
    {
        var savedSwitch = new DeezSpoTagSettings { FallbackSearch = false };
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.RetryGeneration = 2;
        payload.IdentityPreparationStage = QueuePreResolutionPayload.MetadataRecoveryComplete;
        payload.Album = "Original Album";
        payload.DurationSeconds = 200;
        payload.AutoIndex = 1;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(savedSwitch);
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 2),
            new("step-1", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 2)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver("The Album");
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, payload.RetryGeneration),
            "diagnostic: plan is not conclusively unavailable for the current generation");
        // Both enabled steps already conclusively answered for the requested edition,
        // so today's live switch alone gates seed discovery.
        Assert.True(advanced);
        Assert.Equal(1, deezerResolver.CallCount);
        Assert.Equal("999001", payload.FallbackSeedId);
        Assert.Equal(1, payload.AutoIndex);
        Assert.Equal(string.Empty, payload.DeezerId);
    }

    [Fact]
    public async Task FallbackWalk_Seed_CompletedEmptyLeavesOriginalVerdictsUntouched()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.Album = "Original Album";
        payload.DurationSeconds = 200;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.MatrixOutcomes =
        [
            new MatrixPlatformOutcome("deezer", MatrixPlatformOutcome.CompletedEmpty)
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 0)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver();
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // No catalog produced a verified seed. The only step-1 verdict is the recorded
        // matrix completed-empty answer; seed discovery adds no verdict of its own.
        Assert.False(advanced);
        Assert.Equal(string.Empty, payload.FallbackSeedId);
        var walkAnswer = Assert.Single(payload.FallbackHistory, attempt => attempt.StepId == "step-1");
        Assert.Equal("skipped", walkAnswer.Status);
        Assert.Equal(FallbackFailureClassifier.Unavailable, walkAnswer.ErrorClass);
    }

    [Fact]
    public async Task FallbackWalk_Seed_TransientFailureWaitsForRetry()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.Album = "Original Album";
        payload.DurationSeconds = 200;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.MatrixOutcomes =
        [
            new MatrixPlatformOutcome("deezer", MatrixPlatformOutcome.Failed,
                FallbackFailureClassifier.ProviderTimeout)
        ];
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 0)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new ThrowingDeezerResolver();
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // The recorded matrix outcome failed operationally: no absence may be concluded
        // from it, no lookup runs for the step, seed discovery never runs, and the item
        // stays retry-eligible.
        Assert.False(advanced);
        Assert.Equal(0, deezerResolver.CallCount);
        Assert.Equal(string.Empty, payload.FallbackSeedId);
        var walkAnswer = Assert.Single(payload.FallbackHistory, attempt => attempt.StepId == "step-1");
        Assert.NotEqual(FallbackFailureClassifier.Unavailable, walkAnswer.ErrorClass);
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, payload.RetryGeneration));
    }

    [Fact]
    public async Task FallbackWalk_Seed_AppleSearchSkipsTheRequestedEditionCandidate()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.RetryGeneration = 2;
        payload.IdentityPreparationStage = QueuePreResolutionPayload.MetadataRecoveryComplete;
        payload.Album = "Original Album";
        payload.AutoIndex = 1;
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "apple", "ALAC", [], "isrc")
        ];
        // The requested edition's Apple identity is in the matrix and its step already
        // conclusively failed this generation: seed discovery must skip that identity
        // and accept the same recording's other-edition song as the seed instead.
        payload.AppleId = "111222333";
        payload.Isrc = string.Empty;
        payload.SourceUrl = string.Empty;
        payload.FallbackHistory =
        [
            new("step-0", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 2),
            new("step-1", "skipped", FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.", 2)
        ];
        await EnqueueAsync(payload);

        var catalog = new AppleMusicCatalogService(new TwoSongSearchHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal("qobuz", payload.Engine);
        Assert.Equal(1, payload.AutoIndex);
        Assert.Equal("apple", payload.FallbackSeedCatalog);
        Assert.Equal("444555666", payload.FallbackSeedId);
        Assert.Equal("https://music.apple.com/us/song/444555666?i=444555666", payload.FallbackSeedUrl);
        Assert.Empty(payload.FallbackSeedMappedCandidates);
        // The requested edition's matrix identity and source are untouched.
        Assert.Equal("111222333", payload.AppleId);
        Assert.Equal(string.Empty, payload.SourceUrl);
        Assert.Equal("apple:444555666", Assert.Single(payload.FallbackSeedTriedKeys));
    }

    [Fact]
    public async Task FallbackWalk_MappedSeedFailureAdvancesToNextCandidateWithoutSearchingAgain()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        payload.AcceptFallbackSeed(
            "spotify", "sp-alt", "https://open.spotify.com/track/sp-alt",
            "Track", "Artist", "The Album", null, 200000);
        payload.FallbackSeedMappedCandidates =
        [
            new("qobuz", "888000", "https://play.qobuz.com/track/888000", "step-0", "27"),
            new("deezer", "999001", "https://www.deezer.com/track/999001", "step-1", "9")
        ];
        payload.SelectFallbackSeedMappedCandidate(payload.FallbackSeedMappedCandidates[0]);
        payload.FallbackHistory =
        [
            new("step-0", "failed", FallbackFailureClassifier.ProviderTransient,
                "mapped acquisition failed", 0)
        ];
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver("The Album");
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        // The same seed's next untried mapped candidate dispatches in saved-plan
        // order; no catalog search runs again and the original SourceUrl/IDs stay put.
        Assert.True(advanced);
        Assert.Equal(0, deezerResolver.CallCount);
        Assert.Equal("deezer", payload.Engine);
        Assert.Equal(1, payload.AutoIndex);
        Assert.Equal("spotify", payload.FallbackSeedCatalog);
        Assert.Equal("deezer", payload.FallbackSeedMappedEngine);
        Assert.Equal("999001", payload.FallbackSeedMappedId);
        Assert.Equal("step-1", payload.FallbackSeedMappedStepId);
        Assert.Contains("step-0", payload.FallbackSeedAttemptedStepIds);
        Assert.Contains("step-1", payload.FallbackSeedAttemptedStepIds);
        Assert.Equal(string.Empty, payload.DeezerId);
        Assert.Equal("https://play.qobuz.com/track/123", payload.SourceUrl);

        var saved = await _repository.GetByUuidAsync(payload.Id);
        Assert.Equal("deezer", saved!.Engine);
        Assert.Equal("queued", saved.Status);
        var persisted = JsonSerializer.Deserialize<QobuzQueueItem>(saved.PayloadJson!)!;
        Assert.Equal("999001", persisted!.FallbackSeedMappedId);
        Assert.Equal("step-1", persisted.FallbackSeedMappedStepId);
    }

    [Fact]
    public async Task FallbackWalk_Exhausted_SeedSkippedWhenFallbackSearchOff()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = false;
        settings.MaxRetries = 3;
        _settings.SaveSettings(settings);

        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.DeezerId = string.Empty;
        await EnqueueAsync(payload);

        var deezerResolver = new RecordingDeezerResolver("The Album");
        var coordinator = BuildCoordinatorWithDeezer(deezerResolver);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.False(advanced);
        Assert.Equal(0, deezerResolver.CallCount);
        Assert.Equal(0, payload.AutoIndex);
        Assert.Equal(string.Empty, payload.FallbackSeedId);
    }

    private EngineFallbackCoordinator BuildCoordinatorWithDeezer(IDeezerFallbackTrackResolver deezerResolver)
    {
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            deezerFallbackTrackResolver: deezerResolver);
        return new EngineFallbackCoordinator(_repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
    }

    private sealed class RecordingDeezerResolver(params string[] albumTitles) : IDeezerFallbackTrackResolver
    {
        public int CallCount { get; private set; }

        public Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<DeezSpoTag.Core.Models.Deezer.ApiTrack?>(BuildCandidate(0, title, artist));
        }

        public Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
        {
            CallCount++;
            var candidates = new List<DeezSpoTag.Core.Models.Deezer.ApiTrack>();
            for (var index = 0; index < albumTitles.Length; index++)
            {
                candidates.Add(BuildCandidate(index, title, artist));
            }

            return Task.FromResult<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>>(candidates);
        }

        private DeezSpoTag.Core.Models.Deezer.ApiTrack? BuildCandidate(int index, string title, string artist)
            => index >= albumTitles.Length
                ? null
                : new DeezSpoTag.Core.Models.Deezer.ApiTrack
                {
                    Id = (999001 + index).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Title = title,
                    Isrc = string.Empty,
                    Duration = 200,
                    Artist = new DeezSpoTag.Core.Models.Deezer.ApiArtist { Name = artist },
                    Album = new DeezSpoTag.Core.Models.Deezer.ApiAlbum { Title = albumTitles[index] }
                };
    }

    private sealed class ThrowingDeezerResolver : IDeezerFallbackTrackResolver
    {
        public int CallCount { get; private set; }

        public Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new HttpRequestException("Provider HTTP 503", null, HttpStatusCode.ServiceUnavailable);
        }

        public Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new HttpRequestException("Provider HTTP 503", null, HttpStatusCode.ServiceUnavailable);
        }
    }

    private EngineFallbackCoordinator BuildCoordinator(
        IAmazonFallbackTrackResolver amazon,
        DownloadQueueRepository? repository = null)
    {
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            amazonFallbackTrackResolver: amazon);
        return new EngineFallbackCoordinator(repository ?? _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
    }

    private EngineFallbackSearchService BuildFallbackSearchService()
    {
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        return new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
    }

    private static EngineFallbackSearchRequest BuildFallbackSearchRequest(string engine, string tidalId) => new(
        Engine: engine,
        SourceUrl: "https://www.deezer.com/track/4249878541",
        SpotifyId: string.Empty,
        AppleId: string.Empty,
        QobuzId: string.Empty,
        TidalId: tidalId,
        AmazonId: string.Empty,
        Isrc: "KEUM71900021",
        Title: "Pandana",
        Artist: "Ethic Entertainment",
        Album: "Pandana",
        DurationMs: 223000,
        DeezerId: "4249878541",
        Quality: "HI_RES",
        ContentType: "stereo",
        Storefront: "us",
        Language: "en-US",
        MediaUserToken: null,
        UserCountry: "US",
        FallbackSearchEnabled: false);


    /// <summary>
    /// A conclusive Deezer answer closes only the saved step that produced it. The attempt
    /// lands on the engine's own plan step (deezer/9), never on another engine's row, and
    /// the item stays "failed" while saved work remains unanswered. Only when every enabled
    /// saved step has answered conclusively does the shared reducer call it unavailable.
    /// </summary>
    [Fact]
    public async Task ConclusiveDeezerAnswer_ClosesOnlyItsOwnSavedStep()
    {
        var payload = new DeezerQueueItem
        {
            Id = Guid.NewGuid().ToString("N"), Engine = "deezer", SourceService = "deezer",
            SourceUrl = "https://www.deezer.com/track/123", Title = "Track", Artist = "Artist",
            Album = "Album", Isrc = "USAAA1234567", DeezerId = "456", Quality = "9",
            ContentType = "stereo", AutoIndex = 0,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "deezer", "9", [], "direct_url"),
                new("step-2", "deezer", "1", [], "direct_url")
            ]
        };
        var message = "requested quality is unavailable on deezer for your account";
        var errorClass = FallbackFailureClassifier.ClassifyConclusiveDeezerAnswer(null, message);

        var recorded = EngineAudioPostDownloadHelper.RecordConclusiveStepAnswer(
            payload, "deezer", payload.Quality, errorClass, message);

        Assert.True(recorded);
        var attempt = Assert.Single(payload.FallbackHistory);
        Assert.Equal("step-1", attempt.StepId);
        Assert.Equal(FallbackFailureClassifier.QualityBelowRequested, attempt.ErrorClass);
        // The qobuz step and the second deezer quality have not answered.
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot));
        Assert.Equal("failed", EngineAudioPostDownloadHelper.ResolveTerminalDownloadStatus(
            payload, payload.Id, message, NullLogger.Instance));

        // Close the remaining saved steps with conclusive answers of their own.
        EngineAudioPostDownloadHelper.RecordConclusiveStepAnswer(
            payload, "qobuz", "7", FallbackFailureClassifier.Unavailable, "qobuz quality=7: recording absent");
        EngineAudioPostDownloadHelper.RecordConclusiveStepAnswer(
            payload, "deezer", "1", FallbackFailureClassifier.QualityBelowRequested, "deezer quality=1: below request");

        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot));
        Assert.Equal("unavailable", EngineAudioPostDownloadHelper.ResolveTerminalDownloadStatus(
            payload, payload.Id, message, NullLogger.Instance));
    }


    /// <summary>
    /// An Apple catalogue outage during the fallback walk is an unanswered route with its
    /// real cause, not an unresolved identity and never absence: the failed step records
    /// its classified failure and the walk continues to the next saved engine.
    /// </summary>
    [Fact]
    public async Task AppleCatalogOutage_FailsItsStepAndTheWalkContinues()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new ThrowingHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "apple", "ALAC", [], "isrc"),
            new("step-2", "deezer", "9", [], "direct_url")
        ];
        payload.AutoIndex = 0;
        payload.Isrc = "USAAA1234567";
        await EnqueueAsync(payload);

        // The Apple step fails its lookup and the walk advances to the Deezer step.
        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal("deezer", payload.Engine);
        Assert.Equal(2, payload.AutoIndex);
        var appleFailure = Assert.Single(payload.FallbackHistory,
            attempt => attempt.StepId == "step-1");
        Assert.Equal("skipped", appleFailure.Status);
        Assert.NotEqual(FallbackFailureClassifier.Unavailable, appleFailure.ErrorClass);
        Assert.NotEqual(FallbackFailureClassifier.QualityBelowRequested, appleFailure.ErrorClass);
        Assert.NotEqual("unresolved", appleFailure.ErrorClass);
        // A failed lookup is an unanswered route: the item is not unavailable.
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, payload.RetryGeneration));
    }


    /// <summary>
    /// An unknown or missing Atmos capability check is an unanswered route - the provider
    /// quality could not be established - and neither can contribute to an unavailable
    /// verdict, while the walk continues to later saved steps.
    /// </summary>
    [Theory]
    [InlineData(true)]   // probe answered unknown (null)
    [InlineData(false)]  // capability resolver not registered at all
    public async Task AtmosCapabilityUnknownOrMissing_IsUnansweredAndNeverConclusive(bool resolverRegistered)
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new TokenAndSongHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            appleAtmosCapabilityResolver: resolverRegistered ? new ExplicitNegativeAtmosResolver(answer: null) : null,
            amazonFallbackTrackResolver: new ResolvingAmazonResolver());
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "tidal", "DOLBY_ATMOS", [], "isrc"),
            new("step-1", "apple", "ATMOS", [], "isrc"),
            new("step-2", "amazon", "DOLBY_ATMOS", [], "mapped_url")
        ];
        payload.AutoIndex = 0;
        payload.Isrc = "USAAA1234567";
        payload.ContentType = "atmos";
        payload.AppleId = "1853028391";
        payload.AmazonId = "B0HHFY6VL1";
        await EnqueueAsync(payload);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "tidal", payload, CancellationToken.None);

        // The unanswered capability check does not stop the walk.
        Assert.True(advanced);
        Assert.Equal("amazon", payload.Engine);
        var atmosStep = Assert.Single(payload.FallbackHistory, attempt =>
            string.Equals(attempt.StepId, "step-1", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(FallbackFailureClassifier.QualityBelowRequested, atmosStep.ErrorClass);
        Assert.NotEqual(FallbackFailureClassifier.Unavailable, atmosStep.ErrorClass);
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, payload.RetryGeneration));
    }

    /// <summary>
    /// A positively available Atmos capability keeps the resolved identity: the step
    /// advances with the resolved Apple identity exactly as before the tri-state change.
    /// </summary>
    [Fact]
    public async Task AtmosCapabilityPositive_ResolvesTheIdentity()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new TokenAndSongHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            appleAtmosCapabilityResolver: new ExplicitNegativeAtmosResolver(answer: true));
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "tidal", "DOLBY_ATMOS", [], "isrc"),
            new("step-1", "apple", "ATMOS", [], "isrc")
        ];
        payload.AutoIndex = 0;
        payload.Isrc = "USAAA1234567";
        payload.ContentType = "atmos";
        payload.AppleId = "1853028391";
        await EnqueueAsync(payload);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "tidal", payload, CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal("apple", payload.Engine);
        Assert.DoesNotContain(payload.FallbackHistory, attempt =>
            string.Equals(attempt.StepId, "step-1", StringComparison.OrdinalIgnoreCase));
    }


    /// <summary>
    /// The saved search preference gates every metadata-search branch the same way: with
    /// search disabled, no metadata search runs for any engine, while direct saved
    /// identities keep resolving without it.
    /// </summary>
    [Fact]
    public async Task DisabledSearchPreference_SkipsEveryMetadataSearchBranch()
    {
        var amazon = new ThrowingAmazonResolver(false);
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            amazonFallbackTrackResolver: amazon);
        var request = new EngineFallbackSearchRequest(
            "amazon", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "USAAA1234567",
            "Track", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, string.Empty,
            string.Empty, null, string.Empty, false);

        var disabled = await search.ResolveAsync(request, CancellationToken.None);
        Assert.Equal(0, amazon.CallCount);

        var enabledRequest = request with { FallbackSearchEnabled = true };
        // With the preference on, the metadata search runs and this fake resolver answers
        // with an operational failure - exactly the evidence the run was looking for.
        await Assert.ThrowsAnyAsync<Exception>(() => search.ResolveAsync(enabledRequest, CancellationToken.None));
        Assert.Equal(1, amazon.CallCount);

        // A saved direct ID resolves without the search preference being consulted.
        var directRequest = request with { AmazonId = "B0DIRECTID" };
        var direct = await search.ResolveAsync(directRequest, CancellationToken.None);
        Assert.Equal("https://music.amazon.com/tracks/B0DIRECTID", direct.ResolvedUrl);
        Assert.Equal(1, amazon.CallCount);
    }

    /// <summary>
    /// Matrix-only audio identity: a saved ID is authoritative for its engine even when
    /// the saved Fallback Search preference is ON. The direct-ID branch must win before
    /// any title/artist/ISRC catalog search for Deezer, Qobuz, Amazon, and Apple alike.
    /// </summary>
    [Fact]
    public async Task SavedMatrixIdWinsOverCatalogSearch_EvenWithFallbackSearchEnabled()
    {
        var amazon = new ThrowingAmazonResolver(false);
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            amazonFallbackTrackResolver: amazon);
        var request = new EngineFallbackSearchRequest(
            "deezer", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "USAAA1234567",
            "Track", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, "US",
            "en-US", null, string.Empty, true);

        var deezer = await search.ResolveAsync(request with { DeezerId = "12345" }, CancellationToken.None);
        Assert.Equal("https://www.deezer.com/track/12345", deezer.ResolvedUrl);

        var qobuz = await search.ResolveAsync(request with { Engine = "qobuz", QobuzId = "74444082" }, CancellationToken.None);
        Assert.Equal("https://play.qobuz.com/track/74444082", qobuz.ResolvedUrl);

        var amazonDirect = await search.ResolveAsync(
            request with { Engine = "amazon", AmazonId = "B0DIRECTID" }, CancellationToken.None);
        Assert.Equal("https://music.amazon.com/tracks/B0DIRECTID", amazonDirect.ResolvedUrl);
        Assert.Equal(0, amazon.CallCount);

        var apple = await search.ResolveAsync(
            request with { Engine = "apple", AppleId = "1853028391" }, CancellationToken.None);
        Assert.Contains("music.apple.com", apple.ResolvedUrl, StringComparison.Ordinal);
        Assert.Contains("1853028391", apple.ResolvedUrl, StringComparison.Ordinal);
    }


    /// <summary>
    /// A saved matrix ID outranks a differing same-engine source URL: the walk builds
    /// its URL from the saved ID instead of taking the same-engine shortcut.
    /// </summary>
    [Fact]
    public async Task SavedMatrixIdWinsOverSameEngineSourceUrl()
    {
        var amazon = new ThrowingAmazonResolver(false);
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            amazonFallbackTrackResolver: amazon);
        var request = new EngineFallbackSearchRequest(
            "deezer", "https://www.deezer.com/track/99999", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "USAAA1234567",
            "Track", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, "US",
            "en-US", null, string.Empty, true);

        var deezer = await search.ResolveAsync(request with { DeezerId = "12345" }, CancellationToken.None);
        Assert.Equal("https://www.deezer.com/track/12345", deezer.ResolvedUrl);

        var qobuz = await search.ResolveAsync(request with
        {
            Engine = "qobuz",
            SourceUrl = "https://play.qobuz.com/track/111",
            QobuzId = "74444082"
        }, CancellationToken.None);
        Assert.Equal("https://play.qobuz.com/track/74444082", qobuz.ResolvedUrl);

        var amazonDirect = await search.ResolveAsync(request with
        {
            Engine = "amazon",
            SourceUrl = "https://music.amazon.com/tracks/B0SOURCE1",
            AmazonId = "B0DIRECTID"
        }, CancellationToken.None);
        Assert.Equal("https://music.amazon.com/tracks/B0DIRECTID", amazonDirect.ResolvedUrl);
        Assert.Equal(0, amazon.CallCount);

        var apple = await search.ResolveAsync(request with
        {
            Engine = "apple",
            SourceUrl = "https://music.apple.com/us/song/other/999999999",
            AppleId = "1853028391"
        }, CancellationToken.None);
        Assert.Contains("1853028391", apple.ResolvedUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("999999999", apple.ResolvedUrl, StringComparison.Ordinal);
    }

    /// <summary>
    /// Quality facts saved with the matrix Tidal identity answer an impossible stereo
    /// quality step immediately, without a Tidal service or any catalog dispatch.
    /// A compatible quality dispatches the saved identity directly.
    /// </summary>
    [Fact]
    public async Task SavedTidalQualityFacts_AnswerImpossibleStereoQualityWithoutService()
    {
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(), _settings,
            NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var request = new EngineFallbackSearchRequest(
            "tidal", "", string.Empty, string.Empty, string.Empty, "157768540", string.Empty, "USGZ20930467",
            "Song", "Artist", "Album", 178000, string.Empty, "HI_RES", "stereo", string.Empty, string.Empty,
            null, string.Empty, true,
            TidalAudioQuality: "LOSSLESS",
            TidalMediaTags: ["LOSSLESS"],
            TidalAudioModes: ["STEREO"]);

        var impossible = await search.ResolveAsync(request, CancellationToken.None);
        Assert.Null(impossible.ResolvedUrl);
        Assert.Equal(EngineLookupStatus.CompletedQualityUnavailable, impossible.Status);

        var satisfiable = await search.ResolveAsync(request with { Quality = "LOSSLESS" }, CancellationToken.None);
        Assert.Equal("https://listen.tidal.com/track/157768540", satisfiable.ResolvedUrl);
    }

    /// <summary>
    /// Plan filtering never renumbers persisted step IDs: an atmos/stereo normalization that
    /// removes rows keeps every survivor's stored ID, so attempt history stays attached to
    /// the steps that recorded it.
    /// </summary>
    [Fact]
    public void PlanNormalization_PreservesStoredStepIdsThroughFiltering()
    {
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "tidal", "DOLBY_ATMOS", [], "isrc"),
            new("step-2", "deezer", "9", [], "direct_url")
        };

        var atmosOnly = DownloadExecutionPlan.NormalizeForRequest(plan, "atmos", null);
        var atmosStep = Assert.Single(atmosOnly);
        Assert.Equal("step-1", atmosStep.StepId);

        var stereoOnly = DownloadExecutionPlan.NormalizeForRequest(plan, "stereo", "27");
        Assert.Equal(2, stereoOnly.Count);
        Assert.Equal("step-0", stereoOnly[0].StepId);
        Assert.Equal("step-2", stereoOnly[1].StepId);
    }

    /// <summary>
    /// The walk attributes its attempts through the plan's stored step IDs: a plan whose
    /// rows carry non-positional IDs keeps its failures on those rows, not on rebuilt
    /// positional IDs that no history row ever used.
    /// </summary>
    [Fact]
    public async Task FallbackWalk_AttemptsUseThePlansStoredStepIds()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new ThrowingHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-5", "apple", "ALAC", [], "isrc"),
            new("step-9", "deezer", "9", [], "direct_url")
        ];
        payload.AutoIndex = 0;
        payload.Isrc = "USAAA1234567";
        await EnqueueAsync(payload);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal("deezer", payload.Engine);
        var appleFailure = Assert.Single(payload.FallbackHistory, attempt =>
            !string.Equals(attempt.StepId, "step-0", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("step-5", appleFailure.StepId);
        Assert.DoesNotContain(payload.FallbackHistory, attempt => attempt.StepId == "step-1");
    }


    /// <summary>
    /// Explicit fallback-contract audit: the real coordinator advance and a real SQLite reload
    /// preserve every accepted catalogue identity and both YouTube identities, and never turn
    /// YouTube into a downloadable engine step.
    /// </summary>
    [Fact]
    public async Task YouTubeIdentitySurvivesFallbackAdvanceAndRestartReconstruction()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.Engine = "qobuz";
        payload.SourceService = "ytmusic";
        payload.SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
        payload.ResolvedSourceUrl = "https://www.deezer.com/track/456";
        payload.YouTubeMusicId = "UJGZB2jS-6g";
        payload.OriginalYouTubeMusicId = "dQw4w9WgXcQ";
        payload.YouTubeMusicUrl = "https://music.youtube.com/watch?v=UJGZB2jS-6g";
        payload.OriginalYouTubeMusicUrl = payload.SourceUrl;
        payload.SpotifyId = "spotify-1";
        payload.AppleId = "apple-1";
        payload.QobuzId = "123";
        payload.TidalId = "456";
        payload.AmazonId = "B0DIRECTID";
        payload.FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "deezer", "9", [], "direct_url")
        ];
        payload.AutoIndex = 0;
        await EnqueueAsync(payload);

        Assert.True(await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None));
        var stored = await _repository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(stored);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(stored!.PayloadJson!)!;

        Assert.Equal("UJGZB2jS-6g", reloaded.YouTubeMusicId);
        Assert.Equal("https://music.youtube.com/watch?v=UJGZB2jS-6g", reloaded.YouTubeMusicUrl);
        Assert.Equal("dQw4w9WgXcQ", reloaded.OriginalYouTubeMusicId);
        Assert.True(string.IsNullOrWhiteSpace(reloaded.ResolvedSourceUrl) || string.Equals(reloaded.SourceUrl, reloaded.ResolvedSourceUrl, StringComparison.Ordinal));
        Assert.Equal("spotify-1", reloaded.SpotifyId);
        Assert.Equal("456", reloaded.DeezerId);
        Assert.Equal("apple-1", reloaded.AppleId);
        Assert.Equal("123", reloaded.QobuzId);
        Assert.Equal("456", reloaded.TidalId);
        Assert.Equal("B0DIRECTID", reloaded.AmazonId);
        Assert.False(string.Equals("ytmusic", reloaded.Engine, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.Equals("ytmusic", reloaded.SourceService, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A resolved YouTube identity survives fallback advance and restart: the coordinator's
    /// reconstruction reads the payload object it was given, the queue row persists it, and
    /// a fresh reload keeps it alongside the original source URL. It never becomes an audio
    /// engine step and never replaces the exact source video.
    /// </summary>
    [Fact]
    public async Task YouTubeIdentity_SurvivesCoordinatorAdvanceAndRestart()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new NotFoundHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.SourceService = "ytmusic";
        payload.SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
        payload.YouTubeMusicId = "dQw4w9WgXcQ";
        payload.YouTubeMusicUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
        await EnqueueAsync(payload);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "qobuz", payload, CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal("deezer", payload.Engine);
        // The advancing step legitimately repoints SourceUrl at the delivering engine; the
        // resolved YouTube identity is exactly what the dedicated fields preserve.
        Assert.Equal("dQw4w9WgXcQ", payload.YouTubeMusicId);
        Assert.Equal("https://music.youtube.com/watch?v=dQw4w9WgXcQ", payload.YouTubeMusicUrl);
        Assert.NotEqual("https://music.youtube.com/watch?v=dQw4w9WgXcQ", payload.SourceUrl);

        // A restart reloads the persisted row: the identity is still there.
        var stored = await _repository.GetByUuidAsync(payload.Id, CancellationToken.None);
        Assert.NotNull(stored);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(stored!.PayloadJson!)!;
        Assert.Equal("dQw4w9WgXcQ", reloaded.YouTubeMusicId);
        Assert.Equal("https://music.youtube.com/watch?v=dQw4w9WgXcQ", reloaded.YouTubeMusicUrl);
    }

    // ---- Legacy compatibility admission (upgrade from the removed retry-waiting lifecycle) ----

    private async Task<DownloadQueueItem> SeedDueRetryAsync(
        string uuid, int count, string? retryEngine = "qobuz", DateTimeOffset? due = null, string? payloadJson = null)
    {
        var seedPayload = BuildPayload();
        seedPayload.Id = uuid;
        seedPayload.Artist = "Artist " + uuid;
        seedPayload.Title = "Track " + uuid;
        seedPayload.Isrc = "US" + Guid.NewGuid().ToString("N")[..10];
        seedPayload.DeezerId = Guid.NewGuid().ToString("N");
        var payload = payloadJson ?? JsonSerializer.Serialize(seedPayload);
        await _repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: uuid, Engine: "qobuz", ArtistName: seedPayload.Artist, TrackTitle: seedPayload.Title,
            Isrc: seedPayload.Isrc, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null, ContentType: "stereo",
            Status: "retry_waiting", PayloadJson: payload, Progress: 0, Downloaded: 0, Failed: 1,
            Error: "temporary failure", CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));
        await using var db = new SqliteConnection($"Data Source={Path.Join(_root, "queue.db")}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText =
            "UPDATE download_task SET retry_attempt_count = $count, retry_next_at = $due, retry_engine = $engine WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$due", (object?)due?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$engine", (object?)retryEngine ?? DBNull.Value);
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
        return (await _repository.GetByUuidAsync(uuid, CancellationToken.None))!;
    }

    private DownloadRetryScheduler CreateScheduler(IDeezSpoTagListener? listener = null)
        => new(_repository, _settings, new NullActivityLogWriter(),
            listener ?? new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance,
            new DownloadCancellationRegistry());

    [Fact]
    public async Task ConcurrentDuplicateRequeues_AdmitAtMostOnce()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var seed = await SeedDueRetryAsync("race", 0, due: null);
        await _repository.UpdateStatusAsync("race", "failed", "temporary failure", cancellationToken: CancellationToken.None);
        var notifications = new List<string>();
        Action<string, object?> onEvent = (name, _) => { lock (notifications) notifications.Add(name); };
        var first = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(onEvent), NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var second = new DownloadRetryScheduler(_repository, _settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(onEvent), NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());

        // The guarded requeue UPDATE admits at most one racing caller: one success, one
        // refusal (which settles nothing further — the row is already queued).
        var results = await Task.WhenAll(
            first.ScheduleRetryAsync("race", "qobuz", "provider failed"),
            second.ScheduleRetryAsync("race", "qobuz", "provider failed"));

        Assert.Equal(1, results.Count(accepted => accepted));
        var row = (await _repository.GetByUuidAsync("race"))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(1, row.RetryAttemptCount);
        Assert.Equal(1, notifications.Count(name => name == "updateQueue"));
    }

    [Fact]
    public async Task Requeue_PreservesAcquiredAudioAndSavedPlan()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        var retainedPath = Path.Join(_root, "retained.flac");
        await File.WriteAllBytesAsync(retainedPath, [1, 2, 3, 4]);
        var payload = BuildPayload();
        payload.AudioAcquired = true;
        payload.AcquiredAudioPath = retainedPath;
        payload.AcquiredEngine = "qobuz";
        payload.FinalizationStage = "pending";
        payload.FallbackHistory = [new("step-0", "failed", "provider_timeout", "conversion failed")];
        var payloadBefore = JsonSerializer.Serialize(payload);
        await SeedDueRetryAsync("retained-retry", 1, due: DateTimeOffset.UtcNow.AddMinutes(-1), payloadJson: payloadBefore);
        await _repository.UpdateStatusAsync("retained-retry", "failed", "conversion failed", cancellationToken: CancellationToken.None);
        var retry = CreateScheduler();

        // A finalization failure keeps the acquired audio's engine and quality: the requeue
        // must not refresh the plan or touch the payload for a row that already holds audio.
        Assert.True(await retry.ScheduleRetryAsync("retained-retry", "qobuz", "conversion failed"));

        var row = (await _repository.GetByUuidAsync("retained-retry"))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(payloadBefore, row.PayloadJson);
        Assert.Equal("qobuz", row.Engine);
        Assert.Equal("provider_timeout", JsonSerializer.Deserialize<QobuzQueueItem>(row.PayloadJson!)!.FallbackHistory[0].ErrorClass);
    }

    [Fact]
    public async Task LegacyRetryWaitingRow_MigratesWithCounterAndEligibilityPreserved()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        await SeedDueRetryAsync("legacy-migrate", 2, due: DateTimeOffset.UtcNow.AddHours(1));
        var retry = CreateScheduler();

        Assert.True(await retry.RunRetrySweepAsync());
        var row = (await _repository.GetByUuidAsync("legacy-migrate"))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(2, row.RetryAttemptCount);
        Assert.NotNull(row.RetryNextAtUtc);
        // The migrated row is not dequeueable before its preserved eligibility instant.
        Assert.Null(await _repository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
    }

    [Fact]
    public async Task LegacyAboveCapRow_MigratesThenFailsFinalOnItsNextFailure()
    {
        var settings = _settings.LoadSettings(); settings.MaxRetries = 3; _settings.SaveSettings(settings);
        await SeedDueRetryAsync("legacy-above", 1768, due: DateTimeOffset.UtcNow.AddMinutes(-1));
        var retry = CreateScheduler();

        // The upgrade preserves the counter; the row is not dequeued before it is due, and
        // its next real failure — beyond the cap — is final.
        Assert.True(await retry.RunRetrySweepAsync());
        var row = (await _repository.GetByUuidAsync("legacy-above"))!;
        Assert.Equal("queued", row.Status);
        Assert.Equal(1768, row.RetryAttemptCount);

        Assert.True(await _repository.UpdateStatusAsync("legacy-above", "failed", "executed and failed", cancellationToken: CancellationToken.None));
        Assert.False(await retry.ScheduleRetryAsync("legacy-above", "qobuz", "provider failed"));
        var finalRow = (await _repository.GetByUuidAsync("legacy-above"))!;
        Assert.Equal("failed", finalRow.Status);
        // No gated wait remains and nothing releases the row automatically again.
        Assert.False(await _repository.HasScheduledRetriesAsync());
        Assert.Null(await _repository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
    }

    private static QobuzQueueItem BuildPayload() => new()
    {
        Id = Guid.NewGuid().ToString("N"), Engine = "qobuz", SourceService = "qobuz",
        SourceUrl = "https://play.qobuz.com/track/123", Title = "Track", Artist = "Artist",
        Album = "Album", Isrc = "USAAA1234567", DeezerId = "456", Quality = "27",
        ContentType = "stereo", AutoIndex = 0,
        FallbackPlan =
        [
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "amazon", "ULTRA_HD_FLAC", [], "mapped_url"),
            new("step-2", "deezer", "9", [], "direct_url")
        ]
    };

    private Task<long?> EnqueueAsync(QobuzQueueItem payload) => _repository.EnqueueAsync(new DownloadQueueItem(
        Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
        TrackTitle: payload.Title, Isrc: payload.Isrc, DeezerTrackId: payload.DeezerId,
        DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
        SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
        AppleAlbumId: null, AppleArtistId: null, DurationMs: null,
        DestinationFolderId: null, QualityRank: null, QueueOrder: null,
        Status: "running", PayloadJson: JsonSerializer.Serialize(payload), Progress: 0,
        Downloaded: 0, Failed: 0, Error: null, CreatedAt: DateTimeOffset.UtcNow,
        UpdatedAt: DateTimeOffset.UtcNow));

    public void Dispose()
    {
        _configScope.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class ThrowingAmazonResolver(bool httpFailure) : IAmazonFallbackTrackResolver
    {
        public int CallCount { get; private set; }
        public Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc, CancellationToken cancellationToken)
        {
            CallCount++;
            return httpFailure
                ? Task.FromException<AmazonFallbackTrackResolution?>(new HttpRequestException("Amazon unavailable"))
                : Task.FromException<AmazonFallbackTrackResolution?>(new InvalidOperationException("Amazon Music metadata session could not be initialized."));
        }

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc, string? amazonId, CancellationToken cancellationToken)
            => ResolveAmazonFallbackTrackAsync(title, artist, album, durationMs, isrc, cancellationToken);
    }

    private sealed class CancelingAmazonResolver(CancellationTokenSource cancellation) : IAmazonFallbackTrackResolver
    {
        public Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromCanceled<AmazonFallbackTrackResolution?>(cancellationToken);
        }

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc, string? amazonId, CancellationToken cancellationToken)
            => ResolveAmazonFallbackTrackAsync(title, artist, album, durationMs, isrc, cancellationToken);
    }



    /// <summary>
    /// A cleanly completed Apple lookup that finds nothing is a conclusive scoped answer
    /// for its saved step - not a generic unresolved identity: with the saved search
    /// preference on, ISRC and metadata searches both answer empty and the step concludes.
    /// </summary>
    [Fact]
    public async Task AppleCatalogCleanEmptySearch_IsACompletedLookupNotUnresolved()
    {
        var catalog = new AppleMusicCatalogService(new EmptyCatalogHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance);
        var request = new EngineFallbackSearchRequest(
            "apple", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "USAAA1234567",
            "Track", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, "US",
            "en-US", null, string.Empty, true);
        var result = await search.ResolveAsync(request, CancellationToken.None);

        Assert.Equal(EngineLookupStatus.CompletedEmpty, result.Status);
        Assert.Null(result.ResolvedUrl);

        // With the saved search preference off, the metadata search never ran: no absence
        // may be concluded from the ISRC identity lookup alone.
        var searchDisabled = await search.ResolveAsync(request with { FallbackSearchEnabled = false }, CancellationToken.None);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty, searchDisabled.Status);

        // The completed answer is a conclusive scoped step answer: alone it does not make
        // the item unavailable, but with every other enabled step conclusive it does.
        var payload = BuildPayload();
        payload.FallbackPlan = [new("step-0", "apple", "ALAC", [], "isrc")];
        payload.FallbackHistory = [new FallbackAttempt("step-0", "skipped",
            FallbackFailureClassifier.Unavailable, "Enabled lookup completed without the recording.", 0)];
        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, 0));
    }


    /// <summary>
    /// RED (Task 1): a capability probe that explicitly establishes the Atmos variant is
    /// absent is a quality-specific conclusive answer for its saved step - recorded with
    /// the quality classifier class, never as generic unresolved, and the walk continues
    /// to later saved steps.
    /// </summary>
    [Fact]
    public async Task AtmosCapabilityExplicitNegative_IsAQualityAnswerNotUnresolved()
    {
        var settings = _settings.LoadSettings();
        settings.FallbackSearch = true;
        _settings.SaveSettings(settings);
        var catalog = new AppleMusicCatalogService(new TokenAndSongHttpClientFactory(),
            _settings, NullLogger<AppleMusicCatalogService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var search = new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance,
            appleAtmosCapabilityResolver: new ExplicitNegativeAtmosResolver(),
            amazonFallbackTrackResolver: new ResolvingAmazonResolver());
        var coordinator = new EngineFallbackCoordinator(
            _repository, _settings,
            new DeezerIsrcResolver(null!, NullLogger<DeezerIsrcResolver>.Instance),
            search, new NullActivityLogWriter());
        var payload = BuildPayload();
        payload.FallbackPlan =
        [
            new("step-0", "tidal", "DOLBY_ATMOS", [], "isrc"),
            new("step-1", "apple", "ATMOS", [], "isrc"),
            new("step-2", "amazon", "DOLBY_ATMOS", [], "mapped_url")
        ];
        payload.AutoIndex = 0;
        payload.Isrc = "USAAA1234567";
        payload.ContentType = "atmos";
        payload.AppleId = "1853028391";
        payload.AmazonId = "B0HHFY6VL1";
        await EnqueueAsync(payload);

        var advanced = await coordinator.TryAdvanceAsync(payload.Id, "tidal", payload, CancellationToken.None);

        // The Atmos quality answer does not stop the walk: the later saved step ran.
        Assert.True(advanced);
        Assert.Equal("amazon", payload.Engine);
        var atmosStep = Assert.Single(payload.FallbackHistory, attempt =>
            string.Equals(attempt.StepId, "step-1", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(FallbackFailureClassifier.QualityBelowRequested, atmosStep.ErrorClass);
        // The Atmos quality answer alone does not conclude the item.
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, payload.RetryGeneration));
    }


    /// <summary>
    /// A missing SoundCloud or Tidal lookup dependency is a failed, unanswered route - never
    /// a generic unresolved identity and never absence - while the saved walk continues.
    /// </summary>
    [Fact]
    public async Task MissingSoundCloudAndTidalResolvers_AreFailedRoutesNotUnresolved()
    {
        var search = new EngineFallbackSearchService(null!, NullLogger<EngineFallbackSearchService>.Instance);
        var soundCloudRequest = new EngineFallbackSearchRequest(
            "soundcloud", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "Track", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, string.Empty,
            string.Empty, null, string.Empty, true);
        var soundCloud = await search.ResolveAsync(soundCloudRequest, CancellationToken.None);

        Assert.Equal(EngineLookupStatus.Failed, soundCloud.Status);
        Assert.Equal(FallbackFailureClassifier.ProviderManifestUnavailable, soundCloud.FailureClass);

        var tidalRequest = new EngineFallbackSearchRequest(
            "tidal", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "Track", "Artist", "Album", 200000, string.Empty, "LOSSLESS", "stereo", string.Empty, string.Empty,
            null, string.Empty, true);
        var tidal = await search.ResolveAsync(tidalRequest, CancellationToken.None);

        Assert.Equal(EngineLookupStatus.Failed, tidal.Status);
        Assert.Equal(FallbackFailureClassifier.ProviderManifestUnavailable, tidal.FailureClass);

        // The failed route is an unanswered step: it contributes nothing to an unavailable
        // verdict.
        var payload = BuildPayload();
        payload.FallbackPlan = [new("step-0", "soundcloud", "standard", [], "isrc")];
        payload.FallbackHistory = [new FallbackAttempt("step-0", "skipped",
            soundCloud.FailureClass!, soundCloud.FailureDetail!, 0)];
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, 0));
    }

    /// <summary>
    /// A valid saved SoundCloud permalink is an identity the step reuses directly, even when
    /// the metadata-search service is not registered: the permalink check precedes the
    /// resolver guard.
    /// </summary>
    [Fact]
    public async Task DirectSoundCloudPermalink_ResolvesWithoutTheSearchService()
    {
        var search = new EngineFallbackSearchService(null!, NullLogger<EngineFallbackSearchService>.Instance);
        var request = new EngineFallbackSearchRequest(
            "soundcloud", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "Track", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, string.Empty,
            string.Empty, null, string.Empty, false,
            SoundCloudUrl: "https://soundcloud.com/artist/track");

        var result = await search.ResolveAsync(request, CancellationToken.None);

        Assert.Equal(EngineLookupStatus.Resolved, result.Status);
        Assert.Equal("https://soundcloud.com/artist/track", result.ResolvedUrl);
    }


    private sealed class ExplicitNegativeAtmosResolver(bool? answer = false) : IAppleAtmosCapabilityResolver
    {
        public Task<bool?> IsAtmosAvailableAsync(string appleUrl, CancellationToken cancellationToken)
            => Task.FromResult(answer);
    }

    /// <summary>Serves the Apple token bootstrap and a one-song ISRC response.</summary>
    /// <summary>
    /// Serves the Apple metadata search the rescue uses: two songs for the same
    /// recording, the requested edition first, so an excluded identity must leave the
    /// other-edition song as the selected candidate.
    /// </summary>
    private sealed class TwoSongSearchHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new TwoSongSearchHandler());
        private sealed class TwoSongSearchHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var isCatalogRequest = request.RequestUri!.AbsolutePath.Contains("/v1/", StringComparison.Ordinal)
                    || request.RequestUri.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal);
                var body = isCatalogRequest
                    ? "{\"results\":{\"songs\":{\"data\":[{\"id\":\"111222333\",\"attributes\":{\"name\":\"Track\",\"artistName\":\"Artist\",\"albumName\":\"Original Album\",\"isrc\":\"\",\"durationInMillis\":200000}},{\"id\":\"444555666\",\"attributes\":{\"name\":\"Track\",\"artistName\":\"Artist\",\"albumName\":\"The Album\",\"isrc\":\"\",\"durationInMillis\":200000}}]}}}"
                    : "<html><script>var token = \"eyJhbGciOiJIUzI1NiJ9.e30.fake-signature-a\";</script></html>";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body)
                });
            }
        }
    }

    private sealed class TokenAndSongHttpClientFactory : IHttpClientFactory
    {        public HttpClient CreateClient(string name) => new(new TokenAndSongHandler());
        private sealed class TokenAndSongHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var isCatalogLookup = request.RequestUri!.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal)
                    || request.RequestUri.AbsolutePath.Contains("/v1/", StringComparison.Ordinal);
                var body = isCatalogLookup
                    ? "{\"data\":[{\"id\":\"1234567890\"}]}"
                    : "<html><script>var token = \"eyJhbGciOiJIUzI1NiJ9.e30.fake-signature-a\";</script></html>";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body)
                });
            }
        }
    }

    private sealed class ResolvingAmazonResolver : IAmazonFallbackTrackResolver
    {
        public Task<AmazonFallbackTrackResolution?> ResolveAmazonCanonicalTrackAsync(
            string amazonId, string title, string artist, string? album, int? durationMs,
            string? isrc, CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(null);

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs,
            string? isrc, CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(new AmazonFallbackTrackResolution("B0ATMOSID1", "https://music.amazon.com/tracks/B0ATMOSID1"));

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs,
            string? isrc, string? amazonId, CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(new AmazonFallbackTrackResolution("B0ATMOSID1", "https://music.amazon.com/tracks/B0ATMOSID1"));
    }

    private sealed class ThrowingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ThrowingHandler());
        private sealed class ThrowingHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("catalog is unavailable")
                });
        }
    }

    /// <summary>
    /// Serves the Apple token bootstrap (a page carrying a JWT) and then valid, completed,
    /// empty catalogue responses for both lookup shapes.
    /// </summary>
    private sealed class EmptyCatalogHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new EmptyCatalogHandler());
        private sealed class EmptyCatalogHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var isCatalogLookup = request.RequestUri!.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal)
                    || request.RequestUri.AbsolutePath.Contains("/v1/", StringComparison.Ordinal);
                var body = isCatalogLookup
                    ? "{\"data\":[]}"
                    : "<html><script>var token = \"eyJhbGciOiJIUzI1NiJ9.e30.fake-signature-a\";</script></html>";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body)
                });
            }
        }
    }

    private sealed class NotFoundHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new NotFoundHandler());
        private sealed class NotFoundHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
