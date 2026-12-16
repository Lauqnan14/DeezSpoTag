using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Deezer;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeezSpoTag.Tests;

[CollectionDefinition(nameof(EngineFallbackSearchActivationCollection), DisableParallelization = true)]
public sealed class EngineFallbackSearchActivationCollection
{
}

[Collection(nameof(EngineFallbackSearchActivationCollection))]
public sealed class EngineFallbackSearchActivationTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "deezspotag-fallback-di-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");

    public EngineFallbackSearchActivationTest()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(_root, "config"));
    }

    [Fact]
    public async Task AddDownloadEngine_ActivatesFallbackSearchWithTypedDeezerResolver()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}"
            })
            .Build());
        services.AddSingleton<DeezerApiService>();
        services.AddDownloadEngine();
        services.AddSingleton<IDeezerFallbackTrackResolver>(new StubDeezerResolver());

        using var provider = services.BuildServiceProvider();
        var coordinator = provider.GetRequiredService<EngineFallbackCoordinator>();
        var search = provider.GetRequiredService<EngineFallbackSearchService>();
        Assert.NotNull(coordinator);

        var result = await search.ResolveAsync(new EngineFallbackSearchRequest(
            Engine: "deezer",
            SourceUrl: string.Empty,
            SpotifyId: string.Empty,
            AppleId: string.Empty,
            QobuzId: string.Empty,
            TidalId: string.Empty,
            AmazonId: string.Empty,
            Isrc: null,
            Title: "Song",
            Artist: "Artist",
            Album: "Album",
            DurationMs: 200000,
            DeezerId: string.Empty,
            Quality: "flac",
            ContentType: "stereo",
            Storefront: "us",
            Language: "en-US",
            MediaUserToken: null,
            UserCountry: "US",
            FallbackSearchEnabled: true), CancellationToken.None);

        Assert.Equal(EngineLookupStatus.Resolved, result.Status);
        Assert.Equal("https://www.deezer.com/track/987654321", result.ResolvedUrl);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _previousConfigDir);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private sealed class StubDeezerResolver : IDeezerFallbackTrackResolver
    {
        public Task<ApiTrack?> ResolveTrackByMetadataAsync(
            string title,
            string artist,
            string? album,
            int? durationMs,
            CancellationToken cancellationToken)
            => Task.FromResult<ApiTrack?>(new ApiTrack
            {
                Id = "987654321",
                Title = title,
                Isrc = string.Empty,
                Duration = 200,
                Artist = new ApiArtist { Name = artist },
                Album = new ApiAlbum { Title = album ?? string.Empty }
            });

        public Task<IReadOnlyList<ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
            string title,
            string artist,
            string? album,
            int? durationMs,
            CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ApiTrack>>([]);
    }
}
