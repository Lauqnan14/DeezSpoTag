using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class RecommendationCacheServingTest : IAsyncLifetime
{
    public RecommendationCacheServingTest(Xunit.Abstractions.ITestOutputHelper? output = null) => Output = output ?? new DiscardingOutput();
    private Xunit.Abstractions.ITestOutputHelper Output { get; }

    private sealed class DiscardingOutput : Xunit.Abstractions.ITestOutputHelper
    {
        public void WriteLine(string message) { }
        public void WriteLine(string format, params object[] args) { }
    }
    [Fact]
    public async Task InterruptedDailyRefillRetainsThePublishedSlotMapForRestart()
    {
        var clock = new ArtworkClock();
        var day = DateOnly.FromDateTime(clock.GetUtcNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var published = Enumerable.Range(1, 60).Select(n => n.ToString()).Reverse().ToArray();
        var diagnostics = new DailyRecommendationDiagnosticsDto(0, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), 0, 0,
            InitialSelectionPublished: true, PublishedTrackIds: published);
        // All candidates have become ineligible and no replacement seeds are available yet.
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id, $"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(), Tracks = Array.Empty<RecommendationTrackDto>(),
                TrackCount = 60, Allocations = new Dictionary<string, int> { ["deezer"] = 60 }, Status = "partial", Diagnostics = diagnostics }),
            0, null, null, true);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var scope = typeof(LibraryRecommendationService).GetMethod("BuildScope", flags)!.Invoke(null, new object[] { Folder.LibraryId!.Value, Folder });
        var build = typeof(LibraryRecommendationService).GetMethod("BuildDailyPoolAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)build.Invoke(Service(clock), new object?[] { scope, day, null, System.Threading.CancellationToken.None, null, false, false, null })!;
        var saved = await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id + $":day:{day:yyyyMMdd}");
        using var document = JsonDocument.Parse(saved!.CandidatesJson);
        Assert.Equal(published, document.RootElement.GetProperty("Diagnostics").GetProperty("PublishedTrackIds").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task BrowsingReloadAndCacheMaintenancePreservePublishedDailySlots()
    {
        var clock = new ArtworkClock();
        var day = DateOnly.FromDateTime(clock.GetUtcNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var rows = Enumerable.Range(1, 90).Select(n => new RecommendationTrackDto(n.ToString(), "Song " + n, 180, "", n,
            new("artist" + n, "Artist " + n), new("album", "Album", ""), RecommendationOrigin: "deezer")).ToArray();
        var published = rows.Take(60).Select(track => track.Id).Reverse().ToArray();
        async Task SaveAsync(IEnumerable<RecommendationTrackDto> tracks)
        {
            var payload = JsonSerializer.Serialize(new { GeneratedAtUtc = clock.GetUtcNow(), Tracks = tracks, SeedScopeKey = id,
                TrackCount = 60, Allocations = new Dictionary<string, int> { ["deezer"] = 60 }, Status = "ready",
                AiFilterMode = DailyRecommendationAiFilterMode.Allow,
                Diagnostics = new DailyRecommendationDiagnosticsDto(30, new Dictionary<string, int>(), new Dictionary<string, int>(),
                    new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), 60, 30,
                    InitialSelectionPublished: true, PublishedTrackIds: published) });
            await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id,
                $"v1:{day:yyyyMMdd}", payload, 0, null, null, true);
        }
        await SaveAsync(rows);
        var first = await Service(clock).GetRecommendationsAsync(Folder.LibraryId!.Value, id, Folder.Id);
        Assert.Equal(published, first!.Tracks.Select(track => track.Id));
        await SaveAsync(rows.Reverse());
        var reloaded = await Service(clock).GetRecommendationsAsync(Folder.LibraryId.Value, id, Folder.Id);
        Assert.Equal(published, reloaded!.Tracks.Select(track => track.Id));
        // Published selections are frozen: a rejection written behind the service's back never
        // rewrites them during daytime reads.
        await Repository.AddRecommendationRejectionAsync(new(Folder.LibraryId.Value, Folder.Id, id, published[7], null, null, null));
        var frozen = await Service(clock).GetRecommendationsAsync(Folder.LibraryId.Value, id, Folder.Id);
        Assert.Equal(published, frozen!.Tracks.Select(track => track.Id));
        Assert.Equal(60, frozen.Tracks.Count);
        // Only an explicit manual rejection deliberately alters the day's selection. This legacy
        // pool still holds replacement rows, so the frozen rewrite keeps all 60 tracks complete.
        var replaced = await Service(clock).RejectRecommendationTrackAsync(
            new(Folder.LibraryId.Value, Folder.Id, id, published[7], null, "Song " + published[7], "Artist " + published[7]))!;
        Assert.NotNull(replaced);
        Assert.Equal("ready", replaced.Status);
        Assert.Equal(60, replaced.Tracks.Count);
        Assert.DoesNotContain(replaced.Tracks, track => track.Id == published[7]);
        for (var index = 0; index < 60; index++)
            if (index != 7) Assert.Equal(published[index], replaced.Tracks[index].Id);
        var stored = await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id);
        using var document = JsonDocument.Parse(stored!.CandidatesJson);
        Assert.DoesNotContain(document.RootElement.GetProperty("Tracks").EnumerateArray(),
            track => track.GetProperty("Id").GetString() == published[7]);
    }

    [Theory]
    [InlineData(DailyRecommendationAiFilterMode.Allow, 20, false)]
    [InlineData(DailyRecommendationAiFilterMode.BlockAiArtistsAndFullyGenerated, 20, false)]
    [InlineData(DailyRecommendationAiFilterMode.Strict, 20, false)]
    [InlineData(DailyRecommendationAiFilterMode.Allow, 20, true)]
    [InlineData(DailyRecommendationAiFilterMode.BlockAiArtistsAndFullyGenerated, 20, true)]
    [InlineData(DailyRecommendationAiFilterMode.Strict, 20, true)]
    public async Task DailyPreparationChecksLibraryProviderIdentitiesAndSavedDisplayServesTheFrozenSelection(DailyRecommendationAiFilterMode mode, int expected, bool sameIsrc)
    {
        using var configScope = new TestConfigRootScope(_root);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var value = settings.LoadSettings();
        value.DailyRecommendations = new() { TrackCount = 20, ShazamEnabled = false, ShazamTrackCount = 0, DeezerEnabled = false, DeezerTrackCount = 0,
            SpotifyEnabled = false, SpotifyTrackCount = 0, TidalEnabled = true, TidalTrackCount = 20, AiFilterMode = mode };
        settings.SaveSettings(value);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO artist(id,name) VALUES(1,'Richie Spice');
            INSERT INTO album(id,artist_id,title) VALUES(1,1,'Local album');
            INSERT INTO track(id,album_id,title,tag_isrc,duration_ms) VALUES(1,1,'Grooving My Girl',@isrc,229493);
            INSERT INTO audio_file(id,path,folder_id) VALUES(1,'/fixture/Grooving My Girl.flac',@folder);
            INSERT INTO track_local(track_id,audio_file_id) VALUES(1,1);
            INSERT INTO track_source(track_id,source,source_id) VALUES(1,'tidal',@tidalId);
            """;
        command.Parameters.AddWithValue("folder", Folder.Id);
        command.Parameters.AddWithValue("isrc", sameIsrc ? "USVPR0713125" : "OTHER-RELEASE");
        command.Parameters.AddWithValue("tidalId", sameIsrc ? "different-source-id" : "2487938");
        await command.ExecuteNonQueryAsync();
        var clock = new ArtworkClock();
        var day = DateOnly.FromDateTime(clock.GetUtcNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var rows = Enumerable.Range(1,26).Select(n => new RecommendationTrackDto((10000+n).ToString(),
            n == 1 ? "Groovin My Girl" : "New song " + n, 229, n == 1 ? "USVPR0713125" : "NEW" + n, n,
            new("artist" + n, n == 1 ? "Richie Spice" : "New artist " + n), new("album", "New album", ""),
            RecommendationOrigin:"tidal", Provenance: [new("tidal", n == 1 ? "2487938" : "native" + n, n, "seed" + n, n)],
            AiEvidence: n is 2 or 3 ? [new(n == 2 ? RecommendationAiStatus.FullyAiTrack : RecommendationAiStatus.PartialAiInvolvement,
                "tidal", "disclosure", "verified_provider_disclosure", clock.GetUtcNow())] : null)).ToArray();
        // Exercise the ownership check used by generation/maintenance before saving, rather than
        // doing library analysis again when the user opens the recommendations tab.
        var service = Service(clock, settings);
        var prepare = typeof(LibraryRecommendationService).GetMethod("FilterDailyRecommendationEligibilityAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var prepared = await (Task<List<RecommendationTrackDto>>)prepare.Invoke(service,
            [rows, DailyRecommendationAiFilterMode.Allow, System.Threading.CancellationToken.None])!;
        Assert.DoesNotContain(prepared, t => t.Title == "Groovin My Girl");
        var payload = JsonSerializer.Serialize(new { GeneratedAtUtc = clock.GetUtcNow(), Tracks = prepared, SeedScopeKey = id,
            TrackCount = 20, Allocations = new Dictionary<string,int>{{"tidal",20}},
            AiFilterMode = DailyRecommendationAiFilterMode.Allow, Status = "ready",
            Diagnostics = new DailyRecommendationDiagnosticsDto(26, new Dictionary<string,int>(), new Dictionary<string,int>(),
                new Dictionary<string,int>(), new Dictionary<string,string>(), new Dictionary<string,int>(),20,5,
                InitialSelectionPublished:true, PublishedTrackIds:prepared.Take(20).Select(t => t.Id).ToArray()) });
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id,
            $"v1:{day:yyyyMMdd}", payload, 0, null, null, true);
        var result = await Service(clock, settings).GetRecommendationsAsync(Folder.LibraryId!.Value, id, Folder.Id);
        Assert.NotNull(result);
        Assert.Equal(expected, result.Tracks.Count);
        Assert.DoesNotContain(result.Tracks, t => t.Title == "Groovin My Girl");
        Assert.Equal(mode, result.DailyAiFilterMode);
        Assert.Equal(20, result.Tracks.Count(t => t.RecommendationOrigin == "tidal"));
        // Published selections are frozen: AI evidence was applied during preparation, and a later
        // preference change only affects the next selection, never the published track list.
        Assert.Contains(result.Tracks, t => t.Id == "10002");
        Assert.Contains(result.Tracks, t => t.Id == "10003");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavedRecommendationsCannotBorrowAnotherFoldersSeedScope(bool weekly, bool unproven)
    {
        var id = weekly ? $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{LibraryRecommendationService.WeeklyMissingType}"
            : $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var track = new RecommendationTrackDto("12345", "Foreign seeded song", 180, "", 1,
            new("artist", "Artist"), new("album", "Album", ""));
        var day = DateOnly.FromDateTime(DateTime.Now);
        var payload = weekly
            ? JsonSerializer.Serialize(new { Station = new RecommendationStationDto(id, "Music", "", LibraryRecommendationService.WeeklyMissingType, null, 1),
                Tracks = new[] { track }, GeneratedAtUtc = DateTimeOffset.UtcNow, SeedScopeKey = unproven ? null : "weekly-rotation:l999:f999:weekly-missing-favourites" })
            : JsonSerializer.Serialize(new { Tracks = new[] { track }, GeneratedAtUtc = DateTimeOffset.UtcNow, SeedScopeKey = unproven ? null : "daily-rotation:l999:f999" });
        await Repository.UpsertPlaylistTrackCandidateCacheAsync(weekly ? "recommendations-weekly-pool" : "recommendations-daily-pool",
            id, $"v1:{(weekly ? Monday : day):yyyyMMdd}", payload, 0, null, null, true);
        var result = await Service().GetRecommendationsAsync(Folder.LibraryId!.Value, id);
        Assert.NotNull(result);
        Assert.Empty(result.Tracks);
        Assert.NotEqual("ready", result.Status);
    }

    [Fact]
    public async Task CompletedUnprovenWeeklyPoolDoesNotSuppressFolderScopedRecovery()
    {
        var id = LibraryRecommendationService.BuildWeeklyStationId(Folder.LibraryId!.Value, Folder.Id, LibraryRecommendationService.WeeklyMissingType);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId.Value, Folder.Id, id, Monday);
        var payload = JsonSerializer.Serialize(new { Station = new RecommendationStationDto(id, "Music", "", LibraryRecommendationService.WeeklyMissingType, null, 1),
            Tracks = new[] { new RecommendationTrackDto("12345", "Unproven", 180, "", 1, new("a", "Artist"), new("b", "Album", "")) }, GeneratedAtUtc = DateTimeOffset.UtcNow });
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-weekly-pool", id, $"v1:{Monday:yyyyMMdd}", payload));
        var method = typeof(LibraryRecommendationService).GetMethod("GenerateWeeklyRecommendationsAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)method.Invoke(Service(), [Folder.LibraryId.Value, Folder.Id, LibraryRecommendationService.WeeklyMissingType, Monday, "recovery", System.Threading.CancellationToken.None])!;
        var state = await Repository.GetRecommendationGenerationStateAsync(key.LibraryId, key.FolderId, id, Monday);
        Assert.Equal("failed", state!.Status); // No provider auth wired: recovery was attempted instead of trusting old output.
        Assert.Equal("pathfinder_authentication_unavailable", state.ReasonCode);
        Assert.Equal(1, state.AttemptCount); // A forced rebuild resets the per-generation counter.
        Assert.Equal(payload, (await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id))!.CandidatesJson);
        Assert.Empty((await Service().GetRecommendationsAsync(key.LibraryId, id))!.Tracks);
    }

    [Fact]
    public async Task CompletedUnprovenDailyPoolDoesNotSuppressFolderScopedRecovery()
    {
        var clock = new ArtworkClock();
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        var payload = JsonSerializer.Serialize(new { GeneratedAtUtc = clock.GetUtcNow(),
            Tracks = new[] { new RecommendationTrackDto("12345", "Unproven", 180, "", 1, new("a", "Artist"), new("b", "Album", "")) } });
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-daily-pool", id, $"v1:{day:yyyyMMdd}", payload));
        await Service(clock).RefreshDailyRecommendationsForDateAsync(day, "recovery", System.Threading.CancellationToken.None);
        var state = await Repository.GetRecommendationGenerationStateAsync(key.LibraryId, key.FolderId, id, day);
        Assert.NotEqual("completed", state!.Status); // This fixture has no eligible local seeds.
        Assert.Equal(1, state.AttemptCount); // A forced rebuild resets the per-generation counter.
        Assert.Empty((await Service(clock).GetRecommendationsAsync(key.LibraryId, id))!.Tracks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyGenerationPersistsAndServes60AfterTheFirst32SeedsYieldNoUsableSongs(bool recoveringSourceFailure)
    {
        using var configScope=new TestConfigRootScope(_root);
        var settings=new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var value=settings.LoadSettings();
        value.DailyRecommendations=new(){TrackCount=60,ShazamEnabled=false,ShazamTrackCount=0,DeezerEnabled=true,DeezerTrackCount=60,SpotifyEnabled=false,SpotifyTrackCount=0,TidalEnabled=false,TidalTrackCount=0};
        settings.SaveSettings(value);
        await using var connection=new Microsoft.Data.Sqlite.SqliteConnection("Data Source="+DatabasePath);await connection.OpenAsync();
        await using var command=connection.CreateCommand();
        command.CommandText="""
            WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<80)
            INSERT INTO artist(id,name) SELECT n,'Local artist '||n FROM numbers;
            INSERT INTO album(id,artist_id,title) SELECT id,id,'Owned album' FROM artist;
            INSERT INTO track(id,album_id,title,deezer_id,duration_ms) SELECT id,id,'Owned song '||id,CAST(id AS TEXT),180000 FROM artist;
            INSERT INTO audio_file(id,path,folder_id) SELECT id,'/fixture/'||id||'.flac',@folder FROM artist;
            INSERT INTO track_local(track_id,audio_file_id) SELECT id,id FROM artist;
            """;
        command.Parameters.AddWithValue("folder",Folder.Id);await command.ExecuteNonQueryAsync();
        var httpState=new DailyHttpState();
        using var session=new DeezSpoTag.Integrations.Deezer.DeezerSessionManager(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>.Instance,()=>value,()=>new DailyHandler(httpState)){ApiToken="test"};
        using var gateway=new DeezSpoTag.Integrations.Deezer.DeezerGatewayService(NullLogger<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>.Instance);
        gateway.SetSessionManager(session);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"ConnectionStrings:Queue","Data Source="+Path.Combine(_root,"queue.db")}}).Build();
        var queue=new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(config,NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
        typeof(DeezSpoTag.Services.Download.Queue.DownloadQueueRepository).GetField("_connectionString",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
            .SetValue(queue,"Data Source="+Path.Combine(_root,"queue.db"));
        var dedupe=new DeezSpoTag.Services.Download.DownloadDedupeService(queue,Repository,NullLogger<DeezSpoTag.Services.Download.DownloadDedupeService>.Instance,new DailyAmbiguityResolver());
        using var client=new DeezSpoTag.Integrations.Deezer.DeezerClient(NullLogger<DeezSpoTag.Integrations.Deezer.DeezerClient>.Instance,session);
        var clock=new ArtworkClock();
        var service=new LibraryRecommendationService(new LibraryRecommendationService.LibraryRecommendationCollaborators
            {Repository=Repository,Settings=settings,DeezerClient=client,DeezerGatewayService=gateway,DedupeService=dedupe},new EnvironmentFixture(),NullLogger<LibraryRecommendationService>.Instance,timeProvider:clock);
        var day=new DateOnly(2026,10,9);
        var id=$"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        if (recoveringSourceFailure)
        {
            var diagnostics = new DailyRecommendationDiagnosticsDto(80, new Dictionary<string,int>(), new Dictionary<string,int>(),
                new Dictionary<string,int>(), new Dictionary<string,string>{{"deezer","provider_request_failed"}},
                new Dictionary<string,int>{{"deezer",60}}, 0, 0);
            await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id+$":day:{day:yyyyMMdd}", $"v1:{day:yyyyMMdd}",
                JsonSerializer.Serialize(new { SeedScopeKey=id, GeneratedAtUtc=clock.GetUtcNow(), Tracks=Array.Empty<RecommendationTrackDto>(),
                    TrackCount=60, Allocations=new Dictionary<string,int>{{"deezer",60}}, Diagnostics=diagnostics, Status="draft" }),0,null,null,true);
        }
        await service.RefreshDailyRecommendationsForDateAsync(day,"scheduled",System.Threading.CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));
        var result=(await Service(clock).GetRecommendationsAsync(Folder.LibraryId!.Value,id))!;
        Assert.Equal("ready",result.Status);Assert.Equal(60,result.Tracks.Count);
        Assert.Equal(60,result.DailyTrackCount);Assert.Equal(60,result.Station.TrackCount);
        Assert.Equal(64,httpState.MixRequests);
        Assert.Equal(64,result.Diagnostics!.ProcessedSeedIds!["deezer"].Count);
        Assert.Equal(120,result.Diagnostics.OverflowCount);
        Assert.Equal("completed",(await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value,Folder.Id,id,day))!.Status);
        var reserve=(await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-daily-pool",id))!;
        using var saved=JsonDocument.Parse(reserve.CandidatesJson);
        Assert.Equal(180,saved.RootElement.GetProperty("Tracks").GetArrayLength());
    }

    private const string DailyPoolSource = "recommendations-daily-pool";

    private static IReadOnlyList<RecommendationTrackDto> DailyRows(int count)
        => Enumerable.Range(1, count).Select(n => new RecommendationTrackDto(n.ToString(), "Song " + n, 180, "", n,
            new("a" + n, "Artist " + n), new("b" + n, "Album", ""),
            RecommendationOrigin: n <= 15 ? "shazam" : n <= 30 ? "deezer" : n <= 45 ? "spotify" : "tidal")).ToArray();

    private static Dictionary<string, int> DefaultAllocations()
        => new() { ["shazam"] = 15, ["deezer"] = 15, ["spotify"] = 15, ["tidal"] = 15 };

    /// <summary>A complete frozen selection payload in the default 60/15x4 configuration.</summary>
    private static string FrozenPayload(string id, DateTimeOffset generated, int count = 60,
        IReadOnlyList<RecommendationTrackDto>? tracks = null, IReadOnlyList<RecommendationTrackDto>? reserves = null)
    {
        var rows = (IReadOnlyList<RecommendationTrackDto>)(tracks ?? DailyRows(count));
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            SeedScopeKey = id,
            GeneratedAtUtc = generated,
            Tracks = rows,
            ReserveTracks = reserves ?? Array.Empty<RecommendationTrackDto>(),
            TrackCount = count,
            Allocations = DefaultAllocations(),
            AiFilterMode = DailyRecommendationAiFilterMode.BlockAiArtistsAndFullyGenerated,
            Status = "ready",
            Diagnostics = new DailyRecommendationDiagnosticsDto(rows.Count, new Dictionary<string, int>(), new Dictionary<string, int>(),
                new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), count, reserves?.Count ?? 0,
                InitialSelectionPublished: true, PublishedTrackIds: rows.Select(track => track.Id).ToArray())
        });
    }

    private async Task<(string Payload, RecommendationGenerationStateKey Key)> PublishFrozenSelectionAsync(
        TimeProvider clock, DateOnly? day = null, int count = 60)
    {
        var resolvedDay = day ?? DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, resolvedDay);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        var payload = FrozenPayload(id, clock.GetUtcNow(), count);
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, DailyPoolSource, id,
            $"v1:{resolvedDay:yyyyMMdd}", payload));
        return (payload, key);
    }

    [Fact]
    public async Task RepeatedDaytimeWorkLeavesThePublishedSelectionByteEquivalent()
    {
        var clock = new ArtworkClock(12);
        var (payload, key) = await PublishFrozenSelectionAsync(clock);
        var service = Service(clock);
        var id = key.StationId;
        var day = key.TargetDay;
        var libraryId = Folder.LibraryId
            ?? throw new InvalidOperationException("The recommendation fixture must belong to a library.");
        for (var reload = 0; reload < 3; reload++)
        {
            var detail = (await service.GetRecommendationsAsync(libraryId, id))!;
            Assert.Equal(60, detail.Tracks.Count);
            Assert.Equal("ready", detail.Status);
        }
        // A limited view is a prefix of the saved order.
        Assert.Equal(10, (await service.GetRecommendationsAsync(libraryId, id, limit: 10))!.Tracks.Count);
        Assert.Equal(60, Assert.Single((await service.GetStationsAsync(libraryId))
            .Where(station => station.Id == id)).TrackCount);
        // The old five-minute maintenance equivalents and the daily schedule must not rewrite the day.
        await service.ReconcileRecommendationGenerationAsync(clock.GetLocalNow(), CancellationToken.None);
        Assert.False(await service.IsDailyPreparationDueAsync(clock.GetLocalNow(), CancellationToken.None));
        await service.ActivateReadyDailyRecommendationsAsync(CancellationToken.None);
        await service.PreparePendingDailyRecommendationsAsync(CancellationToken.None);
        var alias = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!;
        var dated = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id + $":day:{day:yyyyMMdd}"))!;
        Assert.Equal(payload, alias.CandidatesJson);
        Assert.Equal(payload, dated.CandidatesJson);
        var state = (await Repository.GetRecommendationGenerationStateAsync(libraryId, Folder.Id, id, day))!;
        Assert.Equal("completed", state.Status);
        Assert.Equal(1, state.AttemptCount);
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync(LibraryRepository.PreparedDailyPoolSource, id));
    }

    [Fact]
    public async Task FrozenDailyReadsIgnoreRepositoryRejectionsUntilAManualRejectionReplacesThem()
    {
        var clock = new ArtworkClock(12);
        var (payload, key) = await PublishFrozenSelectionAsync(clock);
        var service = Service(clock);
        var id = key.StationId;
        // A library-scoped rejection written behind the service's back must not rewrite the day.
        await Repository.AddRecommendationRejectionAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "1", null, "Song 1", "Artist 1"));
        var frozen = (await service.GetRecommendationsAsync(Folder.LibraryId!.Value, id))!;
        Assert.Equal(60, frozen.Tracks.Count);
        Assert.Contains(frozen.Tracks, track => track.Id == "1");
        Assert.Equal(payload, (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.CandidatesJson);
        // An explicit manual rejection is the deliberate exception: it rewrites the frozen selection.
        var rejected = (await service.RejectRecommendationTrackAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "1", null, "Song 1", "Artist 1")))!;
        Assert.Equal(59, rejected.Tracks.Count); // No reserves: the surviving published tracks stay visible.
        Assert.DoesNotContain(rejected.Tracks, track => track.Id == "1");
        Assert.Equal("queued", rejected.Status);
        var deferred = (await Repository.GetRecommendationGenerationStateAsync(key.LibraryId, key.FolderId, id, key.TargetDay))!;
        Assert.Equal("pending", deferred.Status);
        Assert.Equal("manual-replacement", deferred.ReasonCode);
        var stored = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!;
        Assert.NotEqual(payload, stored.CandidatesJson);
        using var document = System.Text.Json.JsonDocument.Parse(stored.CandidatesJson);
        Assert.Equal(59, document.RootElement.GetProperty("Tracks").GetArrayLength());
        Assert.DoesNotContain(document.RootElement.GetProperty("Tracks").EnumerateArray(),
            track => track.GetProperty("Id").GetString() == "1");
        var after = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(59, after.Tracks.Count);
        Assert.DoesNotContain(after.Tracks, track => track.Id == "1");
        Assert.Equal(1, after.Diagnostics!.MissingSourceCounts["shazam"]);
        // The background processor owns the provider refill. With no local seeds it fails the
        // deferred request without blanking the surviving published songs.
        Assert.Equal(1, await service.ProcessDueManualDailyReplacementsAsync(CancellationToken.None));
        var failed = (await Repository.GetRecommendationGenerationStateAsync(key.LibraryId, key.FolderId, id, key.TargetDay))!;
        Assert.Equal("failed", failed.Status);
        Assert.Equal("no_seed_tracks", failed.ReasonCode);
        var afterFailure = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(59, afterFailure.Tracks.Count);
        Assert.DoesNotContain(afterFailure.Tracks, track => track.Id == "1");
    }

    [Fact]
    public async Task ManualRejectionWithReservesReplacesTheFrozenTrack()
    {
        var clock = new ArtworkClock(12);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var rows = DailyRows(60);
        var reserve = new RecommendationTrackDto("500", "Reserve song", 180, "", 90, new("a500", "Artist 500"), new("b", "Album", ""),
            RecommendationOrigin: "shazam");
        var payload = FrozenPayload(id, clock.GetUtcNow(), tracks: rows, reserves: new[] { reserve });
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, DailyPoolSource, id, $"v1:{day:yyyyMMdd}", payload));
        var replaced = (await Service(clock).RejectRecommendationTrackAsync(new(Folder.LibraryId.Value, Folder.Id, id, "1", null, "Song 1", "Artist 1")))!;
        Assert.Equal(60, replaced.Tracks.Count);
        Assert.DoesNotContain(replaced.Tracks, track => track.Id == "1");
        Assert.Contains(replaced.Tracks, track => track.Id == "500");
        var order = rows.Select(track => track.Id).ToList();
        for (var index = 0; index < 60; index++)
        {
            var expected = index == 0 ? "500" : order[index];
            Assert.Equal(expected, replaced.Tracks[index].Id);
        }
    }

    [Fact]
    public async Task PreparedSnapshotActivationRejectsInvalidStaleOrForeignPayloads()
    {
        var clock = new ArtworkClock(12);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        var weeklyKey = new RecommendationGenerationStateKey(Folder.LibraryId.Value, Folder.Id,
            $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:weekly-missing-favourites", day);
        // Invalid JSON payload.
        Assert.False(await Repository.StagePreparedDailyRecommendationSnapshotAsync(key, $"v1:{day:yyyyMMdd}", "not-json"));
        // Foreign (weekly) scope cannot stage or activate a daily prepared snapshot.
        Assert.False(await Repository.StagePreparedDailyRecommendationSnapshotAsync(weeklyKey, $"v1:{day:yyyyMMdd}", FrozenPayload(id, clock.GetUtcNow())));
        // Snapshot id must match the target day.
        Assert.False(await Repository.StagePreparedDailyRecommendationSnapshotAsync(key, $"v1:19990101", FrozenPayload(id, clock.GetUtcNow())));
        Assert.True(await Repository.StagePreparedDailyRecommendationSnapshotAsync(key, $"v1:{day:yyyyMMdd}", FrozenPayload(id, clock.GetUtcNow())));
        // Future date: current local day is behind the target.
        Assert.False(await Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, $"v1:{day:yyyyMMdd}", day.AddDays(1)));
        // Expired date: the target is older than the current local day.
        var expiredKey = new RecommendationGenerationStateKey(Folder.LibraryId.Value, Folder.Id, id, day.AddDays(-1));
        Assert.False(await Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(expiredKey, $"v1:{day.AddDays(-1):yyyyMMdd}", day));
        // Wrong snapshot id is rejected.
        Assert.False(await Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, "v1:19990101", day));
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id));
    }

    [Fact]
    public async Task ActivationPublishesExactlyTheStagedPayloadAndNeverALaterReplacement()
    {
        var clock = new ArtworkClock(12);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        var first = FrozenPayload(id, clock.GetUtcNow());
        Assert.True(await Repository.StagePreparedDailyRecommendationSnapshotAsync(key, $"v1:{day:yyyyMMdd}", first));
        Assert.True(await Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, $"v1:{day:yyyyMMdd}", day));
        Assert.Equal(first, (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.CandidatesJson);
        // A newer preparation staged after publication must never overwrite the frozen day.
        var second = FrozenPayload(id, clock.GetUtcNow(), tracks: DailyRows(60).Reverse().ToArray());
        Assert.NotEqual(first, second);
        Assert.True(await Repository.StagePreparedDailyRecommendationSnapshotAsync(key, $"v1:{day:yyyyMMdd}", second));
        Assert.True(await Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, $"v1:{day:yyyyMMdd}", day));
        Assert.Equal(first, (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.CandidatesJson);
    }

    [Fact]
    public async Task DuplicateAndConcurrentActivationPublishExactlyOnce()
    {
        var clock = new ArtworkClock(12);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id2 = await SeedWeekly(day);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        var payload = FrozenPayload(id, clock.GetUtcNow());
        Assert.True(await Repository.StagePreparedDailyRecommendationSnapshotAsync(key, $"v1:{day:yyyyMMdd}", payload));
        var concurrent = await Task.WhenAll(
            Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, $"v1:{day:yyyyMMdd}", day),
            Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, $"v1:{day:yyyyMMdd}", day));
        Assert.All(concurrent, Assert.True);
        var published = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!;
        Assert.Equal(payload, published.CandidatesJson);
        // A repeated activation after publication is a no-op success.
        Assert.True(await Repository.ActivatePreparedDailyRecommendationSnapshotsAsync(key, $"v1:{day:yyyyMMdd}", day));
        Assert.Equal(payload, (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.CandidatesJson);
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync(LibraryRepository.PreparedDailyPoolSource, id));
        Assert.Equal("completed", (await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId!.Value, Folder.Id, id, day))!.Status);
    }

    [Fact]
    public async Task FoldersWithDifferentReadinessActivateIndependently()
    {
        var clock = new ArtworkClock(12);
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var second = await Repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: Folder.RootPath + "-second", DisplayName: "Second", Enabled: true, LibraryName: "Music", DesiredQuality: "flac",
            ConvertEnabled: false, ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile"));
        var firstId = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var secondId = $"daily-rotation:l{second.LibraryId}:f{second.Id}";
        var firstKey = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, firstId, day);
        Assert.True(await Repository.StagePreparedDailyRecommendationSnapshotAsync(firstKey, $"v1:{day:yyyyMMdd}", FrozenPayload(firstId, clock.GetUtcNow())));
        var service = Service(clock);
        await service.ActivateReadyDailyRecommendationsAsync(CancellationToken.None);
        var published = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, firstId))!;
        Assert.Equal($"v1:{day:yyyyMMdd}", published.SnapshotId);
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, secondId));
        var stations = await service.GetStationsAsync(Folder.LibraryId!.Value);
        Assert.Equal(60, Assert.Single(stations, station => station.Id == firstId).TrackCount);
        Assert.Equal(0, Assert.Single(stations, station => station.Id == secondId).TrackCount);
        Assert.Equal("generating", Assert.Single(stations, station => station.Id == secondId).Status);
    }

    [Fact]
    public async Task ChangedPreferencesInvalidatePreparedDataUntilItIsReprepared()
    {
        using var configScope = new TestConfigRootScope(_root);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var value = settings.LoadSettings();
        value.DailyRecommendations = new() { TrackCount = 20, ShazamEnabled = false, ShazamTrackCount = 0,
            DeezerEnabled = true, DeezerTrackCount = 20, SpotifyEnabled = false, SpotifyTrackCount = 0,
            TidalEnabled = false, TidalTrackCount = 0, AiFilterMode = DailyRecommendationAiFilterMode.Allow };
        settings.SaveSettings(value);
        var clock = new FrozenClock(new DateTimeOffset(2026, 10, 9, 21, 0, 0, TimeSpan.Zero)); // 21:00: preparation for tomorrow is due.
        var day = new DateOnly(2026, 10, 9);
        var tomorrow = day.AddDays(1);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var (_, todayKey) = await PublishFrozenSelectionAsync(clock, day, count: 20);
        var service = Service(clock, settings);
        // A complete generation result for tomorrow in configuration A.
        var configurationA = System.Text.Json.JsonSerializer.Serialize(new
        {
            SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(),
            Tracks = Enumerable.Range(1, 20).Select(n => new RecommendationTrackDto(n.ToString(), "Song " + n, 180, "", n,
                new("a" + n, "Artist " + n), new("b" + n, "Album", ""), RecommendationOrigin: "deezer")).ToArray(),
            TrackCount = 20, Allocations = new Dictionary<string, int> { ["shazam"] = 0, ["deezer"] = 20, ["spotify"] = 0, ["tidal"] = 0 },
            AiFilterMode = DailyRecommendationAiFilterMode.Allow, Status = "ready",
            Diagnostics = new DailyRecommendationDiagnosticsDto(20, new Dictionary<string, int>(), new Dictionary<string, int>(),
                new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), 20, 0,
                InitialSelectionPublished: true, PublishedTrackIds: Enumerable.Range(1, 20).Select(n => n.ToString()).ToArray())
        });
        await Repository.UpsertPlaylistTrackCandidateCacheAsync(DailyPoolSource, id + $":day:{tomorrow:yyyyMMdd}",
            $"v1:{tomorrow:yyyyMMdd}", configurationA, 0, null, null, true);
        Assert.True(await service.IsDailyPreparationDueAsync(clock.GetLocalNow(), CancellationToken.None));
        await service.PreparePendingDailyRecommendationsAsync(CancellationToken.None);
        Assert.NotNull(await Repository.GetPlaylistTrackCandidateCacheAsync(LibraryRepository.PreparedDailyPoolSource, id));
        // Preferences change before activation: the prepared selection is no longer publishable.
        value.DailyRecommendations = new() { TrackCount = 30, ShazamEnabled = false, ShazamTrackCount = 0,
            DeezerEnabled = true, DeezerTrackCount = 30, SpotifyEnabled = false, SpotifyTrackCount = 0,
            TidalEnabled = false, TidalTrackCount = 0, AiFilterMode = DailyRecommendationAiFilterMode.Allow };
        settings.SaveSettings(value);
        await service.ActivateReadyDailyRecommendationsAsync(CancellationToken.None);
        var alias = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!;
        Assert.Equal($"v1:{day:yyyyMMdd}", alias.SnapshotId);
        // Repreparation with the new configuration publishes on the next activation.
        var configurationB = System.Text.Json.JsonSerializer.Serialize(new
        {
            SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(),
            Tracks = Enumerable.Range(1, 30).Select(n => new RecommendationTrackDto(n.ToString(), "Song " + n, 180, "", n,
                new("a" + n, "Artist " + n), new("b" + n, "Album", ""), RecommendationOrigin: "deezer")).ToArray(),
            TrackCount = 30, Allocations = new Dictionary<string, int> { ["shazam"] = 0, ["deezer"] = 30, ["spotify"] = 0, ["tidal"] = 0 },
            AiFilterMode = DailyRecommendationAiFilterMode.Allow, Status = "ready",
            Diagnostics = new DailyRecommendationDiagnosticsDto(30, new Dictionary<string, int>(), new Dictionary<string, int>(),
                new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), 30, 0,
                InitialSelectionPublished: true, PublishedTrackIds: Enumerable.Range(1, 30).Select(n => n.ToString()).ToArray())
        });
        await Repository.UpsertPlaylistTrackCandidateCacheAsync(DailyPoolSource, id + $":day:{tomorrow:yyyyMMdd}",
            $"v1:{tomorrow:yyyyMMdd}", configurationB, 0, null, null, true);
        await service.PreparePendingDailyRecommendationsAsync(CancellationToken.None);
        // The local date changes to 2026-10-10: the prepared selection may now be activated.
        var midnight = new FrozenClock(new DateTimeOffset(2026, 10, 10, 0, 30, 0, TimeSpan.Zero));
        var nightService = Service(midnight, settings);
        await nightService.ActivateReadyDailyRecommendationsAsync(CancellationToken.None);
        var published = (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id + $":day:{tomorrow:yyyyMMdd}"))!;
        Assert.Equal($"v1:{tomorrow:yyyyMMdd}", published.SnapshotId);
        Assert.Equal(30, (await nightService.GetRecommendationsAsync(Folder.LibraryId!.Value, id))!.Tracks.Count);
    }

    [Fact]
    public async Task AdvancePreparationGeneratesRepreparesOnPreferenceChangeAndPublishesAtMidnight()
    {
        using var configScope = new TestConfigRootScope(_root);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var value = settings.LoadSettings();
        value.DailyRecommendations = new() { TrackCount = 60, ShazamEnabled = false, ShazamTrackCount = 0,
            DeezerEnabled = true, DeezerTrackCount = 60, SpotifyEnabled = false, SpotifyTrackCount = 0,
            TidalEnabled = false, TidalTrackCount = 0 };
        settings.SaveSettings(value);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<80)
            INSERT INTO artist(id,name) SELECT n,'Local artist '||n FROM numbers;
            INSERT INTO album(id,artist_id,title) SELECT id,id,'Owned album' FROM artist;
            INSERT INTO track(id,album_id,title,deezer_id,duration_ms) SELECT id,id,'Owned song '||id,CAST(id AS TEXT),180000 FROM artist;
            INSERT INTO audio_file(id,path,folder_id) SELECT id,'/fixture/'||id||'.flac',@folder FROM artist;
            INSERT INTO track_local(track_id,audio_file_id) SELECT id,id FROM artist;
            """;
        command.Parameters.AddWithValue("folder", Folder.Id);
        await command.ExecuteNonQueryAsync();
        var httpState = new DailyHttpState();
        using var session = new DeezSpoTag.Integrations.Deezer.DeezerSessionManager(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>.Instance, () => value, () => new DailyHandler(httpState)) { ApiToken = "test" };
        using var gateway = new DeezSpoTag.Integrations.Deezer.DeezerGatewayService(NullLogger<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>.Instance);
        gateway.SetSessionManager(session);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Queue"] = "Data Source=" + Path.Combine(_root, "queue.db") }).Build();
        var queue = new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(config, NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
        typeof(DeezSpoTag.Services.Download.Queue.DownloadQueueRepository).GetField("_connectionString",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(queue, "Data Source=" + Path.Combine(_root, "queue.db"));
        var dedupe = new DeezSpoTag.Services.Download.DownloadDedupeService(queue, Repository,
            NullLogger<DeezSpoTag.Services.Download.DownloadDedupeService>.Instance, new DailyAmbiguityResolver());
        using var client = new DeezSpoTag.Integrations.Deezer.DeezerClient(NullLogger<DeezSpoTag.Integrations.Deezer.DeezerClient>.Instance, session);
        var day = new DateOnly(2026, 10, 9);
        var tomorrow = day.AddDays(1);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        // Configuration A is published for today, so preparation targets tomorrow.
        var deezerOnly = (int count) => new DailyRecommendationDiagnosticsDto(count, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), count, 0,
            InitialSelectionPublished: true, PublishedTrackIds: Enumerable.Range(1, count).Select(n => n.ToString()).ToArray());
        var todayPayload = JsonSerializer.Serialize(new
        {
            SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow,
            Tracks = Enumerable.Range(1, 60).Select(n => new RecommendationTrackDto(n.ToString(), "Song " + n, 180, "", n,
                new("a" + n, "Artist " + n), new("b", "Album", ""), RecommendationOrigin: "deezer")).ToArray(),
            TrackCount = 60, Allocations = new Dictionary<string, int> { ["shazam"] = 0, ["deezer"] = 60, ["spotify"] = 0, ["tidal"] = 0 },
            AiFilterMode = DailyRecommendationAiFilterMode.BlockAiArtistsAndFullyGenerated, Status = "ready",
            Diagnostics = deezerOnly(60)
        });
        var todayKey = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(todayKey, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(todayKey, DailyPoolSource, id, $"v1:{day:yyyyMMdd}", todayPayload));
        var clock = new FrozenClock(new DateTimeOffset(2026, 10, 9, 21, 0, 0, TimeSpan.Zero));
        LibraryRecommendationService BuildService(TimeProvider serviceClock) => new(
            new LibraryRecommendationService.LibraryRecommendationCollaborators
                { Repository = Repository, Settings = settings, DeezerClient = client, DeezerGatewayService = gateway, DedupeService = dedupe },
            new EnvironmentFixture(), NullLogger<LibraryRecommendationService>.Instance, timeProvider: serviceClock);
        var service = BuildService(clock);
        // 1) Real advance preparation runs the providers and stages tomorrow privately.
        await service.PreparePendingDailyRecommendationsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));
        var prepared = (await Repository.GetPlaylistTrackCandidateCacheAsync(LibraryRepository.PreparedDailyPoolSource, id))!;
        Assert.Equal($"v1:{tomorrow:yyyyMMdd}", prepared.SnapshotId);
        using (var document = JsonDocument.Parse(prepared.CandidatesJson))
        {
            Assert.Equal(60, document.RootElement.GetProperty("TrackCount").GetInt32());
            Assert.Equal(60, document.RootElement.GetProperty("Tracks").GetArrayLength());
        }
        Assert.True(httpState.MixRequests > 0, "Advance preparation must run the real provider path.");
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-exposure-history", id));
        // Preparation must not publish tomorrow: the public alias still serves today and the
        // tomorrow row, if present, is still a private draft.
        Assert.Equal($"v1:{day:yyyyMMdd}", (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.SnapshotId);
        var draft = await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id + $":day:{tomorrow:yyyyMMdd}");
        if (draft is not null)
        {
            using var draftDocument = JsonDocument.Parse(draft.CandidatesJson);
            Assert.Equal("draft", draftDocument.RootElement.GetProperty("Status").GetString());
        }
        // 2) Preferences change from 60 to 30: the stale progress is discarded and reprepared.
        value.DailyRecommendations = new() { TrackCount = 30, ShazamEnabled = false, ShazamTrackCount = 0,
            DeezerEnabled = true, DeezerTrackCount = 30, SpotifyEnabled = false, SpotifyTrackCount = 0,
            TidalEnabled = false, TidalTrackCount = 0 };
        settings.SaveSettings(value);
        // The generation lease runs on the real clock; expire it so repreparation can start now.
        await using (var lease = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath))
        {
            await lease.OpenAsync();
            await using var leaseCommand = lease.CreateCommand();
            leaseCommand.CommandText = "UPDATE recommendation_generation_state SET started_at_utc='1990-01-01T00:00:00Z' WHERE station_id=@station AND target_day=@day";
            leaseCommand.Parameters.AddWithValue("station", id);
            leaseCommand.Parameters.AddWithValue("day", tomorrow.ToString("yyyy-MM-dd"));
            Assert.Equal(1, await leaseCommand.ExecuteNonQueryAsync());
        }
        var requestsAfterFirstPass = httpState.MixRequests;
        await service.PreparePendingDailyRecommendationsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));
        var reprepared = (await Repository.GetPlaylistTrackCandidateCacheAsync(LibraryRepository.PreparedDailyPoolSource, id))!;
        using (var document = JsonDocument.Parse(reprepared.CandidatesJson))
        {
            Assert.Equal(30, document.RootElement.GetProperty("TrackCount").GetInt32());
            Assert.Equal(30, document.RootElement.GetProperty("Tracks").GetArrayLength());
        }
        Assert.True(httpState.MixRequests > requestsAfterFirstPass,
            "Repreparation must regenerate with the latest configuration instead of restaging stale progress.");
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-exposure-history", id));
        // 3) Midnight: activation publishes the staged selection without any provider access.
        var requestsBeforeActivation = httpState.MixRequests;
        var nightService = BuildService(new FrozenClock(new DateTimeOffset(2026, 10, 10, 0, 30, 0, TimeSpan.Zero)));
        await nightService.ActivateReadyDailyRecommendationsAsync(CancellationToken.None);
        Assert.Equal(requestsBeforeActivation, httpState.MixRequests);
        Assert.Equal($"v1:{tomorrow:yyyyMMdd}", (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.SnapshotId);
        var published = (await nightService.GetRecommendationsAsync(Folder.LibraryId!.Value, id))!;
        Assert.Equal("ready", published.Status);
        Assert.Equal(30, published.Tracks.Count);
        Assert.Equal(30, published.Tracks.Count(track => track.RecommendationOrigin == "deezer"));
        var exposure = (await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-exposure-history", id))!;
        using var exposureDocument = JsonDocument.Parse(exposure.CandidatesJson);
        var entries = exposureDocument.RootElement.GetProperty("Entries").EnumerateArray().ToArray();
        Assert.Equal(30, entries.Length);
        Assert.All(entries, entry =>
        {
            Assert.Equal(tomorrow.ToString("yyyy-MM-dd"), entry.GetProperty("Day").GetString());
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("AlbumKey").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("ArtistKey").GetString()));
        });
    }

    private sealed class DailyAmbiguityResolver : ILocalTrackAmbiguityResolver
    {
        public Task<LibraryRepository.LocalTrackIdentityResult> ResolveAsync(LibraryRepository.LibraryExistenceInput input,
            LibraryRepository.LocalTrackIdentityResult initial,System.Threading.CancellationToken token)=>Task.FromResult(initial);
    }
    private sealed class DailyHttpState
    {
        public int MixRequests;
        public bool FailMix;
        public TaskCompletionSource? MixGate;
        public readonly TaskCompletionSource MixEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class DailyHandler(DailyHttpState state) : System.Net.Http.HttpMessageHandler
    {
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,System.Threading.CancellationToken token)
        {
            if (request.Method == System.Net.Http.HttpMethod.Get)
            {
                var id = int.Parse(request.RequestUri!.Segments.Last());
                return new(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(
                    JsonSerializer.Serialize(new { id, title = "Owned song " + id, duration = 180, artist = new { name = "Local artist " + id } }),
                    System.Text.Encoding.UTF8, "application/json") };
            }
            using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            object[] rows;
            if(request.RequestUri!.Query.Contains("song.getContextualTrackMix",StringComparison.Ordinal))
            {
                var batch=++state.MixRequests;
                state.MixEntered.TrySetResult();
                if (state.FailMix) throw new System.Net.Http.HttpRequestException("provider unavailable");
                if (state.MixGate is not null) await state.MixGate.Task.WaitAsync(token);
                rows=batch<=32 ? [] : Enumerable.Range(1,10).Select(n=>DailyRow(batch*100+n)).ToArray();
            }
            else
            {
                Assert.Contains("song.getListData",request.RequestUri.Query);
                rows=body.RootElement.GetProperty("SNG_IDS").EnumerateArray().Select(n=>DailyRow(int.Parse(n.GetString()!))).ToArray();
            }
            return new(System.Net.HttpStatusCode.OK){Content=new System.Net.Http.StringContent(JsonSerializer.Serialize(new {results=new {data=rows},error=new {}}),System.Text.Encoding.UTF8,"application/json")};
        }
        private static object DailyRow(int id)=>new {SNG_ID=id,SNG_TITLE="New song "+id,DURATION=180,ART_ID=id,ART_NAME="New artist "+id,ALB_ID=id.ToString(),ALB_TITLE="New album "+id,ISRC="US000"+id.ToString("D7"),FILESIZE_MP3_128=1024,MEDIA_VERSION=1};
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedPublicSelectionRecoversWhenProgressCacheStillContainsItsDraft(bool foreignProgressScope)
    {
        var clock=new ArtworkClock();var day=new DateOnly(2026,10,9);
        var id=$"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var rows=Enumerable.Range(1,60).Select(n=>new RecommendationTrackDto(n.ToString(),"Song "+n,180,"",n,
            new("a"+n,"Artist "+n),new("b"+n,"Album",""),RecommendationOrigin:"deezer")).ToArray();
        var key=new RecommendationGenerationStateKey(Folder.LibraryId!.Value,Folder.Id,id,day);
        var quotas=new Dictionary<string,int>{{"deezer",60}};
        var generated=clock.GetUtcNow();
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool",id+$":day:{day:yyyyMMdd}",$"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new {SeedScopeKey=foreignProgressScope ? "daily-rotation:l999:f999" : id,GeneratedAtUtc=generated,Tracks=rows,TrackCount=60,Allocations=quotas,Status="draft"}),0,null,null,true);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key,"test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key,"recommendations-daily-pool",id,$"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new {SeedScopeKey=id,GeneratedAtUtc=generated,Tracks=rows,TrackCount=60,Allocations=quotas,Status="ready"})));
        var result=(await Service(clock).GetRecommendationsAsync(key.LibraryId,id))!;
        Assert.Equal(60,result.Tracks.Count);Assert.Equal("ready",result.Status);
    }

    [Fact]
    public async Task ExpiredGenerationCannotCommitAPublicDailySnapshot()
    {
        var service=Service(new ArtworkClock());var day=new DateOnly(2026,10,8);
        var id=$"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var type=typeof(LibraryRecommendationService);
        var scope=Activator.CreateInstance(type.GetNestedType("RecommendationScope",System.Reflection.BindingFlags.NonPublic)!,
            [Folder.LibraryId!.Value,Folder.Id,"Music",id,id]);
        var detail=new RecommendationDetailDto(new(id,"Music","","daily","Music",1),
            [new("1","Expired",180,"",1,new("a","Artist"),new("b","Album",""))],DateTimeOffset.UtcNow, SeedScopeKey: id);
        var task=(Task)type.GetMethod("PersistDailyPoolAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service,[scope,day,detail,System.Threading.CancellationToken.None,false,false,null])!;
        await task;
        var result=task.GetType().GetProperty("Result")!.GetValue(task)!;
        Assert.False((bool)result.GetType().GetProperty("Success")!.GetValue(result)!);
        Assert.Equal("daily_selection_expired",result.GetType().GetProperty("ReasonCode")!.GetValue(result));
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-daily-pool",id));
    }

    [Fact]
    public async Task ExpandedDailyViewsKeepSavedCountsAndExpireOfflineWithoutRestoringLateResponses()
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while(root is not null && !File.Exists(Path.Combine(root.FullName,"DeezSpoTag.Web","Views","Tracklist","Index.cshtml"))) root=root.Parent;
        Assert.NotNull(root);
        var source=File.ReadAllText(Path.Combine(root.FullName,"DeezSpoTag.Web","Views","Tracklist","Index.cshtml"));
        source=source[source.IndexOf("let recommendationReloadTimer;",StringComparison.Ordinal)..source.IndexOf("function mapRecommendationsTracklist",StringComparison.Ordinal)];
        var script="""
            const assert=require('node:assert/strict');
            let now=0, render=null, requested='', ignore=async()=>{};
            Date.now=()=>now;
            const timers=new Map();let timerId=0;
            globalThis.setTimeout=(fn,delay)=>{timers.set(++timerId,{fn,due:now+delay});return timerId;};
            globalThis.clearTimeout=id=>timers.delete(id);
            Object.defineProperty(globalThis,'navigator',{value:{onLine:false},configurable:true});
            const tracklistSource='recommendations',tracklistLibraryId='1',tracklistId='daily-rotation:l1:f1',recommendationType='',recommendationValue='';
            const notice={textContent:'',classList:{remove(){},add(){}}};
            const document={getElementById:()=>notice};
            const mapRecommendationsTracklist=p=>p;
            const loadIgnoredTracks=()=>ignore();
            const renderTracklist=p=>{render=p;};
            const setTracksEmptyMessage=()=>{};
            let payload;
            const fetch=async(url)=>{requested=url;return {ok:true,json:async()=>payload};};
            """+source+"""
            (async()=>{
                for (const count of [60,100]) {
                    now=0;
                    payload={station:{cadence:'daily'},tracks:Array.from({length:count},(_,id)=>({id})),status:'ready',message:count+' tracks',serverNowUtc:'2026-10-24T20:59:59Z',expiresAtUtc:'2026-10-24T21:00:00Z'};
                    await loadRecommendationsTracklist();
                    assert.equal(render.tracks.length,count);
                    assert.equal(new URL(requested,'http://localhost').searchParams.has('limit'),false);
                    now=1000;
                    for(const timer of [...timers.values()]) if(timer.due<=now) timer.fn();
                    assert.equal(render.tracks.length,0,'Must clear at midnight with NAS offline');
                    assert.match(notice.textContent,/expired/);
                }
                now=0;
                let release;
                ignore=()=>new Promise(resolve=>{release=resolve;});
                const loading=loadRecommendationsTracklist();
                await new Promise(resolve=>setImmediate(resolve));
                now=1001;
                release();await loading;
                assert.equal(render.tracks.length,0,'A response expiring while ignored tracks load must never restore old rows');
                now=1001;ignore=async()=>{};
                await loadRecommendationsTracklist();
                assert.equal(render.tracks.length,100,'A fresh response carries a new server-relative deadline');
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        var info=new System.Diagnostics.ProcessStartInfo("node"){RedirectStandardError=true,UseShellExecute=false};
        info.ArgumentList.Add("-e");info.ArgumentList.Add(script);
        using var process=System.Diagnostics.Process.Start(info)!;
        var error=await process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,error);
    }

    [Fact]
    public async Task DailyCardsClearAtMidnightWhileWeeklyCardsArePreserved()
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while(root is not null && !File.Exists(Path.Combine(root.FullName,"DeezSpoTag.Web","wwwroot","js","auto-playlists.js"))) root=root.Parent;
        Assert.NotNull(root);
        var source=File.ReadAllText(Path.Combine(root.FullName,"DeezSpoTag.Web","wwwroot","js","auto-playlists.js"));
        var render=source[source.IndexOf("    const renderRecommendationCard =",StringComparison.Ordinal)..source.IndexOf("    const renderAutoPlaylistsEmptyIfNeeded",StringComparison.Ordinal)];
        var expiry=source[source.IndexOf("    var recommendationCardsRefreshTimer;",StringComparison.Ordinal)..source.IndexOf("    let recommendationFolderScopes",StringComparison.Ordinal)];
        var script="""
            const assert=require('node:assert/strict');
            let now=0;Date.now=()=>now;
            const timers=[];const setTimeout=(fn,delay)=>{timers.push({fn,delay});return timers.length;};const clearTimeout=()=>{};
            Object.defineProperty(globalThis,'navigator',{value:{onLine:false},configurable:true});
            const document={createElement:()=>({children:[],dataset:{},textContent:'',addEventListener(){},appendChild(c){this.children.push(c);},append(...c){this.children.push(...c);},replaceChildren(...c){this.children=c;}})};
            const openRecommendationStation=()=>{},normalizeRecommendationTitle=()=>'',normalizeRecommendationMode=()=>'';
            const recommendationsGrid={children:[]};
            const loadRecommendations=()=>{throw Error('Must not require NAS to clear cards');};
            """+render+expiry+"""
            const daily=renderRecommendationCard({cadence:'daily',trackCount:60,serverNowUtc:'2026-10-24T20:59:59Z',expiresAtUtc:'2026-10-24T21:00:00Z'},1,0);
            const weekly=renderRecommendationCard({cadence:'weekly',trackCount:50,distinctArtistCount:50},1,0);
            recommendationsGrid.children=[daily];
            armRecommendationCardsExpiry();
            assert.equal(timers[0].delay,1000);
            now=1000;timers[0].fn();
            assert.equal(daily.dataset.dailyExpired,'true');
            assert.equal(daily.children[1].children[2].children[0].textContent,'0 tracks');
            assert.equal(weekly.children[1].children[2].children[0].textContent,'50 tracks · 50 artists');
            assert.equal(recommendationLoadGeneration,1,'Expired cards invalidate outstanding requests');
            """;
        var info=new System.Diagnostics.ProcessStartInfo("node"){RedirectStandardError=true,UseShellExecute=false};
        info.ArgumentList.Add("-e");info.ArgumentList.Add(script);
        using var process=System.Diagnostics.Process.Start(info)!;
        var error=await process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,error);
    }

    [Fact]
    public async Task Initial59TrackDraftStaysEmptyUntilTheFull60ArePublished()
    {
        var clock=new ArtworkClock();var day=new DateOnly(2026,10,9);
        var id=$"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var rows=Enumerable.Range(1,60).Select(n=>new RecommendationTrackDto(n.ToString(),"Song "+n,180,"",n,
            new("a"+n,"Artist "+n),new("b"+n,"Album",""),RecommendationOrigin:n<=20?"deezer":n<=40?"spotify":"tidal")).ToArray();
        var quotas=new Dictionary<string,int>{{"deezer",20},{"spotify",20},{"tidal",20}};
        var key=new RecommendationGenerationStateKey(Folder.LibraryId!.Value,Folder.Id,id,day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key,"test"));
        await Repository.FailRecommendationGenerationAsync(key,"tidal_allocation_incomplete","tidal_allocation_incomplete");
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool",id+$":day:{day:yyyyMMdd}",$"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new {SeedScopeKey=id,GeneratedAtUtc=clock.GetUtcNow(),Tracks=rows.Take(59),TrackCount=60,Allocations=quotas,Status="draft"}),0,null,null,true);
        var draft=(await Service(clock).GetRecommendationsAsync(key.LibraryId,id))!;
        Assert.Empty(draft.Tracks);Assert.Equal(0,draft.Station.TrackCount);
        Assert.Equal("failed",draft.Status);Assert.Contains("tidal: 19/20",draft.Message!);
        Assert.NotEqual("completed",(await Repository.GetRecommendationGenerationStateAsync(key.LibraryId,Folder.Id,id,day))!.Status);
        await Repository.RequestRecommendationGenerationAsync(key,"test",true);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key,"test"));
        var complete=JsonSerializer.Serialize(new {SeedScopeKey=id,GeneratedAtUtc=clock.GetUtcNow(),Tracks=rows,TrackCount=60,Allocations=quotas,Status="ready"});
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key,"recommendations-daily-pool",id,$"v1:{day:yyyyMMdd}",complete));
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool",id+$":day:{day:yyyyMMdd}",$"v1:{day:yyyyMMdd}",complete,0,null,null,true);
        var ready=(await Service(clock).GetRecommendationsAsync(key.LibraryId,id))!;
        Assert.Equal(60,ready.Tracks.Count);Assert.Equal("ready",ready.Status);
        Assert.All(quotas,p=>Assert.Equal(p.Value,ready.Tracks.Count(t=>t.RecommendationOrigin==p.Key)));
    }

    [Theory]
    [InlineData(12, "queued")]
    [InlineData(20, "queued")]
    [InlineData(23, "queued")]
    public async Task PublishedDailyShortfallKeepsSurvivingSongsVisibleAndPreservesSavedAiPolicy(int hour, string expectedStatus)
    {
        var clock = new ArtworkClock(hour);
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var quotas = new Dictionary<string, int> { ["deezer"] = 20 };
        var rows = Enumerable.Range(1, 20).Select(n => new RecommendationTrackDto(n.ToString(), "Track " + n, 180, "", n,
            new("artist" + n, "Artist " + n), new("album", "Album", ""), RecommendationOrigin: "deezer")).ToArray();
        var diagnostics = new DailyRecommendationDiagnosticsDto(1, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int> { ["deezer"] = 0 }, 20, 0);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-daily-pool", id,
            $"v1:{day:yyyyMMdd}", JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(), Tracks = rows, TrackCount = 20,
                Allocations = quotas, AiFilterMode = DailyRecommendationAiFilterMode.Strict, Diagnostics = diagnostics })));
        var result = (await Service(clock).RejectRecommendationTrackAsync(new(key.LibraryId, Folder.Id, id, "1", null, "Track 1", "Artist 1")))!;
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(19, result.Tracks.Count);
        Assert.DoesNotContain(result.Tracks, track => track.Id == "1");
        Assert.Equal(1, result.Diagnostics!.MissingSourceCounts["deezer"]);
        Assert.Equal(19, result.Diagnostics.DestinationCount);
        Assert.Equal(DailyRecommendationAiFilterMode.Strict, result.DailyAiFilterMode);
        var deferred = (await Repository.GetRecommendationGenerationStateAsync(key.LibraryId, key.FolderId, id, day))!;
        Assert.Equal("pending", deferred.Status);
        Assert.Equal("manual-replacement", deferred.ReasonCode);
    }

    private async Task SetGenerationStateAsync(string stationId, string status, string? startedAtUtc, string updatedAtUtc, string? reasonCode = "manual-replacement")
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE recommendation_generation_state
            SET status=@status, reason_code=@reason, started_at_utc=@started, updated_at_utc=@updated
            WHERE station_id=@station;
            """;
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("reason", (object?)reasonCode ?? DBNull.Value);
        command.Parameters.AddWithValue("started", (object?)startedAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("updated", updatedAtUtc);
        command.Parameters.AddWithValue("station", stationId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task PublishedShortfallStatusFollowsPersistedRefillStateAndKeepsSongsVisible()
    {
        var clock = new ArtworkClock(12); // Fixed at 2026-10-09T12:00:00Z.
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var quotas = new Dictionary<string, int> { ["deezer"] = 20 };
        var rows = Enumerable.Range(1, 20).Select(n => new RecommendationTrackDto(n.ToString(), "Track " + n, 180, "", n,
            new("a" + n, "Artist " + n), new("b" + n, "Album " + n, ""), RecommendationOrigin: "deezer")).ToArray();
        var diagnostics = new DailyRecommendationDiagnosticsDto(80, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int> { ["deezer"] = 0 }, 20, 0);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-daily-pool", id,
            $"v1:{day:yyyyMMdd}", JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(), Tracks = rows, TrackCount = 20,
                Allocations = quotas, AiFilterMode = DailyRecommendationAiFilterMode.Allow, Diagnostics = diagnostics })));
        var service = Service(clock);
        var rejected = (await service.RejectRecommendationTrackAsync(new(key.LibraryId, Folder.Id, id, "1", null, "Track 1", "Artist 1")))!;
        Assert.Equal("queued", rejected.Status);

        async Task AssertStatusAsync(string expected)
        {
            var current = (await service.GetRecommendationsAsync(key.LibraryId, id))!;
            Assert.Equal(expected, current.Status);
            Assert.Equal(19, current.Tracks.Count);
            Assert.DoesNotContain(current.Tracks, track => track.Id == "1");
        }

        await SetGenerationStateAsync(id, "running", "2026-10-09T11:55:00Z", "2026-10-09T11:55:00Z");
        await AssertStatusAsync("running");
        await SetGenerationStateAsync(id, "running", "2026-10-09T11:29:00Z", "2026-10-09T11:29:00Z");
        await AssertStatusAsync("retry_scheduled");
        await SetGenerationStateAsync(id, "failed", null, "2026-10-09T11:55:00Z");
        await AssertStatusAsync("retry_scheduled");
        await SetGenerationStateAsync(id, "failed", null, "2026-10-09T11:40:00Z");
        await AssertStatusAsync("failed");
        var failedRead = (await service.GetRecommendationsAsync(key.LibraryId, id))!;
        Assert.Contains("failed", failedRead.Message!, StringComparison.OrdinalIgnoreCase);
        await SetGenerationStateAsync(id, "completed", null, "2026-10-09T11:55:00Z", reasonCode: null);
        await AssertStatusAsync("unavailable");
    }

    [Fact]
    public async Task TerminalShortfallStopsRetryingAndReportsReplacementFailed()
    {
        var clock = new ArtworkClock(12);
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var quotas = new Dictionary<string, int> { ["deezer"] = 20 };
        var rows = Enumerable.Range(1, 20).Select(n => new RecommendationTrackDto(n.ToString(), "Track " + n, 180, "", n,
            new("a" + n, "Artist " + n), new("b" + n, "Album " + n, ""), RecommendationOrigin: "deezer")).ToArray();
        var diagnostics = new DailyRecommendationDiagnosticsDto(80, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int> { ["deezer"] = 0 }, 20, 0,
            InitialSelectionPublished: true, PublishedTrackIds: rows.Select(track => track.Id).ToArray());
        var payload = JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(), Tracks = rows,
            TrackCount = 20, Allocations = quotas, AiFilterMode = DailyRecommendationAiFilterMode.Allow, Diagnostics = diagnostics,
            ReasonCodes = new[] { "daily_seeds_exhausted" } });
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, DailyPoolSource, id, $"v1:{day:yyyyMMdd}", payload));
        var service = Service(clock);
        var rejected = (await service.RejectRecommendationTrackAsync(new(key.LibraryId, Folder.Id, id, "1", null, "Track 1", "Artist 1")))!;
        Assert.Equal("queued", rejected.Status);
        Assert.Equal(19, rejected.Tracks.Count);

        // The deferred refill fails terminally (supply exhausted) and the pool carries the
        // matching reason: the state becomes terminal and the read stops offering retries.
        await SetGenerationStateAsync(id, "failed", null, "2026-10-09T11:55:00Z", reasonCode: "daily_seeds_exhausted");
        var current = (await service.GetRecommendationsAsync(key.LibraryId, id))!;
        Assert.Equal("replacement_failed", current.Status);
        Assert.Equal(19, current.Tracks.Count);
        Assert.DoesNotContain(current.Tracks, track => track.Id == "1");
        Assert.Contains("no eligible songs", current.Message!, StringComparison.OrdinalIgnoreCase);
        // The worker must not pick the terminal request up again.
        Assert.False(await service.HasDueManualDailyReplacementAsync(CancellationToken.None));
        Assert.Equal(0, await service.ProcessDueManualDailyReplacementsAsync(CancellationToken.None));
        var stable = (await service.GetRecommendationsAsync(key.LibraryId, id))!;
        Assert.Equal("replacement_failed", stable.Status);
        Assert.Equal(19, stable.Tracks.Count);
    }

    [Fact]
    public async Task ManualRejectionCommitIsAtomicAndRetryableWhenTheWriteFails()
    {
        var clock = new ArtworkClock(12);
        var (payload, key) = await PublishFrozenSelectionAsync(clock);
        var id = key.StationId;
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath))
        {
            await connection.OpenAsync();
            await using var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER fail_rejection_commit
                BEFORE INSERT ON playlist_track_candidate_cache
                WHEN NEW.source = 'recommendations-exposure-history'
                BEGIN SELECT RAISE(ABORT, 'injected commit failure'); END;
                """;
            await trigger.ExecuteNonQueryAsync();
        }
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Service(clock).RejectRecommendationTrackAsync(
                new(Folder.LibraryId!.Value, Folder.Id, id, "1", null, "Song 1", "Artist 1")));
        }
        finally
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath);
            await connection.OpenAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TRIGGER IF EXISTS fail_rejection_commit;";
            await drop.ExecuteNonQueryAsync();
        }

        // Nothing landed: no rejection row, the frozen pool is byte-identical, no refill queued.
        Assert.DoesNotContain("1", await Repository.GetRecommendationRejectedTrackIdsAsync(Folder.LibraryId!.Value, Folder.Id, id));
        Assert.Equal(payload, (await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id))!.CandidatesJson);
        Assert.Equal("completed", (await Repository.GetRecommendationGenerationStateAsync(key.LibraryId, key.FolderId, id, key.TargetDay))!.Status);

        // The same request is safe to retry once the failure clears.
        var rejected = (await Service(clock).RejectRecommendationTrackAsync(
            new(Folder.LibraryId!.Value, Folder.Id, id, "1", null, "Song 1", "Artist 1")))!;
        Assert.Equal(59, rejected.Tracks.Count);
        Assert.DoesNotContain(rejected.Tracks, track => track.Id == "1");
        Assert.Contains("1", await Repository.GetRecommendationRejectedTrackIdsAsync(Folder.LibraryId!.Value, Folder.Id, id));
    }

    [Fact]
    public async Task ConcurrentManualRejectionsBothStayRejected()
    {
        var clock = new ArtworkClock(12);
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var rows = Enumerable.Range(1, 90).Select(n => new RecommendationTrackDto(n.ToString(), "Song " + n, 180, "", n,
            new("a" + n, "Artist " + n), new("b" + n, "Album " + n, ""), RecommendationOrigin: "deezer")).ToArray();
        var diagnostics = new DailyRecommendationDiagnosticsDto(90, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), 60, 30,
            InitialSelectionPublished: true, PublishedTrackIds: rows.Take(60).Select(track => track.Id).ToArray());
        var payload = JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(), Tracks = rows,
            TrackCount = 60, Allocations = new Dictionary<string, int> { ["deezer"] = 60 }, Status = "ready",
            AiFilterMode = DailyRecommendationAiFilterMode.Allow, Diagnostics = diagnostics });
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, DailyPoolSource, id, $"v1:{day:yyyyMMdd}", payload));

        var service = Service(clock);
        var results = await Task.WhenAll(
            service.RejectRecommendationTrackAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "7", null, "Song 7", "Artist 7")),
            service.RejectRecommendationTrackAsync(new(Folder.LibraryId.Value, Folder.Id, id, "42", null, "Song 42", "Artist 42")));
        Assert.All(results, result => Assert.Equal(60, result!.Tracks.Count));
        var final = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(60, final.Tracks.Count);
        Assert.DoesNotContain(final.Tracks, track => track.Id is "7" or "42");
        var rejectedIds = await Repository.GetRecommendationRejectedTrackIdsAsync(Folder.LibraryId.Value, Folder.Id, id);
        Assert.Contains("7", rejectedIds);
        Assert.Contains("42", rejectedIds);
    }

    private sealed record DeezerRefillHarness(
        DeezSpoTagSettingsService Settings,
        DeezSpoTag.Integrations.Deezer.DeezerSessionManager Session,
        DeezSpoTag.Integrations.Deezer.DeezerGatewayService Gateway,
        DeezSpoTag.Integrations.Deezer.DeezerClient Client,
        DeezSpoTag.Services.Download.DownloadDedupeService Dedupe,
        DailyHttpState HttpState) : IDisposable
    {
        public void Dispose()
        {
            Client.Dispose();
            Gateway.Dispose();
            Session.Dispose();
        }
    }

    private async Task<DeezerRefillHarness> BuildDeezerRefillHarnessAsync(int trackCount)
    {
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var value = settings.LoadSettings();
        value.DailyRecommendations = new() { TrackCount = trackCount, ShazamEnabled = false, ShazamTrackCount = 0,
            DeezerEnabled = true, DeezerTrackCount = trackCount, SpotifyEnabled = false, SpotifyTrackCount = 0,
            TidalEnabled = false, TidalTrackCount = 0 };
        settings.SaveSettings(value);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<80)
                INSERT INTO artist(id,name) SELECT n,'Local artist '||n FROM numbers;
                INSERT INTO album(id,artist_id,title) SELECT id,id,'Owned album' FROM artist;
                INSERT INTO track(id,album_id,title,deezer_id,duration_ms) SELECT id,id,'Owned song '||id,CAST(id AS TEXT),180000 FROM artist;
                INSERT INTO audio_file(id,path,folder_id) SELECT id,'/fixture/'||id||'.flac',@folder FROM artist;
                INSERT INTO track_local(track_id,audio_file_id) SELECT id,id FROM artist;
                """;
            command.Parameters.AddWithValue("folder", Folder.Id);
            await command.ExecuteNonQueryAsync();
        }
        var httpState = new DailyHttpState();
        var session = new DeezSpoTag.Integrations.Deezer.DeezerSessionManager(
            NullLogger<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>.Instance, () => value, () => new DailyHandler(httpState)) { ApiToken = "test" };
        var gateway = new DeezSpoTag.Integrations.Deezer.DeezerGatewayService(NullLogger<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>.Instance);
        gateway.SetSessionManager(session);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Queue"] = "Data Source=" + Path.Combine(_root, "queue.db") }).Build();
        var queue = new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(config, NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
        typeof(DeezSpoTag.Services.Download.Queue.DownloadQueueRepository).GetField("_connectionString",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(queue, "Data Source=" + Path.Combine(_root, "queue.db"));
        var dedupe = new DeezSpoTag.Services.Download.DownloadDedupeService(queue, Repository,
            NullLogger<DeezSpoTag.Services.Download.DownloadDedupeService>.Instance, new DailyAmbiguityResolver());
        var client = new DeezSpoTag.Integrations.Deezer.DeezerClient(NullLogger<DeezSpoTag.Integrations.Deezer.DeezerClient>.Instance, session);
        return new DeezerRefillHarness(settings, session, gateway, client, dedupe, httpState);
    }

    private LibraryRecommendationService BuildHarnessService(DeezerRefillHarness harness, LibraryRepository repository, TimeProvider clock,
        Microsoft.Extensions.Logging.ILogger<LibraryRecommendationService>? logger = null)
        => new(new LibraryRecommendationService.LibraryRecommendationCollaborators
            { Repository = repository, Settings = harness.Settings, DeezerClient = harness.Client, DeezerGatewayService = harness.Gateway, DedupeService = harness.Dedupe },
            new EnvironmentFixture(), logger ?? NullLogger<LibraryRecommendationService>.Instance, timeProvider: clock);

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<LibraryRecommendationService>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }

    private async Task<string> PublishDeezerOnlyPoolAsync(DateOnly day, int count)
    {
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        // Published ids are not local seeds (real recommendations are songs outside the library),
        // and metadata mirrors the fake gateway's DailyRow shape so revalidation passes.
        var rows = Enumerable.Range(1, count).Select(n =>
        {
            var idNumber = 9000 + n;
            return new RecommendationTrackDto(idNumber.ToString(), "New song " + idNumber, 180, "US000" + idNumber.ToString("D7"), idNumber,
                new(idNumber.ToString(), "New artist " + idNumber), new(idNumber.ToString(), "New album " + idNumber, ""), RecommendationOrigin: "deezer");
        }).ToArray();
        var diagnostics = new DailyRecommendationDiagnosticsDto(80, new Dictionary<string, int>(), new Dictionary<string, int>(),
            new Dictionary<string, int>(), new Dictionary<string, string>(), new Dictionary<string, int>(), count, 0,
            InitialSelectionPublished: true, PublishedTrackIds: rows.Select(track => track.Id).ToArray());
        var payload = JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = rows,
            TrackCount = count, Allocations = new Dictionary<string, int> { ["deezer"] = count }, Status = "ready",
            AiFilterMode = DailyRecommendationAiFilterMode.Allow, Diagnostics = diagnostics });
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, DailyPoolSource, id, $"v1:{day:yyyyMMdd}", payload));
        return id;
    }

    [Fact]
    public async Task DeferredRefillKeepsSurvivorsVisibleWhileProviderIsBlockedAndCompletesAfterRestart()
    {
        using var configScope = new TestConfigRootScope(_root);
        var harness = await BuildDeezerRefillHarnessAsync(trackCount: 20);
        using var _ = harness;
        var clock = new FrozenClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = await PublishDeezerOnlyPoolAsync(day, count: 20);
        var rejectingService = BuildHarnessService(harness, Repository, clock);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var rejected = (await rejectingService.RejectRecommendationTrackAsync(
            new(Folder.LibraryId!.Value, Folder.Id, id, "9001", null, "New song 9001", "New artist 9001")))!;
        stopwatch.Stop();
        Assert.Equal(19, rejected.Tracks.Count);
        Assert.Equal("queued", rejected.Status);
        Assert.Equal(0, harness.HttpState.MixRequests);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"Rejection waited {stopwatch.Elapsed} even though the provider was never called.");

        // Restart: a brand-new repository and service over the same database claim the request.
        var restartedConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Library"] = "Data Source=" + DatabasePath }).Build();
        var restartedRepository = new LibraryRepository(restartedConfig, NullLogger<LibraryRepository>.Instance);
        var restartedService = BuildHarnessService(harness, restartedRepository, clock);
        harness.HttpState.MixGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processing = restartedService.ProcessDueManualDailyReplacementsAsync(CancellationToken.None);
        await harness.HttpState.MixEntered.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(processing.IsCompleted, "The refill should still be waiting on the blocked provider.");

        var whileBlocked = (await restartedService.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(19, whileBlocked.Tracks.Count);
        Assert.DoesNotContain(whileBlocked.Tracks, track => track.Id == "9001");
        Assert.Equal("running", whileBlocked.Status);

        harness.HttpState.MixGate.TrySetResult();
        Assert.Equal(1, await processing.WaitAsync(TimeSpan.FromMinutes(3)));
        var completed = (await restartedService.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("ready", completed.Status);
        Assert.Equal(20, completed.Tracks.Count);
        Assert.DoesNotContain(completed.Tracks, track => track.Id == "9001");
        // Survivors keep their published relative order; the replacement fills the vacant slot.
        var survivorOrder = completed.Tracks.Select(track => track.Id).Where(trackId => rejected.Tracks.Any(survivor => survivor.Id == trackId)).ToArray();
        Assert.Equal(rejected.Tracks.Select(track => track.Id).ToArray(), survivorOrder);
        Assert.Equal("completed", (await restartedRepository.GetRecommendationGenerationStateAsync(
            Folder.LibraryId!.Value, Folder.Id, id, day))!.Status);
    }

    [Fact]
    public async Task DeferredRefillRetriesAfterProviderFailureAndStopsAtMidnight()
    {
        using var configScope = new TestConfigRootScope(_root);
        var harness = await BuildDeezerRefillHarnessAsync(trackCount: 20);
        using var _ = harness;
        var clock = new FrozenClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = await PublishDeezerOnlyPoolAsync(day, count: 20);
        var service = BuildHarnessService(harness, Repository, clock);
        await service.RejectRecommendationTrackAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "9001", null, "New song 9001", "New artist 9001"));

        // Provider outage: the background attempt fails, the survivors stay visible, and the
        // state is due for retry once the retry delay has elapsed.
        harness.HttpState.FailMix = true;
        Assert.Equal(1, await service.ProcessDueManualDailyReplacementsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(3)));
        var failedState = (await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId!.Value, Folder.Id, id, day))!;
        Assert.Equal("failed", failedState.Status);
        await SetGenerationStateAsync(id, "failed", null, "2026-10-09T11:40:00Z");
        var failedRead = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("failed", failedRead.Status);
        Assert.Equal(19, failedRead.Tracks.Count);
        Assert.DoesNotContain(failedRead.Tracks, track => track.Id == "9001");

        // Provider healed: the due retry refills the slot.
        harness.HttpState.FailMix = false;
        Assert.Equal(1, await service.ProcessDueManualDailyReplacementsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(3)));
        var healed = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("ready", healed.Status);
        Assert.Equal(20, healed.Tracks.Count);
        Assert.DoesNotContain(healed.Tracks, track => track.Id == "9001");

        // Midnight: a refill queued for yesterday is never processed into today's playlist.
        var lateClock = new FrozenClock(new DateTimeOffset(2026, 10, 10, 23, 50, 0, TimeSpan.Zero));
        var lateDay = DateOnly.FromDateTime(lateClock.GetLocalNow().DateTime);
        var lateId = await PublishDeezerOnlyPoolAsync(lateDay, count: 20);
        var lateService = BuildHarnessService(harness, Repository, lateClock);
        await lateService.RejectRecommendationTrackAsync(new(Folder.LibraryId!.Value, Folder.Id, lateId, "9001", null, "New song 9001", "New artist 9001"));
        var afterMidnight = BuildHarnessService(harness, Repository,
            new FrozenClock(new DateTimeOffset(2026, 10, 11, 0, 10, 0, TimeSpan.Zero)));
        Assert.Equal(0, await afterMidnight.ProcessDueManualDailyReplacementsAsync(CancellationToken.None));
        Assert.Equal("pending", (await Repository.GetRecommendationGenerationStateAsync(
            Folder.LibraryId!.Value, Folder.Id, lateId, lateDay))!.Status);
        Assert.Null(await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, lateId + ":day:20261011"));
    }

    [Fact]
    public async Task StaleRefillCannotResurrectAConcurrentlyRejectedSong()
    {
        using var configScope = new TestConfigRootScope(_root);
        var harness = await BuildDeezerRefillHarnessAsync(trackCount: 20);
        using var _ = harness;
        var clock = new FrozenClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = await PublishDeezerOnlyPoolAsync(day, count: 20);
        var refillingService = BuildHarnessService(harness, Repository, clock);
        await refillingService.RejectRecommendationTrackAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "9001", null, "New song 9001", "New artist 9001"));

        // The worker claims the refill and blocks inside the provider call.
        harness.HttpState.MixGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processing = refillingService.ProcessDueManualDailyReplacementsAsync(CancellationToken.None);
        await harness.HttpState.MixEntered.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // While that attempt runs, the user rejects a second song. The rejection wins.
        var rejectingService = BuildHarnessService(harness, Repository, clock);
        var rejected = (await rejectingService.RejectRecommendationTrackAsync(
            new(Folder.LibraryId!.Value, Folder.Id, id, "9002", null, "New song 9002", "New artist 9002")))!;
        Assert.Equal(18, rejected.Tracks.Count);
        Assert.DoesNotContain(rejected.Tracks, track => track.Id is "9001" or "9002");

        // The blocked attempt is now stale: release the provider and let it finish. Its result
        // must not overwrite the newer rejection or resurrect either rejected song.
        harness.HttpState.MixGate.TrySetResult();
        var result = await processing.WaitAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(1, result);
        var state = (await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId!.Value, Folder.Id, id, day))!;
        Assert.Equal("pending", state.Status);
        Assert.Equal("manual-replacement", state.ReasonCode);

        // A fresh service instance (as after a restart) sees the newest frozen playlist.
        var freshRepository = new LibraryRepository(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Library"] = "Data Source=" + DatabasePath }).Build(),
            NullLogger<LibraryRepository>.Instance);
        var freshService = BuildHarnessService(harness, freshRepository, clock);
        var served = (await freshService.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(18, served.Tracks.Count);
        Assert.DoesNotContain(served.Tracks, track => track.Id is "9001" or "9002");
        var survivorIds = served.Tracks.Select(track => track.Id).ToArray();
        Assert.Equal(rejected.Tracks.Select(track => track.Id).ToArray(), survivorIds);

        // The superseded refill's own completion must have written nothing that resurrects a
        // rejected song in the persisted dated pool.
        var stored = await Repository.GetPlaylistTrackCandidateCacheAsync(DailyPoolSource, id + $":day:{day:yyyyMMdd}");
        Assert.NotNull(stored);
        using var document = JsonDocument.Parse(stored.CandidatesJson);
        Assert.DoesNotContain(document.RootElement.GetProperty("Tracks").EnumerateArray(),
            track => track.GetProperty("Id").GetString() is "9001" or "9002");
    }

    [Fact]
    public async Task TenThousandTrackFolderSelectionStaysBoundedAndSecondFolderContributesNoSeeds()
    {
        using var configScope = new TestConfigRootScope(_root);
        // A 10,000-track local library in this folder and a second folder in the same library.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath))
        {
            await connection.OpenAsync();
            var statements = new[]
            {
                """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<10000)
                INSERT INTO artist(id,name) SELECT 200000+n,'Bulk artist '||n FROM numbers;
                """,
                """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<10000)
                INSERT INTO album(id,artist_id,title) SELECT 200000+n,200000+n,'Bulk album '||n FROM numbers;
                """,
                """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<10000)
                INSERT INTO track(id,album_id,title,deezer_id,duration_ms) SELECT 200000+n,200000+n,'Bulk song '||n,CAST(200000+n AS TEXT),180000 FROM numbers;
                """,
                """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<10000)
                INSERT INTO audio_file(id,path,folder_id) SELECT 200000+n,'/fixture/bulk/'||n||'.flac',@folder FROM numbers;
                """,
                """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<10000)
                INSERT INTO track_local(track_id,audio_file_id) SELECT 200000+n,200000+n FROM numbers;
                """,
            };
            foreach (var statement in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = statement;
                command.Parameters.AddWithValue("folder", Folder.Id);
                await command.ExecuteNonQueryAsync();
            }
        }
        var second = await Repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: _root + "-second", DisplayName: "Second", Enabled: true, LibraryName: "Music", DesiredQuality: "flac",
            ConvertEnabled: false, ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile"));
        Assert.Equal(Folder.LibraryId, second.LibraryId);
        var secondSeeds = await Repository.GetRecommendationSeedTracksForLibraryScopeAsync(Folder.LibraryId!.Value, second.Id);
        Assert.Empty(secondSeeds);

        var seedStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var seeds = await Repository.GetRecommendationSeedTracksForLibraryScopeAsync(Folder.LibraryId.Value, Folder.Id);
        seedStopwatch.Stop();
        Assert.True(seeds.Count >= 10_000, $"Expected at least 10,000 seeds, got {seeds.Count}.");
        Assert.Equal(seeds.Count, seeds.Select(seed => seed.TrackId).Distinct().Count());
        Output.WriteLine($"Seed query at {seeds.Count} seeds: {seedStopwatch.Elapsed.TotalMilliseconds:F0} ms.");

        // Selection stage: diversify 10,000 candidates into the 20-slot visible playlist.
        var candidates = seeds.Select(seed => new RecommendationTrackDto(seed.DeezerTrackId ?? seed.TrackId.ToString(), seed.Title, 180, seed.Isrc ?? "", 0,
            new(seed.TrackId.ToString(), seed.Artist), new(seed.TrackId.ToString(), seed.Album, ""), RecommendationOrigin: "deezer")).ToList();
        var selectionStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var selection = LibraryRecommendationService.BuildSavedDailySelection(candidates,
            new Dictionary<string, int> { ["deezer"] = 20 }, 20, new DateOnly(2026, 10, 9), null, null, artistCap: 1, albumCap: 1);
        selectionStopwatch.Stop();
        Assert.Equal(20, selection.Count);
        Assert.Equal(20, selection.Select(track => track.Artist.Id).Distinct().Count());
        Output.WriteLine($"Selection over {candidates.Count} candidates: {selectionStopwatch.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.True(seedStopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Seed query took {seedStopwatch.Elapsed}.");
        Assert.True(selectionStopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Selection took {selectionStopwatch.Elapsed}.");
    }

    [Fact]
    public async Task InterruptedActiveRefillRecoversAfterRestartAndLateAttemptCannotPublish()
    {
        using var configScope = new TestConfigRootScope(_root);
        var harness = await BuildDeezerRefillHarnessAsync(trackCount: 20);
        using var _ = harness;
        var clock = new FrozenClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = await PublishDeezerOnlyPoolAsync(day, count: 20);
        var firstService = BuildHarnessService(harness, Repository, clock);
        await firstService.RejectRecommendationTrackAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "9001", null, "New song 9001", "New artist 9001"));

        // Attempt one claims the refill and blocks inside the provider call; the process is
        // then "lost" (the task is abandoned, as on shutdown) while the claim is still fresh.
        harness.HttpState.MixGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lostAttempt = firstService.ProcessDueManualDailyReplacementsAsync(CancellationToken.None);
        await harness.HttpState.MixEntered.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // The lost attempt's claim is aged out (as a 30-minute lease expiry would be), then a
        // restarted service instance claims the same persisted request.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE recommendation_generation_state SET started_at_utc='1990-01-01T00:00:00Z' WHERE station_id=@station";
            command.Parameters.AddWithValue("station", id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var restartedService = BuildHarnessService(harness, Repository, clock);
        var recovered = restartedService.ProcessDueManualDailyReplacementsAsync(CancellationToken.None);
        await harness.HttpState.MixEntered.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // Release the provider for the restarted attempt; it completes and publishes.
        harness.HttpState.MixGate.TrySetResult();
        Assert.Equal(1, await recovered.WaitAsync(TimeSpan.FromMinutes(3)));
        var healed = (await restartedService.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("ready", healed.Status);
        Assert.Equal(20, healed.Tracks.Count);
        Assert.DoesNotContain(healed.Tracks, track => track.Id == "9001");

        // The abandoned attempt's blocked provider call now returns. Its late result must not
        // republish or mark anything failed: the newer attempt already completed the day.
        var afterLost = (await restartedService.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("ready", afterLost.Status);
        Assert.Equal(20, afterLost.Tracks.Count);
        Assert.DoesNotContain(afterLost.Tracks, track => track.Id == "9001");
        try { await lostAttempt; } catch (LibraryRecommendationService.RecommendationAttemptSupersedException) { }
        var final = (await restartedService.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(20, final.Tracks.Count);
        Assert.Equal(healed.Tracks.Select(track => track.Id), final.Tracks.Select(track => track.Id));
    }

    [Fact]
    public async Task AllDisabledReturnsPausedStateAndDoesNotQueueDailyGeneration()
    {
        using var scope = new TestConfigRootScope(_root);
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var value = settings.LoadSettings();
        value.DailyRecommendations = new() { ShazamEnabled = false, ShazamTrackCount = 0, DeezerEnabled = false, DeezerTrackCount = 0,
            SpotifyEnabled = false, SpotifyTrackCount = 0, TidalEnabled = false, TidalTrackCount = 0 };
        settings.SaveSettings(value);
        var service = Service(settings: settings);
        var day = DateOnly.FromDateTime(DateTime.Now);
        await service.RefreshDailyRecommendationsForDateAsync(day, "test", System.Threading.CancellationToken.None);
        var result = (await service.GetRecommendationsAsync(Folder.LibraryId!.Value, folderId: Folder.Id))!;
        Assert.Equal("disabled", result.Status);
        Assert.Empty(result.Tracks);
        Assert.Contains("Enable a source", result.Message!);
        Assert.Null(await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, result.Station.Id, day));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(50)]
    [InlineData(100)]
    public async Task WeeklySavedPolicyControlsDefaultServingAndSmallerView(int count)
    {
        var id = $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{LibraryRecommendationService.WeeklyMissingType}";
        var rows = Enumerable.Range(1, count).Select(n => new RecommendationTrackDto(n.ToString(), "Track " + n, 180, "", n,
            new("artist" + n, "Artist " + n), new("album", "Album", ""), "spotify", SeedArtistId: "artist" + n)).ToArray();
        var station = new RecommendationStationDto(id, "Weekly", "Weekly", "spotify", "Music", count);
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id, $"v1:{Monday:yyyyMMdd}",
            JsonSerializer.Serialize(new RecommendationDetailDto(station, rows, DateTimeOffset.UtcNow, WeeklyTrackCount: count, SeedScopeKey: id)), 0, null, null, true);
        var result = (await Service().GetRecommendationsAsync(Folder.LibraryId!.Value, id))!;
        Assert.Equal(count, result.Tracks.Count);
        Assert.Equal(count, result.WeeklyTrackCount);
        var smaller = (await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id, limit: 10))!;
        Assert.Equal(10, smaller.Tracks.Count);
        Assert.Equal(count, smaller.WeeklyTrackCount);
    }

    [Theory]
    [InlineData(12, "generating")]
    [InlineData(20, "generating")]
    [InlineData(23, "generating")]
    public async Task InitialPartialSavedDailySelectionRemainsPrivateAfterRestart(int hour, string expectedStatus)
    {
        var clock = new ArtworkClock(hour);
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var rows = Enumerable.Range(1, 10).Select(n => new RecommendationTrackDto(n.ToString(), "Track " + n, 180, "", n,
            new("artist" + n, "Artist " + n), new("album", "Album", ""), RecommendationOrigin: "deezer")).ToArray();
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-daily-pool", id,
            $"v1:{day:yyyyMMdd}", JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow(), Tracks = rows, TrackCount = 20,
                Allocations = new Dictionary<string, int> { ["deezer"] = 10, ["tidal"] = 10 }, Status = "partial" })));
        var result = (await Service(clock).GetRecommendationsAsync(key.LibraryId, id))!;
        Assert.Empty(result.Tracks);
        Assert.Equal(expectedStatus, result.Status);
        Assert.Contains("tidal", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(20, result.DailyTrackCount);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(50)]
    [InlineData(100)]
    public async Task SavedDailyCountAndAllocationsSurviveRestartAndRejection(int total)
    {
        var day = DateOnly.FromDateTime(DateTime.Now);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var quotas = new Dictionary<string, int> { ["shazam"] = total / 2, ["deezer"] = total / 2 };
        var tracks = quotas.SelectMany((pair, source) => Enumerable.Range(1, pair.Value * 3).Select(i =>
            new RecommendationTrackDto((source * 1000 + i).ToString(), "Track " + i, 180, "", i,
                new("artist" + i, "Artist " + i), new("album", "Album", ""), RecommendationOrigin: pair.Key))).ToArray();
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-daily-pool", id,
            $"v1:{day:yyyyMMdd}", JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = tracks, TrackCount = total, Allocations = quotas })));
        var first = (await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal(total, first.Tracks.Count);
        Assert.Equal(total, first.DailyTrackCount);
        Assert.Equal(total / 2, first.Tracks.Count(t => t.RecommendationOrigin == "shazam"));
        var rejected = first.Tracks.First(t => t.RecommendationOrigin == "shazam");
        var after = (await Service().RejectRecommendationTrackAsync(new(Folder.LibraryId.Value, Folder.Id, id,
            rejected.Id, null, rejected.Title, rejected.Artist.Name)))!;
        Assert.Equal(total, after.Tracks.Count);
        Assert.DoesNotContain(after.Tracks, t => t.Id == rejected.Id);
        Assert.Equal(total / 2, after.Tracks.Count(t => t.RecommendationOrigin == "shazam"));
        Assert.Equal(total / 2, after.Tracks.Count(t => t.RecommendationOrigin == "deezer"));
        var smaller = (await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id, limit: 10))!;
        Assert.Equal(10, smaller.Tracks.Count);
        Assert.Equal(total, smaller.DailyTrackCount);
    }

    [Fact]
    public async Task SourceShortageIsReportedInsteadOfSuccessfulGeneration()
    {
        var clock = new ArtworkClock();
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        await Repository.FailRecommendationGenerationAsync(key, "shazam_allocation_incomplete", "shazam_allocation_incomplete");
        var detail = (await Service(clock).GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("failed", detail.Status);
        Assert.Empty(detail.Tracks);
        Assert.Contains("shazam_allocation_incomplete", detail.ReasonCodes!);
        Assert.Contains("Shazam", detail.Message!);
    }
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recommendation-cache-" + Guid.NewGuid().ToString("N"));
    internal LibraryRepository Repository { get; private set; } = null!;
    internal FolderDto Folder { get; private set; } = null!;
    internal string DatabasePath => Path.Combine(_root, "library.db");
    internal LibraryRecommendationService Service(TimeProvider? clock = null, DeezSpoTagSettingsService? settings = null) => new(
        new LibraryRecommendationService.LibraryRecommendationCollaborators { Repository = Repository, Settings = settings },
        new EnvironmentFixture(), NullLogger<LibraryRecommendationService>.Instance, timeProvider: clock);
    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_root, "library.db") }).Build();
        await new LibraryDbService(config, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        Repository = new(config, NullLogger<LibraryRepository>.Instance);
        Folder = await Repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: _root, DisplayName: "Music", Enabled: true, LibraryName: "Music", DesiredQuality: "flac",
            ConvertEnabled: false, ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile"));
    }
    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
        return Task.CompletedTask;
    }
    internal async Task<string> SeedWeekly(DateOnly week, string type = LibraryRecommendationService.WeeklyMissingType)
    {
        var id = $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{type}";
        var track = new RecommendationTrackDto("0123456789abcdefghijkl", "Saved track", 180, "", 1,
            new("artist", "Artist"), new("album", "Album", ""), "spotify", MappingStatus: "awaiting_isrc");
        var detail = new RecommendationDetailDto(new(id, "Weekly", "", type, null, 1, Cadence: "weekly"), [track], DateTimeOffset.UtcNow.AddDays(-7), SeedScopeKey: id);
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id,
            $"v1:{week:yyyyMMdd}", JsonSerializer.Serialize(detail), 0, null, null, true);
        return id;
    }
    internal static DateOnly Monday => DateOnly.FromDateTime(DateTime.Now).AddDays(-(((int)DateTime.Now.DayOfWeek + 6) % 7));

    [Fact]
    public async Task RefreshDailyArtworkReplacesRepeatedSavedImagesWithoutChangingTracks()
    {
        var webRoot = Path.Combine(_root, "web");
        foreach (var variant in new[] { "a", "b" })
        {
            var directory = Path.Combine(webRoot, "images", "recommendations", variant);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Friday.jpg"), "image fixture");
        }
        var second = await Repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: Folder.RootPath + "-second", DisplayName: "Second", Enabled: true, LibraryName: "Music", DesiredQuality: "flac",
            ConvertEnabled: false, ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile"));
        foreach (var folder in new[] { Folder, second })
        {
            var id = $"daily-rotation:l{folder.LibraryId}:f{folder.Id}";
            var track = new RecommendationTrackDto(folder.Id.ToString(), "Saved song", 180, "", 1, new("artist", "Artist"), new("album", "Album", ""));
            await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id, "v1:20261009",
                JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = new[] { track }, StationImageUrl = "/repeated.jpg" }), 0, null, null, true);
        }
        var service = new LibraryRecommendationService(new LibraryRecommendationService.LibraryRecommendationCollaborators { Repository = Repository },
            new EnvironmentFixture { WebRootPath = webRoot }, NullLogger<LibraryRecommendationService>.Instance,
            timeProvider: new ArtworkClock());
        var daily = (await service.GetStationsAsync(Folder.LibraryId!.Value)).Where(s => s.Type == LibraryRecommendationService.RecommendationSourceId).ToArray();
        Assert.Equal(2, daily.Length);
        Assert.Equal(2, daily.Select(s => s.ImageUrl).Distinct().Count());
        Assert.All(daily, s => Assert.StartsWith("/images/recommendations/", s.ImageUrl));
        foreach (var folder in new[] { Folder, second })
        {
            var response = await service.GetRecommendationsAsync(folder.LibraryId!.Value, $"daily-rotation:l{folder.LibraryId}:f{folder.Id}");
            Assert.Equal(folder.Id.ToString(), Assert.Single(response!.Tracks).Id);
        }
    }

    private sealed class ArtworkClock(int hour = 12) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 9, hour, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public async Task RenamedLibraryWidePoolIsNotServedAsAFolderSelection()
    {
        var id = await SeedWeekly(Monday);
        var saved = (await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id))!;
        var detail = JsonSerializer.Deserialize<RecommendationDetailDto>(saved.CandidatesJson)!;
        detail = detail with { Station = detail.Station with { Id = $"library:{Folder.LibraryId}:{LibraryRecommendationService.WeeklyMissingType}" } };
        await Repository.UpsertPlaylistTrackCandidateCacheAsync(saved.Source, id, saved.SnapshotId,
            JsonSerializer.Serialize(detail), 0, null, null, true);
        var response = await Service().GetRecommendationsAsync(Folder.LibraryId!.Value, id);
        Assert.Empty(response!.Tracks);
        Assert.Equal("waiting", response.Status);
    }

    [Fact]
    public async Task CorruptWeeklyCacheDoesNotPreventDailyCardsLoading()
    {
        var id = await SeedWeekly(Monday);
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id,
            $"v1:{Monday:yyyyMMdd}", "invalid json", 0, null, null, true);
        var stations = await Service().GetStationsAsync(Folder.LibraryId!.Value);
        Assert.Single(stations.Where(s => s.Type == LibraryRecommendationService.RecommendationSourceId));
        Assert.Contains(stations, s => s.Id == id && s.Status == "failed");
    }

    [Fact]
    public async Task CachedDailyCardsFollowFolderRenameWithoutReplacingTheirTracks()
    {
        var service = Service();
        var day = DateOnly.FromDateTime(DateTime.Now);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var track = new RecommendationTrackDto("12345", "Original daily song", 180, "", 1, new("artist", "Artist"), new("album", "Album", ""));
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id, $"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = new[] { track } }), 0, null, null, true);
        Assert.Equal("Recommendations - Music", (await service.GetRecommendationsAsync(Folder.LibraryId!.Value, id))!.Station.Name);
        await Repository.UpdateFolderAsync(Folder.Id, new LibraryRepository.FolderUpsertInput(
            RootPath: Folder.RootPath, DisplayName: "Renamed music", Enabled: true, LibraryName: Folder.LibraryName,
            DesiredQuality: "flac", ConvertEnabled: false, ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile"));
        var renamed = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("Recommendations - Renamed music", renamed.Station.Name);
        Assert.Equal("Renamed music", renamed.Station.Value);
        Assert.Equal(track.Id, Assert.Single(renamed.Tracks).Id);
    }

    [Fact]
    public async Task CardsUseConfiguredFolderNamesEvenWhenLibrariesHaveOtherNames()
    {
        Folder = (await Repository.UpdateFolderAsync(Folder.Id, new LibraryRepository.FolderUpsertInput(
            RootPath: Folder.RootPath, DisplayName: "My renamed songs", Enabled: true,
            LibraryName: "Ignored rename", DesiredQuality: "flac", ConvertEnabled: false,
            ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile")))!;
        var second = await Repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            RootPath: Folder.RootPath + "-second", DisplayName: "Other songs", Enabled: true,
            LibraryName: "Music", DesiredQuality: "flac", ConvertEnabled: false,
            ConvertFormat: null, ConvertBitrate: null, AutoTagProfileId: "test-profile"));
        Assert.Equal(Folder.LibraryId, second.LibraryId);
        var stations = await Service().GetStationsAsync(Folder.LibraryId!.Value);
        Assert.Equal(6, stations.Count);
        Assert.All(stations, s => Assert.Contains(s.Value, new[] { Folder.DisplayName, second.DisplayName }));
        Assert.All(stations, s => Assert.Equal("Recommendations - " + s.Value, s.Name));
        var id = await SeedWeekly(Monday);
        Assert.Null(await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id, second.Id));
    }

    [Fact]
    public async Task PreviousWeeklySnapshotIsVisibleWithoutStartingGeneration()
    {
        var id = await SeedWeekly(Monday.AddDays(-7));
        var before = (await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id))!.CandidatesJson;
        var detail = await Service().GetRecommendationsAsync(Folder.LibraryId!.Value, id);
        Assert.Single(detail!.Tracks);
        Assert.Equal("refreshing", detail.Status);
        Assert.Contains("previous", detail.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{LibraryRecommendationService.WeeklyMissingType}", Monday));
        Assert.Equal(before, (await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id))!.CandidatesJson);
    }

    [Fact]
    public async Task CurrentCachedReadsDoNotUseUnconfiguredProviderOrDedupeDependencies()
    {
        var id = await SeedWeekly(Monday);
        var result = await Service().GetStationsAsync(Folder.LibraryId!.Value);
        Assert.Contains(result, s => s.Id == id && s.TrackCount == 1);
        Assert.Single((await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id))!.Tracks);
        Assert.Null(await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{LibraryRecommendationService.WeeklyMissingType}", Monday));
    }

    [Fact]
    public async Task StoredRejectionsRemoveCachedTracksWithoutChangingSnapshot()
    {
        var id = await SeedWeekly(Monday);
        await Repository.AddRecommendationRejectionAsync(new(Folder.LibraryId!.Value, Folder.Id, id, "spotify:track:0123456789abcdefghijkl", null, "Saved track", "Artist"));
        Assert.Empty((await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id))!.Tracks);
        Assert.Single(JsonSerializer.Deserialize<RecommendationDetailDto>((await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id))!.CandidatesJson)!.Tracks);
    }

    [Fact]
    public async Task CardsRenderBeforeSlowLibraryCompletes()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "auto-playlists.js"))) root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "auto-playlists.js"));
        var start = source.IndexOf("    var recommendationCardsRefreshTimer", StringComparison.Ordinal);
        var end = source.IndexOf("    async function resolveRecommendationLibraryIds()", start, StringComparison.Ordinal);
        var script = """
            const assert = require('node:assert/strict');
            function grid() { return { children: [], appendChild(card) { if (card.children) this.children.push(...card.children); else this.children.push(card); card.parent=this; }, replaceChildren() { this.children=[]; }, set innerHTML(v) { this.children=[]; } }; }
            const recommendationsGrid=grid(), missingGrid=grid(), similarGrid=grid(), recommendationsEmpty={hidden:true};
            const document={getElementById(id){return id==='weeklyMissingRecommendationsGrid'?missingGrid:similarGrid;},createDocumentFragment:grid};
            function renderRecommendationCard(station,libraryId) { return { id:station.id,dataset:{},remove(){this.parent.children=this.parent.children.filter(c=>c!==this);} }; }
            let configuredLibraries=[1,2];
            async function resolveRecommendationLibraryIds(){return configuredLibraries;}
            let slowResolve;
            const slow=new Promise(resolve=>slowResolve=resolve);
            let round=0;
            const response=id=>({ok:true,json:async()=>[{id,type:'daily',status:'ready'}]});
            let fetch=url=>url.endsWith('=1')?Promise.resolve(response('fast')):slow;
            """ + source[start..end] + """
            (async()=>{
                const load=loadRecommendations();
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(recommendationsGrid.children.length,1,'Fast cached library must render before slow request completes');
                slowResolve(response('slow'));
                await load;
                assert.deepEqual(recommendationsGrid.children.map(c=>c.id),['fast','slow']);
                fetch=async url=>{if(url.endsWith('=1'))await new Promise(r=>setTimeout(r,10));return response(url.endsWith('=1')?'fast':'slow');};
                await loadRecommendations();
                assert.deepEqual(recommendationsGrid.children.map(c=>c.id),['fast','slow'],'Daily order must survive reverse completion');
                fetch=async url=>{if(url.endsWith('=2'))throw new Error('offline');return response('new-fast');};
                await loadRecommendations();
                assert.deepEqual(recommendationsGrid.children.map(c=>c.id).sort(),['new-fast','slow'],'Failed library keeps its cached cards');
                clearTimeout(recommendationCardsRefreshTimer);
                let oldResolve;
                fetch=()=>new Promise(resolve=>{oldResolve=resolve;});
                // One shared pending response lets both old requests finish after the new load.
                const pending=new Promise(resolve=>{oldResolve=resolve;});
                fetch=()=>pending;
                const older=loadRecommendations();
                await new Promise(resolve=>setImmediate(resolve));
                fetch=async()=>response('newest');
                await loadRecommendations();
                oldResolve(response('outdated'));
                await older;
                assert.ok(recommendationsGrid.children.every(c=>c.id==='newest'),'Old responses must not replace newer cards');
                configuredLibraries=[1];
                await loadRecommendations();
                assert.equal(recommendationsGrid.children.length,1,'Removed scopes must disappear');
                configuredLibraries=null;
                await loadRecommendations();
                assert.equal(recommendationsGrid.children.length,1,'Discovery failure must preserve cached cards');
                configuredLibraries=[1];
                recommendationFolderScopes=new Set(['1:1']);
                recommendationsGrid.children[0].dataset.recommendationFolder='2';
                fetch=async()=>{throw new Error('offline');};
                await loadRecommendations();
                assert.equal(recommendationsGrid.children.length,0,'Disabled folder must disappear even when its shared library request fails');
                clearTimeout(recommendationCardsRefreshTimer);
            })().catch(error=>{clearTimeout(recommendationCardsRefreshTimer);console.error(error);process.exitCode=1;});
            """;
        var info = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        using var process = System.Diagnostics.Process.Start(info)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async Task RecommendationBootstrapRunsAfterStateIsDeclared()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "auto-playlists.js"))) root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "auto-playlists.js"));

        // The whole file is executed, including the real `if (hasRecommendationSection)
        // loadRecommendations();` bootstrap. CardsRenderBeforeSlowLibraryCompletes cannot cover
        // this: its slice starts at `var recommendationCardsRefreshTimer`, which is AFTER that
        // call site, so a bootstrap that runs before `let recommendationLoadGeneration = 0`
        // is initialized would reject with a ReferenceError there and leave the tab blank.
        const string harness = """
            const assert = require('node:assert/strict');
            function element(tag) {
                return {
                    tag, className: "", textContent: "", title: "", type: "", dataset: {},
                    children: [], hidden: false, addEventListener() {},
                    appendChild(child) {
                        if (child.parent) child.remove();
                        child.parent = this;
                        this.children.push(child);
                        return child;
                    },
                    remove() { if (this.parent) this.parent.children = this.parent.children.filter(child => child !== this); },
                    append(...items) { for (const item of items) this.appendChild(item); },
                    replaceChildren() { this.children = []; },
                    set innerHTML(value) { this.children = []; }
                };
            }
            const recommendationsGrid = element("div");
            const recommendationsEmpty = element("div");
            const weeklyMissingGrid = element("div");
            const weeklySimilarGrid = element("div");
            const document = {
                getElementById(id) {
                    if (id === "recommendationsGrid") return recommendationsGrid;
                    if (id === "recommendationsEmpty") return recommendationsEmpty;
                    if (id === "weeklyMissingRecommendationsGrid") return weeklyMissingGrid;
                    if (id === "weeklySimilarRecommendationsGrid") return weeklySimilarGrid;
                    return null; // playlist sections stay disabled
                },
                createElement: (tag) => element(tag)
            };
            const requests = [];
            async function fetch(url) {
                requests.push(url);
                if (url.includes("/api/library/folders")) return { ok: true, json: async () => [{ libraryId: 1 }] };
                if (url.includes("/api/library/recommendations/stations")) {
                    return { ok: true, json: async () => [{ id: "daily-rotation:l1:f1", type: "daily-rotation", name: "Recommendations - Music", status: "ready" }] };
                }
                return { ok: false, status: 404, json: async () => [] };
            }
            """;
        const string assertions = """
            (async () => {
                for (let i = 0; i < 50; i++) await new Promise(resolve => setImmediate(resolve));
                assert.ok(requests.some(url => url.includes("/api/library/folders")), 'The bootstrap must request the recommendation folder scope');
                assert.ok(requests.some(url => url.includes("/api/library/recommendations/stations")), 'The bootstrap must request station cards');
                assert.equal(recommendationsGrid.children.length, 1, 'The daily grid must render a station card');
                assert.equal(recommendationsEmpty.hidden, true, 'The empty state must hide once a card rendered');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;
        var script = harness + source + assertions;

        var info = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        using var process = System.Diagnostics.Process.Start(info)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Theory]
    [InlineData("refreshing")]
    [InlineData("ready")]
    public async Task RefreshNoticeDoesNotEraseSavedTrackRows(string status)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "DeezSpoTag.Web", "Views", "Tracklist"))) root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root.FullName, "DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml"));
        var begin = source.IndexOf("let recommendationReloadTimer;", StringComparison.Ordinal);
        var finish = source.IndexOf("function mapRecommendationsTracklist", begin, StringComparison.Ordinal);
        source = source[begin..finish] + "function mapRecommendationsTracklist";
        var script = """
