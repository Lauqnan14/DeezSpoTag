using System.Text;
using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Security;
using Microsoft.AspNetCore.DataProtection;

namespace DeezSpoTag.Web.Services;

public sealed class QobuzPublicProviderRegistry : PublicProviderRegistryBase<QobuzPublicProvider>, IQobuzPublicProviderRegistry
{
    private const string SignedProviderKind = "zarz-v2";
    private static readonly IReadOnlyList<PublicProviderRegistryDefinition> Definitions =
    [
        new()
        {
            Id = "zarz-v2",
            DisplayName = "zarz",
            Kind = SignedProviderKind,
            Endpoint = Decode("aHR0cHM6Ly9hcGkuemFyei5tb2UvdjIvZGwvcWJ6"),
            HealthEndpoint = Decode("aHR0cHM6Ly9hcGkuemFyei5tb2UvdjEvaGVhbHRo"),
            HealthServiceKey = "qobuz"
        }
    ];

    public QobuzPublicProviderRegistry(
        IWebHostEnvironment environment,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<QobuzPublicProviderRegistry> logger,
        IHttpClientFactory httpClientFactory,
        INotificationSink? notifications = null)
        : base(new PublicProviderRegistryOptions<QobuzPublicProvider>
        {
            Name = "Qobuz",
            NotificationKind = "provider_unhealthy",
            RecoveryTitle = NotifyProviderRecoveredTitle,
            FileName = "qobuz-public-providers.json",
            ProtectionPurpose = "DeezSpoTag.Qobuz.PublicProviders",
            Definitions = Definitions,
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
                RequiresVerification: string.Equals(provider.Kind, SignedProviderKind, StringComparison.OrdinalIgnoreCase))
        }, environment, dataProtectionProvider, logger, httpClientFactory, notifications)
    {
    }

    private static string NotifyProviderRecoveredTitle(PublicProviderState provider)
        => $"Qobuz provider {provider.DisplayName} is back online";

    private static string Decode(string encoded) => Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
}
