using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Integrations.Navidrome;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using TagFile = TagLib.File;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// End-to-end coverage for the manual album-edition merge: official track totals pick the
/// suggested winner, audio channels never mix, unique tracks move with their DB rows and
/// sidecars, overlaps are never deleted, and a repeated apply recovers an interrupted run.
/// </summary>
public sealed class LibraryAlbumMergeTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _dbPath = string.Empty;
    private IConfiguration _configuration = default!;
    private LibraryRepository _repository = default!;
    private LibraryAlbumMergeService _service = default!;
    private FolderDto _folder = default!;
    private long _artistId;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-album-merge-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Join(_tempRoot, "library.db");
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={_dbPath}"
            })
            .Build();
        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        _repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        _folder = await _repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: Path.Join(_tempRoot, "music"),
            DisplayName: "Music",
            Enabled: true,
            LibraryName: "Music",
            DesiredQuality: "flac",
            ConvertEnabled: false,
            ConvertFormat: null,
            ConvertBitrate: null,
            AutoTagProfileId: "profile"));
        _artistId = 0;
        _service = CreateService(new Dictionary<string, int>());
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

    private LibraryAlbumMergeService CreateService(
        IReadOnlyDictionary<string, int> officialCounts,
        Action? beforeFileWork = null,
        Action? afterTagSave = null,
        Action? afterAudioMove = null,
        Action? afterMetadataTagFieldsSaved = null,
        Action? beforeIndexCommit = null,
        Action? afterIndexCommit = null,
        Func<string, CancellationToken, Task<List<SpotifyTrackSummary>?>>? validatedTracklistLoader = null)
        => new(
            _repository,
            null!,
            null,
            _configuration,
            NullLogger<LibraryAlbumMergeService>.Instance,
            Path.Join(_tempRoot, "operations"),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, int>>(officialCounts),
            beforeFileWork,
            afterTagSave,
            afterAudioMove,
            afterMetadataTagFieldsSaved,
            beforeIndexCommit,
            afterIndexCommit,
            validatedTracklistLoader: validatedTracklistLoader);

    [Fact]
    public void OfficialTotals_ChooseTheLongerEdition_AndTiesRequireAUserChoice()
    {
        var standard = new LibraryAlbumMergeService.AlbumEditionOption(
            1, "Album", 5, 5, 0, 12, true, false, "album", "", Array.Empty<string>());
        var deluxe = new LibraryAlbumMergeService.AlbumEditionOption(
            2, "Album (Deluxe Edition)", 3, 3, 0, 18, true, false, "album deluxe edition", "deluxe", Array.Empty<string>());
        Assert.Equal(2, LibraryAlbumMergeService.RecommendWinner(standard, deluxe).AlbumId);
        Assert.Equal(2, LibraryAlbumMergeService.RecommendWinner(deluxe, standard).AlbumId);
        Assert.Null(LibraryAlbumMergeService.RecommendWinner(
            standard with { OfficialTrackCount = 18 }, deluxe).AlbumId);
        Assert.Null(LibraryAlbumMergeService.RecommendWinner(
            standard with { OfficialTrackCount = null }, deluxe with { OfficialTrackCount = null }).AlbumId);
        Assert.True(LibraryAlbumMergeService.AreLikelyEditions("guts", "guts spilled"));
        Assert.False(LibraryAlbumMergeService.AreLikelyEditions("guts", "guts spilled live in concert 2025"));
    }

    [Fact]
    public async Task Options_SuggestDeluxeByOfficialCount_NotByLocalFileCount()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 5, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: false);
        _service = CreateService(new Dictionary<string, int>
        {
            ["album"] = 12,
            ["album deluxe edition"] = 18
        });

        var options = await _service.GetOptionsAsync(_artistId, null, CancellationToken.None);
        var pair = Assert.Single(options.SuggestedPairs);
        var deluxeId = options.Albums.Single(album => album.Title == "Album (Deluxe Edition)").AlbumId;
        Assert.Equal(deluxeId, pair.RecommendedWinnerAlbumId);
        Assert.Contains("18", pair.RecommendationReason);
        Assert.Equal(18, options.Albums.Single(album => album.Title == "Album (Deluxe Edition)").OfficialTrackCount);
    }

    [Fact]
    public async Task Preview_ExcludesTheOtherAudioChannel()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: false, atmosTracks: true);

        var (winnerId, sourceId) = await EditionIdsAsync();
        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);

        Assert.Empty(preview.Moves);
        Assert.Contains(preview.Blockers, blocker => blocker.Contains("No tracks", StringComparison.Ordinal));
        Assert.Contains(preview.Exclusions, exclusion =>
            exclusion.Reason.Contains("Atmos file excluded", StringComparison.Ordinal));
        Assert.False(preview.CanApply);
    }

    [Fact]
    public async Task Apply_MovesUniqueTracks_UpdatesAlbumRows_AndKeepsOverlaps()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, stereoTracks: true, atmosTracks: true);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: true);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var sourceAlbum = await _repository.GetAlbumAsync(sourceId);
        Assert.NotNull(sourceAlbum);
        var sidecarDirectory = Path.Join(_folder.RootPath, "Artist", "Album (Deluxe Edition)");
        var uniquePath = Directory.GetFiles(sidecarDirectory, "03*.wav").Single();
        var sidecarPath = Path.ChangeExtension(uniquePath, ".lrc");
        await File.WriteAllTextAsync(sidecarPath, "[00:01.00]hello\n");
        var overlapPath = Directory.GetFiles(sidecarDirectory, "01*.wav").Single();
        var atmosPath = Directory.GetFiles(sidecarDirectory, "atmos-01.wav").Single();

        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
        Assert.Single(preview.Moves);
        Assert.Equal(2, preview.Overlaps.Count);
        Assert.Contains(preview.Exclusions, exclusion =>
            exclusion.Reason.Contains("other audio channel", StringComparison.Ordinal));

        var result = await _service.ApplyAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            preview.Fingerprint,
            CancellationToken.None);

        Assert.True(result.MigrationCompleted);
        Assert.Equal(1, result.FilesMoved);
        Assert.Equal(1, result.SidecarsMoved);
        var destinationDirectory = Path.Join(_folder.RootPath, "Artist", "Album");
        var movedPath = Directory.GetFiles(destinationDirectory, "03*.wav").Single();
        Assert.False(File.Exists(uniquePath));
        Assert.True(File.Exists(Path.ChangeExtension(movedPath, ".lrc")));
        Assert.True(File.Exists(overlapPath));
        Assert.True(File.Exists(atmosPath));

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT t.album_id, af.path
FROM track t
JOIN track_local tl ON tl.track_id = t.id
JOIN audio_file af ON af.id = tl.audio_file_id
WHERE t.title = 'Deluxe Only';";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(winnerId, reader.GetInt64(0));
            Assert.Equal(movedPath, reader.GetString(1));
        }

        var winnerTracks = await _repository.GetAlbumTracksAsync(winnerId);
        Assert.Contains(winnerTracks, track => track.Title == "Deluxe Only");
        var sourceTracks = await _repository.GetAlbumTracksAsync(sourceId);
        Assert.DoesNotContain(sourceTracks, track => track.Title == "Deluxe Only");
        Assert.Contains(sourceTracks, track => track.Title == "Shared Song");
    }

    [Fact]
    public async Task Apply_RejectsStalePreview_AndRecoversAnAlreadyMovedFile()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var first = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(first.MigrationCompleted, $"{first.Status}: {string.Join(" | ", first.Errors)}");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ApplyAsync(
            request with { OverlapPolicy = "skip-loser" }, preview.Fingerprint, CancellationToken.None));

        // Simulate a crash after File.Move but before the DB transaction committed: the
        // audio sits at the destination while the library index still names the source.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
