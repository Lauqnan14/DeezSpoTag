using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Channels;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class ArtistMetadataQueueRecoveryTest
{
    public sealed record Item(long ArtistId, string Name, int Attempts = 0, DateTimeOffset? NextAttemptUtc = null, bool NeedsAttention = false);

    [Fact]
    public void StableIdentityNoMatchWaitsWithoutTransientRetryWhileTransientFailureRetries()
    {
        var now = DateTimeOffset.UtcNow;

        var stableRun = new ArtistMetadataActiveRun { Automatic = true, TargetArtistIds = new() { 1085 } };
        var stableRows = new[] { new ArtistRunOutcomeRecord(1085, ArtistRunOutcomes.Failed, CacheWork: new ArtistCacheWorkOutcome[] {
            new("spotify", "metadata", ArtistCacheWorkStatus.Failed, ReasonCode: "catalogue-unresolved") }) };
        Assert.True(LibraryArtistMetadataQueueService.RetainUnresolvedCacheWork(stableRun, stableRows, now));
        Assert.True(stableRun.Paused);
        Assert.Null(stableRun.NextAttemptUtc);
        Assert.Contains("scheduled updater", stableRun.PendingNotice, StringComparison.OrdinalIgnoreCase);
        Assert.True(LibraryArtistMetadataQueueService.IsStableNoMatchCacheWork(
            new ArtistCacheWorkOutcome("spotify", "metadata", ArtistCacheWorkStatus.Failed, ReasonCode: "catalogue-unresolved")));
        Assert.False(LibraryArtistMetadataQueueService.IsStableNoMatchCacheWork(
            new ArtistCacheWorkOutcome("spotify", "metadata", ArtistCacheWorkStatus.Failed, ReasonCode: "page-unavailable")));

        var transientRun = new ArtistMetadataActiveRun { Automatic = true, TargetArtistIds = new() { 1085 } };
        var transientRows = new[] { new ArtistRunOutcomeRecord(1085, ArtistRunOutcomes.Failed, CacheWork: new ArtistCacheWorkOutcome[] {
            new("spotify", "metadata", ArtistCacheWorkStatus.Failed, ReasonCode: "page-unavailable") }) };
        Assert.True(LibraryArtistMetadataQueueService.RetainUnresolvedCacheWork(transientRun, transientRows, now));
        Assert.False(transientRun.Paused);
        Assert.NotNull(transientRun.NextAttemptUtc);
    }

    [Fact]
    public void StableNoMatchPausedAutomaticRun_RecoversViaAutomaticRecoveryPath()
    {
        // A stable identity no-match pauses the automatic run with no next attempt;
        // the automatic recovery path (used by later enqueues/scheduled scans)
        // revives it with a fresh attempt budget instead of discarding the work.
        var recovered = Recover("""
            {"ArtistId":1085,"ArtistName":"Artist","Attempts":3,"UserPaused":false,
             "Run":{"Automatic":true,"Paused":true,"RunId":"stable-run","TargetArtistIds":[1085]}}
            """, DateTimeOffset.UtcNow);
        Assert.NotNull(recovered);
        Assert.False((bool)Property(recovered!, "NeedsAttention")!);
        Assert.Equal(0, Property(recovered!, "Attempts"));
        Assert.NotNull(Property(recovered!, "NextAttemptUtc"));
    }

    [Fact]
    public void ExhaustedServiceAndLongCooldownDoNotDelayAnEligibleService()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new ArtistMetadataActiveRun { Automatic = true, TargetArtistIds = new() {1085},
            CacheAttempts = new() { ["1085:apple:artwork"] = 3 } };
        var rows = new[] { new ArtistRunOutcomeRecord(1085, ArtistRunOutcomes.Failed, CacheWork:new ArtistCacheWorkOutcome[] {
            new("apple","artwork",ArtistCacheWorkStatus.Failed,RetryAtUtc:now.AddDays(2)),
            new("audiomack","biographies",ArtistCacheWorkStatus.Failed) }) };
        var method=typeof(LibraryArtistMetadataQueueService).GetMethod("RetainUnresolvedCacheWork",BindingFlags.Static|BindingFlags.NonPublic)!;
        method.Invoke(null,new object[]{run,rows,now});
        Assert.False(run.Paused);
        Assert.InRange(run.NextAttemptUtc!.Value,now,now.AddMinutes(30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AuthenticationFailureInOneServiceDoesNotPauseOtherUnfinishedServices(bool automatic)
    {
        var run = new ArtistMetadataActiveRun { Automatic = automatic, TargetArtistIds = new() { 1085 } };
        var rows = new[] { new ArtistRunOutcomeRecord(1085, ArtistRunOutcomes.Failed, CacheWork: new ArtistCacheWorkOutcome[] {
            new("apple", "enrichment", ArtistCacheWorkStatus.AuthenticationRequired),
            new("audiomack", "biographies", ArtistCacheWorkStatus.Failed),
            new("spotify", "biographies", ArtistCacheWorkStatus.Succeeded) }) };
        var method = typeof(LibraryArtistMetadataQueueService).GetMethod("RetainUnresolvedCacheWork", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(null, new object[] { run, rows, DateTimeOffset.UtcNow })!);
        Assert.False(run.Paused);
        Assert.NotNull(run.NextAttemptUtc);
        Assert.DoesNotContain("1085:spotify:biographies", run.CacheAttempts.Keys);
    }

    [Fact]
    public void ExhaustedLegacyAutomaticWorkRecoversAfterCooldown()
    {
        var due = DateTimeOffset.Parse("2026-11-01T08:00:00Z");
        var recovered = Recover("""
            {"ArtistId":1085,"ArtistName":"4Mr Frank White","Attempts":3,
             "NeedsAttention":true,"NextAttemptUtc":"2026-10-29T07:56:19Z"}
            """, due);
        Assert.NotNull(recovered);
        Assert.False((bool)Property(recovered!, "NeedsAttention")!);
        Assert.Equal(0, Property(recovered!, "Attempts"));
        Assert.Equal(1085L, Property(recovered!, "ArtistId"));
    }

    [Fact]
    public void RecoveryRespectsCooldownAndDoesNotReviveUserPausesOrAuthenticationFailures()
    {
        var now = DateTimeOffset.Parse("2026-11-01T08:00:00Z");
        var recovered = Recover("""
            {"ArtistId":1085,"ArtistName":"Artist","Attempts":3,"NeedsAttention":true,
             "NextAttemptUtc":"2026-11-01T07:00:00Z"}
            """, now);
        Assert.NotNull(recovered);
        Assert.True((DateTimeOffset)Property(recovered!, "NextAttemptUtc")! > now);
        Assert.Null(Recover("""
            {"ArtistId":1085,"ArtistName":"Artist","NeedsAttention":true,"UserPaused":true}
            """, now));
        Assert.Null(Recover("""
            {"ArtistId":1085,"ArtistName":"Artist","NeedsAttention":true,"AuthenticationBlocked":true}
            """, now));
        Assert.Null(Recover("""
            {"ArtistId":1085,"ArtistName":"Artist","Run":{"Automatic":true,"Paused":true}}
            """, now)); // Legacy structured pause has unknown user intent.
        Assert.Null(Recover("""
            {"ArtistId":1085,"ArtistName":"Artist","UserPaused":false,"Run":{"Automatic":false,"Paused":true}}
            """, now));
    }

    private static object? Recover(string json, DateTimeOffset now)
    {
        var type = typeof(LibraryArtistMetadataQueueService);
        var itemType = type.GetNestedType("QueueItem", BindingFlags.NonPublic)!;
        var item = System.Text.Json.JsonSerializer.Deserialize(json, itemType)!;
        var method = type.GetMethod("RecoverAutomaticItem", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return method!.Invoke(null, new[] { item, (object)now });
    }

    private static object? Property(object item, string name) => item.GetType().GetProperty(name)!.GetValue(item);

    [Fact]
    public void MetadataQueueSelectsReadyArtistsAlphabeticallyAcrossPersistedOrder()
    {
        var type = typeof(LibraryArtistMetadataQueueService);
        var service = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        var itemType = type.GetNestedType("QueueItem", BindingFlags.NonPublic)!;
        var items = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(long), itemType))!;
        var add = items.GetType().GetMethod("Add")!;
        foreach (var json in new[]
        {
            """{"ArtistId":3,"ArtistName":"Zulu"}""",
            """{"ArtistId":2,"ArtistName":"alpha"}""",
            """{"ArtistId":1,"ArtistName":"Able","NextAttemptUtc":"2999-01-01T00:00:00Z"}"""
        })
        {
            var item = System.Text.Json.JsonSerializer.Deserialize(json, itemType)!;
            add.Invoke(items, new[] { Property(item, "ArtistId"), item });
        }
        type.GetField("_queueItems", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, items);
        var next = type.GetMethod("NextAlphabeticalRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, null)!;
        Assert.Equal("alpha", Property(next, "ArtistName"));
    }

    [Fact]
    public void SpotifyBatchSelectsAlphabeticallyRatherThanChannelOrSnapshotOrder()
    {
        var type = typeof(LibrarySpotifyArtistQueueService);
        var itemType = type.GetNestedType("QueueItem", BindingFlags.NonPublic)!;
        var items = Array.CreateInstance(itemType, 3);
        foreach (var (index, json) in new[]
        {
            """{"ArtistId":3,"ArtistName":"Zulu"}""",
            """{"ArtistId":2,"ArtistName":"alpha"}""",
            """{"ArtistId":1,"ArtistName":"Able","NextAttemptUtc":"2999-01-01T00:00:00Z"}"""
        }.Select((json, index) => (index, json)))
            items.SetValue(System.Text.Json.JsonSerializer.Deserialize(json, itemType), index);
        var selected = (System.Collections.IEnumerable)type.GetMethod("SelectAlphabeticalBatch", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { items, 25, DateTimeOffset.UtcNow })!;
        Assert.Equal(new[] { "alpha", "Zulu" }, selected.Cast<object>().Select(item => Property(item, "ArtistName")));
    }

    [Fact]
    public void RetainedRetryStateSurvivesQueueRestart()
    {
        var root=Path.Combine(Path.GetTempPath(),"artist-replay-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var type=typeof(ArtistMetadataCacheRefreshService).Assembly.GetType("DeezSpoTag.Web.Services.PersistentArtistQueueStore")!;
            var path=Path.Combine(root,"queue.json");
            var expected=new Item(7,"Artist",2,DateTimeOffset.UtcNow.AddMinutes(30),true);
            var items=new Dictionary<long,Item>{{7,expected}};
            type.GetMethod("PersistQueueSnapshot")!.MakeGenericMethod(typeof(Item)).Invoke(null,new object[] {items,new object(),path});
            var restored=new Dictionary<long,Item>();
            var channel=Channel.CreateUnbounded<Item>();
            type.GetMethod("RestoreAndReplaySnapshot")!.MakeGenericMethod(typeof(Item)).Invoke(null,new object[] {
                channel,restored,new object(),path,(Func<Item,long>)(item=>item.ArtistId),(Func<Item,bool>)(_=>true),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance});
            Assert.Equal(expected,Assert.Single(restored).Value);
            Assert.True(channel.Reader.TryRead(out var replay));
            Assert.Equal(expected,replay);
            Assert.Empty(Directory.GetFiles(root,"*.tmp"));
        }
        finally {Directory.Delete(root,true);}
    }

    [Fact]
    public async System.Threading.Tasks.Task ShutdownWhileImageWorkWaitsForRetryPreservesSnapshotAndAttempts()
    {
        var root=Path.Combine(Path.GetTempPath(),"artist-image-shutdown-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var type=typeof(LibraryArtistImageQueueService);var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var service=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
            var itemType=type.GetNestedType("QueueItem",BindingFlags.NonPublic)!;
            var item=Activator.CreateInstance(itemType,new object?[]{7L,"Artist",0,DateTimeOffset.UtcNow.AddHours(1),false,null,0L})!;
            var dictionary=Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(long),itemType))!;
            var channelFactory=System.Linq.Enumerable.Single(typeof(Channel).GetMethods(),m=>m.Name=="CreateUnbounded" && m.GetParameters().Length==0);
            var channel=channelFactory.MakeGenericMethod(itemType).Invoke(null,null)!;
            void Set(string name,object value)=>type.GetField(name,flags)!.SetValue(service,value);
            Set("_dataRoot",root);Set("_queueItems",dictionary);Set("_queueLock",new object());Set("_channel",channel);
            Set("_processingGate",new System.Threading.SemaphoreSlim(1,1));
            Set("_logger",Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryArtistImageQueueService>.Instance);
            Assert.True((bool)type.GetMethod("TryEnqueue",flags)!.Invoke(service,new[]{item})!);
            var path=Path.Combine(root,"artist-image-queue.json");var before=File.ReadAllText(path);
            using var cancellation=new System.Threading.CancellationTokenSource();
            var worker=(System.Threading.Tasks.Task)type.GetMethod("ExecuteAsync",flags)!.Invoke(service,new object[]{cancellation.Token})!;
            var reader=channel.GetType().GetProperty("Reader")!.GetValue(channel)!;
            Assert.Equal(0,(int)reader.GetType().GetProperty("Count")!.GetValue(reader)!);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>worker);
            Assert.Equal(before,File.ReadAllText(path));
            Assert.Single((System.Collections.IDictionary)dictionary);
            Assert.Equal(0,itemType.GetProperty("Attempts")!.GetValue(item));
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async System.Threading.Tasks.Task FullClearDrainsSnapshotAndWaitsForActiveWork(bool spotify)
    {
        var root = Path.Combine(Path.GetTempPath(), "artist-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var type = spotify ? typeof(LibrarySpotifyArtistQueueService) : typeof(LibraryArtistImageQueueService);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var service = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
            var itemType = type.GetNestedType("QueueItem", BindingFlags.NonPublic)!;
            var item = System.Text.Json.JsonSerializer.Deserialize(
                """{"ArtistId":7,"ArtistName":"Artist"}""", itemType)!;
            var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(long), itemType))!;
            var factory = System.Linq.Enumerable.Single(typeof(Channel).GetMethods(),
                method => method.Name == "CreateUnbounded" && method.GetParameters().Length == 0);
            var channel = factory.MakeGenericMethod(itemType).Invoke(null, null)!;
            void Set(string name, object value) => (type.GetField(name, flags)
                ?? throw new InvalidOperationException($"Missing {type.Assembly.Location}:{type.Name}.{name}; fields: {string.Join(",", type.GetFields(flags).Select(field => field.Name))}")).SetValue(service, value);
            Set("_queueItems", dictionary);
            Set("_queueLock", new object());
            Set("_channel", channel);
            if (spotify) Set("_environment", new TestEnvironment(root));
            else Set("_dataRoot", root);
            using var gate = new System.Threading.SemaphoreSlim(0, 1);
            Set(spotify ? "_batchGate" : "_processingGate", gate);
            Assert.True((bool)type.GetMethod("TryEnqueue", flags)!.Invoke(service, new[] { item })!);
            var clear = (System.Threading.Tasks.Task)type.GetMethod("ClearAllAsync")!
                .Invoke(service, new object[] { System.Threading.CancellationToken.None })!;
            Assert.False(clear.IsCompleted);
            gate.Release();
            await clear.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty((System.Collections.IDictionary)dictionary);
            var reader = channel.GetType().GetProperty("Reader")!.GetValue(channel)!;
            Assert.Equal(0, (int)reader.GetType().GetProperty("Count")!.GetValue(reader)!);
            var path = Path.Combine(root, spotify ? "spotify-artist-queue.json" : "artist-image-queue.json");
            Assert.Equal("[]", File.ReadAllText(path));
            var retain = type.GetMethod(spotify ? "ScheduleRetry" : "Retain", flags)!;
            if (spotify) retain.Invoke(service, new[] { item, "stale retry" });
            else retain.Invoke(service, new object[] { item, "stale retry", System.Threading.CancellationToken.None });
            Assert.Empty((System.Collections.IDictionary)dictionary);
            Assert.True((bool)type.GetMethod("TryEnqueue", flags)!.Invoke(service, new[] { item })!);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class TestEnvironment(string root) : Microsoft.AspNetCore.Hosting.IWebHostEnvironment, IAppDataRootOverride
    {
        public string? AppDataRoot => root;
        public string ApplicationName { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public async System.Threading.Tasks.Task FullClearWaitsForMetadataWorkerAndDeletesItsSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "artist-metadata-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var type = typeof(LibraryArtistMetadataQueueService);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var service = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
            var itemType = type.GetNestedType("QueueItem", BindingFlags.NonPublic)!;
            var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(long), itemType))!;
            var factory = System.Linq.Enumerable.Single(typeof(Channel).GetMethods(),
                method => method.Name == "CreateUnbounded" && method.GetParameters().Length == 0);
            var channel = factory.MakeGenericMethod(itemType).Invoke(null, null)!;
            void Set(string name, object value) => type.GetField(name, flags)!.SetValue(service, value);
            var path = Path.Combine(root, "artist-metadata-queue.json");
            File.WriteAllText(path, """[{"ArtistId":7,"ArtistName":"Artist"}]""");
            var journals = Path.Combine(root, "artist-cache-runs");
            Directory.CreateDirectory(journals);
            var orphanJournal = Path.Combine(journals, Guid.NewGuid().ToString("N") + ".ndjson");
            File.WriteAllText(orphanJournal, """{"ArtistId":7}""");
            Set("_queuePath", path);
            Set("_queueItems", dictionary);
            Set("_queueLock", new object());
            Set("_channel", channel);
            Set("_outcomes", new Dictionary<string, Dictionary<long, ArtistRunOutcomeRecord>>());
            Set("_attempted", new Dictionary<string, HashSet<long>>());
            Set("_journals", new Dictionary<string, ArtistMetadataOutcomeJournal>());
            Set("_completionGate", new System.Threading.SemaphoreSlim(1, 1));
            using var gate = new System.Threading.SemaphoreSlim(0, 1);
            Set("_processingGate", gate);
            var clear = ((LibraryArtistMetadataQueueService)service).ClearAllAsync(System.Threading.CancellationToken.None);
            Assert.False(clear.IsCompleted);
            gate.Release();
            await clear.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("[]", File.ReadAllText(path));
            Assert.False(File.Exists(orphanJournal));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FailedCompletionSnapshotKeepsTheItemInMemory()
    {
        var root=Path.Combine(Path.GetTempPath(),"artist-complete-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var blocked=Path.Combine(root,"blocked");File.WriteAllText(blocked,"not a directory");
            var item=new Item(7,"Artist");var items=new Dictionary<long,Item>{{7,item}};
            var type=typeof(ArtistMetadataCacheRefreshService).Assembly.GetType("DeezSpoTag.Web.Services.PersistentArtistQueueStore")!;
            var error=Assert.Throws<TargetInvocationException>(()=>type.GetMethod("CompleteItem")!.MakeGenericMethod(typeof(Item))
                .Invoke(null,new object[] {item,items,new object(),Path.Combine(blocked,"queue.json"),(Func<Item,long>)(row=>row.ArtistId)}));
            Assert.IsAssignableFrom<IOException>(error.InnerException);
            Assert.Equal(item,Assert.Single(items).Value);
        }
        finally {Directory.Delete(root,true);}
    }

    [Fact]
    public void FailedChannelSubmissionDoesNotStrandAnArtistInTheDedupeMap()
    {
        var root = Path.Combine(Path.GetTempPath(), "artist-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var channel = Channel.CreateUnbounded<Item>();
            channel.Writer.Complete();
            var items = new Dictionary<long, Item>();
            var type = typeof(ArtistMetadataCacheRefreshService).Assembly.GetType("DeezSpoTag.Web.Services.PersistentArtistQueueStore")!;
            var method = type.GetMethod("TryEnqueue")!.MakeGenericMethod(typeof(Item));
            var accepted = (bool)method.Invoke(null, new object[] { new Item(7, "Artist"), channel, items, new object(), Path.Combine(root,"queue.json"), (Func<Item,long>)(item => item.ArtistId) })!;
            Assert.False(accepted);
            Assert.Empty(items);
        }
        finally { Directory.Delete(root, true); }
    }
}
