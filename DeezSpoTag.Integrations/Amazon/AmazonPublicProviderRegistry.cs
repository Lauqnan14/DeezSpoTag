namespace DeezSpoTag.Integrations.Amazon;

public sealed record AmazonPublicProvider(
    string Id,
    string DisplayName,
    string Kind,
    string Endpoint,
    string? HealthEndpoint,
    string? HealthServiceKey,
    bool Enabled,
    string Status,
    DateTimeOffset? LastCheckedAt,
    DateTimeOffset? LastSuccessAt,
    string? FailureCategory,
    string? FailureMessage,
    long? ResponseTimeMs,
    DateTimeOffset? CooldownUntil,
    bool RequiresVerification = false);

public interface IAmazonPublicProviderRegistry
{
    Task<IReadOnlyList<AmazonPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AmazonPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken);
    Task<AmazonPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken);
    Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken);
    Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken);

    /// <summary>Server-advertised deadline overload. Registries override this default.</summary>
    Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
        => RecordFailureAsync(providerId, category, responseTimeMs, cancellationToken);

    /// <summary>Authoritative persisted cooldown gate. Registries override this default.</summary>
    Task<bool> IsCoolingDownAsync(string providerId, CancellationToken cancellationToken)
        => Task.FromResult(false);

    /// <summary>Re-enqueues any persisted confirmation whose durable job never landed. Registries override this default.</summary>
    Task EnsurePendingConfirmationsAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;
}

public sealed record AmazonPublicProviderDefinition(
    string Id,
    string DisplayName,
    string Kind,
    string Endpoint,
    string? HealthEndpoint,
    string? HealthServiceKey,
    bool RequiresVerification = false);

public static class AmazonPublicProviderDefaults
{
    public const string DownloadProviderKind = "download";

    public static readonly IReadOnlyList<AmazonPublicProviderDefinition> Providers =
    [
        new(
            "zarz-api",
            "zarz",
            DownloadProviderKind,
            "https://api.zarz.moe/v2/dl/amazeamazeamaze",
            "https://api.zarz.moe/v2/health",
            null,
            RequiresVerification: true)
    ];
}
