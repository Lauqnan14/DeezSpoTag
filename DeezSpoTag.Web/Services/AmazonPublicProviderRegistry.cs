using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using Microsoft.AspNetCore.DataProtection;

namespace DeezSpoTag.Web.Services;

public sealed class AmazonPublicProviderRegistry : PublicProviderRegistryBase<AmazonPublicProvider>, IAmazonPublicProviderRegistry
{
    private static readonly IReadOnlyList<PublicProviderRegistryDefinition> Definitions =
        AmazonPublicProviderDefaults.Providers.Select(static definition => new PublicProviderRegistryDefinition
        {
            Id = definition.Id,
            DisplayName = definition.DisplayName,
            Kind = definition.Kind,
            Endpoint = definition.Endpoint,
            HealthEndpoint = definition.HealthEndpoint,
            HealthServiceKey = definition.HealthServiceKey,
            RequiresVerification = definition.RequiresVerification
        }).ToArray();

    public AmazonPublicProviderRegistry(
        IWebHostEnvironment environment,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<AmazonPublicProviderRegistry> logger,
        IHttpClientFactory httpClientFactory,
        INotificationSink? notifications = null,
        PublicApiDefinitionCatalog? catalog = null,
        TimeProvider? clock = null,
        Func<string, CancellationToken, Task<bool>>? sessionEligibility = null,
        Func<CancellationToken, Task<ProviderOutageTiming>>? alertTiming = null)
        : base(new PublicProviderRegistryOptions<AmazonPublicProvider>
        {
            Name = "Amazon",
            PlatformSlug = "amazon",
            NotificationKind = "provider_unhealthy",
            RecoveryTitle = NotifyProviderRecoveredTitle,
            FileName = "amazon-public-providers.json",
            ProtectionPurpose = "DeezSpoTag.Amazon.PublicProviders",
            Definitions = Definitions,
            ResolveDefinitions = catalog is null ? null : () => [MapDefinition(catalog.Get("amazon"))],
            MatchByEndpoint = true,
            ResolveCooldown = category => category is ProviderHealthStatus.RateLimited
                or ProviderHealthStatus.Offline or "empty_response"
                ? DateTimeOffset.UtcNow.AddMinutes(15)
                : null,
            ToPublicProvider = provider => new AmazonPublicProvider(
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
                RequiresVerification: catalog?.Get("amazon").RequiresVerification ?? FindDefinition(provider.Id)?.RequiresVerification ?? false)
        }, environment, dataProtectionProvider, logger, httpClientFactory, notifications, clock, sessionEligibility, alertTiming)
    {
    }

    private static string NotifyProviderRecoveredTitle(PublicProviderState provider)
        => $"Amazon provider {provider.DisplayName} is usable again";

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
