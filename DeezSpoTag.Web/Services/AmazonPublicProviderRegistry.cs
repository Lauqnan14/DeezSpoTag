using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Amazon;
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
        INotificationSink? notifications = null)
        : base(new PublicProviderRegistryOptions<AmazonPublicProvider>
        {
            Name = "Amazon",
            NotificationKind = "provider_unhealthy",
            RecoveryTitle = NotifyProviderRecoveredTitle,
            FileName = "amazon-public-providers.json",
            ProtectionPurpose = "DeezSpoTag.Amazon.PublicProviders",
            Definitions = Definitions,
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
                RequiresVerification: FindDefinition(provider.Id)?.RequiresVerification == true)
        }, environment, dataProtectionProvider, logger, httpClientFactory, notifications)
    {
    }

    private static string NotifyProviderRecoveredTitle(PublicProviderState provider)
        => $"Amazon provider {provider.DisplayName} is back online";

    private static PublicProviderRegistryDefinition? FindDefinition(string id)
        => Definitions.FirstOrDefault(definition => string.Equals(definition.Id, id, StringComparison.OrdinalIgnoreCase));
}
