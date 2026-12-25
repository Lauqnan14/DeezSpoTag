using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Download.Utils;

namespace DeezSpoTag.Services.Download.Fallback;

/// <summary>The only terminal download outcomes. Waiting/retrying/paused are lifecycle states.</summary>
public enum DownloadOutcome
{
    Complete,
    Failed,
    Unavailable
}

public static class FallbackFailureClassifier
{
    public const string CatalogLookupFailed = "catalog_lookup_failed";
    public const string IdentityUnresolved = "identity_unresolved";
    public const string ProviderQualityUnknown = "provider_quality_unknown";
    public const string CatalogQualityBelowRequested = "catalog_quality_below_requested";
    public const string QualityBelowRequested = "quality_below_requested";
    public const string SameEngineBlocked = "same_engine_blocked";
    public const string Unresolved = "unresolved";
    public const string Unsupported = "unsupported";
    public const string Unavailable = "unavailable";
    public const string NotConfigured = "not_configured";
    public const string AuthenticationRequired = "authentication_required";
    public const string ProviderTimeout = "provider_timeout";
    public const string ProviderRateLimited = "provider_rate_limited";
    public const string ProviderVerificationRequired = "provider_verification_required";
    public const string ProviderManifestUnavailable = "provider_manifest_unavailable";
    // An internal parser gave up on a large/adversarial document under a CPU budget. This is
    // our own regex/manifest budget, never an upstream provider timeout or proof of absence.
    public const string InternalParserFailure = "internal_parser_failure";
    public const string ProviderTransient = "provider_transient";
    public const string DownloadStreamFailed = "download_stream_failed";
    public const string DownloadFailed = "download_failed";
    /// <summary>
    /// The delivered file conclusively is not the requested recording (embedded ISRC/title/
    /// artist or duration). Terminal for that plan step so the ladder advances, but never
    /// proof that the recording is absent: the whole item stays Failed.
    /// </summary>
    public const string DeliveredIdentityMismatch = "delivered_identity_mismatch";
    public const string SourceDisabled = "source_disabled";
    public const string SoulseekLoginRequired = "soulseek_login_required";

    /// <summary>
    /// The initial catalogue/matrix execution plus eight six-hour rechecks. The ninth
    /// unanswered execution is reached 48 hours after the first failure; only then does a
    /// catalogue-search failure become Unavailable.
    /// </summary>
    public const int MatrixLookupMaxExecutions = 9;
    public static TimeSpan MatrixLookupRetryInterval => TimeSpan.FromHours(6);

    private const string ErrorContractKey = "ErrorContract";
    private const string CatalogLookupFailedMessage = "catalog lookup failed";
    private static readonly string[] AggregateFailurePriority =
        [ProviderRateLimited, ProviderVerificationRequired, ProviderTimeout];

    /// <summary>Additive attempt stages. Null means legacy evidence with no recorded stage.</summary>
    public const string LookupStage = "lookup";
    public const string AcquisitionStage = "acquisition";

    /// <summary>
    /// Maps provider lookup evidence to the shared outcome vocabulary. Only a truly
    /// complete set of required, exhausted routes without failures can become
    /// CompletedEmpty; missing or failed coverage stays Failed.
    /// </summary>
    public static EngineLookupStatus ResolveLookupStatus(
        bool hasValidatedIdentity,
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence> evidence)
    {
        if (hasValidatedIdentity) return EngineLookupStatus.Resolved;
        if (evidence is null || !evidence.Any(route => route.RequiredForNegative))
        {
            return EngineLookupStatus.Failed;
        }
        // A candidate that was returned but whose identity remains under-specified or
        // ambiguous is not an absence. Route completion alone cannot override that.
        if (evidence.Any(route => route.Candidates?.Any(candidate =>
                candidate.Disposition == DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved) == true))
        {
            return EngineLookupStatus.Failed;
        }
        foreach (var route in evidence)
        {
            if (route.RequiredForNegative
                && (!route.Completed || !route.Exhausted || !string.IsNullOrWhiteSpace(route.FailureClass)))
            {
                return EngineLookupStatus.Failed;
            }
        }
        return EngineLookupStatus.CompletedEmpty;
    }

    /// <summary>
    /// Picks the single route that best explains a failed lookup without discarding the rest of
    /// the evidence. Explicit failures outrank bare incompleteness; within failures the shared
    /// operational priority applies, preserving native execution order inside each class.
    /// </summary>
    public static DeezSpoTag.Services.Download.Identity.LookupRouteEvidence? SelectLookupFailure(
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence)
    {
        if (evidence is null)
        {
            return null;
        }

        static int Rank(DeezSpoTag.Services.Download.Identity.LookupRouteEvidence route)
        {
            if (string.IsNullOrWhiteSpace(route.FailureClass))
            {
                return 5;
            }

            return route.FailureClass switch
            {
                AuthenticationRequired or ProviderVerificationRequired => 0,
                ProviderRateLimited => 1,
                ProviderTimeout => 2,
                IdentityUnresolved => 4,
                _ => 3
            };
        }

        return evidence
            .Where(route => route.RequiredForNegative
                && (!string.IsNullOrWhiteSpace(route.FailureClass) || !route.Completed || !route.Exhausted))
            .OrderBy(Rank)
            .FirstOrDefault();
    }

    /// <summary>One bounded, sanitized diagnosis string built from the same selected route.</summary>
    public static string BuildLookupFailureDetail(
        string engine,
        string? quality,
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence)
    {
        var selected = SelectLookupFailure(evidence);
        var parts = new List<string> { string.IsNullOrWhiteSpace(quality) ? engine : $"{engine} quality={quality}" };
        if (selected is not null)
        {
            if (!string.IsNullOrWhiteSpace(selected.FailureClass))
            {
                parts.Add(selected.FailureClass);
            }
            if (selected.HttpStatusCode.HasValue)
            {
                parts.Add($"HTTP {selected.HttpStatusCode.Value}");
            }
            var stage = selected.RouteKey.Contains(':')
                ? selected.RouteKey[(selected.RouteKey.LastIndexOf(':') + 1)..]
                : selected.RouteKey;
            if (!string.IsNullOrWhiteSpace(stage))
            {
                parts.Add(stage);
            }
            if (!string.IsNullOrWhiteSpace(selected.Detail))
            {
                parts.Add(DeezSpoTag.Core.Security.LogSanitizer.OneLine(selected.Detail, 120));
            }
            if (selected.RetryAfterUtc.HasValue)
            {
                parts.Add($"retry after {selected.RetryAfterUtc.Value:O}");
            }
        }

        return string.Join(": ", parts);
    }

