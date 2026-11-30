namespace DeezSpoTag.Services.Download.Fallback;

using System.Text.Json;
using System.Text.Json.Nodes;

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
    string? ProviderContract = null);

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
