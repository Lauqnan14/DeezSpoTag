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
    public string Severity { get; init; } = "Info";
    public string? DedupeKey { get; init; }
    public string? EntityType { get; init; }
    public string? EntityId { get; init; }
    public string? Link { get; init; }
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
