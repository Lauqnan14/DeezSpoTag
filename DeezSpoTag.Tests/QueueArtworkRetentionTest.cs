using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Queue display-artwork regressions for a YouTube Music download that is admitted before its
/// recording is matched. The tests drive the real admission, resolver, SQLite persistence and
/// queue-update event path, plus the Activities UI cover reader through the existing node harness.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class QueueArtworkRetentionTest : IDisposable
{
    private const string VideoUrl = "https://music.youtube.com/watch?v=o1an6N5hMis";
    private const string SongId = "UJGZB2jS-6g";
    private const string CatalogArt = "https://static.qobuz.com/images/covers/yamii-catalog.jpg";
    private const string NewCatalogArt = "https://static.qobuz.com/images/covers/yamii-other-recording.jpg";
    private const string VideoThumbnail = "https://i.ytimg.com/vi/o1an6N5hMis/hqdefault.jpg";

    private readonly string _root = Path.Join(Path.GetTempPath(), "queue-artwork-" + Path.GetRandomFileName());
    private readonly TestConfigRootScope _configScope;
    private readonly DownloadQueueRepository _repository;

    public QueueArtworkRetentionTest()
    {
        Directory.CreateDirectory(_root);
        _configScope = new TestConfigRootScope(_root);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_root, "queue.db")}",
            ["DataDirectory"] = _root
        }).Build();
        _repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
    }

    public void Dispose()
    {
        _configScope.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ValidatedArtworkAtAdmission_SurvivesPreparationAndReachesTheQueueResponse()
    {
        var intent = ValidatedIntent(CatalogArt, "deezer:456");
        var service = CreateService(new EmptyResolver());

        InvokePrepare(service, intent, deferRecordingMatch: true);

        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance).LoadSettings();
        var payload = (EngineQueueItemBase)InvokeBuildVisiblePayload(intent, settings)!;
        Assert.Equal(CatalogArt, payload.DisplayCoverUrl);
        Assert.Equal(string.Empty, payload.Cover);

        // The API response the browser reads normalises the payload before it reaches the card.
        var response = QueuePayloadJsonParser.Parse(JsonSerializer.Serialize(payload));
        typeof(ActivitiesController).GetMethod("NormalizePayloadKeys", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [response]);
        Assert.Equal(CatalogArt, response["cover"]);
        Assert.DoesNotContain(VideoThumbnail, JsonSerializer.Serialize(response));
    }

    [Fact]
    public void UnvalidatedVideoThumbnail_IsRejectedAtAdmission()
    {
        var intent = ValidatedIntent(VideoThumbnail, identityKey: string.Empty);
        intent.TrustPersistedYouTubeSongIdentity = false;
        var service = CreateService(new EmptyResolver());

        InvokePrepare(service, intent, deferRecordingMatch: true);

        Assert.Equal(string.Empty, intent.DisplayCoverUrl);
        Assert.Equal(string.Empty, intent.Cover);
    }

    [Fact]
    public async System.Threading.Tasks.Task MatchingAfterAdmission_UpdatesTheSamePersistedRow()
    {
        var queued = Enqueue(DeezerPayload(string.Empty, string.Empty));
        Assert.NotNull(queued);

        // Matrix replay walks saved IDs only (no fresh candidate artwork); the saved
        // Spotify identity recovers catalogue artwork through the existing lookup.
        var payloadWithSpotify = QueuePreResolutionPayload.ParseOrEmpty(queued!.PayloadJson);
        payloadWithSpotify["SpotifyId"] = "spotify-saved-id";
        queued = queued with { PayloadJson = payloadWithSpotify.ToJsonString() };
        await _repository.UpdatePayloadAsync(queued.QueueUuid, queued.PayloadJson!);
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.ArtworkFallbackEnabled = true;
        settings.ArtworkFallbackOrder = "spotify";
        settingsService.SaveSettings(settings);
        var service = CreateService(new AcceptedDeezerResolver("456", CatalogArt), settingsService);
        Set(service, "_serviceProvider", new ServiceCollection()
            .AddSingleton<ISpotifyArtworkResolver>(new StubSpotifyArtworkResolver(CatalogArt))
            .BuildServiceProvider());
        var resolver = new DownloadIntentQueuedPayloadResolver(service);
        var result = await resolver.ResolveAsync(queued!, System.Threading.CancellationToken.None);
        await _repository.UpdatePayloadAndEngineAsync(
            result.Item.QueueUuid, result.Item.Engine, result.Item.PayloadJson!, System.Threading.CancellationToken.None);

        var stored = await _repository.GetByUuidAsync(queued!.QueueUuid);
        Assert.NotNull(stored);
        Assert.Equal(CatalogArt, ReadCover(stored!.PayloadJson));
        var all = await _repository.GetTasksAsync();
        Assert.Single(all);
        Assert.Equal(queued.QueueUuid, all[0].QueueUuid);

        // Restart: the trusted reconstruction restores the validated display image but never promotes it
        // into the downloaded-file artwork field.
        var rebuilt = RebuildIntent(stored);
        Assert.Equal(CatalogArt, rebuilt.DisplayCoverUrl);
        Assert.Equal("isrc:USYAMII12345|song:UJGZB2jS-6g|track:spotify:spotify-saved-id",
            ReadProp(rebuilt, "DisplayCoverIdentityKey"));
        Assert.Equal(string.Empty, rebuilt.Cover);
    }

    [Fact]
    public async System.Threading.Tasks.Task RetryWithoutCandidateArtwork_PreservesTheValidatedImage()
    {
        var queued = Enqueue(DeezerPayload(CatalogArt, "deezer:456"));
        var service = CreateService(new AcceptedDeezerResolver("456", coverUrl: null));
        var resolver = new DownloadIntentQueuedPayloadResolver(service);

        var result = await resolver.ResolveAsync(queued!, System.Threading.CancellationToken.None);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(result.Item.PayloadJson);

        Assert.Null(result.Error);
        Assert.Equal(CatalogArt, payload["DisplayCoverUrl"]?.ToString());
        Assert.Equal("deezer:456", payload["DisplayCoverIdentityKey"]?.ToString());
    }

    [Fact]
    public async System.Threading.Tasks.Task DifferentValidatedRecording_DoesNotReuseThePreviousImage()
    {
        // Under the identity matrix the recording can only change during admission
        // matching (queued replay walks saved IDs only), so drive the admission path:
        // the validated candidate for a different recording replaces the previous image.
        var intent = ValidatedIntent(CatalogArt, "isrc:USYAMII12345|track:deezer:456");
        SetProp(intent, "DeezerId", "456");
        var service = CreateService(new AcceptedDeezerResolver("789", NewCatalogArt, isrc: "USOTHER12345"));

        InvokePrepare(service, intent, deferRecordingMatch: false);

        Assert.Equal(NewCatalogArt, intent.DisplayCoverUrl);
    }

    [Fact]
    public async System.Threading.Tasks.Task DifferentValidatedRecordingWithoutArtwork_DropsTheStaleImage()
    {
        // Admission matching (see DifferentValidatedRecording_DoesNotReuseThePreviousImage):
        // a different validated recording with no artwork of its own drops the stale image.
        var intent = ValidatedIntent(CatalogArt, "isrc:USYAMII12345|track:deezer:456");
        SetProp(intent, "DeezerId", "456");
        var service = CreateService(new AcceptedDeezerResolver("789", coverUrl: null, isrc: "USOTHER12345"));

        InvokePrepare(service, intent, deferRecordingMatch: false);

        Assert.Equal(string.Empty, intent.DisplayCoverUrl);
        Assert.Equal(string.Empty, ReadProp(intent, "DisplayCoverIdentityKey"));
    }

    [Fact]
    public async System.Threading.Tasks.Task MatchingEmptyResult_PreservesTheValidatedImage()
    {
        var queued = Enqueue(DeezerPayload(CatalogArt, "deezer:456"));
        var service = CreateService(new EmptyResolver());
        var resolver = new DownloadIntentQueuedPayloadResolver(service);

        var result = await resolver.ResolveAsync(queued!, System.Threading.CancellationToken.None);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(result.Item.PayloadJson);

        Assert.Equal(CatalogArt, payload["DisplayCoverUrl"]?.ToString());
    }

    [Fact]
    public async System.Threading.Tasks.Task QueueUpdateEvent_CarriesArtworkOnlyAfterItIsPersisted()
    {
        var queued = Enqueue(DeezerPayload(string.Empty, string.Empty));
        var events = new List<(string Name, object? Data)>();
        var listener = new DeezSpoTagListener((name, data) =>
        {
            events.Add((name, data));
            if (name == "updateQueue")
            {
                // Persistence must already have landed when the browser is told to repaint.
                var persisted = _repository.GetByUuidAsync(queued!.QueueUuid).GetAwaiter().GetResult();
                Assert.NotNull(persisted);
                Assert.Equal(CatalogArt, ReadCover(persisted!.PayloadJson));
            }
        });
        var resolver = new ArtworkInjectingResolver(CatalogArt);
        using var services = new ServiceCollection()
            .AddSingleton<IQueuedDownloadPayloadResolver>(resolver)
            .BuildServiceProvider();
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var retry = new DownloadRetryScheduler(_repository, settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var app = new DeezSpoTagApp(NullLogger<DeezSpoTagApp>.Instance,
            new DeezSpoTagApp.Dependencies(settings, listener, retry, _repository, new DownloadCancellationRegistry(), null!), services);

        await app.ProcessQueueItemAsync(queued!);

        var artworkEvent = Assert.Single(events.Where(entry => entry.Name == "updateQueue"
            && ReadEventCover(entry.Data) == CatalogArt));
        Assert.Equal(queued.QueueUuid, ReadEventUuid(artworkEvent.Data));
        var rows = await _repository.GetTasksAsync();
        Assert.Single(rows);
    }

    [Fact]
    public void QueueEventPayload_IncludesValidatedDisplayArtworkWithoutPromotingItToFileArtwork()
    {
        var payload = DeezerPayload(CatalogArt, "deezer:456");
        payload.Cover = "https://files.test/tagging.jpg";
        var eventPayload = payload.ToQueuePayload();
        Assert.Equal(CatalogArt, ReadCoverFromDictionary(eventPayload));
        Assert.Equal("https://files.test/tagging.jpg", eventPayload["cover"]);
        Assert.Equal(CatalogArt, payload.DisplayCoverUrl);
        Assert.Equal("https://files.test/tagging.jpg", payload.Cover);
    }

    [Fact]
    public async System.Threading.Tasks.Task FallbackEngineChange_KeepsTheRecordingsValidatedImage()
    {
        var payload = DeezerPayload(CatalogArt, "deezer:456");
        payload.Engine = "tidal";
        payload.FallbackPlan = [new FallbackPlanStep("step-0", "tidal", "LOSSLESS", [], "direct_url")];
        var queued = Enqueue(payload);
        var service = CreateService(new CrossEngineSameRecordingResolver());
        var resolver = new DownloadIntentQueuedPayloadResolver(service);

        var result = await resolver.ResolveAsync(queued!, System.Threading.CancellationToken.None);
        var updated = QueuePreResolutionPayload.ParseOrEmpty(result.Item.PayloadJson);

        Assert.Null(result.Error);
        Assert.Equal("tidal", result.Item.Engine);
        Assert.Equal(CatalogArt, updated["DisplayCoverUrl"]?.ToString());
    }

    [Fact]
    public async System.Threading.Tasks.Task ConcurrentStatusAndArtworkUpdates_KeepBothStates()
    {
        var queued = Enqueue(DeezerPayload(string.Empty, string.Empty));
        var artworkPayload = DeezerPayload(CatalogArt, "deezer:456");

        var status = _repository.UpdateStatusAsync(queued!.QueueUuid, "running");
        var artwork = _repository.UpdatePayloadAndEngineAsync(
            queued.QueueUuid, "deezer", JsonSerializer.Serialize(artworkPayload));
        await System.Threading.Tasks.Task.WhenAll(status, artwork);

        var stored = await _repository.GetByUuidAsync(queued.QueueUuid);
        Assert.Equal("running", stored!.Status);
        Assert.Equal(CatalogArt, ReadCover(stored.PayloadJson));
    }

    [Fact]
    public async System.Threading.Tasks.Task CompletionAndRestart_RetainTheValidatedArtwork()
    {
        var queued = Enqueue(DeezerPayload(CatalogArt, "deezer:456"));
        await _repository.UpdateStatusAsync(queued!.QueueUuid, "completed");

        var stored = await _repository.GetByUuidAsync(queued.QueueUuid);
        Assert.Equal("completed", stored!.Status);
        Assert.Equal(CatalogArt, ReadCover(stored.PayloadJson));
        Assert.Equal(CatalogArt, RebuildIntent(stored).DisplayCoverUrl);
    }

    [Fact]
    public async System.Threading.Tasks.Task SameRecordingOnADifferentPlatform_KeepsTheValidatedImage()
    {
        var queued = Enqueue(DeezerPayload(CatalogArt, "isrc:USYAMII12345|track:deezer:456"));
        var service = CreateService(new AppleSameIsrcResolver());
        var resolver = new DownloadIntentQueuedPayloadResolver(service);

        var result = await resolver.ResolveAsync(queued!, System.Threading.CancellationToken.None);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(result.Item.PayloadJson);

        Assert.Null(result.Error);
        Assert.Equal(CatalogArt, payload["DisplayCoverUrl"]?.ToString());
    }

    [Fact]
    public async System.Threading.Tasks.Task SavedIdentityWithoutCandidateArtwork_UsesExistingCatalogArtworkLookup()
    {
        var queued = Enqueue(DeezerPayload(string.Empty, string.Empty));
        var payload = QueuePreResolutionPayload.ParseOrEmpty(queued!.PayloadJson);
        payload["SpotifyId"] = "spotify-saved-id";
        queued = queued with { PayloadJson = payload.ToJsonString() };
        await _repository.UpdatePayloadAsync(queued.QueueUuid, queued.PayloadJson!);

        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.ArtworkFallbackEnabled = true;
        settings.ArtworkFallbackOrder = "spotify";
        settingsService.SaveSettings(settings);
        var service = CreateService(new AcceptedDeezerResolver("456", coverUrl: null), settingsService);
        Set(service, "_serviceProvider", new ServiceCollection()
            .AddSingleton<ISpotifyArtworkResolver>(new StubSpotifyArtworkResolver(CatalogArt))
            .BuildServiceProvider());
        var resolver = new DownloadIntentQueuedPayloadResolver(service);

        var result = await resolver.ResolveAsync(queued, System.Threading.CancellationToken.None);
        var updated = QueuePreResolutionPayload.ParseOrEmpty(result.Item.PayloadJson);

        Assert.Equal(CatalogArt, updated["DisplayCoverUrl"]?.ToString());
    }

    [Fact]
    public async System.Threading.Tasks.Task InvalidatedArtwork_PublishesAnExplicitSignalAfterPersistence()
    {
        var queued = Enqueue(DeezerPayload(string.Empty, string.Empty));
        var events = new List<(string Name, object? Data)>();
        var listener = new DeezSpoTagListener((name, data) => events.Add((name, data)));
        var resolver = new ArtworkInjectingResolver(string.Empty, invalidated: true);
        using var services = new ServiceCollection()
            .AddSingleton<IQueuedDownloadPayloadResolver>(resolver)
            .BuildServiceProvider();
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var retry = new DownloadRetryScheduler(_repository, settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        var app = new DeezSpoTagApp(NullLogger<DeezSpoTagApp>.Instance,
            new DeezSpoTagApp.Dependencies(settings, listener, retry, _repository, new DownloadCancellationRegistry(), null!), services);

        await app.ProcessQueueItemAsync(queued!);

        var invalidation = Assert.Single(events.Where(entry => entry.Name == "updateQueue"
            && ReadEventInvalidation(entry.Data)));
        Assert.Equal(queued.QueueUuid, ReadEventUuid(invalidation.Data));
    }

    [Fact]
    public async System.Threading.Tasks.Task BrowserRealtimeUpdate_ClearsStaleThumbnailOnlyOnInvalidation()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Activities/Index.cshtml','utf8');
            const extract=(name)=>{const i=source.indexOf(name);assert(i>=0,name);return source.slice(i,source.indexOf('\n}',i)+2);};
            const context={console,setTimeout:()=>0,clearTimeout:()=>{}};vm.createContext(context);
            vm.runInContext(extract('function getCoverFromPayload(item)'),context);
            // applyQueueRealtimeUpdate classifies outcomes with the real view helper; load it
            // instead of stubbing so a changed outcome contract breaks this regression.
            vm.runInContext(extract('function isQueueDisplayOutcome(value)'),context);
            vm.runInContext(extract('function syncQueueTaskActionFlags(task)'),context);
            // Load the real generation parser too: applyQueueRealtimeUpdate
            // calls it directly, and a sandbox stub assigned after context
            // creation is not a reliable global for the extracted function.
            vm.runInContext(extract('function parseQueueProgressGeneration(value)'),context);
            const tasks=[{taskId:'uuid-1',cover:'https://old.test/cover.jpg',status:'queued',progress:0,downloaded:0,failed:0}];
            const noop=()=>{};const falseFn=()=>false;const zeroFn=()=>0;const emptyFn=()=>({});
            Object.assign(context,{
              tasks,normalizeQueueEventUuid:(p)=>p&&(p.uuid||p.id||''),
              updateTaskPrefetchStatus:falseFn,scheduleRenderTasks:noop,mapStatus:(s)=>s||'',
              scheduleQueueHydrationRefresh:noop,parseQueueRealtimeProgressValue:(v)=>Number.isFinite(Number(v))?Number(v):null,
              resolveMergedQueueStatus:(s,t)=>s||t,resetQueueProgressCache:noop,clearTaskPrefetchStatus:noop,
              normalizeQueueProgressPercent:(v)=>v,resolveQueueItemTitle:()=>'',resolveQueueItemArtist:()=>'',
              resolveQueueDisplayEngine:()=>'',normalizeEngine:(v)=>v,readQueueItemText:()=>'',
              resolveQueueRawQuality:()=>'',mapBitrate:()=>'',resolveVideoBadges:()=>[],
              areSameBadgeSet:()=>false,normalizeQueueCounter:(v)=>v||0,getLyricsArtifactRevision:zeroFn,
              getLyricsBadgesFromRealtimeUpdate:()=>null,resolveArtworkBadgesForQueueItem:()=>[],
              setTaskActivity:noop,hasActivePrefetchStatus:falseFn,clearTaskActivity:noop,
              taskNeedsMetadataHydration:falseFn,refreshQueueViewState:noop
            });
            vm.runInContext(extract('function applyQueueRealtimeUpdate(payload)'),context);

            context.applyQueueRealtimeUpdate({uuid:'uuid-1',displayCoverUrl:''});
            assert.equal(tasks[0].cover,'https://old.test/cover.jpg','empty artwork with no invalidation keeps the row');
            context.applyQueueRealtimeUpdate({uuid:'uuid-1',displayCoverInvalidated:true});
            assert.equal(tasks[0].cover,'','explicit invalidation clears the stale row');
            assert.equal(tasks.length,1,'the same row is updated, not duplicated');
            tasks[0].cover='https://old.test/cover.jpg';
            context.applyQueueRealtimeUpdate({uuid:'uuid-1',displayCoverInvalidated:true,displayCoverUrl:'https://new.test/cover.jpg'});
            assert.equal(tasks[0].cover,'https://new.test/cover.jpg','a new validated image replaces the stale one');
            """;
        await RunNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task ActivitiesCoverReader_UsesValidatedQueueArtAndKeepsFileArtworkAuthoritative()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Activities/Index.cshtml','utf8');
            const start=source.indexOf('function getCoverFromPayload(item)');assert(start>=0);
            const fn=source.slice(start,source.indexOf('\n}',start)+2);
            const context={console};vm.createContext(context);vm.runInContext(fn,context);
            assert.equal(context.getCoverFromPayload({displayCoverUrl:'https://catalog.test/queue.jpg'}),'https://catalog.test/queue.jpg');
            assert.equal(context.getCoverFromPayload({DisplayCoverUrl:'https://catalog.test/queue.jpg'}),'https://catalog.test/queue.jpg');
            assert.equal(context.getCoverFromPayload({cover:'https://files.test/tagging.jpg',displayCoverUrl:'https://catalog.test/queue.jpg'}),'https://files.test/tagging.jpg');
            assert.equal(context.getCoverFromPayload({thumbnail:'https://i.ytimg.com/vi/x/hqdefault.jpg',displayCoverUrl:'https://catalog.test/queue.jpg'}),'https://catalog.test/queue.jpg');
            assert.match(source.slice(source.indexOf('function applyQueueRealtimeUpdate(payload)'), source.indexOf('function applyQueueRealtimeUpdate(payload)')+4000), /getCoverFromPayload\(update\)/);
            """;
        await RunNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task SharedPreparation_RetainsAdmittedDisplayArtwork()
    {
        var payload = new JsonObject
        {
            ["Id"] = "artwork-shared-prep",
            ["Engine"] = "qobuz",
            ["SourceService"] = "deezer",
            ["SourceUrl"] = "https://www.deezer.com/track/456",
            ["Title"] = "Yamii",
            ["Artist"] = "Maandy",
            ["Album"] = "Write",
            ["Isrc"] = "USYAMII12345",
            ["DurationSeconds"] = 159,
            ["DisplayCoverUrl"] = CatalogArt,
            ["TidalId"] = "557456519",
            ["RecordingRevision"] = "rev-art",
            ["ResolutionStatus"] = "pending",
            ["FallbackPlan"] = new JsonArray(
                new JsonObject
                {
                    ["StepId"] = "step-0", ["Engine"] = "qobuz", ["Quality"] = "7",
                    ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "isrc"
                },
                new JsonObject
                {
                    ["StepId"] = "step-1", ["Engine"] = "tidal", ["Quality"] = "LOSSLESS",
                    ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "mapped_url"
                })
        };
        await _repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: "artwork-shared-prep", Engine: "qobuz", ArtistName: "Maandy",
            TrackTitle: "Yamii", Isrc: "USYAMII12345", DeezerTrackId: "456",
            DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
            AppleAlbumId: null, AppleArtistId: null, DurationMs: 159000,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            ContentType: "stereo", Status: "queued", PayloadJson: payload.ToJsonString(),
            Progress: 0, Downloaded: 0, Failed: 0, Error: null,
            CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow),
            skipDuplicateCheck: true, System.Threading.CancellationToken.None);

        var stored = (await _repository.GetByUuidAsync("artwork-shared-prep"))!;
        var service = CreateService(new EmptyResolver());
        Set(service, "_queueRepository", _repository);
        Set(service, "_preparationCoordinator", new QobuzPreparationWithoutArtwork());
        var result = await new DownloadIntentQueuedPayloadResolver(service)
            .ResolveAsync(stored, System.Threading.CancellationToken.None);
        await _repository.UpdatePayloadAndEngineAsync(
            result.Item.QueueUuid, result.Item.Engine, result.Item.PayloadJson!,
            System.Threading.CancellationToken.None);

        var storedAfter = await _repository.GetByUuidAsync("artwork-shared-prep");
        Assert.NotNull(storedAfter);
        // The shared flight returns catalogue identity, not presentation artwork: the
        // admitted validated image must survive preparation and dispatch.
        Assert.Equal(CatalogArt, ReadCover(storedAfter!.PayloadJson));
    }

    private sealed class QobuzPreparationWithoutArtwork : IQueueIdentityPreparationCoordinator
    {
        public void Wake()
        {
        }

        public System.Threading.Tasks.Task<TrackIdentityResolution?> PrepareAsync(
            TrackIdentityResolutionRequest request,
            string recordingRevision,
            System.Threading.CancellationToken callerToken)
            => System.Threading.Tasks.Task.FromResult<TrackIdentityResolution?>(
                TrackIdentityResolution.Empty(request) with
                {
                    QobuzId = "74444082",
                    QobuzUrl = "https://play.qobuz.com/track/74444082",
                    Candidates =
                    [
                        new PlatformIdentityCandidate(
                            "qobuz", "74444082", "https://play.qobuz.com/track/74444082", "central", true)
                    ]
                });
    }

    private static DownloadIntent ValidatedIntent(string cover, string identityKey)
    {
        var intent = new DownloadIntent
        {
            SourceService = "ytmusic",
            SourceUrl = VideoUrl,
            Title = "Yamii",
            Artist = "Maandy",
            Album = "Write",
            Isrc = "USYAMII12345",
            DurationMs = 159000,
            DestinationFolderId = 17,
            OriginalYouTubeMusicId = "o1an6N5hMis",
            ResolvedYouTubeSongId = SongId,
            ResolvedYouTubeSongUrl = "https://music.youtube.com/watch?v=" + SongId,
            DisplayCoverUrl = cover,
            TrustPersistedYouTubeSongIdentity = true
        };
        SetProp(intent, "DisplayCoverIdentityKey", identityKey);
        return intent;
    }

    private static DeezerQueueItem DeezerPayload(string cover, string identityKey)
    {
        var payload = new DeezerQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Engine = "deezer",
            SourceService = "ytmusic",
            SourceUrl = VideoUrl,
            Title = "Yamii",
            Artist = "Maandy",
            Album = "Write",
            Isrc = "USYAMII12345",
            DeezerId = "456",
            DisplayCoverUrl = cover,
            YouTubeMusicId = SongId,
            ResolvedYouTubeSongId = SongId,
            OriginalYouTubeMusicId = "o1an6N5hMis",
            ContentType = "stereo",
            Quality = "9",
            AutoIndex = 0,
            DurationSeconds = 159,
            FallbackPlan = [new FallbackPlanStep("step-0", "deezer", "9", [], "direct_url")]
        };
        SetProp(payload, "DisplayCoverIdentityKey", identityKey);
        return payload;
    }

    private static void SetProp(object target, string name, object? value)
        => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private static string? ReadProp(object target, string name)
        => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?
            .GetValue(target) as string;

    private DownloadQueueItem Enqueue(DeezerQueueItem payload)
    {
        _repository.EnqueueAsync(new DownloadQueueItem(
            Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
            TrackTitle: payload.Title, Isrc: payload.Isrc, DeezerTrackId: payload.DeezerId,
            DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
            AppleAlbumId: null, AppleArtistId: null, DurationMs: 159000,
            DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            Status: "queued", PayloadJson: JsonSerializer.Serialize(payload), Progress: 0,
            Downloaded: 0, Failed: 0, Error: null, CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow)).GetAwaiter().GetResult();
        return _repository.GetByUuidAsync(payload.Id).GetAwaiter().GetResult()!;
    }

    private static DownloadIntent RebuildIntent(DownloadQueueItem stored)
        => (DownloadIntent)typeof(DownloadIntentService)
            .GetMethod("BuildIntentFromQueueItem", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [stored])!;

    private static string? ReadCover(string? payloadJson)
    {
        var payload = QueuePayloadJsonParser.Parse(payloadJson);
        return QueuePayloadJsonParser.ReadCoverUrl(payload, "displayCoverUrl", "DisplayCoverUrl");
    }

    private static string? ReadCoverFromDictionary(Dictionary<string, object> payload)
        => QueuePayloadJsonParser.ReadCoverUrl(payload, "displayCoverUrl", "DisplayCoverUrl");

    private static string ReadEventUuid(object? data)
    {
        var json = JsonSerializer.Serialize(data);
        using var document = JsonDocument.Parse(json);
        foreach (var key in new[] { "uuid", "id" })
        {
            if (document.RootElement.TryGetProperty(key, out var value))
            {
                return value.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static string ReadEventCover(object? data)
    {
        var json = JsonSerializer.Serialize(data);
        using var document = JsonDocument.Parse(json);
        foreach (var key in new[] { "displayCoverUrl", "DisplayCoverUrl", "cover" })
        {
            if (document.RootElement.TryGetProperty(key, out var value))
            {
                return value.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static bool ReadEventInvalidation(object? data)
    {
        var json = JsonSerializer.Serialize(data);
        using var document = JsonDocument.Parse(json);
        foreach (var key in new[] { "displayCoverInvalidated", "DisplayCoverInvalidated" })
        {
            if (document.RootElement.TryGetProperty(key, out var value))
            {
                return value.ValueKind == JsonValueKind.True;
            }
        }

        return false;
    }

    private static DownloadIntentService CreateService(ITrackIdentityResolver resolver,
        DeezSpoTagSettingsService? settingsService = null)
    {
        var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        Set(service, "_settingsService", settingsService ?? new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance));
        Set(service, "_trackIdentityResolver", resolver);
        Set(service, "_logger", NullLogger<DownloadIntentService>.Instance);
        return service;
    }

    private static void Set(object target, string field, object value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void InvokePrepare(DownloadIntentService service, DownloadIntent intent, bool deferRecordingMatch)
    {
        var method = typeof(DownloadIntentService).GetMethod("PrepareEnqueueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((System.Threading.Tasks.Task)method.Invoke(service,
            new object?[] { intent, true, System.Threading.CancellationToken.None, null, deferRecordingMatch })!)
            .GetAwaiter().GetResult();
    }

    private static object? InvokeBuildVisiblePayload(DownloadIntent intent, DeezSpoTagSettings settings)
        => typeof(DownloadIntentService)
            .GetMethod("BuildVisiblePreResolutionPayload", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, settings, "deezer", "9", null, null]);

    private sealed class EmptyResolver : ITrackIdentityResolver
    {
        public System.Threading.Tasks.Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request, System.Threading.CancellationToken token)
            => System.Threading.Tasks.Task.FromResult(TrackIdentityResolution.Empty(request));
    }

    private sealed class AcceptedDeezerResolver(string deezerId, string? coverUrl, string? isrc = null) : ITrackIdentityResolver
    {
        public System.Threading.Tasks.Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request, System.Threading.CancellationToken token)
        {
            var url = "https://www.deezer.com/track/" + deezerId;
            return System.Threading.Tasks.Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                DeezerId = deezerId,
                DeezerUrl = url,
                Isrc = isrc ?? request.Isrc,
                Candidates =
                [
                    new PlatformIdentityCandidate("deezer", deezerId, url, "deezer-native", true,
                        CoverUrl: coverUrl)
                ]
            });
        }
    }

    private sealed class AppleSameIsrcResolver : ITrackIdentityResolver
    {
        public System.Threading.Tasks.Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request, System.Threading.CancellationToken token)
        {
            const string url = "https://music.apple.com/us/album/write/123?i=456";
            return System.Threading.Tasks.Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                AppleId = "apple-456",
                AppleUrl = url,
                Isrc = request.Isrc,
                Candidates =
                [
                    new PlatformIdentityCandidate("apple", "apple-456", url, "apple-catalog", true)
                ]
            });
        }
    }

    private sealed class StubSpotifyArtworkResolver(string cover) : ISpotifyArtworkResolver
    {
        public System.Threading.Tasks.Task<string?> ResolveAlbumCoverUrlAsync(string? spotifyTrackId,
            System.Threading.CancellationToken cancellationToken, string? requestedAlbumTitle = null,
            bool rejectCompilationAlbumCandidate = false)
            => System.Threading.Tasks.Task.FromResult<string?>(cover);

        public System.Threading.Tasks.Task<string?> ResolveArtistImageUrlAsync(string? spotifyTrackId,
            System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult<string?>(null);

        public System.Threading.Tasks.Task<string?> ResolveArtistImageByArtistIdAsync(string? spotifyArtistId,
            System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult<string?>(null);

        public System.Threading.Tasks.Task<string?> ResolveArtistImageByNameAsync(string? artistName,
            System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult<string?>(null);
    }

    private sealed class CrossEngineSameRecordingResolver : ITrackIdentityResolver
    {
        public System.Threading.Tasks.Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request, System.Threading.CancellationToken token)
        {
            var deezerUrl = "https://www.deezer.com/track/456";
            var tidalUrl = "https://listen.tidal.com/track/999";
            return System.Threading.Tasks.Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                DeezerId = "456",
                DeezerUrl = deezerUrl,
                TidalId = "999",
                TidalUrl = tidalUrl,
                Isrc = request.Isrc,
                Candidates =
                [
                    new PlatformIdentityCandidate("deezer", "456", deezerUrl, "deezer-native", true),
                    new PlatformIdentityCandidate("tidal", "999", tidalUrl, "tidal-native", true)
                ]
            });
        }
    }

    private sealed class ArtworkInjectingResolver(string cover, bool invalidated = false) : IQueuedDownloadPayloadResolver
    {
        public System.Threading.Tasks.Task<QueuedDownloadPayloadResolution> ResolveAsync(
            DownloadQueueItem item, System.Threading.CancellationToken cancellationToken)
        {
            var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
            payload["DisplayCoverUrl"] = cover;
            payload["DisplayCoverIdentityKey"] = "deezer:456";
            payload["DisplayCoverInvalidated"] = invalidated;
            payload["ResolutionStatus"] = QueuePreResolutionPayload.Resolved;
            payload["ResolvedSourceUrl"] = "https://www.deezer.com/track/456";
            return System.Threading.Tasks.Task.FromResult(new QueuedDownloadPayloadResolution(
                item with { PayloadJson = payload.ToJsonString(), Status = "queued" }, null));
        }
    }

    private static async System.Threading.Tasks.Task RunNodeAsync(string script)
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new("node")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = RepoRoot,
                UseShellExecute = false
            }
        };
        Assert.True(process.Start());
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await error + await output);
    }

    private static readonly string RepoRoot = ResolveRepoRoot();

    private static string ResolveRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not resolve repository root.");
    }
}