UPDATE audio_file SET path = $old, relative_path = $relative, folder_id = $sourceFolder WHERE path = $new;
UPDATE track SET album_id = $source, tag_album = 'Album (Deluxe Edition)' WHERE id = $track;";
            command.Parameters.AddWithValue("$old", move.SourcePath);
            command.Parameters.AddWithValue("$relative",
                Path.GetRelativePath(_folder.RootPath, move.SourcePath).Replace('\\', '/'));
            command.Parameters.AddWithValue("$sourceFolder", _folder.Id);
            command.Parameters.AddWithValue("$new", move.DestinationPath);
            command.Parameters.AddWithValue("$source", sourceId);
            command.Parameters.AddWithValue("$track", move.TrackId);
            await command.ExecuteNonQueryAsync();
        }

        var recoveryPreview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        Assert.Single(recoveryPreview.Moves);
        var recovery = await _service.ApplyAsync(
            request, recoveryPreview.Fingerprint, CancellationToken.None);
        Assert.True(
            recovery.MigrationCompleted,
            $"status={recovery.Status}, phase={recovery.Phase}, errors={string.Join(" | ", recovery.Errors)}");
        Assert.Single(recovery.AffectedFilePaths);
        Assert.Empty(recovery.Errors);
        Assert.Equal(1, Directory.GetFiles(
            Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav").Length);
    }

    private async Task MarkJournalIncompleteAsync(string operationId)
    {
        var path = Path.Join(_tempRoot, "operations", operationId + ".json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        node["phase"] = LibraryAlbumMergeService.PhaseFilesInProgress;
        node["indexCommitted"] = false;
        node["completedUtc"] = null;
        foreach (var move in node["moves"]!.AsArray())
        {
            move!["state"] = LibraryAlbumMergeService.PhasePlanned;
            move["completed"] = false;
        }

        await File.WriteAllTextAsync(path, node.ToJsonString());
    }

    // ---- L1: durable recovery phases ----------------------------------------

    [Fact]
    public async Task RecoverAsync_ResumesAnInterruptedPlanWithoutMovingFilesTwice()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId);
        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.True(recovered.MigrationCompleted);
        Assert.Empty(recovered.Errors);
        Assert.Single(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav"));
        Assert.Empty(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*(2)*.wav"));
        Assert.Single(Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json"));
    }

    [Fact]
    public async Task RecoverAsync_RefusesADifferentFileAtTheReviewedDestination()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        File.Move(move.DestinationPath, move.SourcePath);
        await File.WriteAllTextAsync(move.DestinationPath, "a different recording");
        await MarkJournalIncompleteAsync(applied.OperationId);

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.False(recovered.MigrationCompleted);
        Assert.Equal("recovery_required", recovered.Status);
        Assert.Contains(recovered.Errors, error =>
            error.Contains("destination already exists", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("a different recording", await File.ReadAllTextAsync(move.DestinationPath));
        Assert.True(File.Exists(move.SourcePath));
    }

    [Fact]
    public async Task ApplyTwice_WithTheSamePreview_DoesNotCreateASecondMove()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);

        var first = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        var second = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.True(first.MigrationCompleted);
        Assert.True(second.MigrationCompleted);
        Assert.Equal(first.OperationId, second.OperationId);
        Assert.Single(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav"));
        Assert.Single(Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json"));
    }

    [Fact]
    public async Task RetryEnhancement_KeepsTheCommittedMigrationAndDoesNotMoveFilesAgain()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        var retried = await _service.RetryEnhancementAsync(applied.OperationId, CancellationToken.None);

        Assert.True(retried.MigrationCompleted);
        Assert.Empty(retried.Errors);
        Assert.Single(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav"));
    }

    [Fact]
    public async Task UnrelatedLibraryWrite_CompletesWhileFileWorkIsBlocked()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        _service = CreateService(new Dictionary<string, int>(), () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);

        var apply = _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "The merge did not reach the file phase.");
        try
        {
            await using var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE artist SET sort_name = 'Unrelated write' WHERE id = $id;";
            command.Parameters.AddWithValue("$id", _artistId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        finally
        {
            release.Set();
        }

        var result = await apply;
        Assert.True(result.MigrationCompleted);
    }

    [Fact]
    public async Task CancellationDuringFilePhase_KeepsTheDurableJournal()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        using var cancellation = new CancellationTokenSource();
        _service = CreateService(new Dictionary<string, int>(), () => cancellation.Cancel());
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ApplyAsync(request, preview.Fingerprint, cancellation.Token));

        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(
            Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single()))!.AsObject();
        Assert.Equal(LibraryAlbumMergeService.PhaseFilesInProgress, (string?)manifest["phase"]);
        Assert.False((bool?)manifest["indexCommitted"]);
    }

    [Fact]
    public async Task Controller_PreviewAndApply_CloseTheReviewedMergePath()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var controller = new LibraryAlbumMergeApiController(
            _service, NullLogger<LibraryAlbumMergeApiController>.Instance);
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");

        var previewResponse = await controller.Preview(request, CancellationToken.None);
        var preview = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(previewResponse).Value
            as LibraryAlbumMergeService.AlbumMergePreview;
        Assert.NotNull(preview);
        Assert.True(preview!.CanApply);

        var applyResponse = await controller.Apply(
            new LibraryAlbumMergeApiController.ApplyRequest(request, preview.Fingerprint),
            CancellationToken.None);
        var applied = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(applyResponse).Value
            as LibraryAlbumMergeService.AlbumMergeApplyResult;

        Assert.NotNull(applied);
        Assert.True(applied!.MigrationCompleted);
        Assert.Single(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav"));
    }

    [Fact]
    public async Task Controller_ExposesAntiforgeryProtectedRecoveryEndpoint()
    {
        var controllerType = typeof(LibraryAlbumMergeApiController);
        var recover = controllerType.GetMethod("Recover");
        Assert.NotNull(recover);
        var post = recover!.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), true)
            .Cast<Microsoft.AspNetCore.Mvc.HttpPostAttribute>().Single();
        Assert.Equal("{operationId}/recover", post.Template);
        Assert.NotEmpty(controllerType.GetCustomAttributes(
            typeof(Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute), true));

        var controller = new LibraryAlbumMergeApiController(
            _service, NullLogger<LibraryAlbumMergeApiController>.Instance);
        var badId = await controller.Recover("invalid-id", CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(badId);
    }

    private async Task SetJournalSidecarsIncompleteAsync(string operationId)
    {
        var path = Path.Join(_tempRoot, "operations", operationId + ".json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        foreach (var move in node["moves"]!.AsArray())
        {
            foreach (var sidecar in move!["sidecarPairs"]!.AsArray())
            {
                sidecar!["completed"] = false;
            }
        }

        await File.WriteAllTextAsync(path, node.ToJsonString());
    }

    // ---- R1: recovery must validate the actual destination file -------------

    [Fact]
    public async Task RecoverAsync_RejectsUnrelatedDestinationWhenSourceIsAbsent()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId);
        Assert.False(File.Exists(move.SourcePath));
        await File.WriteAllTextAsync(move.DestinationPath, "not the reviewed audio");
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE audio_file SET path = $source WHERE path = $destination;";
            command.Parameters.AddWithValue("$source", move.SourcePath);
            command.Parameters.AddWithValue("$destination", move.DestinationPath);
            await command.ExecuteNonQueryAsync();
        }

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.False(recovered.MigrationCompleted);
        Assert.Equal("recovery_required", recovered.Status);
        Assert.Contains(recovered.Errors, error =>
            error.Contains("destination", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("not the reviewed audio", await File.ReadAllTextAsync(move.DestinationPath));
        Assert.False(File.Exists(move.SourcePath));
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT path FROM audio_file WHERE id = $id;";
            command.Parameters.AddWithValue("$id", move.AudioFileId!.Value);
            Assert.Equal(move.SourcePath, await command.ExecuteScalarAsync() as string);
        }
    }

    // ---- R2: restore the physical before-image, not indexed tags -------------

    [Fact]
    public async Task Apply_IndexFailure_RestoresActualPhysicalTagsAndZeroNumbering()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);

        using (var audio = TagFile.Create(move.SourcePath))
        {
            audio.Tag.Album = "Personal physical album";
            audio.Tag.AlbumArtists = new[] { "First artist", "Second artist" };
            audio.Tag.Track = 0;
            audio.Tag.Disc = 0;
            audio.Tag.Year = 1999;
            audio.Save();
        }

        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        await ExecuteSqlAsync(@"
            CREATE TRIGGER injected_index_failure BEFORE UPDATE ON audio_file
            BEGIN SELECT RAISE(ABORT, 'injected index failure'); END;");
        try
        {
            var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
            Assert.False(result.MigrationCompleted);
        }
        finally
        {
            await ExecuteSqlAsync("DROP TRIGGER injected_index_failure;");
        }

        using var restored = TagFile.Create(move.SourcePath);
        Assert.Equal("Personal physical album", restored.Tag.Album);
        Assert.Equal(new[] { "First artist", "Second artist" }, restored.Tag.AlbumArtists);
        Assert.Equal(0u, restored.Tag.Track);
        Assert.Equal(0u, restored.Tag.Disc);
        Assert.Equal(1999u, restored.Tag.Year);
    }

    [Fact]
    public async Task Apply_TagSaveFailureBeforeMove_RestoresPhysicalTagsAtSource()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        using (var audio = TagFile.Create(move.SourcePath))
        {
            audio.Tag.Album = "Physical before tag save";
            audio.Tag.AlbumArtists = new[] { "First", "Second" };
            audio.Tag.Track = 0;
            audio.Tag.Disc = 0;
            audio.Save();
        }

        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        _service = CreateService(
            new Dictionary<string, int>(),
            afterTagSave: () => throw new IOException("injected failure after tag save"));
        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.False(result.MigrationCompleted);
        Assert.Equal("recovery_required", result.Status);
        Assert.True(File.Exists(move.SourcePath));
        Assert.False(File.Exists(move.DestinationPath));
        using var restored = TagFile.Create(move.SourcePath);
        Assert.Equal("Physical before tag save", restored.Tag.Album);
        Assert.Equal(new[] { "First", "Second" }, restored.Tag.AlbumArtists);
        Assert.Equal(0u, restored.Tag.Track);
        Assert.Equal(0u, restored.Tag.Disc);
    }

    // ---- R3: finish pending sidecars before completion -----------------------

    [Fact]
    public async Task RecoverAsync_FinishesPendingSidecarAfterAudioMove()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var sourceLyrics = Path.ChangeExtension(move.SourcePath, ".en.lrc");
        var destinationLyrics = Path.Combine(
            Path.GetDirectoryName(move.DestinationPath)!,
            Path.GetFileNameWithoutExtension(move.DestinationPath) + ".en.lrc");
        await File.WriteAllTextAsync(sourceLyrics, "[00:01.00]hello\n");

        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);
        Assert.True(File.Exists(destinationLyrics));

        await MarkJournalIncompleteAsync(applied.OperationId);
        await SetJournalSidecarsIncompleteAsync(applied.OperationId);
        File.Move(destinationLyrics, sourceLyrics);

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.True(recovered.MigrationCompleted);
        Assert.Empty(recovered.Errors);
        Assert.True(File.Exists(destinationLyrics));
        Assert.Equal("[00:01.00]hello\n", await File.ReadAllTextAsync(destinationLyrics));
        Assert.False(File.Exists(sourceLyrics));
    }

    [Fact]
    public async Task RecoverAsync_RefusesConflictingDestinationSidecar()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var sourceLyrics = Path.ChangeExtension(move.SourcePath, ".en.lrc");
        var destinationLyrics = Path.Combine(
            Path.GetDirectoryName(move.DestinationPath)!,
            Path.GetFileNameWithoutExtension(move.DestinationPath) + ".en.lrc");
        await File.WriteAllTextAsync(sourceLyrics, "[00:01.00]hello\n");
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId);
        await SetJournalSidecarsIncompleteAsync(applied.OperationId);
        File.Move(destinationLyrics, sourceLyrics);
        await File.WriteAllTextAsync(destinationLyrics, "someone else's lyrics");

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.False(recovered.MigrationCompleted);
        Assert.Equal("recovery_required", recovered.Status);
        Assert.Contains(recovered.Errors, error =>
            error.Contains("sidecar", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("someone else's lyrics", await File.ReadAllTextAsync(destinationLyrics));
        Assert.True(File.Exists(sourceLyrics));
    }

    [Fact]
    public async Task RecoverAsync_ChecksActualSidecarsDespiteStaleCompletedMarker()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var sourceLyrics = Path.ChangeExtension(move.SourcePath, ".lrc");
        var destinationLyrics = Path.ChangeExtension(move.DestinationPath, ".lrc");
        await File.WriteAllTextAsync(sourceLyrics, "lyrics");
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId);
        File.Move(destinationLyrics, sourceLyrics);

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.True(recovered.MigrationCompleted);
        Assert.Empty(recovered.Errors);
        Assert.False(File.Exists(sourceLyrics));
        Assert.Equal("lyrics", await File.ReadAllTextAsync(destinationLyrics));
    }

    // ---- Journal folder isolation --------------------------------------------

    [Fact]
    public async Task PendingOperationInFolderA_AutomaticScopeInFolderB_DoesNotResumeA()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false, folder: _folder);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false, folder: _folder);
        var (winnerA, sourceA) = await EditionIdsAsync();
        var requestA = new LibraryAlbumMergeService.AlbumMergeRequest(
            _artistId, winnerA, sourceA, "stereo") { FolderId = _folder.Id };
        var interrupted = CreateService(new Dictionary<string, int>(),
            afterAudioMove: () => throw new OperationCanceledException("stop"));
        var previewA = await interrupted.BuildPreviewAsync(requestA, CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            interrupted.ApplyAsync(requestA, previewA.Fingerprint, CancellationToken.None));
        var journalA = Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single();
        var journalBefore = await File.ReadAllTextAsync(journalA);

        var second = await AddSecondFolderAsync("Second");
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false, folder: second);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false, folder: second);
        var dbBefore = await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'folder',folder_id,'path',path)) FROM audio_file ORDER BY id;");
        var requestB = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerA, sourceA, "stereo");
        var previewB = await _service.BuildPreviewAsync(requestB, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyAsync(requestB, previewB.Fingerprint, CancellationToken.None));
        Assert.Equal(journalBefore, await File.ReadAllTextAsync(journalA));
        Assert.Equal(dbBefore, await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'folder',folder_id,'path',path)) FROM audio_file ORDER BY id;"));
        Assert.Single(Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json"));
    }

    [Fact]
    public async Task CompletedOperationInFolderA_AmbiguousScopeElsewhere_DoesNotReturnSuccess()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false, folder: _folder);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false, folder: _folder);
        var (winnerA, sourceA) = await EditionIdsAsync();
        var requestA = new LibraryAlbumMergeService.AlbumMergeRequest(
            _artistId, winnerA, sourceA, "stereo") { FolderId = _folder.Id };
        var previewA = await _service.BuildPreviewAsync(requestA, CancellationToken.None);
        var applied = await _service.ApplyAsync(requestA, previewA.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);
        var journalA = Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single();
        var journalBefore = await File.ReadAllTextAsync(journalA);

        var second = await AddSecondFolderAsync("Second");
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false, folder: second);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false, folder: second);
        var dbBefore = await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'folder',folder_id,'path',path)) FROM audio_file ORDER BY id;");
        var requestB = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerA, sourceA, "stereo");
        var previewB = await _service.BuildPreviewAsync(requestB, CancellationToken.None);
        Assert.False(previewB.CanApply);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyAsync(requestB, previewB.Fingerprint, CancellationToken.None));
        Assert.Equal(journalBefore, await File.ReadAllTextAsync(journalA));
        Assert.Equal(dbBefore, await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'folder',folder_id,'path',path)) FROM audio_file ORDER BY id;"));
        Assert.Single(Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json"));
    }

    [Fact]
    public void MergeImplementation_UsesValidatedTracklistFullOverwriteAndDurableFinalPaths()
    {
        var root = Path.GetDirectoryName(typeof(LibraryAlbumMergeTest).Assembly.Location)!;
        var repositoryRoot = new DirectoryInfo(root);
        while (repositoryRoot is not null && !File.Exists(
            Path.Combine(repositoryRoot.FullName, "DeezSpoTag.Web", "DeezSpoTag.Web.csproj")))
        {
            repositoryRoot = repositoryRoot.Parent;
        }

        var source = File.ReadAllText(Path.Combine(
            repositoryRoot!.FullName, "DeezSpoTag.Web", "Services", "LibraryAlbumMergeService.cs"));
        var launcher = File.ReadAllText(Path.Combine(
            repositoryRoot.FullName, "DeezSpoTag.Web", "Services", "AutoTagAliasEnhancementLauncher.cs"));
        Assert.Contains("AlbumMergeComparison", source, StringComparison.Ordinal);
        Assert.Contains("PhysicalPicturesBefore", source, StringComparison.Ordinal);
        Assert.Contains("PhysicalPictureBefore", source, StringComparison.Ordinal);
        Assert.Contains("CapturePictureBeforeImages", source, StringComparison.Ordinal);
        Assert.Contains("configNode[AutoTagLiterals.OverwriteKey] = true", launcher, StringComparison.Ordinal);
        Assert.Contains("configNode[\"saveArtwork\"] = true", launcher, StringComparison.Ordinal);
        Assert.Contains("LocalAutoTagRunner.AllSupportedTagKeys()", launcher, StringComparison.Ordinal);
        Assert.DoesNotContain("configNode[\"preserveAlbumIdentity\"] = true", launcher, StringComparison.Ordinal);
    }

    private static SpotifyTrackSummary ProviderTrack(string isrc, int disc, int track, int trackTotal)
        => new(
            "spotify-" + isrc,
            "Provider " + isrc,
            "Artist",
            "Album",
            1000,
            "https://open.spotify.com/track/" + isrc,
            null,
            isrc,
            "2021-01-01",
            track,
            disc,
            trackTotal,
            false);

    [Fact]
    public async Task ValidatedTracklist_AssignsExactKeptPositionsAndTotals()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, true, false);
        await SeedEditionAsync("Album (Deluxe Edition)", 4, true, false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source(album_id,source,source_id) VALUES({winnerId},'spotify','spotify-kept');");
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");

        var service = CreateService(new Dictionary<string, int>(), validatedTracklistLoader: (_, _) =>
            Task.FromResult<List<SpotifyTrackSummary>?>(
            [
                ProviderTrack("ISRC-SHARED", 1, 1, 16),
                ProviderTrack("ISRC-Track-2", 1, 2, 16),
                ProviderTrack("ISRC-Track-3", 2, 5, 16),
                ProviderTrack("ISRC-Track-4", 2, 6, 16)
            ]));
        var preview = await service.BuildPreviewAsync(request, CancellationToken.None);
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));

        var move3 = Assert.Single(preview.Moves, move => move.Title == "Deluxe Only");
        var move4 = Assert.Single(preview.Moves, move => move.Title == "04 - Track 4");
        Assert.Equal(5, move3.AssignedTrackNo);
        Assert.Equal(2, move3.Disc);
        Assert.Equal(6, move4.AssignedTrackNo);
        Assert.Equal(2, move4.Disc);
        Assert.All(preview.Comparisons.Where(row => row.KeptDisc == 2),
            row => Assert.Contains("tracks 16", row.KeptTotals, StringComparison.Ordinal));

        var result = await service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted, string.Join(" ", result.Errors));
        foreach (var (path, track, title) in new[]
                 { (move3.DestinationPath, 5u, "Deluxe Only"), (move4.DestinationPath, 6u, "04 - Track 4") })
        {
            using var file = TagFile.Create(path);
            Assert.Equal(track, file.Tag.Track);
            Assert.Equal(2L, await ScalarLongAsync(
                $"SELECT disc FROM track WHERE title='{title}' AND album_id={winnerId};"));
            Assert.Equal((long)track, await ScalarLongAsync(
                $"SELECT track_no FROM track WHERE title='{title}' AND album_id={winnerId};"));
        }
    }

    [Fact]
    public async Task ValidatedTracklist_BlocksMissingAndAmbiguousRecordings()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, true, false);
        await SeedEditionAsync("Album (Deluxe Edition)", 4, true, false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source(album_id,source,source_id) VALUES({winnerId},'spotify','spotify-kept');");
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");

        var missing = CreateService(new Dictionary<string, int>(), validatedTracklistLoader: (_, _) =>
            Task.FromResult<List<SpotifyTrackSummary>?>([ProviderTrack("ISRC-SHARED", 1, 1, 16)]));
        var missingPreview = await missing.BuildPreviewAsync(request, CancellationToken.None);
        Assert.False(missingPreview.CanApply);
        Assert.Contains(missingPreview.Blockers, blocker => blocker.Contains("no unambiguous position", StringComparison.Ordinal));

        var ambiguous = CreateService(new Dictionary<string, int>(), validatedTracklistLoader: (_, _) =>
            Task.FromResult<List<SpotifyTrackSummary>?>([
                ProviderTrack("ISRC-Track-3", 1, 3, 16),
                ProviderTrack("ISRC-Track-3", 2, 5, 16)
            ]));
        var ambiguousPreview = await ambiguous.BuildPreviewAsync(request, CancellationToken.None);
        Assert.False(ambiguousPreview.CanApply);
        Assert.Contains(ambiguousPreview.Blockers, blocker => blocker.Contains("ambiguous", StringComparison.Ordinal));
    }

    [Fact]
    public void EnhancementCompletion_IsDrivenByRealJobStatusAndFinalPathVerification()
    {
        var merge = File.ReadAllText(Path.Join(
            AppContext.BaseDirectory, "../../../../DeezSpoTag.Web/Services/LibraryAlbumMergeService.cs"));
        Assert.Contains("_autoTagService.JobCompleted += OnEnhancementJobCompleted", merge, StringComparison.Ordinal);
        Assert.Contains("AllEnhancementJobsCompleted(manifest)", merge, StringComparison.Ordinal);
        Assert.Contains("CompleteEnhancementAsync(manifest.OperationId", merge, StringComparison.Ordinal);
        Assert.Contains("VerifyFinalPaths(manifest, errors)", merge, StringComparison.Ordinal);
        Assert.Contains("PhaseEnhancementPending", merge, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_ComparisonColumns_UseReadableNamesAndBothEditionMetadata()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, true, false);
        await SeedEditionAsync("Album (Deluxe Edition)", 4, true, false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source(album_id,source,source_id) VALUES({winnerId},'spotify','spotify-kept-album');");
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
        Assert.NotEmpty(preview.Comparisons);
        Assert.Equal(preview.Moves.Count, preview.Comparisons.Count);
        foreach (var row in preview.Comparisons)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.SourceTitle));
            Assert.False(string.IsNullOrWhiteSpace(row.KeptTitle));
            Assert.DoesNotContain(_folder.RootPath, row.SourceFileLabel, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_folder.RootPath, row.KeptFileLabel, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_folder.RootPath, row.IntendedFolder, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Album", row.KeptAlbum);
            Assert.NotEqual("None", row.KeptAlbumIds);
            Assert.Contains("tracks ", row.KeptTotals, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CompleteEnhancement_ReportsSuccessOnlyWhenReviewedFinalPathsExist()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, true, false);
        await SeedEditionAsync("Album (Deluxe Edition)", 4, true, false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted, string.Join(" ", applied.Errors));

        var operationPath = Path.Join(_tempRoot, "operations", applied.OperationId + ".json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(operationPath))!.AsObject();
        node["phase"] = LibraryAlbumMergeService.PhaseEnhancementPending;
        node["enhancementJobIds"] = new JsonArray("job-1");
        await File.WriteAllTextAsync(operationPath, node.ToJsonString());

        var pending = await _service.GetOperationAsync(applied.OperationId, CancellationToken.None);
        Assert.Equal("enhancement_pending", pending!.Status);

        var completed = await _service.CompleteEnhancementAsync(applied.OperationId, CancellationToken.None);
        Assert.NotNull(completed);
        Assert.Equal("completed", completed!.Status);

        node = JsonNode.Parse(await File.ReadAllTextAsync(operationPath))!.AsObject();
        node["phase"] = LibraryAlbumMergeService.PhaseEnhancementPending;
        await File.WriteAllTextAsync(operationPath, node.ToJsonString());

        var finalPath = completed.AffectedFilePaths.First(path => File.Exists(path));
        var backup = finalPath + ".held";
        File.Move(finalPath, backup);
        try
        {
            var incomplete = await _service.CompleteEnhancementAsync(applied.OperationId, CancellationToken.None);
            Assert.Equal("recovery_required", incomplete!.Status);
            Assert.Contains(incomplete.Errors, error => error.Contains("reviewed final path", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Move(backup, finalPath);
        }
    }

    [Fact]
    public async Task RollbackEnhancement_RestoresOverwrittenFieldsPicturesAndSidecars()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, true, false);
        await SeedEditionAsync("Album (Deluxe Edition)", 4, true, false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        File.WriteAllText(Path.ChangeExtension(preview.Moves.First().SourcePath, ".lrc"), "[00:00.00] Lyrics");
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = preview.Moves.First(candidate => candidate.SidecarMoves.Count > 0);
        var sourceSidecar = Path.ChangeExtension(move.SourcePath, ".lrc");
        var destinationSidecar = Path.ChangeExtension(move.DestinationPath, ".lrc");
        var sidecarHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("[00:00.00] Lyrics")));

        string originalAlbum;
        string[] originalArtists;
        uint originalTrack;
        using (var file = TagFile.Create(move.SourcePath))
        {
            originalAlbum = file.Tag.Album ?? string.Empty;
            originalArtists = (file.Tag.AlbumArtists ?? Array.Empty<string>()).ToArray();
            originalTrack = file.Tag.Track;
        }

        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted, string.Join(" ", result.Errors));
        Assert.True(File.Exists(destinationSidecar), "the sidecar should have followed the reviewed move");

        // Simulate an enhancement job (or organization stage) overwriting reviewed fields.
        using (var file = TagFile.Create(move.DestinationPath))
        {
            file.Tag.Album = "Wrong Edition";
            file.Tag.AlbumArtists = ["Wrong Artist"];
            file.Tag.Track = 99;
            file.Tag.Disc = 3;
            file.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector([1, 2, 3, 4]))
            {
                Type = TagLib.PictureType.FrontCover, MimeType = "image/png"
            }];
            file.Save();
        }

        var rolledBack = await _service.RollbackEnhancementAsync(result.OperationId, CancellationToken.None);
        Assert.Equal("recovery_required", rolledBack.Status);
        Assert.Empty(rolledBack.Errors);

        using (var file = TagFile.Create(move.DestinationPath))
        {
            Assert.Equal(originalAlbum, file.Tag.Album ?? string.Empty);
            Assert.Equal(originalArtists, file.Tag.AlbumArtists ?? Array.Empty<string>());
            Assert.Equal(originalTrack, file.Tag.Track);
            Assert.Empty(file.Tag.Pictures ?? Array.Empty<TagLib.IPicture>());
        }

        Assert.False(File.Exists(destinationSidecar));
        Assert.True(File.Exists(sourceSidecar));
        Assert.Equal(sidecarHash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            await File.ReadAllBytesAsync(sourceSidecar))));
    }

    [Fact]
    public async Task Journal_CapturesEmbeddedPictureBeforeImage()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, true, false);
        await SeedEditionAsync("Album (Deluxe Edition)", 4, true, false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = preview.Moves.First();

        var cover = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");
        using (var file = TagFile.Create(move.SourcePath))
        {
            file.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(cover))
            {
                Type = TagLib.PictureType.FrontCover,
                MimeType = "image/png",
                Description = "Cover"
            }];
            file.Save();
        }

        var reviewed = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var service = CreateService(new Dictionary<string, int>(),
            afterMetadataTagFieldsSaved: () => throw new OperationCanceledException("stop"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ApplyAsync(request, reviewed.Fingerprint, CancellationToken.None));

        var operation = Path.GetFileNameWithoutExtension(
            Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single());
        var journal = File.ReadAllText(Path.Join(_tempRoot, "operations", operation + ".json"));
        Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cover)), journal);
        Assert.Contains("image/png", journal);
    }

    [Fact]
    public async Task RepeatApply_WhenAllSourceTracksMoved_ReturnsSameOperation()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Source", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Winner", 1, stereoTracks: true, atmosTracks: false);
        var sourceId = await ScalarLongAsync("SELECT id FROM album WHERE title = 'Source';");
        var winnerId = await ScalarLongAsync("SELECT id FROM album WHERE title = 'Winner';");
        await ExecuteSqlAsync($@"
            UPDATE track SET title = 'Unique Source', tag_title = 'Unique Source', tag_isrc = 'UNIQUE-SOURCE'
            WHERE album_id = {sourceId};
            UPDATE track_source SET source_id = 'UNIQUE-SOURCE'
            WHERE source = 'isrc' AND track_id IN (SELECT id FROM track WHERE album_id = {sourceId});");

        var request = new LibraryAlbumMergeService.AlbumMergeRequest(
            _artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
        Assert.Single(preview.Moves);
        Assert.Empty(preview.Overlaps);

        var first = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(first.MigrationCompleted);

        var second = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.Equal(first.OperationId, second.OperationId);
        Assert.True(second.MigrationCompleted);
        Assert.Equal(1, await ScalarLongAsync(
            "SELECT COUNT(*) FROM album WHERE title = 'Source';"));
        Assert.Equal(0, await ScalarLongAsync(
            $"SELECT COUNT(*) FROM track WHERE album_id = {sourceId};"));
        Assert.Single(Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json"));
        Assert.Empty(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Source"), "*.wav"));
        Assert.Equal(2, Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Winner"), "*.wav").Length);
    }

    [Fact]
    public async Task ExplicitFolder_RepeatedApplyAndRecovery_StayInOriginalOperation()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false, folder: _folder);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false, folder: _folder);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(
            _artistId, winnerId, sourceId, "stereo") { FolderId = _folder.Id };
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var first = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        var second = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.Equal(first.OperationId, second.OperationId);
        var recovered = await CreateService(new Dictionary<string, int>())
            .RecoverAsync(first.OperationId, CancellationToken.None);
        Assert.True(recovered.MigrationCompleted);
        Assert.Single(Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json"));
    }

    // ---- Task 1: stale sidecars and audio-before-sidecar gating --------------

    [Fact]
    public async Task RecoverAsync_StaleCompletedSidecarConflictCannotComplete()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var destinationLyrics = Path.ChangeExtension(move.DestinationPath, ".lrc");
        await File.WriteAllTextAsync(Path.ChangeExtension(move.SourcePath, ".lrc"), "reviewed lyrics");
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId); // leaves sidecar completed=true
        await File.WriteAllTextAsync(destinationLyrics, "unrelated lyrics");

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.False(recovered.MigrationCompleted);
        Assert.Equal("recovery_required", recovered.Status);
        Assert.Equal("unrelated lyrics", await File.ReadAllTextAsync(destinationLyrics));
        var journal = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Join(_tempRoot, "operations", applied.OperationId + ".json")))!;
        var sidecar = journal["moves"]![0]!["sidecarPairs"]![0]!;
        Assert.False((bool?)sidecar["completed"]);
    }

    [Fact]
    public async Task RecoverAsync_StaleCompletedMissingSidecarCannotComplete()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        await File.WriteAllTextAsync(Path.ChangeExtension(move.SourcePath, ".lrc"), "reviewed lyrics");
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId);
        File.Delete(Path.ChangeExtension(move.DestinationPath, ".lrc"));

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.False(recovered.MigrationCompleted);
        Assert.Equal("recovery_required", recovered.Status);
        Assert.Contains(recovered.Errors, error => error.Contains("sidecar", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RecoverAsync_InvalidAudioDoesNotMovePendingSidecars()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        await File.WriteAllTextAsync(Path.ChangeExtension(move.SourcePath, ".lrc"), "reviewed lyrics");
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var applied = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(applied.MigrationCompleted);

        await MarkJournalIncompleteAsync(applied.OperationId);
        await SetJournalSidecarsIncompleteAsync(applied.OperationId);
        var sourceLyrics = Path.ChangeExtension(move.SourcePath, ".lrc");
        var destinationLyrics = Path.ChangeExtension(move.DestinationPath, ".lrc");
        File.Move(destinationLyrics, sourceLyrics);
        await File.WriteAllTextAsync(move.DestinationPath, "unrelated audio");

        var recovered = await _service.RecoverAsync(applied.OperationId, CancellationToken.None);

        Assert.False(recovered.MigrationCompleted);
        Assert.True(File.Exists(sourceLyrics));
        Assert.False(File.Exists(destinationLyrics));
        Assert.Equal("unrelated audio", await File.ReadAllTextAsync(move.DestinationPath));
    }

    // ---- Task 2: durable post-tag boundary -----------------------------------

    [Fact]
    public async Task PostTagFailure_LeavesDurableTaggedStateForRecovery()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        _service = CreateService(
            new Dictionary<string, int>(),
            afterTagSave: () => throw new OperationCanceledException("stop after tag save"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));

        var journal = JsonNode.Parse(await File.ReadAllTextAsync(
            Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single()))!.AsObject();
        var action = journal["moves"]![0]!;
        Assert.Equal("tagged", (string?)action["state"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)action["evidenceAfterTag"]));
        Assert.True(File.Exists(move.SourcePath));
    }

    [Fact]
    public async Task InterruptionAfterAudioMove_ReopensAndCompletesRecovery()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var firstPreview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var sourceLyrics = Path.ChangeExtension(Assert.Single(firstPreview.Moves).SourcePath, ".lrc");
        await File.WriteAllTextAsync(sourceLyrics, "recovered lyrics");

        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        _service = CreateService(
            new Dictionary<string, int>(),
            afterAudioMove: () => throw new OperationCanceledException("stop after audio move"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));

        Assert.False(File.Exists(move.SourcePath));
        Assert.True(File.Exists(move.DestinationPath));
        var operationId = Path.GetFileNameWithoutExtension(
            Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single());
        var reopened = CreateService(new Dictionary<string, int>());

        var recovered = await reopened.RecoverAsync(operationId, CancellationToken.None);

        Assert.True(recovered.MigrationCompleted);
        Assert.Empty(recovered.Errors);
        Assert.True(File.Exists(Path.ChangeExtension(move.DestinationPath, ".lrc")));
        Assert.False(File.Exists(sourceLyrics));
        Assert.Single(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav"));
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT album_id, path FROM track t JOIN track_local tl ON tl.track_id=t.id "
            + "JOIN audio_file af ON af.id=tl.audio_file_id WHERE t.id = $id;";
        command.Parameters.AddWithValue("$id", move.TrackId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(winnerId, reader.GetInt64(0));
        Assert.Equal(move.DestinationPath, reader.GetString(1));
    }

    // ---- R4: revalidate links inside the index transaction ------------------

    [Fact]
    public async Task Apply_RejectsAtmosLinkAddedAfterPreviewValidation()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: true);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var atmosTrackId = await ScalarLongAsync($@"
            SELECT t.id FROM track t WHERE t.album_id = {sourceId} AND t.title = 'Atmos Track';");
        var atmosPath = await ScalarStringAsync($@"
            SELECT af.path FROM track_local tl
            JOIN audio_file af ON af.id = tl.audio_file_id
            WHERE tl.track_id = {atmosTrackId};");

        _service = CreateService(new Dictionary<string, int>(), () =>
            ExecuteSqlAsync($"UPDATE track_local SET track_id = {move.TrackId} WHERE track_id = {atmosTrackId};")
                .GetAwaiter().GetResult());
        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.False(result.MigrationCompleted);
        Assert.Equal("recovery_required", result.Status);
        Assert.Equal(sourceId, await ScalarLongAsync($"SELECT album_id FROM track WHERE id = {atmosTrackId};"));
        Assert.Equal(move.TrackId, await ScalarLongAsync(
            $"SELECT track_id FROM track_local WHERE audio_file_id = (SELECT id FROM audio_file WHERE path = '{atmosPath}');"));
        Assert.True(File.Exists(atmosPath));
    }

    // ---- Task 6: end-to-end preservation ------------------------------------

    [Fact]
    public async Task EndToEnd_MergeAgreesWithPhysicalTagsIndexAndRefreshOutbox()
    {
        await SeedArtistAsync();
        var second = await AddSecondFolderAsync("Second");
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false, folder: second);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: false, folder: second);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = preview.Moves.Single(candidate => candidate.Title == "Deluxe Only");
        // Embed the indexed title in the real file so the scanner matches the SAME track row.
        using (var audio = TagFile.Create(move.SourcePath))
        {
            audio.Tag.Title = "Deluxe Only";
            audio.Save();
        }

        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted);

        var movedPath = Path.GetFullPath(move.DestinationPath);
        using (var audio = TagFile.Create(movedPath))
        {
            Assert.Equal("Album", audio.Tag.Album);
            Assert.Equal((uint)move.AssignedTrackNo!.Value, audio.Tag.Track);
            Assert.Equal("Artist", string.Join(",", audio.Tag.AlbumArtists));
        }

        var variants = await _repository.GetAlbumTrackAudioVariantsAsync(winnerId);
        var indexed = variants.Values.SelectMany(files => files)
            .Single(file => string.Equals(Path.GetFullPath(file.FilePath ?? string.Empty), movedPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(move.TrackId, indexed.TrackId);

        // Real LocalLibraryScanner produces the ingest payload; no constructed scan DTO.
        var configStore = new LibraryConfigStore(
            _repository, NullLogger<LibraryConfigStore>.Instance, new TestWebHostEnvironment(_tempRoot));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var scanner = new LocalLibraryScanner(
            configStore,
            settings,
            new AudioQualitySignalAnalyzer(NullLogger<AudioQualitySignalAnalyzer>.Instance),
            NullLogger<LocalLibraryScanner>.Instance);
        var folders = await _repository.GetFoldersAsync();
        var snapshot = scanner.ScanFiles(second, [movedPath], progress: null, CancellationToken.None);
        var payload = LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot);
        var scanned = Assert.Single(payload.Tracks);
        Assert.Equal("Album", scanned.AlbumTitle);
        Assert.Equal(movedPath, scanned.FilePath);
        Assert.Equal("stereo", scanned.AudioVariant);
        await _repository.IngestLocalScanAsync(
            folders, payload.Artists, payload.Albums, payload.Tracks,
            pruneMissingArtists: false, CancellationToken.None);

        var scannedIds = await _repository.GetTrackIdsByFilePathsAsync([movedPath], CancellationToken.None);
        Assert.Equal(move.TrackId, scannedIds[movedPath]);
        var afterRescan = await _repository.GetAlbumTracksAsync(winnerId);
        Assert.Single(afterRescan.Where(track => track.Id == move.TrackId && track.Title == "Deluxe Only"));
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM audio_file WHERE path = $path AND folder_id = $folder;";
            command.Parameters.AddWithValue("$path", movedPath);
            command.Parameters.AddWithValue("$folder", second.Id);
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }

        // Real outbox job processing with native-shaped fake Plex responses.
        using var handler = new FakePlexHandler { TrackPath = movedPath, LocationPath = second.RootPath };
        await _repository.UpsertMediaServerPathMappingAsync(
            "plex", second.RootPath, second.RootPath, CancellationToken.None);
        var auth = new PlatformAuthService(
            new TestWebHostEnvironment(_tempRoot),
            NullLogger<PlatformAuthService>.Instance,
            new EphemeralDataProtectionProvider());
        await auth.SaveAsync(new PlatformAuthState
        {
            Plex = new PlexAuth { Url = "http://plex.local:32400", Token = "token" }
        });
        var refresh = new MediaServerLibraryRefreshService(
            auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!,
            _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(
            _repository, refresh, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var indexedTrackId = await _repository.GetTrackIdForFilePathAsync(movedPath, CancellationToken.None);
        Assert.NotNull(indexedTrackId);
        await outbox.EnqueueTargetAsync(second.Id, "plex", [movedPath], CancellationToken.None);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
            SELECT destination_folder_id, changed_file_paths_json, requested_track_ids_json
            FROM media_server_refresh_outbox WHERE target_service = 'plex';";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(second.Id, reader.GetInt64(0));
            Assert.Contains(movedPath, reader.GetString(1), StringComparison.Ordinal);
            Assert.Contains(indexedTrackId.Value.ToString(), reader.GetString(2), StringComparison.Ordinal);
        }

        await ExecuteSqlAsync("UPDATE media_server_refresh_outbox SET next_attempt_utc = datetime('now','-1 second');");
        var owner = (string)typeof(MediaServerRefreshOutboxService)
            .GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        // The first pass submits the scoped scan; later passes ingest and reconcile identities.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await ExecuteSqlAsync(
                "UPDATE media_server_refresh_outbox SET next_attempt_utc = datetime('now','-1 second');");
            var claimed = await _repository.ClaimDueMediaServerRefreshesAsync(
                1, TimeSpan.FromMinutes(5), owner);
            if (claimed.Count == 0)
            {
                break;
            }

            await (Task)process.Invoke(outbox, [claimed[0], CancellationToken.None])!;
        }

        var persisted = await _repository.GetMediaServerRefreshOutboxAsync(job.Id);
        Assert.NotNull(persisted);
        Assert.Equal("completed", persisted!.Status);
        Assert.Null(persisted.LastError);
        var identities = await _repository.GetMediaServerItemIdsByTrackIdsAsync(
            "plex", [indexedTrackId.Value]);
        Assert.Equal("plex-track-1", identities[indexedTrackId.Value]);
        Assert.True(handler.RefreshCount > 0, "The fake Plex endpoint was never asked to scan.");
    }

    private sealed class FakePlexHandler : HttpMessageHandler
    {
        public int RefreshCount { get; private set; }
        public string? TrackPath { get; set; }
        public string? LocationPath { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = $"<MediaContainer><Directory key='7' type='artist' title='Music'><Location path='{EscapeXml(LocationPath ?? string.Empty)}'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                RefreshCount++;
                payload = "<MediaContainer/>";
            }
            else if (url.Contains("X-Plex-Container-Start=0", StringComparison.Ordinal))
            {
                payload = $"<MediaContainer><Track ratingKey='plex-track-1' title='Deluxe Only' duration='120000'><Media><Part file='{EscapeXml(TrackPath ?? string.Empty)}' size='1000'/></Media></Track></MediaContainer>";
            }
            else
            {
                payload = "<MediaContainer/>";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload)
            });
        }

        private static string EscapeXml(string value)
            => value.Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("'", "&apos;", StringComparison.Ordinal)
                .Replace("\"", "&quot;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public TestWebHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            WebRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
            WebRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
    }

    // ---- Metadata consistency: album identities ------------------------------

    [Fact]
    public async Task Merge_ReconcilesDifferentEditionAlbumIdsToWinnerCaseSensitively()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) "
            + $"VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) "
            + $"VALUES ({sourceId}, 'spotify', 'DELUXE-ID');");

        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        LocalAutoTagRunner.WriteReviewedAlbumIdentity(move.SourcePath, "spotify", "winner-id");

        preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
        var result = await _service.ApplyAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted);

        var names = LocalAutoTagRunner.IdentityRawNames("spotify", ProviderIdentityField.AlbumId);
        Assert.True(names.Any(name => string.Equals(
            LocalAutoTagRunner.ReadRawIdentityValue(move.DestinationPath, name),
            "WINNER-ID", StringComparison.Ordinal)));
        using (var audio = TagFile.Create(move.DestinationPath))
        {
            Assert.Equal(2u, audio.Tag.TrackCount);
            Assert.Equal(1u, audio.Tag.DiscCount);
        }
    }

    [Fact]
    public async Task Merge_RewritesStaleIdentityOnStationaryWinnerFile()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) "
            + $"VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var winnerFile = (await _repository.GetAlbumTrackAudioVariantsAsync(winnerId))
            .Values.SelectMany(files => files).Single(file => !string.IsNullOrWhiteSpace(file.FilePath));
        LocalAutoTagRunner.WriteReviewedAlbumIdentity(winnerFile.FilePath!, "spotify", "OLD-ID");

        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted);

        Assert.True(LocalAutoTagRunner.IdentityRawNames("spotify", ProviderIdentityField.AlbumId)
            .Any(name => string.Equals(
                LocalAutoTagRunner.ReadRawIdentityValue(winnerFile.FilePath!, name),
                "WINNER-ID", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task IndexFailure_RestoresAlbumIdentityTotalsAndAliases()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) "
            + $"VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        LocalAutoTagRunner.WriteReviewedAlbumIdentity(move.SourcePath, "spotify", "SOURCE-ID");
        preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);

        await ExecuteSqlAsync(@"
            CREATE TRIGGER injected_index_failure BEFORE UPDATE ON audio_file
            BEGIN SELECT RAISE(ABORT, 'injected index failure'); END;");
        try
        {
            var result = await _service.ApplyAsync(
                new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
                preview.Fingerprint, CancellationToken.None);
            Assert.False(result.MigrationCompleted);
        }
        finally
        {
            await ExecuteSqlAsync("DROP TRIGGER injected_index_failure;");
        }

        Assert.True(File.Exists(move.SourcePath));
        Assert.True(LocalAutoTagRunner.IdentityRawNames("spotify", ProviderIdentityField.AlbumId)
            .Any(name => string.Equals(
                LocalAutoTagRunner.ReadRawIdentityValue(move.SourcePath, name),
                "SOURCE-ID", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task IndexFailure_RestoresOriginallyAbsentAlbumIdsAndTotals()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        using (var audio = TagFile.Create(move.SourcePath))
        {
            audio.Tag.TrackCount = 7;
            audio.Tag.DiscCount = 4;
            audio.Save();
        }
        var names = LocalAutoTagRunner.IdentityRawNames("spotify", ProviderIdentityField.AlbumId);
        Assert.All(names, name => Assert.False(LocalAutoTagRunner.HasRawIdentityValue(move.SourcePath, name)));
        preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        await ExecuteSqlAsync("CREATE TRIGGER injected_index_failure BEFORE UPDATE ON audio_file BEGIN SELECT RAISE(ABORT, 'index failure'); END;");

        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.False(result.MigrationCompleted);
        Assert.True(File.Exists(move.SourcePath));
        Assert.All(names, name => Assert.False(LocalAutoTagRunner.HasRawIdentityValue(move.SourcePath, name), name));
        using var restored = TagFile.Create(move.SourcePath);
        Assert.Equal(7u, restored.Tag.TrackCount);
        Assert.Equal(4u, restored.Tag.DiscCount);
    }

    [Fact]
    public async Task IndexFailure_RestoresStationaryWinnerIdentityAndTotals()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var winner = (await _repository.GetAlbumTrackAudioVariantsAsync(winnerId)).Values.SelectMany(files => files).Single();
        var winnerPath = winner.FilePath!;
        LocalAutoTagRunner.WriteReviewedAlbumIdentity(winnerPath, "spotify", "OLD-ID");
        using (var audio = TagFile.Create(winnerPath))
        {
            audio.Tag.TrackCount = 9;
            audio.Tag.DiscCount = 4;
            audio.Save();
        }
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        await ExecuteSqlAsync("CREATE TRIGGER injected_index_failure BEFORE UPDATE ON audio_file BEGIN SELECT RAISE(ABORT, 'index failure'); END;");

        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.False(result.MigrationCompleted);
        Assert.Equal("OLD-ID", LocalAutoTagRunner.ReadRawIdentityValue(winnerPath, "SPOTIFY_ALBUM_ID"));
        using var restored = TagFile.Create(winnerPath);
        Assert.Equal(9u, restored.Tag.TrackCount);
        Assert.Equal(4u, restored.Tag.DiscCount);
        var journal = JsonNode.Parse(await File.ReadAllTextAsync(Path.Join(_tempRoot, "operations", result.OperationId + ".json")))!;
        Assert.All(journal["winnerMetadataMoves"]!.AsArray(), action => Assert.Equal("compensated", (string?)action!["state"]));
    }

    [Fact]
    public async Task StationaryTagCheckpoint_ReopensAndCompletesRecovery()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var count = 0;
        _service = CreateService(new Dictionary<string, int>(), afterTagSave: () =>
        {
            if (++count == 2) throw new OperationCanceledException("stop after stationary tags");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));
        var journalPath = Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single();
        var journal = JsonNode.Parse(await File.ReadAllTextAsync(journalPath))!;
        var winnerAction = Assert.Single(journal["winnerMetadataMoves"]!.AsArray());
        Assert.Equal("tagged", (string?)winnerAction!["state"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)winnerAction["evidenceAfterTag"]));

        var reopened = CreateService(new Dictionary<string, int>());
        var recovered = await reopened.RecoverAsync(Path.GetFileNameWithoutExtension(journalPath), CancellationToken.None);
        Assert.True(recovered.MigrationCompleted);
        Assert.Empty(recovered.Errors);
        var repeated = await reopened.RecoverAsync(recovered.OperationId, CancellationToken.None);
        Assert.True(repeated.MigrationCompleted);
        Assert.Single(Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "02*.wav"));
    }

    [Fact]
    public async Task StationaryPartialTagFailure_IsJournaledAndCompensatedBeforeIndexCommit()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var winnerPath = (await _repository.GetAlbumTrackAudioVariantsAsync(winnerId)).Values.SelectMany(files => files).Single().FilePath!;
        LocalAutoTagRunner.WriteReviewedAlbumIdentity(winnerPath, "spotify", "OLD-ID");
        using (var audio = TagFile.Create(winnerPath))
        {
            audio.Tag.TrackCount = 9;
            audio.Tag.DiscCount = 4;
            audio.Save();
        }
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        var injected = false;
        _service = CreateService(new Dictionary<string, int>(), afterMetadataTagFieldsSaved: () =>
        {
            injected = true;
            var journalPath = Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json").Single();
            var journal = JsonNode.Parse(File.ReadAllText(journalPath))!;
            var action = Assert.Single(journal["winnerMetadataMoves"]!.AsArray());
            Assert.Equal("tagging", (string?)action!["state"]);
            using var partial = TagFile.Create(winnerPath);
            Assert.Equal(2u, partial.Tag.TrackCount);
            Assert.Equal("OLD-ID", LocalAutoTagRunner.ReadRawIdentityValue(winnerPath, "SPOTIFY_ALBUM_ID"));
            throw new IOException("failure between tag fields and provider IDs");
        });

        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);

        Assert.True(injected);
        Assert.False(result.MigrationCompleted);
        Assert.Equal("recovery_required", result.Status);
        Assert.True(File.Exists(move.SourcePath));
        Assert.False(File.Exists(move.DestinationPath));
        Assert.Equal(move.TrackId, await _repository.GetTrackIdForFilePathAsync(move.SourcePath, CancellationToken.None));
        Assert.Equal("OLD-ID", LocalAutoTagRunner.ReadRawIdentityValue(winnerPath, "SPOTIFY_ALBUM_ID"));
        using var restored = TagFile.Create(winnerPath);
        Assert.Equal(9u, restored.Tag.TrackCount);
        Assert.Equal(4u, restored.Tag.DiscCount);
        Assert.All(LocalAutoTagRunner.IdentityRawNames("spotify", ProviderIdentityField.AlbumId),
            name => Assert.False(LocalAutoTagRunner.HasRawIdentityValue(move.SourcePath, name)));

        var recovered = await CreateService(new Dictionary<string, int>()).RecoverAsync(result.OperationId, CancellationToken.None);
        Assert.True(recovered.MigrationCompleted);
        Assert.True(File.Exists(move.DestinationPath));
    }

    [Fact]
    public async Task Preview_BlocksAlbumIdentityWithNoConfirmedWinnerEvidence()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_source (album_id, source, source_id) "
            + $"VALUES ({winnerId}, 'spotify', 'WINNER-ID');");
        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        var move = Assert.Single(preview.Moves);
        LocalAutoTagRunner.WriteReviewedAlbumIdentity(move.SourcePath, "musicbrainz", "MB-RELEASE");

        var blocked = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);

        Assert.False(blocked.CanApply);
        Assert.Contains(blocked.Blockers, blocker =>
            blocker.Contains("no confirmed winner musicbrainz", StringComparison.OrdinalIgnoreCase));
    }

    // ---- Metadata consistency: per-disc numbering ----------------------------

    [Fact]
    public async Task Numbering_CollidingIncomingSlots_GetDistinctAssignments()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync(@"
            UPDATE track SET track_no = 1, tag_track_no = 1 WHERE album_id = $album AND title = '02 - Track 2';
            UPDATE track SET track_no = 2, tag_track_no = 2 WHERE album_id = $album AND title = 'Deluxe Only';"
            .Replace("$album", sourceId.ToString(), StringComparison.Ordinal));

        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        var assigned = preview.Moves.Select(move => move.AssignedTrackNo).ToList();
        Assert.Equal(2, assigned.Count);
        Assert.Equal(2, assigned.Distinct().Count());
        Assert.True(
            assigned.OrderBy(number => number).SequenceEqual(new int?[] { 2, 3 }),
            string.Join(",", preview.Moves.Select(move => $"{move.Title}:{move.Disc}:{move.TrackNo}->{move.AssignedTrackNo}")));
    }

    [Fact]
    public async Task Numbering_SameTrackNumberOnDifferentDiscs_IsKept()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        await ExecuteSqlAsync(@"
            UPDATE track SET disc = 2, tag_disc = 2, track_no = 1, tag_track_no = 1
            WHERE album_id = $album AND title = '02 - Track 2';
            UPDATE track SET disc = 2, tag_disc = 2, track_no = 2, tag_track_no = 2
            WHERE album_id = $album AND title = 'Deluxe Only';"
            .Replace("$album", sourceId.ToString(), StringComparison.Ordinal));

        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            CancellationToken.None);
        var first = preview.Moves.Single(move => move.SourcePath.EndsWith("02 - Track 2.wav", StringComparison.Ordinal));
        var second = preview.Moves.Single(move => move.Title == "Deluxe Only");
        Assert.Equal(1, first.AssignedTrackNo);
        Assert.Equal(2, second.AssignedTrackNo);
        Assert.Equal(2, first.Disc);

        var result = await _service.ApplyAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo"),
            preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted);
        using (var audio = TagFile.Create(first.DestinationPath))
        {
            Assert.Equal(2u, audio.Tag.TrackCount);
            Assert.Equal(2u, audio.Tag.DiscCount);
        }

        using (var winnerAudio = TagFile.Create(preview.Moves.Count > 0
            ? Directory.GetFiles(Path.Join(_folder.RootPath, "Artist", "Album"), "01*.wav").Single()
            : first.DestinationPath))
        {
            Assert.Equal(1u, winnerAudio.Tag.TrackCount);
            Assert.Equal(2u, winnerAudio.Tag.DiscCount);
        }
    }

    // ---- L4: overlap policy must not skip unique recordings -----------------

    [Fact]
    public async Task SkipLoserOverlaps_MovesUniqueTracksAndKeepsActualOverlaps()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 2, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();

        var preview = await _service.BuildPreviewAsync(
            new LibraryAlbumMergeService.AlbumMergeRequest(
                _artistId, winnerId, sourceId, "stereo", LibraryAlbumMergeService.SkipLoserOverlaps),
            CancellationToken.None);

        Assert.Equal(2, preview.Overlaps.Count);
        Assert.Single(preview.Moves);
        Assert.Contains(preview.Moves, move => move.Title == "Deluxe Only");
        Assert.True(preview.CanApply, string.Join(" ", preview.Blockers));
    }

    // ---- L5: the reviewed plan must be invalidated by any relevant change ----

    [Fact]
    public async Task Apply_RejectsDestinationCollisionIntroducedAfterPreview()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);

        await File.WriteAllTextAsync(move.DestinationPath, "late collision");
        var originalLength = new FileInfo(move.SourcePath).Length;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));

        Assert.True(File.Exists(move.SourcePath));
        Assert.Equal(originalLength, new FileInfo(move.SourcePath).Length);
        Assert.Equal("late collision", await File.ReadAllTextAsync(move.DestinationPath));
    }

    [Fact]
    public async Task Apply_RejectsPreviewWhenWinnerRowMetadataChanged()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);

        await ExecuteSqlAsync($"UPDATE track SET tag_album = 'Replaced After Review' WHERE album_id = {winnerId};");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));
        Assert.True(File.Exists(move.SourcePath));
    }

    [Fact]
    public async Task Apply_RejectsPreviewWhenSourceFileEvidenceChanged()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);

        await File.AppendAllTextAsync(move.SourcePath, "tampered-after-review");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None));
        Assert.Contains("tampered-after-review", await File.ReadAllTextAsync(move.SourcePath));
    }

    // ---- L6: sidecars follow the reviewed destination stem ------------------

    [Fact]
    public async Task PreviewAndApply_DeriveSidecarNamesFromSuffixedDestinationStem()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 3, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var sourceDirectory = Path.Join(_folder.RootPath, "Artist", "Album (Deluxe Edition)");
        var uniquePath = Directory.GetFiles(sourceDirectory, "03*.wav").Single();
        var sidecarPath = Path.ChangeExtension(uniquePath, ".en.lrc");
        await File.WriteAllTextAsync(sidecarPath, "[00:01.00]hello\n");
        var winnerDirectory = Path.Join(_folder.RootPath, "Artist", "Album");
        await File.WriteAllTextAsync(
            Path.Join(winnerDirectory, Path.GetFileName(uniquePath)), "pre-existing collision");

        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = preview.Moves.Single(candidate => candidate.SourcePath == uniquePath);
        var expectedStem = Path.GetFileNameWithoutExtension(move.DestinationPath);

        Assert.EndsWith(" (2).wav", move.DestinationPath, StringComparison.Ordinal);
        Assert.Contains(move.SidecarMoves, sidecar =>
            string.Equals(Path.GetFileName(sidecar), expectedStem + ".en.lrc", StringComparison.Ordinal));

        var result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        Assert.True(result.MigrationCompleted);
        Assert.True(File.Exists(Path.Join(winnerDirectory, expectedStem + ".en.lrc")));
        Assert.False(File.Exists(sidecarPath));
    }

    // ---- L2: shared physical variants must not be silently reassigned -------

    [Theory]
    [InlineData("stereo")]
    [InlineData("atmos")]
    public async Task SharedVariantMerge_PreservesUntouchedMembershipAndRecordingIds(string channel)
    {
        await SeedArtistAsync();
        var originals = await SeedSharedVariantsAsync();
        var winnerId=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");
        var sourceId=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winnerId,sourceId,channel);
        var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);
        Assert.True(preview.CanApply,string.Join(" ",preview.Blockers));
        Assert.Equal(2,preview.Moves.Count);
        var retained=originals.Where(x=>x.AudioVariant!=channel).ToArray();
        var hashes=retained.ToDictionary(x=>x.FilePath,x=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(x.FilePath))));
        var ids=new Dictionary<string,long>();
        foreach(var track in retained) ids[track.FilePath]=(await _repository.GetTrackIdForFilePathAsync(track.FilePath))!.Value;
        var result=await _service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None);
        Assert.True(result.MigrationCompleted,string.Join(" ",result.Errors));
        foreach(var track in retained)
        {
            Assert.Equal(ids[track.FilePath],await _repository.GetTrackIdForFilePathAsync(track.FilePath));
            Assert.Equal(sourceId,await ScalarLongAsync($"SELECT album_id FROM track WHERE id={ids[track.FilePath]};"));
            Assert.Equal(hashes[track.FilePath],Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(track.FilePath))));
        }
        foreach(var move in preview.Moves)
        {
            var movedId=(await _repository.GetTrackIdForFilePathAsync(move.DestinationPath))!.Value;
            Assert.NotEqual(move.TrackId,movedId);
            Assert.Equal(winnerId,await ScalarLongAsync($"SELECT album_id FROM track WHERE id={movedId};"));
            Assert.Equal(2,await ScalarLongAsync($"SELECT COUNT(*) FROM track_source WHERE source='isrc' AND source_id=(SELECT source_id FROM track_source WHERE track_id={movedId} AND source='isrc');"));
            Assert.True(File.Exists(Path.ChangeExtension(move.DestinationPath,".lrc")));
            using var tag=TagFile.Create(move.DestinationPath);Assert.Equal("Deluxe",tag.Tag.Album);
        }
        var sourceLookup=await _repository.GetTrackIdsBySourceIdsAsync("isrc",new[]{"ISRC-Recording A"});
        var atmosPath=originals.First(x=>x.Title=="Recording A" && x.AudioVariant=="atmos").FilePath;
        if(channel=="atmos") atmosPath=preview.Moves.First(x=>x.Title=="Recording A").DestinationPath;
        Assert.Equal(await _repository.GetTrackIdForFilePathAsync(atmosPath),sourceLookup["ISRC-Recording A"]);
        Assert.Null(await _repository.GetLocalAlbumIdByTrackSourceIdAsync("isrc","ISRC-Recording A"));
        await _service.RecoverAsync(result.OperationId,CancellationToken.None);
        var configStore=new LibraryConfigStore(_repository,NullLogger<LibraryConfigStore>.Instance,new TestWebHostEnvironment(_tempRoot));
        var scanner=new LocalLibraryScanner(configStore,new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance),
            new AudioQualitySignalAnalyzer(NullLogger<AudioQualitySignalAnalyzer>.Instance),NullLogger<LocalLibraryScanner>.Instance);
        var paths=retained.Select(x=>x.FilePath).Concat(preview.Moves.Select(x=>x.DestinationPath)).ToArray();
        var membership=new Dictionary<string,long>();foreach(var path in paths) membership[path]=(await _repository.GetTrackIdForFilePathAsync(path))!.Value;
        foreach(var scanPaths in new[]{paths,paths.Reverse().ToArray()})
        {
            var scanned=scanner.ScanFiles(_folder,scanPaths,progress:null,CancellationToken.None);
            var payload=LocalLibrarySnapshotMapper.BuildIngestPayload(scanned);
            await _repository.IngestLocalScanAsync(await _repository.GetFoldersAsync(),payload.Artists,payload.Albums,payload.Tracks,pruneMissingArtists:false,CancellationToken.None);
            foreach(var path in paths)
            {
                var actual=await _repository.GetTrackIdForFilePathAsync(path);
                Assert.True(membership[path]==actual,$"Rescan changed membership at {path}: expected {membership[path]}, actual {actual}. Input: {JsonSerializer.Serialize(payload.Tracks.First(x=>x.FilePath==path))}. Rows: {await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'album',album_id,'title',title,'disc',disc,'track',track_no)) FROM track;")}");
            }
        }
        Assert.Equal(5,await ScalarLongAsync("SELECT COUNT(*) FROM track;"));

    }

    [Theory]
    [InlineData("tag")]
    [InlineData("move")]
    [InlineData("index-rollback")]
    [InlineData("index-committed")]
    public async Task SharedVariantMerge_ReopensAndRecoversAcrossCommitBoundaries(string stop)
    {
        await SeedArtistAsync();var originals=await SeedSharedVariantsAsync();
        var winner=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");
        var source=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        var service=CreateService(new Dictionary<string,int>(),
            afterTagSave:stop=="tag"?()=>throw new OperationCanceledException("tag checkpoint"):null,
            afterAudioMove:stop=="move"?()=>throw new OperationCanceledException("audio checkpoint"):null,
            beforeIndexCommit:stop=="index-rollback"?()=>throw new IOException("rollback index"):null,
            afterIndexCommit:stop=="index-committed"?()=>throw new OperationCanceledException("committed checkpoint"):null);
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo");
        var preview=await service.BuildPreviewAsync(request,CancellationToken.None);Assert.True(preview.CanApply,string.Join(" ",preview.Blockers));
        if(stop=="index-rollback")
        {
            var failed=await service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None);
            Assert.False(failed.MigrationCompleted);Assert.Equal(3,await ScalarLongAsync("SELECT COUNT(*) FROM track;"));
            foreach(var move in preview.Moves){Assert.True(File.Exists(move.SourcePath));Assert.False(File.Exists(move.DestinationPath));}
        }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None));
        var journal=Directory.GetFiles(Path.Join(_tempRoot,"operations"),"*.json").Single();var operation=Path.GetFileNameWithoutExtension(journal);
        var reopened=CreateService(new Dictionary<string,int>());
        var result=await reopened.RecoverAsync(operation,CancellationToken.None);Assert.True(result.MigrationCompleted,string.Join(" ",result.Errors));
        await reopened.RecoverAsync(operation,CancellationToken.None);
        Assert.Equal(5,await ScalarLongAsync("SELECT COUNT(*) FROM track;"));
        foreach(var move in preview.Moves){Assert.True(File.Exists(move.DestinationPath));Assert.False(File.Exists(move.SourcePath));}
        foreach(var kept in originals.Where(x=>x.AudioVariant=="atmos"))
        {Assert.True(File.Exists(kept.FilePath));var id=(await _repository.GetTrackIdForFilePathAsync(kept.FilePath))!.Value;Assert.Equal(source,await ScalarLongAsync($"SELECT album_id FROM track WHERE id={id};"));}
        var json=JsonNode.Parse(File.ReadAllText(journal))!;
        Assert.All(json["moves"]!.AsArray(),x=>Assert.True(x!["effectiveTrackId"]!.GetValue<long>()>0));
    }

    [Fact]
    public async Task Preview_BlocksCrossLibraryFolderMerge()
    {
        await SeedArtistAsync();var other=await AddSecondFolderAsync("Other");
        await SeedEditionAsync("Album",1,true,false,_folder);
        await SeedEditionAsync("Album (Deluxe Edition)",2,true,false,other);
        var (winner,source)=await EditionIdsAsync();
        var preview=await _service.BuildPreviewAsync(new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo"),CancellationToken.None);
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Blockers,x=>x.Contains("same library folder",StringComparison.OrdinalIgnoreCase));
        Assert.Empty(preview.Moves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedVariantPreview_ChangesWhenWinnerFileOrAlbumIdentityChanges(bool identityChange)
    {
        await SeedArtistAsync();await SeedSharedVariantsAsync();
        var winner=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");var source=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        await _repository.UpsertAlbumSourceLinkAsync(winner,"spotify","Winner-A",null);
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo");
        var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);Assert.True(preview.CanApply,string.Join(" ",preview.Blockers));
        if(identityChange) await _repository.UpsertAlbumSourceLinkAsync(winner,"spotify","Winner-B",null);
        else
        {
            var path=Directory.GetFiles(Path.Join(_folder.RootPath,"Artist","Deluxe"),"*.mp3").Single();
            using var tags=TagFile.Create(path);tags.Tag.TrackCount=99;tags.Save();
        }
        var changed=await _service.BuildPreviewAsync(request,CancellationToken.None);
        Assert.NotEqual(preview.Fingerprint,changed.Fingerprint);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>_service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None));
    }

    [Fact]
    public async Task SharedVariantMerge_PreservesPreferencesAndPartitionsOnlyProvenFileMetadata()
    {
        await SeedArtistAsync();await SeedSharedVariantsAsync();
        var winner=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");var source=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo");
        var initial=await _service.BuildPreviewAsync(request,CancellationToken.None);var move=initial.Moves.First();
        var other=(await _repository.GetAlbumTrackAudioVariantsAsync(source))[move.TrackId].Single(x=>x.AudioVariant=="atmos").FilePath!;
        await ExecuteSqlAsync($"""
            INSERT INTO track_genre VALUES({move.TrackId},'Preferred Genre');
            INSERT INTO track_style VALUES({move.TrackId},'Preferred Style');
            INSERT INTO personal_genre_lock(track_id,taxon_id,enabled) VALUES({move.TrackId},'locked-taxon',1);
            INSERT INTO personal_genre_scope_lock(scope_type,scope_id,taxon_id,enabled) VALUES('track',{move.TrackId},'locked-taxon',1);
            INSERT INTO personal_genre_track(track_id,primary_genre,resolver_version,resolved_at_utc) VALUES({move.TrackId},'Preferred Genre','test','2026-11-30');
            INSERT INTO personal_genre_resolution_history(track_id,resolver_version,resolved_at_utc) VALUES({move.TrackId},'test','2026-11-30');
            INSERT INTO track_shazam_cache(track_id,status,file_path) VALUES({move.TrackId},'matched','{move.SourcePath}');
            INSERT INTO track_analysis(track_id,status,energy) VALUES({move.TrackId},'completed',0.2);
            INSERT INTO media_server_track_variant_metadata VALUES({move.TrackId},'plex','stereo','stereo-item','{move.SourcePath}','2026-11-30');
            INSERT INTO media_server_track_variant_metadata VALUES({move.TrackId},'plex','atmos','atmos-item','{other}','2026-11-30');
            """);
        var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);
        var result=await _service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None);Assert.True(result.MigrationCompleted,string.Join(" ",result.Errors));
        var id=(await _repository.GetTrackIdForFilePathAsync(move.DestinationPath))!.Value;
        foreach(var table in new[]{"track_genre","track_style","personal_genre_lock","personal_genre_track"})
            Assert.Equal(2,await ScalarLongAsync($"SELECT COUNT(*) FROM {table} WHERE track_id IN ({move.TrackId},{id});"));
        Assert.Equal(2,await ScalarLongAsync($"SELECT COUNT(*) FROM personal_genre_scope_lock WHERE scope_type='track' AND scope_id IN ({move.TrackId},{id});"));
        Assert.Equal(id,await ScalarLongAsync($"SELECT track_id FROM track_shazam_cache WHERE file_path='{move.DestinationPath}';"));
        Assert.Equal(id,await ScalarLongAsync("SELECT track_id FROM media_server_track_variant_metadata WHERE target_item_id='stereo-item';"));
        Assert.Equal(move.TrackId,await ScalarLongAsync("SELECT track_id FROM media_server_track_variant_metadata WHERE target_item_id='atmos-item';"));
        Assert.Equal(move.TrackId,await ScalarLongAsync("SELECT track_id FROM track_analysis;"));
        Assert.Equal(move.TrackId,await ScalarLongAsync("SELECT track_id FROM personal_genre_resolution_history;"));
    }

    [Fact]
    public async Task SharedVariantMerge_CommittedRecoveryDoesNotHideChangedWinnerMetadata()
    {
        await SeedArtistAsync();await SeedSharedVariantsAsync();
        var winner=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");var source=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        var service=CreateService(new Dictionary<string,int>(),afterIndexCommit:()=>throw new OperationCanceledException("commit"));
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo");var preview=await service.BuildPreviewAsync(request,CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None));
        var winnerPath=Directory.GetFiles(Path.Join(_folder.RootPath,"Artist","Deluxe"),"Winner*.mp3").Single();
        File.AppendAllText(winnerPath,"changed externally");var changed=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(winnerPath)));
        var operation=Path.GetFileNameWithoutExtension(Directory.GetFiles(Path.Join(_tempRoot,"operations"),"*.json").Single());
        var result=await CreateService(new Dictionary<string,int>()).RecoverAsync(operation,CancellationToken.None);
        Assert.False(result.MigrationCompleted);Assert.Equal("recovery_required",result.Status);
        Assert.Equal(changed,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(winnerPath))));
        Assert.All(preview.Moves,move=>Assert.True(File.Exists(move.DestinationPath)));
        Assert.Equal(5,await ScalarLongAsync("SELECT COUNT(*) FROM track;"));
    }

    [Fact]
    public async Task SharedVariantPreview_RejectsAmbiguousPhysicalFileOwnership()
    {
        await SeedArtistAsync();await SeedSharedVariantsAsync();
        var winner=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");var source=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        var first=await ScalarLongAsync("SELECT id FROM track WHERE title='Recording A';");var second=await ScalarLongAsync("SELECT id FROM track WHERE title='Recording B';");
        var audio=await ScalarLongAsync($"SELECT af.id FROM audio_file af JOIN track_local tl ON tl.audio_file_id=af.id WHERE tl.track_id={first} AND af.audio_variant='stereo';");
        await ExecuteSqlAsync($"INSERT INTO track_local(track_id,audio_file_id) VALUES({second},{audio});");
        var dbBefore=await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'album',album_id,'track',track_no)) FROM track ORDER BY id;");
        var fileHashes=Directory.GetFiles(_tempRoot,"*",SearchOption.AllDirectories)
            .Where(path=>path.EndsWith(".mp3",StringComparison.OrdinalIgnoreCase)||path.EndsWith(".m4a",StringComparison.OrdinalIgnoreCase)||path.EndsWith(".lrc",StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path=>path,path=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        var preview=await _service.BuildPreviewAsync(new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo"),CancellationToken.None);
        Assert.False(preview.CanApply);Assert.Contains(preview.Blockers,x=>x.Contains("ambiguous",StringComparison.OrdinalIgnoreCase));
        Assert.Equal(dbBefore,await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'album',album_id,'track',track_no)) FROM track ORDER BY id;"));
        Assert.All(fileHashes,pair=>Assert.Equal(pair.Value,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(pair.Key)))));
    }

    [Fact]
    public async Task Apply_CleanupPreservesOtherRootAlbumAssociation()
    {
        await SeedArtistAsync();
        var other=await AddSecondFolderAsync("Other");
        await SeedEditionAsync("Album",1,true,false);
        await SeedEditionAsync("Album (Deluxe Edition)",2,true,false);
        var (winnerId,sourceId)=await EditionIdsAsync();
        await ExecuteSqlAsync($"INSERT INTO album_local(album_id,folder_id) VALUES({sourceId},{other.Id});");
        var before=await ScalarLongAsync($"SELECT COUNT(*) FROM album_local WHERE album_id={sourceId} AND folder_id={other.Id};");
        Assert.Equal(1L,before);

        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winnerId,sourceId,"stereo") with {FolderId=_folder.Id};
        var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);
        Assert.True(preview.CanApply,string.Join(" ",preview.Blockers));
        var result=await _service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None);
        Assert.True(result.MigrationCompleted,string.Join(" ",result.Errors));
        Assert.Equal(1L,await ScalarLongAsync($"SELECT COUNT(*) FROM album_local WHERE album_id={sourceId} AND folder_id={other.Id};"));
    }

    [Fact]
    public async Task Fingerprint_ChangingSidecarContentInvalidatesReview()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album",1,true,false);
        await SeedEditionAsync("Album (Deluxe Edition)",2,true,false);
        var (winnerId,sourceId)=await EditionIdsAsync();
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winnerId,sourceId,"stereo");
        var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);
        var move=Assert.Single(preview.Moves);
        var lyrics=Path.ChangeExtension(move.SourcePath,".lrc");
        await File.WriteAllTextAsync(lyrics,"reviewed lyrics");
        var reviewed=await _service.BuildPreviewAsync(request,CancellationToken.None);
        await File.WriteAllTextAsync(lyrics,"changed after review");
        var current=await _service.BuildPreviewAsync(request,CancellationToken.None);
        Assert.NotEqual(reviewed.Fingerprint,current.Fingerprint);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>
            _service.ApplyAsync(request,reviewed.Fingerprint,CancellationToken.None));
    }

    private async Task<List<LocalTrackScanDto>> SeedSharedVariantsAsync()
    {
        var tracks=new List<LocalTrackScanDto>();
        foreach(var (album,title,index) in new[]{("Deluxe","Winner",1),("Standard","Recording A",2),("Standard","Recording B",3)})
        foreach(var channel in album=="Deluxe" ? new[]{"stereo"} : new[]{"stereo","atmos"})
        {
            var path=Path.Join(_folder.RootPath,"Artist",album,title+"-"+channel+(channel=="atmos"?".m4a":".mp3"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var track=CreateTrack(album,title,path,index,"ISRC-"+title,channel=="atmos");
            using var fixture=await ProviderIdentityTestAudioFactory.CreateAsync(Path.GetExtension(path));
            Assert.True(fixture.Available,"Real encoded audio fixture required.");File.Copy(fixture.Path,path,true);
            if(channel=="atmos")
            {
                var info=new System.Diagnostics.ProcessStartInfo("ffmpeg"){UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true};
                foreach(var arg in new[]{"-hide_banner","-loglevel","error","-y","-f","lavfi","-i","anullsrc=r=48000:cl=5.1","-t","0.1","-c:a","eac3","-f","mp4",path}) info.ArgumentList.Add(arg);
                using var process=System.Diagnostics.Process.Start(info)!;var error=await process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();Assert.True(process.ExitCode==0,error);
            }
            using(var file=TagFile.Create(path)){file.Tag.Title=title;file.Tag.Performers=["Artist"];file.Tag.AlbumArtists=["Artist"];file.Tag.Album=album;file.Tag.Track=(uint)index;file.Tag.Disc=1;file.Tag.ISRC="ISRC-"+title;file.Save();}
            File.WriteAllText(Path.ChangeExtension(path,".lrc"),"[00:00.00] Lyrics");tracks.Add(track);
        }
        await _repository.IngestLocalScanAsync(await _repository.GetFoldersAsync(),[new LocalArtistScanDto("Artist",null)],
            [new LocalAlbumScanDto("Artist","Standard",null,[_folder.DisplayName],false),new LocalAlbumScanDto("Artist","Deluxe",null,[_folder.DisplayName],false)],tracks,cancellationToken:CancellationToken.None);
        return tracks.Where(x=>x.AlbumTitle=="Standard").ToList();
    }

    [Fact]
    public async Task RescanningEitherOrder_PreservesTrackIdentities()
    {
        await SeedArtistAsync();
        var originals = await SeedSharedVariantsAsync();
        var paths = originals.Select(track => track.FilePath!).ToList();
        var ids = await _repository.GetTrackIdsByFilePathsAsync(paths, CancellationToken.None);
        Assert.All(paths, path => Assert.True(ids.ContainsKey(path)));

        var configStore = new LibraryConfigStore(
            _repository, NullLogger<LibraryConfigStore>.Instance, new TestWebHostEnvironment(_tempRoot));
        var scanner = new LocalLibraryScanner(
            configStore,
            new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance),
            new AudioQualitySignalAnalyzer(NullLogger<AudioQualitySignalAnalyzer>.Instance),
            NullLogger<LocalLibraryScanner>.Instance);
        var folder = Assert.Single(await _repository.GetFoldersAsync());
        foreach (var order in new[] { paths, paths.AsEnumerable().Reverse().ToList() })
        {
            var snapshot = scanner.ScanFiles(folder, order, progress: null, CancellationToken.None);
            var payload = LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot);
            await _repository.IngestLocalScanAsync(
                [folder], payload.Artists, payload.Albums, payload.Tracks,
                pruneMissingArtists: false, CancellationToken.None);
            var after = await _repository.GetTrackIdsByFilePathsAsync(paths, CancellationToken.None);
            foreach (var path in paths)
            {
                Assert.Equal(ids[path], after[path]);
            }
        }
    }

    // ---- L3: moved audio must belong to the destination folder --------------

    [Fact]
    public async Task Apply_RejectsCrossLibraryFolderRelocationWithoutChangingFiles()
    {
        await SeedArtistAsync();var second=await AddSecondFolderAsync("Second");
        await SeedEditionAsync("Album",1,true,false,second);
        await SeedEditionAsync("Album (Deluxe Edition)",2,true,false,_folder);
        var (winner,source)=await EditionIdsAsync();
        var before=await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'folder',folder_id,'path',path)) FROM audio_file;");
        var paths=Directory.GetFiles(_tempRoot,"*.wav",SearchOption.AllDirectories);
        var hashes=paths.ToDictionary(path=>path,path=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        var request=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,"stereo");
        var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);Assert.False(preview.CanApply);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>_service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None));
        Assert.Equal(before,await ScalarStringAsync("SELECT json_group_array(json_object('id',id,'folder',folder_id,'path',path)) FROM audio_file;"));
        foreach(var (path,hash) in hashes) Assert.Equal(hash,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
    }

    [Theory]
    [InlineData("stereo")]
    [InlineData("atmos")]
    public async Task SharedVariantMerge_ExplicitFolderLeavesOtherLibraryRootUnchanged(string channel)
    {
        await SeedArtistAsync();var originals=await SeedSharedVariantsAsync();var other=await AddSecondFolderAsync("Other");
        var copies=new List<LocalTrackScanDto>();var hashes=new Dictionary<string,string>();
        foreach(var track in originals)
        {
            var path=Path.Join(other.RootPath,"Artist","Standard",Path.GetFileName(track.FilePath));Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(track.FilePath,path);File.Copy(Path.ChangeExtension(track.FilePath,".lrc"),Path.ChangeExtension(path,".lrc"));
            copies.Add(track with {FilePath=path});hashes[path]=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        }
        var winnerPath=Path.Join(other.RootPath,"Artist","Deluxe","winner.mp3");Directory.CreateDirectory(Path.GetDirectoryName(winnerPath)!);
        var winnerTrack=CreateTrack("Deluxe","Winner",winnerPath,1,"ISRC-Winner",false);
        File.Copy(Directory.GetFiles(Path.Join(_folder.RootPath,"Artist","Deluxe"),"*.mp3").Single(),winnerPath,true);copies.Add(winnerTrack);
        hashes[winnerPath]=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(winnerPath)));
        await _repository.IngestLocalScanAsync(await _repository.GetFoldersAsync(),[new LocalArtistScanDto("Artist",null)],
            [new LocalAlbumScanDto("Artist","Standard",null,[other.DisplayName],false),new LocalAlbumScanDto("Artist","Deluxe",null,[other.DisplayName],false)],copies,cancellationToken:CancellationToken.None);
        var winner=await ScalarLongAsync("SELECT id FROM album WHERE title='Deluxe';");var source=await ScalarLongAsync("SELECT id FROM album WHERE title='Standard';");
        var unscoped=new LibraryAlbumMergeService.AlbumMergeRequest(_artistId,winner,source,channel);
        Assert.False((await _service.BuildPreviewAsync(unscoped,CancellationToken.None)).CanApply);
        var ids=new Dictionary<string,long>();foreach(var path in hashes.Keys) ids[path]=(await _repository.GetTrackIdForFilePathAsync(path))!.Value;
        var request=unscoped with {FolderId=_folder.Id};var preview=await _service.BuildPreviewAsync(request,CancellationToken.None);
        Assert.True(preview.CanApply,string.Join(" ",preview.Blockers));Assert.Equal(2,preview.Moves.Count);
        Assert.All(preview.Moves,move=>{Assert.StartsWith(_folder.RootPath,move.SourcePath,StringComparison.Ordinal);Assert.StartsWith(_folder.RootPath,move.DestinationPath,StringComparison.Ordinal);});
        Assert.Contains(preview.Exclusions,x=>x.Reason.Contains("another library folder",StringComparison.OrdinalIgnoreCase));
        var result=await _service.ApplyAsync(request,preview.Fingerprint,CancellationToken.None);Assert.True(result.MigrationCompleted,string.Join(" ",result.Errors));
        await CreateService(new Dictionary<string,int>()).RecoverAsync(result.OperationId,CancellationToken.None);
        foreach(var (path,hash) in hashes){Assert.Equal(hash,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));Assert.Equal(ids[path],await _repository.GetTrackIdForFilePathAsync(path));}
        Assert.Equal(other.Id,await ScalarLongAsync($"SELECT folder_id FROM audio_file WHERE path='{winnerPath}';"));
        foreach(var copy in copies.Where(x=>x.AlbumTitle=="Standard")) Assert.Equal(source,await ScalarLongAsync($"SELECT album_id FROM track WHERE id={ids[copy.FilePath]};"));
    }

    // ---- L1: a failed index update must not silently leave files moved ------

    [Fact]
    public async Task Apply_IndexFailureAfterMove_CompensatesOrLeavesDurableRecovery()
    {
        await SeedArtistAsync();
        await SeedEditionAsync("Album", 1, stereoTracks: true, atmosTracks: false);
        await SeedEditionAsync("Album (Deluxe Edition)", 2, stereoTracks: true, atmosTracks: false);
        var (winnerId, sourceId) = await EditionIdsAsync();
        var request = new LibraryAlbumMergeService.AlbumMergeRequest(_artistId, winnerId, sourceId, "stereo");
        var preview = await _service.BuildPreviewAsync(request, CancellationToken.None);
        var move = Assert.Single(preview.Moves);

        await ExecuteSqlAsync(@"
            CREATE TRIGGER injected_index_failure BEFORE UPDATE ON audio_file
            BEGIN SELECT RAISE(ABORT, 'injected index failure'); END;");
        LibraryAlbumMergeService.AlbumMergeApplyResult? result = null;
        try
        {
            result = await _service.ApplyAsync(request, preview.Fingerprint, CancellationToken.None);
        }
        finally
        {
            await ExecuteSqlAsync("DROP TRIGGER injected_index_failure;");
        }

        if (result != null)
        {
            Assert.False(result.MigrationCompleted);
            Assert.Equal("recovery_required", result.Status);
        }

        var manifests = Directory.Exists(Path.Join(_tempRoot, "operations"))
            ? Directory.GetFiles(Path.Join(_tempRoot, "operations"), "*.json")
            : Array.Empty<string>();
        var durableRecovery = manifests.Length > 0
            && await File.ReadAllTextAsync(manifests[0]) is string json
            && json.Contains("recovery_required", StringComparison.OrdinalIgnoreCase);

        Assert.True(
            File.Exists(move.SourcePath) || durableRecovery,
            "The source file must be restored, or a durable recovery operation must exist.");
        if (!durableRecovery)
        {
            Assert.False(File.Exists(move.DestinationPath));
        }
    }

    private async Task<long> ScalarLongAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<string?> ScalarStringAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task SeedArtistAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO artist (name, sort_name) VALUES ('Artist', 'Artist') RETURNING id;";
        _artistId = Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<FolderDto> AddSecondFolderAsync(string displayName)
    {
        var root = Path.Join(_tempRoot, displayName);
        Directory.CreateDirectory(root);
        return await _repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: root,
            DisplayName: displayName,
            Enabled: true,
            LibraryName: displayName,
            DesiredQuality: "flac",
            ConvertEnabled: false,
            ConvertFormat: null,
            ConvertBitrate: null,
            AutoTagProfileId: "profile"));
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedEditionAsync(
        string title, int trackCount, bool stereoTracks, bool atmosTracks, FolderDto? folder = null)
    {
        folder ??= _folder;
        var directory = Path.Join(folder.RootPath, "Artist", title);
        Directory.CreateDirectory(directory);
        var tracks = new List<LocalTrackScanDto>();
        for (var index = 1; index <= trackCount; index++)
        {
            if (!stereoTracks)
            {
                break;
            }

            var name = $"{index:00} - Track {index}";
            var shared = index == 1;
            tracks.Add(CreateTrack(
                title,
                shared ? "Shared Song" : (index == 3 && title == "Album (Deluxe Edition)" ? "Deluxe Only" : name),
                Path.Join(directory, name + ".wav"),
                index,
                isrc: shared ? "ISRC-SHARED" : $"ISRC-Track-{index}",
                atmos: false));
        }

        if (atmosTracks)
        {
            tracks.Add(CreateTrack(
                title,
                "Atmos Track",
                Path.Join(directory, "atmos-01.wav"),
                99,
                isrc: $"ISRC-{title}-atmos",
                atmos: true));
        }

        var folders = await _repository.GetFoldersAsync();
        await _repository.IngestLocalScanAsync(
            folders,
            new[] { new LocalArtistScanDto("Artist", null) },
            new[]
            {
                new LocalAlbumScanDto("Artist", title, null, new[] { folder.DisplayName }, false)
            },
            tracks,
            cancellationToken: CancellationToken.None);
    }

    private static LocalTrackScanDto CreateTrack(
        string albumTitle, string title, string filePath, int trackNo, string isrc, bool atmos)
    {
        WriteMinimalWav(filePath);
        return new LocalTrackScanDto(
            ArtistName: "Artist",
            AlbumTitle: albumTitle,
            Title: title,
            FilePath: filePath,
            TagTitle: title,
            TagArtist: "Artist",
            TagAlbum: albumTitle,
            TagAlbumArtist: "Artist",
            TagVersion: null,
            TagLabel: null,
            TagCatalogNumber: null,
            TagBpm: null,
            TagKey: null,
            TagTrackTotal: null,
            TagDurationMs: null,
            TagYear: null,
            TagTrackNo: trackNo,
            TagDisc: 1,
            TagGenre: null,
            TagIsrc: isrc,
            TagReleaseDate: null,
            TagPublishDate: null,
            TagUrl: null,
            TagReleaseId: null,
            TagTrackId: null,
            TagMetaTaggedDate: null,
            LyricsUnsynced: null,
            LyricsSynced: null,
            TagGenres: Array.Empty<string>(),
            TagStyles: Array.Empty<string>(),
            TagMoods: Array.Empty<string>(),
            TagRemixers: Array.Empty<string>(),
            TagOtherTags: Array.Empty<LocalTrackOtherTag>(),
            TrackNo: trackNo,
            Disc: 1,
            DurationMs: 100,
            LyricsStatus: null,
            LyricsType: null,
            Codec: atmos ? "ec-3" : "pcm",
            BitrateKbps: atmos ? 768 : 1411,
            SampleRateHz: 48000,
            BitsPerSample: 16,
            Channels: atmos ? 6 : 2,
            QualityRank: atmos ? 4 : 3,
            AudioVariant: atmos ? "atmos" : "stereo",
            DeezerTrackId: null,
            Isrc: isrc,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: null,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: null,
            AppleAlbumId: null,
            AppleArtistId: null,
            Source: "local",
            SourceId: isrc);
    }

    private async Task<(long WinnerId, long SourceId)> EditionIdsAsync()
    {
        var albums = await _repository.GetArtistAlbumsAsync(_artistId);
        var winnerId = albums.Single(album => album.Title == "Album").Id;
        var sourceId = albums.Single(album => album.Title == "Album (Deluxe Edition)").Id;
        return (winnerId, sourceId);
    }

    private static void WriteMinimalWav(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int sampleRate = 8000;
        const int samples = 800;
        var dataLength = samples * 2;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
    }
}
