using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Queue;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DownloadQueueRepositoryDuplicateTest
{
    [Fact]
    public async Task SpotifySeedIdsKeepTheirCaseAcrossPersistenceAndReopen()
    {
        await using var context = await CreateContextAsync();
        var item = CreateQueueItem("spotify-case", "Darassa", "Tena", 1) with
        {
            SpotifyTrackId = "6EUuuSXbWg7BSsciqvWb8G",
            SpotifyAlbumId = "MixedCaseAlbum",
            SpotifyArtistId = "MixedCaseArtist"
        };
        Assert.NotNull(await context.QueueRepository.EnqueueAsync(item, CancellationToken.None));
        var reopened = new DownloadQueueRepository(context.Configuration,
            NullLogger<DownloadQueueRepository>.Instance);
        var saved = await reopened.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        Assert.NotNull(saved);
        Assert.Equal(item.SpotifyTrackId, saved!.SpotifyTrackId);
        Assert.Equal(item.SpotifyAlbumId, saved.SpotifyAlbumId);
        Assert.Equal(item.SpotifyArtistId, saved.SpotifyArtistId);
        Assert.Equal(item.SpotifyTrackId, DuplicateLookupRequest.FromQueueItem(saved).SpotifyTrackId);
    }

    [Theory]
    [InlineData("6euuusxbwg7bssciqvwb8g", "6EUuuSXbWg7BSsciqvWb8G")]
    [InlineData("DifferentStoredRecording", "DifferentStoredRecording")]
    public async Task LegacySpotifyColumnUsesOriginalPayloadCaseOnlyForTheSameSeed(
        string storedColumn, string expected)
    {
        await using var context = await CreateContextAsync();
        const string original = "6EUuuSXbWg7BSsciqvWb8G";
        var item = CreateQueueItem("legacy-spotify-case", "Darassa", "Tena", 1) with
        {
            SpotifyTrackId = original,
            PayloadJson = JsonSerializer.Serialize(new { SpotifyId = original })
        };
        Assert.NotNull(await context.QueueRepository.EnqueueAsync(item, CancellationToken.None));
        // Reproduce an older writer's already-lowercased column, retaining the original payload.
        await using (var connection = new SqliteConnection($"Data Source={context.QueueDbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE download_task SET spotify_track_id = $id WHERE queue_uuid = $uuid";
            command.Parameters.AddWithValue("$id", storedColumn);
            command.Parameters.AddWithValue("$uuid", item.QueueUuid);
            await command.ExecuteNonQueryAsync();
        }
        var saved = await context.QueueRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);
        Assert.Equal(expected, saved!.SpotifyTrackId);
        Assert.Equal(expected, DuplicateLookupRequest.FromQueueItem(saved).SpotifyTrackId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentFirstAccess_MigratesQueueOnceWithoutDuplicateColumns(bool separateRepositories)
    {
        for (var round = 0; round < 8; round++)
        {
            await using var context = await CreateContextAsync();
            using var start = new ManualResetEventSlim();
            using var ready = new CountdownEvent(12);
            var tasks = Enumerable.Range(0, 12).Select(_ => Task.Factory.StartNew(() =>
            {
                var repository = separateRepositories
                    ? new DownloadQueueRepository(context.Configuration, NullLogger<DownloadQueueRepository>.Instance)
                    : context.QueueRepository;
                ready.Signal();
                if (!start.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Concurrent initialization was not released.");
                return repository.GetTasksAsync();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();
            var allReady = ready.Wait(TimeSpan.FromSeconds(10));
            start.Set();
            var results = await Task.WhenAll(tasks);
            Assert.True(allReady);
            Assert.All(results, rows => Assert.Empty(rows));

            await using var connection = new SqliteConnection($"Data Source={context.QueueDbPath}");
            await connection.OpenAsync();
            foreach (var column in new[] { "retry_attempt_count", "retry_next_at", "retry_reason", "retry_engine", "progress_generation" })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('download_task') WHERE name = $name";
                command.Parameters.AddWithValue("$name", column);
                Assert.Equal(1L, await command.ExecuteScalarAsync());
            }
            Assert.NotNull(await context.QueueRepository.EnqueueAsync(CreateQueueItem("after-init", "Artist", "Track", 6)));
            Assert.Single(await context.QueueRepository.GetTasksAsync());
        }
    }

    [Fact]
    public async Task FailedOrCanceledInitialization_DoesNotPreventLaterInitialization()
    {
        await using var context = await CreateContextAsync();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.QueueRepository.GetTasksAsync(cancellationToken: canceled.Token));
        await using (var connection = new SqliteConnection($"Data Source={context.QueueDbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE download_task (id INTEGER PRIMARY KEY)";
            await command.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<SqliteException>(() => context.QueueRepository.GetTasksAsync());
        await using (var connection = new SqliteConnection($"Data Source={context.QueueDbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE download_task";
            await command.ExecuteNonQueryAsync();
        }
        Assert.Empty(await context.QueueRepository.GetTasksAsync());
        Assert.NotNull(await context.QueueRepository.EnqueueAsync(CreateQueueItem("after-retry", "Artist", "Track", 6)));
        Assert.Single(await context.QueueRepository.GetTasksAsync());
    }

    private const string WatchlistPayloadJson = """
        {"WatchlistOrigin":"playlist","WatchlistSource":"spotify","WatchlistPlaylistId":"playlist-1","WatchlistTrackId":"track-1"}
        """;

    [Fact]
    public void WatchlistClaimOwnership_ExpiresCompletedPendingWorkButProtectsRunningWork()
    {
        var now = DateTimeOffset.UtcNow;
        var completed = CreateQueueItem("claim-item", "Artist", "Track", 1) with
        {
            Status = "completed",
            EnrichmentStatus = "pending",
            FinalizationStatus = "pending",
            UpdatedAt = now - DownloadQueueRecoveryPolicy.PostDownloadPendingLease - TimeSpan.FromMinutes(1)
        };

        Assert.False(DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(completed, now));
        Assert.False(DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(
            completed with { EnrichmentStatus = "running" },
            now));
        Assert.False(DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(
            completed with { EnrichmentStatus = null, FinalizationStatus = null, UpdatedAt = now },
            now));
    }

    [Fact]
    public async Task StartupRecovery_DemotesIdentityOnlyDestinationMapFromMovedToPending()
    {
        await using var context = await CreateContextAsync();
        var stagingPath = Path.Join(context.TempRoot, "downloads", "Artist", "Track.flac");
        var item = CreateQueueItem("identity-destination", "Artist", "Track", 1) with
        {
            Status = "completed",
            FinalizationStatus = "moved",
            EnrichmentStatus = "pending",
            FinalDestinationsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [stagingPath] = stagingPath
            })
        };
        await context.QueueRepository.EnqueueAsync(item, CancellationToken.None);
        await context.QueueRepository.UpdateFinalDestinationsAsync(
            item.QueueUuid,
            item.FinalDestinationsJson,
            cancellationToken: CancellationToken.None);
        await context.QueueRepository.MarkMoveSucceededAsync(item.QueueUuid, CancellationToken.None);

        var restartedRepository = new DownloadQueueRepository(
            context.Configuration,
            NullLogger<DownloadQueueRepository>.Instance);
        var recovered = await restartedRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.NotNull(recovered);
        Assert.Equal("pending", recovered!.FinalizationStatus);
        Assert.Equal("pending", recovered.EnrichmentStatus);
    }

    [Fact]
    public async Task StartupRecovery_ReopensIdentityOnlyDestinationMapMarkedNotRequired()
    {
        await using var context = await CreateContextAsync();
        var stagingPath = Path.Join(context.TempRoot, "downloads", "Artist", "Track.flac");
        var item = CreateQueueItem("identity-not-required", "Artist", "Track", 17) with
        {
            Status = "completed",
            FinalizationStatus = "not_required",
            EnrichmentStatus = "not_required",
            FinalDestinationsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [stagingPath] = stagingPath
            })
        };
        await context.QueueRepository.EnqueueAsync(item, CancellationToken.None);
        await context.QueueRepository.UpdateFinalDestinationsAsync(
            item.QueueUuid,
            item.FinalDestinationsJson,
            cancellationToken: CancellationToken.None);
        await context.QueueRepository.MarkMoveNotRequiredAsync(item.QueueUuid, CancellationToken.None);
        await context.QueueRepository.SetEnrichmentStatusAsync(
            item.QueueUuid,
            "not_required",
            CancellationToken.None);

        var restartedRepository = new DownloadQueueRepository(
            context.Configuration,
            NullLogger<DownloadQueueRepository>.Instance);
        var recovered = await restartedRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.NotNull(recovered);
        Assert.Equal(17, recovered!.DestinationFolderId);
        Assert.Equal("pending", recovered.FinalizationStatus);
        Assert.Equal("pending", recovered.EnrichmentStatus);
    }

    [Fact]
    public async Task StartupRecovery_ReopensIdentityOnlyDestinationPreviouslyMisclassifiedAsFailed()
    {
        await using var context = await CreateContextAsync();
        var stagingPath = Path.Join(context.TempRoot, "downloads", "Artist", "Track.flac");
        var item = CreateQueueItem("identity-failed", "Artist", "Track", 17) with
        {
            Status = "completed",
            FinalizationStatus = "failed",
            EnrichmentStatus = "not_required",
            FinalDestinationsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [stagingPath] = stagingPath
            })
        };
        await context.QueueRepository.EnqueueAsync(item, CancellationToken.None);
        await context.QueueRepository.UpdateFinalDestinationsAsync(
            item.QueueUuid,
            item.FinalDestinationsJson,
            cancellationToken: CancellationToken.None);
        await context.QueueRepository.MarkMoveFailedAsync(item.QueueUuid, CancellationToken.None);
        await context.QueueRepository.SetEnrichmentStatusAsync(
            item.QueueUuid,
            "not_required",
            CancellationToken.None);

        var restartedRepository = new DownloadQueueRepository(
            context.Configuration,
            NullLogger<DownloadQueueRepository>.Instance);
        var recovered = await restartedRepository.GetByUuidAsync(item.QueueUuid, CancellationToken.None);

        Assert.NotNull(recovered);
        Assert.Equal("pending", recovered!.FinalizationStatus);
        Assert.Equal("pending", recovered.EnrichmentStatus);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_DoesNotTreatSharedAlbumOrArtistIdsAsTrackDuplicates()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "existing-queue-item",
                artist: "Shared Artist",
                title: "First Track",
                destinationFolderId: 7,
                deezerTrackId: "dz-track-1",
                deezerAlbumId: "dz-album-1",
                deezerArtistId: "dz-artist-1",
                spotifyTrackId: "sp-track-1",
                spotifyAlbumId: "sp-album-1",
                spotifyArtistId: "sp-artist-1",
                appleTrackId: "ap-track-1",
                appleAlbumId: "ap-album-1",
                appleArtistId: "ap-artist-1"),
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Shared Artist",
                TrackTitle = "Second Track",
                DestinationFolderId = 7,
                ContentType = "stereo",
                DeezerTrackId = "dz-track-2",
                DeezerAlbumId = "dz-album-1",
                DeezerArtistId = "dz-artist-1",
                SpotifyTrackId = "sp-track-2",
                SpotifyAlbumId = "sp-album-1",
                SpotifyArtistId = "sp-artist-1",
                AppleTrackId = "ap-track-2",
                AppleAlbumId = "ap-album-1",
                AppleArtistId = "ap-artist-1"
            },
            CancellationToken.None);

        Assert.False(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_MatchesTrackLevelIdentifiers()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "existing-track-id",
                artist: "Shared Artist",
                title: "Original Title",
                destinationFolderId: 9,
                deezerTrackId: "dz-track-match"),
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Different Artist Name",
                TrackTitle = "Different Track Name",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-track-match"
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("resolving")]
    [InlineData("preparing")]
    [InlineData("prepared")]
    [InlineData("inqueue")]
    [InlineData("running")]
    [InlineData("downloading")]
    [InlineData("paused")]
    [InlineData("retrying")]
    public async Task HasActiveWatchlistDownloadsAsync_DetectsOnlyActiveWatchlistStatuses(string status)
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem($"watch-active-{status}", "Artist", $"Track {status}", 1) with
            {
                Status = status,
                PayloadJson = WatchlistPayloadJson
            },
            CancellationToken.None);

        Assert.True(await context.QueueRepository.HasActiveWatchlistDownloadsAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("cancelled")]
    [InlineData("completed")]
    [InlineData("complete")]
    public async Task HasActiveWatchlistDownloadsAsync_IgnoresTerminalWatchlistStatuses(string status)
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem($"watch-terminal-{status}", "Artist", $"Track {status}", null) with
            {
                Status = status,
                PayloadJson = WatchlistPayloadJson
            },
            CancellationToken.None);

        Assert.False(await context.QueueRepository.HasActiveWatchlistDownloadsAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("pending", "completed")]
    [InlineData("running", "completed")]
    [InlineData("moved", "pending")]
    [InlineData("moved", "running")]
    public async Task HasActiveWatchlistDownloadsAsync_TreatsCompletedDownloadsWithPendingMoveOrEnrichmentAsActive(
        string moveStatus,
        string enrichmentStatus)
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("watch-completed-finalizing", "Artist", "Track", 1) with
            {
                Status = "completed",
                FinalizationStatus = moveStatus,
                EnrichmentStatus = enrichmentStatus,
                PayloadJson = WatchlistPayloadJson,
                UpdatedAt = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        Assert.True(await context.QueueRepository.HasActiveWatchlistDownloadsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task HasActiveWatchlistDownloadsAsync_IgnoresCompletedDownloadsAfterMoveAndEnrichmentSettle()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("watch-completed-settled", "Artist", "Track", 1) with
            {
                Status = "completed",
                FinalizationStatus = "moved",
                EnrichmentStatus = "completed",
                PayloadJson = WatchlistPayloadJson
            },
            CancellationToken.None);

        Assert.False(await context.QueueRepository.HasActiveWatchlistDownloadsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task QueueGateRecovery_DemotesExpiredRunningPostDownloadStatesWithoutRefreshingTheirLease()
    {
        await using var context = await CreateContextAsync();
        var updatedAt = DateTimeOffset.UtcNow
            - DownloadQueueRecoveryPolicy.PostDownloadPendingLease
            - TimeSpan.FromMinutes(1);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("expired-post-download", "Artist", "Track", 1) with
            {
                Status = "completed",
                FinalizationStatus = "running",
                EnrichmentStatus = "running",
                UpdatedAt = updatedAt
            },
            CancellationToken.None);
        await using (var connection = new SqliteConnection(context.Configuration.GetConnectionString("Queue")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE download_task SET updated_at=@updatedAt WHERE queue_uuid=@queueUuid;";
            command.Parameters.AddWithValue("updatedAt", updatedAt.ToString("O"));
            command.Parameters.AddWithValue("queueUuid", "expired-post-download");
            await command.ExecuteNonQueryAsync();
        }

        var recovered = await context.QueueRepository.RecoverExpiredPostDownloadPipelineStatesAsync(
            CancellationToken.None);
        var item = await context.QueueRepository.GetByUuidAsync("expired-post-download", CancellationToken.None);

        Assert.Equal(1, recovered);
        Assert.NotNull(item);
        Assert.Equal("pending", item!.FinalizationStatus);
        Assert.Equal("pending", item.EnrichmentStatus);
        Assert.Equal(updatedAt.ToUnixTimeSeconds(), item.UpdatedAt.ToUnixTimeSeconds());
        Assert.False(await context.QueueRepository.HasActiveDownloadPipelineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task HasActiveWatchlistDownloadsAsync_IgnoresActiveManualDownloads()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("manual-active", "Artist", "Manual Track", 1) with
            {
                Status = "downloading",
                PayloadJson = "{\"title\":\"Manual Track\",\"artist\":\"Artist\"}"
            },
            CancellationToken.None);

        Assert.False(await context.QueueRepository.HasActiveWatchlistDownloadsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task HasActiveWatchlistDownloadsAsync_UsesPopulatedWatchlistIdentityShape()
    {
        await using var context = await CreateContextAsync();
        const string mixedPayload = """
            {"WatchlistSource":"","watchlistSource":"boomplay","watchlistPlaylistId":"playlist-2","watchlistTrackId":"track-2"}
            """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("watch-mixed-shape", "Artist", "Mixed Track", 1) with
            {
                Status = "queued",
                PayloadJson = mixedPayload
            },
            CancellationToken.None);

        Assert.True(await context.QueueRepository.HasActiveWatchlistDownloadsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ExistsDuplicateAsync_MatchesPayloadOnlyTrackIdentity()
    {
        await using var context = await CreateContextAsync();
        const string payloadJson = """
            {
              "Title":"Sahani",
              "Artist":"Davy Waweru, Muthoka",
              "Isrc":"QT3F22565438",
              "DeezerId":"359542303"
            }
            """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "payload-only-identity",
                artist: "Davy Waweru, Muthoka",
                title: "Sahani",
                destinationFolderId: 1) with
            {
                Status = "failed",
                PayloadJson = payloadJson,
                DurationMs = 205000
            },
            skipDuplicateCheck: true,
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Davy Waweru, Muthoka",
                TrackTitle = "Sahani",
                DestinationFolderId = 1,
                ContentType = "stereo",
                Isrc = "QT3F22565438",
                DurationMs = 205000
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task EnqueueAsync_BlocksDuplicateWhenEngineTrackIdExistsOnlyInPayload()
    {
        await using var context = await CreateContextAsync();
        const string existingPayloadJson = """
            {
              "QobuzId":"123456",
              "ContentType":""
            }
            """;
        const string duplicatePayloadJson = """
            {
              "QobuzId":"123456",
              "ContentType":"stereo"
            }
            """;

        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "existing-qobuz-payload-id",
                artist: "Stored Artist",
                title: "Stored Title",
                destinationFolderId: 12) with
            {
                ContentType = null,
                PayloadJson = existingPayloadJson
            },
            skipDuplicateCheck: true,
            CancellationToken.None);

        var inserted = await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "duplicate-qobuz-payload-id",
                artist: "Incoming Artist",
                title: "Incoming Title",
                destinationFolderId: 12) with
            {
                ContentType = "stereo",
                PayloadJson = duplicatePayloadJson
            },
            CancellationToken.None);

        Assert.Null(inserted);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_TreatsBlankQueueContentTypeAsStereo()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "blank-content-stereo-row",
                artist: "Same Artist",
                title: "Same Track",
                destinationFolderId: 14) with
            {
                ContentType = null,
                DurationMs = 180000
            },
            skipDuplicateCheck: true,
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Same Artist",
                TrackTitle = "Same Track",
                DestinationFolderId = 14,
                ContentType = "stereo",
                DurationMs = 180500
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_MatchesCompletedRowWhenPayloadFileIsMissing()
    {
        await using var context = await CreateContextAsync();
        var missingPath = Path.Join(context.TempRoot, "downloads", "Artist", "Missing.flac");
        var payloadJson = $$"""{ "FilePath": "{{missingPath}}" }""";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "completed-missing-file",
                artist: "Shared Artist",
                title: "Original Title",
                destinationFolderId: 9,
                deezerTrackId: "dz-track-missing") with
            {
                Status = "completed",
                PayloadJson = payloadJson
            },
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Different Artist Name",
                TrackTitle = "Different Track Name",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-track-missing",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_MatchesCompletedRowWhenPayloadFileExists()
    {
        await using var context = await CreateContextAsync();
        var existingPath = Path.Join(context.TempRoot, "downloads", "Artist", "Existing.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(existingPath)!);
        await File.WriteAllTextAsync(existingPath, "audio", CancellationToken.None);
        var payloadJson = $$"""{ "FilePath": "{{existingPath}}" }""";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: "completed-existing-file",
                artist: "Shared Artist",
                title: "Original Title",
                destinationFolderId: 9,
                deezerTrackId: "dz-track-existing") with
            {
                Status = "completed",
                PayloadJson = payloadJson
            },
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Different Artist Name",
                TrackTitle = "Different Track Name",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-track-existing",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_UsesDurationToleranceForMetadataMatches()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("duration-tolerance", "Precise Artist", "Precise Track", 9) with
            {
                DurationMs = 180000
            },
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Precise Artist",
                TrackTitle = "Precise Track",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DurationMs = 181500
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_MatchesCompletedRowFromFinalDestinationsColumn()
    {
        await using var context = await CreateContextAsync();
        var staleStagingPath = Path.Join(context.TempRoot, "downloads", "Artist", "Stale.flac");
        var finalLibraryPath = Path.Join(context.TempRoot, "library", "Artist", "Final.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(finalLibraryPath)!);
        await File.WriteAllTextAsync(finalLibraryPath, "audio", CancellationToken.None);

        var queueUuid = "completed-final-destination";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(
                queueUuid: queueUuid,
                artist: "Shared Artist",
                title: "Original Title",
                destinationFolderId: 9,
                deezerTrackId: "dz-track-final") with
            {
                Status = "completed",
                PayloadJson = $$"""{ "FilePath": "{{staleStagingPath}}" }"""
            },
            CancellationToken.None);
        await context.QueueRepository.UpdateFinalDestinationsAsync(
            queueUuid,
            $$"""{ "{{staleStagingPath}}": "{{finalLibraryPath}}" }""",
            null,
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Different Artist Name",
                TrackTitle = "Different Track Name",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-track-final",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("unavailable")]
    [InlineData("canceled")]
    public async Task ExistsDuplicateAsync_TerminalRowStillBlocksFreshEnqueue(string status)
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-in-cooldown", "Cooldown Artist", "Cooldown Track", 9, deezerTrackId: "dz-cooldown") with
            {
                Status = status
            },
            skipDuplicateCheck: true,
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Cooldown Artist",
                TrackTitle = "Cooldown Track",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-cooldown",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("unavailable")]
    [InlineData("canceled")]
    public async Task ExistsDuplicateAsync_TerminalRowStillBlocksAfterAging(string status)
    {
        await using var context = await CreateContextAsync();
        var queueUuid = $"expired-{status}";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(queueUuid, "Expired Artist", "Expired Track", 9, deezerTrackId: "dz-expired") with
            {
                Status = status
            },
            skipDuplicateCheck: true,
            CancellationToken.None);
        // Queue dedupe has no time window: an aged terminal row still in the queue blocks a
        // fresh enqueue (in-place retry is the requeue path for it).
        await BackdateRowAsync(context, queueUuid, minutesAgo: 60);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Expired Artist",
                TrackTitle = "Expired Track",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-expired",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_FailedRowBlocksWithoutCooldownSetting()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-zero-cooldown", "Zero Artist", "Zero Track", 9, deezerTrackId: "dz-zero") with
            {
                Status = "failed"
            },
            skipDuplicateCheck: true,
            CancellationToken.None);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Zero Artist",
                TrackTitle = "Zero Track",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-zero",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_ActiveRowBlocksRegardlessOfAge()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("active-zero-cooldown", "Active Artist", "Active Track", 9, deezerTrackId: "dz-active") with
            {
                Status = "queued"
            },
            skipDuplicateCheck: true,
            CancellationToken.None);
        await BackdateRowAsync(context, "active-zero-cooldown", minutesAgo: 60);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Active Artist",
                TrackTitle = "Active Track",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-active",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsDuplicateAsync_CompletedRowBlocksRegardlessOfAge()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-zero-cooldown", "Done Artist", "Done Track", 9, deezerTrackId: "dz-done") with
            {
                Status = "completed"
            },
            skipDuplicateCheck: true,
            CancellationToken.None);
        await BackdateRowAsync(context, "completed-zero-cooldown", minutesAgo: 60);

        var exists = await context.QueueRepository.ExistsDuplicateAsync(
            new DuplicateLookupRequest
            {
                ArtistName = "Done Artist",
                TrackTitle = "Done Track",
                DestinationFolderId = 9,
                ContentType = "stereo",
                DeezerTrackId = "dz-done",
            },
            CancellationToken.None);

        Assert.True(exists);
    }

    private static async Task BackdateRowAsync(TestContext context, string queueUuid, int minutesAgo)
    {
        await using var connection = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
UPDATE download_task
SET updated_at = datetime('now', '-' || @minutesAgo || ' minutes')
WHERE queue_uuid = @queueUuid;";
        command.Parameters.AddWithValue("minutesAgo", minutesAgo);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task UpdateStatusAsync_CompletedWithDestination_SetsPendingEnrichmentAndFinalization()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("enrichment-with-destination", "Artist", "Track", 9),
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "enrichment-with-destination",
            "completed",
            downloaded: 1,
            progress: 100,
            cancellationToken: CancellationToken.None);

        var updated = await context.QueueRepository.GetByUuidAsync("enrichment-with-destination", CancellationToken.None);
        Assert.NotNull(updated);
        Assert.Equal("pending", updated!.EnrichmentStatus);
        Assert.Equal("pending", updated.FinalizationStatus);
    }

    [Fact]
    public async Task UpdateStatusAsync_CompletedWithoutDestination_SetsEnrichmentAndFinalizationNotRequired()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("enrichment-no-destination", "Artist", "Track", destinationFolderId: null),
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "enrichment-no-destination",
            "completed",
            downloaded: 1,
            progress: 100,
            cancellationToken: CancellationToken.None);

        var updated = await context.QueueRepository.GetByUuidAsync("enrichment-no-destination", CancellationToken.None);
        Assert.NotNull(updated);
        Assert.Equal("not_required", updated!.EnrichmentStatus);
        Assert.Equal("not_required", updated.FinalizationStatus);
    }

    [Fact]
    public async Task UpdateStatusAsync_PreservesProgressWhenStatusWriteDoesNotProvideProgress()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("progress-preserve", "Artist", "Track", 9),
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "progress-preserve",
            "running",
            progress: 42.5,
            cancellationToken: CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            "progress-preserve",
            "paused",
            cancellationToken: CancellationToken.None);

        var paused = await context.QueueRepository.GetByUuidAsync("progress-preserve", CancellationToken.None);
        Assert.NotNull(paused);
        Assert.Equal(42.5, paused!.Progress);

        await context.QueueRepository.UpdateStatusAsync(
            "progress-preserve",
            "failed",
            "Download failed",
            cancellationToken: CancellationToken.None);

        var failed = await context.QueueRepository.GetByUuidAsync("progress-preserve", CancellationToken.None);
        Assert.NotNull(failed);
        Assert.Equal(42.5, failed!.Progress);

        await context.QueueRepository.UpdateStatusAsync(
            "progress-preserve",
            "queued",
            error: null,
            cancellationToken: CancellationToken.None);

        var queued = await context.QueueRepository.GetByUuidAsync("progress-preserve", CancellationToken.None);
        Assert.NotNull(queued);
        Assert.Equal(0, queued!.Progress);

        await context.QueueRepository.UpdateStatusAsync(
            "progress-preserve",
            "completed",
            downloaded: 1,
            cancellationToken: CancellationToken.None);

        var completed = await context.QueueRepository.GetByUuidAsync("progress-preserve", CancellationToken.None);
        Assert.NotNull(completed);
        Assert.Equal(100, completed!.Progress);
    }

    [Fact]
    public async Task GetActivitiesTasksAsync_RendersAllVisibleRowsInFifoOrder()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("terminal-old", "Artist", "Terminal Old", 1) with { Status = "completed" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("terminal-middle", "Artist", "Terminal Middle", 1) with { Status = "failed" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("terminal-new", "Artist", "Terminal New", 1) with { Status = "canceled" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("active-queued-visible", "Artist", "Active Queued", 1) with { Status = "queued" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("active-running-visible", "Artist", "Active Running", 1) with { Status = "running" },
            CancellationToken.None);

        var items = await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 2, CancellationToken.None);
        var queueUuids = items.Select(item => item.QueueUuid).ToList();

        Assert.Contains("active-queued-visible", queueUuids);
        Assert.Contains("active-running-visible", queueUuids);
        Assert.Contains("terminal-old", queueUuids);
        Assert.Contains("terminal-middle", queueUuids);
        Assert.Contains("terminal-new", queueUuids);
        Assert.Equal(5, queueUuids.Count);
        Assert.Equal(
            ["terminal-old", "terminal-middle", "terminal-new", "active-queued-visible", "active-running-visible"],
            queueUuids);
    }

    [Fact]
    public async Task MarkActivitiesClearedByStatusesAsync_HidesEveryCompletedUiStatus()
    {
        await using var context = await CreateContextAsync();
        var completedStatuses = new[]
        {
            "completed",
            "complete",
            "finished",
            "download finished",
            "done",
            "success",
            "skipped"
        };

        foreach (var status in completedStatuses)
        {
            await context.QueueRepository.EnqueueAsync(
                CreateQueueItem($"completed-shape-{status.Replace(' ', '-')}", "Artist", status, 44) with { Status = status },
                CancellationToken.None);
        }

        var hidden = await context.QueueRepository.MarkActivitiesClearedByStatusesAsync(completedStatuses, CancellationToken.None);

        Assert.Equal(completedStatuses.Length, hidden);
        var visible = await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 20, CancellationToken.None);
        Assert.Empty(visible);
    }

    [Fact]
    public async Task MarkTerminalActivitiesClearedAsync_DoesNotHideResolvingActiveRows()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("active-resolving-visible", "Artist", "Resolving", 44) with { Status = "resolving" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("terminal-failed-hidden", "Artist", "Failed", 44) with { Status = "failed" },
            CancellationToken.None);

        var hidden = await context.QueueRepository.MarkTerminalActivitiesClearedAsync(CancellationToken.None);

        Assert.Equal(1, hidden);
        var visible = await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 20, CancellationToken.None);
        Assert.Contains(visible, item => item.QueueUuid == "active-resolving-visible");
        Assert.DoesNotContain(visible, item => item.QueueUuid == "terminal-failed-hidden");
    }

    [Fact]
    public async Task DeleteClearableByStatusAsync_PreservesCompletedDestinationUntilMoveVerified()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-pending-move", "Artist", "Track", 44),
            CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            "completed-pending-move",
            "completed",
            downloaded: 1,
            progress: 100,
            cancellationToken: CancellationToken.None);

        var blockedDeleteCount = await context.QueueRepository.DeleteClearableByStatusAsync("completed", CancellationToken.None);

        Assert.Equal(0, blockedDeleteCount);
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("completed-pending-move", CancellationToken.None));

        // "moved" alone is not deletable either: files moved but ingestion is not
        // yet verified, so the row is still recoverable pending work.
        await context.QueueRepository.MarkMoveSucceededAsync("completed-pending-move", CancellationToken.None);
        Assert.Equal(0, await context.QueueRepository.DeleteClearableByStatusAsync("completed", CancellationToken.None));
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("completed-pending-move", CancellationToken.None));

        await context.QueueRepository.MarkMoveVerifiedAsync("completed-pending-move", CancellationToken.None);
        var deletedCount = await context.QueueRepository.DeleteClearableByStatusAsync("completed", CancellationToken.None);

        Assert.Equal(1, deletedCount);
        Assert.Null(await context.QueueRepository.GetByUuidAsync("completed-pending-move", CancellationToken.None));
    }

    [Fact]
    public async Task DeleteClearableAllAsync_PreservesAnyDestinationRowUntilMoveSucceeded()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-with-destination", "Artist", "Failed", 55) with { Status = "failed" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-without-destination", "Artist", "No Destination", null) with { Status = "completed" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-moved", "Artist", "Moved", 66) with { Status = "completed" },
            CancellationToken.None);
        await context.QueueRepository.MarkMoveVerifiedAsync("completed-moved", CancellationToken.None);

        var deletedCount = await context.QueueRepository.DeleteClearableAllAsync(CancellationToken.None);

        Assert.Equal(2, deletedCount);
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("failed-with-destination", CancellationToken.None));
        Assert.Null(await context.QueueRepository.GetByUuidAsync("completed-without-destination", CancellationToken.None));
        Assert.Null(await context.QueueRepository.GetByUuidAsync("completed-moved", CancellationToken.None));
    }

    [Fact]
    public async Task MarkActivitiesClearedByStatusAsync_HidesPendingMoveRowsWithoutDeletingDestinationId()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-pending-visible", "Artist", "Pending", 44),
            CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            "completed-pending-visible",
            "completed",
            downloaded: 1,
            progress: 100,
            cancellationToken: CancellationToken.None);

        Assert.Contains(
            await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 10, CancellationToken.None),
            item => item.QueueUuid == "completed-pending-visible");

        var hidden = await context.QueueRepository.MarkActivitiesClearedByStatusAsync("completed", CancellationToken.None);
        var deleted = await context.QueueRepository.DeleteClearableByStatusAsync("completed", CancellationToken.None);

        Assert.Equal(1, hidden);
        Assert.Equal(0, deleted);
        var persisted = await context.QueueRepository.GetByUuidAsync("completed-pending-visible", CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(44, persisted.DestinationFolderId);
        Assert.DoesNotContain(
            await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 10, CancellationToken.None),
            item => item.QueueUuid == "completed-pending-visible");
    }

    [Fact]
    public async Task DeleteStatusesForClearAsync_DeletesPendingMoveCompletedRowOutright()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-really-clear", "Artist", "Pending Move", 44),
            CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            "completed-really-clear",
            "completed",
            downloaded: 1,
            progress: 100,
            cancellationToken: CancellationToken.None);

        // Bulk clear really clears: a destination row whose move has not verified is
        // deleted outright, not merely hidden behind activities_cleared_at.
        var deleted = await context.QueueRepository.DeleteStatusesForClearAsync(
            ["completed"], CancellationToken.None);

        Assert.Equal(1, deleted);
        Assert.Null(await context.QueueRepository.GetByUuidAsync("completed-really-clear", CancellationToken.None));
        Assert.DoesNotContain(
            await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 10, CancellationToken.None),
            item => item.QueueUuid == "completed-really-clear");
    }

    [Fact]
    public async Task DeleteAllTerminalAsync_DeletesPendingMoveTerminalRowsAndPreservesActive()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-pending-terminal", "Artist", "Pending", 44) with { Status = "completed" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-with-destination-terminal", "Artist", "Failed", 55) with { Status = "failed" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("queued-active-preserved", "Artist", "Active", 66) with { Status = "queued" },
            CancellationToken.None);

        var deleted = await context.QueueRepository.DeleteAllTerminalAsync(CancellationToken.None);

        Assert.Equal(2, deleted);
        Assert.Null(await context.QueueRepository.GetByUuidAsync("completed-pending-terminal", CancellationToken.None));
        Assert.Null(await context.QueueRepository.GetByUuidAsync("failed-with-destination-terminal", CancellationToken.None));
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("queued-active-preserved", CancellationToken.None));
    }

    [Fact]
    public async Task RequeueAsync_RestoresActivitiesVisibilityForClearedRow()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-hidden-retry", "Artist", "Retry", 77) with { Status = "failed" },
            CancellationToken.None);

        await context.QueueRepository.MarkActivitiesClearedByUuidAsync("failed-hidden-retry", CancellationToken.None);
        Assert.DoesNotContain(
            await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 10, CancellationToken.None),
            item => item.QueueUuid == "failed-hidden-retry");

        var requeued = await context.QueueRepository.RequeueAsync(
            "failed-hidden-retry",
            QueueRequeueOrigin.AutoRetry,
            CancellationToken.None);

        Assert.True(requeued);
        Assert.Contains(
            await context.QueueRepository.GetActivitiesTasksAsync(terminalItemLimit: 10, CancellationToken.None),
            item => item.QueueUuid == "failed-hidden-retry");
    }

    [Fact]
    public async Task RequeueAsync_BlocksCancelledItem_WhenOriginIsNotManual()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("cancelled-auto-block", "Artist", "Blocked", 42) with { Status = "canceled" },
            CancellationToken.None);

        var requeued = await context.QueueRepository.RequeueAsync(
            "cancelled-auto-block",
            QueueRequeueOrigin.AutoRetry,
            CancellationToken.None);

        Assert.False(requeued);
        var persisted = await context.QueueRepository.GetByUuidAsync("cancelled-auto-block", CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("canceled", persisted!.Status, ignoreCase: true);
    }

    [Fact]
    public async Task RequeueAsync_AllowsCancelledItem_WhenOriginIsManual()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("cancelled-manual-allow", "Artist", "Allowed", 42) with { Status = "canceled" },
            CancellationToken.None);

        var requeued = await context.QueueRepository.RequeueAsync(
            "cancelled-manual-allow",
            QueueRequeueOrigin.Manual,
            CancellationToken.None);

        Assert.True(requeued);
        var persisted = await context.QueueRepository.GetByUuidAsync("cancelled-manual-allow", CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("queued", persisted!.Status, ignoreCase: true);
    }

    [Fact]
    public async Task RequeueAsync_MonitoringOrigin_BlocksCancelledRow_ButRequeuesFailedRow()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("monitoring-cancelled-block", "Artist", "Blocked", 42) with { Status = "canceled" },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("monitoring-failed-allow", "Artist", "Allowed", 43) with { Status = "failed", Error = "provider timed out" },
            CancellationToken.None);

        Assert.False(await context.QueueRepository.RequeueAsync(
            "monitoring-cancelled-block",
            QueueRequeueOrigin.Monitoring,
            CancellationToken.None));
        var cancelled = await context.QueueRepository.GetByUuidAsync("monitoring-cancelled-block", CancellationToken.None);
        Assert.NotNull(cancelled);
        Assert.Equal("canceled", cancelled!.Status, ignoreCase: true);

        Assert.True(await context.QueueRepository.RequeueAsync(
            "monitoring-failed-allow",
            QueueRequeueOrigin.Monitoring,
            CancellationToken.None));
        var failed = await context.QueueRepository.GetByUuidAsync("monitoring-failed-allow", CancellationToken.None);
        Assert.NotNull(failed);
        Assert.Equal("queued", failed!.Status, ignoreCase: true);
    }

    [Fact]
    public async Task UpdateStatusAsync_DoesNotResurrectCancelledRow()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("cancelled-status-guard", "Artist", "Guard", 42) with { Status = "canceled" },
            CancellationToken.None);

        // Every late callback (failure, completion, dequeue, progress) must lose to the
        // durable cancellation; only a cancelled target may touch a cancelled row.
        foreach (var resurrectedStatus in new[] { "failed", "completed", "queued", "downloading", "retrying" })
        {
            await context.QueueRepository.UpdateStatusAsync(
                "cancelled-status-guard",
                resurrectedStatus,
                $"late {resurrectedStatus} callback",
                cancellationToken: CancellationToken.None);
            var persisted = await context.QueueRepository.GetByUuidAsync("cancelled-status-guard", CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal("canceled", persisted!.Status, ignoreCase: true);
            Assert.Null(persisted.Error);
        }

        // Cancelling an already cancelled row stays allowed and remains cancelled.
        await context.QueueRepository.UpdateStatusAsync("cancelled-status-guard", "canceled", cancellationToken: CancellationToken.None);
        var afterRecancel = await context.QueueRepository.GetByUuidAsync("cancelled-status-guard", CancellationToken.None);
        Assert.NotNull(afterRecancel);
        Assert.Equal("canceled", afterRecancel!.Status, ignoreCase: true);
    }

    [Fact]
    public async Task CancelledRow_IgnoresRetryArtifactMutations()
    {
        await using var context = await CreateContextAsync();
        const string originalPayload = """{"AutoIndex":1,"FallbackPlan":[{"StepId":"step-0","Engine":"deezer","Quality":"320"}]}""";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("cancelled-mutation-guard", "Artist", "Guard", 42) with
            {
                Status = "canceled",
                PayloadJson = originalPayload
            },
            CancellationToken.None);
        await context.QueueRepository.UpdateFinalDestinationsAsync(
            "cancelled-mutation-guard",
            """{"/library/a.flac":"/library/b.flac"}""",
            cancellationToken: CancellationToken.None);

        // A rejected automatic retry must not rewrite the cancelled row's payload,
        // engine or download artifacts while the row stays cancelled.
        await context.QueueRepository.UpdatePayloadAsync(
            "cancelled-mutation-guard",
            """{"AutoIndex":0,"FallbackPlan":[]}""",
            CancellationToken.None);
        await context.QueueRepository.UpdateEngineAsync("cancelled-mutation-guard", "qobuz", CancellationToken.None);
        await context.QueueRepository.UpdatePayloadAndEngineAsync(
            "cancelled-mutation-guard",
            "qobuz",
            """{"AutoIndex":0,"FallbackPlan":[]}""",
            CancellationToken.None);
        await context.QueueRepository.ClearRetryArtifactsAsync("cancelled-mutation-guard", CancellationToken.None);

        var persisted = await context.QueueRepository.GetByUuidAsync("cancelled-mutation-guard", CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("canceled", persisted!.Status, ignoreCase: true);
        Assert.Equal("deezer", persisted.Engine, ignoreCase: true);
        Assert.Equal(originalPayload, persisted.PayloadJson);
        Assert.Equal("""{"/library/a.flac":"/library/b.flac"}""", persisted.FinalDestinationsJson);
    }

    [Fact]
    public async Task ScheduleRetryAsync_RequeuesAsQueuedAndStaysRunnable()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("durable-retry", "Artist", "Retry", null) with { Status = "failed" },
            CancellationToken.None);

        var scheduled = await context.QueueRepository.ScheduleRetryAsync(
            "durable-retry",
            "qobuz",
            "temporary provider failure",
            maxAttempts: 3,
            CancellationToken.None);

        Assert.True(scheduled);
        // There is no scheduled-retry state: the row is queued and runnable again, ordered
        // by its pass counter behind files awaiting their first attempt.
        Assert.Equal("queued", (await context.QueueRepository.GetByUuidAsync("durable-retry", CancellationToken.None))!.Status);
        Assert.Equal(1, await context.QueueRepository.GetRunnableDownloadCountAsync(CancellationToken.None));
        var persisted = await context.QueueRepository.GetByUuidAsync("durable-retry", CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal("temporary provider failure", persisted!.Error);

        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            "durable-retry", "failed", "second execution failed", cancellationToken: CancellationToken.None));
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            "durable-retry",
            "qobuz",
            "second temporary failure",
            maxAttempts: 2,
            CancellationToken.None));
        // The row is queued (not failed) between attempts while budget remains.
        var second = (await context.QueueRepository.GetByUuidAsync("durable-retry", CancellationToken.None))!;
        Assert.Equal("queued", second.Status);
        Assert.Equal(2, second.RetryAttemptCount);
    }

    [Fact]
    public async Task UpdateStatusAsync_ReservesOneHundredPercentForCompletedAudio()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("validation-progress", "Artist", "Validation", null),
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "validation-progress",
            "running",
            progress: 100,
            cancellationToken: CancellationToken.None);
        var running = await context.QueueRepository.GetByUuidAsync("validation-progress", CancellationToken.None);
        Assert.Equal(95, running!.Progress);

        await context.QueueRepository.UpdateStatusAsync(
            "validation-progress",
            "completed",
            progress: 95,
            cancellationToken: CancellationToken.None);
        var completed = await context.QueueRepository.GetByUuidAsync("validation-progress", CancellationToken.None);
        Assert.Equal(100, completed!.Progress);
    }

    [Fact]
    public async Task UpdateStatusAsync_StagingCleanupRunsForUnavailableRow()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        var downloadRoot = Path.Join(context.TempRoot, "downloads");
        var albumFolder = Path.Join(downloadRoot, "Artist", "Album");
        Directory.CreateDirectory(albumFolder);
        var audioPath = Path.Join(albumFolder, "Track.flac");
        await File.WriteAllTextAsync(audioPath, "audio", CancellationToken.None);
        var payloadJson = $$"""
        {
          "filePath": "{{audioPath}}",
          "files": [
            { "path": "{{audioPath}}" }
          ]
        }
        """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("unavailable-staging-cleanup", "Artist", "Track", 120) with { PayloadJson = payloadJson },
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "unavailable-staging-cleanup",
            "unavailable",
            "Track not available from any source.",
            cancellationToken: CancellationToken.None);

        var item = await context.QueueRepository.GetByUuidAsync("unavailable-staging-cleanup", CancellationToken.None);

        Assert.NotNull(item);
        Assert.Equal("completed", await ReadStagingCleanupStatusAsync(context.QueueDbPath, "unavailable-staging-cleanup"));
        Assert.False(File.Exists(audioPath));
        Assert.False(Directory.Exists(albumFolder));
    }

    [Fact]
    public async Task DeleteClearableByUuidAsync_DeletesUnavailableRowWithDestinationFolder()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("unavailable-deletable", "Artist", "Track", 121),
            CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            "unavailable-deletable",
            "unavailable",
            "Track not available from any source.",
            cancellationToken: CancellationToken.None);

        var deleted = await context.QueueRepository.DeleteClearableByUuidAsync(
            "unavailable-deletable",
            CancellationToken.None);

        Assert.Equal(1, deleted);
        Assert.Null(await context.QueueRepository.GetByUuidAsync("unavailable-deletable", CancellationToken.None));
    }

    [Fact]
    public async Task DeleteClearableByUuidAsync_PreservesUnavailableRowUntilStagingCleanupSettles()
    {
        // Without the staging cleanup service no cleanup status is recorded, so the gate must still
        // refuse the delete rather than orphan the row's staging files.
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("unavailable-uncleaned", "Artist", "Track", 122),
            CancellationToken.None);
        await context.QueueRepository.UpdateStatusAsync(
            "unavailable-uncleaned",
            "unavailable",
            "Track not available from any source.",
            cancellationToken: CancellationToken.None);

        var deleted = await context.QueueRepository.DeleteClearableByUuidAsync(
            "unavailable-uncleaned",
            CancellationToken.None);

        Assert.Equal(0, deleted);
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("unavailable-uncleaned", CancellationToken.None));
    }

    [Fact]
    public async Task UpdateQueueMetadataAsync_ProtectsCompletedRowWhenDestinationIsRecovered()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-recovered-destination", "Artist", "Recovered", null) with { Status = "completed" },
            CancellationToken.None);

        await context.QueueRepository.UpdateQueueMetadataAsync(
            "completed-recovered-destination",
            qualityRank: null,
            contentType: "stereo",
            destinationFolderId: 77,
            cancellationToken: CancellationToken.None);

        var blockedDeleteCount = await context.QueueRepository.DeleteClearableByStatusAsync("completed", CancellationToken.None);

        Assert.Equal(0, blockedDeleteCount);
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("completed-recovered-destination", CancellationToken.None));
    }

    [Fact]
    public async Task UpdateQueueIdentityAsync_ReplacesStaleIdentityColumnsAndPayload()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("identity-refresh", "Old Artist", "Old Title", 10) with
            {
                Engine = "qobuz",
                Isrc = "OLDISRC12345",
                AppleTrackId = "old-apple",
                DurationMs = 100000,
                QualityRank = 1,
                PayloadJson = """{"SourceService":"qobuz","Isrc":"OLDISRC12345"}"""
            },
            CancellationToken.None);

        var existing = await context.QueueRepository.GetByUuidAsync("identity-refresh", CancellationToken.None);
        Assert.NotNull(existing);

        await context.QueueRepository.UpdateQueueIdentityAsync(
            existing! with
            {
                Engine = "qobuz",
                ArtistName = "Benzema & Dyana Cods",
                TrackTitle = "101%",
                Isrc = "QZPYN2262797",
                AppleTrackId = "1658724857",
                DurationMs = 173845,
                DestinationFolderId = 20,
                QualityRank = 27,
                ContentType = "stereo",
                PayloadJson = """{"SourceService":"apple","Isrc":"QZPYN2262797","SourceUrl":"https://music.apple.com/ke/album/101/1658724362?i=1658724857"}"""
            },
            CancellationToken.None);

        var refreshed = await context.QueueRepository.GetByUuidAsync("identity-refresh", CancellationToken.None);

        Assert.NotNull(refreshed);
        Assert.Equal("Benzema & Dyana Cods", refreshed!.ArtistName);
        Assert.Equal("101%", refreshed.TrackTitle);
        Assert.Equal("QZPYN2262797", refreshed.Isrc);
        Assert.Equal("1658724857", refreshed.AppleTrackId);
        Assert.Equal(173845, refreshed.DurationMs);
        Assert.Equal(20, refreshed.DestinationFolderId);
        Assert.Equal(27, refreshed.QualityRank);
        Assert.Contains("\"SourceService\":\"apple\"", refreshed.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("\"Isrc\":\"QZPYN2262797\"", refreshed.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("OLDISRC12345", refreshed.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateStatusAsync_FailedItemDeletesOnlyStagingFilesAndKeepsDestinationFolderId()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        var downloadRoot = Path.Join(context.TempRoot, "downloads");
        var albumFolder = Path.Join(downloadRoot, "Artist", "Album");
        Directory.CreateDirectory(albumFolder);
        var audioPath = Path.Join(albumFolder, "Track.flac");
        var lyricPath = Path.Join(albumFolder, "Track.lrc");
        await File.WriteAllTextAsync(audioPath, "audio", CancellationToken.None);
        await File.WriteAllTextAsync(lyricPath, "lyrics", CancellationToken.None);
        var payloadJson = $$"""
        {
          "filePath": "{{audioPath}}",
          "files": [
            { "path": "{{audioPath}}" },
            { "path": "{{lyricPath}}" }
          ],
          "extrasPath": "{{albumFolder}}"
        }
        """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-staging-cleanup", "Artist", "Track", 99) with { PayloadJson = payloadJson },
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "failed-staging-cleanup",
            "failed",
            "temporary failure",
            cancellationToken: CancellationToken.None);

        var item = await context.QueueRepository.GetByUuidAsync("failed-staging-cleanup", CancellationToken.None);
        Assert.NotNull(item);
        Assert.Equal(99, item.DestinationFolderId);
        Assert.False(File.Exists(audioPath));
        Assert.False(File.Exists(lyricPath));
        Assert.False(Directory.Exists(albumFolder));
        Assert.True(Directory.Exists(downloadRoot));

        var deleted = await context.QueueRepository.DeleteClearableByUuidAsync("failed-staging-cleanup", CancellationToken.None);

        Assert.Equal(1, deleted);
    }

    [Fact]
    public async Task UpdateStatusAsync_StagingCleanupDeletesSameBasenameSidecars()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        var downloadRoot = Path.Join(context.TempRoot, "downloads");
        var albumFolder = Path.Join(downloadRoot, "Artist", "Album");
        Directory.CreateDirectory(albumFolder);
        var audioPath = Path.Join(albumFolder, "Track.flac");
        var ttmlPath = Path.Join(albumFolder, "Track.ttml");
        var tempPath = audioPath + ".tmp";
        await File.WriteAllTextAsync(audioPath, "audio", CancellationToken.None);
        await File.WriteAllTextAsync(ttmlPath, "lyrics", CancellationToken.None);
        await File.WriteAllTextAsync(tempPath, "partial", CancellationToken.None);
        var payloadJson = $$"""
        {
          "filePath": "{{audioPath}}",
          "files": [
            { "path": "{{audioPath}}" }
          ]
        }
        """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-sidecar-cleanup", "Artist", "Track", 99) with { PayloadJson = payloadJson },
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "failed-sidecar-cleanup",
            "failed",
            "temporary failure",
            cancellationToken: CancellationToken.None);

        Assert.False(File.Exists(audioPath));
        Assert.False(File.Exists(ttmlPath));
        Assert.False(File.Exists(tempPath));
        Assert.False(Directory.Exists(albumFolder));
    }

    [Fact]
    public async Task UpdateStatusAsync_StagingCleanupRefusesPathsOutsideDownloadRoot()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        var outsideFolder = Path.Join(context.TempRoot, "library", "Artist");
        Directory.CreateDirectory(outsideFolder);
        var outsidePath = Path.Join(outsideFolder, "Track.flac");
        await File.WriteAllTextAsync(outsidePath, "audio", CancellationToken.None);
        var payloadJson = $$"""
        {
          "filePath": "{{outsidePath}}",
          "files": [
            { "path": "{{outsidePath}}" }
          ],
          "extrasPath": "{{outsideFolder}}"
        }
        """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-outside-root", "Artist", "Track", 100) with { PayloadJson = payloadJson },
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "failed-outside-root",
            "failed",
            "temporary failure",
            cancellationToken: CancellationToken.None);

        var item = await context.QueueRepository.GetByUuidAsync("failed-outside-root", CancellationToken.None);
        Assert.NotNull(item);
        Assert.Equal(100, item.DestinationFolderId);
        Assert.True(File.Exists(outsidePath));
        Assert.True(Directory.Exists(outsideFolder));

        var deleted = await context.QueueRepository.DeleteClearableByUuidAsync("failed-outside-root", CancellationToken.None);

        Assert.Equal(0, deleted);
        Assert.NotNull(await context.QueueRepository.GetByUuidAsync("failed-outside-root", CancellationToken.None));
    }

    [Fact]
    public async Task UpdateStatusAsync_StagingCleanupReadsPathPropertiesCaseInsensitively()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        var downloadRoot = Path.Join(context.TempRoot, "downloads");
        var albumFolder = Path.Join(downloadRoot, "Artist", "Album");
        Directory.CreateDirectory(albumFolder);
        var audioPath = Path.Join(albumFolder, "Track.flac");
        await File.WriteAllTextAsync(audioPath, "audio", CancellationToken.None);
        var payloadJson = $$"""
        {
          "FilePath": "{{audioPath}}",
          "Files": [
            { "Path": "{{audioPath}}" }
          ],
          "ExtrasPath": "{{albumFolder}}"
        }
        """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-cased-paths", "Artist", "Track", 101) with { PayloadJson = payloadJson },
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "failed-cased-paths",
            "failed",
            "temporary failure",
            cancellationToken: CancellationToken.None);

        Assert.False(File.Exists(audioPath));
        Assert.False(Directory.Exists(albumFolder));
    }

    [Fact]
    public async Task UpdateStatusAsync_StagingCleanupRefusesSymlinkTraversal()
    {
        await using var context = await CreateContextAsync(enableStagingCleanup: true);
        var downloadRoot = Path.Join(context.TempRoot, "downloads");
        var outsideFolder = Path.Join(context.TempRoot, "library-target");
        Directory.CreateDirectory(outsideFolder);
        var linkPath = Path.Join(downloadRoot, "linked-library");
        try
        {
            Directory.CreateSymbolicLink(linkPath, outsideFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        var outsidePathThroughLink = Path.Join(linkPath, "Track.flac");
        await File.WriteAllTextAsync(outsidePathThroughLink, "audio", CancellationToken.None);
        var payloadJson = $$"""
        {
          "filePath": "{{outsidePathThroughLink}}",
          "files": [
            { "path": "{{outsidePathThroughLink}}" }
          ]
        }
        """;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("failed-symlink-root", "Artist", "Track", 102) with { PayloadJson = payloadJson },
            CancellationToken.None);

        await context.QueueRepository.UpdateStatusAsync(
            "failed-symlink-root",
            "failed",
            "temporary failure",
            cancellationToken: CancellationToken.None);

        Assert.True(File.Exists(Path.Join(outsideFolder, "Track.flac")));
        Assert.Equal(0, await context.QueueRepository.DeleteClearableByUuidAsync("failed-symlink-root", CancellationToken.None));
    }

    private static Task<TestContext> CreateContextAsync(bool enableStagingCleanup = false)
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-queue-duplicate-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        var downloadRoot = Path.Join(tempRoot, "downloads");
        Directory.CreateDirectory(downloadRoot);

        var queueDbPath = Path.Join(tempRoot, "queue.db");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={queueDbPath}",
                ["DataDirectory"] = tempRoot
            })
            .Build();

        var cleanupService = enableStagingCleanup
            ? new DownloadStagingCleanupService(
                NullLogger<DownloadStagingCleanupService>.Instance,
                downloadRootOverride: downloadRoot)
            : null;
        var queueRepository = new DownloadQueueRepository(
            config,
            NullLogger<DownloadQueueRepository>.Instance,
            cleanupService);
        return Task.FromResult(new TestContext(tempRoot, config, queueRepository, queueDbPath));
    }

    private static async Task<string?> ReadStagingCleanupStatusAsync(string queueDbPath, string queueUuid)
    {
        await using var connection = new SqliteConnection($"Data Source={queueDbPath}");
        await connection.OpenAsync();
        const string sql = "SELECT staging_cleanup_status FROM download_task WHERE queue_uuid = @queueUuid LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        return await command.ExecuteScalarAsync() as string;
    }

    private static DownloadQueueItem CreateQueueItem(
        string queueUuid,
        string artist,
        string title,
        long? destinationFolderId,
        string? deezerTrackId = null,
        string? deezerAlbumId = null,
        string? deezerArtistId = null,
        string? spotifyTrackId = null,
        string? spotifyAlbumId = null,
        string? spotifyArtistId = null,
        string? appleTrackId = null,
        string? appleAlbumId = null,
        string? appleArtistId = null)
    {
        return new DownloadQueueItem(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: "deezer",
            ArtistName: artist,
            TrackTitle: title,
            Isrc: null,
            DeezerTrackId: deezerTrackId,
            DeezerAlbumId: deezerAlbumId,
            DeezerArtistId: deezerArtistId,
            SpotifyTrackId: spotifyTrackId,
            SpotifyAlbumId: spotifyAlbumId,
            SpotifyArtistId: spotifyArtistId,
            AppleTrackId: appleTrackId,
            AppleAlbumId: appleAlbumId,
            AppleArtistId: appleArtistId,
            DurationMs: null,
            DestinationFolderId: destinationFolderId,
            QualityRank: null,
            QueueOrder: null,
            ContentType: "stereo",
            Status: "queued",
            PayloadJson: null,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    // ---- Task 3: bounded cycles and the user's configured retry delays ----

    private static async Task<double> ReadRetrySecondsAsync(TestContext context, string queueUuid)
    {
        await using var db = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT (julianday(retry_next_at) - julianday('now')) * 86400.0 FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", queueUuid);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? -1 : Convert.ToDouble(value);
    }

    [Fact]
    public async Task ScheduleRetryAsync_IncrementsThePassCounterUntilTheBudgetIsSpent()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("delay-test", "Artist", "Retry", null) with { Status = "failed" }, CancellationToken.None);

        // A failed attempt returns straight to the queued state; the pass counter decides
        // ordering and there is no per-retry timer. MaxRetries=3 allows three requeues.
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("delay-test", "qobuz", "first", 3,
                RetryDelaySeconds: 3, RetryDelayIncrease: 5), CancellationToken.None));
        var first = (await context.QueueRepository.GetByUuidAsync("delay-test", CancellationToken.None))!;
        Assert.Equal("queued", first.Status);
        Assert.Equal(1, first.RetryAttemptCount);
        Assert.Null(first.RetryNextAtUtc);

        // Between passes the row executes and fails again, returning to the failed state
        // before the next requeue — exactly the real lifecycle.
        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            "delay-test", "failed", "second execution failed", cancellationToken: CancellationToken.None));
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("delay-test", "qobuz", "second", 3,
                RetryDelaySeconds: 3, RetryDelayIncrease: 5), CancellationToken.None));
        Assert.Equal(2, (await context.QueueRepository.GetByUuidAsync("delay-test", CancellationToken.None))!.RetryAttemptCount);

        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            "delay-test", "failed", "third execution failed", cancellationToken: CancellationToken.None));
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("delay-test", "qobuz", "third", 3,
                RetryDelaySeconds: 3, RetryDelayIncrease: 5), CancellationToken.None));
        Assert.Equal(3, (await context.QueueRepository.GetByUuidAsync("delay-test", CancellationToken.None))!.RetryAttemptCount);

        // The budget is spent: the final run is over and nothing requeues the row.
        Assert.False(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("delay-test", "qobuz", "fourth", 3,
                RetryDelaySeconds: 3, RetryDelayIncrease: 5), CancellationToken.None));
        var spent = (await context.QueueRepository.GetByUuidAsync("delay-test", CancellationToken.None))!;
        Assert.Equal(3, spent.RetryAttemptCount);
        Assert.Equal("queued", spent.Status);
    }

    [Fact]
    public async Task DeferRetryAsync_HoldsRowInQueueAndReentersFreshOnDue()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("defer-test", "Artist", "Retry", null) with { Status = "failed" }, CancellationToken.None);
        Assert.True(await context.QueueRepository.ScheduleRetryAsync("defer-test", "qobuz", "real failure", 3, CancellationToken.None));
        Assert.Equal(1L, await ReadRetryAttemptCountAsync(context, "defer-test"));
        var orderBefore = (await context.QueueRepository.GetByUuidAsync("defer-test", CancellationToken.None))!.QueueOrder;

        // A provider cooldown holds the row in the QUEUED state with a future eligibility
        // instant, re-entering with a fresh pass budget while KEEPING its queued position:
        // a retry never moves a file.
        var cooldownEnd = DateTimeOffset.UtcNow.AddSeconds(40);
        Assert.True(await context.QueueRepository.DeferRetryAsync(
            "defer-test", "origin cooling down", cooldownEnd, 3, CancellationToken.None));
        var deferred = (await context.QueueRepository.GetByUuidAsync("defer-test", CancellationToken.None))!;
        Assert.Equal("queued", deferred.Status);
        Assert.Equal(orderBefore, deferred.QueueOrder);
        Assert.InRange(await ReadRetrySecondsAsync(context, "defer-test"), 38.0, 41.0);
        Assert.Equal(0L, await ReadRetryAttemptCountAsync(context, "defer-test"));

        // The gated row is not dequeueable until its cooldown expires.
        Assert.Null(await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
        Assert.NotNull(await context.QueueRepository.GetEarliestRetryDueUtcAsync(CancellationToken.None));

        // Once due, the fresh entry is dequeued normally.
        await BackdateRetryDeadlineAsync(context, "defer-test");
        var due = (await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None))!;
        Assert.Equal("defer-test", due.QueueUuid);
    }

    [Fact]
    public async Task DeferRetryAsync_ReentersFreshLikeAFirstTimeEntry()
    {
        await using var context = await CreateContextAsync();
        // A queued row waiting out a cooldown re-enters fresh even when its counter was spent
        // earlier: the deferral is a brand-new first-time entry.
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("defer-hold", "Artist", "Retry", null) with { Status = "queued" }, CancellationToken.None);
        await context.QueueRepository.SetRetryAttemptCountAsync("defer-hold", 3, CancellationToken.None);
        Assert.True(await context.QueueRepository.DeferRetryAsync(
            "defer-hold", "origin cooling down", DateTimeOffset.UtcNow.AddSeconds(30), 0, CancellationToken.None));
        Assert.Equal(0L, await ReadRetryAttemptCountAsync(context, "defer-hold"));

        // A FAILED row also re-enters fresh when a cooldown arrives: deferred retries are
        // first-time queue entries, not a fourth pass of the spent cycle.
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("defer-cap", "Artist", "Retry Cap", null) with { Status = "failed" }, CancellationToken.None);
        await context.QueueRepository.SetRetryAttemptCountAsync("defer-cap", 2, CancellationToken.None);
        var capOrderBefore = (await context.QueueRepository.GetByUuidAsync("defer-cap", CancellationToken.None))!.QueueOrder;
        Assert.True(await context.QueueRepository.DeferRetryAsync(
            "defer-cap", "origin cooling down", DateTimeOffset.UtcNow.AddSeconds(30), 2, CancellationToken.None));
        var deferred = (await context.QueueRepository.GetByUuidAsync("defer-cap", CancellationToken.None))!;
        Assert.Equal("queued", deferred.Status);
        Assert.Equal(0, deferred.RetryAttemptCount);
        Assert.Equal(capOrderBefore, deferred.QueueOrder);
        Assert.NotNull(deferred.RetryNextAtUtc);

        // A live execution defers the same way.
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("defer-live", "Artist", "Retry Live", null) with { Status = "running" }, CancellationToken.None);
        Assert.True(await context.QueueRepository.DeferRetryAsync(
            "defer-live", "origin cooling down", DateTimeOffset.UtcNow.AddSeconds(30), 2, CancellationToken.None));
        var live = (await context.QueueRepository.GetByUuidAsync("defer-live", CancellationToken.None))!;
        Assert.Equal("queued", live.Status);
        Assert.Equal(0, live.RetryAttemptCount);
        Assert.NotNull(live.RetryNextAtUtc);
    }

    [Fact]
    public async Task DeferRetryAsync_DoesNotPullAnAlreadyLaterDueTimeForward()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("defer-forward", "Artist", "Retry", null) with { Status = "failed" }, CancellationToken.None);

        Assert.True(await context.QueueRepository.DeferRetryAsync(
            "defer-forward", "longer cooldown", DateTimeOffset.UtcNow.AddSeconds(60), 3, CancellationToken.None));

        // A shorter later cooldown never pulls the existing wait forward.
        Assert.True(await context.QueueRepository.DeferRetryAsync(
            "defer-forward", "shorter cooldown", DateTimeOffset.UtcNow.AddSeconds(5), 3, CancellationToken.None));

        Assert.InRange(await ReadRetrySecondsAsync(context, "defer-forward"), 58.0, 61.0);
        // Each deferral re-enters fresh: the pass budget restarts, not accumulates.
        Assert.Equal(0L, await ReadRetryAttemptCountAsync(context, "defer-forward"));
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("canceled")]
    [InlineData("completed")]
    public async Task DeferRetryAsync_LateCooldownAfterSettledRow_DoesNotResurrectIt(string settledStatus)
    {
        await using var context = await CreateContextAsync();
        var uuid = "defer-settled-" + settledStatus;
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(uuid, "Artist", "Retry", null) with { Status = "running" }, CancellationToken.None);

        // Processing begins, then the user settles the row (pause/cancel/complete). A provider
        // cooldown notification that arrives late must not overwrite that settled lifecycle.
        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            uuid, settledStatus, cancellationToken: CancellationToken.None));

        Assert.False(await context.QueueRepository.DeferRetryAsync(
            uuid, "late provider cooldown", DateTimeOffset.UtcNow.AddSeconds(40), 3, CancellationToken.None));

        var row = (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!;
        Assert.Equal(settledStatus, row.Status);
        Assert.False(await context.QueueRepository.HasScheduledRetriesAsync(CancellationToken.None));
        Assert.Equal(0L, await ReadRetryAttemptCountAsync(context, uuid));
        Assert.Null(await context.QueueRepository.GetEarliestRetryDueUtcAsync(CancellationToken.None));
        Assert.Null(await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
    }

    [Fact]
    public async Task DeferRetryAsync_LateCooldownAfterUserPause_LeavesRowPausedAndNotScheduled()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("defer-paused", "Artist", "Retry", null) with { Status = "running" }, CancellationToken.None);
        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            "defer-paused", "paused", cancellationToken: CancellationToken.None));

        // The scheduler call is refused; a refused deferral must not signal retry work or
        // change the durable retry state.
        Assert.False(await context.QueueRepository.DeferRetryAsync(
            "defer-paused", "cooldown after pause", DateTimeOffset.UtcNow.AddSeconds(40), 3, CancellationToken.None));

        Assert.Equal("paused", (await context.QueueRepository.GetByUuidAsync("defer-paused", CancellationToken.None))!.Status);
        Assert.False(await context.QueueRepository.HasScheduledRetriesAsync(CancellationToken.None));
        Assert.Null(await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None));
    }

    private static async Task<long> ReadRetryAttemptCountAsync(TestContext context, string queueUuid)
    {
        await using var db = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT retry_attempt_count FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", queueUuid);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ScheduleRetryAsync_MaxRetriesZeroSchedulesNothing()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("no-retry", "Artist", "Retry", null) with { Status = "failed" }, CancellationToken.None);

        Assert.False(await context.QueueRepository.ScheduleRetryAsync("no-retry", "qobuz", "failure", 0, CancellationToken.None));
        Assert.Equal("failed", (await context.QueueRepository.GetByUuidAsync("no-retry", CancellationToken.None))!.Status);
        Assert.False(await context.QueueRepository.HasScheduledRetriesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ScheduleMatrixLookupRetryAsync_NinthExecutionBecomesUnavailable()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("matrix-nine", "Artist", "Matrix", null) with { Status = "failed" },
            CancellationToken.None);
        var orderBefore = (await context.QueueRepository.GetByUuidAsync("matrix-nine", CancellationToken.None))!.QueueOrder;

        for (var execution = 1; execution <= 8; execution++)
        {
            var result = await context.QueueRepository.ScheduleMatrixLookupRetryAsync(
                "matrix-nine", "qobuz", "catalog lookup failed",
                DateTimeOffset.UtcNow.AddHours(6), CancellationToken.None);
            Assert.Equal(DownloadQueueRepository.MatrixLookupScheduleResult.Scheduled, result);
            var scheduled = (await context.QueueRepository.GetByUuidAsync("matrix-nine", CancellationToken.None))!;
            // A matrix recheck waits in the QUEUED state with a future eligibility instant,
            // keeping its queued position.
            Assert.Equal("queued", scheduled.Status);
            Assert.Equal(execution, scheduled.MatrixLookupFailureCount);
            Assert.NotNull(scheduled.RetryNextAtUtc);
            Assert.Equal(0, scheduled.RetryAttemptCount);
            Assert.Equal(orderBefore, scheduled.QueueOrder);
        }

        var ninth = await context.QueueRepository.ScheduleMatrixLookupRetryAsync(
            "matrix-nine", "qobuz", "catalog lookup failed",
            DateTimeOffset.UtcNow.AddHours(6), CancellationToken.None);
        Assert.Equal(DownloadQueueRepository.MatrixLookupScheduleResult.ExhaustedUnavailable, ninth);
        var exhausted = (await context.QueueRepository.GetByUuidAsync("matrix-nine", CancellationToken.None))!;
        Assert.Equal("unavailable", exhausted.Status);
        Assert.Equal(9, exhausted.MatrixLookupFailureCount);
        Assert.Null(exhausted.RetryNextAtUtc);

        Assert.Equal(DownloadQueueRepository.MatrixLookupScheduleResult.NotEligible,
            await context.QueueRepository.ScheduleMatrixLookupRetryAsync(
                "matrix-nine", "qobuz", "catalog lookup failed",
                DateTimeOffset.UtcNow.AddHours(6), CancellationToken.None));
    }

    [Fact]
    public async Task ScheduleRetryAsync_OrdinaryRetryClearsMatrixStreak()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("matrix-then-fast", "Artist", "Matrix Then Fast", null) with { Status = "failed" },
            CancellationToken.None);

        Assert.Equal(
            DownloadQueueRepository.MatrixLookupScheduleResult.Scheduled,
            await context.QueueRepository.ScheduleMatrixLookupRetryAsync(
                "matrix-then-fast", "qobuz", "catalog lookup failed",
                DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None));
        var matrixWait = (await context.QueueRepository.GetByUuidAsync("matrix-then-fast", CancellationToken.None))!;
        Assert.Equal(1, matrixWait.MatrixLookupFailureCount);
        Assert.Equal("matrix_lookup_failed", matrixWait.RetryReason);
        Assert.Equal("queued", matrixWait.Status);

        // The gated recheck is not dequeueable until due; after its deadline passes the worker
        // dequeues the fresh entry and the recheck execution answers with an ordinary failure,
        // so its fast retry ends the consecutive matrix streak.
        await BackdateRetryDeadlineAsync(context, "matrix-then-fast");
        var dequeued = (await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None))!;
        Assert.Equal("matrix-then-fast", dequeued.QueueUuid);

        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            "matrix-then-fast", "qobuz", "download failed", 1, CancellationToken.None));
        var ordinaryWait = (await context.QueueRepository.GetByUuidAsync("matrix-then-fast", CancellationToken.None))!;
        Assert.Equal(1, ordinaryWait.RetryAttemptCount);
        Assert.Equal("download failed", ordinaryWait.RetryReason);
        Assert.Equal(0, ordinaryWait.MatrixLookupFailureCount);
    }

    [Fact]
    public async Task TryRequeueVerifiedRetryAsync_ConsumesEachEpochOnceAndReentersFresh()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("verified-epoch", "Artist", "Verified", null) with { Status = "failed" },
            CancellationToken.None);
        var orderBefore = (await context.QueueRepository.GetByUuidAsync("verified-epoch", CancellationToken.None))!.QueueOrder;

        var firstEpoch = DateTimeOffset.UtcNow;
        var observed = (await context.QueueRepository.GetByUuidAsync("verified-epoch", CancellationToken.None))!;
        Assert.True(await context.QueueRepository.TryRequeueVerifiedRetryAsync(
            observed, null, null, 3, firstEpoch, CancellationToken.None));
        var released = (await context.QueueRepository.GetByUuidAsync("verified-epoch", CancellationToken.None))!;
        Assert.Equal("queued", released.Status);
        // A verified release never moves the file: the queued position is preserved.
        Assert.Equal(orderBefore, released.QueueOrder);
        Assert.Equal(0, released.RetryAttemptCount);

        // The epoch was consumed by the release: replaying it must not reopen the row.
        Assert.False(await context.QueueRepository.TryRequeueVerifiedRetryAsync(
            released, null, null, 3, firstEpoch, CancellationToken.None));

        // A second failure with a later epoch is releasable once.
        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            "verified-epoch", "failed", "failed again", cancellationToken: CancellationToken.None));
        var secondObserved = (await context.QueueRepository.GetByUuidAsync("verified-epoch", CancellationToken.None))!;
        var secondEpoch = DateTimeOffset.UtcNow.AddSeconds(1);
        Assert.False(await context.QueueRepository.TryRequeueVerifiedRetryAsync(
            secondObserved, null, null, 3, firstEpoch, CancellationToken.None));
        Assert.True(await context.QueueRepository.TryRequeueVerifiedRetryAsync(
            secondObserved, null, null, 3, secondEpoch, CancellationToken.None));
        var secondRelease = (await context.QueueRepository.GetByUuidAsync("verified-epoch", CancellationToken.None))!;
        Assert.Equal("queued", secondRelease.Status);
        Assert.Equal(0, secondRelease.RetryAttemptCount);
    }

    private static async Task BackdateRetryDeadlineAsync(TestContext context, string queueUuid)
    {
        await using var db = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET retry_next_at = '2000-01-01T00:00:00.000Z' WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", queueUuid);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ScheduleRetryAsync_ConfiguredDelayCreatesNoGateButProviderMinimumDoes()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("min-delay", "Artist", "Retry", null) with { Status = "failed" }, CancellationToken.None);

        // The configured retry delay settings are legacy: a requeued failure is eligible for
        // the pass ordering without a timer. A provider-imposed minimum delay gates the row
        // in the queued state until the window passes.
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("min-delay", "qobuz", "rate limited", 3,
                RetryDelaySeconds: 3, RetryDelayIncrease: 5),
            CancellationToken.None));
        var requeued = (await context.QueueRepository.GetByUuidAsync("min-delay", CancellationToken.None))!;
        Assert.Equal("queued", requeued.Status);
        Assert.Null(requeued.RetryNextAtUtc);

        await context.QueueRepository.UpdateStatusAsync("min-delay", "failed", "again", cancellationToken: CancellationToken.None);
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("min-delay", "qobuz", "rate limited", 3,
                MinimumDelay: TimeSpan.FromSeconds(30)),
            CancellationToken.None));
        var gated = (await context.QueueRepository.GetByUuidAsync("min-delay", CancellationToken.None))!;
        Assert.Equal("queued", gated.Status);
        Assert.NotNull(gated.RetryNextAtUtc);
        Assert.InRange(await ReadRetrySecondsAsync(context, "min-delay"), 29.0, 31.5);
    }

    [Fact]
    public async Task ScheduledRetryState_IsHydratedIntoQueueReads()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("retry-hydration", "Artist", "Retry", null) with { Status = "failed" },
            CancellationToken.None);

        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("retry-hydration", "qobuz", "provider rate limited", 3),
            CancellationToken.None));

        var direct = await context.QueueRepository.GetByUuidAsync("retry-hydration", CancellationToken.None);
        Assert.NotNull(direct);
        Assert.Equal(1, direct!.RetryAttemptCount);
        Assert.Equal("provider rate limited", direct.RetryReason);
        Assert.Equal("queued", direct.Status);

        var activity = Assert.Single(await context.QueueRepository.GetActivitiesTasksAsync(10, CancellationToken.None));
        Assert.Equal(1, activity.RetryAttemptCount);
        Assert.Equal("provider rate limited", activity.RetryReason);
        Assert.Equal("queued", activity.Status);
    }

    [Fact]
    public async Task ScheduleRetryAsync_DoesNotReopenCancelledOrCompletedRows()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("cancelled-retry", "Artist", "Retry", null) with { Status = "canceled" }, CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("completed-retry", "Artist", "Retry", null) with { Status = "completed" }, CancellationToken.None);

        Assert.False(await context.QueueRepository.ScheduleRetryAsync("cancelled-retry", "qobuz", "x", 3, CancellationToken.None));
        Assert.False(await context.QueueRepository.ScheduleRetryAsync("completed-retry", "qobuz", "x", 3, CancellationToken.None));
    }

    [Fact]
    public async Task ProgressGeneration_AdvancesAtAttemptBoundariesAndRejectsStaleWrites()
    {
        await using var context = await CreateContextAsync();
        var uuid = "progress-generation";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(uuid, "Artist", "Track", null) with { Status = "running", Progress = 80, Downloaded = 1, Failed = 0 },
            CancellationToken.None);

        var observedEvents = new List<DownloadQueueRepository.QueueStateChangedEvent>();
        void OnQueueStateChanged(DownloadQueueRepository.QueueStateChangedEvent change)
        {
            if (string.Equals(change.QueueUuid, uuid, StringComparison.Ordinal))
            {
                observedEvents.Add(change);
            }
        }

        DownloadQueueRepository.QueueStateChanged += OnQueueStateChanged;
        try
        {
            // Ending the attempt schedules the next one: progress resets and the generation advances.
            Assert.True(await context.QueueRepository.ScheduleRetryAsync(
                new DownloadQueueRetryRequest(uuid, "qobuz", "provider failed", 3,
                    RetryDelaySeconds: 0, RetryDelayIncrease: 0),
                CancellationToken.None));
            var waiting = (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!;
            Assert.Equal(1L, waiting.ProgressGeneration);
            Assert.Equal(0d, waiting.Progress ?? -1);
            Assert.Equal(0, waiting.Downloaded ?? -1);
            var scheduledEvent = Assert.Single(observedEvents, e => e.Status == "queued");
            Assert.Equal(1L, scheduledEvent.ProgressGeneration);
            Assert.Equal(0d, scheduledEvent.Progress ?? -1);

            // Deferring extends the wait and re-enters fresh: a new attempt boundary.
            Assert.True(await context.QueueRepository.DeferRetryAsync(
                uuid, "longer cooldown", DateTimeOffset.UtcNow.AddMinutes(5), 3, CancellationToken.None));
            Assert.Equal(2L, (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!.ProgressGeneration);

            // A late progress callback from the finished attempt cannot write into the row.
            Assert.False(await context.QueueRepository.UpdateProgressForGenerationAsync(
                uuid, 90, null, null, 0, CancellationToken.None));
            Assert.Equal(0d, (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!.Progress ?? -1);

            // Admitting the next attempt advances the generation again.
            Assert.True(await context.QueueRepository.RequeueAsync(uuid, QueueRequeueOrigin.AutoRetry, CancellationToken.None));
            var admitted = (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!;
            Assert.Equal(3L, admitted.ProgressGeneration);
            Assert.Equal("queued", admitted.Status);
            Assert.Equal(0d, admitted.Progress ?? -1);

            // The finished attempt's generation stays rejected; the current one writes.
            Assert.False(await context.QueueRepository.UpdateProgressForGenerationAsync(
                uuid, 90, null, null, 1, CancellationToken.None));
            Assert.True(await context.QueueRepository.UpdateProgressForGenerationAsync(
                uuid, 42.5, null, null, 3, CancellationToken.None));
            Assert.Equal(42.5, (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!.Progress ?? -1);

            // A cancelled row never accepts progress again, even at the current generation.
            Assert.True(await context.QueueRepository.UpdateStatusAsync(uuid, "canceled", cancellationToken: CancellationToken.None));
            Assert.False(await context.QueueRepository.UpdateProgressForGenerationAsync(
                uuid, 10, null, null, 3, CancellationToken.None));
        }
        finally
        {
            DownloadQueueRepository.QueueStateChanged -= OnQueueStateChanged;
        }
    }

    [Fact]
    public async Task DeferRetryAsync_FromRunning_ResetsProgressAndAdvancesGenerationOnce()
    {
        await using var context = await CreateContextAsync();
        var uuid = "defer-progress-reset";
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem(uuid, "Artist", "Track", null) with { Status = "running", Progress = 66, Downloaded = 1 },
            CancellationToken.None);

        Assert.True(await context.QueueRepository.DeferRetryAsync(
            uuid, "provider cooldown", DateTimeOffset.UtcNow.AddMinutes(2), 3, CancellationToken.None));
        var deferred = (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!;
        Assert.Equal("queued", deferred.Status);
        Assert.Equal(1L, deferred.ProgressGeneration);
        Assert.Equal(0d, deferred.Progress ?? -1);
        Assert.Equal(0, deferred.Downloaded ?? -1);
        // The deferral re-enters fresh: the pass budget restarts.
        Assert.Equal(0L, await ReadRetryAttemptCountAsync(context, uuid));

        // A second deferral while queued extends the due time: another fresh re-entry with a
        // new generation.
        Assert.True(await context.QueueRepository.DeferRetryAsync(
            uuid, "longer cooldown", DateTimeOffset.UtcNow.AddMinutes(10), 3, CancellationToken.None));
        Assert.Equal(2L, (await context.QueueRepository.GetByUuidAsync(uuid, CancellationToken.None))!.ProgressGeneration);
        Assert.Equal(0L, await ReadRetryAttemptCountAsync(context, uuid));
    }

    [Fact]
    public async Task ResumePausedAndCanceledAsync_RequeuesPausedAndCanceledRowsOnly()
    {
        await using var context = await CreateContextAsync();

        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("resume-paused", "Artist", "Paused", null) with { Status = "paused", Progress = 40, Downloaded = 1, Error = "paused earlier" },
            CancellationToken.None);
        await context.QueueRepository.SetRetryAttemptCountAsync("resume-paused", 2, CancellationToken.None);

        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("resume-canceled", "Artist", "Canceled", null) with { Status = "running", Progress = 70, Downloaded = 1 },
            CancellationToken.None);
        await context.QueueRepository.SetRetryAttemptCountAsync("resume-canceled", 3, CancellationToken.None);
        Assert.True(await context.QueueRepository.UpdateStatusAsync(
            "resume-canceled", "canceled", "user canceled", cancellationToken: CancellationToken.None));

        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("resume-failed-control", "Artist", "Failed", null) with { Status = "failed", Progress = 55 },
            CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("resume-waiting-control", "Artist", "Waiting", null) with { Status = "failed" },
            CancellationToken.None);
        Assert.True(await context.QueueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest("resume-waiting-control", "qobuz", "cooldown", 3), CancellationToken.None));
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("resume-completed-control", "Artist", "Completed", null) with { Status = "completed", Progress = 100 },
            CancellationToken.None);

        var resumed = await context.QueueRepository.ResumePausedAndCanceledAsync(CancellationToken.None);
        Assert.Equal(2, resumed.Count);
        Assert.Contains("resume-paused", resumed);
        Assert.Contains("resume-canceled", resumed);

        var paused = (await context.QueueRepository.GetByUuidAsync("resume-paused", CancellationToken.None))!;
        Assert.Equal("queued", paused.Status);
        Assert.Equal(0d, paused.Progress ?? -1);
        Assert.Equal(0, paused.Downloaded ?? -1);
        Assert.Equal(1L, paused.ProgressGeneration);
        Assert.Equal(2, paused.RetryAttemptCount);
        Assert.Null(paused.Error);

        var canceled = (await context.QueueRepository.GetByUuidAsync("resume-canceled", CancellationToken.None))!;
        Assert.Equal("queued", canceled.Status);
        Assert.Equal(0d, canceled.Progress ?? -1);
        Assert.Equal(1L, canceled.ProgressGeneration);
        Assert.Equal(0, canceled.RetryAttemptCount);
        Assert.Null(canceled.Error);
        Assert.Null(canceled.RetryNextAtUtc);

        var failed = (await context.QueueRepository.GetByUuidAsync("resume-failed-control", CancellationToken.None))!;
        Assert.Equal("failed", failed.Status);
        Assert.Equal(55d, failed.Progress ?? -1);

        var waiting = (await context.QueueRepository.GetByUuidAsync("resume-waiting-control", CancellationToken.None))!;
        // An ordinary requeue leaves the row QUEUED; resume touches only paused/canceled rows.
        Assert.Equal("queued", waiting.Status);
        Assert.Equal(1, waiting.RetryAttemptCount);

        var completed = (await context.QueueRepository.GetByUuidAsync("resume-completed-control", CancellationToken.None))!;
        Assert.Equal("completed", completed.Status);

        Assert.Empty(await context.QueueRepository.ResumePausedAndCanceledAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProgressGenerationColumn_MigratesExistingRowsWithZeroGeneration()
    {
        await using var context = await CreateContextAsync();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("legacy-row", "Artist", "Legacy Track", null) with { Status = "running", Progress = 42 },
            CancellationToken.None);

        // Simulate a pre-migration database: the column is absent until a fresh repository
        // instance runs schema ensure against the existing file.
        await using (var db = new SqliteConnection($"Data Source={context.QueueDbPath}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "ALTER TABLE download_task DROP COLUMN progress_generation";
            await command.ExecuteNonQueryAsync();
        }

        var migratedRepository = new DownloadQueueRepository(
            context.Configuration, NullLogger<DownloadQueueRepository>.Instance);
        var row = (await migratedRepository.GetByUuidAsync("legacy-row", CancellationToken.None))!;
        Assert.Equal(42d, row.Progress ?? -1);
        Assert.Equal(0L, row.ProgressGeneration);

        await using var check = new SqliteConnection($"Data Source={context.QueueDbPath}");
        await check.OpenAsync();
        await using var pragma = check.CreateCommand();
        pragma.CommandText = "SELECT COUNT(*) FROM pragma_table_info('download_task') WHERE name = 'progress_generation'";
        Assert.Equal(1L, await pragma.ExecuteScalarAsync());
    }

    private sealed class TestContext : IAsyncDisposable
    {
        public TestContext(string tempRoot, IConfiguration configuration, DownloadQueueRepository queueRepository, string queueDbPath)
        {
            TempRoot = tempRoot;
            Configuration = configuration;
            QueueRepository = queueRepository;
            QueueDbPath = queueDbPath;
        }

        public string TempRoot { get; }
        public IConfiguration Configuration { get; }
        public DownloadQueueRepository QueueRepository { get; }
        public string QueueDbPath { get; }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (Directory.Exists(TempRoot))
                {
                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            return ValueTask.CompletedTask;
        }
    }
}
