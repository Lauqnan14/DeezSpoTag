namespace DeezSpoTag.Services.Download.Fallback;

using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Soulseek;

public sealed record FallbackPlanStep(
    string StepId,
    string Engine,
    string? Quality,
    IReadOnlyList<string> RequiredInputs,
    string ResolutionStrategy);

public sealed record FallbackAttempt(
    string StepId,
    string Status,
    string ErrorClass,
    string Detail,
    /// <summary>
    /// The retry generation this attempt belongs to. Attempt diagnostics are preserved
    /// across retries; only attempts from the current generation decide a walk's outcome,
    /// so a terminal attempt from a finished generation can neither suppress a retried
    /// walk nor mark the item unavailable from stale evidence. Legacy payloads default
    /// to zero, matching payloads that have never been retried.
    /// </summary>
    int Generation = 0,
    /// <summary>
    /// Per-route evidence that produced this attempt. Additive: legacy attempts have null
    /// evidence and never acquire a diagnosis from older generations.
    /// </summary>
    IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? LookupEvidence = null,
    /// <summary>
    /// Where the failure happened: catalog/identity lookup or audio acquisition. Additive and
    /// null for legacy attempts, which keep their conservative historical interpretation.
    /// </summary>
    string? FailureStage = null,
    /// <summary>
    /// The validated AUDIO identity actually used by an acquisition attempt. Never an artwork,
    /// lyrics or other presentation-only id; null for lookup attempts and legacy history.
    /// </summary>
    string? ValidatedIdentity = null,
    /// <summary>Upstream HTTP status of a recorded provider failure, when one was observed.</summary>
    int? HttpStatusCode = null,
    /// <summary>Sanitized provider error contract of a recorded failure, when one was supplied.</summary>
    string? ProviderContract = null,
    /// <summary>
    /// Provider-supplied earliest retry instant for this attempt, when one was observed. This is
    /// scheduling evidence only; it does not by itself prove that no request was dispatched.
    /// </summary>
    DateTimeOffset? RetryAfterUtc = null,
    /// <summary>
    /// True when this attempt stopped at a local provider cooldown before any HTTP request was
    /// dispatched. Such an attempt is deferral-waiting, not a consumed acquisition failure.
    /// </summary>
    bool DeferredBeforeRequest = false);

public static class DownloadExecutionPlan
{
    public static List<FallbackPlanStep> FromEncodedSources(IEnumerable<string> sources)
        => sources
            .Select(DownloadSourceOrder.DecodeAutoSource)
            .Where(static step => !string.IsNullOrWhiteSpace(step.Source))
            .Select((step, index) => new FallbackPlanStep(
                $"step-{index}",
                step.Source,
                step.Quality,
                Array.Empty<string>(),
                "direct_url"))
            .ToList();

