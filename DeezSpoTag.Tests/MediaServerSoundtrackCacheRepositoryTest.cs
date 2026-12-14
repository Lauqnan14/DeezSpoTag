using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class MediaServerSoundtrackCacheRepositoryTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;

    public Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-soundtrack-cache-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_tempRoot) && Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task TvShowEpisodes_RoundTripThroughPersistentCache()
    {
        var logger = new CaptureLogger<MediaServerSoundtrackCacheRepository>();
        var environment = new StubWebHostEnvironment(_tempRoot);
        var effectiveDataRoot = AppDataPaths.GetDataRoot(environment);
        var repository = new MediaServerSoundtrackCacheRepository(
            environment,
            logger);

        var cachedBefore = await repository.GetTvShowEpisodesAsync("plex", "tv-lib", "show-1", CancellationToken.None);
        Assert.Null(cachedBefore);

        var response = new MediaServerTvShowEpisodesResponseDto
        {
            ServerType = "plex",
            ServerLabel = "Plex",
            LibraryId = "tv-lib",
            LibraryName = "TV Library",
            ShowId = "show-1",
            ShowTitle = "Sample Show",
            ShowImageUrl = "https://example.com/show.jpg",
            SelectedSeasonId = null,
            TotalEpisodes = 2,
            Seasons = new List<MediaServerTvShowSeasonDto>
            {
                new()
                {
                    SeasonId = "season-1",
                    Title = "Season 1",
                    SeasonNumber = 1,
                    ImageUrl = "https://example.com/season-1.jpg",
                    EpisodeCount = 1
                },
                new()
                {
                    SeasonId = "season-2",
                    Title = "Season 2",
                    SeasonNumber = 2,
                    ImageUrl = "https://example.com/season-2.jpg",
                    EpisodeCount = 1
                }
            },
            Episodes = new List<MediaServerTvShowEpisodeDto>
            {
                new()
                {
                    EpisodeId = "episode-1",
                    SeasonId = "season-1",
                    SeasonTitle = "Season 1",
                    SeasonNumber = 1,
                    EpisodeNumber = 1,
                    Title = "Pilot",
                    Year = 2020,
                    ImageUrl = "https://example.com/episode-1.jpg"
                },
                new()
                {
                    EpisodeId = "episode-2",
                    SeasonId = "season-2",
                    SeasonTitle = "Season 2",
                    SeasonNumber = 2,
                    EpisodeNumber = 1,
                    Title = "Second",
                    Year = 2021,
                    ImageUrl = "https://example.com/episode-2.jpg"
                }
            }
        };

        await repository.UpsertTvShowEpisodesAsync(response, CancellationToken.None);
        Assert.True(logger.Warnings.Count == 0, string.Join(Environment.NewLine, logger.Warnings));

        await using (var connection = new SqliteConnection($"Data Source={Path.Join(effectiveDataRoot, "media-server", "soundtrack-cache.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
SELECT payload_json
FROM soundtrack_tv_show_cache
WHERE server_type = 'plex'
  AND library_id = 'tv-lib'
  AND show_id = 'show-1'
LIMIT 1;
""";
            var rawPayload = await command.ExecuteScalarAsync();
            Assert.NotNull(rawPayload);
            Assert.IsType<string>(rawPayload);
        }

        var cachedAfter = await repository.GetTvShowEpisodesAsync("plex", "tv-lib", "show-1", CancellationToken.None);
        Assert.NotNull(cachedAfter);
        Assert.Equal("plex", cachedAfter!.ServerType);
        Assert.Equal("Plex", cachedAfter.ServerLabel);
        Assert.Equal("tv-lib", cachedAfter.LibraryId);
        Assert.Equal("TV Library", cachedAfter.LibraryName);
        Assert.Equal("show-1", cachedAfter.ShowId);
        Assert.Equal("Sample Show", cachedAfter.ShowTitle);
        Assert.Equal("https://example.com/show.jpg", cachedAfter.ShowImageUrl);
        Assert.Equal(2, cachedAfter.TotalEpisodes);
        Assert.Equal(2, cachedAfter.Seasons.Count);
        Assert.Equal(2, cachedAfter.Episodes.Count);
        Assert.Equal("https://example.com/season-1.jpg", cachedAfter.Seasons[0].ImageUrl);
        Assert.Equal("https://example.com/episode-1.jpg", cachedAfter.Episodes[0].ImageUrl);
    }

    [Fact]
    public async Task ResolvedDiscoveryItems_RotateBeyondFirstPageAndExcludeUnusableRows()
    {
        var logger = new CaptureLogger<MediaServerSoundtrackCacheRepository>();
        var environment = new StubWebHostEnvironment(_tempRoot);
        var repository = new MediaServerSoundtrackCacheRepository(environment, logger);

        var rows = new List<MediaServerSoundtrackItemDto>();
        for (var index = 0; index < 75; index++)
        {
            rows.Add(CachedSoundtrackRow(
                "plex",
                "movies",
                MediaServerSoundtrackConstants.MovieCategory,
                $"movie-{index:000}",
                $"A{index:000}",
                $"/library/metadata/{index}/thumb",
                "album",
                $"deezer-{index}",
                $"A{index:000} Soundtrack",
                null));
        }

        rows.Add(CachedSoundtrackRow(
            "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "movie-075", "A075",
            null, "album", "deezer-75", "A075 Soundtrack", null));
        rows.Add(CachedSoundtrackRow(
            "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "movie-076", "A076",
            "/library/metadata/76/thumb", "search", "deezer-76", "A076 Soundtrack", null));
        rows.Add(CachedSoundtrackRow(
            "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "movie-077", "A077",
            "/library/metadata/77/thumb", "album", "deezer-77", "A077 Soundtrack", null, isActive: false));
        rows.Add(CachedSoundtrackRow(
            "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "movie-078", "A078",
            "/library/metadata/78/thumb", "track", "deezer-78", "A078 Soundtrack", null));
        rows.Add(CachedSoundtrackRow(
            "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "spotify-079", "A079",
            "/library/metadata/79/thumb", "spotify_album", null, "A079 Soundtrack",
            "https://open.spotify.com/album/spotify79"));
        rows.Add(CachedSoundtrackRow(
            "plex", "disabled", MediaServerSoundtrackConstants.MovieCategory, "disabled-000", "A000",
            "/library/metadata/disabled/thumb", "album", "deezer-disabled", "Disabled Soundtrack", null));
        rows.Add(CachedSoundtrackRow(
            "plex", "shows", MediaServerSoundtrackConstants.TvShowCategory, "show-001", "T000",
            "/library/metadata/show-1/thumb", "album", "deezer-show", "T000 Soundtrack", null));
        rows.Add(CachedSoundtrackRow(
            "plex", "shows", MediaServerSoundtrackConstants.TvShowCategory, "show-002", "T001",
            "/library/metadata/show-2/thumb", "search", "deezer-pending", "T001 Soundtrack", null));

        await repository.UpsertItemsAsync(rows, CancellationToken.None);
        Assert.True(logger.Warnings.Count == 0, string.Join(Environment.NewLine, logger.Warnings));

        var libraries = new List<MediaServerSoundtrackLibraryKey>
        {
            new("plex", "movies", MediaServerSoundtrackConstants.MovieCategory),
            new("plex", "shows", MediaServerSoundtrackConstants.TvShowCategory)
        };
        var first = await repository.GetResolvedSoundtrackItemsAsync(libraries, perLibraryLimit: 3, rotationSeed: 0, CancellationToken.None);
        var beyondFirstPage = await repository.GetResolvedSoundtrackItemsAsync(libraries, perLibraryLimit: 3, rotationSeed: 70, CancellationToken.None);
        var wrapped = await repository.GetResolvedSoundtrackItemsAsync(libraries, perLibraryLimit: 3, rotationSeed: 74, CancellationToken.None);

        Assert.Equal(
            new[] { "movie-000", "movie-001", "movie-002" },
            first.Where(row => row.Category == MediaServerSoundtrackConstants.MovieCategory).Select(row => row.ItemId).ToArray());
        Assert.Equal(
            new[] { "movie-070", "movie-071", "movie-072" },
            beyondFirstPage.Where(row => row.Category == MediaServerSoundtrackConstants.MovieCategory).Select(row => row.ItemId).ToArray());
        Assert.Equal(
            new[] { "movie-074", "spotify-079", "movie-000" },
            wrapped.Where(row => row.Category == MediaServerSoundtrackConstants.MovieCategory).Select(row => row.ItemId).ToArray());
        Assert.Contains(first, row => row.ItemId == "show-001");

        var allIds = first.Concat(beyondFirstPage).Concat(wrapped).Select(row => row.ItemId).ToArray();
        Assert.DoesNotContain("movie-075", allIds);
        Assert.DoesNotContain("movie-076", allIds);
        Assert.DoesNotContain("movie-077", allIds);
        Assert.DoesNotContain("movie-078", allIds);
        Assert.DoesNotContain("disabled-000", allIds);
        Assert.DoesNotContain("show-002", allIds);
    }

    private static MediaServerSoundtrackItemDto CachedSoundtrackRow(
        string serverType,
        string libraryId,
        string category,
        string itemId,
        string title,
        string? imageUrl,
        string kind,
        string? deezerId,
        string matchTitle,
        string? matchUrl,
        bool isActive = true) => new()
        {
            ServerType = serverType,
            ServerLabel = serverType,
            LibraryId = libraryId,
            LibraryName = libraryId,
            Category = category,
            ItemId = itemId,
            Title = title,
            Year = 2024,
            ImageUrl = imageUrl,
            IsActive = isActive,
            Soundtrack = new MediaServerSoundtrackMatchDto
            {
                Kind = kind,
                DeezerId = deezerId,
                Title = matchTitle,
                Url = matchUrl ?? string.Empty,
                Score = 90
            }
        };

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            ContentRootFileProvider = new Microsoft.Extensions.FileProviders.NullFileProvider();
            EnvironmentName = Environments.Development;
        }

        public string EnvironmentName { get; set; }

        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";

        public string WebRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();

        public string ContentRootPath { get; set; }

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; }
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Warning)
            {
                return;
            }

            var message = formatter(state, exception);
            if (exception is not null)
            {
                message = $"{message} :: {exception.GetType().Name}: {exception.Message}";
            }

            Warnings.Add(message);
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
