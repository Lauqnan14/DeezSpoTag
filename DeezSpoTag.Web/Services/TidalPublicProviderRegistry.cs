using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using Microsoft.AspNetCore.DataProtection;

namespace DeezSpoTag.Web.Services;

public sealed class TidalPublicProviderRegistry : PublicProviderRegistryBase<TidalPublicProvider>, ITidalPublicProviderRegistry
{
    private static readonly IReadOnlyList<PublicProviderRegistryDefinition> Definitions =
        TidalPublicProviderDefaults.Providers.Select(static definition => new PublicProviderRegistryDefinition
        {
            Id = definition.Id,
            DisplayName = definition.DisplayName,
            Kind = definition.Kind,
            Endpoint = definition.Endpoint,
            HealthEndpoint = definition.HealthEndpoint,
            HealthServiceKey = definition.HealthServiceKey,
            RequiresVerification = definition.RequiresVerification,
            Capabilities = definition.Capabilities
        }).ToArray();

    public TidalPublicProviderRegistry(
        IWebHostEnvironment environment,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<TidalPublicProviderRegistry> logger,
        IHttpClientFactory httpClientFactory,
        INotificationSink? notifications = null,
        PublicApiDefinitionCatalog? catalog = null,
        TimeProvider? clock = null,
        Func<string, CancellationToken, Task<bool>>? sessionEligibility = null,
        Func<CancellationToken, Task<ProviderOutageTiming>>? alertTiming = null)
        : base(new PublicProviderRegistryOptions<TidalPublicProvider>
        {
            Name = "Tidal",
            PlatformSlug = "tidal",
            NotificationKind = "provider_unhealthy",
            RecoveryTitle = NotifyProviderRecoveredTitle,
            FileName = "tidal-public-providers.json",
            ProtectionPurpose = "DeezSpoTag.Tidal.PublicProviders",
            Definitions = Definitions,
            ResolveDefinitions = catalog is null ? null : () => [MapDefinition(catalog.Get("tidal"))],
            MatchByEndpoint = true,
            ResolveCooldown = category => category is ProviderHealthStatus.RateLimited
                or ProviderHealthStatus.Offline or "empty_response"
                ? DateTimeOffset.UtcNow.AddMinutes(15)
                : null,
            ToPublicProvider = provider =>
            {
                var definition = catalog?.Get("tidal") is { } current
                    ? MapDefinition(current)
                    : FindDefinition(provider.Id);
                return new TidalPublicProvider(
                    provider.Id,
                    provider.DisplayName,
                    provider.Kind,
                    provider.Endpoint,
                    provider.HealthEndpoint,
                    provider.HealthServiceKey,
                    provider.Enabled,
                    provider.Enabled ? provider.Status : "disabled",
                    provider.LastCheckedAt,
                    provider.LastSuccessAt,
                    provider.FailureCategory,
                    provider.FailureMessage,
                    provider.ResponseTimeMs,
                    provider.CooldownUntil,
                    RequiresVerification: definition?.RequiresVerification == true,
                    Capabilities: definition?.Capabilities as TidalPublicProviderCapabilities);
            }
        }, environment, dataProtectionProvider, logger, httpClientFactory, notifications, clock, sessionEligibility, alertTiming)
    {
    }

    private static string NotifyProviderRecoveredTitle(PublicProviderState provider)
        => $"Tidal provider {provider.DisplayName} is usable again";

    private static PublicProviderRegistryDefinition MapDefinition(PublicApiDefinition definition) => new()
    {
        Id = definition.ProviderId,
        DisplayName = definition.DisplayName,
        Kind = definition.Kind,
        Endpoint = definition.Endpoint,
        Region = definition.Region,
        HealthEndpoint = definition.HealthEndpoint,
        HealthServiceKey = definition.HealthServiceKey,
        RequiresVerification = definition.RequiresVerification,
        Capabilities = definition.Capabilities
    };

    private static PublicProviderRegistryDefinition? FindDefinition(string id)
        => Definitions.FirstOrDefault(definition => string.Equals(definition.Id, id, StringComparison.OrdinalIgnoreCase));
}
