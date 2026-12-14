using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations;
using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Navidrome;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A Watchlist sync job must not call Plex, Jellyfin, or Navidrome until a server id
/// has been stored and 120 seconds have passed since the last id was fetched. Storing
/// ids is what creates the one batch job, due 120 seconds after the most recent fetch;
/// the timer, not completeness, is the trigger, so a track whose id never arrives does
/// not block the sync forever.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class WatchlistStoredIdentitySyncGateTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _dbPath = string.Empty;
    private IConfiguration _configuration = default!;
    private LibraryRepository _repository = default!;
    private DeezSpoTagSettingsService _settings = default!;
    private bool _previousWatchEnabled;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-sync-gate-" + Path.GetRandomFileName());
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
        _settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = _settings.LoadSettings();
        _previousWatchEnabled = settings.WatchEnabled;
        settings.WatchEnabled = true;
        _settings.SaveSettings(settings);
    }

    public Task DisposeAsync()
    {
        try
        {
            var settings = _settings.LoadSettings();
            settings.WatchEnabled = _previousWatchEnabled;
            _settings.SaveSettings(settings);
        }
        catch
        {
            // Best-effort settings restore.
        }

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort test cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task SyncJobDoesNotCallTargetsUntilStoredServerIdExists()
    {
        var calls = new TargetCallCounter();
        await SeedPlaylistAsync("spotify", "before-id", localTrackId: 41);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "before-id", "snap-before");
        Assert.Equal(3, (await DueJobsAsync("spotify", "before-id")).Count);

        var processed = await ProcessDueJobsAsync(calls);

        Assert.Equal(3, processed);
        Assert.Equal(0, calls.Count);
        var deferred = await _repository.GetWatchlistSyncJobsAsync("spotify", "before-id");
        Assert.Equal(3, deferred.Count);
        Assert.All(deferred, job =>
        {
            Assert.Equal("Waiting for a stored server id before target sync.", job.LastError);
            Assert.Equal(0, job.AttemptCount);
            Assert.True(job.NextAttemptUtc > DateTimeOffset.UtcNow.AddSeconds(60));
        });
        Assert.Empty(await DueJobsAsync("spotify", "before-id"));
    }

    [Fact]
    public async Task DisconnectedTargetsRemoveOldJobsWithoutWaitingForServerIds()
    {
        await SeedPlaylistAsync("spotify", "logged-out", localTrackId: 42);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "logged-out", "snap-out");
        var calls = new TargetCallCounter();
        Assert.Equal(3, await ProcessDueJobsAsync(calls, loggedIn: false));
        var jobs = await _repository.GetWatchlistSyncJobsAsync("spotify", "logged-out");
        Assert.Empty(jobs);
        Assert.Equal(0, calls.Count);
    }

    [Fact]
    public async Task PreviouslyQueuedSyncJobsBecomeObsoleteWhenUserDeselectsAllTargets()
    {
        var calls = new TargetCallCounter();
        await SeedPlaylistAsync("spotify", "deselected", localTrackId: 43);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "deselected", "snap-deselected");
        Assert.Equal(3, (await DueJobsAsync("spotify", "deselected")).Count);

        // The user saves the playlist with every sync target deselected: an
        // explicitly empty target list means sync is off (stored as no targets
        // with the legacy service "none"). Jobs queued before the save are
        // deleted as obsolete for the deselected targets.
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "deselected",
                DestinationFolderId: 7,
                Service: "none",
                SyncTargets: [],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "deselected"));

        // A legacy/racing job row that survived the save (e.g. claimed before
        // it) must still be completed as obsolete at execution time instead of
        // running against a deselected server.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _dbPath))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO watchlist_sync_job (source, playlist_id, track_id, target_service, status, next_attempt_utc) " +
                "VALUES ('spotify', 'deselected', 'playlist', 'plex', 'pending', CURRENT_TIMESTAMP);";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        Assert.Equal(1, await ProcessDueJobsAsync(calls));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "deselected"));
        Assert.Equal(0, calls.Count);
    }

    [Fact]
    public async Task StoringServerIdCreatesExactlyOneSyncJobDueImmediatelyAfterTheFetch()
    {
        await SeedPlaylistAsync("spotify", "after-id", localTrackId: 77);
        Assert.Empty(await DueJobsAsync("spotify", "after-id"));

        var fetchedAt = DateTimeOffset.UtcNow;
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(77, "plex", "rating-77", "/music/77.flac", fetchedAt, "stereo")
        ]);

        var job = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "after-id"));
        Assert.Equal("plex", job.TargetService);
        Assert.Equal("playlist", job.TrackId);
        // Due immediately: storing the id is the trigger, and the worker owns timing.
        Assert.Single(await DueJobsAsync("spotify", "after-id"));
        Assert.InRange(job.NextAttemptUtc, fetchedAt.AddSeconds(-10), fetchedAt.AddSeconds(30));

        // Re-storing the same id is not a new fetch: still exactly one job, due time unchanged.
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(77, "plex", "rating-77", "/music/77.flac", fetchedAt, "stereo")
        ]);
        var unchanged = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "after-id"));
        Assert.Equal(job.Id, unchanged.Id);
        Assert.Equal(job.NextAttemptUtc, unchanged.NextAttemptUtc);
    }

    [Fact]
    public async Task VerifiedLibraryLinkWithPreExistingServerIdRecordsSyncJobWithoutNewIdStore()
    {
        // The plex id for local track 105 already exists before the track is linked to
        // any monitored playlist (e.g. obtained from an outside/manual download):
        // storing it recorded nothing because no watched playlist contained the track.
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(105, "plex", "rating-105", "/music/105.flac", DateTimeOffset.UtcNow, "stereo")
        ]);

        // Linking the track into the library/playlist (SeedPlaylistAsync verifies it)
        // must record the plex sync job in that same step — no new id store, no full run.
        await SeedPlaylistAsync("spotify", "manual-link", localTrackId: 105);

        var job = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "manual-link"));
        Assert.Equal("plex", job.TargetService);
        Assert.Equal("playlist", job.TrackId);
        Assert.Single(await DueJobsAsync("spotify", "manual-link"));
        // Jellyfin/Navidrome have no stored id for track 105: no jobs recorded for them.

        // Re-verifying the unchanged link records nothing new.
        await _repository.UpdatePlaylistWatchTrackVerificationsAsync(
            "spotify",
            "manual-link",
            [new PlaylistWatchTrackVerification("105", 105, "verified")]);
        Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "manual-link"));
    }

    [Fact]
    public async Task UnchangedVerification_StillResolvesOpenMissingRowAndRecordsSyncJob()
    {
        // Track verified first (no stored id yet, so no sync job), then a missing
        // row for it is open (e.g. it was queued when first verified). Repeating
        // the identical verification changes no ledger row, but must still resolve
        // the open missing row and record sync for the pre-existing server id.
        await SeedPlaylistAsync("spotify", "unchanged-link", localTrackId: 10621);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "unchanged-link",
            [
                new PlaylistWatchMissingTrackUpsert(
                    "10621", null, SourcePosition: 1, Title: "10621", Artist: "Artist",
                    Album: "Album", DurationMs: 180000, CoverUrl: null, DeezerId: null,
                    MappingStatus: "matched", SnapshotId: "snapshot",
                    CandidateRevision: "candidate", ProviderReadinessRevision: "provider")
            ]);
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(10621, "plex", "rating-10621", "/music/10621.flac", DateTimeOffset.UtcNow, "stereo")
        ]);

        // Remove the job the id store itself created so only the unchanged
        // verification below can recreate it.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _dbPath))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM watchlist_sync_job WHERE source='spotify' AND playlist_id='unchanged-link';";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        Assert.Equal("missing",
            Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "unchanged-link")).Status);

        await _repository.UpdatePlaylistWatchTrackVerificationsAsync(
            "spotify",
            "unchanged-link",
            [new PlaylistWatchTrackVerification("10621", 10621, "verified")]);

        Assert.Equal("resolved",
            Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "unchanged-link")).Status);
        var job = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "unchanged-link"));
        Assert.Equal("plex", job.TargetService);
    }

    [Fact]
    public async Task MissingCandidateCache_ParksSyncJobWithoutTargetCallOrRetry()
    {
        var fixture = new WatchlistRunCoordinatorHardeningTest();
        await fixture.InitializeAsync();
        var authRoot = Path.Join(_tempRoot, "auth-cache-park");
        Directory.CreateDirectory(authRoot);
        try
        {
            var repository = fixture.MeasurementTestServices.GetRequiredService<LibraryRepository>();
            var reconciler = fixture.MeasurementTestServices.GetRequiredService<PlaylistWatchReconciler>();
            await repository.AddPlaylistWatchlistAsync(
                "unsupported",
                "cache-parked",
                new PlaylistWatchlistMetadataInput("Cache Parked", null, null, 1));
            await repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "unsupported",
                SourceId: "cache-parked",
                DestinationFolderId: 7,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
            await repository.UpdatePlaylistWatchTrackVerificationAsync(
                "unsupported",
                "cache-parked",
                new PlaylistWatchTrackVerification("79", 79, "verified"));
            await repository.UpsertMediaServerTrackMetadataAsync([
                new MediaServerTrackMetadataUpsertDto(79, "plex", "rating-79", "/music/79.flac", DateTimeOffset.UtcNow.AddSeconds(-121), "stereo")
            ]);
            var job = Assert.Single(await repository.GetWatchlistSyncJobsAsync("unsupported", "cache-parked"));
            Assert.Equal("pending", job.Status);

            var target = new RecordingLibraryTarget("plex");
            var auth = new PlatformAuthService(
                new IsolatedWebHost(authRoot),
                NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(authRoot)));
            await auth.SaveAsync(new PlatformAuthState
            {
                Plex = new PlexAuth { Url = "http://plex.test", Token = "token", MachineIdentifier = "machine" }
            });
            var sync = new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
            {
                LibraryRepository = repository,
                LocalIdentityResolver = new PassthroughLocalTrackAmbiguityResolver(),
                SpotifyMetadataService = null!,
                PlexApiClient = new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(new RecordingHandler())),
                JellyfinApiClient = new JellyfinApiClient(new HttpClient(new RecordingHandler())),
                NavidromeApiClient = new NavidromeApiClient(new HttpClient(new RecordingHandler())),
                PlaylistSyncEngine = new PlaylistSyncEngine(
                    new PlaylistSyncTargetRegistry([target]),
                    (service, binding, ct) => repository.GetPlaylistSyncTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, ct),
                    (service, binding, playlistId, ct) => repository.UpdatePlaylistWatchTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, playlistId, ct),
                    (service, playlistId, ct) => Task.FromResult<int?>(null)),
                AuthService = auth,
                PlaylistVisualService = null!,
                MediaServerRefreshService = null!,
                SharedIdentityResolver = new SharedIdentityResolver(repository),
                Logger = NullLogger<PlaylistSyncService>.Instance
            });
            var services = new ServiceCollection();
            services.AddSingleton(repository);
            services.AddSingleton(reconciler);
            services.AddSingleton(sync);
            var provider = services.BuildServiceProvider();
            var worker = new WatchlistPostDownloadSyncService(
                provider,
                fixture.MeasurementTestServices.GetRequiredService<DeezSpoTagSettingsService>(),
                new WatchlistRunSignal(),
                NullLogger<WatchlistPostDownloadSyncService>.Instance);

            // No candidate cache was ever written for this playlist: the attempt must
            // park the job ('waiting_snapshot') without calling any target server,
            // without burning an attempt, and without a retry due time.
            Assert.Equal(1, await worker.ProcessTargetSyncWorkAsync(TargetSyncBudget.DrainBounded(WatchlistSyncJobKind.All, 5), CancellationToken.None));
            Assert.Equal(0, target.CreateCount);
            var parked = Assert.Single(await repository.GetWatchlistSyncJobsAsync("unsupported", "cache-parked"));
            Assert.Equal(job.Id, parked.Id);
            Assert.Equal("waiting_snapshot", parked.Status);
            Assert.Equal(0, parked.AttemptCount);

            // A second pass finds nothing to claim: parking is not a retry loop.
            Assert.Equal(0, await worker.ProcessTargetSyncWorkAsync(TargetSyncBudget.DrainBounded(WatchlistSyncJobKind.All, 5), CancellationToken.None));
            Assert.Equal(0, target.CreateCount);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task EachNewlyFetchedIdCoalescesIntoTheSingleImmediateBatchJob()
    {
        await SeedPlaylistAsync("spotify", "batch-ids", localTrackId: 81);
        await _repository.UpdatePlaylistWatchTrackVerificationsAsync(
            "spotify",
            "batch-ids",
            [new PlaylistWatchTrackVerification("82", 82, "verified")]);

        var firstFetch = DateTimeOffset.UtcNow.AddSeconds(-60);
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(81, "plex", "rating-81", "/music/81.flac", firstFetch, "stereo")
        ]);
        var firstJob = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "batch-ids"));
        Assert.InRange(firstJob.NextAttemptUtc, firstFetch.AddSeconds(-10), DateTimeOffset.UtcNow.AddSeconds(30));

        var secondFetch = DateTimeOffset.UtcNow;
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(82, "plex", "rating-82", "/music/82.flac", secondFetch, "stereo")
        ]);
        var pushed = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "batch-ids"));
        Assert.Equal(firstJob.Id, pushed.Id);
        Assert.InRange(pushed.NextAttemptUtc, secondFetch.AddSeconds(-10), secondFetch.AddSeconds(30));
        Assert.Single(await DueJobsAsync("spotify", "batch-ids"));
    }

    [Fact]
    public async Task SyncJobProceedsOnceIdsAreStoredEvenWhenSomeIdsAreMissing()
    {
        var calls = new TargetCallCounter();
        await SeedPlaylistAsync("spotify", "partial-ids", localTrackId: 91);
        await _repository.UpdatePlaylistWatchTrackVerificationsAsync(
            "spotify",
            "partial-ids",
            [new PlaylistWatchTrackVerification("92", 92, "verified")]);
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(91, "plex", "rating-91", "/music/91.flac", DateTimeOffset.UtcNow.AddSeconds(-300), "stereo")
        ]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "partial-ids", "snap-partial", force: true);

        Assert.Equal(3, await ProcessDueJobsAsync(calls));

        var jobs = await _repository.GetWatchlistSyncJobsAsync("spotify", "partial-ids");
        Assert.Equal(3, jobs.Count);
        // Plex has one stored id: the job proceeds into a real sync attempt (which fails
        // in this harness at the first unregistered service) instead of waiting forever
        // for the missing second id.
        var plexJob = jobs.Single(job => job.TargetService == "plex");
        Assert.Contains("No service for type", plexJob.LastError);
        Assert.True(plexJob.NextAttemptUtc > DateTimeOffset.UtcNow.AddMinutes(5));
        // Targets with no stored id at all still wait without calling anything.
        Assert.All(
            jobs.Where(job => job.TargetService != "plex"),
            job => Assert.Equal("Waiting for a stored server id before target sync.", job.LastError));
    }

    [Fact]
    public async Task SyncJobProceedsImmediatelyWhenAllIdsAreStored()
    {
        var calls = new TargetCallCounter();
        await SeedPlaylistAsync("spotify", "debounce-list", localTrackId: 95);
        var fetchedAt = DateTimeOffset.UtcNow;
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(95, "plex", "rating-95", "/music/95.flac", fetchedAt, "stereo")
        ]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "debounce-list", "snap-debounce", force: true);

        Assert.Equal(3, await ProcessDueJobsAsync(calls));

        // No debounce: the plex job proceeds into a real attempt right away (failing in
        // this harness at the first unregistered service, before any target call), and
        // the other targets still wait for a stored id without calling anything.
        Assert.Equal(0, calls.Count);
        var plexJob = Assert.Single(
            (await _repository.GetWatchlistSyncJobsAsync("spotify", "debounce-list"))
                .Where(job => job.TargetService == "plex"));
        Assert.Contains("No service for type", plexJob.LastError);
        Assert.True(plexJob.NextAttemptUtc > fetchedAt, plexJob.NextAttemptUtc.ToString("O"));
        Assert.Empty(await DueJobsAsync("spotify", "debounce-list"));
    }

    [Fact]
    public async Task StoredServerIdCreatesTheMissingPlaylistOnceAndSavesItsId()
    {
        var fixture = new WatchlistRunCoordinatorHardeningTest();
        await fixture.InitializeAsync();
        var authRoot = Path.Join(_tempRoot, "auth");
        Directory.CreateDirectory(authRoot);
        try
        {
            var repository = fixture.MeasurementTestServices.GetRequiredService<LibraryRepository>();
            var reconciler = fixture.MeasurementTestServices.GetRequiredService<PlaylistWatchReconciler>();
            await repository.AddPlaylistWatchlistAsync(
                "unsupported",
                "create-once",
                new PlaylistWatchlistMetadataInput("Created Once", null, null, 1));
            await repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "unsupported",
                SourceId: "create-once",
                DestinationFolderId: 7,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
            var playlist = (await repository.GetPlaylistWatchlistAsync()).Single(item => item.SourceId == "create-once");
            var prepared = await reconciler.PreparePlaylistSnapshotAsync(playlist, null, CancellationToken.None);
            var candidates = new[]
            {
                new PlaylistTrackCandidate(
                    "77",
                    "ISRC77",
                    "Stored",
                    "Artist",
                    "Album",
                    null,
                    180000,
                    false,
                    Array.Empty<string>(),
                    SourcePosition: 1)
            };
            prepared = prepared with
            {
                Candidates = candidates,
                SnapshotId = "snap-create",
                Name = "Created Once",
                TrackCount = 1,
                IsComplete = true,
                SourceItemsObserved = 1,
                IdentityRevision = PlaylistCandidateContract.BuildIdentityRevision("unsupported", candidates),
                WasExpanded = true
            };
            var reconciled = await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: prepared);
            Assert.True(reconciled.Success, reconciled.Message);
            await repository.UpdatePlaylistWatchTrackVerificationsAsync(
                "unsupported",
                "create-once",
                [new PlaylistWatchTrackVerification("77", 77, "verified")]);
            await repository.UpsertMediaServerTrackMetadataAsync([
                new MediaServerTrackMetadataUpsertDto(77, "plex", "rating-77", "/music/77.flac", DateTimeOffset.UtcNow.AddSeconds(-121), "stereo")
            ]);

            var target = new RecordingLibraryTarget("plex");
            var auth = new PlatformAuthService(
                new IsolatedWebHost(authRoot),
                NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(authRoot)));
            await auth.SaveAsync(new PlatformAuthState
            {
                Plex = new PlexAuth { Url = "http://plex.test", Token = "token", MachineIdentifier = "machine" }
            });
            var sync = new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
            {
                LibraryRepository = repository,
                LocalIdentityResolver = new PassthroughLocalTrackAmbiguityResolver(),
                SpotifyMetadataService = null!,
                PlexApiClient = new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(new RecordingHandler())),
                JellyfinApiClient = new JellyfinApiClient(new HttpClient(new RecordingHandler())),
                NavidromeApiClient = new NavidromeApiClient(new HttpClient(new RecordingHandler())),
                PlaylistSyncEngine = new PlaylistSyncEngine(
                    new PlaylistSyncTargetRegistry([target]),
                    (service, binding, ct) => repository.GetPlaylistSyncTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, ct),
                    (service, binding, playlistId, ct) => repository.UpdatePlaylistWatchTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, playlistId, ct),
                    (service, playlistId, ct) => Task.FromResult<int?>(null)),
                AuthService = auth,
                PlaylistVisualService = null!,
                MediaServerRefreshService = null!,
                SharedIdentityResolver = new SharedIdentityResolver(repository),
                Logger = NullLogger<PlaylistSyncService>.Instance
            });
            var services = new ServiceCollection();
            services.AddSingleton(repository);
            services.AddSingleton(reconciler);
            services.AddSingleton(sync);
            var provider = services.BuildServiceProvider();
            var worker = new WatchlistPostDownloadSyncService(
                provider,
                fixture.MeasurementTestServices.GetRequiredService<DeezSpoTagSettingsService>(),
                new WatchlistRunSignal(),
                NullLogger<WatchlistPostDownloadSyncService>.Instance);

            Assert.Equal(1, await worker.ProcessTargetSyncWorkAsync(TargetSyncBudget.DrainBounded(WatchlistSyncJobKind.All, 5), CancellationToken.None));
            Assert.Equal(1, target.CreateCount);
            Assert.Equal(["rating-77"], target.CreatedItemIds);
            Assert.Equal("created-plex", await repository.GetPlaylistSyncTargetPlaylistIdAsync("unsupported", "create-once", "plex"));

            await repository.EnqueueWatchlistPlaylistSyncJobsAsync("unsupported", "create-once", "snap-create-again", force: true);
            Assert.Equal(1, await worker.ProcessTargetSyncWorkAsync(TargetSyncBudget.DrainBounded(WatchlistSyncJobKind.All, 5), CancellationToken.None));
            Assert.Equal(1, target.CreateCount);
            Assert.Equal(0, target.EmptyCreateCount);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task PlaylistWithoutDestinationFolder_GetsNoSyncJobsAndExistingOnesAreObsoleted()
    {
        var calls = new TargetCallCounter();
        await SeedPlaylistAsync("spotify", "no-folder-list", localTrackId: 97);
        Assert.Equal(3, (await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "no-folder-list", "snap-folder")).Count);

        // The playlist is disabled by not selecting a destination folder.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE playlist_watch_preferences SET destination_folder_id=NULL WHERE source='spotify' AND source_id='no-folder-list';";
            await command.ExecuteNonQueryAsync();
        }

        // No new jobs are created for a folder-less playlist, by enqueue or by id storage.
        Assert.Empty(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "no-folder-list", "snap-folder-2", force: true));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(97, "plex", "rating-97", "/music/97.flac", DateTimeOffset.UtcNow.AddSeconds(-121), "stereo")
        ]);
        // Only the three pre-existing jobs remain (about to be obsoleted on claim).
        Assert.Equal(3, (await _repository.GetWatchlistSyncJobsAsync("spotify", "no-folder-list")).Count);

        Assert.Equal(3, await ProcessDueJobsAsync(calls));

        Assert.Equal(0, calls.Count);
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "no-folder-list"));
    }

    [Fact]
    public async Task PartialSyncWithStoredIds_CompletesTheJobAndLeavesMissingTracksWaitingForIdentity()
    {
        var fixture = new WatchlistRunCoordinatorHardeningTest();
        await fixture.InitializeAsync();
        var authRoot = Path.Join(_tempRoot, "auth-partial");
        Directory.CreateDirectory(authRoot);
        try
        {
            var repository = fixture.MeasurementTestServices.GetRequiredService<LibraryRepository>();
            var reconciler = fixture.MeasurementTestServices.GetRequiredService<PlaylistWatchReconciler>();
            await repository.AddPlaylistWatchlistAsync(
                "unsupported",
                "partial-once",
                new PlaylistWatchlistMetadataInput("Partial Once", null, null, 2));
            await repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "unsupported",
                SourceId: "partial-once",
                DestinationFolderId: 7,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "append",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
            var playlist = (await repository.GetPlaylistWatchlistAsync()).Single(item => item.SourceId == "partial-once");
            var prepared = await reconciler.PreparePlaylistSnapshotAsync(playlist, null, CancellationToken.None);
            var candidates = new[]
            {
                new PlaylistTrackCandidate("77", "ISRC77", "Stored", "Artist", "Album", null, 180000, false, Array.Empty<string>(), SourcePosition: 1),
                new PlaylistTrackCandidate("78", "ISRC78", "Unstored", "Artist", "Album", null, 180000, false, Array.Empty<string>(), SourcePosition: 2)
            };
            prepared = prepared with
            {
                Candidates = candidates,
                SnapshotId = "snap-partial-once",
                Name = "Partial Once",
                TrackCount = 2,
                IsComplete = true,
                SourceItemsObserved = 2,
                IdentityRevision = PlaylistCandidateContract.BuildIdentityRevision("unsupported", candidates),
                WasExpanded = true
            };
            var reconciled = await reconciler.ReconcilePlaylistAsync(playlist, CancellationToken.None, preparedSnapshot: prepared);
            Assert.True(reconciled.Success, reconciled.Message);
            await repository.UpdatePlaylistWatchTrackVerificationsAsync(
                "unsupported",
                "partial-once",
                [
                    new PlaylistWatchTrackVerification("77", 77, "verified"),
                    new PlaylistWatchTrackVerification("78", 78, "verified")
                ]);
            // Only the first track has a stored Plex id (fetched long enough ago to pass the debounce).
            await repository.UpsertMediaServerTrackMetadataAsync([
                new MediaServerTrackMetadataUpsertDto(77, "plex", "rating-77", "/music/77.flac", DateTimeOffset.UtcNow.AddSeconds(-121), "stereo")
            ]);

            var target = new RecordingLibraryTarget("plex");
            var auth = new PlatformAuthService(
                new IsolatedWebHost(authRoot),
                NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(authRoot)));
            await auth.SaveAsync(new PlatformAuthState
            {
                Plex = new PlexAuth { Url = "http://plex.test", Token = "token", MachineIdentifier = "machine" }
            });
            var sync = new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
            {
                LibraryRepository = repository,
                LocalIdentityResolver = new PassthroughLocalTrackAmbiguityResolver(),
                SpotifyMetadataService = null!,
                PlexApiClient = new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(new RecordingHandler())),
                JellyfinApiClient = new JellyfinApiClient(new HttpClient(new RecordingHandler())),
                NavidromeApiClient = new NavidromeApiClient(new HttpClient(new RecordingHandler())),
                PlaylistSyncEngine = new PlaylistSyncEngine(
                    new PlaylistSyncTargetRegistry([target]),
                    (service, binding, ct) => repository.GetPlaylistSyncTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, ct),
                    (service, binding, playlistId, ct) => repository.UpdatePlaylistWatchTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, playlistId, ct),
                    (service, playlistId, ct) => Task.FromResult<int?>(null)),
                AuthService = auth,
                PlaylistVisualService = null!,
                MediaServerRefreshService = null!,
                SharedIdentityResolver = new SharedIdentityResolver(repository),
                Logger = NullLogger<PlaylistSyncService>.Instance
            });
            var services = new ServiceCollection();
            services.AddSingleton(repository);
            services.AddSingleton(reconciler);
            services.AddSingleton(sync);
            var provider = services.BuildServiceProvider();
            var worker = new WatchlistPostDownloadSyncService(
                provider,
                fixture.MeasurementTestServices.GetRequiredService<DeezSpoTagSettingsService>(),
                new WatchlistRunSignal(),
                NullLogger<WatchlistPostDownloadSyncService>.Instance);

            // The stored id already enqueued the one job; a partial sync completes and clears it.
            Assert.Equal(1, await worker.ProcessTargetSyncWorkAsync(TargetSyncBudget.DrainBounded(WatchlistSyncJobKind.All, 5), CancellationToken.None));
            Assert.Equal(1, target.CreateCount);
            Assert.Equal(["rating-77"], target.CreatedItemIds);
            Assert.Empty(await repository.GetWatchlistSyncJobsAsync("unsupported", "partial-once"));

            var statuses = await repository.GetPlaylistWatchTrackStatusesAsync("unsupported", "partial-once");
            Assert.Equal("playlist_synced", statuses.Single(item => item.TrackSourceId == "77").SyncStatus);
            // No stored id yet: no membership row, so the track reads as library-only
            // (incomplete) until its id is fetched and the next sync includes it.
            Assert.Equal("library", statuses.Single(item => item.TrackSourceId == "78").SyncStatus);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task EmptyTrackListDoesNotCreateATargetPlaylistOrSyncJob()
    {
        var calls = new TargetCallCounter();
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "empty-list",
            new PlaylistWatchlistMetadataInput("Empty", null, null, 0));
        await _repository.UpsertPlaylistWatchPreferenceAsync(Preference("spotify", "empty-list"));
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "empty-list", "snap-empty");

        await ProcessDueJobsAsync(calls);

        Assert.Equal(0, calls.Count);
        Assert.Empty(await DueJobsAsync("spotify", "empty-list"));
    }

    private async Task SeedPlaylistAsync(string source, string sourceId, long localTrackId)
    {
        await _repository.AddPlaylistWatchlistAsync(
            source,
            sourceId,
            new PlaylistWatchlistMetadataInput("Stored identity", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(Preference(source, sourceId));
        await _repository.UpdatePlaylistWatchTrackVerificationsAsync(
            source,
            sourceId,
            [new PlaylistWatchTrackVerification(localTrackId.ToString(), localTrackId, "verified")]);
    }

    private static LibraryRepository.PlaylistWatchPreferenceUpsertInput Preference(string source, string sourceId)
        => new(
            Source: source,
            SourceId: sourceId,
            DestinationFolderId: 7,
            Service: "plex",
            SyncTargets: ["plex", "jellyfin", "navidrome"],
            PreferredEngine: null,
            DownloadEngineOrder: null,
            DownloadVariantMode: null,
            SyncMode: "mirror",
            UpdateArtwork: false,
            ReuseSavedArtwork: false);

    private async Task<int> ProcessDueJobsAsync(TargetCallCounter calls, bool loggedIn = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_repository);
        var auth = new PlatformAuthService(new IsolatedWebHost(_tempRoot),
            NullLogger<PlatformAuthService>.Instance,
            Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(_tempRoot)));
        await auth.SaveAsync(loggedIn ? new PlatformAuthState
        {
            Plex = new PlexAuth { Url = "http://plex.test", Token = "token", MachineIdentifier = "machine" },
            Jellyfin = new JellyfinAuth { Url = "http://jellyfin.test", ApiKey = "key", UserId = "user" },
            Navidrome = new NavidromeAuth { Url = "http://navidrome.test", Username = "user", Password = "password" }
        } : new PlatformAuthState());
        services.AddSingleton(new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
        {
            LibraryRepository = _repository, AuthService = auth,
            LocalIdentityResolver = null!, SpotifyMetadataService = null!,
            PlexApiClient = null!, JellyfinApiClient = null!, NavidromeApiClient = null!,
            PlaylistVisualService = null!, MediaServerRefreshService = null!,
            SharedIdentityResolver = null!,
            Logger = NullLogger<PlaylistSyncService>.Instance
        }));
        services.AddSingleton(calls.Reject<PlexApiClient>());
        services.AddSingleton(calls.Reject<JellyfinApiClient>());
        services.AddSingleton(calls.Reject<NavidromeApiClient>());
        services.AddSingleton(calls.Reject<PlaylistSyncEngine>());
        var provider = services.BuildServiceProvider();
        var worker = new WatchlistPostDownloadSyncService(
            provider,
            _settings,
            new WatchlistRunSignal(),
            NullLogger<WatchlistPostDownloadSyncService>.Instance);
        return await worker.ProcessTargetSyncWorkAsync(
            TargetSyncBudget.DrainBounded(WatchlistSyncJobKind.All, 10),
            CancellationToken.None);
    }

    private async Task<IReadOnlyList<WatchlistSyncJobDto>> DueJobsAsync(string source, string sourceId)
    {
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        return (await _repository.GetWatchlistSyncJobsAsync(source, sourceId))
            .Where(job => job.Status is "pending" or "retry"
                          && job.NextAttemptUtc <= now)
            .ToList();
    }

    private sealed class RecordingLibraryTarget : IPlaylistSyncTarget
    {
        private readonly Dictionary<string, List<string>> _items = new(StringComparer.Ordinal);

        public RecordingLibraryTarget(string targetId) => TargetId = targetId;

        public string TargetId { get; }
        public PlaylistTargetKind TargetKind => PlaylistTargetKind.Library;
        public int CreateCount { get; private set; }
        public int EmptyCreateCount { get; private set; }
        public IReadOnlyList<string> CreatedItemIds { get; private set; } = [];

        public Task<bool> IsConnectedAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<TargetPlaylistLookup<string>> FindPlaylistAsync(string? playlistId, string name, CancellationToken cancellationToken)
            => Task.FromResult(string.IsNullOrWhiteSpace(playlistId) || !_items.ContainsKey(playlistId)
                ? TargetPlaylistLookup<string>.Missing()
                : TargetPlaylistLookup<string>.Found(playlistId));

        public Task<string?> CreatePlaylistAsync(string name, string? description, CancellationToken cancellationToken)
        {
            EmptyCreateCount++;
            return Task.FromResult<string?>(null);
        }

        public Task<string?> CreateMissingPlaylistAsync(string name, string? description, IReadOnlyList<string> orderedItemIds, CancellationToken cancellationToken)
        {
            if (orderedItemIds.Count == 0)
            {
                EmptyCreateCount++;
                return Task.FromResult<string?>(null);
            }

            CreateCount++;
            CreatedItemIds = orderedItemIds.ToList();
            _items["created-plex"] = orderedItemIds.ToList();
            return Task.FromResult<string?>("created-plex");
        }

        public Task<TargetPlaylistItemsRead> ReadItemIdsAsync(string playlistId, CancellationToken cancellationToken)
            => Task.FromResult(TargetPlaylistItemsRead.Ok(_items.TryGetValue(playlistId, out var items) ? items : []));

        public Task<PlaylistMembershipWriteResult> WriteMembershipAsync(PlaylistMembershipWrite write, CancellationToken cancellationToken)
        {
            _items[write.PlaylistId] = write.OrderedItemIds.ToList();
            return Task.FromResult(PlaylistMembershipWriteResult.Ok(write.OrderedItemIds.Count, 0));
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<MediaContainer size=\"1\"><Track ratingKey=\"rating-77\" /></MediaContainer>")
            });
    }

    private sealed class IsolatedWebHost : IWebHostEnvironment, IAppDataRootOverride
    {
        public IsolatedWebHost(string root)
        {
            WebRootPath = root;
            ContentRootPath = root;
            AppDataRoot = root;
        }

        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; }
        public string EnvironmentName { get; set; } = Environments.Development;
        public string? AppDataRoot { get; set; }
    }

    private sealed class TargetCallCounter
    {
        private int _count;
        public int Count => _count;

        public Func<IServiceProvider, T> Reject<T>() where T : class
            => _ =>
            {
                Interlocked.Increment(ref _count);
                throw new InvalidOperationException($"{typeof(T).Name} was resolved before a stored server id existed.");
            };
    }
}
