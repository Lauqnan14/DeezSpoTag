using DeezSpoTag.Services.Download.Shared;

namespace DeezSpoTag.Services.Download.Fallback;

internal static class FallbackAttemptRecorder
{
    internal sealed record FallbackAttemptContext(
        EngineQueueItemBase Payload,
        string Status,
        string ErrorClass,
        string Detail)
    {
        public IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? LookupEvidence { get; init; }
        public string? FailureStage { get; init; }
        public string? ValidatedIdentity { get; init; }
        public int? HttpStatusCode { get; init; }
        public string? ProviderContract { get; init; }
        public DateTimeOffset? RetryAfterUtc { get; init; }
        public bool DeferredBeforeRequest { get; init; }
    }

    public static void RecordCurrent(FallbackAttemptContext context)
    {
        // The current executing step is the plan row the item's AutoIndex points at, and its
        // persisted StepId is the attribution key; a positional rebuild would detach the
        // attempt from its step after any plan filtering.
        var payload = context.Payload;
        var status = context.Status;
        var errorClass = context.ErrorClass;
        var detail = context.Detail;
        var failureStage = context.FailureStage;
        var validatedIdentity = context.ValidatedIdentity;
        var autoIndex = Math.Max(0, payload.AutoIndex);
        var stepId = autoIndex < payload.FallbackPlan.Count
            && !string.IsNullOrWhiteSpace(payload.FallbackPlan[autoIndex].StepId)
                ? payload.FallbackPlan[autoIndex].StepId
                : $"step-{autoIndex}";
        if (payload.FallbackHistory.Any(attempt =>
                string.Equals(attempt.StepId, stepId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.Status, status, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.ErrorClass, errorClass, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.Detail, detail, StringComparison.Ordinal)
                && attempt.Generation == payload.RetryGeneration
                && string.Equals(attempt.FailureStage, failureStage, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.ValidatedIdentity, validatedIdentity, StringComparison.OrdinalIgnoreCase)
                && attempt.RetryAfterUtc == context.RetryAfterUtc
                && attempt.DeferredBeforeRequest == context.DeferredBeforeRequest))
        {
            return;
        }

        payload.FallbackHistory.Add(new FallbackAttempt(
            stepId, status, errorClass, detail, payload.RetryGeneration, context.LookupEvidence,
            failureStage, validatedIdentity, context.HttpStatusCode, context.ProviderContract,
            context.RetryAfterUtc, context.DeferredBeforeRequest));
    }
}
