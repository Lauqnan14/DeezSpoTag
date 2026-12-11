using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Public API health alerts are relevant only while the public route is both verified and
/// actually the selected download route for that platform. A still-valid public session must
/// not produce offline/recovery alerts for a source the download ladder does not use, or for
/// Deezer when the saved private login is the route in use.
/// </summary>
public sealed class PublicApiNotificationEligibilityTest
{
    [Fact]
    public async Task SelectedSourceWithVerifiedSessionAndNoPrivateDeezerLoginIsEligible()
    {
        var eligibility = Create(peek: true, selected: ["amazon", "deezer"], privateDeezerLogin: false);

        Assert.True(await eligibility.IsEligibleAsync("amazon", CancellationToken.None));
        Assert.True(await eligibility.IsEligibleAsync("deezer", CancellationToken.None));
        Assert.True(await eligibility.IsEligibleAsync(" AMAZON ", CancellationToken.None));
    }

    [Fact]
    public async Task SourceOutsideSelectedDownloadModeIsIneligibleEvenWithVerifiedPublicSession()
    {
        var eligibility = Create(peek: true, selected: ["deezer"], privateDeezerLogin: false);

        Assert.True(await eligibility.IsEligibleAsync("deezer", CancellationToken.None));
        Assert.False(await eligibility.IsEligibleAsync("qobuz", CancellationToken.None));
        Assert.False(await eligibility.IsEligibleAsync("tidal", CancellationToken.None));
        Assert.False(await eligibility.IsEligibleAsync("amazon", CancellationToken.None));
    }

    [Fact]
    public async Task PrivateDeezerLoginSuppressesPublicAlertsEvenWithStillValidPublicSession()
    {
        var eligibility = Create(peek: true, selected: ["deezer", "qobuz"], privateDeezerLogin: true);

        Assert.False(await eligibility.IsEligibleAsync("deezer", CancellationToken.None));
        Assert.True(await eligibility.IsEligibleAsync("qobuz", CancellationToken.None));
    }

    [Fact]
    public async Task UnverifiedPublicSessionIsIneligible()
    {
        var eligibility = Create(peek: false, selected: ["tidal"], privateDeezerLogin: false);

        Assert.False(await eligibility.IsEligibleAsync("tidal", CancellationToken.None));
    }

    [Fact]
    public async Task PeekFailureFailsClosed()
    {
        var eligibility = new PublicApiNotificationEligibility(
            peekUsableSession: (_, _) => throw new InvalidOperationException("fixture"),
            selectedSourceSlugs: () => ["amazon"]);

        Assert.False(await eligibility.IsEligibleAsync("amazon", CancellationToken.None));
    }

    [Fact]
    public void ContainerCanConstructEligibilityFromRegisteredServices()
    {
        // Program.cs registers the helper with AddSingleton<T>() and relies on the
        // container picking the service constructor (not the delegate constructor used
        // by these unit tests).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance));
        services.AddSingleton<DeezSpoTagSettingsService>(_ => null!);
        services.AddSingleton<ILoginStorageService>(new StubLoginStorage());
        services.AddSingleton<PublicApiNotificationEligibility>();

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<PublicApiNotificationEligibility>());
    }

    [Fact]
    public void ProgramWiringUsesModeAwareEligibilityForStoreAndAllProviderRegistries()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var program = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Program.cs"));

        Assert.Contains("PublicApiNotificationEligibility", program, StringComparison.Ordinal);
        Assert.DoesNotContain("PeekUsableSessionAsync", program, StringComparison.Ordinal);
        Assert.Contains("EnsurePendingConfirmationsAsync", program, StringComparison.Ordinal);
    }

    private static PublicApiNotificationEligibility Create(
        bool peek, string[] selected, bool privateDeezerLogin)
        => new(
            peekUsableSession: (_, _) => Task.FromResult(peek),
            selectedSourceSlugs: () => selected,
            hasPrivateDeezerLogin: _ => Task.FromResult(privateDeezerLogin));

    private sealed class StubLoginStorage : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(null);
        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }
}
