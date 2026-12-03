using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Navidrome;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.CoverPort;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Runtime coverage for per-batch genre notifications. The main test drives the real
/// LocalAutoTagRunner over real audio files, so findings come from file processing and
/// genre resolution rather than a manually invoked helper.
/// </summary>
public sealed class EnhancementBatchNotificationTest : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "enh-batch-notify-" + Guid.NewGuid().ToString("N"));

    public EnhancementBatchNotificationTest()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _root);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _root);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DISABLE_AUTOMOVE", "false");
        SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", null);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", null);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DISABLE_AUTOMOVE", null);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task RealFileProcessingAttributesFindingsToEachCompletedBatch()
    {
        var environment = await BuildEnvironmentAsync();
        var genreStore = environment.Provider.GetRequiredService<PersonalGenreStore>();
        var currentSettings = await genreStore.GetSettingsAsync();
        await genreStore.SaveSettingsAsync(currentSettings with { AdvancedCompositeNormalization = true });

        // Batch 1: one album, the same unknown value in both files (dedupe within the batch),
        // plus a value that was already pending before the run (must still be attributed).
        var albumA1 = CreateAudio(Path.Combine(_root, "Library", "Artist A", "Album A"), "01.flac");
        var albumA2 = CreateAudio(Path.Combine(_root, "Library", "Artist A", "Album A"), "02.flac");
        SeedGenre(albumA1, "Kenyan Urban Mix");
        SeedGenre(albumA2, "Kenyan Urban Mix");
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:already pending value", "Already Pending Value", [], Kind: "unknown", Fields: ["Genre"]));
        SeedGenre(albumA2, "Already Pending Value", append: true);

        // Batch 2: a different album with its own finding.
        var albumB = CreateAudio(Path.Combine(_root, "Library", "Artist B", "Album B"), "01.flac");
        SeedGenre(albumB, "Nordic Folk Fusion");

        var configPath = Path.Combine(_root, "batch-config.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            platforms = Array.Empty<string>(),
            tags = new[] { "genre", "style" },
            targetFiles = new[] { albumA1, albumA2, albumB },
            enableShazam = false,
            parseFilename = false,
            genreIntelligence = new { enabled = true },
            libraryWideEnhancementBatchSize = 1,
            enhancement = new { }
        }));
        var job = new AutoTagJob
        {
            Id = "real-run-job",
            RootPath = _root,
            RunIntent = "enhancement_only",
            SelectedEnhancementFeatures = ["tag-gap-fill"]
        };
        var runner = environment.Provider.GetRequiredService<IAutoTagRunner>();
        var result = await runner.RunAsync(new AutoTagRunRequest(
            job.Id,
            _root,
            configPath,
            _ => { },
            _ => { },
            (batch, token) => CompleteBatchForTest(environment.Service, job, configPath, batch, token),
            BatchFindingsCallback: (number, count, signatures, files) =>
                RecordFindingsForTest(environment.Service, job, number, count, signatures, files)),
            CancellationToken.None);
        Assert.True(result.Success, result.Error);

        for (var i = 0; i < 300 && (await environment.Notifications.GetAsync()).Count(e =>
                 e.Kind == NotificationKinds.GenreReviewRequired) < 2; i++)
        {
            await Task.Delay(10);
        }

        var entries = (await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired).ToArray();
        Assert.True(entries.Length == 2,
            "entries=[" + string.Join(" | ", entries.Select(e => e.DedupeKey + " :: " + e.Body))
            + "] logs=[" + string.Join(" | ", job.Logs) + "]");
        var batch1 = Assert.Single(entries, e => e.DedupeKey == $"genre_review_required:enhancement:{job.Id}:batch:1/2");
        Assert.Contains("Enhancement batch 1 of 2", batch1.Title, StringComparison.Ordinal);
        Assert.Equal(1, batch1.Body.Split("Kenyan Urban Mix", StringSplitOptions.None).Length - 1);
        Assert.Contains("Already Pending Value", batch1.Body, StringComparison.Ordinal);
        Assert.Contains("Review these values in DeezSpoTag → Genre Intelligence.", batch1.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("/AutoTag", batch1.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("http", batch1.Body, StringComparison.OrdinalIgnoreCase);

        var batch2 = Assert.Single(entries, e => e.DedupeKey == $"genre_review_required:enhancement:{job.Id}:batch:2/2");
        Assert.Contains("Nordic Folk Fusion", batch2.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Kenyan Urban Mix", batch2.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Already Pending Value", batch2.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PersistedFindingsSurviveRestartAndReplayDoesNotDuplicate()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:recovered value", "Recovered Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist C", "Album C"), "01.flac");
        var job = NewJob("restart-job");
        var configPath = WriteBatchConfig();

        // Start with the exact state the production recording path creates.
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:recovered value"], [file]);
        var status = new TaggingStatusWrap
        {
            Status = new TaggingStatus { Status = "tagged", Path = file },
            Platform = "genre-intelligence",
            PlatformIndex = 0,
            PlatformCount = 1,
            FileIndex = 0,
            FileCount = 1,
            BatchNumber = 1,
            BatchCount = 1,
            BatchSize = 1,
            BatchProcessed = 1
        };
        Invoke(environment.Service, "UpdateStatus", job, status, "Enhancement", "config-hash", 0, 1, null);

        // Persist and reload the job exactly as a restart would, then replay the pending batch.
        var reloaded = LoadJobForTest(environment.Service, job.Id)!;
        Assert.Equal(["unknown:recovered value"], reloaded.EnhancementBatchState.Pending!.FindingSignatures);
        Assert.True(reloaded.EnhancementBatchState.Pending.FileProcessingComplete);

        await ReplayForTest(environment.Service, reloaded, configPath, CancellationToken.None);
        for (var i = 0; i < 200 && !(await environment.Notifications.GetAsync()).Any(e =>
                 e.Kind == NotificationKinds.GenreReviewRequired); i++) await Task.Delay(10);

        var entries = (await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired).ToArray();
        Assert.Single(entries, e => e.DedupeKey == "genre_review_required:enhancement:restart-job:batch:1/1");
        Assert.Contains("Recovered Value", entries.Single().Body, StringComparison.Ordinal);

        // A stale checkpoint that still carries the same findings must not create a
        // second announcement: the durable notification identity coalesces the replay.
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:recovered value"], [file]);
        SaveJobForTest(environment.Service, job);
        var stale = LoadJobForTest(environment.Service, job.Id)!;
        await ReplayForTest(environment.Service, stale, configPath, CancellationToken.None);
        for (var i = 0; i < 100; i++)
        {
            if ((await environment.Notifications.GetAsync()).Count(e =>
                    e.Kind == NotificationKinds.GenreReviewRequired) >= 1) break;
            await Task.Delay(10);
        }
        Assert.Single((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Theory]
    [InlineData("enhancement_only", true)]
    [InlineData("enhancement_recent_downloads", true)]
    [InlineData("download_enrichment", false)]
    public async Task RunCompletionSuppressesGenreRecapOnlyForLibraryWideEnhancement(string runIntent, bool expected)
    {
        var sink = new CapturingSink();
        var collaborators = (AutoTagService.AutoTagServiceCollaborators)RuntimeHelpers.GetUninitializedObject(
            typeof(AutoTagService.AutoTagServiceCollaborators));
        typeof(AutoTagService.AutoTagServiceCollaborators)
            .GetProperty("Notifications", BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(collaborators, sink);
        typeof(AutoTagService.AutoTagServiceCollaborators)
            .GetProperty("Configuration", BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(collaborators, new ConfigurationBuilder().Build());
        var service = new AutoTagService(new TestEnvironment(_root),
            NullLogger<AutoTagService>.Instance, collaborators);
        var job = new AutoTagJob { Id = "completion-job", Status = "completed", RunIntent = runIntent, OkCount = 1 };

        var method = typeof(AutoTagService).GetMethod("NotifyRunFinished",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (ValueTask)method.Invoke(service, [job])!;

        var context = Assert.Single(sink.Contexts);
        Assert.Equal(NotificationKinds.RunCompleted, context.Kind);
        Assert.Equal(expected, context.SuppressGenreRecap);
    }

    private async Task<Harness> BuildEnvironmentAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={Path.Combine(_root, "library.db")};Pooling=False"
            }).Build();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        await ExecuteSqlAsync(configuration, "INSERT INTO library(id,name) VALUES(1,'Test library');");
        await ExecuteSqlAsync(configuration,
            "INSERT INTO folder(id, root_path, display_name, enabled, library_id) VALUES(1, @root, 'Test folder', 1, 1);",
            ("root", _root));

        var environment = new TestEnvironment(_root);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.CreateArtistFolder = true;
        current.CreateAlbumFolder = true;
        settings.SaveSettings(current);

        var profileService = new TaggingProfileService(environment, NullLogger<TaggingProfileService>.Instance);
        var profiles = await profileService.LoadAsync();
        var profile = profiles.FirstOrDefault(static item => item.Id == "enh-batch-profile")
            ?? new TaggingProfile { Id = "enh-batch-profile", Name = "Enh batch Profile", IsDefault = true };
        profile.IsDefault = true;
        profile.AutoTag.Data["tracknameTemplate"] = JsonSerializer.SerializeToElement("%title%");
        if (!profiles.Any(item => item.Id == profile.Id)) profiles.Add(profile);
        await profileService.SaveAsync(profiles);
        await ExecuteSqlAsync(configuration, "UPDATE folder SET auto_tag_profile_id='enh-batch-profile' WHERE id=1;");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IWebHostEnvironment>(environment);
        services.AddSingleton<IHostEnvironment>(environment);
        services.AddSingleton<LibraryRepository>();
        services.AddSingleton<LibraryConfigStore>();
        services.AddSingleton<DownloadQueueRepository>();
        services.AddSingleton(settings);
        services.AddSingleton<LocalLibraryScanner>();
        services.AddSingleton<KnownLibraryFileIngestionService>();
        services.AddSingleton<AudioQualitySignalAnalyzer>();
        services.AddSingleton<PersonalGenreStore>();
        services.AddSingleton<GenreNormalizationProvider>();
        services.AddSingleton<PersonalGenreService>();
        services.AddSingleton<AutoTagMetadataService>();
        services.AddSingleton(new PortedPlatformRegistry([]));
        services.AddSingleton<ShazamRecognitionService>(_ =>
            new ShazamRecognitionService(null!, null!, NullLogger<ShazamRecognitionService>.Instance));
        services.AddSingleton<AutoTagLibraryOrganizer>();
        services.AddSingleton(profileService);
        services.AddSingleton<AutoTagDefaultsStore>();
        services.AddSingleton<AutoTagProfileResolutionService>();
        services.AddSingleton<PlatformAuthService>(_ =>
            new PlatformAuthService(environment, NullLogger<PlatformAuthService>.Instance, new EphemeralDataProtectionProvider()));
        services.AddSingleton(Uninitialized<PlexApiClient>());
        services.AddSingleton(Uninitialized<JellyfinApiClient>());
        services.AddSingleton(Uninitialized<NavidromeApiClient>());
        services.AddSingleton<MediaServerLibraryRefreshService>();
        services.AddSingleton<MediaServerRefreshOutboxService>();
        services.AddSingleton<DuplicateCleanerService>();
        services.AddSingleton(Uninitialized<QuickTagService>());
        services.AddSingleton(Uninitialized<LibraryScanRunner>());
        services.AddSingleton(Uninitialized<QualityScannerService>());
        services.AddSingleton(Uninitialized<LyricsRefreshQueueService>());
        services.AddSingleton(Uninitialized<LibraryArtistImageQueueService>());
        services.AddSingleton(Uninitialized<CoverLibraryMaintenanceService>());
        services.AddSingleton(Uninitialized<ActivitiesRealtimeService>());
        services.AddSingleton<IDeezSpoTagListener>(new DeezSpoTagListener());
        services.AddSingleton(Uninitialized<AutoTagDownloadMoveService>());

        services.AddSingleton<IAutoTagRunner>(sp =>
        {
            var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(
                typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
            void Set(string name, object? value) => typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)
                .GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(collaborators, value);
            Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
            Set("ServiceScopeFactory", sp.GetRequiredService<IServiceScopeFactory>());
            Set("ShazamRecognitionService", sp.GetRequiredService<ShazamRecognitionService>());
            Set("SettingsService", sp.GetRequiredService<DeezSpoTagSettingsService>());
            Set("PlatformRegistry", sp.GetRequiredService<PortedPlatformRegistry>());
            return new LocalAutoTagRunner(collaborators);
        });

        var notificationStore = new NotificationStore(environment, NullLogger<NotificationStore>.Instance);
        var preferences = NotificationPreferences.CreateDefault();
        await notificationStore.SavePreferencesAsync(preferences);
        var notificationService = new NotificationService(
            notificationStore,
            new StaticHttpClientFactory(),
            new SilentListener(),
            NullLogger<NotificationService>.Instance,
            genreStore: new PersonalGenreStore(configuration));
        services.AddSingleton<INotificationSink>(notificationService);
        await notificationService.StartAsync(CancellationToken.None);

        var provider = services.BuildServiceProvider();
        var collaborators = (AutoTagService.AutoTagServiceCollaborators)RuntimeHelpers.GetUninitializedObject(
            typeof(AutoTagService.AutoTagServiceCollaborators));
        void Set(string name, object? value) => typeof(AutoTagService.AutoTagServiceCollaborators)
            .GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(collaborators, value);
        Set("Configuration", configuration);
        Set("ActivityLog", provider.GetRequiredService<LibraryConfigStore>());
        Set("MetadataService", provider.GetRequiredService<AutoTagMetadataService>());
        Set("AutoTagRunner", provider.GetRequiredService<IAutoTagRunner>());
        Set("LibraryOrganizer", provider.GetRequiredService<AutoTagLibraryOrganizer>());
        Set("DownloadMoveService", provider.GetRequiredService<AutoTagDownloadMoveService>());
        Set("QueueRepository", provider.GetRequiredService<DownloadQueueRepository>());
        Set("QuickTagService", provider.GetRequiredService<QuickTagService>());
        Set("PlatformAuthService", provider.GetRequiredService<PlatformAuthService>());
        Set("SettingsService", settings);
        Set("LibraryRepository", provider.GetRequiredService<LibraryRepository>());
        Set("KnownFileIngestionService", provider.GetRequiredService<KnownLibraryFileIngestionService>());
        Set("LibraryScanRunner", provider.GetRequiredService<LibraryScanRunner>());
        Set("QualityScannerService", provider.GetRequiredService<QualityScannerService>());
        Set("DuplicateCleanerService", provider.GetRequiredService<DuplicateCleanerService>());
        Set("LyricsRefreshQueueService", provider.GetRequiredService<LyricsRefreshQueueService>());
        Set("ArtistImageQueueService", provider.GetRequiredService<LibraryArtistImageQueueService>());
        Set("CoverMaintenanceService", provider.GetRequiredService<CoverLibraryMaintenanceService>());
        Set("ProfileResolutionService", provider.GetRequiredService<AutoTagProfileResolutionService>());
        Set("MediaServerRefreshService", provider.GetRequiredService<MediaServerLibraryRefreshService>());
        Set("MediaServerRefreshOutboxService", provider.GetRequiredService<MediaServerRefreshOutboxService>());
        Set("UserPreferencesStore", new UserPreferencesStore(environment, NullLogger<UserPreferencesStore>.Instance));
        Set("ActivitiesRealtime", provider.GetRequiredService<ActivitiesRealtimeService>());
        Set("DownloadEvents", provider.GetRequiredService<IDeezSpoTagListener>());
        Set("Notifications", provider.GetRequiredService<INotificationSink>());

        var service = new AutoTagService(environment, NullLogger<AutoTagService>.Instance, collaborators);
        var completion = new TaskCompletionSource<AutoTagJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<AutoTagJob> handler = finished => completion.TrySetResult(finished);
        service.JobCompleted += handler;
        return new Harness(provider, service, notificationStore, completion, handler);
    }


    [Fact]
    public async Task FindingRecordedBeforeFileProcessingCompletesIsRetainedOnReplay()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:interrupted", "Interrupted Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist E", "Album E"), "01.flac");
        var job = NewJob("interrupt-1");
        var configPath = WriteBatchConfig();

        // Exact state the production recording path creates: finding and paths persisted,
        // but no file checkpoint has completed the batch.
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:interrupted"], [file]);
        var reloaded = LoadJobForTest(environment.Service, job.Id)!;
        Assert.Single(reloaded.EnhancementBatchState.Pending!.FindingSignatures);
        Assert.Single(reloaded.EnhancementBatchState.Pending.OriginalPaths);
        Assert.False(reloaded.EnhancementBatchState.Pending.FileProcessingComplete);

        await ReplayForTest(environment.Service, reloaded, configPath, CancellationToken.None);
        var after = LoadJobForTest(environment.Service, job.Id)!;
        Assert.False(after.EnhancementBatchState.Pending is null);
        Assert.Equal(0, after.EnhancementBatchState.NextBatchIndex);
        Assert.Single(after.EnhancementBatchState.Pending!.FindingSignatures);
        Assert.Empty((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Fact]
    public async Task PartiallyAdvancedCheckpointDoesNotAnnounceIncompleteBatch()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:partial", "Partial Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist F", "Album F"), "01.flac");
        var job = NewJob("interrupt-2");
        var configPath = WriteBatchConfig();
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:partial"], [file]);

        var status = new TaggingStatusWrap
        {
            Status = new TaggingStatus { Status = "tagged", Path = file },
            Platform = "genre-intelligence",
            PlatformIndex = 0,
            PlatformCount = 1,
            FileIndex = 0,
            FileCount = 2,
            BatchNumber = 1,
            BatchCount = 1,
            BatchSize = 2,
            BatchProcessed = 1
        };
        Invoke(environment.Service, "UpdateStatus", job, status, "Enhancement", "config-hash", 0, 1, null);
        Assert.NotNull(job.ResumeCheckpoint);
        Assert.False(job.EnhancementBatchState.Pending!.FileProcessingComplete);

        await ReplayForTest(environment.Service, job, configPath, CancellationToken.None);
        Assert.Single(job.EnhancementBatchState.Pending!.FindingSignatures);
        Assert.Empty((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Fact]
    public async Task CompletedFilePassThenReplayProducesExactlyOneSummary()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:complete", "Complete Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist G", "Album G"), "01.flac");
        var job = NewJob("interrupt-3");
        var configPath = WriteBatchConfig();
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:complete"], [file]);

        var status = new TaggingStatusWrap
        {
            Status = new TaggingStatus { Status = "tagged", Path = file },
            Platform = "genre-intelligence",
            PlatformIndex = 0,
            PlatformCount = 1,
            FileIndex = 1,
            FileCount = 2,
            BatchNumber = 1,
            BatchCount = 1,
            BatchSize = 2,
            BatchProcessed = 2
        };
        Invoke(environment.Service, "UpdateStatus", job, status, "Enhancement", "config-hash", 0, 1, null);
        Assert.True(job.EnhancementBatchState.Pending!.FileProcessingComplete);

        await ReplayForTest(environment.Service, job, configPath, CancellationToken.None);
        for (var i = 0; i < 200 && !(await environment.Notifications.GetAsync()).Any(e =>
                 e.Kind == NotificationKinds.GenreReviewRequired); i++) await Task.Delay(10);
        var entries = (await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired).ToArray();
        Assert.Single(entries, e => e.DedupeKey == "genre_review_required:enhancement:interrupt-3:batch:1/1");
        Assert.Contains("Complete Value", entries.Single().Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaleCheckpointAfterNotificationDoesNotCreateSecondSummary()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:stale", "Stale Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist H", "Album H"), "01.flac");
        var job = NewJob("interrupt-4");
        var configPath = WriteBatchConfig();
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:stale"], [file]);
        SaveJobForTest(environment.Service, job);
        var stale = LoadJobForTest(environment.Service, job.Id)!;
        var status = new TaggingStatusWrap
        {
            Status = new TaggingStatus { Status = "tagged", Path = file },
            Platform = "genre-intelligence",
            PlatformIndex = 0,
            PlatformCount = 1,
            FileIndex = 1,
            FileCount = 1,
            BatchNumber = 1,
            BatchCount = 1,
            BatchSize = 1,
            BatchProcessed = 1
        };
        Invoke(environment.Service, "UpdateStatus", stale, status, "Enhancement", "config-hash", 0, 1, null);
        await ReplayForTest(environment.Service, stale, configPath, CancellationToken.None);

        // Simulate a checkpoint that was not advanced after the notification was accepted.
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:stale"], [file]);
        SaveJobForTest(environment.Service, job);
        var replay = LoadJobForTest(environment.Service, job.Id)!;
        await ReplayForTest(environment.Service, replay, configPath, CancellationToken.None);
        for (var i = 0; i < 100; i++)
        {
            if ((await environment.Notifications.GetAsync()).Count(e =>
                    e.Kind == NotificationKinds.GenreReviewRequired) >= 1) break;
            await Task.Delay(10);
        }

        Assert.Single((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Fact]
    public async Task FindingPersistenceFailureBlocksAdvancementAndRetrySucceedsOnce()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:retry", "Retry Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist I", "Album I"), "01.flac");
        var failing = NewJob("persist-fail/child");

        var thrown = Assert.Throws<TargetInvocationException>(() =>
            RecordFindingsForTest(environment.Service, failing, 1, 1, ["unknown:retry"], [file]));
        Assert.IsType<AutoTagJobPersistenceException>(thrown.InnerException);
        Assert.Null(LoadJobForTest(environment.Service, failing.Id));
        Assert.Null(failing.ResumeCheckpoint);
        Assert.Equal(0, failing.EnhancementBatchState.NextBatchIndex);

        var retry = NewJob("persist-retry");
        var configPath = WriteBatchConfig();
        RecordFindingsForTest(environment.Service, retry, 1, 1, ["unknown:retry"], [file]);
        var status = new TaggingStatusWrap
        {
            Status = new TaggingStatus { Status = "tagged", Path = file },
            Platform = "genre-intelligence",
            PlatformIndex = 0,
            PlatformCount = 1,
            FileIndex = 0,
            FileCount = 1,
            BatchNumber = 1,
            BatchCount = 1,
            BatchSize = 1,
            BatchProcessed = 1
        };
        Invoke(environment.Service, "UpdateStatus", retry, status, "Enhancement", "config-hash", 0, 1, null);
        await ReplayForTest(environment.Service, retry, configPath, CancellationToken.None);
        for (var i = 0; i < 200 && !(await environment.Notifications.GetAsync()).Any(e =>
                 e.Kind == NotificationKinds.GenreReviewRequired); i++) await Task.Delay(10);
        Assert.Single((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Fact]
    public async Task BatchCompletionPersistenceFailurePreventsNotification()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:completion-fail", "Completion Failure Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist J", "Album J"), "01.flac");
        // Start from the state the recording path creates. The path separator in the job id
        // makes SaveJob fail deterministically, so no notification may be produced.
        var job = NewJob("completion-fail/child");
        try { RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:completion-fail"], [file]); }
        catch (TargetInvocationException) { }
        Assert.Single(job.EnhancementBatchState.Pending!.FindingSignatures);
        var configPath = WriteBatchConfig();
        await Assert.ThrowsAsync<AutoTagJobPersistenceException>(() =>
            CompleteBatchForTest(environment.Service, job, configPath,
                new AutoTagCompletedBatch(1, 1, [file]), CancellationToken.None));
        Assert.Empty((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Fact]
    public async Task NonterminalLastFileStatusDoesNotCompleteOrAdvanceBatch()
    {
        var environment = await BuildEnvironmentAsync();
        await SeedFindingAsync(environment, "unknown:nonterminal", "Nonterminal Value");
        var file = CreateAudio(Path.Combine(_root, "Library", "Artist K", "Album K"), "01.flac");
        var job = NewJob("nonterminal-status");
        var configPath = WriteBatchConfig();

        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:nonterminal"], [file]);
        var status = new TaggingStatusWrap
        {
            Status = new TaggingStatus { Status = "tagging", Path = file },
            Platform = "genre-intelligence",
            PlatformIndex = 1,
            PlatformCount = 2,
            FileIndex = 1,
            FileCount = 2,
            BatchNumber = 1,
            BatchCount = 1,
            BatchSize = 2,
            BatchProcessed = 2
        };
        Invoke(environment.Service, "UpdateStatus", job, status, "Enhancement", "hash", 0, 1, null!);

        var reloaded = LoadJobForTest(environment.Service, job.Id)!;
        Assert.False(reloaded.EnhancementBatchState.Pending!.FileProcessingComplete);
        Assert.Null(reloaded.ResumeCheckpoint);

        await ReplayForTest(environment.Service, reloaded, configPath, CancellationToken.None);
        var after = LoadJobForTest(environment.Service, job.Id)!;
        Assert.False(after.EnhancementBatchState.Pending is null);
        Assert.Equal(0, after.EnhancementBatchState.NextBatchIndex);
        Assert.Empty((await environment.Notifications.GetAsync())
            .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
    }

    [Fact]
    public async Task SameJobPersistenceRetryWritesFindingsAfterFailure()
    {
        var environment = await BuildEnvironmentAsync();
        var audio = CreateAudio(Path.Combine(_root, "Library", "Artist L", "Album L"), "01.flac");
        var job = NewJob("same-job-retry");
        var jobPath = Path.Combine(_root, "autotag", "jobs", job.Id + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(jobPath)!);
        // A directory at the target path makes File.Move fail deterministically.
        Directory.CreateDirectory(jobPath);

        var first = Assert.Throws<TargetInvocationException>(() =>
            RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:same-job"], [audio]));
        Assert.IsType<AutoTagJobPersistenceException>(first.InnerException);
        Assert.Null(LoadJobForTest(environment.Service, job.Id));
        Assert.True(job.EnhancementBatchState.Pending!.NeedsPersistence);

        Directory.Delete(jobPath);
        // Same job object, same signatures: the retry must attempt the save again.
        RecordFindingsForTest(environment.Service, job, 1, 1, ["unknown:same-job"], [audio]);
        var persisted = LoadJobForTest(environment.Service, job.Id)!;
        Assert.Equal(["unknown:same-job"], persisted.EnhancementBatchState.Pending!.FindingSignatures);
        Assert.False(job.EnhancementBatchState.Pending!.NeedsPersistence);
    }

    private static async Task SeedFindingAsync(Harness environment, string signature, string rawValue)
    {
        var store = environment.Provider.GetRequiredService<PersonalGenreStore>();
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            signature, rawValue, [], Kind: "unknown", Fields: ["Genre"]));
    }

    private AutoTagJob NewJob(string id) => new()
    {
        Id = id,
        RootPath = _root,
        RunIntent = "enhancement_only",
        SelectedEnhancementFeatures = ["tag-gap-fill"]
    };

    private string WriteBatchConfig()
    {
        var path = Path.Combine(_root, "batch-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { enhancement = new { } }));
        return path;
    }

    private static void SaveJobForTest(AutoTagService service, AutoTagJob job)
        => Invoke(service, "SaveJob", job);

    private static AutoTagJob? LoadJobForTest(AutoTagService service, string id)
        => (AutoTagJob?)Invoke(service, "LoadJob", id);

    private static Task ReplayForTest(AutoTagService service, AutoTagJob job, string configPath, CancellationToken token)
        => (Task)Invoke(service, "ReplayPendingEnhancementBatchAsync", job, configPath, token)!;

    private static object? Invoke(AutoTagService service, string name, params object?[] args)
        => typeof(AutoTagService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, args);

    private static async Task ExecuteSqlAsync(IConfiguration configuration, string sql, params (string, object)[] parameters)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            configuration.GetConnectionString("Library"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static string CreateAudio(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return path;
    }

    private static void SeedGenre(string path, string genre, bool append = false)
    {
        using var file = TagLib.File.Create(path);
        var genres = file.Tag.Genres.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        if (append) genres.Add(genre); else genres = [genre];
        file.Tag.Genres = genres.ToArray();
        var xiph = (TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true);
        xiph.SetField("STYLE", ["Trap"]);
        file.Save();
    }

    private sealed class Harness : IDisposable
    {
        public Harness(ServiceProvider provider, AutoTagService service, NotificationStore notifications,
            TaskCompletionSource<AutoTagJob> completed, Action<AutoTagJob> handler)
        {
            Provider = provider;
            Service = service;
            Notifications = notifications;
            Completed = completed;
            _handler = handler;
        }

        private readonly Action<AutoTagJob> _handler;
        public ServiceProvider Provider { get; }
        public AutoTagService Service { get; }
        public NotificationStore Notifications { get; }
        public TaskCompletionSource<AutoTagJob> Completed { get; }

        public void Dispose()
        {
            Service.JobCompleted -= _handler;
            Provider.Dispose();
        }
    }

    private static Task CompleteBatchForTest(AutoTagService service, AutoTagJob job, string configPath,
        AutoTagCompletedBatch batch, CancellationToken token)
        => (Task)Invoke(service, "RunCoordinatedEnhancementBatchAsync", job, configPath, batch, token)!;

    private static void RecordFindingsForTest(AutoTagService service, AutoTagJob job,
        int batchNumber, int batchCount, IReadOnlyList<string> signatures, IReadOnlyList<string>? files = null)
        => Invoke(service, "RecordEnhancementBatchFindings", job, batchNumber, batchCount, signatures,
            files ?? Array.Empty<string>());

    private sealed class CapturingSink : INotificationSink
    {
        public List<NotificationRaiseContext> Contexts { get; } = [];
        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
        {
            Contexts.Add(context);
            return ValueTask.CompletedTask;
        }

        public ValueTask ResolveAsync(string key, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class StaticHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new DummyHandler());
    }

    private sealed class DummyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    private sealed class SilentListener : IDeezSpoTagListener
    {
        public void Send(string eventName, object? data = null) { }
    }

    private sealed class TestEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public TestEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = root;
            AppDataRoot = root;
        }

        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string? AppDataRoot { get; }
    }

    private static T Uninitialized<T>() where T : class
        => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
