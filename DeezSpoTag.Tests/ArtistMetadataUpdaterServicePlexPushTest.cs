using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("DataRoot Environment")]
public sealed class ArtistMetadataUpdaterServicePlexPushTest : IDisposable
{
    private static readonly SemaphoreSlim DataRootEnvironmentGate = new(1, 1);
    private readonly List<string> _tempPaths = new();

    [Fact]
    public async Task CompletingOlderRunPreservesNewerManualRegistrationsAndPreferences()
    {
        var path = Path.Join(CreateTempDirectory(), "metadata-updater-state.json");
        var service = CreateServiceForManualRegistration(path);
        var older = new MetadataUpdaterState { Artists = new() {
            new MetadataUpdaterTrackedArtist { ArtistId = 1, ArtistName = "Old", IncludeBio = false, UpdatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1) } } };
        await service.RegisterFromManualPushAsync(new ManualPushRegistrationRequest { ArtistId = 1, ArtistName = "New", IncludeBio = true }, CancellationToken.None);
        await service.RegisterFromManualPushAsync(new ManualPushRegistrationRequest { ArtistId = 2, ArtistName = "Added during run" }, CancellationToken.None);
        await (Task)typeof(ArtistMetadataUpdaterService).GetMethod("SaveStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, new object[] { older, CancellationToken.None })!;
        var saved = JsonSerializer.Deserialize<MetadataUpdaterState>(await File.ReadAllTextAsync(path))!;
        Assert.Equal(2, saved.Artists.Count);
        Assert.True(saved.Artists.Single(artist => artist.ArtistId == 1).IncludeBio);
        Assert.Equal("New", saved.Artists.Single(artist => artist.ArtistId == 1).ArtistName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticPushFinishingAfterManualEditPreservesPreferencesAndPushProgress(bool legacy)
    {
        var path = Path.Join(CreateTempDirectory(), "metadata-updater-state.json");
        var service = CreateServiceForManualRegistration(path);
        if (legacy)
            await File.WriteAllTextAsync(path, "{\"Artists\":[{\"ArtistId\":7,\"ArtistName\":\"Before\",\"IncludeBio\":false,\"UpdatedAtUtc\":\"2026-10-01T00:00:00Z\"}]}");
        else
            await service.RegisterFromManualPushAsync(new ManualPushRegistrationRequest
                { ArtistId = 7, ArtistName = "Before", IncludeBio = false, Target = "plex" }, CancellationToken.None);
        var active = await (Task<MetadataUpdaterState>)typeof(ArtistMetadataUpdaterService)
            .GetMethod("LoadStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, new object[] { CancellationToken.None })!;
        await service.RegisterFromManualPushAsync(new ManualPushRegistrationRequest
            { ArtistId = 7, ArtistName = "Manual", IncludeBio = true, Target = "jellyfin", IntervalDays = 17 }, CancellationToken.None);
        var artist = Assert.Single(active.Artists);
        artist.LastPushedAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
        artist.UpdatedAtUtc = artist.LastPushedAtUtc.Value;
        artist.AvatarRotationIndex = 3;
        await (Task)typeof(ArtistMetadataUpdaterService).GetMethod("SaveStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, new object[] { active, CancellationToken.None })!;
        var saved = Assert.Single(JsonSerializer.Deserialize<MetadataUpdaterState>(await File.ReadAllTextAsync(path))!.Artists);
        Assert.True(saved.IncludeBio);
        Assert.Equal("Manual", saved.ArtistName);
        Assert.Equal("jellyfin", saved.Target);
        Assert.Equal(17, saved.IntervalDays);
        Assert.Equal(artist.LastPushedAtUtc, saved.LastPushedAtUtc);
        Assert.Equal(3, saved.AvatarRotationIndex);
        var journalState = new MetadataUpdaterState { Artists = new() { saved } };
        ArtistMetadataUpdaterService.RestoreTrackingSnapshots(journalState,
            new[] { new ArtistRunOutcomeRecord(7, ArtistRunOutcomes.Succeeded, TrackingState: artist) });
        Assert.True(Assert.Single(journalState.Artists).IncludeBio);
    }

    [Fact]
    public async Task ConcurrentManualRegistrationsPreserveEveryArtist()
    {
        var path = Path.Join(CreateTempDirectory(), "metadata-updater-state.json");
        var service = CreateServiceForManualRegistration(path);
        await Task.WhenAll(System.Linq.Enumerable.Range(1, 30).Select(id => service.RegisterFromManualPushAsync(
            new ManualPushRegistrationRequest { ArtistId = id, ArtistName = "Artist " + id, Target = "plex" }, CancellationToken.None)));
        var state = JsonSerializer.Deserialize<MetadataUpdaterState>(await File.ReadAllTextAsync(path));
        Assert.Equal(30, state!.Artists.Count);
    }

    [Fact]
    public async Task PushToPlexAsync_ReportsNotConfigured_SoASelectedTargetIsNeverSilentlyIgnored()
    {
        var service = CreateService(CreatePlexClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var request = CreateRequest(
            localArtistId: 0,
            auth: new PlatformAuthState { Plex = null },
            avatarPath: null,
            backgroundPath: null,
            biography: null);

        var result = await InvokePushToPlexAsync(service, request);

        Assert.Equal("plex", result.Target);
        Assert.Equal(ArtistTargetOutcome.NotConfigured, result.Outcome);
        Assert.Contains("Plex is not configured.", result.LimitationList);
        Assert.Empty(result.UpdatedFieldList);
    }

    [Fact]
    public async Task PushToPlexAsync_ReportsNotFound_WhenArtistCannotBeResolved()
    {
        var service = CreateService(CreatePlexClient(BuildArtistNotFoundResponder()));
        var request = CreateRequest(
            localArtistId: 0,
            auth: CreatePlexAuth(),
            avatarPath: null,
            backgroundPath: null,
            biography: null);

        var result = await InvokePushToPlexAsync(service, request);

        Assert.Equal(ArtistTargetOutcome.NotFound, result.Outcome);
        Assert.Empty(result.UpdatedFieldList);
    }

    [Fact]
    public async Task PushToPlexAsync_ReportsUpdatedFields_AndFails_WhenArtworkLockFails()
    {
        var service = CreateService(CreatePlexClient(BuildHappyPathWithLockFailureResponder()));
        var avatarPath = CreateTempFile(".jpg");
        var backgroundPath = CreateTempFile(".png");
        var request = CreateRequest(
            localArtistId: 0,
            auth: CreatePlexAuth(),
            avatarPath: avatarPath,
            backgroundPath: backgroundPath,
            biography: "Biography text");

        var result = await InvokePushToPlexAsync(service, request);

        Assert.Contains(ArtistTargetFields.Avatar, result.UpdatedFieldList);
        Assert.Contains(ArtistTargetFields.Background, result.UpdatedFieldList);
        Assert.Contains(ArtistTargetFields.Biography, result.UpdatedFieldList);

        // A failed artwork lock is a real, actionable failure and is attributed to Plex, rather than
        // being an anonymous entry in a shared warning list.
        Assert.Equal(ArtistTargetOutcome.Failed, result.Outcome);
        Assert.Contains("Plex artwork lock failed; Plex may revert avatar/background on refresh.", result.Error);
    }

    [Fact]
    public async Task PushToPlexAsync_SkipsArtworkLockAndBiographyUpdate_WhenNoArtworkOrBioProvided()
    {
        var seenRequests = new List<string>();
        var service = CreateService(CreatePlexClient(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;
            seenRequests.Add($"{request.Method.Method} {path}{query}");

            if (path.EndsWith("/library/sections", StringComparison.Ordinal))
            {
                return Xml("<MediaContainer><Directory type=\"artist\" key=\"1\" /></MediaContainer>");
            }

            if (request.Method == HttpMethod.Get &&
                (path.Contains("/search", StringComparison.Ordinal) || path.Contains("/library/sections/1/all", StringComparison.Ordinal)))
            {
                return Xml("<MediaContainer><Directory type=\"artist\" ratingKey=\"rk1\" title=\"Artist\" librarySectionID=\"1\" /></MediaContainer>");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        var request = CreateRequest(
            localArtistId: 0,
            auth: CreatePlexAuth(),
            avatarPath: null,
            backgroundPath: null,
            biography: "   ");

        var result = await InvokePushToPlexAsync(service, request);

        Assert.Null(result.Error);
        Assert.Empty(result.UpdatedFieldList);
        Assert.Equal(ArtistTargetOutcome.Unchanged, result.Outcome);
        Assert.DoesNotContain(seenRequests, entry => entry.Contains("/posters", StringComparison.Ordinal));
        Assert.DoesNotContain(seenRequests, entry => entry.Contains("/arts", StringComparison.Ordinal));
        Assert.DoesNotContain(seenRequests, entry => entry.Contains("thumb.locked=1", StringComparison.Ordinal));
        Assert.DoesNotContain(seenRequests, entry => entry.Contains("summary.value=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PushToPlexAsync_ReportsFailedOutcome_WhenPlexClientThrows()
    {
        var service = CreateService(CreatePlexClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not xml")
        }));
        var request = CreateRequest(
            localArtistId: 0,
            auth: CreatePlexAuth(),
            avatarPath: null,
            backgroundPath: null,
            biography: null);

        var result = await InvokePushToPlexAsync(service, request);

        Assert.Equal(ArtistTargetOutcome.Failed, result.Outcome);
        Assert.Contains("Plex update failed.", result.Error);
        Assert.Empty(result.UpdatedFieldList);
    }

    [Fact]
    public async Task PrepareVisualsAsync_DoesNotUseBackgroundSlotAsAvatarOrAvatarSlotAsBackground()
    {
        await DataRootEnvironmentGate.WaitAsync();
        var tempRoot = CreateTempDirectory();
        var service = CreateServiceForVisualPreparation(tempRoot);
        var previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(tempRoot, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(tempRoot, "Data"));
        try
        {
            var managedRoot = Path.Join(tempRoot, "Data", "library-artist-images", "spotify", "artists", "42");
            Directory.CreateDirectory(managedRoot);

            var avatarPath = Path.Join(managedRoot, "avatar.png");
            var backgroundPath = Path.Join(managedRoot, "background.png");
            WriteSolidPng(avatarPath, new Rgba32(220, 20, 60));
            WriteSolidPng(backgroundPath, new Rgba32(25, 80, 210));
            var expectedAvatar = await File.ReadAllBytesAsync(avatarPath);
            var expectedBackground = await File.ReadAllBytesAsync(backgroundPath);

            var tracked = new MetadataUpdaterTrackedArtist
            {
                ArtistId = 42,
                ArtistName = "Artist",
                IncludeAvatar = true,
                IncludeBackground = true
            };

            var prepared = await InvokePrepareVisualsAsync(service, tracked);

            Assert.Equal(Path.GetFullPath(avatarPath), Path.GetFullPath(GetPreparedPath(prepared, "AvatarPath")!));
            Assert.Equal(Path.GetFullPath(backgroundPath), Path.GetFullPath(GetPreparedPath(prepared, "BackgroundPath")!));
            Assert.Equal(expectedAvatar, await File.ReadAllBytesAsync(avatarPath));
            Assert.Equal(expectedBackground, await File.ReadAllBytesAsync(backgroundPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousDataRoot);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir);
            DataRootEnvironmentGate.Release();
        }
    }

    [Fact]
    public async Task PrepareVisualsAsync_DoesNotReuseSameImageBytesForBackgroundWhenAnotherImageExists()
    {
        await DataRootEnvironmentGate.WaitAsync();
        var tempRoot = CreateTempDirectory();
        var service = CreateServiceForVisualPreparation(tempRoot);
        var previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(tempRoot, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(tempRoot, "Data"));
        try
        {
            var managedRoot = Path.Join(tempRoot, "Data", "library-artist-images", "spotify", "artists", "42");
            Directory.CreateDirectory(managedRoot);
            var duplicateA = Path.Join(managedRoot, "dup-a.png");
            var duplicateB = Path.Join(managedRoot, "dup-b.png");
            var distinct = Path.Join(managedRoot, "other.png");
            WriteSolidPng(duplicateA, new Rgba32(220, 20, 60));
            File.Copy(duplicateA, duplicateB, overwrite: true);
            WriteSolidPng(distinct, new Rgba32(25, 80, 210));

            var tracked = new MetadataUpdaterTrackedArtist
            {
                ArtistId = 42,
                ArtistName = "Artist",
                IncludeAvatar = true,
                IncludeBackground = true
            };

            var prepared = await InvokePrepareVisualsAsync(
                service,
                tracked,
                (duplicateA, "spotify:one", "spotify"),
                (duplicateB, "apple:two", "apple"),
                (distinct, "tidal:three", "tidal"));

            var avatar = GetPreparedPath(prepared, "AvatarPath");
            var background = GetPreparedPath(prepared, "BackgroundPath");
            Assert.False(string.IsNullOrWhiteSpace(avatar));
            Assert.False(string.IsNullOrWhiteSpace(background));
            Assert.NotEqual(
                Convert.ToHexString(await File.ReadAllBytesAsync(avatar!)),
                Convert.ToHexString(await File.ReadAllBytesAsync(background!)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousDataRoot);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir);
            DataRootEnvironmentGate.Release();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TextArtworkLastChoiceSurvivesCacheFlagsButHonoursExplicitUserBlocks(bool userBlocked, bool unreadableAlternative)
    {
        await DataRootEnvironmentGate.WaitAsync();
        var root = CreateTempDirectory();
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(root, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(root, "Data"));
        try
        {
            var db = Path.Join(root, "library.db");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Library"] = $"Data Source={db}" }).Build();
            await new LibraryDbService(config, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var repository = new LibraryRepository(config, NullLogger<LibraryRepository>.Instance);
            await using (var connection = new SqliteConnection($"Data Source={db}"))
            {
                await connection.OpenAsync();
                await using var command = new SqliteCommand("INSERT INTO artist (id,name) VALUES (42,'Artist'); "
                    + "INSERT INTO folder (id,root_path,display_name,enabled) VALUES (42,'/synthetic','Synthetic',1); "
                    + "INSERT INTO album (id,artist_id,title) VALUES (42,42,'Synthetic'); "
                    + "INSERT INTO track (id,album_id,title) VALUES (42,42,'Synthetic'); "
                    + "INSERT INTO audio_file (id,path,folder_id) VALUES (42,'/synthetic/audio.flac',42); "
                    + "INSERT INTO track_local (track_id,audio_file_id) VALUES (42,42);", connection);
                await command.ExecuteNonQueryAsync();
            }
            var titled = Path.Join(root, "titled.png");
            WriteTopTitleTextPng(titled);
            await repository.UpsertArtistArtworkCacheAsync(new ArtistArtworkCacheUpsertInput(
                42, "candidate", "test:title", "spotify", null, titled, ComputeFileHash(titled),
                128, 128, "heuristic", null, true, userBlocked));
            if (unreadableAlternative)
            {
                var unreadable = Path.Join(root, "broken.png");
                await File.WriteAllTextAsync(unreadable, "not an image");
                await repository.UpsertArtistArtworkCacheAsync(new ArtistArtworkCacheUpsertInput(
                    42, "candidate", "test:broken", "spotify", null, unreadable, ComputeFileHash(unreadable),
                    null, null, "not_scanned", null, false, false));
            }
            var catalog = (ArtistArtworkCatalogService)RuntimeHelpers.GetUninitializedObject(typeof(ArtistArtworkCatalogService));
            typeof(ArtistArtworkCatalogService).GetField("_repository", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(catalog, repository);
            typeof(ArtistArtworkCatalogService).GetField("_cacheRoot", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(catalog, Path.Join(root, "providers"));
            var service = CreateServiceForVisualPreparation(root);
            SetPrivateField(service, "_libraryRepository", repository);
            SetPrivateField(service, "_artistArtworkCatalog", catalog);
            var resolve = typeof(ArtistMetadataUpdaterService).GetMethod("ResolveArtistMetadataAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var task = (Task)resolve.Invoke(service, new object[] { 42L, "Artist", "spotify", false, true, CancellationToken.None })!;
            await task;
            var resolved = task.GetType().GetProperty("Result")!.GetValue(task);
            if (userBlocked) { Assert.Null(resolved); return; }
            Assert.NotNull(resolved);
            var candidates = resolved.GetType().GetProperty("Candidates")!.GetValue(resolved);
            var prepare = typeof(ArtistMetadataUpdaterService).GetMethod("PrepareVisualsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var tracked = new MetadataUpdaterTrackedArtist { ArtistId = 42, IncludeAvatar = true,
                IncludeBackground = false, OcrTextArtBlockingEnabled = true };
            var preparation = (Task)prepare.Invoke(service, new object?[] { tracked, candidates, CancellationToken.None, false })!;
            await preparation;
            var prepared = preparation.GetType().GetProperty("Result")!.GetValue(preparation)!;
            Assert.Equal(await File.ReadAllBytesAsync(titled), await File.ReadAllBytesAsync(GetPreparedPath(prepared, "AvatarPath")!));
            Assert.Contains(await repository.GetArtistArtworkCacheAsync(42), item => item.TextArtBlocked);
            await service.ApplyCatalogVisualsToSlotsAsync(42, "Artist", true, CancellationToken.None);
            var artist = await repository.GetArtistAsync(42);
            Assert.NotNull(artist);
            Assert.Equal(await File.ReadAllBytesAsync(titled), await File.ReadAllBytesAsync(artist.PreferredImagePath!));
            Assert.Equal(await File.ReadAllBytesAsync(titled), await File.ReadAllBytesAsync(artist.PreferredBackgroundPath!));
        }
        finally { Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previous); Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir); DataRootEnvironmentGate.Release(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareVisualsAsync_UsesTextArtworkOnlyWhenNoCleanImageExists(bool cleanAvailable)
    {
        await DataRootEnvironmentGate.WaitAsync();
        var root = CreateTempDirectory();
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(root, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(root, "Data"));
        try
        {
            var service = CreateServiceForVisualPreparation(root);
            var titled = Path.Join(root, "titled.png");
            var clean = Path.Join(root, "clean.png");
            WriteTopTitleTextPng(titled);
            WriteSolidPng(clean, new Rgba32(25, 80, 210), 96);
            var tracked = new MetadataUpdaterTrackedArtist { ArtistId = 0, IncludeAvatar = true,
                IncludeBackground = true, OcrTextArtBlockingEnabled = true };
            var candidates = cleanAvailable
                ? new[] { (titled, "test:title", "test"), (clean, "test:clean", "test") }
                : new[] { (titled, "test:title", "test") };
            var result = await InvokePrepareVisualsAsync(service, tracked, false, candidates);
            var expected = await File.ReadAllBytesAsync(cleanAvailable ? clean : titled);
            Assert.Equal(expected, await File.ReadAllBytesAsync(GetPreparedPath(result, "AvatarPath")!));
            Assert.Equal(expected, await File.ReadAllBytesAsync(GetPreparedPath(result, "BackgroundPath")!));
        }
        finally { Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previous); Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir); DataRootEnvironmentGate.Release(); }
    }

    [Fact]
    public async Task PrepareVisualsAsync_PrefersCleanSavedSlotToTextCandidate()
    {
        await DataRootEnvironmentGate.WaitAsync();
        var root = CreateTempDirectory();
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(root, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(root, "Data"));
        try
        {
            var service = CreateServiceForVisualPreparation(root);
            var managed = Path.Join(root, "Data", "library-artist-images", "spotify", "artists", "0");
            Directory.CreateDirectory(managed);
            var avatar = Path.Join(managed, "avatar.png");
            WriteSolidPng(avatar, new Rgba32(25, 80, 210), 96);
            var expected = await File.ReadAllBytesAsync(avatar);
            var titled = Path.Join(root, "titled.png");
            WriteTopTitleTextPng(titled);
            var result = await InvokePrepareVisualsAsync(service,
                new MetadataUpdaterTrackedArtist { ArtistId = 0, IncludeAvatar = true,
                    IncludeBackground = false, OcrTextArtBlockingEnabled = true }, false,
                (titled, "test:title", "test"));
            Assert.Equal(expected, await File.ReadAllBytesAsync(GetPreparedPath(result, "AvatarPath")!));
        }
        finally { Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previous); Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir); DataRootEnvironmentGate.Release(); }
    }

    [Theory]
    [InlineData(256, 128)]
    [InlineData(128, 256)]
    public void TextInspectorDetectsCentralTitlePatternsOutsideSquareCovers(int width, int height)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(12, 12, 12));
        for (var y = height / 2 - 10; y < height / 2 + 10; y++)
            for (var x = 0; x < width; x++)
                image[x, y] = (x / 4) % 2 == 0 ? new Rgba32(250, 220, 40) : new Rgba32(20, 20, 40);
        var inspector = typeof(ArtistMetadataUpdaterService).Assembly.GetType("DeezSpoTag.Web.Services.ArtistArtworkTextInspector")!;
        var method = inspector.GetMethod("LikelyContainsOverlayText", new[] { typeof(Image<Rgba32>) })!;
        Assert.True((bool)method.Invoke(null, new object[] { image })!);
    }

    [Fact]
    public async Task PrepareVisualsAsync_SkipsTopHeavyTitleTextWhenOcrBlockingEnabled()
    {
        await DataRootEnvironmentGate.WaitAsync();
        var tempRoot = CreateTempDirectory();
        var service = CreateServiceForVisualPreparation(tempRoot);
        var previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(tempRoot, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(tempRoot, "Data"));
        try
        {
            var managedRoot = Path.Join(tempRoot, "Data", "library-artist-images", "spotify", "artists", "42");
            Directory.CreateDirectory(managedRoot);
            var titled = Path.Join(managedRoot, "titled.png");
            var clean = Path.Join(managedRoot, "clean.png");
            WriteTopTitleTextPng(titled);
            WriteSolidPng(clean, new Rgba32(25, 80, 210), 96);

            var tracked = new MetadataUpdaterTrackedArtist
            {
                ArtistId = 42,
                ArtistName = "Artist",
                IncludeAvatar = true,
                IncludeBackground = false,
                OcrTextArtBlockingEnabled = true
            };

            var prepared = await InvokePrepareVisualsAsync(
                service,
                tracked,
                (titled, "deezer:cover", "deezer"),
                (clean, "tidal:photo", "tidal"));

            var avatar = GetPreparedPath(prepared, "AvatarPath");
            Assert.False(string.IsNullOrWhiteSpace(avatar));
            Assert.Equal(
                Convert.ToHexString(await File.ReadAllBytesAsync(clean)),
                Convert.ToHexString(await File.ReadAllBytesAsync(avatar!)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousDataRoot);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir);
            DataRootEnvironmentGate.Release();
        }
    }

    [Fact]
    public async Task PrepareVisualsAsync_DoesNotReuseSamePhotoAtDifferentResolutionWhenAnotherImageExists()
    {
        await DataRootEnvironmentGate.WaitAsync();
        var tempRoot = CreateTempDirectory();
        var service = CreateServiceForVisualPreparation(tempRoot);
        var previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(tempRoot, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(tempRoot, "Data"));
        try
        {
            var managedRoot = Path.Join(tempRoot, "Data", "library-artist-images", "spotify", "artists", "42");
            Directory.CreateDirectory(managedRoot);
            var avatarPath = Path.Join(managedRoot, "avatar.png");
            var backgroundPath = Path.Join(managedRoot, "background.png");
            var samePhotoLarge = Path.Join(managedRoot, "same-large.png");
            var distinct = Path.Join(managedRoot, "other.png");
            WriteSolidPng(avatarPath, new Rgba32(220, 20, 60), 16);
            WriteSolidPng(backgroundPath, new Rgba32(220, 20, 60), 64);
            WriteSolidPng(samePhotoLarge, new Rgba32(220, 20, 60), 128);
            WriteSolidPng(distinct, new Rgba32(25, 80, 210), 48);

            var tracked = new MetadataUpdaterTrackedArtist
            {
                ArtistId = 42,
                ArtistName = "Artist",
                IncludeAvatar = true,
                IncludeBackground = true
            };

            var prepared = await InvokePrepareVisualsAsync(
                service,
                tracked,
                (samePhotoLarge, "apple:two", "apple"),
                (distinct, "tidal:three", "tidal"));

            var avatar = GetPreparedPath(prepared, "AvatarPath");
            var background = GetPreparedPath(prepared, "BackgroundPath");
            Assert.False(string.IsNullOrWhiteSpace(avatar));
            Assert.False(string.IsNullOrWhiteSpace(background));
            Assert.Equal(
                Convert.ToHexString(await File.ReadAllBytesAsync(distinct)),
                Convert.ToHexString(await File.ReadAllBytesAsync(background!)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousDataRoot);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir);
            DataRootEnvironmentGate.Release();
        }
    }

    [Fact]
    public async Task PrepareVisualsAsync_SkipsUsedHashesThenWrapsOnCacheRefresh()
    {
        await DataRootEnvironmentGate.WaitAsync();
        var tempRoot = CreateTempDirectory();
        var previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", Path.Join(tempRoot, "Data"));
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", Path.Join(tempRoot, "Data"));
        try
        {
            var dbPath = Path.Join(tempRoot, "library.db");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
                })
                .Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
            {
                await connection.OpenAsync();
                await using var command = new SqliteCommand(
                    "INSERT INTO artist (id, name) VALUES (42, 'Artist');",
                    connection);
                await command.ExecuteNonQueryAsync();
            }

            var service = CreateServiceForVisualPreparation(tempRoot);
            SetPrivateField(service, "_libraryRepository", repository);

            var managedRoot = Path.Join(tempRoot, "Data", "library-artist-images", "spotify", "artists", "42");
            Directory.CreateDirectory(managedRoot);
            var red = Path.Join(managedRoot, "red.png");
            var green = Path.Join(managedRoot, "green.png");
            var blue = Path.Join(managedRoot, "blue.png");
            WriteSolidPng(red, new Rgba32(220, 20, 60), 96);
            WriteSolidPng(green, new Rgba32(20, 180, 60), 96);
            WriteSolidPng(blue, new Rgba32(25, 80, 210), 96);
            var redHash = ComputeFileHash(red);
            var greenHash = ComputeFileHash(green);
            var blueHash = ComputeFileHash(blue);

            var tracked = new MetadataUpdaterTrackedArtist
            {
                ArtistId = 42,
                ArtistName = "Artist",
                IncludeAvatar = true,
                IncludeBackground = false,
                OcrTextArtBlockingEnabled = false
            };
            var candidates = new (string Path, string Identity, string Source)[]
            {
                (red, "spotify:profile:one", "spotify"),
                (green, "apple:two", "apple"),
                (blue, "tidal:three", "tidal")
            };

            var first = await InvokePrepareVisualsAsync(service, tracked, preferExistingSlots: false, candidates);
            Assert.Equal(redHash, ComputeFileHash(GetPreparedPath(first, "AvatarPath")!));

            var second = await InvokePrepareVisualsAsync(service, tracked, preferExistingSlots: false, candidates);
            var secondHash = ComputeFileHash(GetPreparedPath(second, "AvatarPath")!);
            Assert.NotEqual(redHash, secondHash);
            Assert.Contains(secondHash, new[] { greenHash, blueHash });

            var third = await InvokePrepareVisualsAsync(service, tracked, preferExistingSlots: false, candidates);
            var thirdHash = ComputeFileHash(GetPreparedPath(third, "AvatarPath")!);
            Assert.NotEqual(redHash, thirdHash);
            Assert.NotEqual(secondHash, thirdHash);
            Assert.Contains(thirdHash, new[] { greenHash, blueHash });

            var wrapped = await InvokePrepareVisualsAsync(service, tracked, preferExistingSlots: false, candidates);
            Assert.Equal(redHash, ComputeFileHash(GetPreparedPath(wrapped, "AvatarPath")!));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousDataRoot);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previousConfigDir);
            DataRootEnvironmentGate.Release();
        }
    }

    [Fact]
    public async Task RegisterFromManualPushAsync_MarksArtistAsRecentlyPushed()
    {
        var tempRoot = CreateTempDirectory();
        var statePath = Path.Join(tempRoot, "metadata-updater-state.json");
        var service = CreateServiceForManualRegistration(statePath);

        await service.RegisterFromManualPushAsync(
            new ManualPushRegistrationRequest
            {
                ArtistId = 42,
                ArtistName = "Artist",
                Target = "plex",
                IncludeAvatar = true,
                IncludeBackground = true,
                IncludeBio = true,
                IntervalDays = 30
            },
            CancellationToken.None);

        var stateJson = await File.ReadAllTextAsync(statePath);
        var state = JsonSerializer.Deserialize<MetadataUpdaterState>(stateJson);
        var tracked = Assert.Single(state!.Artists);
        Assert.NotNull(tracked.LastPushedAtUtc);
        Assert.Equal(0, tracked.AvatarRotationIndex);
        Assert.Equal(0, tracked.BackgroundRotationIndex);
    }

    [Fact]
    public void ScheduleEligibility_UsesRegistrationTime_WhenArtistHasNotBeenPushedYet()
    {
        var now = DateTimeOffset.UtcNow;
        var tracked = new MetadataUpdaterTrackedArtist
        {
            ArtistId = 42,
            ArtistName = "Artist",
            IntervalDays = 30,
            LastPushedAtUtc = null,
            UpdatedAtUtc = now.AddDays(-1)
        };

        Assert.True(InvokeShouldSkipTrackedArtist(tracked, new MetadataUpdaterRunRequest(), 30, now));
    }

    [Fact]
    public void ScheduleEligibility_TreatsZeroIntervalAsManualForceOnly()
    {
        var now = DateTimeOffset.UtcNow;
        var tracked = new MetadataUpdaterTrackedArtist
        {
            ArtistId = 42,
            ArtistName = "Artist",
            IntervalDays = 0,
            LastPushedAtUtc = now.AddDays(-365),
            UpdatedAtUtc = now.AddDays(-365)
        };

        Assert.True(InvokeShouldSkipTrackedArtist(tracked, new MetadataUpdaterRunRequest(), 0, now));
        Assert.False(InvokeShouldSkipTrackedArtist(tracked, new MetadataUpdaterRunRequest { Force = true }, 0, now));
    }

    [Fact]
    public void ScheduleEligibility_AllowsAutomaticRunOnlyAfterIntervalElapses()
    {
        var now = DateTimeOffset.UtcNow;
        var tracked = new MetadataUpdaterTrackedArtist
        {
            ArtistId = 42,
            ArtistName = "Artist",
            IntervalDays = 30,
            LastPushedAtUtc = now.AddDays(-31),
            UpdatedAtUtc = now.AddDays(-1)
        };

        Assert.False(InvokeShouldSkipTrackedArtist(tracked, new MetadataUpdaterRunRequest(), 30, now));
    }

    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static ArtistMetadataUpdaterService CreateService(PlexApiClient plexClient)
    {
        var instance = (ArtistMetadataUpdaterService)RuntimeHelpers.GetUninitializedObject(typeof(ArtistMetadataUpdaterService));
        SetPrivateField(instance, "_plexClient", plexClient);
        SetPrivateField(instance, "_libraryRepository", RuntimeHelpers.GetUninitializedObject(typeof(LibraryRepository)));
        SetPrivateField(instance, "_logger", NullLogger<ArtistMetadataUpdaterService>.Instance);
        return instance;
    }

    private static ArtistMetadataUpdaterService CreateServiceForVisualPreparation(string contentRootPath)
    {
        var instance = (ArtistMetadataUpdaterService)RuntimeHelpers.GetUninitializedObject(typeof(ArtistMetadataUpdaterService));
        SetPrivateField(instance, "_environment", new StubWebHostEnvironment(contentRootPath));
        SetPrivateField(instance, "_logger", NullLogger<ArtistMetadataUpdaterService>.Instance);
        return instance;
    }

    private static ArtistMetadataUpdaterService CreateServiceForManualRegistration(string statePath)
    {
        var instance = (ArtistMetadataUpdaterService)RuntimeHelpers.GetUninitializedObject(typeof(ArtistMetadataUpdaterService));
        SetPrivateField(instance, "_statePath", statePath);
        SetPrivateField(instance, "_trackingWriteGate", new SemaphoreSlim(1, 1));
        SetPrivateField(instance, "_logger", NullLogger<ArtistMetadataUpdaterService>.Instance);
        return instance;
    }

    private static void SetPrivateField(object instance, string fieldName, object value)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(instance, value);
    }

    private static PlatformAuthState CreatePlexAuth()
        => new()
        {
            Plex = new PlexAuth
            {
                Url = "http://plex.local:32400",
                Token = "token"
            }
        };

    private string CreateTempFile(string extension)
    {
        var path = Path.Join(Path.GetTempPath(), $"deezspotag-plex-push-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        _tempPaths.Add(path);
        return path;
    }

    private string CreateTempDirectory()
    {
        var path = Path.Join(Path.GetTempPath(), $"deezspotag-plex-push-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempPaths.Add(path);
        return path;
    }

    private static void WriteSolidPng(string path, Rgba32 color, int size = 4)
    {
        using var image = new Image<Rgba32>(size, size, color);
        image.SaveAsPng(path);
    }

    private static void WriteTopTitleTextPng(string path)
    {
        const int size = 128;
        using var image = new Image<Rgba32>(size, size, new Rgba32(12, 12, 12));
        for (var y = 48; y < 72; y++)
        {
            for (var x = 0; x < size; x++)
            {
                image[x, y] = (x / 4) % 2 == 0
                    ? new Rgba32(250, 220, 40)
                    : new Rgba32(20, 20, 40);
            }
        }

        image.SaveAsPng(path);
    }

    private static HttpResponseMessage Xml(string xml, HttpStatusCode status = HttpStatusCode.OK)
        => new(status)
        {
            Content = new StringContent(xml)
        };

    private static Func<HttpRequestMessage, HttpResponseMessage> BuildArtistNotFoundResponder()
        => request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/library/sections", StringComparison.Ordinal))
            {
                return Xml("<MediaContainer><Directory type=\"artist\" key=\"1\" /></MediaContainer>");
            }

            if (path.Contains("/search", StringComparison.Ordinal) || path.Contains("/library/sections/1/all", StringComparison.Ordinal))
            {
                return Xml("<MediaContainer size=\"0\" />");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

    private static Func<HttpRequestMessage, HttpResponseMessage> BuildHappyPathWithLockFailureResponder()
        => request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;
            var method = request.Method.Method;

            if (path.EndsWith("/library/sections", StringComparison.Ordinal))
            {
                return Xml("<MediaContainer><Directory type=\"artist\" key=\"1\" /></MediaContainer>");
            }

            if (method == HttpMethod.Get.Method &&
                (path.Contains("/search", StringComparison.Ordinal) || path.Contains("/library/sections/1/all", StringComparison.Ordinal)))
            {
                return Xml("<MediaContainer><Directory type=\"artist\" ratingKey=\"rk1\" title=\"Artist\" librarySectionID=\"1\" /></MediaContainer>");
            }

            if (method == HttpMethod.Post.Method && path.EndsWith("/library/metadata/rk1/posters", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (method == HttpMethod.Post.Method && path.EndsWith("/library/metadata/rk1/arts", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (method == HttpMethod.Put.Method &&
                path.EndsWith("/library/sections/1/all", StringComparison.Ordinal) &&
                query.Contains("thumb.locked=1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            if (method == HttpMethod.Put.Method &&
                path.EndsWith("/library/sections/1/all", StringComparison.Ordinal) &&
                query.Contains("summary.value=", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

    private static PlexApiClient CreatePlexClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
        => new(
            NullLogger<PlexApiClient>.Instance,
            new HttpClient(new StubHttpMessageHandler(responder)));

    private static object CreateRequest(
        long localArtistId,
        PlatformAuthState auth,
        string? avatarPath,
        string? backgroundPath,
        string? biography)
    {
        var requestType = typeof(ArtistMetadataUpdaterService).GetNestedType("PushMetadataRequest", BindingFlags.NonPublic);
        Assert.NotNull(requestType);
        return Activator.CreateInstance(
            requestType!,
            localArtistId,
            auth,
            "Artist",
            "plex",
            avatarPath,
            backgroundPath,
            biography)!;
    }

    private static object CreateUpdates()
    {
        var updatesType = typeof(ArtistMetadataUpdaterService).GetNestedType("PushUpdateAccumulator", BindingFlags.NonPublic);
        Assert.NotNull(updatesType);
        return Activator.CreateInstance(updatesType!)!;
    }

    private static bool GetUpdateFlag(object updates, string name)
    {
        var prop = updates.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(prop);
        return Assert.IsType<bool>(prop!.GetValue(updates));
    }

    private static async Task<ArtistTargetResult> InvokePushToPlexAsync(
        ArtistMetadataUpdaterService service,
        object request)
    {
        var method = typeof(ArtistMetadataUpdaterService).GetMethod("PushToPlexAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = method!.Invoke(
            service,
            [request, new List<string>(), CancellationToken.None]);
        var runningTask = Assert.IsAssignableFrom<Task<ArtistTargetResult>>(task);
        return await runningTask;
    }

    private static Task<object> InvokePrepareVisualsAsync(
        ArtistMetadataUpdaterService service,
        MetadataUpdaterTrackedArtist tracked,
        params (string Path, string Identity, string Source)[] sourceCandidates)
        => InvokePrepareVisualsAsync(service, tracked, preferExistingSlots: true, sourceCandidates);

    private static async Task<object> InvokePrepareVisualsAsync(
        ArtistMetadataUpdaterService service,
        MetadataUpdaterTrackedArtist tracked,
        bool preferExistingSlots,
        params (string Path, string Identity, string Source)[] sourceCandidates)
    {
        var method = typeof(ArtistMetadataUpdaterService).GetMethod("PrepareVisualsAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var candidateType = typeof(ArtistMetadataUpdaterService).GetNestedType("ArtworkCandidate", BindingFlags.NonPublic);
        Assert.NotNull(candidateType);
        var candidates = Array.CreateInstance(candidateType!, sourceCandidates.Length);
        var fromLocal = candidateType!.GetMethod("FromLocal", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(fromLocal);
        for (var index = 0; index < sourceCandidates.Length; index++)
        {
            var source = sourceCandidates[index];
            candidates.SetValue(fromLocal!.Invoke(null, [source.Path, source.Identity, source.Source, null]), index);
        }

        var task = method!.Invoke(service, [tracked, candidates, CancellationToken.None, preferExistingSlots]);
        var runningTask = Assert.IsAssignableFrom<Task>(task);
        await runningTask;
        var resultProperty = runningTask.GetType().GetProperty("Result", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(resultProperty);
        return resultProperty!.GetValue(runningTask)!;
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string? GetPreparedPath(object prepared, string propertyName)
    {
        var property = prepared.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(property);
        return Assert.IsType<string?>(property!.GetValue(prepared));
    }

    private static bool InvokeShouldSkipTrackedArtist(
        MetadataUpdaterTrackedArtist tracked,
        MetadataUpdaterRunRequest request,
        int effectiveIntervalDays,
        DateTimeOffset nowUtc)
    {
        var method = typeof(ArtistMetadataUpdaterService).GetMethod("ShouldSkipTrackedArtist", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsType<bool>(method!.Invoke(null, [tracked, request, effectiveIntervalDays, nowUtc]));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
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
