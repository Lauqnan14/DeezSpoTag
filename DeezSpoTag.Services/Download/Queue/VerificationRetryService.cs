using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Queue;

/// <summary>
/// Recovers failed public-API downloads after verification. Eligibility survives failed attempts;
/// each verification can release a file once, and late failures are handled by the existing sweep.
/// </summary>
public sealed class VerificationRetryService
{
    /// <summary>Distinguishes a clean zero-release sweep from a sweep that failed mid-recovery.</summary>
    public sealed record RecoveryOutcome(int Released, bool Failed);

    private readonly SemaphoreSlim _releaseGate = new(1, 1);
    private readonly DownloadQueueRepository _queueRepository;
    private readonly PublicApiSessionVerificationStore _verificationStore;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IActivityLogWriter _activityLog;
    private readonly ILogger<VerificationRetryService> _logger;

    private bool HasCompletedInitialSweep()
        => _settingsService.LoadSettings().VerificationRetryInitialSweepCompleted;

    private void MarkInitialSweepCompleted()
    {
        lock (_settingsService)
        {
            var settings = _settingsService.LoadSettings();
            if (settings.VerificationRetryInitialSweepCompleted)
            {
                return;
            }

            settings.VerificationRetryInitialSweepCompleted = true;
            _settingsService.SaveSettings(settings);
        }
    }

    public VerificationRetryService(
        DownloadQueueRepository queueRepository,
        PublicApiSessionVerificationStore verificationStore,
        DeezSpoTagSettingsService settingsService,
        IActivityLogWriter activityLog,
        ILogger<VerificationRetryService> logger)
    {
        _queueRepository = queueRepository;
        _verificationStore = verificationStore;
        _settingsService = settingsService;
        _activityLog = activityLog;
        _logger = logger;
    }

    // The flag means eligible for verification recovery, including outages after a past
    // verification. It is written centrally on enqueue and cleared only on success/cancellation.
    public static IReadOnlyList<string> GetPublicApiSources(DownloadQueueItem item)
    {
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (PublicApiSessionVerificationStore.TryNormalizeSlug(item.Engine, out var engine)) sources.Add(engine);
        try
        {
            if (JsonNode.Parse(item.PayloadJson ?? "{}") is JsonObject payload)
                foreach (var step in DownloadExecutionPlan.Read(payload))
                    if (PublicApiSessionVerificationStore.TryNormalizeSlug(step.Engine, out var source)) sources.Add(source);
        }
        catch (System.Text.Json.JsonException) { /* A public engine still identifies an invalid legacy payload. */ }
        return sources.ToArray();
    }

