using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class WatchlistPublicApiReadinessCorrectionTest : IDisposable
{
    private readonly TestConfigRootScope _scope = new(
        Path.Join(Path.GetTempPath(), "watchlist-readiness-" + Path.GetRandomFileName()));

    [Fact]
    public async Task DeezerOnly_WithoutSavedLogin_IsNotReady()
    {
        var service = CreateService("deezer", new StubLoginStorage(null), new StubSoulseek(false));

        var readiness = await service.EvaluateAsync(CancellationToken.None);

        Assert.False(readiness.Usable);
        Assert.Contains("deezer", readiness.UnavailableSources, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeezerOnly_WithSavedLogin_IsReady()
    {
        var login = new LoginData
        {
            User = new UserData { Id = "1", Name = "Listener" },
            Arl = new string('a', 192)
        };
        var service = CreateService("deezer", new StubLoginStorage(login), new StubSoulseek(false));

        Assert.True((await service.EvaluateAsync(CancellationToken.None)).Usable);
    }

    [Fact]
    public async Task SoulseekOnly_UsesItsOwnConnectionState()
    {
        var offline = CreateService("soulseek", new StubLoginStorage(null), new StubSoulseek(false));
        Assert.False((await offline.EvaluateAsync(CancellationToken.None)).Usable);

        var online = CreateService("soulseek", new StubLoginStorage(null), new StubSoulseek(true));
        Assert.True((await online.EvaluateAsync(CancellationToken.None)).Usable);
    }

    private WatchlistPublicApiReadinessService CreateService(
        string forcedSource,
        ILoginStorageService loginStorage,
        ISoulseekConnectionService soulseek)
    {
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.Service = forcedSource;
        settingsService.SaveSettings(settings);
        return new WatchlistPublicApiReadinessService(
            settingsService,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            logger: NullLogger<WatchlistPublicApiReadinessService>.Instance,
            loginStorage: loginStorage,
            soulseek: soulseek);
    }

    public void Dispose() => _scope.Dispose();

    private sealed class StubLoginStorage(LoginData? login) : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult(login);
        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private sealed class StubSoulseek(bool available) : ISoulseekConnectionService
    {
        private readonly SoulseekConnectionStatus _status = new(
            available ? SoulseekConnectionState.Connected : SoulseekConnectionState.Disconnected,
            available ? "Connected" : "Disconnected");

        public Task<SoulseekConnectionStatus> GetStatusAsync(bool force = false, CancellationToken cancellationToken = default)
            => Task.FromResult(_status);

        public Task<SoulseekConnectionStatus> GetEligibilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_status);

        public Task<SoulseekConnectionStatus> EnsureAvailableAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_status);

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(available);

        public void Invalidate()
        {
        }
    }
}
