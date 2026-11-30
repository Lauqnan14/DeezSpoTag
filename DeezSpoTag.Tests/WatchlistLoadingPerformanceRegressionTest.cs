using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistLoadingPerformanceRegressionTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _queuePath = string.Empty;
    private string _libraryPath = string.Empty;
    private IConfiguration _configuration = default!;
    private DownloadQueueRepository _queueRepository = default!;
    private LibraryRepository _libraryRepository = default!;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watchlist-loading-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _queuePath = Path.Join(_tempRoot, "queue.db");
        _libraryPath = Path.Join(_tempRoot, "library.db");
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={_libraryPath}",
                ["ConnectionStrings:Queue"] = $"Data Source={_queuePath}"
            })
            .Build();

        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        _libraryRepository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        _queueRepository = new DownloadQueueRepository(_configuration, NullLogger<DownloadQueueRepository>.Instance);
        await _queueRepository.EnqueueAsync(CreateQueueItem("claimed-queue", "queued"), skipDuplicateCheck: true);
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
    public async Task ScopedQueueLookup_IgnoresThousandsOfUnrelatedCompletedRows()
    {
        const int unrelatedRows = 5000;
        await using var connection = new SqliteConnection($"Data Source={_queuePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
INSERT INTO download_task
    (queue_uuid, engine, artist_name, track_title, status, payload, created_at, updated_at)
VALUES
    (@queueUuid, 'test', 'Fixture', 'Unrelated completed row', 'completed', @payload,
     CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);";
        var queueUuid = command.Parameters.AddWithValue("@queueUuid", string.Empty);
        var payload = command.Parameters.AddWithValue("@payload", new string('x', 512));
        for (var index = 0; index < unrelatedRows; index++)
        {
            queueUuid.Value = $"unrelated-{index}";
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();

        var requested = Enumerable.Range(0, 10000)
            .Select(index => $"requested-missing-{index}")
            .Append("CLAIMED-QUEUE")
            .ToArray();
        var states = await _queueRepository.GetWatchlistQueueStatesAsync(requested);

        var state = Assert.Single(states);
        Assert.Equal("claimed-queue", state.Key);
        Assert.Equal("queued", state.Value.Status);
        Assert.DoesNotContain(states.Keys, value => value.StartsWith("unrelated-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ManualUnavailableSummaryCount_DoesNotRequireLoadingTrackPayloads()
    {
        const int count = 3;
        await using var connection = new SqliteConnection($"Data Source={_libraryPath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
INSERT INTO manual_unavailable_track
    (queue_uuid, title, artist, payload_json, first_unavailable_at_utc,
     next_retry_at_utc, added_at_utc, updated_at_utc)
VALUES
    (@queueUuid, 'Fixture', 'Artist', @payload, CURRENT_TIMESTAMP,
     CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);";
        var queueUuid = command.Parameters.AddWithValue("@queueUuid", string.Empty);
        var payload = command.Parameters.AddWithValue("@payload", new string('y', 4096));
        for (var index = 0; index < count; index++)
        {
            queueUuid.Value = $"unavailable-{index}";
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();

        Assert.Equal(count, await _libraryRepository.GetManualUnavailableCountAsync(CancellationToken.None));

        using var services = new ServiceCollection()
            .AddSingleton(_libraryRepository)
            .BuildServiceProvider();
        var controller = new ActivitiesController(null!, null!, null!, null!, null!, services);
        var result = Assert.IsType<OkObjectResult>(await controller.GetManualUnavailableSummary(CancellationToken.None));
        var summaryPayload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(count, summaryPayload.GetProperty("count").GetInt32());
        Assert.False(summaryPayload.TryGetProperty("tracks", out _));
    }

    private static DownloadQueueItem CreateQueueItem(string queueUuid, string status)
        => new(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: "test",
            ArtistName: "Fixture",
            TrackTitle: queueUuid,
            Isrc: null,
            DeezerTrackId: null,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: null,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: null,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: null,
            DestinationFolderId: null,
            QualityRank: null,
            QueueOrder: null,
            ContentType: "stereo",
            FinalizationStatus: null,
            EnrichmentStatus: null,
            Status: status,
            PayloadJson: "{}",
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);
}
