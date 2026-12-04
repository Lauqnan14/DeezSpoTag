using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Constants;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Security;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Behavioral coverage for the single shared public-provider registry implementation and for
/// the provider-specific configuration of each of its three consumers.
/// </summary>
public sealed class PublicProviderRegistrySharedTest
{
    [Theory]
    [InlineData("failure")]
    [InlineData("recovery")]
    [InlineData("health")]
    public async Task SlowNotificationDoesNotBlockPersistedProviderReads(string operation)
    {
        var root = NewRoot();
        var sink = new BlockingSink();
        var handler = new QueueHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{}")
        });
        var registry = new AmazonPublicProviderRegistry(Env(root), DataProtection(root),
            NullLogger<AmazonPublicProviderRegistry>.Instance, Factory(handler), sink);
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        Task update = operation switch
        {
            "health" => registry.CheckEnabledProvidersAsync(CancellationToken.None),
            "recovery" => registry.RecordSuccessAsync(id, 1, CancellationToken.None),
            _ => registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None)
        };
        try
        {
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var providers = await registry.GetProvidersAsync(timeout.Token);
            Assert.Equal(id, Assert.Single(providers).Id);
            if (operation == "failure") Assert.NotNull(providers[0].CooldownUntil);
            Assert.False(update.IsCompleted, "the notification is still deliberately blocked");
        }
        finally
        {
            sink.Release.TrySetResult();
            await update;
        }
        Assert.Equal(1, sink.Calls);
    }

    private sealed class BlockingSink : INotificationSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        private async ValueTask WaitAsync()
        {
            Calls++;
            Entered.TrySetResult();
            await Release.Task;
        }
        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => WaitAsync();
        public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default) => WaitAsync();
    }

    [Fact]
    public async Task NotificationsStayOrderedWhileNewHealthStateRemainsReadable()
    {
        var root = NewRoot();
        var sink = new BlockingSink();
        var handler = new QueueHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""") });
        var registry = new AmazonPublicProviderRegistry(Env(root), DataProtection(root),
            NullLogger<AmazonPublicProviderRegistry>.Instance, Factory(handler), sink);
        var first = registry.CheckEnabledProvidersAsync(CancellationToken.None);
        Task? second = null;
        try
        {
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = registry.CheckEnabledProvidersAsync(CancellationToken.None);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (Assert.Single(await registry.GetProvidersAsync(timeout.Token)).Status != "online")
                await Task.Delay(1, timeout.Token);
            Assert.Equal(1, sink.Calls); // recovery cannot overtake the pending outage notification
        }
        finally
        {
            sink.Release.TrySetResult();
            await first;
            if (second is not null) await second;
        }
        Assert.Equal(2, sink.Calls);
    }

    [Fact]
    public async Task Amazon_DefinitionsAreLoadedWithVerificationFlag()
    {
        var root = NewRoot();
        var registry = new AmazonPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<AmazonPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var providers = await registry.GetProvidersAsync(CancellationToken.None);
        Assert.NotEmpty(providers);
        var expected = AmazonPublicProviderDefaults.Providers.Single(provider => provider.Id == providers[0].Id);
        Assert.Equal(expected.DisplayName, providers[0].DisplayName);
        Assert.Equal(expected.Endpoint, providers[0].Endpoint);
        Assert.Equal(expected.RequiresVerification, providers[0].RequiresVerification);
        Assert.All(providers, provider => Assert.Equal("unknown", provider.Status));
    }

    [Fact]
    public async Task Tidal_DefinitionCapabilitiesArePreserved()
    {
        var root = NewRoot();
        var registry = new TidalPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<TidalPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var providers = await registry.GetProvidersAsync(CancellationToken.None);
        var definition = TidalPublicProviderDefaults.Providers.Single(provider => provider.Id == providers[0].Id);
        Assert.Equal(definition.RequiresVerification, providers[0].RequiresVerification);
        Assert.Equal(definition.Capabilities, providers[0].Capabilities);
    }

    [Fact]
    public async Task Qobuz_DefinitionIsDecodedAndMarkedAsVerified()
    {
        var root = NewRoot();
        var registry = new QobuzPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<QobuzPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var providers = await registry.GetProvidersAsync(CancellationToken.None);
        var provider = Assert.Single(providers);
        Assert.Equal("zarz-v2", provider.Id);
        Assert.Equal("https://api.zarz.moe/v2/dl/qbz", provider.Endpoint);
        Assert.Equal("https://api.zarz.moe/v1/health", provider.HealthEndpoint);
        Assert.True(provider.RequiresVerification);
    }

    [Fact]
    public async Task Amazon_SetEnabled_DisablesAndReenablesToUnknown()
    {
        var root = NewRoot();
        var registry = new AmazonPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<AmazonPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        var disabled = await registry.SetEnabledAsync(id, false, CancellationToken.None);
        Assert.NotNull(disabled);
        Assert.False(disabled.Enabled);
        Assert.Equal("disabled", disabled.Status);
        Assert.Null(await registry.SetEnabledAsync("missing", true, CancellationToken.None));
        var enabled = await registry.SetEnabledAsync(id, true, CancellationToken.None);
        Assert.NotNull(enabled);
        Assert.True(enabled.Enabled);
        Assert.Equal("unknown", enabled.Status);
    }

    [Fact]
    public async Task Qobuz_ReenablingPreservesAnOnlineStatus()
    {
        var root = NewRoot();
        var handler = new QueueHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"ok"}""")
        });
        var registry = new QobuzPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<QobuzPublicProviderRegistry>.Instance,
            Factory(handler));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        var checkedProviders = await registry.CheckEnabledProvidersAsync(CancellationToken.None);
        Assert.Equal(ProviderHealthStatus.Online, checkedProviders[0].Status);
        var stillEnabled = await registry.SetEnabledAsync(id, true, CancellationToken.None);
        Assert.NotNull(stillEnabled);
        Assert.Equal(ProviderHealthStatus.Online, stillEnabled.Status);
        Assert.NotNull(await registry.SetEnabledAsync(id, false, CancellationToken.None));
        var reenabled = await registry.SetEnabledAsync(id, true, CancellationToken.None);
        Assert.NotNull(reenabled);
        Assert.Equal("unknown", reenabled.Status);
    }

    [Fact]
    public async Task RecordFailure_RaisesProviderScopedNotification()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var registry = new AmazonPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<AmazonPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()), sink);
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 12, CancellationToken.None);
        var raised = Assert.Single(sink.Raised);
        Assert.Equal("provider_unhealthy", raised.Kind);
        Assert.Equal($"provider_unhealthy:amazon:{id}", raised.DedupeKey);
        Assert.Equal("Warning", raised.Severity);
        Assert.Contains("Amazon provider", raised.Title, StringComparison.Ordinal);
        Assert.Contains("Provider is unavailable.", raised.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordSuccess_ResolvesTheNotification()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var registry = new TidalPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<TidalPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()), sink);
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordSuccessAsync(id, 3, CancellationToken.None);
        var resolved = Assert.Single(sink.Resolved);
        Assert.Equal($"provider_unhealthy:tidal:{id}", resolved.DedupeKey);
        Assert.False(resolved.ManuallyResolved);
        Assert.Contains("back online", resolved.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tidal_TogglingEnabledDoesNotResolveAnOfflineIncident()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var registry = new TidalPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<TidalPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()), sink);
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        Assert.NotNull(await registry.SetEnabledAsync(id, false, CancellationToken.None));
        await registry.RecordSuccessAsync(id, 3, CancellationToken.None);
        Assert.NotNull(await registry.SetEnabledAsync(id, true, CancellationToken.None));
        Assert.Empty(sink.Resolved);
        await registry.RecordSuccessAsync(id, 3, CancellationToken.None);
        Assert.Equal($"provider_unhealthy:tidal:{id}", Assert.Single(sink.Resolved).DedupeKey);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, ProviderHealthStatus.RateLimited, "Provider is rate limited.")]
    [InlineData(HttpStatusCode.InternalServerError, ProviderHealthStatus.Degraded, "Provider is temporarily unavailable.")]
    [InlineData(HttpStatusCode.NotFound, PublicProviderRegistryBase<object>.UnknownStatus, null)]
    public async Task Amazon_HealthCheck_MapsHttpFailuresToStatusAndMessage(
        HttpStatusCode statusCode, string expectedStatus, string expectedMessage)
    {
        var root = NewRoot();
        var handler = new QueueHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(statusCode));
        var registry = new AmazonPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<AmazonPublicProviderRegistry>.Instance,
            Factory(handler));
        var providers = await registry.CheckEnabledProvidersAsync(CancellationToken.None);
        Assert.Equal(expectedStatus, providers[0].Status);
        Assert.Equal(expectedMessage, providers[0].FailureMessage);
        Assert.NotNull(providers[0].LastCheckedAt);
    }

    [Fact]
    public async Task Tidal_HealthCheck_SuccessfulProbeMarksOnline()
    {
        var root = NewRoot();
        var handler = new QueueHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"ok"}""")
        });
        var registry = new TidalPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<TidalPublicProviderRegistry>.Instance,
            Factory(handler));
        var providers = await registry.CheckEnabledProvidersAsync(CancellationToken.None);
        Assert.Equal(ProviderHealthStatus.Online, providers[0].Status);
        Assert.NotNull(providers[0].LastSuccessAt);
        Assert.Null(providers[0].FailureCategory);
    }

    [Fact]
    public async Task Amazon_MatchesOutcomeByEndpointAsWellAsId()
    {
        var root = NewRoot();
        var registry = new AmazonPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<AmazonPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var provider = (await registry.GetProvidersAsync(CancellationToken.None))[0];
        await registry.RecordFailureAsync(provider.Endpoint + "/", ProviderHealthStatus.Offline, 5, CancellationToken.None);
        var stored = (await registry.GetProvidersAsync(CancellationToken.None))[0];
        Assert.Equal(ProviderHealthStatus.Offline, stored.FailureCategory);
    }

    [Fact]
    public async Task Qobuz_DoesNotMatchOutcomeByEndpoint()
    {
        var root = NewRoot();
        var registry = new QobuzPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<QobuzPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var provider = (await registry.GetProvidersAsync(CancellationToken.None))[0];
        await registry.RecordFailureAsync(provider.Endpoint, ProviderHealthStatus.Offline, 5, DateTimeOffset.UtcNow.AddMinutes(3), CancellationToken.None);
        var stored = (await registry.GetProvidersAsync(CancellationToken.None))[0];
        Assert.Null(stored.FailureCategory);
    }

    [Fact]
    public async Task Qobuz_FailureMessagesOverrideSharedDefaults()
    {
        var root = NewRoot();
        var registry = new QobuzPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<QobuzPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordFailureAsync(id, "captcha_required", 5, DateTimeOffset.UtcNow.AddMinutes(3), CancellationToken.None);
        var stored = (await registry.GetProvidersAsync(CancellationToken.None))[0];
        Assert.Equal("Provider requires browser verification.", stored.FailureMessage);
    }

    [Fact]
    public async Task StateSurvivesReloadAndReconcilesUnknownProviders()
    {
        var root = NewRoot();
        var factory = Factory(new QueueHandler());
        var protection = DataProtection(root);
        var registry = new AmazonPublicProviderRegistry(
            Env(root), protection, NullLogger<AmazonPublicProviderRegistry>.Instance, factory);
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Timeout, 9, DateTimeOffset.UtcNow.AddMinutes(15), CancellationToken.None);
        var path = Path.Join(AppDataPaths.GetDataRoot(Env(root)), "autotag", "amazon-public-providers.json");
        Assert.True(ProtectedCredentialFileStore.IsProtectedText(await File.ReadAllTextAsync(path)));
        var reloaded = new AmazonPublicProviderRegistry(
            Env(root), protection, NullLogger<AmazonPublicProviderRegistry>.Instance, factory);
        var stored = (await reloaded.GetProvidersAsync(CancellationToken.None))[0];
        Assert.Equal(ProviderHealthStatus.Timeout, stored.FailureCategory);
        Assert.Equal("Provider check timed out.", stored.FailureMessage);
        Assert.All(await reloaded.GetProvidersAsync(CancellationToken.None), provider =>
            Assert.Contains(AmazonPublicProviderDefaults.Providers, definition => definition.Id == provider.Id));
    }

    [Fact]
    public async Task Qobuz_LegacyUnprotectedFileIsRewrittenOnLoad()
    {
        var root = NewRoot();
        var path = Path.Join(AppDataPaths.GetDataRoot(Env(root)), "autotag", "qobuz-public-providers.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """{"providers":[{"id":"zarz-v2","displayName":"old","kind":"zarz-v2","endpoint":"https://old","enabled":true,"status":"unknown"}]}""");
        var registry = new QobuzPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<QobuzPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()));
        var providers = await registry.GetProvidersAsync(CancellationToken.None);
        Assert.Equal("https://api.zarz.moe/v2/dl/qbz", providers[0].Endpoint);
        Assert.True(ProtectedCredentialFileStore.IsProtectedText(await File.ReadAllTextAsync(path)));
    }

    private static string NewRoot()
    {
        var root = Path.Join(Path.GetTempPath(), "public-registry-shared-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        return root;
    }

    private static StubWebHostEnvironment Env(string root) => new(root);
    private static IDataProtectionProvider DataProtection(string root)
        => DataProtectionProvider.Create(new DirectoryInfo(Path.Join(root, "keys")));
    private static StubFactory Factory(HttpMessageHandler handler) => new(handler);

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        public Queue<HttpResponseMessage> Responses { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class RecordingSink : INotificationSink
    {
        public List<(string Kind, string Title, string Body, string Severity, string? DedupeKey)> Raised { get; } = new();
        public List<(string DedupeKey, bool ManuallyResolved, string? Title)> Resolved { get; } = new();

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
        {
            Raised.Add((context.Kind, context.Title, context.Body, context.Severity, context.DedupeKey));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
        {
            Resolved.Add((dedupeKey, manuallyResolved, recoveryTitle));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public StubWebHostEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = root;
            AppDataRoot = root;
        }
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string EnvironmentName { get; set; } = Microsoft.Extensions.Hosting.Environments.Development;
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string? AppDataRoot { get; }
    }
}
