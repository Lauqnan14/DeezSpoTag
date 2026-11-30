using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[CollectionDefinition("AutoTag date writer index", DisableParallelization = true)]
public sealed class AutoTagDateWriterIndexCollection;

[Collection("AutoTag date writer index")]
public sealed class AutoTagDateWriterIndexIntegrationTest
{
    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public async Task ProviderDatesFlowThroughWriterScannerAndSqliteReopen(string extension)
    {
        var root = Directory.CreateTempSubdirectory("autotag-date-index-").FullName;
        using var environment = new TempDataScope(root);
        SqliteConnection.ClearAllPools();
        try
        {
            var albumRoot = Path.Combine(root, "Test Artist", "Test Album");
            Directory.CreateDirectory(albumRoot);
            var path = Path.Combine(albumRoot, "track." + extension);
            CreateAudio(path);

            var settings = new DeezSpoTagSettings
            {
                GenreNormalization = GenreNormalizationOptions.Default
            };
            var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
                Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
            collaborators.GetType().GetProperty(nameof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators.Logger))!
                .SetValue(collaborators, NullLogger<LocalAutoTagRunner>.Instance);
            var runner = new LocalAutoTagRunner(collaborators);

            var source = new AutoTagTrack
            {
                Title = "Date proof",
                Artists = ["Test Artist"],
                Album = "Test Album",
                ReleaseDate = new DateTime(2020, 2, 3),
                PublishDate = new DateTime(1999, 12, 31)
            };
            var config = new LocalAutoTagRunner.AutoTagRunnerConfig
            {
                Tags = ["releaseDate", "publishDate"],
                Overwrite = true
            };
            await runner.WriteTagsOnetaggerStyleAsync(
                new LocalAutoTagRunner.TagWriteRequest
                {
                    FilePath = path,
                    SourceTrack = source,
                    CoreTrack = LocalAutoTagRunner.BuildCoreTrack(source, ",", false, settings),
                    EffectiveTagSettings = new TagSettings
                    {
                        ReleaseDate = true,
                        PublishDate = true,
                        SaveID3v1 = false
                    },
                    Config = config,
                    Settings = settings,
                    PlatformId = "test",
                    Separator = ","
                },
                CancellationToken.None);

            var dbPath = Path.Combine(root, "library.db");
            var configuration = BuildConfiguration(dbPath);
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            await ExecuteSqlAsync(configuration, "INSERT INTO library(id,name) VALUES(1,'Test library');");
            await using (var connection = new SqliteConnection(configuration.GetConnectionString("Library")))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO folder(id,root_path,display_name,enabled,library_id) VALUES(1,@root,'Test folder',1,1);";
                command.Parameters.AddWithValue("root", root);
                await command.ExecuteNonQueryAsync();
            }

            using var services = BuildServices(configuration);
            var repository = services.GetRequiredService<LibraryRepository>();
            var scanner = services.GetRequiredService<LocalLibraryScanner>();
            var folder = Assert.Single((await repository.GetFoldersAsync(CancellationToken.None)).Where(item => item.Id == 1));
            var existing = await repository.GetLocalScanFileStatesAsync(folder.Id, CancellationToken.None);
            var snapshot = scanner.ScanFiles(folder, [path], null, CancellationToken.None, existing);
            var payload = LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot);
            var track = Assert.Single(payload.Tracks);
            Assert.Equal("2020-02-03", track.TagReleaseDate);
            Assert.Equal("1999-12-31", track.TagPublishDate);

            await repository.IngestLocalScanAsync(
                [folder], payload.Artists, payload.Albums, payload.Tracks,
                pruneMissingArtists: false, CancellationToken.None);

            var reopened = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            var ids = await reopened.GetTrackIdsByFilePathsAsync([path], CancellationToken.None);
            var id = Assert.Single(ids.Values);
            await using var verifyConnection = new SqliteConnection(configuration.GetConnectionString("Library"));
            await verifyConnection.OpenAsync();
            await using var verifyCommand = verifyConnection.CreateCommand();
            verifyCommand.CommandText = "SELECT tag_release_date, tag_publish_date FROM track WHERE id=@id;";
            verifyCommand.Parameters.AddWithValue("id", id);
            await using var reader = await verifyCommand.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("2020-02-03", reader.GetString(0));
            Assert.Equal("1999-12-31", reader.GetString(1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static IConfiguration BuildConfiguration(string dbPath)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={dbPath};Pooling=False"
            })
            .Build();

    private static async Task ExecuteSqlAsync(IConfiguration configuration, string sql)
    {
        await using var connection = new SqliteConnection(configuration.GetConnectionString("Library"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static ServiceProvider BuildServices(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton<LibraryRepository>();
        services.AddSingleton<GenreNormalizationProvider>();
        services.AddSingleton<PersonalGenreStore>();
        services.AddSingleton<DeezSpoTagSettingsService>();
        services.AddSingleton<AudioQualitySignalAnalyzer>();
        services.AddSingleton<LibraryConfigStore>();
        services.AddSingleton<LocalLibraryScanner>();
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment
        {
            ContentRootPath = Path.GetDirectoryName(configuration.GetConnectionString("Library"))!
        });
        return services.BuildServiceProvider();
    }

    private static void CreateAudio(string path)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TempDataScope : IDisposable
    {
        private readonly string? _data;
        private readonly string? _config;

        public TempDataScope(string root)
        {
            _data = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
            _config = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", root);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", root);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _data);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _config);
        }
    }
}
