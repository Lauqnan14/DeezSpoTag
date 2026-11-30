using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.ArtistLocation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class LibraryArtistsApiControllerTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _dbPath = string.Empty;
    private LibraryRepository _repository = default!;
    private LibraryConfigStore _configStore = default!;
    private IWebHostEnvironment _environment = default!;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-library-artists-api-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);

        _dbPath = Path.Join(_tempRoot, "library.db");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={_dbPath}"
            })
            .Build();

        var dbService = new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        _repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        _environment = new StubWebHostEnvironment(_tempRoot);
        _configStore = new LibraryConfigStore(
            _repository,
            NullLogger<LibraryConfigStore>.Instance,
            new StubHostEnvironment(_tempRoot));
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
            // Best-effort cleanup.
        }

        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("de02d778-2f56-4702-bb80-a93563a375f0")]
    [InlineData("https://musicbrainz.org/artist/de02d778-2f56-4702-bb80-a93563a375f0")]
    public async Task UpdateMusicBrainzId_PersistsNormalizedArtistIdentity(string input)
    {
        var artistId = await SeedLocalArtistAsync("Same Artist");
        var controller = CreateSourceMetadataController();
        var result = await controller.UpdateMusicBrainzId(artistId,
            new LibraryArtistSourceMetadataApiController.MusicBrainzIdUpdateRequest(input), CancellationToken.None);
        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("de02d778-2f56-4702-bb80-a93563a375f0", await _repository.GetArtistSourceIdAsync(artistId, "musicbrainz", CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.GetMusicBrainzId(artistId, CancellationToken.None));
    }

    [Theory]
    [InlineData("not-an-id")]
    [InlineData("https://example.com/artist/de02d778-2f56-4702-bb80-a93563a375f0")]
    [InlineData("https://musicbrainz.org/release/de02d778-2f56-4702-bb80-a93563a375f0")]
    public async Task UpdateMusicBrainzId_RejectsInvalidOrWrongEntityUrls(string input)
    {
        var artistId = await SeedLocalArtistAsync("Same Artist");
        var result = await CreateSourceMetadataController().UpdateMusicBrainzId(artistId,
            new LibraryArtistSourceMetadataApiController.MusicBrainzIdUpdateRequest(input), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _repository.GetArtistSourceIdAsync(artistId, "musicbrainz", CancellationToken.None));
    }

    [Fact]
    public async Task UpdateMusicBrainzId_ReturnsNotFoundForMissingArtist()
    {
        var result = await CreateSourceMetadataController().UpdateMusicBrainzId(999999,
            new LibraryArtistSourceMetadataApiController.MusicBrainzIdUpdateRequest(Guid.NewGuid().ToString()), CancellationToken.None);
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task UpdateSpotifyId_ReturnsNotFound_WhenArtistDoesNotExist()
    {
        var controller = CreateSourceMetadataController();

        var result = await controller.UpdateSpotifyId(
            id: 999_999,
            new LibraryArtistSourceMetadataApiController.SpotifyIdUpdateRequest("0du5cEVh5yTK9QJze8zA0C"),
            CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task UpdateSpotifyId_ReturnsBadRequest_WhenSpotifyIdIsInvalid()
    {
        var artistId = await SeedLocalArtistAsync("Jayz");
        var controller = CreateSourceMetadataController();

        var result = await controller.UpdateSpotifyId(
            artistId,
            new LibraryArtistSourceMetadataApiController.SpotifyIdUpdateRequest("not-a-valid-spotify-id"),
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Spotify ID should be a 22-character alphanumeric value.", badRequest.Value);
    }

    [Fact]
    public async Task UpdateSpotifyId_PersistsSpotifyId_WhenRequestIsValid()
    {
        var artistId = await SeedLocalArtistAsync("2 Pac");
        var controller = CreateSourceMetadataController();
        const string spotifyId = "1ZwdS5xdxEREPySFridCfh";

        var result = await controller.UpdateSpotifyId(
            artistId,
            new LibraryArtistSourceMetadataApiController.SpotifyIdUpdateRequest(spotifyId),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Contains(spotifyId, ok.Value?.ToString(), StringComparison.Ordinal);

        var persisted = await _repository.GetArtistSourceIdAsync(artistId, "spotify", CancellationToken.None);
        Assert.Equal(spotifyId, persisted);
        var profiles = await _repository.GetArtistSourceIdentitiesAsync(artistId, "spotify");
        Assert.Equal("user_confirmed", Assert.Single(profiles).VerificationState);
    }

    [Fact]
    public async Task UpdateSpotifyId_RejectsProfileOwnedByAnotherArtist()
    {
        var first = await SeedLocalArtistAsync("First artist");
        var second = await SeedLocalArtistAsync("Second artist");
        const string profile = "31u4mA182lnRN4ZMqE0yp3";
        await _repository.UpsertArtistSourceIdAsync(first, "spotify", profile);
        var result = await CreateSourceMetadataController().UpdateSpotifyId(second,
            new LibraryArtistSourceMetadataApiController.SpotifyIdUpdateRequest(profile), CancellationToken.None);
        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(profile, await _repository.GetArtistSourceIdAsync(first, "spotify"));
        Assert.Empty(await _repository.GetArtistSourceIdsAsync(second, "spotify"));
    }

    [Fact]
    public async Task ArtistDetail_ReturnsSavedAliasesWithoutProviderRequests()
    {
        var artistId = await SeedLocalArtistAsync("Abbas Kubaff");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { ["ConnectionStrings:Library"] = $"Data Source={_dbPath}" }).Build();
        var aliases = new ArtistAliasService(config, NullLogger<ArtistAliasService>.Instance);
        await aliases.SaveGroupAsync("Abbas Kubaff", new[] { "Abbas Doobeez" });
        var controller = new LibraryArtistsApiController(_repository, aliases);
        var result = Assert.IsType<OkObjectResult>(await controller.GetArtist(artistId,CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result.Value,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.True(json.TryGetProperty("aliases", out var names));
        Assert.Equal("Abbas Doobeez", Assert.Single(names.EnumerateArray()).GetString());
        Assert.Equal("Abbas Kubaff",json.GetProperty("name").GetString());
    }

    [Fact]
    public async Task BiographyApi_RetainsBothProfilesAndSelectsOnlyAnOwnedExactIdentity()
    {
        var artistId = await SeedLocalArtistAsync("Abbas Kubaff");
        await _repository.UpsertArtistBiographyCacheAsync(artistId, "spotify", "kubaff", "First biography", false, "Abbas Kubaff", null);
        await _repository.UpsertArtistBiographyCacheAsync(artistId, "spotify", "doobeez", "Second biography", false, "Abbas Doobeez", null);
        var controller = CreateSourceMetadataController();
        Assert.IsType<OkObjectResult>(await controller.SelectBiographySource(artistId,
            new("spotify", "doobeez"), CancellationToken.None));
        var result = Assert.IsType<OkObjectResult>(await controller.GetBiographies(artistId, CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(2, json.GetProperty("sources").GetArrayLength());
        Assert.Equal("doobeez", json.GetProperty("selectedSourceId").GetString());
        Assert.IsType<BadRequestObjectResult>(await controller.SelectBiographySource(artistId,
            new("spotify", "unowned-profile"), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.SelectBiographySource(artistId,
            new("spotify"), CancellationToken.None));
        var rows = await _repository.GetArtistBiographyRowsAsync(artistId);
        Assert.Equal("doobeez", Assert.Single(System.Linq.Enumerable.Where(rows, row => row.Selected)).SourceId);
    }

    [Fact]
    public async Task ArtistDetail_EmptyAliasesAndMissingArtistRemainLocal()
    {
        var artistId = await SeedLocalArtistAsync("Normal Artist");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { ["ConnectionStrings:Library"] = $"Data Source={_dbPath}" }).Build();
        var controller = new LibraryArtistsApiController(_repository,
            new ArtistAliasService(config, NullLogger<ArtistAliasService>.Instance));
        var result = Assert.IsType<OkObjectResult>(await controller.GetArtist(artistId, CancellationToken.None));
        var artist = Assert.IsType<ArtistDetailDto>(result.Value);
        Assert.Empty(artist.Aliases!);
        Assert.Equal("Normal Artist", artist.Name);
        Assert.IsType<NotFoundResult>(await controller.GetArtist(long.MaxValue, CancellationToken.None));
    }

    private LibraryArtistSourceMetadataApiController CreateSourceMetadataController()
    {
        var metadataServices = new LibraryArtistMetadataServices(
            spotifyArtistService: null!,
            artistPageCache: null!,
            spotifyMetadataCache: null!,
            lastFmArtistImageService: null!,
            artistVisualSelectionService: null!,
            environment: _environment,
            audiomackArtistLocation: null!,
            locationOverrides: null!,
            // No provider and no override store, so location resolution yields
            // null. These tests are about Spotify identity, not location.
            locationResolver: new ArtistLocationResolver(
                NullLogger<ArtistLocationResolver>.Instance));

        return new LibraryArtistSourceMetadataApiController(
            _repository,
            _configStore,
            metadataServices,
            logger: NullLogger<LibraryArtistSourceMetadataApiController>.Instance);
    }

    [Theory]
    [InlineData(true, "verified", true)]
    [InlineData(true, "user_confirmed", true)]
    [InlineData(true, "rejected", true)]
    [InlineData(true, "verified", false)]
    [InlineData(false, "verified", false)]
    public async Task SimilarSpotifyArtist_UsesSavedIdentityForLocalRouting(
        bool hasIdentity, string verificationState, bool hasLocalAudio)
    {
        const string spotifyId = "similarSpotifyIdentity";
        long? localId = null;
        if (hasIdentity)
        {
            localId = await SeedLocalArtistAsync("Personal artist spelling");
            await _repository.UpsertArtistSourceIdAsync(localId.Value, "spotify", spotifyId, CancellationToken.None);
            await using var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE artist_source SET verification_state = $state WHERE source_id = $id;";
            command.Parameters.AddWithValue("$state", verificationState);
            command.Parameters.AddWithValue("$id", spotifyId);
            await command.ExecuteNonQueryAsync();
            if (!hasLocalAudio)
            {
                command.CommandText = "DELETE FROM track_local;";
                await command.ExecuteNonQueryAsync();
            }
        }
        var controller = new DeezSpoTag.Web.Controllers.ArtistController(
            NullLogger<DeezSpoTag.Web.Controllers.ArtistController>.Instance, null!, null!, _repository);
        var result = await controller.Index(spotifyId, "spotify", CancellationToken.None);
        if (hasIdentity && hasLocalAudio && verificationState != "rejected")
        {
            var redirect = Assert.IsType<RedirectResult>(result);
            Assert.Equal($"/Library/Artist/{localId}", redirect.Url);
        }
        else
        {
            Assert.IsType<ViewResult>(result);
            Assert.Equal(spotifyId, controller.ViewData["ArtistId"]);
            Assert.Equal("spotify", controller.ViewData["Source"]);
        }
    }

    private async Task<long> SeedLocalArtistAsync(string artistName)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        var artistId = await InsertAndReturnIdAsync(
            connection,
            transaction,
            "INSERT INTO artist (name) VALUES (@name) RETURNING id;",
            new Dictionary<string, object?> { ["@name"] = artistName });

        var albumId = await InsertAndReturnIdAsync(
            connection,
            transaction,
            "INSERT INTO album (artist_id, title) VALUES (@artistId, @title) RETURNING id;",
            new Dictionary<string, object?>
            {
                ["@artistId"] = artistId,
                ["@title"] = $"{artistName} Album"
            });

        var trackId = await InsertAndReturnIdAsync(
            connection,
            transaction,
            "INSERT INTO track (album_id, title) VALUES (@albumId, @title) RETURNING id;",
            new Dictionary<string, object?>
            {
                ["@albumId"] = albumId,
                ["@title"] = "Track 01"
            });

        var libraryId = await InsertAndReturnIdAsync(
            connection,
            transaction,
            "INSERT INTO library (name) VALUES (@name) RETURNING id;",
            new Dictionary<string, object?> { ["@name"] = $"Library-{Guid.NewGuid():N}" });

        var folderId = await InsertAndReturnIdAsync(
            connection,
            transaction,
            "INSERT INTO folder (root_path, display_name, library_id, enabled) VALUES (@rootPath, @displayName, @libraryId, 1) RETURNING id;",
            new Dictionary<string, object?>
            {
                ["@rootPath"] = Path.Join(_tempRoot, $"music-{Guid.NewGuid():N}"),
                ["@displayName"] = "Music",
                ["@libraryId"] = libraryId
            });

        var audioFileId = await InsertAndReturnIdAsync(
            connection,
            transaction,
            "INSERT INTO audio_file (path, folder_id) VALUES (@path, @folderId) RETURNING id;",
            new Dictionary<string, object?>
            {
                ["@path"] = Path.Join(_tempRoot, $"track-{Guid.NewGuid():N}.flac"),
                ["@folderId"] = folderId
            });

        await ExecuteNonQueryAsync(
            connection,
            transaction,
            "INSERT INTO track_local (track_id, audio_file_id) VALUES (@trackId, @audioFileId);",
            new Dictionary<string, object?>
            {
                ["@trackId"] = trackId,
                ["@audioFileId"] = audioFileId
            });

        await transaction.CommitAsync();
        return artistId;
    }

    private static async Task<long> InsertAndReturnIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        IReadOnlyDictionary<string, object?> parameters)
    {
        await using var command = new SqliteCommand(sql, connection, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
        }

        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        IReadOnlyDictionary<string, object?> parameters)
    {
        await using var command = new SqliteCommand(sql, connection, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public StubHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
            WebRootPath = rootPath;
            WebRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
    }
}