    /// <summary>
    /// Whether the item's saved route (engine or any saved plan/identity step, in either casing)
    /// actually mentions one of the freshly verified public providers. Parsing is intentionally
    /// tolerant: legacy and loosely shaped saved plans must not fail closed into an unrelated
    /// provider's verification being treated as relevant.
    /// </summary>
    private static bool MentionsProvider(DownloadQueueItem item, IReadOnlyCollection<string> providers)
    {
        if (PublicApiSessionVerificationStore.TryNormalizeSlug(item.Engine, out var engine)
            && providers.Contains(engine, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            if (JsonNode.Parse(item.PayloadJson ?? "{}") is not JsonObject payload)
            {
                return false;
            }

            foreach (var key in new[] { "FallbackPlan", "fallbackPlan", "sources", "PublicApiSources", "DownloadEngineOrder" })
            {
                if (payload[key] is not JsonArray array) continue;
                foreach (var node in array)
                {
                    var text = node is JsonObject obj
                        ? (obj["Engine"] ?? obj["engine"] ?? obj["Source"] ?? obj["source"])?.ToString()
                        : node?.ToString();
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (PublicApiSessionVerificationStore.TryNormalizeSlug(text, out var source)
                        && providers.Contains(source, StringComparer.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException) { /* A missing/invalid plan cannot establish relevance. */ }

        return false;
    }

    /// <summary>
    /// The relevance rule for a failed row's verified-provider release: the saved route must
    /// mention one of the verified providers, and a Deezer-engine row additionally needs typed
    /// Zarz verification evidence (a pure personal Deezer/ARL failure is never released by a
    /// public Deezer verification). Used for verification releases and revalidated on the
    /// accepted snapshot at release time.
    /// </summary>
    internal static bool IsRelevantToVerifiedProviders(DownloadQueueItem item, IReadOnlyCollection<string> providers)
    {
        if (providers.Contains("deezer", StringComparer.OrdinalIgnoreCase)
            && PublicApiSessionVerificationStore.TryNormalizeSlug(item.Engine, out var engineSlug)
            && string.Equals(engineSlug, "deezer", StringComparison.Ordinal)
            && !HasVerificationRequiredEvidence(item, providers))
        {
            return false;
        }

        return MentionsProvider(item, providers);
    }

    public Task<int> OnSessionVerifiedAsync(string slug, Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        CancellationToken cancellationToken = default)
        => OnSessionsVerifiedAsync(new[] { slug }, releaseItemAsync, cancellationToken);

    public async Task<int> OnSessionsVerifiedAsync(IEnumerable<string> slugs,
        Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        CancellationToken cancellationToken = default)
        => (await OnSessionsVerifiedDetailedAsync(slugs, releaseItemAsync, cancellationToken)
            .ConfigureAwait(false)).Released;

    public async Task<RecoveryOutcome> OnSessionsVerifiedDetailedAsync(IEnumerable<string> slugs,
        Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        CancellationToken cancellationToken = default)
    {
        var providers = slugs.Where(slug => PublicApiSessionVerificationStore.TryNormalizeSlug(slug, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (providers.Length == 0) return new RecoveryOutcome(0, false);
        await _releaseGate.WaitAsync(cancellationToken);
        try
        {
            var verifiedAt = DateTimeOffset.UtcNow;
            foreach (var provider in providers) _verificationStore.RecordVerified(provider, verifiedAt);
            return await ReleaseFailedAsync(verifiedAt, providers, releaseItemAsync, initialSweep: !HasCompletedInitialSweep(), cancellationToken);
        }
        finally { _releaseGate.Release(); }
    }

    public async Task<int> RecoverPendingAsync(Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        CancellationToken cancellationToken = default)
        => (await RecoverPendingDetailedAsync(releaseItemAsync, cancellationToken)
            .ConfigureAwait(false)).Released;

    public async Task<RecoveryOutcome> RecoverPendingDetailedAsync(Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        CancellationToken cancellationToken = default)
    {
        await _releaseGate.WaitAsync(cancellationToken);
        try
        {
            // No "latest verification across all providers" shortcut: each public provider has
            // its own epoch, and an item is eligible only for a provider actually in its saved
            // plan. Verifying Amazon must not reopen a Tidal-only item. Released rows re-enter
            // with a fresh pass budget and keep their queued position, so pass ordering alone
            // decides when they run.
            var released = 0;
            var releaseFailed = false;
            foreach (var provider in PublicApiSessionVerificationStore.PublicApiSlugs)
            {
                var verifiedAt = _verificationStore.GetLastVerifiedAtUtc(provider);
                if (!verifiedAt.HasValue) continue;
                var outcome = await ReleaseFailedAsync(verifiedAt.Value, new[] { provider }, releaseItemAsync,
                    initialSweep: false, cancellationToken);
                released += outcome.Released;
                releaseFailed |= outcome.Failed;
            }

            return new RecoveryOutcome(released, releaseFailed);
        }
        finally { _releaseGate.Release(); }
    }

    /// <summary>
    /// Exhaust-the-queue gate removed with the retry-waiting lifecycle: verification-driven
    /// releases re-enter with a fresh pass budget and keep their queued position, so pass
    /// ordering alone decides when they run and no release gate is needed.
    /// </summary>
    private async Task<RecoveryOutcome> ReleaseFailedAsync(DateTimeOffset verifiedAt, IReadOnlyCollection<string> relevantProviders,
        Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        bool initialSweep, CancellationToken cancellationToken)
    {
        var failedItems = await _queueRepository.GetFailedForVerificationRetryAsync(!initialSweep, verifiedAt, cancellationToken);
        var candidates = failedItems.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var released = 0;
        var releaseFailed = false;
        foreach (var uuid in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ShouldReleaseItemAsync(uuid, relevantProviders, initialSweep, cancellationToken))
            {
                continue;
            }

            var (accepted, error) = await TryReleaseItemAsync(uuid, verifiedAt, relevantProviders, releaseItemAsync, cancellationToken);
            if (accepted) released++;
            if (error is not null) releaseFailed = true;
        }
        if (initialSweep && failedItems.Count > 0 && released == failedItems.Count) MarkInitialSweepCompleted();
        if (released > 0) _activityLog.Info($"Verification retry released {released} item(s).");
        if (releaseFailed) _activityLog.Warn("Verification retry sweep completed with release failures; a later sweep will resume from the persisted verification epoch.");
        return new RecoveryOutcome(released, releaseFailed);
    }

    private async Task<bool> ShouldReleaseItemAsync(
        string uuid,
        IReadOnlyCollection<string> relevantProviders,
        bool initialSweep,
        CancellationToken cancellationToken)
    {
        var item = await _queueRepository.GetByUuidAsync(uuid, cancellationToken);
        if (item is null || IsFinalizationOnlyFailure(item)) return false;

        // Deezer rows are only released by a Deezer verification when the row carries
        // typed verification evidence from the Zarz route; pure ARL failures must not be
        // released by an unrelated public-API verification.
        if (relevantProviders.Contains("deezer", StringComparer.OrdinalIgnoreCase)
            && PublicApiSessionVerificationStore.TryNormalizeSlug(item.Engine, out var engineSlug)
            && string.Equals(engineSlug, "deezer", StringComparison.Ordinal)
            && !HasVerificationRequiredEvidence(item, relevantProviders))
        {
            return false;
        }

        if (initialSweep) return true;

        // Failed rows keep the existing relevance compatibility behavior.
        return MentionsProvider(item, relevantProviders);
    }

    /// <summary>
    /// A row whose audio is already acquired and whose failure is a conversion/finalization stage
    /// needs explicit finalization recovery, not a verification budget from a provider that merely
    /// appears in its saved plan. This is typed payload evidence, not error-string matching.
    /// </summary>
    internal static bool IsFinalizationOnlyFailure(DownloadQueueItem item)
    {
        try
        {
            if (JsonNode.Parse(item.PayloadJson ?? "{}") is not JsonObject payload) return false;
            var acquired = payload["AudioAcquired"]?.GetValue<bool?>()
                ?? payload["audioAcquired"]?.GetValue<bool?>() ?? false;
            var path = payload["AcquiredAudioPath"]?.GetValue<string>()
                ?? payload["acquiredAudioPath"]?.GetValue<string>() ?? string.Empty;
            var stage = payload["FinalizationStage"]?.GetValue<string>()
                ?? payload["finalizationStage"]?.GetValue<string>() ?? string.Empty;
            return acquired && !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(stage);
        }
        catch (JsonException) { return false; }
    }

    internal static bool HasVerificationRequiredEvidence(DownloadQueueItem item, IReadOnlyCollection<string> providers)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
        var generation = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        List<FallbackAttempt> history;
        try
        {
            history = (payload["FallbackHistory"] ?? payload["fallbackHistory"])
                ?.Deserialize<List<FallbackAttempt>>() ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        var plan = DownloadExecutionPlan.Read(payload).ToDictionary(
            step => step.StepId, StringComparer.OrdinalIgnoreCase);
        foreach (var attempt in FallbackFailureClassifier.CurrentGenerationAttempts(history, generation))
        {
            if (attempt.ErrorClass != FallbackFailureClassifier.ProviderVerificationRequired) continue;
            plan.TryGetValue(attempt.StepId, out var step);
            var engine = step?.Engine ?? item.Engine;
            if (PublicApiSessionVerificationStore.TryNormalizeSlug(engine, out var slug)
                && providers.Contains(slug, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private async Task<(bool Accepted, Exception? Error)> TryReleaseItemAsync(
        string uuid,
        DateTimeOffset verifiedAt,
        IReadOnlyCollection<string> relevantProviders,
        Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> releaseItemAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            // The callback consumes the epoch in the same guarded transition that requeues the
            // row, carrying the exact verified-provider context that made the row eligible.
            return (await releaseItemAsync(uuid, verifiedAt, relevantProviders, cancellationToken), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "Verification recovery failed for {QueueUuid}.", DeezSpoTag.Core.Security.LogSanitizer.OneLine(uuid));
            }
            return (false, ex);
        }
    }
}
