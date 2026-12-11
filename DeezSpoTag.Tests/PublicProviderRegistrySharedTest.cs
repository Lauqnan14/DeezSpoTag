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
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{}")
        });
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = AmazonRegistry(root, sink, clock, ImmediateTiming(), factory: Factory(handler));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailTwiceAsync()
        {
            await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
            await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
        }

        Task update;
        var expectedCalls = 1;
        switch (operation)
        {
            case "recovery":
                await FailTwiceAsync();
                clock.Advance(TimeSpan.FromMinutes(2));
                sink.BlockNextCall = true;
                update = registry.RecordSuccessAsync(id, 1, CancellationToken.None);
                expectedCalls = 2;
                break;
            case "health":
                await registry.CheckEnabledProvidersAsync(CancellationToken.None);
                sink.BlockNextCall = true;
                update = registry.CheckEnabledProvidersAsync(CancellationToken.None);
                break;
            default:
                sink.BlockNextCall = true;
                update = FailTwiceAsync();
                break;
        }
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
        Assert.Equal(expectedCalls, sink.Calls);
    }

    private sealed class BlockingSink : INotificationSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockNextCall { get; set; }
        public int Calls { get; private set; }
        private async ValueTask WaitAsync()
        {
            Calls++;
            if (!BlockNextCall) return;
            BlockNextCall = false;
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
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""") });
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = AmazonRegistry(root, sink, clock, ImmediateTiming(), factory: Factory(handler));
        await registry.CheckEnabledProvidersAsync(CancellationToken.None);
        sink.BlockNextCall = true;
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

    private static ProviderOutageTiming ImmediateTiming() => new(TimeSpan.Zero, TimeSpan.Zero);

    private static AmazonPublicProviderRegistry AmazonRegistry(
        string root,
        INotificationSink sink,
        ManualClock clock,
        ProviderOutageTiming timing,
        Func<string, CancellationToken, Task<bool>>? eligible = null,
        IHttpClientFactory? factory = null,
        IDataProtectionProvider? protection = null)
        => new(Env(root), protection ?? DataProtection(root),
            NullLogger<AmazonPublicProviderRegistry>.Instance,
            factory ?? Factory(new QueueHandler()), sink,
            clock: clock,
            sessionEligibility: eligible ?? ((_, _) => Task.FromResult(true)),
            alertTiming: _ => Task.FromResult(timing));

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public DateTimeOffset Now => _now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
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
    public async Task RecordFailure_RaisesProviderScopedNotificationAfterConfirmingFailure()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = AmazonRegistry(root, sink, clock, ImmediateTiming());
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 12, CancellationToken.None);
        Assert.Empty(sink.Raised);
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 12, CancellationToken.None);
        var raised = Assert.Single(sink.Raised);
        Assert.Equal("provider_unhealthy", raised.Kind);
        Assert.Equal($"provider_unhealthy:amazon:{id}", raised.DedupeKey);
        Assert.Equal("Warning", raised.Severity);
        Assert.Equal("amazon", raised.Platform);
        Assert.Contains("Amazon provider", raised.Title, StringComparison.Ordinal);
        Assert.Contains("Provider is unavailable.", raised.Body, StringComparison.Ordinal);
        Assert.Empty(sink.Confirmations);
    }

    [Fact]
    public async Task RecordSuccess_ResolvesTheNotification()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = AmazonRegistry(root, sink, clock, ImmediateTiming());
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 3, clock.Now.AddSeconds(30), CancellationToken.None);
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 3, clock.Now.AddSeconds(30), CancellationToken.None);
        Assert.Single(sink.Raised);
        clock.Advance(TimeSpan.FromMinutes(1));
        await registry.RecordSuccessAsync(id, 3, CancellationToken.None);
        var resolved = Assert.Single(sink.Resolved);
        Assert.Equal($"provider_unhealthy:amazon:{id}", resolved.DedupeKey);
        Assert.False(resolved.ManuallyResolved);
        Assert.Contains("usable again", resolved.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tidal_TogglingEnabledDoesNotResolveAnOfflineIncident()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = new TidalPublicProviderRegistry(
            Env(root), DataProtection(root), NullLogger<TidalPublicProviderRegistry>.Instance,
            Factory(new QueueHandler()), sink,
            clock: clock,
            sessionEligibility: (_, _) => Task.FromResult(true),
            alertTiming: _ => Task.FromResult(ImmediateTiming()));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 3, clock.Now.AddSeconds(30), CancellationToken.None);
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 3, clock.Now.AddSeconds(30), CancellationToken.None);
        Assert.Single(sink.Raised);
        Assert.NotNull(await registry.SetEnabledAsync(id, false, CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(1));
        await registry.RecordSuccessAsync(id, 3, CancellationToken.None);
        Assert.NotNull(await registry.SetEnabledAsync(id, true, CancellationToken.None));
        Assert.Empty(sink.Resolved);
        await registry.RecordSuccessAsync(id, 3, CancellationToken.None);
        Assert.Equal($"provider_unhealthy:tidal:{id}", Assert.Single(sink.Resolved).DedupeKey);
    }

    [Fact]
    public async Task BriefOutageIsToleratedSustainedOutageAnnouncesOnceAndRecoveryMustBeStable()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);
        async Task SucceedAsync() => await registry.RecordSuccessAsync(id, 1, CancellationToken.None);

        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        Assert.Empty(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await FailAsync();
        Assert.Single(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await FailAsync();
        Assert.Empty(sink.Resolved);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        var resolved = Assert.Single(sink.Resolved);
        Assert.Contains("usable again", resolved.Title, StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        Assert.Single(sink.Resolved);
        Assert.Equal(
            [start.AddMinutes(5), start.AddMinutes(7), start.AddMinutes(12), start.AddMinutes(14)],
            sink.Confirmations.Select(item => item.DueUtc).ToArray());
    }

    [Fact]
    public async Task UnverifiedSessionSuppressesAlertsAndResetsTheOutageCandidate()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var eligible = false;
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)),
            eligible: (_, _) => Task.FromResult(eligible));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);

        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Empty(sink.Raised);

        eligible = true;
        await FailAsync();
        Assert.Empty(sink.Raised);
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);
    }

    [Fact]
    public async Task UnknownHealthDoesNotMatureAnOutage()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var handler = new QueueHandler();
        handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)),
            factory: Factory(handler));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
            clock.Now.AddSeconds(30), CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(10));
        await registry.CheckEnabledProvidersAsync(CancellationToken.None);
        Assert.Empty(sink.Raised);

        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
            clock.Now.AddSeconds(30), CancellationToken.None);
        Assert.Single(sink.Raised);
    }

    [Fact]
    public async Task OutageEvidenceSurvivesRegistryReloadMidGrace()
    {
        var root = NewRoot();
        var protection = DataProtection(root);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var timing = new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));
        var firstSink = new RecordingSink();
        var first = AmazonRegistry(root, firstSink, clock, timing, protection: protection);
        var id = (await first.GetProvidersAsync(CancellationToken.None))[0].Id;
        await first.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
            clock.Now.AddSeconds(30), CancellationToken.None);

        var secondSink = new RecordingSink();
        var second = AmazonRegistry(root, secondSink, clock, timing, protection: protection);
        clock.Advance(TimeSpan.FromMinutes(6));
        await second.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
            clock.Now.AddSeconds(30), CancellationToken.None);
        Assert.Single(secondSink.Raised);
        Assert.Empty(firstSink.Raised);
    }

    [Fact]
    public async Task DisabledProviderResetsUnannouncedOutageCandidate()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var registry = AmazonRegistry(root, sink, clock, ImmediateTiming());
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1, CancellationToken.None);
        Assert.Empty(sink.Raised);
        Assert.NotNull(await registry.SetEnabledAsync(id, false, CancellationToken.None));
        Assert.NotNull(await registry.SetEnabledAsync(id, true, CancellationToken.None));

        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1, CancellationToken.None);
        Assert.Empty(sink.Raised);
        await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1, CancellationToken.None);
        Assert.Single(sink.Raised);
    }

    [Fact]
    public async Task SustainedOutageSchedulesExactlyOneConfirmationPerCandidate()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);

        await FailAsync();
        var confirmation = Assert.Single(sink.Confirmations);
        Assert.Equal("amazon", confirmation.Platform);
        Assert.Equal(id, confirmation.ProviderId);
        Assert.Equal(start.AddMinutes(5), confirmation.DueUtc);

        clock.Advance(TimeSpan.FromMinutes(1));
        await FailAsync();
        Assert.Single(sink.Confirmations);

        clock.Advance(TimeSpan.FromMinutes(5));
        await FailAsync();
        Assert.Single(sink.Raised);
        Assert.Single(sink.Confirmations);
    }

    [Fact]
    public async Task RecoveryCandidateSchedulesConfirmationDueAfterStabilityPeriod()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);
        async Task SucceedAsync() => await registry.RecordSuccessAsync(id, 1, CancellationToken.None);

        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);
        Assert.Equal(
            [start.AddMinutes(5), start.AddMinutes(9)],
            sink.Confirmations.Select(item => item.DueUtc).ToArray());
        Assert.All(sink.Confirmations, confirmation =>
        {
            Assert.Equal("amazon", confirmation.Platform);
            Assert.Equal(id, confirmation.ProviderId);
        });

        clock.Advance(TimeSpan.FromMinutes(2));
        await SucceedAsync();
        Assert.Single(sink.Resolved);
    }

    [Fact]
    public async Task InterruptedRecoveryClearsCandidateAndRequiresFreshStabilityPeriod()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);
        async Task SucceedAsync() => await registry.RecordSuccessAsync(id, 1, CancellationToken.None);

        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await FailAsync();
        Assert.Empty(sink.Resolved);

        clock.Advance(TimeSpan.FromMinutes(5));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);
        clock.Advance(TimeSpan.FromMinutes(2));
        await SucceedAsync();
        Assert.Single(sink.Resolved);
        Assert.Equal(
            [start.AddMinutes(5), start.AddMinutes(9), start.AddMinutes(15)],
            sink.Confirmations.Select(item => item.DueUtc).ToArray());
    }

    [Fact]
    public async Task EligibilityEndingDuringRecoveryCandidateInvalidatesItWithoutFabricatingRecovery()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var eligible = true;
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)),
            eligible: (_, _) => Task.FromResult(eligible));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);
        async Task SucceedAsync() => await registry.RecordSuccessAsync(id, 1, CancellationToken.None);

        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);

        eligible = false;
        clock.Advance(TimeSpan.FromMinutes(3));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);

        eligible = true;
        await SucceedAsync();
        Assert.Empty(sink.Resolved);
        clock.Advance(TimeSpan.FromMinutes(2));
        await SucceedAsync();
        Assert.Single(sink.Resolved);
        Assert.Equal(
            [start.AddMinutes(5), start.AddMinutes(9), start.AddMinutes(12)],
            sink.Confirmations.Select(item => item.DueUtc).ToArray());
    }

    [Fact]
    public async Task DisablingProviderDuringRecoveryCandidateInvalidatesItWithoutFabricatingRecovery()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);
        async Task SucceedAsync() => await registry.RecordSuccessAsync(id, 1, CancellationToken.None);

        await FailAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);

        clock.Advance(TimeSpan.FromMinutes(1));
        await SucceedAsync();
        Assert.NotNull(await registry.SetEnabledAsync(id, false, CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(5));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);

        Assert.NotNull(await registry.SetEnabledAsync(id, true, CancellationToken.None));
        await SucceedAsync();
        Assert.Empty(sink.Resolved);
        clock.Advance(TimeSpan.FromMinutes(2));
        await SucceedAsync();
        Assert.Single(sink.Resolved);
        Assert.Equal(
            [start.AddMinutes(5), start.AddMinutes(9), start.AddMinutes(14)],
            sink.Confirmations.Select(item => item.DueUtc).ToArray());
    }

    [Fact]
    public async Task FailedConfirmationEnqueueIsRetriedFromPersistedMarker()
    {
        var root = NewRoot();
        var sink = new RecordingSink { FailNextConfirmations = 1 };
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);

        await FailAsync();
        Assert.Equal(1, sink.ConfirmationAttempts);
        Assert.Empty(sink.Confirmations);

        await registry.EnsurePendingConfirmationsAsync(CancellationToken.None);
        var confirmation = Assert.Single(sink.Confirmations);
        Assert.Equal(start.AddMinutes(5), confirmation.DueUtc);
        Assert.Equal(id, confirmation.ProviderId);

        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);
    }

    [Fact]
    public async Task CrashBetweenStateSaveAndEnqueueRecoversOutageAndRecoveryConfirmationsOnRestart()
    {
        var root = NewRoot();
        var protection = DataProtection(root);
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var timing = new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));

        var crashingSink = new RecordingSink { FailNextConfirmations = 99 };
        var first = AmazonRegistry(root, crashingSink, clock, timing, protection: protection);
        var id = (await first.GetProvidersAsync(CancellationToken.None))[0].Id;
        await first.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
            clock.Now.AddSeconds(30), CancellationToken.None);
        Assert.Empty(crashingSink.Confirmations);

        var outageSink = new RecordingSink();
        var second = AmazonRegistry(root, outageSink, clock, timing, protection: protection);
        await second.EnsurePendingConfirmationsAsync(CancellationToken.None);
        Assert.Equal(start.AddMinutes(5), Assert.Single(outageSink.Confirmations).DueUtc);

        clock.Advance(TimeSpan.FromMinutes(6));
        await second.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
            clock.Now.AddSeconds(30), CancellationToken.None);
        Assert.Single(outageSink.Raised);

        outageSink.FailNextConfirmations = 1;
        clock.Advance(TimeSpan.FromMinutes(1));
        await second.RecordSuccessAsync(id, 1, CancellationToken.None);
        Assert.Empty(outageSink.Resolved);

        var recoverySink = new RecordingSink();
        var third = AmazonRegistry(root, recoverySink, clock, timing, protection: protection);
        clock.Advance(TimeSpan.FromMinutes(3));
        await third.EnsurePendingConfirmationsAsync(CancellationToken.None);
        Assert.Equal(start.AddMinutes(9), Assert.Single(recoverySink.Confirmations).DueUtc);

        await third.RecordSuccessAsync(id, 1, CancellationToken.None);
        Assert.Single(recoverySink.Resolved);
    }

    [Fact]
    public async Task ReconcilerResetsCandidateWhenEligibilityHasEnded()
    {
        var root = NewRoot();
        var sink = new RecordingSink();
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var eligible = true;
        var registry = AmazonRegistry(root, sink, clock,
            new ProviderOutageTiming(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)),
            eligible: (_, _) => Task.FromResult(eligible));
        var id = (await registry.GetProvidersAsync(CancellationToken.None))[0].Id;

        async Task FailAsync()
            => await registry.RecordFailureAsync(id, ProviderHealthStatus.Offline, 1,
                clock.Now.AddSeconds(30), CancellationToken.None);

        await FailAsync();
        Assert.Single(sink.Confirmations);

        eligible = false;
        await registry.EnsurePendingConfirmationsAsync(CancellationToken.None);
        Assert.Single(sink.Confirmations);

        eligible = true;
        await registry.EnsurePendingConfirmationsAsync(CancellationToken.None);
        Assert.Single(sink.Confirmations);

        await FailAsync();
        Assert.Empty(sink.Raised);
        Assert.Equal(2, sink.Confirmations.Count);
        Assert.Equal(start.AddMinutes(5), sink.Confirmations[1].DueUtc);

        clock.Advance(TimeSpan.FromMinutes(6));
        await FailAsync();
        Assert.Single(sink.Raised);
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
        public List<(string Kind, string Title, string Body, string Severity, string? DedupeKey, string? Platform)> Raised { get; } = new();
        public List<(string DedupeKey, bool ManuallyResolved, string? Title)> Resolved { get; } = new();
        public List<(string Platform, string ProviderId, DateTimeOffset DueUtc)> Confirmations { get; } = new();
        public int FailNextConfirmations { get; set; }
        public int ConfirmationAttempts { get; private set; }

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
        {
            Raised.Add((context.Kind, context.Title, context.Body, context.Severity, context.DedupeKey, context.Platform));
            return ValueTask.CompletedTask;
        }

        public ValueTask ScheduleProviderOutageConfirmationAsync(
            string platform, string providerId, DateTimeOffset dueUtc, CancellationToken cancellationToken = default)
        {
            ConfirmationAttempts++;
            if (FailNextConfirmations > 0)
            {
                FailNextConfirmations--;
                throw new NotificationPersistenceException();
            }
            Confirmations.Add((platform, providerId, dueUtc));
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