const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const source=SOURCE;
const start=source.indexOf('let recommendationReloadTimer;');
const end=source.indexOf('function mapRecommendationsTracklist',start);
let emptied=0,notice='',hidden=true;
const status=STATUS;
const context={URLSearchParams,clearTimeout,setTimeout,tracklistSource:'recommendations',tracklistId:'library:1:weekly-missing-favourites',recommendationType:'',recommendationValue:'',tracklistLibraryId:1,
 fetch:async()=>({ok:true,json:async()=>({station:{cadence:'weekly'},tracks:[{id:'saved'}],generatedAtUtc:'2026-10-05T00:00:00Z',status,message:status==='ready'?'60/60 tracks. deezer: 20/20, spotify: 20/20, tidal: 20/20. 120 replacement suggestions available.':'Previous selection'})}),
 mapRecommendationsTracklist:p=>p,loadIgnoredTracks:async()=>{},renderTracklist:()=>{},setTracksEmptyMessage:()=>emptied++,
 document:{getElementById:()=>({set textContent(v){notice=v;},classList:{remove(){hidden=false;},add(){hidden=true;}}})}};
vm.createContext(context);vm.runInContext(source.slice(start,end),context);
(async()=>{await context.loadRecommendationsTracklist();vm.runInContext('clearTimeout(recommendationReloadTimer)',context);assert.equal(emptied,0,'A refresh message must not erase saved tracks');if(status==='ready'){assert.equal(hidden,true,'Ready selections must not display a success summary banner');assert.equal(notice,'');}else{assert.equal(hidden,false);assert.match(notice,/Previous selection/);}})().catch(e=>{console.error(e);process.exitCode=1;});
""".Replace("SOURCE", JsonSerializer.Serialize(source), StringComparison.Ordinal)
    .Replace("STATUS", JsonSerializer.Serialize(status), StringComparison.Ordinal);
        var info = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        using var process = System.Diagnostics.Process.Start(info)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async Task TracklistRedrawRebindsActivePlaybackAndAdjacentNavigation()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml"))) root = root.Parent;
        Assert.NotNull(root);
        var view = File.ReadAllText(Path.Combine(root.FullName, "DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml"));
        var start = view.IndexOf("const tracklistPlaybackState =", StringComparison.Ordinal);
        var end = view.IndexOf("async function playPausePreview", start, StringComparison.Ordinal);
        var stateSource = File.ReadAllText(Path.Combine(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "deezer-playback-state.js"));
        var script = """
            const assert=require('node:assert/strict');
            globalThis.window=globalThis;
            globalThis.localStorage={getItem:()=>null};
            function classes(){const values=new Set();return {add:v=>values.add(v),remove:v=>values.delete(v),contains:v=>values.has(v),toggle(v,on){on?values.add(v):values.delete(v);}};}
            function control(id,connected=true){
                const checkbox={dataset:{trackId:id,trackTitle:'Track '+id}};
                const row={dataset:{},classList:classes(),querySelector:selector=>selector==='.track-checkbox'?checkbox:button};
                const button={dataset:{},classList:classes(),textContent:'play_arrow',isConnected:connected,closest:()=>row,
                    getAttribute:()=>'',setAttribute(name,value){this[name]=value;},removeAttribute(name){delete this[name];}};
                return button;
            }
            const old=control('2',false),unrelated=control('1'),current=control('2'),next=control('3');
            const controls=[unrelated,current,next];
            const body={querySelectorAll:()=>controls.map(c=>c.closest('tr'))};
            for(const c of controls)c.closest('tr').parentElement=body;
            globalThis.document={querySelectorAll:selector=>selector.includes('.preview-controls')?controls:[]};
            """ + stateSource + view[start..end] + """
            let request=buildTracklistPlaybackRequest(old);
            old.dataset.playbackState='playing';
            window.DeezerUnifiedPlayback={getSession:()=>({key:'deezer:2',sourceKey:'deezer:2',playing:true}),getCurrentRequest:()=>request};
            const retained=request;
            restoreTracklistPlaybackControls();
            assert.equal(request,retained,'Keep the player session request rather than starting audio again');
            assert.equal(request.button,current);
            assert.equal(current.playing,'true');
            assert.equal(unrelated.playing,undefined,'Do not animate another recording');
            assert.equal(request.getNextRequest().key,'deezer:3','Navigation must use the new rows');
            request.onStateChange('paused');
            assert.equal(current.playing,undefined);
            request.onStateChange('playing');
            assert.equal(current.playing,'true');
            request.onStateChange('idle');
            assert.equal(current.playing,undefined);
            """;
        var info = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        using var process = System.Diagnostics.Process.Start(info)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async Task SavedDailyAndWeeklyCardsRenderWhileAnotherConnectionHoldsTheWriterLock()
    {
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var day = DateOnly.FromDateTime(DateTime.Now);
        var rows = Enumerable.Range(1, 60).Select(n => new RecommendationTrackDto(n.ToString(),
            "Saved song " + n, 180, "", n, new("artist" + n, "Artist " + n), new("album", "Album", ""),
            RecommendationOrigin: n <= 20 ? "deezer" : n <= 40 ? "spotify" : "tidal")).ToArray();
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id, $"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = rows,
                TrackCount = 60, Allocations = new Dictionary<string, int> { ["deezer"] = 20, ["spotify"] = 20, ["tidal"] = 20 },
                Status = "ready" }), 0, null, null, true);
        var missing = await SeedWeekly(Monday);
        var similar = await SeedWeekly(Monday, LibraryRecommendationService.WeeklySimilarType);
        await using var writer = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + DatabasePath);
        await writer.OpenAsync();
        await using var transaction = writer.BeginTransaction();
        var service = Service(); // No provider clients or dedupe service: this is the display path.
        var read = Task.Run(async () =>
        {
            var stations = await service.GetStationsAsync(Folder.LibraryId!.Value);
            Assert.Equal(60, Assert.Single(stations, s => s.Id == id).TrackCount);
            Assert.Equal(1, Assert.Single(stations, s => s.Id == missing).TrackCount);
            Assert.Equal(1, Assert.Single(stations, s => s.Id == similar).TrackCount);
            var detail = (await service.GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
            Assert.Equal(60, detail.Tracks.Count);
            Assert.Equal("ready", detail.Status);
            Assert.All(new[] { "deezer", "spotify", "tidal" }, source =>
                Assert.Equal(20, detail.Tracks.Count(t => t.RecommendationOrigin == source)));
        });
        try { await read.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            await transaction.RollbackAsync();
            // Let a failed pre-fix read unwind before the fixture database is removed.
            await read;
        }
    }

    [Fact]
    public async Task SavedDailyReadNeedsNoProviderOrDedupeAndDoesNotStartMissingWeeklyJobs()
    {
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var today = DateOnly.FromDateTime(DateTime.Now);
        var track = new RecommendationTrackDto("12345", "Saved", 180, "", 1, new("1", "Artist"), new("1", "Album", ""));
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id, $"v1:{today:yyyyMMdd}",
            JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = new[] { track } }), 0, null, null, true);
        Assert.Single((await Service().GetRecommendationsAsync(Folder.LibraryId!.Value, id))!.Tracks);
        var stations = await Service().GetStationsAsync(Folder.LibraryId.Value);
        Assert.Contains(stations, s => s.Id == id && s.TrackCount == 1);
        Assert.Null(await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{LibraryRecommendationService.WeeklyMissingType}", Monday));
        Assert.Null(await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, $"weekly-rotation:l{Folder.LibraryId}:f{Folder.Id}:{LibraryRecommendationService.WeeklySimilarType}", Monday));
    }

    [Fact]
    public async Task FailedDailyRefreshKeepsSavedTracksAndReportsFailure()
    {
        var day = DateOnly.FromDateTime(DateTime.Now);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var track = new RecommendationTrackDto("12345", "Saved", 180, "", 1, new("1", "Artist"), new("1", "Album", ""));
        await Repository.UpsertPlaylistTrackCandidateCacheAsync("recommendations-daily-pool", id, $"v1:{day:yyyyMMdd}",
            JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = DateTimeOffset.UtcNow, Tracks = new[] { track } }), 0, null, null, true);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, day);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "manual-rebuild"));
        await Repository.FailRecommendationGenerationAsync(key, "provider_failed", "unavailable");
        var result = await Service().GetRecommendationsAsync(key.LibraryId, id);
        Assert.Single(result!.Tracks);
        Assert.Equal("refresh_failed", result.Status);
        Assert.Contains("failed", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WeeklyCacheReadDoesNotWaitForGenerationOrMappingGates()
    {
        var id = await SeedWeekly(Monday);
        var service = Service();
        var gates = new[] { "_weeklyGenerationGate", "_weeklyMappingGate" }.Select(name =>
            (System.Threading.SemaphoreSlim)typeof(LibraryRecommendationService).GetField(name,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(service)!).ToList();
        foreach (var gate in gates) await gate.WaitAsync();
        try
        {
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.Single((await service.GetRecommendationsAsync(Folder.LibraryId!.Value, id, cancellationToken: timeout.Token))!.Tracks);
        }
        finally { foreach (var gate in gates) gate.Release(); }
    }

    [Fact]
    public async Task NativeWeeklySelectionPublishesBeforeOptionalMetadataIsAvailable()
    {
        var id = LibraryRecommendationService.BuildWeeklyStationId(Folder.LibraryId!.Value, Folder.Id, LibraryRecommendationService.WeeklySimilarType);
        var track = new RecommendationTrackDto("spotify-native", "Song", 180, "GB0000000001", 1,
            new("artist", "Artist"), new("album", "Album", ""), "spotify");
        var detail = new RecommendationDetailDto(new(id, "Weekly", "", LibraryRecommendationService.WeeklySimilarType, "Music", 1),
            [track], DateTimeOffset.UtcNow, ReserveTracks: [track with { Id = "reserve-native" }], WeeklyTrackCount: 1, SeedScopeKey: id);
        var key = new RecommendationGenerationStateKey(Folder.LibraryId.Value, Folder.Id, id, Monday);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        var method = typeof(LibraryRecommendationService).GetMethod("PublishWeeklyRecommendationResultAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(method);
        // No Spotify/Deezer network clients are wired. Saving the confirmed Spotify selection must not need them.
        await (Task)method.Invoke(Service(), [key, detail, System.Threading.CancellationToken.None])!;
        var state = await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, id, Monday);
        Assert.Equal("completed", state!.Status);
        var result = (await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("spotify-native", Assert.Single(result.Tracks).Id);
        Assert.Equal("spotify", result.Tracks[0].Source);
        Assert.Contains("weekly_mapping_incomplete", result.ReasonCodes!);
        Assert.Contains("pending", result.Message!);
    }

    [Fact]
    public async Task DeferredReserveMetadataDoesNotPreventWeeklyPublicationOrLoseSpotifyIdentity()
    {
        var id = LibraryRecommendationService.BuildWeeklyStationId(Folder.LibraryId!.Value, Folder.Id, LibraryRecommendationService.WeeklySimilarType);
        var selected = new RecommendationTrackDto("selected-spotify", "Song", 180, "", 1,
            new("artist", "Artist"), new("album", "Album", ""), "spotify", DeezerId: "123", MappingStatus: "matched");
        var reserve = selected with { Id = "reserve-spotify", DeezerId = null, MappingStatus = null };
        var detail = new RecommendationDetailDto(new(id, "Weekly", "", LibraryRecommendationService.WeeklySimilarType, "Music", 1),
            [selected], DateTimeOffset.UtcNow, ReserveTracks: [reserve], WeeklyTrackCount: 1, SeedScopeKey: id);
        var method = typeof(LibraryRecommendationService).GetMethod("MapWeeklyTracksAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var mapped = await (Task<RecommendationDetailDto>)method.Invoke(Service(), [detail, System.Threading.CancellationToken.None])!;
        var key = new RecommendationGenerationStateKey(Folder.LibraryId.Value, Folder.Id, id, Monday);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-weekly-pool", id,
            $"v1:{Monday:yyyyMMdd}", JsonSerializer.Serialize(mapped)));
        var result = (await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Equal("selected-spotify", Assert.Single(result.Tracks).Id);
        Assert.Equal("spotify", result.Tracks[0].Source);
        Assert.Equal("ready", result.Status);
        Assert.Contains("weekly_mapping_incomplete", result.ReasonCodes!);
        Assert.Contains("reserve", result.Message!);
        var saved = await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id);
        Assert.Contains("reserve-spotify", saved!.CandidatesJson);
    }

    [Fact]
    public async Task WeeklyGenerationPreservesSafeStageAndFailureReasonForApiConsumers()
    {
        var id = LibraryRecommendationService.BuildWeeklyStationId(Folder.LibraryId!.Value, Folder.Id, LibraryRecommendationService.WeeklySimilarType);
        var generate = typeof(LibraryRecommendationService).GetMethod("GenerateWeeklyRecommendationsAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)generate.Invoke(Service(), [Folder.LibraryId.Value, Folder.Id, LibraryRecommendationService.WeeklySimilarType,
            Monday, "scheduled", System.Threading.CancellationToken.None])!;
        var state = await Repository.GetRecommendationGenerationStateAsync(Folder.LibraryId.Value, Folder.Id, id, Monday);
        Assert.Equal("pathfinder_authentication_unavailable", state!.ReasonCode);
        Assert.Contains("spotify_candidates", state.LastError!);
        Assert.Contains("InvalidOperationException", state.LastError!);
        var result = (await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id))!;
        Assert.Contains("pathfinder_authentication_unavailable", result.ReasonCodes!);
        Assert.Equal(result.ReasonCodes, result.Station.ReasonCodes);
        Assert.Contains("authentication", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FailedWeeklyProviderGenerationPreservesPreviousSelection()
    {
        var id = await SeedWeekly(Monday.AddDays(-7));
        var before = await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id);
        var method = typeof(LibraryRecommendationService).GetMethod("GenerateWeeklyRecommendationsAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)method.Invoke(Service(), [Folder.LibraryId!.Value, Folder.Id, LibraryRecommendationService.WeeklyMissingType, Monday, "scheduled", System.Threading.CancellationToken.None])!;
        var after = await Repository.GetPlaylistTrackCandidateCacheAsync("recommendations-weekly-pool", id);
        Assert.Equal(before!.CandidatesJson, after!.CandidatesJson);
        Assert.Equal(before.SnapshotId, after.SnapshotId);
        var response = await Service().GetRecommendationsAsync(Folder.LibraryId.Value, id);
        Assert.Single(response!.Tracks);
        Assert.Equal("refresh_failed", response.Status);
        Assert.Contains("failed", response.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pathfinder_authentication_unavailable", response.ReasonCodes!);
        Assert.Equal(response.ReasonCodes, response.Station.ReasonCodes);
    }

    internal sealed class EnvironmentFixture : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
    [Fact]
    public async Task YesterdayDailyPoolIsNeverReturnedAsTodaysSelection()
    {
        var clock = new ArtworkClock();
        var yesterday = new DateOnly(2026, 10, 8);
        var id = $"daily-rotation:l{Folder.LibraryId}:f{Folder.Id}";
        var key = new RecommendationGenerationStateKey(Folder.LibraryId!.Value, Folder.Id, id, yesterday);
        Assert.True(await Repository.TryStartRecommendationGenerationAsync(key, "test"));
        var row = new RecommendationTrackDto("1", "Yesterday", 180, "", 1, new("a", "Artist"), new("b", "Album", ""));
        Assert.True(await Repository.PublishRecommendationSnapshotAsync(key, "recommendations-daily-pool", id,
            "v1:20261008", JsonSerializer.Serialize(new { SeedScopeKey = id, GeneratedAtUtc = clock.GetUtcNow().AddDays(-1), Tracks = new[] { row }, TrackCount = 60 })));
        var result = (await Service(clock).GetRecommendationsAsync(key.LibraryId, id))!;
        Assert.Empty(result.Tracks);
        Assert.Equal(0, result.Station.TrackCount);
        Assert.Equal("Friday's recommendation for Music.", result.Station.Description);
        Assert.Equal(new DateOnly(2026, 10, 9), result.GetType().GetProperty("DailyDateLocal")!.GetValue(result));
        Assert.Equal(new DateTimeOffset(2026,10,10,0,0,0,TimeSpan.Zero), result.GetType().GetProperty("ExpiresAtUtc")!.GetValue(result));
    }

}
