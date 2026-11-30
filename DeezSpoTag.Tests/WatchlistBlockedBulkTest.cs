using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistBlockedBulkTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private LibraryRepository _repository = default!;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watchlist-blocked-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={Path.Join(_tempRoot, "library.db")}"
            })
            .Build();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        _repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
    }

    public Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task IgnoredTrackBulkQuery_ReturnsPlaylistNamesAndSkipsPlaylistsWithoutIgnores()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "with-ignore",
            new PlaylistWatchlistMetadataInput("With Ignore", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "deezer",
            "without-ignore",
            new PlaylistWatchlistMetadataInput("Without Ignore", null, null, 1));
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify",
            "with-ignore",
            [
                new PlaylistWatchIgnoreInsert("track-one", "ISRC00000001"),
                new PlaylistWatchIgnoreInsert("track-two", null)
            ]);

        var rows = await _repository.GetPlaylistWatchIgnoredTracksAsync(CancellationToken.None);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("spotify", row.Source);
            Assert.Equal("with-ignore", row.SourceId);
            Assert.Equal("With Ignore", row.PlaylistName);
        });
        Assert.Equal("ISRC00000001", rows.Single(row => row.TrackSourceId == "track-one").Isrc);
        Assert.Null(rows.Single(row => row.TrackSourceId == "track-two").Isrc);
    }

    [Fact]
    public async Task IgnoredTrackBulkQuery_HonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _repository.GetPlaylistWatchIgnoredTracksAsync(cancellation.Token));
    }

    [Fact]
    public async Task IgnoredTrackBulkQuery_EmptyDatabaseReturnsEmpty()
    {
        Assert.Empty(await _repository.GetPlaylistWatchIgnoredTracksAsync(CancellationToken.None));
    }
}
