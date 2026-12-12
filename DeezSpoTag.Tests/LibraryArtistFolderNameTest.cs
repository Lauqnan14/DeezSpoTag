using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class LibraryArtistFolderNameTest
{
    [Fact]
    public async Task TruncatedFolderWithConsistentAlbumArtistIndexesFullNameInBothScanModes()
    {
        var root = Path.Join(Path.GetTempPath(), "artist-folder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var music = Path.Join(root, "music");
            var album = Path.Join(music, ".O", "Boys Need Love");
            Directory.CreateDirectory(album);
            var path = Path.Join(album, ".O - Boys Need Love.flac");
            using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(".flac");
            Assert.True(fixture.Available, "Encoded FLAC fixture required");
            File.Copy(fixture.Path, path);
            using (var audio = TagLib.File.Create(path))
            {
                audio.Tag.AlbumArtists = ["X.O"];
                audio.Tag.Performers = ["X.O", "Venna"];
                audio.Tag.Title = "Boys Need Love";
                audio.Tag.Album = "Boys Need Love";
                audio.Save();
            }
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Library"] = $"Data Source={Path.Join(root, "library.db")}" }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            var scanner = new LocalLibraryScanner(
                new LibraryConfigStore(repository, NullLogger<LibraryConfigStore>.Instance, new Environment(root)),
                new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance),
                new AudioQualitySignalAnalyzer(NullLogger<AudioQualitySignalAnalyzer>.Instance),
                NullLogger<LocalLibraryScanner>.Instance);
            var folder = await repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
                RootPath: music, DisplayName: "Music", Enabled: true, LibraryName: "Music",
                DesiredQuality: "flac", ConvertEnabled: false, ConvertFormat: null,
                ConvertBitrate: null, AutoTagProfileId: "test-profile"));
            foreach (var snapshot in new[]
            {
                scanner.Scan([folder]),
                scanner.ScanFiles(folder, [path], null, CancellationToken.None)
            })
            {
                Assert.Equal("X.O", Assert.Single(snapshot.Artists).Name);
                Assert.Equal("X.O", Assert.Single(LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot).Tracks).ArtistName);
            }
            var indexed = LocalLibrarySnapshotMapper.BuildIngestPayload(scanner.Scan([folder]));
            await repository.IngestLocalScanAsync([folder], indexed.Artists, indexed.Albums, indexed.Tracks,
                pruneMissingArtists: true, CancellationToken.None);
            Assert.Equal("X.O", Assert.Single(await repository.GetArtistsAsync("all")).Name);

            var conflicting = Path.Join(album, "Other.flac");
            File.Copy(fixture.Path, conflicting);
            using (var audio = TagLib.File.Create(conflicting))
            {
                audio.Tag.AlbumArtists = ["Y.O"];
                audio.Save();
            }
            foreach (var snapshot in new[]
            {
                scanner.Scan([folder]),
                scanner.ScanFiles(folder, [path, conflicting], null, CancellationToken.None)
            })
            {
                Assert.Equal(".O", Assert.Single(snapshot.Artists).Name);
                Assert.All(LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot).Tracks,
                    track => Assert.Equal(".O", track.ArtistName));
            }
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    private sealed class Environment(string root) : Microsoft.AspNetCore.Hosting.IWebHostEnvironment, IAppDataRootOverride
    {
        public string? AppDataRoot => root;
        public string ApplicationName { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
