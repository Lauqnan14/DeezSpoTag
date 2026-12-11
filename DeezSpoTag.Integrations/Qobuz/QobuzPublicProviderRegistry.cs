using System.Text;

namespace DeezSpoTag.Integrations.Qobuz;

public sealed record QobuzPublicProvider(
    string Id,
    string DisplayName,
    string Kind,
    string Endpoint,
    string? Region,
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

public interface IQobuzPublicProviderRegistry
{
    Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken);
    Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken);
    Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken);
    Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken);

    /// <summary>Authoritative persisted cooldown gate. Registries override this default.</summary>
    Task<bool> IsCoolingDownAsync(string providerId, CancellationToken cancellationToken)
        => Task.FromResult(false);

    /// <summary>Re-enqueues any persisted confirmation whose durable job never landed. Registries override this default.</summary>
    Task EnsurePendingConfirmationsAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;
}

public sealed record QobuzPublicProviderDefinition(
    string Id,
    string DisplayName,
    string Kind,
    string Endpoint,
    string? Region,
    string? HealthEndpoint,
    string? HealthServiceKey,
    bool RequiresVerification = false);

public static class QobuzPublicProviderDefaults
{
    public const string SignedProviderKind = "zarz-v2";

    private static readonly (string Id, string DisplayName, string Kind, string EncodedEndpoint, string? EncodedHealthEndpoint, string? HealthServiceKey)[] EncodedProviders =
    [
        ("zarz-v2", "zarz", SignedProviderKind, "aHR0cHM6Ly9hcGkuemFyei5tb2UvdjIvZGwvcWJ6", "aHR0cHM6Ly9hcGkuemFyei5tb2UvdjEvaGVhbHRo", "qobuz")
    ];

    public static IReadOnlyList<QobuzPublicProviderDefinition> Providers { get; } = EncodedProviders
        .Select(static provider => new QobuzPublicProviderDefinition(
            provider.Id,
            provider.DisplayName,
            provider.Kind,
            Decode(provider.EncodedEndpoint),
            null,
            string.IsNullOrWhiteSpace(provider.EncodedHealthEndpoint) ? null : Decode(provider.EncodedHealthEndpoint),
            provider.HealthServiceKey,
            RequiresVerification: true))
        .ToArray();

    private static string Decode(string encoded) => Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
}
