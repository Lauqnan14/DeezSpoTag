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

    [Fact]
    public async Task IgnoredRecords_LoadBesideAnEmptyGlobalBlocklistWithTheirIdentityAndScope()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "deezer",
            "playlist-one",
            new PlaylistWatchlistMetadataInput("Chill Mix", null, null, 1));
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "deezer",
            "playlist-one",
            [new PlaylistWatchIgnoreInsert("track-nine", "ISRC00000009")]);

        var blocklist = await _repository.GetDownloadBlocklistEntriesAsync(CancellationToken.None);
        var rows = await _repository.GetPlaylistWatchIgnoredTracksAsync(CancellationToken.None);

        // An empty global blocklist must not hide the saved ignore records: the
        // Blocked tab renders from this data, keyed by source/sourceId/trackSourceId.
        Assert.Empty(blocklist);
        var row = Assert.Single(rows);
        Assert.Equal("deezer", row.Source);
        Assert.Equal("playlist-one", row.SourceId);
        Assert.Equal("Chill Mix", row.PlaylistName);
        Assert.Equal("track-nine", row.TrackSourceId);
        Assert.Equal("ISRC00000009", row.Isrc);
    }

    [Fact]
    public async Task RemovingOneMembership_PreservesAnotherPlaylistsIgnoreRecord()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "deezer",
            "playlist-one",
            new PlaylistWatchlistMetadataInput("Chill Mix", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "deezer",
            "playlist-two",
            new PlaylistWatchlistMetadataInput("Road Mix", null, null, 1));
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "deezer", "playlist-one", [new PlaylistWatchIgnoreInsert("track-nine", null)]);
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "deezer", "playlist-two", [new PlaylistWatchIgnoreInsert("track-nine", null)]);

        var removed = await _repository.RemovePlaylistWatchIgnoredTrackAsync(
            "deezer", "playlist-one", "track-nine", CancellationToken.None);

        Assert.True(removed);
        var rows = await _repository.GetPlaylistWatchIgnoredTracksAsync(CancellationToken.None);
        var remaining = Assert.Single(rows);
        Assert.Equal("playlist-two", remaining.SourceId);
        Assert.Equal("Road Mix", remaining.PlaylistName);
    }
}