    /// <summary>
    /// Describes a validator rejection without ever changing acceptance. Only a complete,
    /// authoritative contradiction makes a candidate definitively different; missing or
    /// unreadable identity facts remain unresolved.
    /// </summary>
    public static DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition ClassifyCandidateRejection(
        TrackMatchSource source,
        TrackMatchCandidate candidate,
        TrackCandidateValidationResult validation,
        bool hasCompleteNativeIdentity)
    {
        if (validation.Accepted)
        {
            return DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Accepted;
        }

        if (string.Equals(validation.Reason, "isrc_mismatch", StringComparison.Ordinal))
        {
            return hasCompleteNativeIdentity
                ? DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent
                : DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved;
        }

        if (validation.Reason is "version_drift" or "title_mismatch" or "artist_mismatch" or "duration_mismatch")
        {
            return hasCompleteNativeIdentity
                ? DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent
                : DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved;
        }

        return DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved;
    }

    /// <summary>
    /// The one terminal product outcome for a download. Retrying and waiting rows are
    /// lifecycle states, not outcomes; this resolver never invents a fourth badge.
    /// </summary>
    public static DownloadOutcome ResolveOutcome(
        IReadOnlyList<FallbackPlanStep>? plan,
        IReadOnlyList<FallbackAttempt>? history,
        QueueSourceSettingsSnapshot? snapshot,
        int? currentGeneration,
        string? lifecycleStatus = null,
        int matrixLookupFailureCount = 0,
        bool multiQualityAtmosSecondary = false,
        string? contentType = null,
        string? qualityBucket = null)
    {
        if (IsCompleteLifecycleStatus(lifecycleStatus))
        {
            return DownloadOutcome.Complete;
        }

        if (matrixLookupFailureCount >= MatrixLookupMaxExecutions)
        {
            return DownloadOutcome.Unavailable;
        }

        if (plan is null || plan.Count == 0 || history is null || !HasUsablePlanEvidence(plan, history))
        {
            // Legacy rows have no saved evidence to re-judge; only a persisted unavailable
            // lifecycle status can carry their outcome. New terminal writers do not pass a
            // lifecycle status here, so unproven rows are Failed rather than Unavailable.
            return string.Equals(lifecycleStatus?.Trim(), Unavailable, StringComparison.OrdinalIgnoreCase)
                ? DownloadOutcome.Unavailable
                : DownloadOutcome.Failed;
        }

        var enabledSteps = EnabledSavedPlanSteps(plan, snapshot, multiQualityAtmosSecondary, contentType, qualityBucket);
        if (enabledSteps.Count == 0)
        {
            // Filtering the saved plan by the user's enabled engines/qualities leaves no
            // route that could supply the file.
            return DownloadOutcome.Unavailable;
        }

        var currentAttempts = CurrentGenerationAttempts(history, currentGeneration).ToList();
        var unavailable = enabledSteps.All(step =>
        {
            var outcome = currentAttempts.LastOrDefault(attempt =>
                string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase));
            return outcome is not null
                   && outcome.Status is "failed" or "skipped" or "rejected"
                   && IsUnavailableStepOutcome(outcome.ErrorClass);
        });
        return unavailable ? DownloadOutcome.Unavailable : DownloadOutcome.Failed;
    }

    /// <summary>Maps <see cref="ResolveOutcome"/> to the persisted queue status.</summary>
    public static string ResolveTerminalStatus(
        IReadOnlyList<FallbackPlanStep>? plan,
        IReadOnlyList<FallbackAttempt>? history,
        QueueSourceSettingsSnapshot? snapshot,
        int? currentGeneration,
        string? lifecycleStatus = null,
        int matrixLookupFailureCount = 0,
        bool multiQualityAtmosSecondary = false,
        string? contentType = null,
        string? qualityBucket = null)
        => ResolveOutcome(plan, history, snapshot, currentGeneration, lifecycleStatus, matrixLookupFailureCount,
            multiQualityAtmosSecondary, contentType, qualityBucket) switch
        {
            DownloadOutcome.Complete => "complete",
            DownloadOutcome.Unavailable => Unavailable,
            _ => "failed"
        };

    public static bool IsCompleteLifecycleStatus(string? lifecycleStatus)
    {
        var normalized = (lifecycleStatus ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "complete" or "completed" or "finished";
    }

    /// <summary>
    /// A step outcome that leaves no usable enabled route: a conclusive absence/quality
    /// answer (including region/licence answers recorded as <see cref="Unavailable"/>), or a
    /// route that cannot run under the saved selection. Authentication and verification are
    /// deliberately excluded: they are Failed until the relevant session can be repaired.
    /// </summary>
    public static bool IsUnavailableStepOutcome(string? errorClass)
        => IsConclusiveAbsenceClass(errorClass)
           || errorClass is NotConfigured or Unsupported or SameEngineBlocked or SourceDisabled;

    /// <summary>
    /// True only for a lookup-stage catalogue failure: the catalogue request itself could
    /// not answer, so no evidence was collected. Completed-empty, quality, identity-doubt,
    /// and acquisition failures are not matrix-update failures.
    /// </summary>
    public static bool IsMatrixLookupFailureClass(string? errorClass)
        => errorClass is CatalogLookupFailed or ProviderTimeout or ProviderRateLimited
            or ProviderTransient or ProviderManifestUnavailable or InternalParserFailure
            or AuthenticationRequired or ProviderVerificationRequired;

    public static bool IsMatrixLookupFailure(
        IReadOnlyList<FallbackPlanStep>? plan,
        IReadOnlyList<FallbackAttempt>? history,
        QueueSourceSettingsSnapshot? snapshot,
        int? currentGeneration)
    {
        if (plan is null || plan.Count == 0 || history is null || history.Count == 0
            || !HasUsablePlanEvidence(plan, history))
        {
            return false;
        }

        var enabledSteps = EnabledSavedPlanSteps(plan, snapshot);
        if (enabledSteps.Count == 0)
        {
            return false;
        }

        var currentAttempts = CurrentGenerationAttempts(history, currentGeneration).ToList();
        var anyMatrixFailure = false;
        foreach (var step in enabledSteps)
        {
            var outcome = currentAttempts.LastOrDefault(attempt =>
                string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase));
            if (outcome is null || outcome.Status is not ("failed" or "skipped" or "rejected"))
            {
                return false;
            }

            if (string.Equals(outcome.FailureStage, AcquisitionStage, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Legacy resolution failures were recorded as skipped lookups; an unstaged
            // failed/rejected attempt is not enough to prove the catalogue never answered.
            if (!string.Equals(outcome.FailureStage, LookupStage, StringComparison.OrdinalIgnoreCase)
                && !(string.IsNullOrWhiteSpace(outcome.FailureStage)
                     && string.Equals(outcome.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (IsMatrixLookupFailureClass(outcome.ErrorClass))
            {
                anyMatrixFailure = true;
            }
            else if (!IsUnavailableStepOutcome(outcome.ErrorClass))
            {
                return false;
            }
        }

        return anyMatrixFailure;
    }

    /// <summary>Shared exception data key for a provider-supplied retry-after instant.</summary>
    public const string ProviderRetryAfterUtc = "ProviderRetryAfterUtc";

    /// <summary>
    /// Marks a provider deferral that happened BEFORE any HTTP request was dispatched (for
    /// example an origin-wide cooldown). It is not a failed attempt and must not consume the
    /// user's hard retry budget.
    /// </summary>
    public const string ProviderDeferredBeforeRequest = "ProviderDeferredBeforeRequest";

    /// <summary>Attaches a provider retry instant without overwriting an existing one.</summary>
    public static void AttachProviderRetryAfterUtc(Exception? exception, DateTimeOffset? retryAfterUtc)
    {
        if (exception is null || !retryAfterUtc.HasValue)
        {
            return;
        }

        if (!exception.Data.Contains(ProviderRetryAfterUtc))
        {
            exception.Data[ProviderRetryAfterUtc] = retryAfterUtc.Value;
        }
    }

    /// <summary>
    /// Marks an exception as raised before any HTTP request was dispatched and attaches the
    /// cooldown instant the durable queue should wait for. A deferral without an instant is not
    /// marked: the scheduler cannot wait for an unknown time and must keep the normal bounded
    /// retry path.
    /// </summary>
    public static void AttachProviderDeferral(Exception? exception, DateTimeOffset? deferredUntilUtc)
    {
        if (exception is null || !deferredUntilUtc.HasValue)
        {
            return;
        }

        AttachProviderRetryAfterUtc(exception, deferredUntilUtc);
        exception.Data[ProviderDeferredBeforeRequest] = true;
    }

    /// <summary>
    /// True only when every leaf failure in the exception tree was raised before a request was
    /// dispatched. A mixed aggregate (one deferred provider beside one real failure) is a real
    /// failed attempt and must not be treated as a no-cost deferral.
    /// </summary>
    public static bool IsDeferredBeforeRequest(Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }

        if (exception.Data[ProviderDeferredBeforeRequest] is true)
        {
            return true;
        }

        if (exception is AggregateException aggregate)
        {
            var leaves = aggregate.Flatten().InnerExceptions;
            return leaves.Count > 0 && leaves.All(IsDeferredBeforeRequest);
        }

        return IsDeferredBeforeRequest(exception.InnerException);
    }

    /// <summary>The latest cooldown instant when every leaf failure was raised before any request.</summary>
    public static DateTimeOffset? GetDeferredUntilUtc(Exception? exception)
        => IsDeferredBeforeRequest(exception) ? GetRetryAfterUtc(exception) : null;

    /// <summary>
    /// Traverses aggregates and inner exceptions for the controlled retry-after metadata key and
    /// returns the latest instant. Provider prose is never parsed here; only the explicit typed
    /// value is returned. The latest instant is the safe durable-retry floor when several
    /// providers refused the same attempt.
    /// </summary>
    public static DateTimeOffset? GetRetryAfterUtc(Exception? exception)
    {
        DateTimeOffset? latest = null;

        void Visit(Exception? current)
        {
            if (current is null)
            {
                return;
            }

            if (current.Data[ProviderRetryAfterUtc] is DateTimeOffset direct
                && (latest is null || direct > latest.Value))
            {
                latest = direct;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions)
                {
                    Visit(inner);
                }

                return;
            }

            Visit(current.InnerException);
        }

        Visit(exception);
        return latest;
    }

    /// <summary>The latest provider retry instant carried by lookup route evidence, if any.</summary>
    public static DateTimeOffset? GetLookupRetryAfterUtc(
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence)
    {
        DateTimeOffset? latest = null;
        if (evidence is null)
        {
            return null;
        }

        foreach (var route in evidence)
        {
            if (route.RetryAfterUtc is { } retryAfterUtc
                && (latest is null || retryAfterUtc > latest.Value))
            {
                latest = retryAfterUtc;
            }
        }

        return latest;
    }

    /// <summary>True when any lookup route stopped at a local cooldown before dispatch.</summary>
    public static bool IsLookupDeferredBeforeRequest(
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence)
        => evidence?.Any(static route => route.DeferredBeforeRequest) == true;

    /// <summary>The latest retry instant recorded on one fallback attempt or its lookup evidence.</summary>
    public static DateTimeOffset? GetAttemptRetryAfterUtc(FallbackAttempt? attempt)
    {
        if (attempt is null)
        {
            return null;
        }

        var latest = attempt.RetryAfterUtc;
        var evidenceRetryAfterUtc = GetLookupRetryAfterUtc(attempt.LookupEvidence);
        if (evidenceRetryAfterUtc is { } evidenceRetry && (latest is null || evidenceRetry > latest.Value))
        {
            latest = evidenceRetry;
        }

        return latest;
    }

    /// <summary>True when one fallback attempt was stopped locally before any request.</summary>
    public static bool IsAttemptDeferredBeforeRequest(FallbackAttempt? attempt)
        => attempt is not null
            && (attempt.DeferredBeforeRequest || IsLookupDeferredBeforeRequest(attempt.LookupEvidence));

    /// <summary>
    /// The latest retry instant across a set of attempts of one generation. This is the durable
    /// scheduling floor for a generation that touched several providers: retrying at the first
    /// provider's instant would simply spend the next attempt against the others still cooling.
    /// </summary>
    public static DateTimeOffset? GetLatestRetryAfterUtc(
        IReadOnlyList<FallbackAttempt>? attempts,
        int? currentGeneration)
    {
        DateTimeOffset? latest = null;
        foreach (var attempt in CurrentGenerationAttempts(attempts ?? [], currentGeneration))
        {
            var retryAfterUtc = GetAttemptRetryAfterUtc(attempt);
            if (retryAfterUtc is { } retry && (latest is null || retry > latest.Value))
            {
                latest = retry;
            }
        }

        return latest;
    }

    /// <summary>
    /// Retry delay for a terminal failure: the exception's own advertised/classified delay,
    /// extended to the latest provider retry instant recorded by any attempt of the generation.
    /// </summary>
    public static TimeSpan? GetPlanMinimumRetryDelay(
        Exception exception,
        IReadOnlyList<FallbackAttempt>? history,
        int? currentGeneration,
        DateTimeOffset? nowUtc = null)
    {
        var delay = MinimumRetryDelay(exception);
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var latestRetryAfterUtc = GetLatestRetryAfterUtc(history, currentGeneration);
        if (latestRetryAfterUtc is { } retryAfterUtc && retryAfterUtc > now)
        {
            var remaining = retryAfterUtc - now;
            delay = delay is { } existing && existing >= remaining ? existing : remaining;
        }

        return delay;
    }

    /// <summary>
    /// Decides whether a finished generation may be deferred without consuming a retry attempt:
    /// every enabled step that did not conclusively answer absence/quality must have a
    /// current-generation attempt that stopped at a local provider cooldown before dispatch,
    /// with a future retry instant. Conclusive quality/absence answers are not usable sources
    /// for this generation, and disabled steps are ignored; any missing or real failed attempt
    /// keeps the normal bounded retry (which consumes one attempt).
    /// </summary>
    public static bool TryGetDeferredRetryUntil(
        IReadOnlyList<FallbackPlanStep>? plan,
        IReadOnlyList<FallbackAttempt>? history,
        QueueSourceSettingsSnapshot? snapshot,
        int? currentGeneration,
        DateTimeOffset nowUtc,
        out DateTimeOffset deferredUntilUtc,
        bool multiQualityAtmosSecondary = false,
        string? contentType = null,
        string? qualityBucket = null)
    {
        deferredUntilUtc = default;
        if (plan is null || plan.Count == 0 || history is null || history.Count == 0
            || !HasUsablePlanEvidence(plan, history))
        {
            return false;
        }

        var effectiveSnapshot = snapshot?.HasValues == true ? snapshot : null;
        var enabledSteps = EnabledSavedPlanSteps(plan, effectiveSnapshot, multiQualityAtmosSecondary, contentType, qualityBucket);
        if (enabledSteps.Count == 0)
        {
            return false;
        }

        var currentAttempts = CurrentGenerationAttempts(history, currentGeneration).ToList();
        var usableAttempts = new List<FallbackAttempt>();
        foreach (var step in enabledSteps)
        {
            var outcome = currentAttempts.LastOrDefault(attempt =>
                string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase));
            if (outcome is null
                || outcome.Status is not ("failed" or "skipped" or "rejected"))
            {
                return false;
            }

            if (IsConclusiveAbsenceClass(outcome.ErrorClass))
            {
                continue;
            }

            if (outcome.ErrorClass is SourceDisabled or SameEngineBlocked or Unsupported or NotConfigured)
            {
                continue;
            }

            usableAttempts.Add(outcome);
        }

        if (usableAttempts.Count == 0)
        {
            return false;
        }

        DateTimeOffset? latest = null;
        foreach (var attempt in usableAttempts)
        {
            var retryAfterUtc = GetAttemptRetryAfterUtc(attempt);
            if (!IsAttemptDeferredBeforeRequest(attempt)
                || retryAfterUtc is not { } retry
                || retry <= nowUtc)
            {
                return false;
            }

            if (latest is null || retry > latest.Value)
            {
                latest = retry;
            }
        }

        deferredUntilUtc = latest!.Value;
        return true;
    }

    /// <summary>Upstream HTTP status carried by an exception, traversed through aggregates.</summary>
    public static int? GetHttpStatusCode(Exception? exception)
    {
        if (exception is null) return null;
        if (exception is HttpRequestException { StatusCode: { } status }) return (int)status;
        foreach (var child in GetExceptionChildren(exception))
        {
            var found = GetHttpStatusCode(child);
            if (found.HasValue) return found;
        }
        return null;
    }

    /// <summary>
    /// Queue-safe acquisition diagnosis. Typed transport failures use controlled wording,
    /// never raw response bodies, signed URLs, headers or arbitrary provider prose.
    /// Non-transport failures retain their existing semantic messages (for example dedupe).
    /// </summary>
    public static string BuildAcquisitionFailureDetail(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            return DeezSpoTag.Core.Security.LogSanitizer.OneLine(string.Join("; ",
                aggregate.Flatten().InnerExceptions.Select(BuildAcquisitionFailureDetail).Distinct()), 512);
        }

        // A wrapper may prepend prose to its cause's message. Find the typed transport or
        // timeout cause anywhere in the chain instead of trusting the outermost type.
        if (FindInChain<HttpRequestException>(exception) is not null)
        {
            var status = GetHttpStatusCode(exception);
            var code = GetErrorContract(exception)?.Code;
            // Only protocol vocabulary is safe to publish; an unknown code can itself
            // contain credentials. The complete typed contract remains separate evidence.
            var safeCode = code is "PROVIDER_UNAVAILABLE" or "RATE_LIMITED" or "VERIFY_REQUIRED"
                or "REQUEST_AUTH_INVALID" or "TRACK_NOT_FOUND" or "TRACK_UNAVAILABLE"
                or "TRACK_NOT_AVAILABLE" or "QUALITY_UNAVAILABLE" ? code : null;
            return "Provider request failed"
                + (status.HasValue ? $" with HTTP {status.Value}" : "")
                + (safeCode is not null ? $": {safeCode}" : "") + ".";
        }

        if (FindInChain<RegexMatchTimeoutException>(exception) is not null)
        {
            return "Provider response parsing exceeded its time budget.";
        }

        if (FindInChain<Exception>(exception,
                static cause => cause is TimeoutException or TaskCanceledException) is { } timeout)
        {
            return timeout is TimeoutException && timeout.Message == "Stream resolution budget exhausted."
                ? "Stream resolution budget exhausted."
                : "Provider operation timed out.";
        }

        return DeezSpoTag.Core.Security.LogSanitizer.OneLine(exception.Message, 512);
    }

    private static T? FindInChain<T>(Exception exception, Func<Exception, bool>? predicate = null)
        where T : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is T match && (predicate is null || predicate(current)))
            {
                return match;
            }
        }

        return null;
    }

    private static IEnumerable<Exception> GetExceptionChildren(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            return aggregate.Flatten().InnerExceptions;
        }

        return exception.InnerException is { } inner
            ? [inner]
            : [];
    }

    /// <summary>
    /// Provider error contract attached by the acquisition service, serialized without prose.
    /// A generic upstream failure has no contract and must stay an unanswered provider cause.
    /// </summary>
    public static string? GetProviderContract(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Data[ErrorContractKey] is ErrorContract contract)
            {
                return JsonSerializer.Serialize(contract);
            }
        }
        return null;
    }

    public static bool IsTemporaryProviderClass(string? errorClass)
        => errorClass is ProviderTimeout or ProviderRateLimited or ProviderTransient
            or ProviderManifestUnavailable or InternalParserFailure or CatalogLookupFailed or DownloadStreamFailed;

    public static bool IsTemporaryProviderFailure(Exception exception)
        => IsTemporaryProviderClass(Classify(exception))
           || (exception is AggregateException aggregate
               ? aggregate.InnerExceptions.Any(IsTemporaryProviderFailure)
               : exception.InnerException is { } inner && IsTemporaryProviderFailure(inner));

    /// <summary>
    /// The only error classes that prove the catalogue cannot deliver the recording or the
    /// requested quality. Everything else (timeouts, unresolved identity, unknown quality)
    /// is a non-answer and must keep the item recoverable.
    /// </summary>
    public static bool IsConclusiveAbsenceClass(string? errorClass)
        => errorClass is Unavailable or QualityBelowRequested or CatalogQualityBelowRequested;

    /// <summary>
    /// Deezer's own bitrate/availability check has already answered definitively when these
    /// error ids are returned. Unlike a generic lookup or an outage, they cannot be made to
    /// succeed by a retry on the same saved route: the track is blocked for this account or
    /// region, or the requested quality does not exist on Deezer's media endpoints.
    /// </summary>
    public static bool IsConclusiveDeezerUnavailability(string? errorId)
        => errorId is BitrateSelector.ErrorMappedButGeoBlocked
            or BitrateSelector.ErrorMappedButLicenseBlocked
            or BitrateSelector.ErrorMappedButQualityUnavailable
            or BitrateSelector.ErrorMappedButQualityUnavailable360;

    /// <summary>Message-form of the same definitive Deezer answers, for result objects that
    /// only carry text (the error id lives on the thrown DownloadException, not the result).</summary>
    private const string DeezerRegionBlockedMessage = "blocked in the current deezer region";
    private static readonly string[] DeezerQualityRestrictionMessages =
    [
        "cannot stream the requested quality",
        "requested quality is unavailable on deezer",
        "360/atmos quality is unavailable"
    ];

    public static bool IsConclusiveDeezerUnavailabilityMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var text = message.Trim().ToLowerInvariant();
        return text.Contains(DeezerRegionBlockedMessage, StringComparison.Ordinal)
            || DeezerQualityRestrictionMessages.Any(fragment => text.Contains(fragment, StringComparison.Ordinal));
    }

    /// <summary>
    /// A conclusive Deezer answer classifies what it actually proved, and only that: a
    /// quality restriction on this account is below-requested-quality evidence, while a
    /// region or licence block is absence for this account. Either way the answer belongs
    /// to the saved step that produced it - it never by itself decides the whole item.
    /// </summary>
    public static string ClassifyConclusiveDeezerAnswer(string? errorId, string message)
    {
        var isQualityRestriction = errorId is BitrateSelector.ErrorMappedButQualityUnavailable
            or BitrateSelector.ErrorMappedButQualityUnavailable360;
        if (!isQualityRestriction && !string.IsNullOrWhiteSpace(message))
        {
            var text = message.Trim().ToLowerInvariant();
            isQualityRestriction = DeezerQualityRestrictionMessages.Any(fragment =>
                text.Contains(fragment, StringComparison.Ordinal));
        }
        return isQualityRestriction ? QualityBelowRequested : Unavailable;
    }

    /// <summary>
    /// The plan steps that were enabled in the item's saved selection. A null snapshot
    /// means no saved selection override exists, so every step was enabled.
    /// </summary>
    public static IReadOnlyList<FallbackPlanStep> EnabledSavedPlanSteps(
        IReadOnlyList<FallbackPlanStep> plan,
        QueueSourceSettingsSnapshot? snapshot)
        => EnabledSavedPlanSteps(plan, snapshot, false, null, null);

    public static IReadOnlyList<FallbackPlanStep> EnabledSavedPlanSteps(
        IReadOnlyList<FallbackPlanStep> plan,
        QueueSourceSettingsSnapshot? snapshot,
        bool multiQualityAtmosSecondary,
        string? contentType,
        string? qualityBucket)
    {
        if (plan.Count == 0 || snapshot is null)
        {
            return plan;
        }

        var settings = snapshot.ApplyTo(new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings());
        return plan.Where(step => DownloadSourceOrder.IsSavedStepEligible(
                settings, step.Engine, step.Quality, multiQualityAtmosSecondary, contentType, qualityBucket))
            .ToList();
    }

    /// <summary>
    ///     One evidence rule for "this track is genuinely unavailable": every plan step that
    ///     was enabled in the item's saved selection must have a last outcome that conclusively
    ///     proves absence (confirmed missing recording, or confirmed below the requested
    ///     quality). A disabled step's inconclusive outcome is not doubt about the enabled
    ///     steps' evidence, and an enabled step without any outcome, with a completed outcome,
    ///     or with a timeout/identity/unknown-quality answer keeps the item recoverable.
    /// </summary>
    public static bool IsPlanUnavailable(IReadOnlyList<FallbackPlanStep> plan, IReadOnlyList<FallbackAttempt> history)
        => IsPlanUnavailable(plan, history, null, currentGeneration: null);

    public static bool IsPlanUnavailable(
        IReadOnlyList<FallbackPlanStep> plan,
        IReadOnlyList<FallbackAttempt> history,
        QueueSourceSettingsSnapshot? snapshot)
        => IsPlanUnavailable(plan, history, snapshot, currentGeneration: null);

    /// <summary>
    /// One evidence rule for "this track is genuinely unavailable", judged from the retry
    /// generation being executed: every enabled saved step must have a current-generation
    /// attempt that conclusively proves absence. Terminal answers of a finished generation
    /// are diagnostic history - they can never mark a retried item unavailable from stale
    /// evidence, and a null generation judges the whole history (the legacy view).
    /// </summary>
    public static bool IsPlanUnavailable(
        IReadOnlyList<FallbackPlanStep> plan,
        IReadOnlyList<FallbackAttempt> history,
        QueueSourceSettingsSnapshot? snapshot,
        int? currentGeneration)
        => IsPlanUnavailable(plan, history, snapshot, currentGeneration, false, null, null);

    public static bool IsPlanUnavailable(
        IReadOnlyList<FallbackPlanStep> plan,
        IReadOnlyList<FallbackAttempt> history,
        QueueSourceSettingsSnapshot? snapshot,
        int? currentGeneration,
        bool multiQualityAtmosSecondary,
        string? contentType,
        string? qualityBucket)
    {
        if (!HasUsablePlanEvidence(plan, history))
        {
            return false;
        }

        var enabledSteps = EnabledSavedPlanSteps(
            plan, snapshot, multiQualityAtmosSecondary, contentType, qualityBucket);
        if (enabledSteps.Count == 0)
        {
            return false;
        }

        return enabledSteps.All(step =>
        {
            var outcome = CurrentGenerationAttempts(history, currentGeneration)
                .LastOrDefault(attempt => string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase));
            return outcome is not null && outcome.Status is "failed" or "skipped" or "rejected"
                && IsConclusiveAbsenceClass(outcome.ErrorClass);
        });
    }

    /// <summary>
    /// Everything both alternative-release entry points (queued resolution and acquisition
    /// exhaustion) must agree on before one alternate-edition search may be dispatched.
    /// </summary>
    public sealed record AlternativeReleaseAuthorization(
        bool FallbackSearchEnabled,
        IReadOnlyList<FallbackPlanStep> Plan,
        IReadOnlyList<FallbackAttempt> History,
        QueueSourceSettingsSnapshot? Snapshot,
        int CurrentGeneration,
        bool MultiQualityAtmosSecondary,
        string? ContentType,
        string? QualityBucket,
        bool MetadataRecoveryComplete,
        int RetryAttemptCount,
        int MaxRetries,
        bool SeedAlreadyConsumed,
        /// <summary>
        /// Whether the shared identity-recovery prerequisites apply. The deferred Atmos path
        /// keeps its pre-existing authorization behavior; the primary path is strict.
        /// </summary>
        bool RequireIdentityRecovery = true);

    /// <summary>
    /// The single authorization rule for alternative-release (Fallback Search) discovery.
    /// All of these must hold: the LIVE switch is enabled (read at call time, so disabling it
    /// takes effect before any dispatch), no seed was already consumed for this permitted
    /// stage, the bounded metadata identity-recovery stage completed, the configured retry
    /// budget permits that stage, and the applicable original plan is conclusively exhausted
    /// in the current generation. Operational failures, timeouts, rate limits, session
    /// problems, cancellation, ambiguous 404s and partial/unanswered lookups never satisfy
    /// the last condition - retry count alone never authorizes a search.
    /// </summary>
    public static bool IsAlternativeReleaseSearchAuthorized(AlternativeReleaseAuthorization authorization)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        return authorization.FallbackSearchEnabled
               && !authorization.SeedAlreadyConsumed
               && (!authorization.RequireIdentityRecovery
                   || (authorization.MetadataRecoveryComplete
                       && RetryBudgetPermitsAlternativeReleaseSearch(
                           authorization.CurrentGeneration,
                           authorization.RetryAttemptCount,
                           authorization.MaxRetries)))
               && IsPlanUnavailable(
                   authorization.Plan,
                   authorization.History,
                   authorization.Snapshot,
                   authorization.CurrentGeneration,
                   authorization.MultiQualityAtmosSecondary,
                   authorization.ContentType,
                   authorization.QualityBucket);
    }

    /// <summary>
    /// The alternative-release stage is the second retry stage: retry 1 runs metadata
    /// recovery, retry 2 may search an alternative release. It never exceeds the user's
    /// configured budget, and a generation without a consumed attempt is not a stage.
    /// </summary>
    public static bool RetryBudgetPermitsAlternativeReleaseSearch(
        int retryGeneration,
        int retryAttemptCount,
        int maxRetries)
        => maxRetries > 0
           && retryGeneration >= 2
           && retryAttemptCount >= 1
           && retryAttemptCount <= maxRetries;

    private static bool HasUsablePlanEvidence(
        IReadOnlyList<FallbackPlanStep> plan,
        IReadOnlyList<FallbackAttempt> history)
        => plan.Count > 0
           && !history.Any(attempt => attempt is null)
           && !plan.Any(step => step is null || string.IsNullOrWhiteSpace(step.StepId))
           && plan.Select(step => step.StepId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == plan.Count;

    /// <summary>
    /// Attempts of the generation being judged. A null generation is the whole-history
    /// legacy view used for diagnostics.
    /// </summary>
    public static IEnumerable<FallbackAttempt> CurrentGenerationAttempts(
        IReadOnlyList<FallbackAttempt> history,
        int? currentGeneration)
        => currentGeneration is null
            ? history
            : history.Where(attempt => attempt.Generation == currentGeneration.Value);

    public static void AttachProviderErrorContract(Exception exception, string body)
    {
        var contract = ReadProviderErrorContract(body);
        if (contract is not null) exception.Data[ErrorContractKey] = contract;
    }

    /// <summary>Structured  evidence attached to this exception or one of its children.</summary>
    public static ErrorContract? GetErrorContract(Exception? exception)
    {
        if (exception is null) return null;
        if (exception.Data[ErrorContractKey] is ErrorContract direct) return direct;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                var found = GetErrorContract(inner);
                if (found is not null) return found;
            }
        }
        return GetErrorContract(exception.InnerException);
    }

    private static ErrorContract? ReadProviderErrorContract(string message)
    {
        var start = message.IndexOf('{');
        var end = message.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(message[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("retryable", out var retryable)
                || retryable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !doc.RootElement.TryGetProperty("retry_mode", out var mode) || mode.ValueKind != JsonValueKind.String)
                return null;
            return SignedSessionCoordinator.ParseContract(message[start..(end + 1)]);
        }
        catch (JsonException) { return null; }
    }

    public static TimeSpan? MinimumRetryDelay(Exception exception)
    {
        // A native Retry-After instant takes precedence over prose parsing and class defaults.
        var retryAfterUtc = GetRetryAfterUtc(exception);
        if (retryAfterUtc.HasValue)
        {
            var native = retryAfterUtc.Value - DateTimeOffset.UtcNow;
            if (native > TimeSpan.Zero)
            {
                return native;
            }
        }
        var seconds = GetAdvertisedRetrySeconds(exception);
        foreach (var child in GetExceptionChildren(exception))
        {
            var delay = MinimumRetryDelay(child);
            if (delay.HasValue) seconds = Math.Max(seconds, (int)delay.Value.TotalSeconds);
        }
        // Same default cooldown used by the public provider registries when no server delay is supplied.
        return ResolveDefaultRetryDelay(seconds, exception);
    }

    private static int GetAdvertisedRetrySeconds(Exception exception)
    {
        var seconds = 0;
        if (exception is SessionRateLimitException rate)
        {
            seconds = rate.RetryAfterSeconds ?? 0;
        }

        var contract = exception.Data[ErrorContractKey] as ErrorContract
            ?? ReadProviderErrorContract(exception.Message);
        seconds = Math.Max(seconds, contract?.RetryAfterSeconds ?? 0);
        var match = Regex.Match(exception.Message, @"retry[\s_-]*after(?:[\s_-]*seconds)?\s*[:=]?\s*(\d+)",
            RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
        if (match.Success && int.TryParse(match.Groups[1].Value, out var advertised))
        {
            seconds = Math.Max(seconds, advertised);
        }

        return seconds;
    }

    private static TimeSpan? ResolveDefaultRetryDelay(int seconds, Exception exception)
    {
        if (seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        // Transient/timeout provider failures carry no advertised instant, but spacing the
        // durable retry by the configured 3-second floor replays the whole fallback plan
        // against a provider that just failed. Hold the retry for one bounded probe
        // interval (aligned with the provider-registry transient cooldown) instead.
        return Classify(exception) switch
        {
            ProviderRateLimited => TimeSpan.FromMinutes(15),
            ProviderTransient or ProviderTimeout => TimeSpan.FromMinutes(1),
            _ => null
        };
    }

    public static bool IsRecoverableProviderFailure(Exception exception)
        => DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception)
           || (exception is AggregateException aggregate
               && aggregate.Flatten().InnerExceptions.Count > 0
               && aggregate.Flatten().InnerExceptions.All(
                   DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable));

    public static string Classify(Exception exception)
        => exception is AggregateException aggregate
            ? ClassifyAggregate(aggregate)
            : ClassifySingle(exception);

    private static string ClassifyAggregate(AggregateException aggregate)
    {
        var failures = aggregate.Flatten().InnerExceptions;
        var classes = failures.Select(Classify).ToList();
        // These are anonymous public-catalog requests, not signed download-session requests.
        // A rejected catalog app/edge request cannot establish that the user's session
        // expired - for Qobuz and Amazon alike. The whole aggregate keeps its catalogue
        // attribution only when every inner failure is itself a raw HTTP rejection of the
        // anonymous request (401/403) with no richer provider contract behind it; any
        // richer authentication evidence still classifies through the branches below.
        if (aggregate.Message.Contains(CatalogLookupFailedMessage, StringComparison.OrdinalIgnoreCase)
            && failures.Count > 0 && failures.All(failure => failure is HttpRequestException
                { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }))
            return CatalogLookupFailed;
        var prioritizedClass = AggregateFailurePriority.FirstOrDefault(classes.Contains);
        if (prioritizedClass is not null)
        {
            return prioritizedClass;
        }

        if (aggregate.Message.Contains(CatalogLookupFailedMessage, StringComparison.OrdinalIgnoreCase))
        {
            return classes.Count > 0 && classes.All(static value => value == AuthenticationRequired)
                ? AuthenticationRequired
                : CatalogLookupFailed;
        }

        return classes.FirstOrDefault(static value => !IsTerminalErrorClass(value))
            ?? classes.FirstOrDefault() ?? DownloadFailed;
    }

    private static string ClassifySingle(Exception exception)
    {
        // Compatibility with persisted/legacy acquisition wrappers: generic manifest prose
        // must not hide a typed timeout or local parser failure. Do not unwrap custom
        // domain exceptions or HTTP failures carrying their own status/contract.
        if (exception.GetType() == typeof(InvalidOperationException)
            && exception.InnerException is { } wrapped
            && (wrapped is TimeoutException or RegexMatchTimeoutException
                || wrapped.GetType() == typeof(InvalidOperationException)))
        {
            return Classify(wrapped);
        }
        if (exception.InnerException is HttpRequestException httpFailure)
        {
            var cause = Classify(httpFailure);
            return exception.Message.Contains(CatalogLookupFailedMessage, StringComparison.OrdinalIgnoreCase)
                && cause is ProviderTransient or DownloadFailed or ProviderManifestUnavailable
                    ? CatalogLookupFailed
                    : cause;
        }
        var message = exception.Message ?? string.Empty;
        var normalized = message.Trim().ToLowerInvariant();
        var earlyClassification = ClassifyEarlyFailure(exception, normalized);
        if (earlyClassification is not null)
        {
            return earlyClassification;
        }

        var providerError = exception.Data[ErrorContractKey] as ErrorContract
            ?? ReadProviderErrorContract(message);
        var absenceClassification = ClassifyProviderAbsence(exception, normalized, providerError);
        if (absenceClassification is not null)
        {
            return absenceClassification;
        }

        return ClassifyIdentityFailure(normalized)
            ?? ClassifyTransportFailure(exception, normalized)
            ?? DownloadFailed;
    }

    private static string? ClassifyEarlyFailure(Exception exception, string normalized)
    {
        // Keep internal parser attribution. A local regex budget expiring while parsing a
        // manifest is not an upstream provider timeout and never proves recording absence.
        if (exception is RegexMatchTimeoutException)
        {
            return InternalParserFailure;
        }

        if (exception is TimeoutException
            || exception is TaskCanceledException
            || normalized.Contains("timed out", StringComparison.Ordinal)
            || normalized.Contains("timeout", StringComparison.Ordinal))
        {
            return ProviderTimeout;
        }

        if (normalized.Contains("429", StringComparison.Ordinal)
            || normalized.Contains("rate limit", StringComparison.Ordinal)
            || normalized.Contains("rate_limited", StringComparison.Ordinal)
            || normalized.Contains("rate-limit", StringComparison.Ordinal)
            || normalized.Contains("too many requests", StringComparison.Ordinal))
        {
            return ProviderRateLimited;
        }

        if (normalized.Contains("interactive challenge", StringComparison.Ordinal)
            || normalized.Contains("verification requires", StringComparison.Ordinal)
            || normalized.Contains("public download verification", StringComparison.Ordinal)
            || normalized.Contains("session bootstrap", StringComparison.Ordinal)
            || normalized.Contains("session exchange", StringComparison.Ordinal))
        {
            return ProviderVerificationRequired;
        }

        // A catalogue lookup is an anonymous request, not the user's signed download session.
        // A 401/403 there is an operational catalogue failure and must never be recorded as a
        // user verification/authentication verdict for the step.
        if (normalized.Contains(CatalogLookupFailedMessage, StringComparison.Ordinal)
            && !normalized.Contains("session", StringComparison.Ordinal))
        {
            return CatalogLookupFailed;
        }

        if (exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
            || normalized.Contains("http 401", StringComparison.Ordinal)
            || normalized.Contains("http 403", StringComparison.Ordinal)
            || normalized.Contains("authentication required", StringComparison.Ordinal)
            || normalized.Contains("metadata session could not be initialized", StringComparison.Ordinal))
        {
            return AuthenticationRequired;
        }

        return null;
    }

    private static string? ClassifyProviderAbsence(
        Exception exception,
        string normalized,
        ErrorContract? providerError)
    {
        var absenceStatus = exception is HttpRequestException
            { StatusCode: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone or System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity }
            || normalized.Contains("http 404", StringComparison.Ordinal)
            || normalized.Contains("http 410", StringComparison.Ordinal)
            || normalized.Contains("http 409", StringComparison.Ordinal)
            || normalized.Contains("http 422", StringComparison.Ordinal);
        if (!absenceStatus || providerError is not { Retryable: false, RetryMode: "none" })
        {
            return null;
        }

        return providerError.Code switch
        {
            "TRACK_NOT_FOUND" or "TRACK_UNAVAILABLE" or "TRACK_NOT_AVAILABLE" => Unavailable,
            "QUALITY_UNAVAILABLE" => QualityBelowRequested,
            _ => null
        };
    }

    private static string? ClassifyIdentityFailure(string normalized)
    {
        if (normalized.Contains("public download session is invalid", StringComparison.Ordinal)
            || normalized.Contains("download verification session", StringComparison.Ordinal))
        {
            return ProviderVerificationRequired;
        }

        if (normalized.Contains(CatalogLookupFailedMessage, StringComparison.Ordinal))
        {
            return CatalogLookupFailed;
        }

        if (normalized.Contains("identity_unresolved", StringComparison.Ordinal))
        {
            return IdentityUnresolved;
        }

        // A completed search whose catalogue simply carries nothing for this recording is a
        // conclusive scoped absence answer for the saved step that ran it.
        if (normalized.Contains("completed_empty_search", StringComparison.Ordinal))
        {
            return Unavailable;
        }

        if (normalized.Contains("quality_below_requested", StringComparison.Ordinal))
        {
            return QualityBelowRequested;
        }

        return normalized.Contains("provider_quality_unknown", StringComparison.Ordinal)
            ? ProviderQualityUnknown
            : null;
    }

    private static string? ClassifyTransportFailure(Exception exception, string normalized)
    {
        if (normalized.Contains("manifest", StringComparison.Ordinal)
            || normalized.Contains("empty response", StringComparison.Ordinal)
            || normalized.Contains("no data", StringComparison.Ordinal)
            || normalized.Contains("preview asset", StringComparison.Ordinal))
        {
            return ProviderManifestUnavailable;
        }

        if (exception is HttpRequestException
            || normalized.Contains("http 500", StringComparison.Ordinal)
            || normalized.Contains("http 502", StringComparison.Ordinal)
            || normalized.Contains("http 503", StringComparison.Ordinal)
            || normalized.Contains("http 504", StringComparison.Ordinal)
            || normalized.Contains("service unavailable", StringComparison.Ordinal)
            || normalized.Contains("upstream fetch failed", StringComparison.Ordinal)
            || normalized.Contains("provider failure", StringComparison.Ordinal)
            || normalized.Contains("provider failed", StringComparison.Ordinal)
            || normalized.Contains("provider unavailable", StringComparison.Ordinal)
            || normalized.Contains("provider is cooling down", StringComparison.Ordinal)
            || normalized.Contains("no download provider is currently available", StringComparison.Ordinal)
            || normalized.Contains("no qobuz public download provider is currently available", StringComparison.Ordinal))
        {
            return ProviderTransient;
        }

        if (normalized.Contains("stream failed", StringComparison.Ordinal)
            || normalized.Contains("download stream", StringComparison.Ordinal))
        {
            return DownloadStreamFailed;
        }

        if (normalized.Contains("not configured", StringComparison.Ordinal))
        {
            return NotConfigured;
        }

        if (normalized.Contains("authentication required", StringComparison.Ordinal)
            || normalized.Contains("not authenticated", StringComparison.Ordinal)
            || normalized.Contains("missing credentials", StringComparison.Ordinal))
        {
            return AuthenticationRequired;
        }

        return null;
    }

    public static bool IsTerminal(FallbackAttempt attempt)
    {
        if (string.Equals(attempt.Status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(attempt.Status, "tagged", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsTerminalErrorClass(attempt.ErrorClass);
    }

    public static bool IsTerminalErrorClass(string? errorClass)
        => (errorClass ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            CatalogLookupFailed => false,
            // Lookup/identity misses are not failures: they are a non-answer that must keep
            // every remaining saved step and every later retry available.
            IdentityUnresolved => false,
            Unresolved => false,
            ProviderQualityUnknown => false,
            CatalogQualityBelowRequested => true,
            QualityBelowRequested => true,
            DeliveredIdentityMismatch => true,
            SameEngineBlocked => true,
            Unsupported => true,
            Unavailable => true,
            NotConfigured => true,
            AuthenticationRequired => true,
            ProviderTimeout => false,
            ProviderRateLimited => false,
            ProviderVerificationRequired => false,
            ProviderManifestUnavailable => false,
            InternalParserFailure => false,
            ProviderTransient => false,
            DownloadStreamFailed => false,
            DownloadFailed => false,
            "timeout" => false,
            _ => false
        };
}
