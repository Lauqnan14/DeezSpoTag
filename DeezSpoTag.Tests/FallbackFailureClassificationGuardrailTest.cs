using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Utils;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class FallbackFailureClassificationGuardrailTest
{
    private static readonly string RepoRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));


    /// <summary>
    /// A catalogue-lookup aggregate is an anonymous public-catalog request for every provider
    /// that builds one. Raw HTTP rejections of that request - 401/403, with no richer provider
    /// contract behind them - are operational catalogue failures for Qobuz and Amazon alike:
    /// they must never be recorded as the user's authentication verdict. Richer authentication
    /// evidence still classifies through the normal branches.
    /// </summary>
    [Theory]
    [InlineData("Amazon catalog lookup failed during credit enrichment.", HttpStatusCode.Unauthorized)]
    [InlineData("Amazon catalog lookup failed during credit enrichment.", HttpStatusCode.Forbidden)]
    [InlineData("Amazon catalog lookup failed during credit enrichment.", HttpStatusCode.InternalServerError)]
    [InlineData("Qobuz catalog lookup failed for every search source.", HttpStatusCode.Forbidden)]
    [InlineData("Qobuz catalog lookup failed for every search source.", HttpStatusCode.Unauthorized)]
    public void CatalogLookupAggregates_KeepCatalogueAttributionForRawHttpRejections(
        string aggregateMessage,
        HttpStatusCode status)
    {
        var failure = new AggregateException(aggregateMessage,
            new HttpRequestException("rejected", inner: null, statusCode: status));

        Assert.Equal(FallbackFailureClassifier.CatalogLookupFailed, FallbackFailureClassifier.Classify(failure));
    }


    /// <summary>
    /// A conclusive Deezer answer classifies exactly what it proved and nothing more: a
    /// quality restriction on this account is below-requested-quality evidence, a region or
    /// licence block is absence for this account. Either way it belongs to the saved step
    /// that answered - the classification never treats one route's answer as the item's.
    /// </summary>
    [Theory]
    [InlineData(null, "blocked in the current deezer region", FallbackFailureClassifier.Unavailable)]
    [InlineData("mapped_but_geo_blocked", "blocked in the current deezer region", FallbackFailureClassifier.Unavailable)]
    [InlineData("mapped_but_license_blocked", "licence restricted", FallbackFailureClassifier.Unavailable)]
    [InlineData("mapped_but_quality_unavailable", "requested quality is unavailable on deezer", FallbackFailureClassifier.QualityBelowRequested)]
    [InlineData("mapped_but_quality_unavailable_360", "360/atmos quality is unavailable", FallbackFailureClassifier.QualityBelowRequested)]
    [InlineData(null, "cannot stream the requested quality on your deezer plan", FallbackFailureClassifier.QualityBelowRequested)]
    [InlineData(null, "360/atmos quality is unavailable for this release", FallbackFailureClassifier.QualityBelowRequested)]
    public void ConclusiveDeezerAnswers_ClassifyWhatTheyActuallyProved(string? errorId, string message, string expected)
    {
        Assert.Equal(expected, FallbackFailureClassifier.ClassifyConclusiveDeezerAnswer(errorId, message));
    }

    /// <summary>
    /// The whole-item Deezer shortcut is gone: a conclusive answer records against the
    /// saved step that produced it through the shared recorder, and the item's terminal
    /// status comes from the shared per-step evidence reducer.
    /// </summary>
    [Fact]
    public void DeezerEngineProcessor_NoWholeItemUnavailableShortcut()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot,
            "DeezSpoTag.Services/Download/Deezer/DeezerEngineProcessor.cs"));

        Assert.DoesNotContain("FailConclusiveUnavailabilityAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateStatusAsync(queueUuid, \"unavailable\"", source, StringComparison.Ordinal);
        Assert.Contains("EngineAudioPostDownloadHelper.RecordConclusiveStepAnswer", source, StringComparison.Ordinal);
        Assert.Contains("EngineAudioPostDownloadHelper.ResolveTerminalDownloadStatus", source, StringComparison.Ordinal);
    }


    /// <summary>
    /// The shared attempt recorder attributes through the plan's stored step IDs: a payload
    /// whose current row carries a non-positional ID keeps its attempt on that row instead
    /// of a rebuilt positional ID no history row ever used.
    /// </summary>
    [Fact]
    public void AttemptRecorder_UsesThePlansStoredStepIdForTheCurrentRow()
    {
        var payloadType = typeof(DeezSpoTag.Services.Download.Qobuz.QobuzQueueItem);
        var payload = Activator.CreateInstance(payloadType) as EngineQueueItemBase
            ?? throw new InvalidOperationException("Qobuz queue payload could not be created.");
        payload.FallbackPlan = [new FallbackPlanStep("step-4", "qobuz", "27", [], "isrc")];
        payload.AutoIndex = 0;

        var recorder = typeof(FallbackFailureClassifier).Assembly.GetType(
            "DeezSpoTag.Services.Download.Fallback.FallbackAttemptRecorder")
            ?? throw new InvalidOperationException("Fallback attempt recorder was not found.");
        var record = recorder.GetMethod("RecordCurrent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)
            ?? throw new InvalidOperationException("Fallback attempt recorder method was not found.");
        var contextType = recorder.GetNestedType(
            "FallbackAttemptContext", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Fallback attempt context was not found.");
        var context = Activator.CreateInstance(
            contextType,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [payload, "failed", "provider_timeout", "timed out"],
            culture: null)
            ?? throw new InvalidOperationException("Fallback attempt context could not be created.");
        // The typed context carries additive evidence, stage and cause fields. They must
        // round-trip into the persisted attempt so attribution survives a SQLite reopen.
        (contextType.GetProperty("FailureStage")
            ?? throw new InvalidOperationException("Failure stage context field was not found."))
            .SetValue(context, FallbackFailureClassifier.LookupStage);
        (contextType.GetProperty("ValidatedIdentity")
            ?? throw new InvalidOperationException("Validated identity context field was not found."))
            .SetValue(context, "qobuz-identity");
        (contextType.GetProperty("HttpStatusCode")
            ?? throw new InvalidOperationException("HTTP status context field was not found."))
            .SetValue(context, 404);
        (contextType.GetProperty("ProviderContract")
            ?? throw new InvalidOperationException("Provider contract context field was not found."))
            .SetValue(context, "contract");
        var retryAfterUtc = DateTimeOffset.Parse("2026-12-03T04:05:00Z");
        (contextType.GetProperty("RetryAfterUtc")
            ?? throw new InvalidOperationException("Retry-after context field was not found."))
            .SetValue(context, retryAfterUtc);
        (contextType.GetProperty("DeferredBeforeRequest")
            ?? throw new InvalidOperationException("Deferred-before-request context field was not found."))
            .SetValue(context, true);
        record.Invoke(null, [context]);

        var attempt = Assert.Single(payload.FallbackHistory);
        Assert.Equal("step-4", attempt.StepId);
        Assert.Equal(FallbackFailureClassifier.LookupStage, attempt.FailureStage);
        Assert.Equal("qobuz-identity", attempt.ValidatedIdentity);
        Assert.Equal(404, attempt.HttpStatusCode);
        Assert.Equal("contract", attempt.ProviderContract);
        Assert.Equal(retryAfterUtc, attempt.RetryAfterUtc);
        Assert.True(attempt.DeferredBeforeRequest);
    }

    /// <summary>
    /// A generation may defer without consuming budget only when every usable step stopped at a
    /// local provider cooldown. A conclusive quality answer on one step does not make that step
    /// usable, and one real failed attempt keeps the bounded retry.
    /// </summary>
    [Fact]
    public void DeferredRetryUntil_RequiresEveryUsableStepToBeLocallyDeferred()
    {
        var now = DateTimeOffset.Parse("2026-12-03T04:00:00Z");
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "tidal", "HI_RES", [], "mapped_url"),
            new("step-1", "tidal", "LOSSLESS", [], "mapped_url"),
            new("step-2", "amazon", "HD_FLAC", [], "mapped_url")
        };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "failed", FallbackFailureClassifier.QualityBelowRequested, "tidal HI_RES: below requested"),
            new("step-1", "failed", FallbackFailureClassifier.ProviderTransient, "tidal LOSSLESS: cooling",
                RetryAfterUtc: now.AddMinutes(2), DeferredBeforeRequest: true),
            new("step-2", "skipped", FallbackFailureClassifier.ProviderTransient, "amazon HD_FLAC: cooling",
                RetryAfterUtc: now.AddMinutes(5), DeferredBeforeRequest: true)
        };

        Assert.True(FallbackFailureClassifier.TryGetDeferredRetryUntil(
            plan, history, null, null, now, out var deferredUntilUtc));
        Assert.Equal(now.AddMinutes(5), deferredUntilUtc);

        var mixedHistory = history.ToList();
        mixedHistory[2] = mixedHistory[2] with { DeferredBeforeRequest = false };
        Assert.False(FallbackFailureClassifier.TryGetDeferredRetryUntil(
            plan, mixedHistory, null, null, now, out _));
    }

    /// <summary>
    /// Retry instants aggregate to the latest provider deadline, while a deferral verdict requires
    /// every leaf failure to have been raised before dispatch.
    /// </summary>
    [Fact]
    public void RetryAfterAggregate_UsesLatestInstantAndDeferredRequiresAllLeaves()
    {
        var now = DateTimeOffset.Parse("2026-12-03T04:00:00Z");
        var soon = now.AddMinutes(1);
        var later = now.AddMinutes(5);
        var deferredSoon = new InvalidOperationException("provider cooling down");
        FallbackFailureClassifier.AttachProviderDeferral(deferredSoon, soon);
        var realFailure = new TimeoutException("provider timed out");
        FallbackFailureClassifier.AttachProviderRetryAfterUtc(realFailure, later);

        var mixed = new AggregateException("mixed", deferredSoon, realFailure);
        Assert.Equal(later, FallbackFailureClassifier.GetRetryAfterUtc(mixed));
        Assert.Null(FallbackFailureClassifier.GetDeferredUntilUtc(mixed));

        var deferredLater = new InvalidOperationException("provider cooling down");
        FallbackFailureClassifier.AttachProviderDeferral(deferredLater, later);
        var allDeferred = new AggregateException("all deferred", deferredSoon, deferredLater);
        Assert.Equal(later, FallbackFailureClassifier.GetDeferredUntilUtc(allDeferred));
    }

    [Fact]
    public void GenericSummaryDoesNotHideTemporaryFailureInSavedProviderOutcomes()
    {
        var failure = new AggregateException("Selected downloads failed",
            new InvalidOperationException("No resolvable URL"),
            new HttpRequestException("Provider HTTP 503", null, HttpStatusCode.ServiceUnavailable));
        Assert.True(FallbackFailureClassifier.IsTemporaryProviderFailure(failure));
    }

    [Theory]
    [InlineData(404, "TRACK_UNAVAILABLE", false, "none", "unavailable")]
    [InlineData(404, "TRACK_NOT_FOUND", false, "none", "unavailable")]
    [InlineData(404, "TRACK_NOT_AVAILABLE", false, "none", "unavailable")]
    [InlineData(409, "QUALITY_UNAVAILABLE", false, "none", "quality_below_requested")]
    [InlineData(404, "TRACK_UNAVAILABLE", true, "none", "provider_transient")]
    [InlineData(404, "TRACK_UNAVAILABLE", false, "poll_existing", "provider_transient")]
    [InlineData(503, "TRACK_UNAVAILABLE", false, "none", "provider_transient")]
    [InlineData(404, "UPSTREAM_FAILURE", false, "none", "provider_transient")]
    public void OnlyExplicitNonRetryableProviderAbsenceIsConclusive(int status, string code, bool retryable, string mode, string expected)
    {
        var body = System.Text.Json.JsonSerializer.Serialize(new { code, retryable, retry_mode = mode });
        var failure = new HttpRequestException($"HTTP {status}: {body}", null, (HttpStatusCode)status);
        Assert.Equal(expected, FallbackFailureClassifier.Classify(failure));
        var retained = new HttpRequestException($"HTTP {status}", null, (HttpStatusCode)status);
        FallbackFailureClassifier.AttachProviderErrorContract(retained, body);
        Assert.Equal(expected, FallbackFailureClassifier.Classify(retained));
    }

    [Theory]
    [InlineData("identity_unresolved")]
    [InlineData("unresolved")]
    [InlineData("catalog_lookup_failed")]
    [InlineData("authentication_required")]
    [InlineData("provider_timeout")]
    [InlineData("provider_rate_limited")]
    public void LookupOrOperationalFailureDoesNotConfirmSelectionAbsence(string errorClass)
        // catalog_quality_below_requested is a confirmed quality absence now
        // (QualityOnlyAbsence_CatalogQualityBelowRequested_IsConclusive), so it is no
        // longer pinned as inconclusive here.
        => Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [new("step-0", "tidal", "LOSSLESS", [], "isrc")], [new("step-0", "failed", errorClass, "No delivery confirmation")]));

    [Fact]
    public void CorruptedOutcomeIsNotConfirmationOfUnavailability()
        => Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [new("step-0", "tidal", "LOSSLESS", [], "isrc")], [null!]));

    [Fact]
    public void EngineFallback_DoesNotTreatGenericDownloadFailuresAsTerminalFallbackExhaustion()
    {
        var coordinator = ReadSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs");
        var classifier = ReadSource("DeezSpoTag.Services/Download/Fallback/FallbackFailureClassifier.cs");

        Assert.Contains("=> FallbackFailureClassifier.IsTerminal(attempt);", coordinator, StringComparison.Ordinal);
        Assert.Contains("DownloadFailed => false", classifier, StringComparison.Ordinal);
        Assert.Contains("ProviderTimeout => false", classifier, StringComparison.Ordinal);
        Assert.Contains("ProviderRateLimited => false", classifier, StringComparison.Ordinal);
        Assert.Contains("ProviderVerificationRequired => false", classifier, StringComparison.Ordinal);
        Assert.Contains("ProviderManifestUnavailable => false", classifier, StringComparison.Ordinal);
        Assert.Contains("ProviderTransient => false", classifier, StringComparison.Ordinal);
        Assert.DoesNotContain("\"download_failed\" => true", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public void EngineFallback_KeepsQualityAndConfigurationFailuresTerminal()
    {
        var classifier = ReadSource("DeezSpoTag.Services/Download/Fallback/FallbackFailureClassifier.cs");

        Assert.Contains("CatalogQualityBelowRequested => true", classifier, StringComparison.Ordinal);
        Assert.Contains("QualityBelowRequested => true", classifier, StringComparison.Ordinal);
        Assert.Contains("SameEngineBlocked => true", classifier, StringComparison.Ordinal);
        // A lookup/identity non-answer is not a terminal failure; only a conclusive
        // absence or quality answer ends the search as unavailable.
        Assert.Contains("Unresolved => false", classifier, StringComparison.Ordinal);
        Assert.Contains("IdentityUnresolved => false", classifier, StringComparison.Ordinal);
        Assert.Contains("Unsupported => true", classifier, StringComparison.Ordinal);
        Assert.Contains("Unavailable => true", classifier, StringComparison.Ordinal);
        Assert.Contains("NotConfigured => true", classifier, StringComparison.Ordinal);
        Assert.Contains("AuthenticationRequired => true", classifier, StringComparison.Ordinal);
    }

    [Fact]
    public void EngineFailureRecording_UsesSharedFallbackFailureClassifier()
    {
        var shared = ReadSource("DeezSpoTag.Services/Download/Shared/EngineAudioPostDownloadHelper.cs");
        var qobuz = ReadSource("DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs");

        Assert.Contains("FallbackFailureClassifier.Classify(exception)", shared, StringComparison.Ordinal);
        Assert.Contains("FallbackFailureClassifier.Classify(ex)", qobuz, StringComparison.Ordinal);
        Assert.DoesNotContain("\"download_failed\",\n                    exception.Message", shared, StringComparison.Ordinal);
        Assert.DoesNotContain("\"download_failed\",\n                    ex.Message", qobuz, StringComparison.Ordinal);
    }

    [Fact]
    public void EngineFallback_StillUsesOnlyTheExistingFallbackPlan()
    {
        var coordinator = ReadSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs");

        Assert.Contains("BuildPlanSteps(request, payloadForSerialization)", coordinator, StringComparison.Ordinal);
        Assert.Contains("request.FallbackPlan", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildAlternate", coordinator, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecondaryFallback", coordinator, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TidalFallback_UsesPersistedTidalIdAndKeepsQualityAndVariantGuards()
    {
        var fallbackSearch = ReadSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackSearchService.cs");
        var tidal = ReadSource("DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs");

        Assert.Contains("TidalDownloadService.BuildTidalTrackListenUrl(savedTrackId)", fallbackSearch, StringComparison.Ordinal);
        Assert.Contains("!TidalDownloadService.QualityFactsCanSatisfy(facts, request.Quality)", fallbackSearch, StringComparison.Ordinal);
        Assert.Contains("EnsureTidalManifestMatchesRequestedQuality(manifest, quality", tidal, StringComparison.Ordinal);
        Assert.DoesNotContain("$\"https://tidal.com/browse/track/{tidalId}\"", fallbackSearch, StringComparison.Ordinal);
        Assert.Contains("ResolveTrackUrlForQualityAsync", fallbackSearch, StringComparison.Ordinal);
        Assert.Contains("TidalTrackCanSatisfyQuality", tidal, StringComparison.Ordinal);
        Assert.Contains("MediaMetadata?.Tags", tidal, StringComparison.Ordinal);
        Assert.Contains("TryResolveStereoCounterpartAsync", tidal, StringComparison.Ordinal);
        Assert.Contains("IsTidalAtmosOnlyTrack", tidal, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "&& !string.Equals(request.Engine, TidalEngine, StringComparison.OrdinalIgnoreCase)",
            fallbackSearch,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The two things the shortcut above cannot be allowed to cost us: that an Atmos request and a
    /// stereo request stay on separate paths, and that the variant is checked again at the moment
    /// the audio is actually fetched. Both are asserted here because both are load-bearing for
    /// "download the variant that was asked for", and neither is covered by the rule above.
    /// </summary>
    [Fact]
    public void TidalVariantChoice_IsMadeOnceAndCheckedAgainAtDownloadTime()
    {
        var fallbackSearch = ReadSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackSearchService.cs");
        var tidal = ReadSource("DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs");

        // One decision, two paths, and the decision is made on the request itself rather than on
        // whatever id happens to be available. An Atmos request is resolved as Atmos; everything
        // else goes through the quality gate. There is no third path.
        Assert.Contains("if (IsAtmosRequest(request))", fallbackSearch, StringComparison.Ordinal);
        Assert.Contains("ResolveAtmosTrackAsync(", fallbackSearch, StringComparison.Ordinal);
        Assert.Contains("ResolveTrackUrlForQualityAsync(", fallbackSearch, StringComparison.Ordinal);

        // The stereo path refuses an Atmos-only id and asks for the stereo sibling on the same
        // album rather than quietly returning the Atmos one.
        Assert.Contains("private static bool IsTidalAtmosOnlyTrack", tidal, StringComparison.Ordinal);
        Assert.Contains("TryResolveStereoCounterpartAsync(", tidal, StringComparison.Ordinal);

        // Resolution is not the last word. The manifest is re-checked when the audio is fetched, so
        // a variant that changed between resolving and downloading is still caught. This is what
        // lets the same-engine-url shortcut above stay cheap without becoming a hole.
        const string manifestGate = "EnsureTidalManifestMatchesRequestedQuality(";
        Assert.Contains($"private static void {manifestGate}", tidal, StringComparison.Ordinal);

        // Declared and actually called. A guard that exists but is only ever defined would leave
        // the download path unchecked while still satisfying a "Contains the method" assertion.
        var gateUses = tidal.Split(manifestGate).Length - 1;
        Assert.True(
            gateUses >= 3,
            $"The manifest must be re-checked wherever audio is fetched, not only where it is declared. Found {gateUses} mentions.");
    }

    [Theory]
    [InlineData("tidal", "provider_verification_required", "Tidal (LOSSLESS) download API session needs verification.")]
    [InlineData("qobuz", "provider_verification_required", "Qobuz (LOSSLESS) download API session needs verification.")]
    [InlineData("amazon", "provider_verification_required", "Amazon Music (LOSSLESS) download API session needs verification.")]
    [InlineData("tidal", "authentication_required", "Tidal (LOSSLESS) needs signing in.")]
    public void FallbackSummaryDistinguishesApiVerificationFromAccountSignIn(string engine, string errorClass, string expected)
    {
        var payload = new TidalQueueItem
        {
            FallbackPlan = [new("step-0", engine, "LOSSLESS", [], "mapped_url")],
            FallbackHistory = [new("step-0", "failed", errorClass, "Provider session unavailable")]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(expected, method.Invoke(null, [payload, engine]));
    }

    [Fact]
    public void FallbackExhaustionMessage_IsConciseWhileHistoryRemainsStructured()
    {
        // The pinned summary line changed: the item's error is now one short line naming what happened, because
        // "Download failed after all enabled sources were tried" was half the line and repeated the status beside
        // it. Everything this test actually guards - no dump of outcomes on the item, structured history
        // preserved - is unchanged and still asserted below.
        var coordinator = ReadSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs");

        Assert.Contains("BuildExhaustionMessage", coordinator, StringComparison.Ordinal);
        Assert.Contains("payload.FallbackHistory", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildFallbackExhaustionDetail", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("Fallback outcomes:", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("[failed/", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("Tried enabled fallback steps:", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("HasLaterDistinctEngineStep", coordinator, StringComparison.Ordinal);
    }

    [Theory]
    // Catalogue 401/403 is an operational lookup failure, never a user verification verdict.
    [InlineData(401, "catalog_lookup_failed")]
    [InlineData(403, "catalog_lookup_failed")]
    [InlineData(429, "provider_rate_limited")]
    [InlineData(503, "catalog_lookup_failed")]
    public void FailedCatalogAccessRetainsItsCause(int status, string expected)
    {
        var failure = new HttpRequestException($"Tidal catalog lookup failed: HTTP {status}.", null, (HttpStatusCode)status);
        Assert.Equal(expected, FallbackFailureClassifier.Classify(failure));
        Assert.Equal(expected, FallbackFailureClassifier.Classify(new InvalidOperationException("Tidal URL download failed", failure)));
    }

    [Theory]
    [InlineData("identity_unresolved: no approved ID", "identity_unresolved")]
    [InlineData("provider_quality_unknown", "provider_quality_unknown")]
    [InlineData("Tidal quality_below_requested", "quality_below_requested")]
    [InlineData("Qobuz public download session is invalid and must be renewed.", "provider_verification_required")]
    [InlineData("Tidal download verification session is unavailable", "provider_verification_required")]
    [InlineData("Amazon Music metadata session could not be initialized: missing csrf.", "authentication_required")]
    public void ResolutionFailuresDoNotBecomeCatalogAbsence(string message, string expected)
        => Assert.Equal(expected, FallbackFailureClassifier.Classify(new InvalidOperationException(message)));

    [Fact]
    public void MixedSourceFailureRetainsRetryableCatalogAccessFailure()
    {
        var exception = new AggregateException("Qobuz catalog lookup failed", new Exception[]
        {
            new HttpRequestException("HTTP 401", null, HttpStatusCode.Unauthorized),
            new HttpRequestException("HTTP 503", null, HttpStatusCode.ServiceUnavailable)
        });
        Assert.Equal("catalog_lookup_failed", FallbackFailureClassifier.Classify(exception));
        Assert.False(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.Classify(exception)));
    }

    [Fact]
    public void WrappedCatalogNetworkFailureRetainsCatalogOperation()
    {
        var network = new HttpRequestException("network unavailable");
        var catalog = new HttpRequestException("Tidal catalog lookup failed: network unavailable", network);
        Assert.Equal("catalog_lookup_failed", FallbackFailureClassifier.Classify(catalog));
        Assert.Equal("catalog_lookup_failed", FallbackFailureClassifier.Classify(new InvalidOperationException("Tidal URL download failed", catalog)));
        Assert.Equal("catalog_lookup_failed", FallbackFailureClassifier.Classify(new AggregateException("Qobuz catalog lookup failed", network)));
    }

    [Fact]
    public void AggregateOperationalFailuresRemainRecoverableWhileUnexpectedBugsPropagate()
    {
        Assert.True(FallbackFailureClassifier.IsRecoverableProviderFailure(new AggregateException(new HttpRequestException("HTTP 503"))));
        Assert.False(FallbackFailureClassifier.IsRecoverableProviderFailure(new AggregateException(new NullReferenceException())));
    }

    private static string ReadSource(string relativePath)
        => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    // ---- Task 2: one evidence rule for unavailable and monitor eligibility ----
    // The evidence rule reads the item's SAVED selection: a disabled plan step's
    // inconclusive outcome must not cast doubt on the enabled steps' absence evidence,
    // and only confirmed absence classes (the catalogue cannot offer the recording or
    // the requested quality) count as conclusive.

    private static QueueSourceSettingsSnapshot SnapshotWith(params (string Engine, string[] Qualities)[] engines)
        => new()
        {
            DownloadEngineOrder = new DownloadEngineOrderSettings
            {
                Enabled = true,
                Engines = engines.Select(pair => new DownloadEngineOrderItem
                {
                    Engine = pair.Engine,
                    Qualities = pair.Qualities.Select(quality => new DownloadEngineQualityItem
                    {
                        Quality = quality
                    }).ToList()
                }).ToList()
            }
        };

    [Fact]
    public void QualityOnlyAbsence_CatalogQualityBelowRequested_IsConclusive()
    {
        var plan = new List<FallbackPlanStep> { new("step-0", "tidal", "HI_RES", [], "isrc") };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "failed", "catalog_quality_below_requested", "Catalog tops out at LOSSLESS")
        };

        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(plan, history));
        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(plan, history, null));
    }

    [Fact]
    public void SavedPlan_DisabledStepInconclusiveOutcome_DoesNotHideAbsenceOfEnabledSteps()
    {
        // Saved selection: qobuz 27 + tidal HI_RES enabled; deezer 9 was disabled after
        // enqueue. The disabled step's last outcome is a timeout; the snapshot-less rule
        // would count that inconclusive outcome against the whole plan and keep a
        // conclusively absent recording "recoverable" forever.
        var snapshot = SnapshotWith(("qobuz", ["27"]), ("tidal", ["HI_RES"]));
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "27", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "deezer", "9", [], "mapped_url")
        };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "skipped", "unavailable", "Confirmed missing recording"),
            new("step-1", "skipped", "unavailable", "Confirmed missing recording"),
            new("step-2", "skipped", "provider_timeout", "deezer provider timed out")
        };

        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(plan, history, snapshot));
        Assert.Equal(["step-0", "step-1"],
            FallbackFailureClassifier.EnabledSavedPlanSteps(plan, snapshot).Select(step => step.StepId));
        Assert.Equal(plan, FallbackFailureClassifier.EnabledSavedPlanSteps(plan, null));
    }

    [Fact]
    public void SavedPlan_MixedProviderOutcomes_StayRecoverable()
    {
        var snapshot = SnapshotWith(("qobuz", ["7"]), ("tidal", ["HI_RES"]), ("amazon", ["HD_FLAC"]));
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "amazon", "HD_FLAC", [], "mapped_url")
        };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "skipped", "unavailable", "Confirmed missing recording"),
            new("step-1", "skipped", "provider_timeout", "tidal provider timed out"),
            new("step-2", "skipped", "identity_unresolved", "missing_url")
        };

        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(plan, history, snapshot));
    }

    [Fact]
    public void MissingOutcomeForAnEnabledStep_IsNotConfirmationOfAbsence()
    {
        var snapshot = SnapshotWith(("qobuz", ["7"]), ("tidal", ["HI_RES"]));
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc")
        };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "skipped", "unavailable", "Confirmed missing recording")
        };

        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(plan, history, snapshot));
    }

    [Fact]
    public void LaterCompletedOutcome_BeatsEarlierAbsenceEvidence()
    {
        var plan = new List<FallbackPlanStep> { new("step-0", "tidal", "HI_RES", [], "isrc") };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "failed", "unavailable", "Confirmed missing recording"),
            new("step-0", "completed", "unavailable", "Delivered after a later retry")
        };

        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(plan, history, null));
    }

    [Theory]
    [InlineData("provider_timeout")]
    [InlineData("identity_unresolved")]
    [InlineData("provider_quality_unknown")]
    [InlineData("unresolved")]
    [InlineData("provider_transient")]
    [InlineData("authentication_required")]
    [InlineData("catalog_lookup_failed")]
    [InlineData("")]
    public void InconclusiveOutcomeClassesAreNeverAbsenceEvidence(string errorClass)
        => Assert.False(FallbackFailureClassifier.IsConclusiveAbsenceClass(errorClass));

    [Theory]
    [InlineData(false, true, true, true, true, false)] // live switch off
    [InlineData(true, false, true, true, true, false)] // metadata recovery incomplete
    [InlineData(true, true, false, true, true, false)] // retry budget (generation 0)
    [InlineData(true, true, true, false, true, false)] // seed already consumed
    [InlineData(true, true, true, true, false, false)] // plan not conclusively exhausted
    [InlineData(true, true, true, true, true, true)] // every condition holds
    public void AlternativeReleaseSearchRequiresEveryCondition(
        bool switchEnabled,
        bool recoveryComplete,
        bool retryBudget,
        bool seedUnconsumed,
        bool planConclusive,
        bool expected)
    {
        var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
        var generation = retryBudget ? 2 : 0;
        var history = new List<FallbackAttempt>
        {
            planConclusive
                ? new("step-0", "skipped", "unavailable", "Confirmed missing recording", Generation: generation)
                : new("step-0", "skipped", "provider_timeout", "qobuz provider timed out", Generation: generation)
        };

        var authorized = FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(
            new FallbackFailureClassifier.AlternativeReleaseAuthorization(
                FallbackSearchEnabled: switchEnabled,
                Plan: plan,
                History: history,
                Snapshot: null,
                CurrentGeneration: generation,
                MultiQualityAtmosSecondary: false,
                ContentType: "stereo",
                QualityBucket: null,
                MetadataRecoveryComplete: recoveryComplete,
                RetryAttemptCount: 2,
                MaxRetries: 3,
                SeedAlreadyConsumed: !seedUnconsumed));

        Assert.Equal(expected, authorized);
    }

    [Fact]
    public void DeferredAtmosPathKeepsItsAuthorizationBehavior()
    {
        var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "skipped", "unavailable", "Confirmed missing recording", Generation: 2)
        };
        var atmos = new FallbackFailureClassifier.AlternativeReleaseAuthorization(
            FallbackSearchEnabled: true,
            Plan: plan,
            History: history,
            Snapshot: null,
            CurrentGeneration: 2,
            MultiQualityAtmosSecondary: true,
            ContentType: "atmos",
            QualityBucket: null,
            MetadataRecoveryComplete: false,
            RetryAttemptCount: 0,
            MaxRetries: 3,
            SeedAlreadyConsumed: false,
            RequireIdentityRecovery: false);

        // Atmos is deferred: the identity-recovery prerequisites do not change its behavior.
        Assert.True(FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(atmos));
        // The same evidence on the primary path requires recovery evidence and an attempt.
        Assert.False(FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(
            atmos with
            {
                MultiQualityAtmosSecondary = false,
                ContentType = "stereo",
                RequireIdentityRecovery = true
            }));
    }

    [Theory]
    [InlineData("provider_timeout")]
    [InlineData("provider_transient")]
    [InlineData("authentication_required")]
    [InlineData("catalog_lookup_failed")]
    [InlineData("identity_unresolved")]
    public void OperationalFailuresNeverAuthorizeAlternativeReleaseSearchEvenAtRetryTwo(string errorClass)
    {
        // API 500/503, 429, timeout, unverified/expired session, cancellation, an ambiguous
        // 404 and partial results all classify into these non-conclusive families.
        var plan = new List<FallbackPlanStep> { new("step-0", "qobuz", "7", [], "isrc") };
        var history = new List<FallbackAttempt>
        {
            new("step-0", "skipped", errorClass, "operational failure", Generation: 2)
        };

        Assert.False(FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(
            new FallbackFailureClassifier.AlternativeReleaseAuthorization(
                FallbackSearchEnabled: true,
                Plan: plan,
                History: history,
                Snapshot: null,
                CurrentGeneration: 2,
                MultiQualityAtmosSecondary: false,
                ContentType: "stereo",
                QualityBucket: null,
                MetadataRecoveryComplete: true,
                RetryAttemptCount: 2,
                MaxRetries: 3,
                SeedAlreadyConsumed: false)));
    }

    [Fact]
    public void UnansweredHigherPriorityStepNeverAuthorizesAlternativeReleaseSearch()
    {
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc")
        };
        var history = new List<FallbackAttempt>
        {
            new("step-1", "skipped", "unavailable", "Confirmed missing recording", Generation: 2)
        };

        Assert.False(FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(
            new FallbackFailureClassifier.AlternativeReleaseAuthorization(
                FallbackSearchEnabled: true,
                Plan: plan,
                History: history,
                Snapshot: null,
                CurrentGeneration: 2,
                MultiQualityAtmosSecondary: false,
                ContentType: "stereo",
                QualityBucket: null,
                MetadataRecoveryComplete: true,
                RetryAttemptCount: 2,
                MaxRetries: 3,
                SeedAlreadyConsumed: false)));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("quality_below_requested")]
    [InlineData("catalog_quality_below_requested")]
    public void ConfirmedAbsenceClassesAreConclusive(string errorClass)
        => Assert.True(FallbackFailureClassifier.IsConclusiveAbsenceClass(errorClass));

    [Fact]
    public void EnabledSavedPlanSteps_SeparatesStereoFromAtmosSelection()
    {
        // An enabled engine carries its default quality ladder; a step is disabled when
        // the saved selection explicitly disables that quality (atmos off).
        var snapshot = SnapshotWith(("tidal", ["HI_RES"]));
        snapshot.DownloadEngineOrder!.Engines[0].Qualities.Add(
            new DownloadEngineQualityItem { Quality = "DOLBY_ATMOS", Enabled = false });
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "tidal", "HI_RES", [], "isrc"),
            new("step-1", "tidal", "DOLBY_ATMOS", [], "isrc")
        };

        Assert.Equal(["step-0"],
            FallbackFailureClassifier.EnabledSavedPlanSteps(plan, snapshot).Select(step => step.StepId));
    }

    [Fact]
    public void EnabledSavedPlanSteps_KeepsEveryStepWhenSelectionOverrideIsOff()
    {
        var snapshot = new QueueSourceSettingsSnapshot
        {
            DownloadEngineOrder = new DownloadEngineOrderSettings
            {
                Enabled = false,
                Engines = [new DownloadEngineOrderItem { Engine = "qobuz", Qualities = [] }]
            }
        };
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc")
        };

        Assert.Equal(2, FallbackFailureClassifier.EnabledSavedPlanSteps(plan, snapshot).Count);
    }

    [Fact]
    public void SnapshotSelectionOutsideTheSavedProviders_DisablesTheStep()
    {
        var snapshot = SnapshotWith(("deezer", ["9"]));
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "deezer", "9", [], "mapped_url"),
            new("step-1", "soundcloud", "GENERIC", [], "stream")
        };

        Assert.Equal(["step-0"],
            FallbackFailureClassifier.EnabledSavedPlanSteps(plan, snapshot).Select(step => step.StepId));
    }

    [Fact]
    public void EmptyOrMalformedSavedHistoryIsNeverConfirmation()
    {
        var plan = new List<FallbackPlanStep> { new("step-0", "tidal", "HI_RES", [], "isrc") };

        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(plan, [], null));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable([null!], [null!], null));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [new("", "tidal", "HI_RES", [], "isrc")], [new("", "failed", "unavailable", "")], null));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [new("step-0", "tidal", "HI_RES", [], "isrc"), new("step-0", "qobuz", "7", [], "isrc")],
            [new("step-0", "failed", "unavailable", "")], null));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [], [new("step-0", "failed", "unavailable", "")], null));
    }

    [Fact]
    public void LookupMissesAreNotTerminalFailures()
    {
        // A catalogue lookup or identity miss is a non-answer, not a failure of the saved
        // selection. It must keep the remaining steps and later retries available.
        Assert.False(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.CatalogLookupFailed));
        Assert.False(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.IdentityUnresolved));
        Assert.False(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.Unresolved));
        Assert.False(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.ProviderQualityUnknown));
        // Only a conclusive absence/quality answer is terminal.
        Assert.True(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.Unavailable));
        Assert.True(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.QualityBelowRequested));
        Assert.True(FallbackFailureClassifier.IsTerminalErrorClass(FallbackFailureClassifier.CatalogQualityBelowRequested));
    }

    [Fact]
    public void DefinitiveDeezerAnswersAreConclusiveAndTransientOnesAreNot()
    {
        Assert.True(FallbackFailureClassifier.IsConclusiveDeezerUnavailability(BitrateSelector.ErrorMappedButGeoBlocked));
        Assert.True(FallbackFailureClassifier.IsConclusiveDeezerUnavailability(BitrateSelector.ErrorMappedButLicenseBlocked));
        Assert.True(FallbackFailureClassifier.IsConclusiveDeezerUnavailability(BitrateSelector.ErrorMappedButQualityUnavailable));
        Assert.True(FallbackFailureClassifier.IsConclusiveDeezerUnavailabilityMessage(
            "Mapped track exists, but it is blocked in the current Deezer region."));
        Assert.False(FallbackFailureClassifier.IsConclusiveDeezerUnavailability(BitrateSelector.ErrorTransientTokenFailure));
        Assert.False(FallbackFailureClassifier.IsConclusiveDeezerUnavailabilityMessage("Retry may succeed after token renewal."));
    }

    [Fact]
    public void InternalRegexBudgetExpiryKeepsParserAttributionInsteadOfUpstreamTimeout()
    {
        // FREAKY's NAS evidence was an internal regex timeout while parsing a large manifest.
        // It must stay an internal, recoverable parser failure - never an upstream provider
        // timeout and never evidence that the recording or requested quality is absent.
        var timeout = new RegexMatchTimeoutException("<S\\b[^>]*>", "[\\s\\S]*", TimeSpan.FromMilliseconds(250));

        Assert.Equal(FallbackFailureClassifier.InternalParserFailure, FallbackFailureClassifier.Classify(timeout));
        Assert.True(FallbackFailureClassifier.IsTemporaryProviderClass(FallbackFailureClassifier.InternalParserFailure));
        Assert.False(FallbackFailureClassifier.IsConclusiveAbsenceClass(FallbackFailureClassifier.InternalParserFailure));
        Assert.True(FallbackFailureClassifier.IsTemporaryProviderFailure(timeout));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [new("step-0", "tidal", "DOLBY_ATMOS", [], "isrc")],
            [new("step-0", "failed", FallbackFailureClassifier.InternalParserFailure, "manifest regex budget exceeded")]));
    }
}