    public static List<FallbackPlanStep> Read(JsonObject payload)
    {
        var node = payload["FallbackPlan"] ?? payload["fallbackPlan"];
        if (node is not JsonArray)
        {
            return [];
        }

        try
        {
            return node.Deserialize<List<FallbackPlanStep>>() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static List<FallbackPlanStep> NormalizeForRequest(
        IEnumerable<FallbackPlanStep> plan,
        string? contentType,
        string? quality)
    {
        var atmosRequest = IsAtmosRequest(contentType, quality);
        // Filtering keeps every stored StepId exactly as it was persisted: attempt history
        // is attributed by these IDs, so a renumbered plan would silently detach a step
        // from its own recorded outcomes. The plan's order still governs execution.
        return plan
            .Where(step => IsAtmosStep(step.Engine, step.Quality) == atmosRequest)
            .ToList();
    }

    public static bool NormalizePersistedRetryPlan(
        JsonObject payload,
        out List<FallbackPlanStep> plan)
    {
        var storedPlan = Read(payload);
        var contentType = ReadString(payload, "ContentType", "contentType");
        var quality = ReadString(payload, "Quality", "quality");
        plan = NormalizeForRequest(storedPlan, contentType, quality);
        if (plan.Count == 0 || PlansMatch(storedPlan, plan))
        {
            return false;
        }

        var firstStep = plan[0];
        payload["FallbackPlan"] = JsonSerializer.SerializeToNode(plan);
        payload.Remove("fallbackPlan");
        payload["Engine"] = firstStep.Engine;
        payload["SourceService"] = firstStep.Engine;
        payload["Quality"] = firstStep.Quality ?? string.Empty;
        payload["AutoIndex"] = 0;
        payload["ResolvedAutoIndex"] = 0;
        payload["ResolvedEngine"] = string.Empty;
        payload["ResolvedQuality"] = string.Empty;
        payload["ResolvedSourceUrl"] = string.Empty;
        payload["ResolutionStatus"] = "pending";
        payload["ResolutionError"] = string.Empty;
        return true;
    }

    /// <summary>
    ///     Refreshes a persisted retry plan from the current live settings for an item in a
    ///     reprocessable state (failed, unavailable, unresolved, or cancelled being manually
    ///     retried). The saved plan's first step anchors the original request (engine and
    ///     quality); the enabled engines and qualities are then re-resolved from live
    ///     settings, so a platform the user has since enabled is included and one they have
    ///     since disabled is dropped — the same rebuild a fresh enqueue performs. The source
    ///     settings snapshot is recaptured from live settings and the retry generation is
    ///     bumped, so evidence recorded against the old plan can neither block a step of the
    ///     new plan nor mark the item unavailable from stale evidence. Acquired-audio
    ///     (finalization) retries, pinned manual Soulseek selections, and non-music plans
    ///     keep their saved plan untouched.
    /// </summary>
    public static List<FallbackPlanStep> RefreshPersistedRetryPlan(
        JsonObject payload,
        DeezSpoTagSettings settings,
        bool preserveAcquiredAudio,
        out bool refreshed)
    {
        refreshed = false;
        NormalizePersistedRetryPlan(payload, out var savedPlan);
        if (savedPlan.Count == 0 || settings == null)
        {
            return savedPlan;
        }

        if (preserveAcquiredAudio
            || SoulseekPinnedCandidatePolicy.IsManualSelection(payload)
            || IsNonMusicPlan(payload, savedPlan))
        {
            return savedPlan;
        }

        var anchor = savedPlan[0];
        var anchorQuality = anchor.Quality;
        var contentType = ReadString(payload, "ContentType", "contentType");
        var atmos = IsAtmosRequest(contentType, ReadString(payload, "Quality", "quality"));
        if (atmos && string.IsNullOrWhiteSpace(anchorQuality))
        {
            anchorQuality = "ATMOS";
        }

        var service = settings.Service?.Trim().ToLowerInvariant();
        List<string> rebuiltSources;
        var secondaryMarker = payload["MultiQualityAtmosSecondary"] ?? payload["multiQualityAtmosSecondary"];
        var secondaryAtmos = atmos
            && secondaryMarker is JsonValue marker
            && marker.TryGetValue<bool>(out var marked) && marked
            && string.Equals(ReadString(payload, "QualityBucket", "qualityBucket"), "atmos", StringComparison.OrdinalIgnoreCase)
            && QueueSourceSettingsSnapshot.ReadFromPayload(payload)?.HasValues == true;
        if (secondaryAtmos)
        {
            rebuiltSources = DownloadSourceOrder.ResolveMultiQualitySecondaryAtmosSources(
                settings, settings.MultiQuality?.AtmosEngine);
        }
        else if (atmos
            || string.Equals(service, "auto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(service, "custom", StringComparison.OrdinalIgnoreCase))
        {
            rebuiltSources = DownloadSourceOrder.ResolveQualityAutoSources(
                settings, includeDeezer: true, targetQuality: anchorQuality);
        }
        else if (!settings.FallbackBitrate)
        {
            rebuiltSources = DownloadSourceOrder.ResolveEngineQualitySources(
                settings, anchor.Engine, anchorQuality, strict: true);
        }
        else
        {
            var autoSources = DownloadSourceOrder.ResolveQualityAutoSources(
                settings, includeDeezer: true, targetQuality: anchorQuality);
            rebuiltSources = DownloadSourceOrder.ResolveFallbackPlanSources(
                settings, autoSources, anchor.Engine, anchorQuality, strict: false, includeDeezer: true);
        }

        var rebuiltPlan = FromEncodedSources(
            DownloadSourceOrder.CollapseAutoSourcesByService(rebuiltSources));
        if (rebuiltPlan.Count == 0)
        {
            if (secondaryAtmos)
            {
                // No selected provider remains enabled. Remove the executable old plan so
                // both manual and scheduled retries stop instead of replaying stale permission.
                payload["FallbackPlan"] = new JsonArray();
                payload.Remove("fallbackPlan");
                payload["SourceSettingsSnapshot"] = JsonSerializer.SerializeToNode(
                    QueueSourceSettingsSnapshot.Capture(settings));
                payload.Remove("sourceSettingsSnapshot");
                payload["RetryGeneration"] = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload) + 1;
                payload.Remove("retryGeneration");
                refreshed = true;
                return rebuiltPlan;
            }

            return savedPlan;
        }

        var firstStep = rebuiltPlan[0];
        payload["FallbackPlan"] = JsonSerializer.SerializeToNode(rebuiltPlan);
        payload.Remove("fallbackPlan");
        payload["SourceSettingsSnapshot"] = JsonSerializer.SerializeToNode(
            QueueSourceSettingsSnapshot.Capture(settings));
        payload.Remove("sourceSettingsSnapshot");
        payload["Engine"] = firstStep.Engine;
        payload.Remove("engine");
        payload["SourceService"] = firstStep.Engine;
        payload.Remove("sourceService");
        payload["Quality"] = firstStep.Quality ?? string.Empty;
        payload.Remove("quality");
        payload["AutoIndex"] = 0;
        payload.Remove("autoIndex");
        payload["ResolvedAutoIndex"] = 0;
        payload.Remove("resolvedAutoIndex");
        payload["ResolvedEngine"] = string.Empty;
        payload.Remove("resolvedEngine");
        payload["ResolvedQuality"] = string.Empty;
        payload.Remove("resolvedQuality");
        payload["ResolvedSourceUrl"] = string.Empty;
        payload.Remove("resolvedSourceUrl");
        payload["ResolutionStatus"] = "pending";
        payload.Remove("resolutionStatus");
        payload["ResolutionError"] = string.Empty;
        payload.Remove("resolutionError");
        if (payload.ContainsKey("Bitrate") || payload.ContainsKey("bitrate"))
        {
            // The Deezer processor derives its bitrate from the payload bitrate before the
            // quality, so a stale bitrate from the old plan must not survive the refresh.
            payload["Bitrate"] = 0;
            payload.Remove("bitrate");
        }

        var currentGeneration = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        payload["RetryGeneration"] = currentGeneration + 1;
        payload.Remove("retryGeneration");
        refreshed = true;
        return rebuiltPlan;
    }

    private static bool IsNonMusicPlan(JsonObject payload, List<FallbackPlanStep> plan)
    {
        var contentType = ReadString(payload, "ContentType", "contentType")?.Trim().ToLowerInvariant();
        if (contentType is "podcast" or "video")
        {
            return true;
        }

        var collectionType = ReadString(payload, "CollectionType", "collectionType")?.Trim().ToLowerInvariant();
        if (string.Equals(collectionType, "episode", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return plan.Any(step =>
            string.Equals(step.Quality?.Trim(), "podcast", StringComparison.OrdinalIgnoreCase)
            || string.Equals(step.Quality?.Trim(), "video", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAtmosRequest(string? contentType, string? quality)
    {
        var normalizedContentType = contentType?.Trim();
        if (string.Equals(normalizedContentType, "atmos", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(normalizedContentType, "stereo", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsAtmosQuality(quality);
    }

    private static bool IsAtmosStep(string? engine, string? quality)
    {
        var normalizedEngine = engine?.Trim();
        var normalizedQuality = quality?.Trim();
        var isAppleAtmos = string.Equals(normalizedEngine, "apple", StringComparison.OrdinalIgnoreCase)
            && string.Equals(normalizedQuality, "ATMOS", StringComparison.OrdinalIgnoreCase);
        var isPartnerAtmos = (string.Equals(normalizedEngine, "tidal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedEngine, "amazon", StringComparison.OrdinalIgnoreCase))
            && string.Equals(normalizedQuality, "DOLBY_ATMOS", StringComparison.OrdinalIgnoreCase);
        return isAppleAtmos || isPartnerAtmos;
    }

    private static bool IsAtmosQuality(string? quality)
        => string.Equals(quality?.Trim(), "ATMOS", StringComparison.OrdinalIgnoreCase)
           || string.Equals(quality?.Trim(), "DOLBY_ATMOS", StringComparison.OrdinalIgnoreCase);

    private static string? ReadString(JsonObject payload, string canonicalName, string legacyName)
        => payload[canonicalName]?.GetValue<string>()
           ?? payload[legacyName]?.GetValue<string>();

    private static bool PlansMatch(
        List<FallbackPlanStep> stored,
        List<FallbackPlanStep> normalized)
    {
        if (stored.Count != normalized.Count)
        {
            return false;
        }

        for (var index = 0; index < stored.Count; index++)
        {
            if (!string.Equals(stored[index].StepId, normalized[index].StepId, StringComparison.Ordinal)
                || !string.Equals(stored[index].Engine, normalized[index].Engine, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(stored[index].Quality, normalized[index].Quality, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
