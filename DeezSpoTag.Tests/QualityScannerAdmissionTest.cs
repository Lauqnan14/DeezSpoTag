using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class QualityScannerAdmissionTest : IAsyncLifetime
{
    private string _root = string.Empty;
    private string _dbPath = string.Empty;
    private LibraryRepository _repository = default!;

    public async Task InitializeAsync()
    {
        _root = Path.Join(Path.GetTempPath(), "quality-scanner-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "library.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = $"Data Source={_dbPath}"
        }).Build();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        _repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var artist = connection.CreateCommand();
        artist.CommandText = "INSERT INTO artist (id, name) VALUES (10, 'Artist');";
        await artist.ExecuteNonQueryAsync();
        await using var album = connection.CreateCommand();
        album.CommandText = "INSERT INTO album (id, artist_id, title) VALUES (7, 10, 'Album');";
        await album.ExecuteNonQueryAsync();
        foreach (var trackId in new[] { 1L, 2L })
        {
            await using var track = connection.CreateCommand();
            track.CommandText = "INSERT INTO track (id, album_id, title) VALUES ($id, 7, $title);";
            track.Parameters.AddWithValue("$id", trackId);
            track.Parameters.AddWithValue("$title", $"Track {trackId}");
            await track.ExecuteNonQueryAsync();
        }
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CompleteAlbum_CanExceedAdmissionLimitAsOneVerifiedUnit()
    {
        var tracks = Enumerable.Range(1, 3)
            .Select(index => CreateTrack(index, trackNumber: index, trackTotal: 3))
            .ToList();
        var processed = new List<long>();
        var service = CreateService();

        await ProcessAsync(service, tracks, 2, (track, _) =>
        {
            processed.Add(track.TrackId);
            return Task.FromResult(QualityScannerService.TrackActionOutcome.Queued("queued", DateTimeOffset.UtcNow));
        });

        Assert.Equal(new long[] { 1, 2, 3 }, processed);
        Assert.Equal(3, service.GetState().Processed);
    }

    [Fact]
    public async Task IncompleteAlbum_StopsExactlyAtAdmissionLimit()
    {
        var tracks = Enumerable.Range(1, 3)
            .Select(index => CreateTrack(index, trackNumber: index, trackTotal: 3))
            .ToList();
        tracks[^1] = tracks[^1] with { AudioFilePath = string.Empty };
        var processed = new List<long>();
        var service = CreateService();

        await ProcessAsync(service, tracks, 2, (track, _) =>
        {
            processed.Add(track.TrackId);
            return Task.FromResult(QualityScannerService.TrackActionOutcome.Queued("queued", DateTimeOffset.UtcNow));
        });

        Assert.Equal(new long[] { 1, 2 }, processed);
        Assert.Equal(2, service.GetState().Processed);
    }

    [Fact]
    public async Task DuplicateCounterAndUpgradeAtmosTimestampsRemainSeparateAcrossStages()
    {
        var service = CreateService();
        var upgradeAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var atmosAt = DateTimeOffset.UtcNow;
        var tracks = new[] { CreateTrack(1, 1, 2), CreateTrack(2, 2, 2) };

        await ProcessAsync(service, tracks, 10, (track, _) => Task.FromResult(track.TrackId == 1
            ? QualityScannerService.TrackActionOutcome.Queued("upgrade_queued", upgradeAt)
            : new QualityScannerService.TrackActionOutcome("duplicate_skipped", null, null, true)),
            markAtmosQueue: false);
        await ProcessAsync(service, [tracks[0]], 10, (_, _) =>
            Task.FromResult(QualityScannerService.TrackActionOutcome.Queued("atmos_queued", atmosAt)),
            markAtmosQueue: true);

        Assert.Equal(1, service.GetState().DuplicateSkipped);
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_upgrade_queued_utc, last_atmos_queued_utc FROM quality_scan_track_state WHERE track_id = 1;";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(upgradeAt, DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture));
        Assert.Equal(atmosAt, DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task CancellationBeforeTrackAdmission_PreventsEveryProcessCall()
    {
        var service = CreateService();
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessAsync(
            service,
            [CreateTrack(1, 1, 1)],
            10,
            (_, _) =>
            {
                calls++;
                return Task.FromResult(QualityScannerService.TrackActionOutcome.NoChange("no_change"));
            },
            cancellationToken: cancellation.Token));

        Assert.Equal(0, calls);
    }

    private QualityScannerService CreateService()
    {
        var service = (QualityScannerService)RuntimeHelpers.GetUninitializedObject(typeof(QualityScannerService));
        typeof(QualityScannerService).GetField("_repository", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, _repository);
        typeof(QualityScannerService).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, NullLogger<QualityScannerService>.Instance);
        typeof(QualityScannerService).GetField("_stateLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, new object());
        typeof(QualityScannerService).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, QualityScannerState.Idle());
        return service;
    }

    private static Task ProcessAsync(
        QualityScannerService service,
        IReadOnlyList<QualityScanTrackDto> tracks,
        int admissionLimit,
        Func<QualityScanTrackDto, CancellationToken, Task<QualityScannerService.TrackActionOutcome>> processTrack,
        bool markAtmosQueue = false,
        CancellationToken cancellationToken = default)
    {
        var options = new QualityScannerRunOptions(
            "watchlist", null, null, null, null, null, "manual", true, false, 1440,
            null, null, false, new HashSet<string>(), new HashSet<long>(), new HashSet<long>(),
            "batch", "quality", admissionLimit, "duplicates");
        var method = typeof(QualityScannerService).GetMethod("ProcessTrackGroupsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(service,
            [0L, tracks, options, "Processing ", 100, processTrack, markAtmosQueue, cancellationToken])!;
    }

    private static QualityScanTrackDto CreateTrack(long id, int trackNumber, int trackTotal)
        => new(
            id,
            $"Track {id}",
            "Artist",
            "Album",
            string.Empty,
            180000,
            2,
            3,
            "hi_res",
            1,
            2,
            "lossless",
            "flac",
            ".flac",
            1000,
            16,
            44100,
            7,
            10,
            id + 100,
            $"/library/artist/album/{id}.flac",
            1,
            trackNumber,
            trackTotal);
}
