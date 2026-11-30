using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class SonarDownloadD1RegressionTest
{
    [Fact]
    public async Task ArtworkMetadataLookup_ForwardsCallerCancellation()
    {
        using var client = CreateAuthenticatedClient();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var track = new DeezSpoTag.Core.Models.Track
        {
            Title = "Track",
            MainArtist = new DeezSpoTag.Core.Models.Artist("Artist")
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArtworkFallbackHelper.TryResolvePreferredArtworkTrackIdAsync(
                client,
                track,
                albumConstraint: null,
                NullLogger.Instance,
                cancellation.Token));
    }

    [Fact]
    public async Task SearchFallbackMetadataLookup_ForwardsCallerCancellation()
    {
        using var client = CreateAuthenticatedClient();
        var authenticated = new AuthenticatedDeezerService(
            NullLogger<AuthenticatedDeezerService>.Instance,
            client,
            new UnusedLoginStorage());
        var search = new SearchFallbackService(
            NullLogger<SearchFallbackService>.Instance,
            authenticated);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            search.GetTrackIdFromMetadataAsync("Artist", "Track", "", cancellation.Token));
    }

    private static DeezerClient CreateAuthenticatedClient()
    {
        var session = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance,
            () => new DeezSpoTagSettings { DeezerCountry = "US" },
            () => new EmptySearchHandler());
        var user = new DeezSpoTag.Core.Models.Deezer.DeezerUser
        {
            Id = "1",
            Name = "Listener",
            Country = "US"
        };
        GetRequiredProperty(typeof(DeezerSessionManager), nameof(DeezerSessionManager.CurrentUser))
            .SetValue(session, user);
        GetRequiredProperty(typeof(DeezerSessionManager), nameof(DeezerSessionManager.LoggedIn))
            .SetValue(session, true);
        GetRequiredProperty(typeof(DeezerSessionManager), nameof(DeezerSessionManager.ConnectionState))
            .SetValue(session, DeezerConnectionState.Connected);
        return new DeezerClient(NullLogger<DeezerClient>.Instance, session);
    }

    private static PropertyInfo GetRequiredProperty(Type type, string name)
        => type.GetProperty(name) ?? throw new MissingMemberException(type.FullName, name);

    private sealed class UnusedLoginStorage : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(null);
        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private sealed class EmptySearchHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}")
            });
        }
    }
}
