using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Shared.Models;

public interface INotificationSink
{
    ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default);

    ValueTask ResolveAsync(
        string dedupeKey,
        bool manuallyResolved,
        string? recoveryTitle = null,
        string? recoveryBody = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Raises one durable summary instead of the individual outbound messages for the
    /// named incidents. In-app records for those incidents stay in the sidebar.
    /// </summary>
    ValueTask RaiseGroupedAsync(
        NotificationRaiseContext context,
        IReadOnlyList<string> incidentKeys,
        CancellationToken cancellationToken = default)
        => RaiseAsync(context, cancellationToken);

    /// <summary>Announces the findings encountered in one completed Enhancement batch.</summary>
    ValueTask RaiseGenreBatchAsync(
        string jobId,
        int batchNumber,
        int batchCount,
        IReadOnlyList<string> signatures,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <summary>
    /// Schedules one bounded provider health confirmation for when a suspected outage has lasted
    /// long enough to be announced, or when a recovery candidate has been stable long enough to
    /// be confirmed. Implementations must coalesce duplicate schedules for the same
    /// platform/provider/due. Hosts without a durable notification pump ignore this.
    /// </summary>
    ValueTask ScheduleProviderOutageConfirmationAsync(
        string platform,
        string providerId,
        DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

public sealed class NotificationPersistenceException()
    : Exception("The notification could not be durably accepted.");

public static class NotificationProducerExtensions
{
    public static async ValueTask TryRaiseAsync(this INotificationSink sink, NotificationRaiseContext context, ILogger logger)
    {
        try { await sink.RaiseAsync(context).ConfigureAwait(false); }
        catch (NotificationPersistenceException) { logger.LogWarning("Could not persist a notification for this operation."); }
    }

    public static async ValueTask TryResolveAsync(this INotificationSink sink, ILogger logger, string key, bool manuallyResolved,
        string? recoveryTitle = null, string? recoveryBody = null)
    {
        try { await sink.ResolveAsync(key, manuallyResolved, recoveryTitle, recoveryBody).ConfigureAwait(false); }
        catch (NotificationPersistenceException) { logger.LogWarning("Could not persist a notification resolution for this operation."); }
    }
}

public sealed record NotificationRaiseContext(string Kind, string Title, string Body)
{
    /// <summary>Keep the sidebar record but leave outbound delivery to a grouped summary.</summary>
    public bool SuppressOutbound { get; init; }

    /// <summary>Library-wide Enhancement runs are announced per batch, not at run completion.</summary>
    public bool SuppressGenreRecap { get; init; }

    public string Severity { get; init; } = "Info";
    public string? DedupeKey { get; init; }
    public string? EntityType { get; init; }
    public string? EntityId { get; init; }
    public string? Link { get; init; }

    /// <summary>
    /// Structured public API platform slug (amazon, tidal, qobuz, deezer) for provider health
    /// alerts, so session-eligibility gating never has to infer identity from display text.
    /// </summary>
    public string? Platform { get; init; }
}

public sealed class NullNotificationSink : INotificationSink
{
    public static readonly NullNotificationSink Instance = new();

    public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    public ValueTask ResolveAsync(
        string dedupeKey,
        bool manuallyResolved,
        string? recoveryTitle = null,
        string? recoveryBody = null,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}
