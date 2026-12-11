using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Security;
using Microsoft.AspNetCore.DataProtection;

namespace DeezSpoTag.Web.Services;

public sealed class QobuzPublicProviderRegistry : PublicProviderRegistryBase<QobuzPublicProvider>, IQobuzPublicProviderRegistry
{
    private static readonly IReadOnlyList<PublicProviderRegistryDefinition> Definitions =
        QobuzPublicProviderDefaults.Providers.Select(static definition => new PublicProviderRegistryDefinition
        {
            Id = definition.Id,
            DisplayName = definition.DisplayName,
            Kind = definition.Kind,
            Endpoint = definition.Endpoint,
            Region = definition.Region,
            HealthEndpoint = definition.HealthEndpoint,
            HealthServiceKey = definition.HealthServiceKey,
            RequiresVerification = definition.RequiresVerification
        }).ToArray();

    public QobuzPublicProviderRegistry(
        IWebHostEnvironment environment,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<QobuzPublicProviderRegistry> logger,
        IHttpClientFactory httpClientFactory,
        INotificationSink? notifications = null,
        PublicApiDefinitionCatalog? catalog = null,
        TimeProvider? clock = null,
        Func<string, CancellationToken, Task<bool>>? sessionEligibility = null,
        Func<CancellationToken, Task<ProviderOutageTiming>>? alertTiming = null)
        : base(new PublicProviderRegistryOptions<QobuzPublicProvider>
        {
            Name = "Qobuz",
            PlatformSlug = "qobuz",
            NotificationKind = "provider_unhealthy",
            RecoveryTitle = NotifyProviderRecoveredTitle,
            FileName = "qobuz-public-providers.json",
            ProtectionPurpose = "DeezSpoTag.Qobuz.PublicProviders",
            Definitions = Definitions,
            ResolveDefinitions = catalog is null ? null : () => [MapDefinition(catalog.Get("qobuz"))],
            MatchByEndpoint = false,
            PreserveOnlineStatusWhenEnabled = true,
            ReorderByDefinitions = false,
            NeedsRewriteAfterLoadAsync = async (path, cancellationToken) =>
                !ProtectedCredentialFileStore.IsProtectedText(
                    await File.ReadAllTextAsync(path, cancellationToken)),
            FailureStatusOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["captcha_required"] = "captcha_required"
            },
            FailureMessageOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ProviderHealthStatus.RateLimited] = "Provider rate limit reached.",
                ["captcha_required"] = "Provider requires browser verification.",
                ["verification_required"] = "Public download verification is required.",
                ["empty_response"] = "Provider returned no usable stream URL."
            },
            ToPublicProvider = provider => new QobuzPublicProvider(
                provider.Id,
                provider.DisplayName,
                provider.Kind,
                provider.Endpoint,
                provider.Region,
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
                RequiresVerification: catalog?.Get("qobuz").RequiresVerification
                    ?? FindDefinition(provider.Id)?.RequiresVerification ?? false)
        }, environment, dataProtectionProvider, logger, httpClientFactory, notifications, clock, sessionEligibility, alertTiming)
    {
    }

    private static string NotifyProviderRecoveredTitle(PublicProviderState provider)
        => $"Qobuz provider {provider.DisplayName} is usable again";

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
