namespace DeezSpoTag.Integrations.Deezer;

public sealed record DeezerPublicProvider(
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

public interface IDeezerPublicProviderRegistry
{
    Task<IReadOnlyList<DeezerPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<DeezerPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken);
    Task<DeezerPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken);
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

public sealed record DeezerPublicProviderDefinition(
    string Id,
    string DisplayName,
    string Kind,
    string Endpoint,
    string? HealthEndpoint,
    string? HealthServiceKey,
    bool RequiresVerification = false);

public static class DeezerPublicProviderDefaults
{
    public const string SignedProviderKind = "zarz-v2";

    public static readonly IReadOnlyList<DeezerPublicProviderDefinition> Providers =
    [
        new(
            "zarz-api",
            "zarz",
            SignedProviderKind,
            "https://api.zarz.moe/v2/dl/dzr",
            "https://api.zarz.moe/v1/health",
            "deezer",
            RequiresVerification: true)
    ];
}
