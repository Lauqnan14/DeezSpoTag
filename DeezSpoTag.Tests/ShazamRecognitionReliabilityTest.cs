using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class ShazamRecognitionReliabilityTest
{
    [Theory]
    [InlineData("structured-credit", "NoMatch")]
    [InlineData("same-isrc-attribution", "NoMatch")]
    [InlineData("different-isrc", "NoMatch")]
    public void ConflictingStructuredCreditsWithMatchingDisplayedIdentityDoNotQuarantineTheFile(string scenario, string expected)
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        var attribution = scenario != "structured-credit";
        var title = attribution ? "Gonna Fly Now" : "I am Coming Out";
        var artist = attribution ? "Bill Conti" : "Diana Ross";
        var summary = JsonSerializer.Serialize(new { trackId = "same", title,
            artist = attribution ? "Quintessenza Brass" : artist,
            isrc = scenario == "different-isrc" ? "USAAA2600001" : attribution ? "CH6542005806" : null });
        File.WriteAllText(script, "import json\nprint(json.dumps({'ok':True,'matched':True,'summary':json.loads(" +
            JsonSerializer.Serialize(summary) + ")}))");
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var file = Path.Combine(env.ContentRootPath, "recording.flac");
        File.WriteAllText(file, "synthetic audio handled by the fake recognizer");
        var info = new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo {
            Title = title, Artist = artist, Artists = [attribution ? artist : "Unattributed Credit"],
            Isrc = attribution ? "CH6542005806" : null, HasEmbeddedTitle = true, HasEmbeddedArtist = true };
        var type = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
        var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("_shazamRecognitionService", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(runner, service);
        type.GetField("_logger", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(runner,
            NullLogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>.Instance);
        var context = Activator.CreateInstance(type.GetNestedType("ShazamEnrichmentContext", BindingFlags.NonPublic)!,
            file, info, new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.AutoTagRunnerConfig { ForceShazam = true },
            true, true, new System.Collections.Generic.Dictionary<string, ShazamRecognitionInfo?>(), (Action<string>)(_ => { }))!;
        var result = type.GetMethod("TryApplyShazam", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(runner, [context, CancellationToken.None])!;
        Assert.False((bool)result.GetType().GetProperty("UsedShazam")!.GetValue(result)!);
        Assert.False((bool)result.GetType().GetProperty("IsFatal")!.GetValue(result)!);
        Assert.Equal(expected, result.GetType().GetProperty("FailureKind")!.GetValue(result)!.ToString());
        Assert.Equal(artist, info.Artist);
        Assert.Equal(new[] { attribution ? artist : "Unattributed Credit" }, info.Artists);
    }

    [Theory]
    [InlineData("Watch Out", "2 Chainz", "Watch Out (Bonus Track)", "2 Chainz", false)]
    [InlineData("Party No Dey Stop (with Zinoleesky)", "Adekunle Gold", "Party No Dey Stop", "Adekunle Gold & Zinoleesky", false)]
    [InlineData("MENU", "Bayanni", "MENU", "Bayanni & Rybeena", false)]
    [InlineData("Bezerk [Explicit]", "Big Sean", "Bezerk (feat. A$AP Ferg)", "Big Sean & Hit Boy", false)]
    [InlineData("I'm Coming Out - Maurice's Club Mix", "Diana Ross", "I'm Coming Out (Maurice's Club Mix)", "Diana Ross", true)]
    public void ForcedFingerprintMetadataVariationsPreserveTrustedSourceAndRecordBothComparisons(
        string title, string artist, string candidateTitle, string candidateArtist, bool structuredCredits)
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        var summary = JsonSerializer.Serialize(new { trackId = "same-recording", title = candidateTitle,
            artist = candidateArtist, artists = structuredCredits ? new[] { candidateArtist, "The Supremes" } : Array.Empty<string>(),
            isrc = structuredCredits ? null : "USAAA2600001" });
        File.WriteAllText(script, "import json\nprint(json.dumps({'ok':True,'matched':True,'summary':json.loads(" +
            JsonSerializer.Serialize(summary) + ")}))");
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var path = Path.Combine(env.ContentRootPath, "recording.flac");
        File.WriteAllText(path, "synthetic audio handled by the fake recognizer");
        var source = new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo { Title = title, Artist = artist,
            Artists = structuredCredits ? new() { artist, "The Supremes" } : new() { artist },
            Album = "Original Album", Isrc = structuredCredits ? null : "USAAA2600001",
            HasEmbeddedTitle = true, HasEmbeddedArtist = true };
        var type = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
        var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("_shazamRecognitionService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner, service);
        type.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner,
            NullLogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>.Instance);
        var config = new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.AutoTagRunnerConfig {
            ForceShazam = true, Custom = System.Text.Json.Nodes.JsonNode.Parse("{\"shazam\":{\"min_artist_similarity\":100}}")!.AsObject() };
        var logs = new System.Collections.Generic.List<string>();
        var context = Activator.CreateInstance(type.GetNestedType("ShazamEnrichmentContext", BindingFlags.NonPublic)!,
            path, source, config, true, true, new System.Collections.Generic.Dictionary<string, ShazamRecognitionInfo?>(),
            (Action<string>)logs.Add)!;
        var result = type.GetMethod("TryApplyShazam", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, [context, CancellationToken.None])!;
        Assert.True((bool)result.GetType().GetProperty("UsedShazam")!.GetValue(result)!);
        Assert.Equal("None", result.GetType().GetProperty("FailureKind")!.GetValue(result)!.ToString());
        Assert.Equal(title, source.Title);
        Assert.Equal(artist, source.Artist);
        Assert.Equal(structuredCredits ? new[] { artist, "The Supremes" } : new[] { artist }, source.Artists);
        Assert.Equal("Original Album", source.Album);
        var comparisons = logs.FindAll(line => line.Contains("Shazam recording comparison", StringComparison.Ordinal));
        Assert.Equal(2, comparisons.Count);
        Assert.All(comparisons, line => { Assert.Contains("sourceArtists", line); Assert.Contains("candidateArtists", line);
            Assert.Contains("candidateDurationMs", line); Assert.Contains("compatible recording", line); });
        if (structuredCredits) Assert.All(comparisons, line => Assert.Contains("The Supremes", line));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisagreeingRejectedFingerprintsAreNotCorroboratedRecordingConflicts(bool conflictingIsrcOnSameId)
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1])
            same_id=__SAME_ID__
            print(json.dumps({'ok':True,'matched':True,'summary':{'trackId':'same-id' if same_id else str(window),
                'title':'Other '+str(window),'artist':'Other Artist','isrc':'USAAA26000'+str(window)}}))
            """.Replace("__SAME_ID__", conflictingIsrcOnSameId ? "True" : "False", StringComparison.Ordinal));
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Combine(env.ContentRootPath, "original.flac");
        File.WriteAllText(audio, "synthetic audio handled by the fake recognizer");
        var result = service.RecognizeForSource(audio, _ => false, CancellationToken.None);
        Assert.False(result.Matched);
        Assert.False(result.HasIdentityConflict);
    }

    [Fact]
    public void RejectedNativeShazamCandidateDoesNotEmitReview()
    {
        var runnerType = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
        var planType = runnerType.GetNestedType("AutoTagRunPlan", BindingFlags.NonPublic)!;
        var plan = Activator.CreateInstance(planType, nonPublic: true)!;
        planType.GetProperty("Settings")!.SetValue(plan, new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings());
        planType.GetProperty("Config")!.SetValue(plan, Activator.CreateInstance(runnerType.GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!, nonPublic: true)!);
        planType.GetProperty("EffectivePlatforms")!.SetValue(plan, new List<string> { "shazam" });
        planType.GetProperty("Files")!.SetValue(plan, new List<string> { "song.flac" });
        var contextType = runnerType.GetNestedType("AutoTagFileRunContext", BindingFlags.NonPublic)!;
        var statuses = new List<DeezSpoTag.Web.Services.TaggingStatusWrap>();
        var context = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(contextType);
        contextType.GetProperty("Plan")!.SetValue(context, plan);
        contextType.GetProperty("Platform")!.SetValue(context, "shazam");
        contextType.GetProperty("File")!.SetValue(context, "song.flac");
        contextType.GetProperty("StatusCallback")!.SetValue(context,
            new Action<DeezSpoTag.Web.Services.TaggingStatusWrap>(statuses.Add));

        var source = new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo
        {
            Title = "Mama Said Knock You Out", Artist = "LL COOL J", Artists = ["LL COOL J"],
            Isrc = "FR5R00907805"
        };
        var match = new DeezSpoTag.Web.Services.AutoTag.AutoTagMatchResult
        {
            Track = new DeezSpoTag.Web.Services.AutoTag.AutoTagTrack
            {
                Title = "Mama Said Knock You Out", Artists = ["LL COOL J"], Isrc = "USDJ29000008"
            },
            MatchStrategy = "fingerprint"
        };
        runnerType.GetMethod("EmitResolvedMismatchStatus", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [context, source, match, "different ISRC", false, null]);

        var status = Assert.Single(statuses);
        Assert.Equal("skipped", status.Status!.Status);
        Assert.Equal("rejected", status.Status.Outcome);
        Assert.NotEqual("review", status.Status.Status);
        Assert.Null(status.Status.ReviewDestinationPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedIsrcOnlyMismatchContinuesTheExistingProviderChain(bool cached)
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,pathlib
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1]) if '--signature-seconds' in sys.argv else 12
            with open(pathlib.Path(sys.argv[1]).with_name('windows.txt'),'a') as f:f.write(str(window)+'\n')
            print(json.dumps({'ok':True,'matched':True,'summary':{
                'trackId':'6021058','title':'Mama Said Knock You Out','artist':'LL COOL J',
                'isrc':'USDJ29000008'}}))
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var file = Path.Combine(env.ContentRootPath, "Mama Said Knock You Out.flac");
        File.WriteAllText(file, "synthetic audio handled by the fake recognizer");
        var info = new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo
        {
            Title = "Mama Said Knock You Out", Artist = "LL COOL J", Artists = ["LL COOL J"],
            Album = "Austin City Limits - Live", Isrc = "FR5R00907805", DurationSeconds = 190,
            HasEmbeddedTitle = true, HasEmbeddedArtist = true
        };
        var runnerType = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
        var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(runnerType);
        runnerType.GetField("_shazamRecognitionService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner, service);
        runnerType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner,
            NullLogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>.Instance);
        var cache = new Dictionary<string, ShazamRecognitionInfo?>();
        if (cached)
        {
            cache[file] = new ShazamRecognitionInfo { TrackId = "6021058",
                Title = "Mama Said Knock You Out", Artist = "LL COOL J", Isrc = "USDJ29000008" };
        }

        var context = Activator.CreateInstance(runnerType.GetNestedType("ShazamEnrichmentContext", BindingFlags.NonPublic)!,
            file, info, new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.AutoTagRunnerConfig { ForceShazam = true },
            true, true, cache, (Action<string>)(_ => { }))!;
        var result = runnerType.GetMethod("TryApplyShazam", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, [context, CancellationToken.None])!;
        Assert.False((bool)result.GetType().GetProperty("UsedShazam")!.GetValue(result)!);
        Assert.Equal("NoMatch", result.GetType().GetProperty("FailureKind")!.GetValue(result)!.ToString());
        Assert.Null(result.GetType().GetProperty("ConflictingRecognition")!.GetValue(result));
        Assert.Equal("FR5R00907805", info.Isrc);
        Assert.Equal("Austin City Limits - Live", info.Album);
        // A cached rejected answer is re-evaluated through the same bounded windows.
        Assert.Equal(new[] { "12", "14" }, File.ReadAllLines(Path.Combine(env.ContentRootPath, "windows.txt")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ForcedAutoTag_RetriesDjMixBeforeAcceptingOrReviewingWithoutChangingSource(bool persistentConflict, bool cachedConflict)
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,pathlib
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1]) if '--signature-seconds' in sys.argv else 12
            with open(pathlib.Path(sys.argv[1]).with_name('windows.txt'),'a') as f:f.write(str(window)+'\n')
            conflict=__CONFLICT__ or window!=14
            print(json.dumps({'ok':True,'matched':True,'summary':{
                'trackId':'dj-mix' if conflict else 'original-song',
                'title':'Best of Harmonize Made of Us Mix 2023' if conflict else 'My Way',
                'artist':'Dj majisu' if conflict else 'Harmonize'}}))
            """.Replace("__CONFLICT__", persistentConflict ? "True" : "False", StringComparison.Ordinal));
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var file = Path.Combine(env.ContentRootPath, "My Way.flac");
        File.WriteAllText(file, "synthetic audio handled by the fake recognizer");
        var info = new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo {
            Title = "My Way", Artist = "Harmonize", Artists = ["Harmonize"], Album = "Made For Us",
            Isrc = "ZA41S2224787", HasEmbeddedTitle = true, HasEmbeddedArtist = true };
        info.Tags["ALBUMARTIST"] = ["Harmonize"];
        info.Tags["DEEZER_TRACK_ID"] = ["1979072337"];
        var runnerType = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
        var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(runnerType);
        runnerType.GetField("_shazamRecognitionService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner, service);
        runnerType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner,
            NullLogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>.Instance);
        var config = new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.AutoTagRunnerConfig { ForceShazam = true };
        var contextType = runnerType.GetNestedType("ShazamEnrichmentContext", BindingFlags.NonPublic)!;
        var cache = new System.Collections.Generic.Dictionary<string, ShazamRecognitionInfo?>();
        if (cachedConflict) cache[file] = new ShazamRecognitionInfo {
            TrackId = "dj-mix", Title = "Best of Harmonize Made of Us Mix 2023", Artist = "Dj majisu" };
        var comparisonLogs = new System.Collections.Generic.List<string>();
        var context = Activator.CreateInstance(contextType, file, info, config, true, true, cache, (Action<string>)comparisonLogs.Add)!;
        var result = runnerType.GetMethod("TryApplyShazam", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, [context, CancellationToken.None])!;
        Assert.Equal("My Way", info.Title);
        Assert.Equal("Harmonize", info.Artist);
        Assert.Equal("Made For Us", info.Album);
        Assert.Equal("Harmonize", Assert.Single(info.Tags["ALBUMARTIST"]));
        Assert.Equal("ZA41S2224787", info.Isrc);
        Assert.Equal("1979072337", Assert.Single(info.Tags["DEEZER_TRACK_ID"]));
        Assert.Equal(new[] { "12", "14" }, File.ReadAllLines(Path.Combine(env.ContentRootPath, "windows.txt")));
        Assert.Equal(!persistentConflict, (bool)result.GetType().GetProperty("UsedShazam")!.GetValue(result)!);
        Assert.Equal(persistentConflict ? "IdentityConflict" : "None", result.GetType().GetProperty("FailureKind")!.GetValue(result)!.ToString());
        Assert.False((bool)result.GetType().GetProperty("IsFatal")!.GetValue(result)!);
        if (persistentConflict)
        {
            var candidate = Assert.IsType<ShazamRecognitionInfo>(result.GetType().GetProperty("ConflictingRecognition")!.GetValue(result));
            Assert.Equal("Dj majisu", candidate.Artist);
            Assert.Contains("different recording title", (string)result.GetType().GetProperty("Error")!.GetValue(result)!);
            Assert.Equal(2, comparisonLogs.FindAll(line => line.Contains("Shazam recording comparison", StringComparison.Ordinal)).Count);
        }
    }

    [Fact]
    public async Task PythonRecognitionKeepsOnlyTheReturnedAppleSongAssociation()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""
            import importlib.util,sys
            spec=importlib.util.spec_from_file_location('recognize',sys.argv[1])
            module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)
            song='https://music.apple.com/us/album/song/99?i=42'
            track={'title':'http://[', 'artist':'Artist', 'links':[
                'https://music.apple.com/us/artist/artist/1',
                'https://music.apple.com.evil.example/song/99',
                {'actions':[{'uri':song}]}]}
            assert module.summarize_response({'track':track})['appleMusicUrl']==song
            for value in ['http://music.apple.com/us/song/42',
                          'https://music.apple.com/us/album/99',
                          'https://music.apple.com/us/album/99?i=invalid',
                          'https://music.apple.com.evil.example/us/song/42']:
                assert module.apple_music_url(value) is None
            assert module.apple_music_url('https://music.apple.com/us/song/42')=='https://music.apple.com/us/song/42'
            print('ok')
            """);
        start.ArgumentList.Add(Path.Combine(root, "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py"));
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Equal("ok", (await output).Trim());
        Assert.Empty(await error);
    }

    [Fact]
    public void RuntimeTimeout_PreservesSuccessAndSchedulesPromptRecheck()
    {
        using var env = new EnvironmentFixture();
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        ApplyProbe(service, false, true, "Import timed out.");
        Assert.True(service.IsAvailable);
        Assert.Null(service.AvailabilityError);
        Assert.False(service.IsRuntimeProbeStale(DateTimeOffset.UtcNow));
        Assert.True(service.IsRuntimeProbeStale(DateTimeOffset.UtcNow.AddSeconds(31)));
        ApplyProbe(service, false, false, "ModuleNotFoundError: shazamio");
        Assert.False(service.IsAvailable);
        Assert.Contains("ModuleNotFoundError", service.AvailabilityError);
        ApplyProbe(service, false, true, "Import timed out.");
        Assert.False(service.IsAvailable); // A timeout cannot erase an explicit failure.
        ApplyProbe(service, true, false, null);
        Assert.True(service.IsAvailable);
        Assert.False(service.IsRuntimeProbeStale(DateTimeOffset.UtcNow.AddSeconds(31)));
    }

    [Fact]
    public async Task RecognitionProcesses_AreSerializedAndCancellationReleasesTheSlot()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import os,time,json
            lock='recognition-active'
            fd=os.open(lock,os.O_CREAT|os.O_EXCL|os.O_WRONLY)
            try:
                time.sleep(.35)
                print(json.dumps({'ok':True,'matched':False}))
            finally:
                os.close(fd)
                os.unlink(lock)
            """);
        using var service = CreateService(env);
        var first = Run(service, CancellationToken.None);
        var second = Run(service, CancellationToken.None);
        await Task.WhenAll(first, second);
        Assert.Equal("NoMatch", State(await first));
        Assert.Equal("NoMatch", State(await second));
        var holding = Run(service, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(service, canceled.Token));
        Assert.Equal("NoMatch", State(await holding));
        Assert.Equal("NoMatch", State(await Run(service, CancellationToken.None)));
    }

    [Fact]
    public async Task SlowStartup_DoesNotConsumeFingerprintOrRequestBudget()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import time,json,sys
            time.sleep(16)
            for stage in ['fingerprint','request','complete']:
                print(json.dumps({'shazamStage':stage}),file=sys.stderr,flush=True)
                time.sleep(.02)
            print(json.dumps({'ok':True,'matched':False}))
            """);
        using var service = CreateService(env);
        Assert.Equal("NoMatch", State(await Run(service, CancellationToken.None)));
    }

    [Fact]
    public async Task ProbeProcess_DistinguishesTimeoutFromMissingDependency()
    {
        using var env = new EnvironmentFixture();
        using var service = CreateService(env);
        var method = typeof(ShazamRecognitionService).GetMethod("RunProbeProcessAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task<object> Probe(string arguments)
        {
            var task = (Task)method.Invoke(service, ["python3", arguments, true, CancellationToken.None])!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
        var timeout = await Probe("-c \"import time; time.sleep(11)\"");
        Assert.False((bool)timeout.GetType().GetProperty("IsAvailable")!.GetValue(timeout)!);
        Assert.True((bool)timeout.GetType().GetProperty("TimedOut")!.GetValue(timeout)!);
        var missing = await Probe("-c \"raise ModuleNotFoundError('shazamio')\"");
        Assert.False((bool)missing.GetType().GetProperty("IsAvailable")!.GetValue(missing)!);
        Assert.False((bool)missing.GetType().GetProperty("TimedOut")!.GetValue(missing)!);
    }

    [Fact]
    public void RuntimeImportCheck_CoversEverySymbolTheRecognizerImportsAtStartup()
    {
        // The probe is the gate that keeps a stale dependency set from reading as
        // healthy: it must fail a runtime that is missing any symbol recognize.py
        // imports during its startup stage.
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py"));
        var check = (string)typeof(ShazamRecognitionService)
            .GetField("RuntimeImportCheckArgs", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        Assert.Contains("import shazamio;", check, StringComparison.Ordinal);
        Assert.Contains("import shazamio_core;", check, StringComparison.Ordinal);

        var imported = ImportedStartupSymbols(script).ToList();
        Assert.NotEmpty(imported);
        foreach (var symbol in imported)
        {
            Assert.Contains(symbol, check, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RuntimeProbe_ReportsRuntimeMissingTheRecognizersStartupSymbolsAsUnavailable()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return; // The fake runtime below is a shebang executable.
        }

        using var env = new EnvironmentFixture();
        WritePortedRuntime(env);
        using var service = CreateService(env);

        // A pre-0.9 runtime imports shazamio fine but lacks the RateLimited symbol the
        // recognizer needs at startup; it must not be reported as healthy.
        await service.RefreshRuntimeProbeAsync(CancellationToken.None);

        Assert.False(service.IsAvailable);
        Assert.Contains("cannot import name 'RateLimited'", service.AvailabilityError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeProbe_RepairsAnIncompatibleRuntimeThroughTheExistingBootstrap()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return; // The fake runtime below is a shebang executable.
        }

        using var env = new EnvironmentFixture();
        WritePortedRuntime(env);
        // Stands in for Tools/shazam_port/setup_runtime.sh, the project's dependency
        // installation procedure: after it repairs the runtime the import check passes.
        var setup = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "setup_runtime.sh");
        File.WriteAllText(setup,
            "#!/usr/bin/env bash\nset -euo pipefail\necho repaired > \"$(dirname \"$0\")/repaired.marker\"\n");
        File.SetUnixFileMode(setup, UnixFileMode.UserRead | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        using var service = CreateService(env);

        await service.RefreshRuntimeProbeAsync(CancellationToken.None);

        Assert.True(service.IsAvailable, service.AvailabilityError ?? "probe should recover after repair");
        Assert.Null(service.AvailabilityError);
        Assert.True(File.Exists(Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "repaired.marker")),
            "the dependency repair bootstrap must have run");
    }

    [Fact]
    public async Task PinnedRuntime_MatchesThePinsAndImportsTheRecognizersStartupSymbols()
    {
        var root = RepoRoot();
        var venvPython = new[]
        {
            Path.Combine(root, "DeezSpoTag.Web", "Tools", "shazam_port", ".venv", "bin", "python3"),
            Path.Combine(root, "DeezSpoTag.Web", "Tools", "shazam_port", ".venv", "bin", "python"),
            Path.Combine(root, "DeezSpoTag.Web", "Tools", "shazam_port", ".venv", "Scripts", "python.exe"),
        }.FirstOrDefault(File.Exists);
        if (venvPython is null)
        {
            // No repaired runtime installed on this host; the fake-runtime probes above
            // carry the behavioral coverage this check adds on top.
            return;
        }

        var requirementsPath = Path.Combine(root, "DeezSpoTag.Web", "Tools", "shazam_port", "requirements-modern.txt");
        var pins = File.ReadAllLines(requirementsPath)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();
        Assert.NotEmpty(pins);

        var (pinExit, pinOutput) = await RunPythonAsync(venvPython, "-c", """
            import sys
            from importlib.metadata import version
            pins = dict(part.split('==', 1) for part in sys.argv[1:])
            mismatched = {name: (version(name), expected) for name, expected in pins.items() if version(name) != expected}
            assert not mismatched, mismatched
            """, pins);
        Assert.True(pinExit == 0,
            $"Installed runtime must match {Path.GetFileName(requirementsPath)}: {pinOutput}");

        var check = (string)typeof(ShazamRecognitionService)
            .GetField("RuntimeImportCheckArgs", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var code = check[(check.IndexOf('"') + 1)..check.LastIndexOf('"')];
        var (importExit, importOutput) = await RunPythonAsync(venvPython, "-c", code, Array.Empty<string>());
        Assert.True(importExit == 0,
            $"Recognizer startup imports must succeed on the pinned runtime: {importOutput}");
    }

    [Theory]
    [InlineData("success", true, "complete")]
    [InlineData("fingerprint", false, "fingerprint")]
    [InlineData("request", false, "request")]
    [InlineData("rate-limited", false, "request")]
    [InlineData("startup", false, "startup")]
    public async Task PythonRecognition_UsesSeparateStageDeadlinesAndReportsTimings(string scenario, bool ok, string stage)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var script = Path.Combine(root, "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""
            import asyncio,importlib.util,sys,types
            scenario=sys.argv[2]
            retry=types.ModuleType('aiohttp_retry')
            retry.ExponentialRetry=lambda **kw:kw
            sys.modules['aiohttp_retry']=retry
            fake=types.ModuleType('shazamio')
            class RateLimited(Exception): pass
            fake.RateLimited=RateLimited
            fake.HTTPClient=lambda **kw:kw
            fake.SearchParams=lambda **kw:kw
            class Core:
                async def recognize_path(self,value,options):
                    assert value=='audio.flac' and options['segment_duration_seconds']==12
                    if scenario=='fingerprint': await asyncio.sleep(1)
                    return types.SimpleNamespace(timezone='UTC',timestamp=1,
                        signature=types.SimpleNamespace(uri='sig-uri',samples=1000))
            class Client:
                async def request(self,method,url,**kw):
                    import re
                    assert method=='POST'
                    assert re.fullmatch(r'https://amp\.shazam\.com/discovery/v5/en-US/US/android/-/tag/[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}/[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\?sync=true&webv3=true&sampling=true&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5\.1&hidelb=true&video=v3', url), url
                    assert kw['headers']=={'Accept-Language':'en-US'}
                    assert kw['json']=={'timezone':'UTC','signature':{'uri':'sig-uri','samplems':1000},
                        'timestamp':1,'context':{},'geolocation':{}}
                    if scenario=='request': await asyncio.sleep(1)
                    if scenario=='rate-limited': raise RateLimited(url+' rate limited the request')
                    return {'matches':[{}],'track':{'key':'123','title':'Song','subtitle':'Artist','hub':{'options':[{'actions':[{'uri':'https://music.apple.com/us/album/song/99?i=42'}]}]}}}
            class Shazam:
                def __init__(self,**kw):
                    assert kw['language']=='en-US' and kw['endpoint_country']=='US'
                    assert 429 not in kw['http_client']['retry_options']['statuses']
                    self.language='en-US'; self.endpoint_country='US'
                    self.core_recognizer=Core(); self.http_client=Client()
                def headers(self): return {'Accept-Language':self.language}
            fake.Shazam=Shazam
            sys.modules['shazamio']=None if scenario=='startup' else fake
            spec=importlib.util.spec_from_file_location('recognize',sys.argv[1])
            module=importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            sys.argv=['recognize.py','audio.flac','--signature-seconds','12','--fingerprint-timeout','.05','--timeout','.05']
            sys.exit(module.main())
            """);
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(scenario);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var diagnostics = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await output;
        var stderr = await diagnostics;
        Assert.False(string.IsNullOrWhiteSpace(stdout), stderr);
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal(ok, json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(stage, json.RootElement.GetProperty("stage").GetString());
        Assert.True(json.RootElement.GetProperty("timings").GetProperty("startup").GetDouble() >= 0);
        if (scenario != "startup") Assert.Contains("\"stage\": \"fingerprint\"", stderr);
        if (scenario is "success" or "request" or "rate-limited") Assert.Contains("\"stage\": \"request\"", stderr);
        if (scenario == "rate-limited")
        {
            Assert.True(json.RootElement.GetProperty("rateLimited").GetBoolean());
            Assert.Contains("rate limited the request", json.RootElement.GetProperty("error").GetString());
        }
        if (ok)
        {
            Assert.Equal("123", json.RootElement.GetProperty("summary").GetProperty("trackId").GetString());
            Assert.Equal("https://music.apple.com/us/album/song/99?i=42", json.RootElement.GetProperty("summary").GetProperty("appleMusicUrl").GetString());
        }
    }

    [Fact]
    public async Task Cancellation_TerminatesActiveRecognitionAndAllowsNextFile()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "import time; time.sleep(30)");
        using var service = CreateService(env);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(service, cancellation.Token));
        var active = typeof(ShazamRecognitionService).GetField("_activeRecognizerProcesses", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        Assert.Equal(0, active.GetType().GetProperty("Count")!.GetValue(active));
        File.WriteAllText(script, "print('{\"ok\":true,\"matched\":false}')");
        Assert.Equal("NoMatch", State(await Run(service, CancellationToken.None)));
    }

    [Theory]
    [InlineData("repeat", "100")]
    [InlineData("conflict", null)]
    [InlineData("error-then-match", "100")]
    public async Task PublicRecognizeAsync_AppliesExtractedResilienceSelection(string scenario, string? expectedTrackId)
    {
        using var env = new EnvironmentFixture();
        WriteRecognitionScript(env, scenario);
        using var service = CreateService(env);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        var result = await service.RecognizeAsync(audio, CancellationToken.None);

        if (expectedTrackId is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.NotNull(result);
            Assert.Equal(expectedTrackId, result!.TrackId);
            Assert.Equal("Song " + expectedTrackId, result.Title);
        }
    }

    [Fact]
    public async Task ResilienceResult_RetainsFirstRecognizerFailureWhenNoWindowMatches()
    {
        using var env = new EnvironmentFixture();
        WriteRecognitionScript(env, "errors");
        using var service = CreateService(env);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");
        var method = typeof(ShazamRecognitionService).GetMethod(
            "RecognizeWithResilienceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, [audio, CancellationToken.None])!;
        await task;
        var attempt = task.GetType().GetProperty("Result")!.GetValue(task)!;

        Assert.Equal("first failure", attempt.GetType().GetProperty("Error")!.GetValue(attempt));
        Assert.Equal("RecognizerError", attempt.GetType().GetProperty("Outcome")!.GetValue(attempt)!.ToString());
    }

    [Fact]
    public async Task RateLimitedRecognitionStopsFurtherWindowsAndCoolsDownTheHost()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,pathlib
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1])
            with open(pathlib.Path(sys.argv[1]).with_name('windows.txt'),'a') as f:f.write(str(window)+'\n')
            print(json.dumps({'ok':False,'rateLimited':True,'error':'https://amp.shazam.com/tag rate limited the request'}))
            sys.exit(1)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        // The real script exits 1 on a rate limit; the state must survive that path.
        Assert.Equal(ShazamRecognitionOutcome.RateLimited,
            (await service.RecognizeAttemptAsync(audio, CancellationToken.None)).Outcome);
        Assert.Equal(new[] { "12" }, File.ReadAllLines(Path.Join(env.ContentRootPath, "windows.txt")));

        // The cooldown is host-wide: the next file spawns no recognizer at all.
        Assert.Equal(ShazamRecognitionOutcome.RateLimited,
            (await service.RecognizeAttemptAsync(audio, CancellationToken.None)).Outcome);
        Assert.Equal(new[] { "12" }, File.ReadAllLines(Path.Join(env.ContentRootPath, "windows.txt")));

        // Once it expires the recognizer runs again.
        typeof(ShazamRecognitionService).GetField("_rateLimitedUntilUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Null(await service.RecognizeAsync(audio, CancellationToken.None));
        Assert.Equal(new[] { "12", "12" }, File.ReadAllLines(Path.Join(env.ContentRootPath, "windows.txt")));
    }

    [Fact]
    public async Task RateLimitPrintedBeforeProcessDeadlineStillStartsCooldown()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,time,pathlib
            with open(pathlib.Path(sys.argv[1]).with_name('windows.txt'),'a') as f:f.write('run\n')
            print(json.dumps({'shazamStage':'complete'}),file=sys.stderr,flush=True)
            print(json.dumps({'ok':False,'rateLimited':True,'error':'rate limited the request'}),flush=True)
            time.sleep(10)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        var attempt = await service.RecognizeAttemptAsync(audio, CancellationToken.None);
        Assert.Equal(ShazamRecognitionOutcome.RateLimited, attempt.Outcome);
        Assert.Equal(ShazamRecognitionOutcome.RateLimited,
            (await service.RecognizeAttemptAsync(audio, CancellationToken.None)).Outcome);
        Assert.Single(File.ReadAllLines(Path.Join(env.ContentRootPath, "windows.txt")));
    }

    [Fact]
    public async Task RateLimitBeforeDeadlineDoesNotWaitForDescendantHoldingStdout()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,time,subprocess
            print(json.dumps({'shazamStage':'complete'}),file=sys.stderr,flush=True)
            print(json.dumps({'ok':False,'rateLimited':True,'error':'rate limited the request'}),flush=True)
            print('trailing diagnostic',flush=True)
            subprocess.Popen([sys.executable,'-c','import time;time.sleep(7)'],
                stdin=subprocess.DEVNULL,stdout=sys.stdout,stderr=subprocess.DEVNULL,
                start_new_session=True)
            time.sleep(10)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");
        var clock = Stopwatch.StartNew();

        var attempt = await service.RecognizeAttemptAsync(audio, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(6));

        Assert.Equal(ShazamRecognitionOutcome.RateLimited, attempt.Outcome);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"recognition took {clock.Elapsed}");
    }

    [Fact]
    public async Task RateLimitedSecondWindowKeepsTheFirstWindowMatch()
    {
        using var env = new EnvironmentFixture();
        WriteSecondWindowRateLimitScript(env);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        var result = await service.RecognizeAsync(audio, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("100", result!.TrackId);
    }

    [Fact]
    public void RateLimitedSecondWindowKeepsTheFirstWindowMatchOnTheSyncPath()
    {
        using var env = new EnvironmentFixture();
        WriteSecondWindowRateLimitScript(env);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        File.WriteAllText(audio, "fixture");

        var result = service.RecognizeForSource(audio, _ => true, CancellationToken.None);

        Assert.True(result.Matched);
        Assert.Equal("100", result.Recognition!.TrackId);
    }

    [Fact]
    public void IncompatibleFirstWindowThenThrottleIsNotAConfirmedNoMatch()
    {
        using var env = new EnvironmentFixture();
        WriteSecondWindowRateLimitScript(env);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        File.WriteAllText(audio, "fixture");

        var result = service.RecognizeForSource(audio, _ => false, CancellationToken.None);

        Assert.Equal(ShazamRecognitionOutcome.RateLimited, result.Outcome);
        Assert.False(result.HasIdentityConflict);
        Assert.Null(result.Recognition);
    }

    [Fact]
    public async Task QueuedRecognitionRechecksTheCooldownAfterTheGate()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,time,pathlib
            with open(pathlib.Path(sys.argv[1]).with_name('windows.txt'),'a') as f:f.write('run\n')
            time.sleep(.4)
            print(json.dumps({'ok':False,'rateLimited':True,'error':'https://amp.shazam.com/tag rate limited the request'}))
            print('trailing diagnostic')
            sys.exit(1)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        var first = service.RecognizeAsync(audio, CancellationToken.None);
        await Task.Delay(100);
        var second = service.RecognizeAsync(audio, CancellationToken.None);
        await Task.WhenAll(first, second);

        // The second call was queued before the cooldown was set; it must not spawn.
        Assert.Single(File.ReadAllLines(Path.Join(env.ContentRootPath, "windows.txt")));
    }

    // ---------------------------------------------------------------------
    // Audio preparation for fingerprinting (E-AC-3 Atmos decode support).
    // The real recognize.py runs with a stubbed shazamio module so the tests
    // exercise the full preparation flow (ffprobe probe, FFmpeg decode, temp
    // cleanup) without touching the Shazam network.
    // ---------------------------------------------------------------------

    private const string RecognizerShimPython = """
        import asyncio, importlib.util, sys, types
        scenario = sys.argv[2]
        audio = sys.argv[3]
        log = sys.argv[4]
        retry = types.ModuleType('aiohttp_retry')
        retry.ExponentialRetry = lambda **kw: kw
        sys.modules['aiohttp_retry'] = retry
        fake = types.ModuleType('shazamio')
        class RateLimited(Exception): pass
        fake.RateLimited = RateLimited
        fake.HTTPClient = lambda **kw: kw
        fake.SearchParams = lambda **kw: kw
        class Core:
            async def recognize_path(self, value, options):
                assert options['segment_duration_seconds'] == 12
                with open(log, 'a') as f: f.write(value + '\n')
                if scenario == 'slow-recognize':
                    await asyncio.sleep(2)
                return types.SimpleNamespace(timezone='UTC', timestamp=1,
                    signature=types.SimpleNamespace(uri='sig-uri', samples=1000))
        class Client:
            async def request(self, method, url, **kw):
                with open(log, 'a') as f: f.write('REQUEST ' + url + '\n')
                return {'matches':[{}], 'track':{'key':'123','title':'Song','subtitle':'Artist'}}
        class Shazam:
            def __init__(self, **kw):
                self.language = 'en-US'; self.endpoint_country = 'US'
                self.core_recognizer = Core(); self.http_client = Client()
            def headers(self): return {'Accept-Language': self.language}
        fake.Shazam = Shazam
        sys.modules['shazamio'] = fake
        spec = importlib.util.spec_from_file_location('recognize', sys.argv[1])
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        argv = ['recognize.py', audio, '--signature-seconds', '12', '--timeout', '5']
        if sys.argv[5] != '-':
            argv += ['--ffmpeg', sys.argv[5]]
        if sys.argv[6] != '-':
            argv += ['--ffprobe', sys.argv[6]]
        if sys.argv[7] != '-':
            argv += ['--fingerprint-timeout', sys.argv[7]]
        else:
            argv += ['--fingerprint-timeout', '5']
        sys.argv = argv
        sys.exit(module.main())
        """;

    private sealed record RecognizerShimRun(int ExitCode, string Stdout, string Stderr);

    private static async Task<RecognizerShimRun> RunRecognizerShimAsync(
        string scriptPath, string scenario, string audioPath, string logPath, string tempDir,
        string? ffmpeg = null, string? ffprobe = null, string? fingerprintTimeout = null)
    {
        var start = new ProcessStartInfo("python3")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Redirect the recognizer's temporary decode files into a test-owned
        // directory so leftover files are observable assertions, not leaks.
        start.Environment["TMPDIR"] = tempDir;
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(RecognizerShimPython);
        start.ArgumentList.Add(scriptPath);
        start.ArgumentList.Add(scenario);
        start.ArgumentList.Add(audioPath);
        start.ArgumentList.Add(logPath);
        start.ArgumentList.Add(ffmpeg ?? "-");
        start.ArgumentList.Add(ffprobe ?? "-");
        start.ArgumentList.Add(fingerprintTimeout ?? "-");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return new RecognizerShimRun(process.ExitCode, await stdout, await stderr);
    }

    private static string? ResolveFfmpegForFixture()
    {
        var type = typeof(ShazamRecognitionService).Assembly
            .GetType("DeezSpoTag.Web.Services.FfmpegPathResolver");
        var method = type?.GetMethod("ResolveExecutable",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        return method?.Invoke(null, Array.Empty<object>()) as string;
    }

    private static async Task<string?> CreateAudioFixture(string directory, string fileName, string codecArguments)
    {
        var ffmpeg = ResolveFfmpegForFixture();
        if (ffmpeg is null)
        {
            return null; // No ffmpeg on this host; the fake-runtime tests carry the flow coverage.
        }

        var output = Path.Combine(directory, fileName);
        Directory.CreateDirectory(directory);
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-y");
        start.ArgumentList.Add("-hide_banner");
        start.ArgumentList.Add("-loglevel");
        start.ArgumentList.Add("error");
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("lavfi");
        start.ArgumentList.Add("-i");
        start.ArgumentList.Add("sine=frequency=1000:duration=6");
        foreach (var argument in codecArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            start.ArgumentList.Add(argument);
        }
        start.ArgumentList.Add(output);
        using var process = Process.Start(start)!;
        var fixtureStderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit(30000);
        Assert.True(process.ExitCode == 0,
            $"fixture generation failed: {process.ExitCode} {await fixtureStderr}");
        Assert.True(File.Exists(output), "fixture file must exist after generation");
        return output;
    }

    private static string Sha256Hex(string path)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    private static string WriteFakeTool(string directory, string name, string logPath, string body)
    {
        var fake = Path.Combine(directory, name);
        File.WriteAllText(fake, $"#!/usr/bin/env bash\necho \"$*\" >> '{logPath}'\n{body}");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return fake;
    }

    private static (IReadOnlyList<string> ValueLines, IReadOnlyList<string> RequestLines) ReadRecognizerLog(string logPath)
    {
        if (!File.Exists(logPath))
        {
            return (Array.Empty<string>(), Array.Empty<string>());
        }

        var lines = File.ReadAllLines(logPath).Where(line => line.Length > 0).ToList();
        return (
            lines.Where(line => !line.StartsWith("REQUEST ", StringComparison.Ordinal)).ToList(),
            lines.Where(line => line.StartsWith("REQUEST ", StringComparison.Ordinal)).ToList());
    }

    [Fact]
    public async Task Eac3AtmosFixture_IsDecodedIntoTemporaryPcmForFingerprinting()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return; // TMPDIR redirection and unix file modes below.
        }

        var script = Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        using var env = new EnvironmentFixture();
        var audio = await CreateAudioFixture(env.ContentRootPath, "atmos-track.mp4", "-c:a eac3 -b:a 384k");
        if (audio is null) return;
        var before = Sha256Hex(audio);
        var log = Path.Combine(env.ContentRootPath, "recognizer.log");
        var tempDir = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "tmpdec")).FullName;

        var run = await RunRecognizerShimAsync(script, "recognize", audio, log, tempDir);

        Assert.True(run.ExitCode == 0, run.Stderr + run.Stdout);
        var json = JsonDocument.Parse(run.Stdout).RootElement;
        Assert.True(json.GetProperty("ok").GetBoolean(), run.Stdout);
        Assert.Equal("123", json.GetProperty("summary").GetProperty("trackId").GetString());
        Assert.True(json.GetProperty("timings").TryGetProperty("decode", out _), run.Stderr);
        var (values, requests) = ReadRecognizerLog(log);
        var value = Assert.Single(values);
        _ = Assert.Single(requests);
        Assert.EndsWith(".wav", value);
        Assert.NotEqual(audio, value);
        Assert.False(File.Exists(value), "the temporary decode file must be deleted after a successful run");
        Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));
        Assert.Equal(before, Sha256Hex(audio));
    }

    [Fact]
    public async Task SupportedFlacFixture_KeepsTheDirectRecognitionPath()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var script = Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        using var env = new EnvironmentFixture();
        var audio = await CreateAudioFixture(env.ContentRootPath, "track.flac", "-c:a flac");
        if (audio is null) return;
        var before = Sha256Hex(audio);
        var log = Path.Combine(env.ContentRootPath, "recognizer.log");
        var tempDir = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "tmpdec")).FullName;

        var run = await RunRecognizerShimAsync(script, "recognize", audio, log, tempDir);

        Assert.True(run.ExitCode == 0, run.Stderr + run.Stdout);
        var json = JsonDocument.Parse(run.Stdout).RootElement;
        Assert.True(json.GetProperty("ok").GetBoolean(), run.Stdout);
        Assert.False(json.GetProperty("timings").TryGetProperty("decode", out _),
            "a supported codec must not take the decode path");
        var (values, requests) = ReadRecognizerLog(log);
        Assert.Equal(audio, Assert.Single(values));
        _ = Assert.Single(requests);
        Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));
        Assert.Equal(before, Sha256Hex(audio));
    }

    [Theory]
    [InlineData("failing-ffmpeg")]
    [InlineData("missing-ffmpeg")]
    public async Task Eac3DecodeFailure_IsReportedAsAudioDecodeWithoutShazamRequest(string scenario)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var script = Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        using var env = new EnvironmentFixture();
        var audio = await CreateAudioFixture(env.ContentRootPath, "atmos-track.mp4", "-c:a eac3 -b:a 384k");
        if (audio is null) return;
        var log = Path.Combine(env.ContentRootPath, "recognizer.log");
        var tempDir = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "tmpdec")).FullName;
        var ffmpeg = scenario == "failing-ffmpeg"
            ? WriteFakeTool(env.ContentRootPath, "shazam-fake-ffmpeg-failing", log, "exit 3")
            : Path.Combine(env.ContentRootPath, "no-such-ffmpeg");

        var run = await RunRecognizerShimAsync(script, "recognize", audio, log, tempDir, ffmpeg: ffmpeg);

        Assert.Equal(1, run.ExitCode);
        var json = JsonDocument.Parse(run.Stdout).RootElement;
        Assert.False(json.GetProperty("ok").GetBoolean(), run.Stdout);
        Assert.Equal("decode", json.GetProperty("stage").GetString());
        Assert.Equal("audio-decode", json.GetProperty("failureKind").GetString());
        var error = json.GetProperty("error").GetString()!;
        Assert.Contains("audio decode failed", error);
        if (scenario == "failing-ffmpeg")
        {
            Assert.Contains("FFmpeg exited with code 3", error);
        }
        else
        {
            Assert.Contains("FFmpeg is not available", error);
        }

        var (_, requests) = ReadRecognizerLog(log);
        Assert.Empty(requests);
        Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));
    }

    [Fact]
    public async Task DecodeTimeout_TerminatesFfmpegAndCleansTheTemporaryFile()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var script = Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        using var env = new EnvironmentFixture();
        var audio = await CreateAudioFixture(env.ContentRootPath, "atmos-track.mp4", "-c:a eac3 -b:a 384k");
        if (audio is null) return;
        var log = Path.Combine(env.ContentRootPath, "recognizer.log");
        var tempDir = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "tmpdec")).FullName;
        var fake = WriteFakeTool(env.ContentRootPath, "shazam-fake-ffmpeg-timeout", log, "exec sleep 30");

        var run = await RunRecognizerShimAsync(script, "recognize", audio, log, tempDir,
            ffmpeg: fake, fingerprintTimeout: "0.3");

        Assert.Equal(1, run.ExitCode);
        var json = JsonDocument.Parse(run.Stdout).RootElement;
        Assert.False(json.GetProperty("ok").GetBoolean(), run.Stdout);
        Assert.Equal("decode", json.GetProperty("stage").GetString());
        Assert.Equal("audio-decode", json.GetProperty("failureKind").GetString());
        Assert.Contains("timed out", json.GetProperty("error").GetString());
        var (values, requests) = ReadRecognizerLog(log);
        Assert.Empty(requests);
        var tempPath = Assert.Single(values).Split(' ')[^1];
        Assert.False(File.Exists(tempPath), "the temporary decode file must be deleted after a timeout");
        Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));

        // exec sleep 30 replaces the shell, so the killed pid is the fake ffmpeg itself.
        try
        {
            using var pgrep = Process.Start(new ProcessStartInfo("pgrep", "-f shazam-fake-ffmpeg-timeout")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            pgrep.WaitForExit(2000);
            Assert.Equal(1, pgrep.ExitCode);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // pgrep is not installed; the exit-code and cleanup assertions above carry the proof.
        }
    }

    [Fact]
    public async Task ConcurrentEac3RecognitionAttempts_DecodeIntoSeparateTemporaryPaths()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var script = Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        using var env = new EnvironmentFixture();
        var audio = await CreateAudioFixture(env.ContentRootPath, "atmos-track.mp4", "-c:a eac3 -b:a 384k");
        if (audio is null) return;
        var log = Path.Combine(env.ContentRootPath, "recognizer.log");
        var tempDir = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "tmpdec")).FullName;

        var first = RunRecognizerShimAsync(script, "slow-recognize", audio, log, tempDir);
        var second = RunRecognizerShimAsync(script, "slow-recognize", audio, log, tempDir);
        await Task.WhenAll(first, second);

        var runs = new[] { await first, await second };
        Assert.All(runs, run => Assert.True(run.ExitCode == 0, run.Stderr + run.Stdout));
        Assert.All(runs, run =>
        {
            var json = JsonDocument.Parse(run.Stdout).RootElement;
            Assert.True(json.GetProperty("ok").GetBoolean(), run.Stdout);
        });
        var (values, requests) = ReadRecognizerLog(log);
        Assert.Equal(2, requests.Count);
        Assert.Equal(2, values.Count);
        Assert.NotEqual(values[0], values[1]);
        Assert.All(values, value => Assert.EndsWith(".wav", value));
        Assert.All(values, value => Assert.False(File.Exists(value)));
        Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));
    }

    [Fact]
    public void RecognizerStartInfo_PassesResolvedFfmpegToolsToTheScript()
    {
        using var env = new EnvironmentFixture();
        var bin = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "ffbin"));
        var ffmpegFake = Path.Combine(bin.FullName, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        var ffprobeFake = Path.Combine(bin.FullName, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        File.WriteAllText(ffmpegFake, string.Empty);
        File.WriteAllText(ffprobeFake, string.Empty);
        var script = Path.Combine(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "print('stub recognizer')\n");
        using var service = CreateService(env);
        var method = typeof(ShazamRecognitionService).GetMethod(
            "CreateRecognizerProcessStartInfo", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var originalFfmpeg = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH");
        var originalFfprobe = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFPROBE_PATH");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", ffmpegFake);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFPROBE_PATH", ffprobeFake);

            var startInfo = (ProcessStartInfo)method.Invoke(
                service, [script, "song.flac", "python3", (int?)null])!;

            var arguments = startInfo.ArgumentList;
            Assert.Contains("--ffmpeg", arguments);
            Assert.Equal(ffmpegFake, arguments[arguments.IndexOf("--ffmpeg") + 1]);
            Assert.Contains("--ffprobe", arguments);
            Assert.Equal(ffprobeFake, arguments[arguments.IndexOf("--ffprobe") + 1]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", originalFfmpeg);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFPROBE_PATH", originalFfprobe);
        }
    }

    [Fact]
    public async Task Cancellation_DeletesTheTemporaryDecodeFileAfterKillingTheTree()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        // The host only cleans up decode targets inside the shared temp root;
        // the test must place its target where the production script does.
        var tempDir = Directory.CreateTempSubdirectory("shazam-decode-test-").FullName;
        var decodeTarget = Path.Combine(tempDir, "shazam-decode-launcher.wav");
        File.WriteAllText(script, $$"""
            import json,sys,time
            print(json.dumps({"shazamStage": "fingerprint", "decodeTempPath": {{JsonSerializer.Serialize(decodeTarget)}}}), file=sys.stderr, flush=True)
            open({{JsonSerializer.Serialize(decodeTarget)}}, 'w').close()
            time.sleep(30)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(service, cancellation.Token));

            Assert.False(File.Exists(decodeTarget),
                "the host must delete the temporary decode file after killing the recognizer tree");
            Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Cancellation_IgnoresAnnouncedDecodePathsOutsideTheRecognizerNamespace()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        var decoy = Path.Combine(env.ContentRootPath, "victim.txt");
        File.WriteAllText(script, $$"""
            import json,sys,time
            print(json.dumps({"shazamStage": "fingerprint", "decodeTempPath": {{JsonSerializer.Serialize(decoy)}}}), file=sys.stderr, flush=True)
            time.sleep(30)
            """);
        File.WriteAllText(decoy, "must not be deleted");
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(service, cancellation.Token));

        Assert.True(File.Exists(decoy), "a non-decode-namespace path must never be deleted by the host");
    }

    [Fact]
    public async Task HungFfprobe_FallsBackToTheDirectRecognitionPath()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var script = Path.Combine(RepoRoot(), "DeezSpoTag.Web", "Tools", "shazam_port", "recognize.py");
        using var env = new EnvironmentFixture();
        var audio = await CreateAudioFixture(env.ContentRootPath, "atmos-track.mp4", "-c:a eac3 -b:a 384k");
        if (audio is null) return;
        var before = Sha256Hex(audio);
        var log = Path.Combine(env.ContentRootPath, "recognizer.log");
        var tempDir = Directory.CreateDirectory(Path.Combine(env.ContentRootPath, "tmpdec")).FullName;
        var fakeProbe = WriteFakeTool(env.ContentRootPath, "shazam-fake-ffprobe-hang", log, "exec sleep 30");

        var run = await RunRecognizerShimAsync(script, "recognize", audio, log, tempDir,
            ffprobe: fakeProbe, fingerprintTimeout: "8");

        Assert.True(run.ExitCode == 0, run.Stderr + run.Stdout);
        Assert.Contains("did not answer within", run.Stderr);
        var (_, requests) = ReadRecognizerLog(log);
        // An undeterminable codec must keep the existing direct path: the
        // recognizer receives the original file, not a temporary decode. The
        // fake probe also echoes its own arguments into the log; those lines
        // start with the ffprobe flags and are not recognition values.
        var values = ReadRecognizerLog(log).ValueLines
            .Where(line => !line.StartsWith("-v ", StringComparison.Ordinal)).ToList();
        Assert.Equal(audio, Assert.Single(values));
        _ = Assert.Single(requests);
        Assert.Empty(Directory.GetFiles(tempDir, "shazam-decode-*"));
        Assert.Equal(before, Sha256Hex(audio));
    }

    private static void WriteSecondWindowRateLimitScript(EnvironmentFixture env)
    {
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1])
            if window==12:
                print(json.dumps({'ok':True,'matched':True,'summary':{'trackId':'100','title':'Song 100','artist':'Artist'}}))
            else:
                print(json.dumps({'ok':False,'rateLimited':True,'error':'https://amp.shazam.com/tag rate limited the request'}))
                sys.exit(1)
            """);
    }

    [Fact]
    public void RateLimitedShazamSkipsEnrichmentWithoutPausingTheRun()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys
            print(json.dumps({'ok':False,'rateLimited':True,'error':'https://amp.shazam.com/tag rate limited the request'}))
            sys.exit(1)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var file = Path.Join(env.ContentRootPath, "recording.flac");
        File.WriteAllText(file, "fixture");
        var runnerType = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
        var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(runnerType);
        runnerType.GetField("_shazamRecognitionService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner, service);
        runnerType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner,
            NullLogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>.Instance);
        var cache = new Dictionary<string, ShazamRecognitionInfo?>();
        var context = Activator.CreateInstance(runnerType.GetNestedType("ShazamEnrichmentContext", BindingFlags.NonPublic)!,
            file, new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo
            {
                Title = "Song", Artist = "Artist", Artists = ["Artist"],
                HasEmbeddedTitle = true, HasEmbeddedArtist = true
            },
            new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.AutoTagRunnerConfig { ForceShazam = true },
            true, true, cache, (Action<string>)(_ => { }))!;
        var result = runnerType.GetMethod("TryApplyShazam", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, [context, CancellationToken.None])!;

        Assert.False((bool)result.GetType().GetProperty("UsedShazam")!.GetValue(result)!);
        Assert.False((bool)result.GetType().GetProperty("IsFatal")!.GetValue(result)!);
        Assert.Equal("Infrastructure", result.GetType().GetProperty("FailureKind")!.GetValue(result)!.ToString());
        Assert.Empty(cache);
    }

    [Fact]
    public void ExternalFingerprintPrepassReportsThrottleAsUnverifiedNotNoMatch()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys
            print(json.dumps({'ok':False,'rateLimited':True,'error':'rate limited the request'}))
            sys.exit(1)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        object?[] create = ["flac", null];
        var file = (string)typeof(AutoTagCreditRoleFileRoundTripTest)
            .GetMethod("NewTrack", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, create)!;
        try
        {
            var runnerType = typeof(DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner);
            var runner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(runnerType);
            runnerType.GetField("_shazamRecognitionService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(runner, service);
            runnerType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(runner, NullLogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>.Instance);
            var plan = Activator.CreateInstance(runnerType.GetNestedType("AutoTagRunPlan", BindingFlags.NonPublic)!, true)!;
            var planType = plan.GetType();
            planType.GetProperty("Files")!.SetValue(plan, new List<string> { file });
            planType.GetProperty("EffectivePlatforms")!.SetValue(plan, new List<string> { "itunes" });
            planType.GetProperty("TargetPath")!.SetValue(plan, Path.GetDirectoryName(file)!);
            planType.GetProperty("Config")!.SetValue(plan,
                new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.AutoTagRunnerConfig { ForceShazam = true });
            planType.GetProperty("ShazamCache")!.SetValue(plan, new Dictionary<string, ShazamRecognitionInfo?>());
            var statuses = new List<DeezSpoTag.Web.Services.TaggingStatusWrap>();

            var continued = (bool)runnerType.GetMethod("TryApplyShazamAndPrepareExternalAudio",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(runner,
                [plan, 0, (Action<DeezSpoTag.Web.Services.TaggingStatusWrap>)statuses.Add,
                    (Action<string>)(_ => { }), CancellationToken.None])!;

            Assert.True(continued);
            Assert.Contains(statuses, status => status.Status?.Outcome == "fingerprint_unverified");
            Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "fingerprint_no_match");
        }
        finally
        {
            Directory.Delete((string)create[1]!, true);
        }
    }

    [Fact]
    public async Task RateLimitedMatcherDoesNotCacheAFalseNoMatch()
    {
        using var env = new EnvironmentFixture();
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,pathlib
            with open(pathlib.Path(sys.argv[1]).with_name('windows.txt'),'a') as f:f.write('run\n')
            print(json.dumps({'ok':False,'rateLimited':True,'error':'rate limited the request'}))
            sys.exit(1)
            """);
        using var service = CreateService(env);
        ApplyProbe(service, true, false, null);
        var file = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(file, "fixture");
        var matcher = new DeezSpoTag.Web.Services.AutoTag.ShazamMatcher(service,
            NullLogger<DeezSpoTag.Web.Services.AutoTag.ShazamMatcher>.Instance);
        var cache = new Dictionary<string, ShazamRecognitionInfo?>();
        var info = new DeezSpoTag.Web.Services.AutoTag.AutoTagAudioInfo { Title = "Song", Artist = "Artist" };

        Assert.Null(await matcher.MatchAsync(file, info, new(), new(), cache, CancellationToken.None));
        Assert.Empty(cache);
        typeof(ShazamRecognitionService).GetField("_rateLimitedUntilUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Null(await matcher.MatchAsync(file, info, new(), new(), cache, CancellationToken.None));
        Assert.Equal(2, File.ReadAllLines(Path.Join(env.ContentRootPath, "windows.txt")).Length);
    }

    [Fact]
    public async Task SyncAndAsyncRecognition_ShareTheSameFingerprintSelection()
    {
        using var env = new EnvironmentFixture();
        WriteRecognitionScript(env, "repeat");
        using var service = CreateService(env);
        var audio = Path.Join(env.ContentRootPath, "audio.flac");
        await File.WriteAllTextAsync(audio, "fixture");

        var sync = service.Recognize(audio, CancellationToken.None);
        var asyncResult = await service.RecognizeAsync(audio, CancellationToken.None);

        Assert.NotNull(sync);
        Assert.NotNull(asyncResult);
        Assert.Equal(sync!.TrackId, asyncResult!.TrackId);
        Assert.Equal(sync.Title, asyncResult.Title);
    }

    private static void WriteRecognitionScript(EnvironmentFixture env, string scenario)
    {
        var script = Path.Join(env.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1])
            scenario='__SCENARIO__'
            if scenario=='errors' or (scenario=='error-then-match' and window==12):
                error='first failure' if window==12 else 'second failure'
                print(json.dumps({'ok':False,'matched':False,'error':error}))
            elif scenario=='conflict':
                track='100' if window==12 else '200'
                print(json.dumps({'ok':True,'matched':True,'summary':{'trackId':track,'title':'Song '+track,'artist':'Artist'}}))
            elif scenario=='error-then-match' or scenario=='repeat':
                print(json.dumps({'ok':True,'matched':True,'summary':{'trackId':'100','title':'Song 100','artist':'Artist'}}))
            else:
                print(json.dumps({'ok':True,'matched':False}))
            """.Replace("__SCENARIO__", scenario, StringComparison.Ordinal));
    }

    private const string FakePreZeroNineRuntimePython = """
        #!/usr/bin/env python3
        import sys, pathlib
        args = sys.argv[1:]
        if args and args[0] == '--version':
            sys.exit(0)
        if args and args[0] == '-c' and len(args) > 1:
            if (pathlib.Path(__file__).parents[2] / 'repaired.marker').exists():
                sys.exit(0)
            print("ImportError: cannot import name 'RateLimited' from 'shazamio'", file=sys.stderr)
            sys.exit(1)
        sys.exit(1)
        """;

    /// <summary>
    /// Installs a shazam_port runtime where python imports every pre-0.9 symbol fine but
    /// fails on the recognizer's RateLimited import, exactly like the stale 0.8.1 venv;
    /// the marker file stands in for the dependency repair.
    /// </summary>
    private static void WritePortedRuntime(EnvironmentFixture env)
    {
        var port = Path.Combine(env.ContentRootPath, "Tools", "shazam_port");
        Directory.CreateDirectory(Path.Combine(port, ".venv", "bin"));
        File.WriteAllText(Path.Combine(port, "recognize.py"), "print('stub recognizer')\n");
        var python = Path.Combine(port, ".venv", "bin", "python3");
        File.WriteAllText(python, FakePreZeroNineRuntimePython);
        File.SetUnixFileMode(python, UnixFileMode.UserRead | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static IEnumerable<string> ImportedStartupSymbols(string script)
    {
        foreach (var line in script.Split('\n'))
        {
            var trimmed = line.Trim();
            const string marker = " import ";
            if (!trimmed.StartsWith("from shazamio ", StringComparison.Ordinal)
                && !trimmed.StartsWith("from aiohttp_retry ", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var symbol in trimmed[(trimmed.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].Split(','))
            {
                if (symbol.Trim().Length > 0)
                {
                    yield return symbol.Trim();
                }
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> RunPythonAsync(
        string python, string flag, string code, IReadOnlyList<string> arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = python,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.StartInfo.ArgumentList.Add(flag);
        process.StartInfo.ArgumentList.Add(code);
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, (await stdout + await stderr).Trim());
    }

    private static string RepoRoot() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));

    private static ShazamRecognitionService CreateService(EnvironmentFixture env) => new(env, null!, NullLogger<ShazamRecognitionService>.Instance);
    private static void ApplyProbe(ShazamRecognitionService service, bool available, bool timedOut, string? error)
    {
        var method = typeof(ShazamRecognitionService).GetMethod("RecordRuntimeProbeResult", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(service, [available, timedOut, error, DateTimeOffset.UtcNow]);
    }
    private static async Task<object> Run(ShazamRecognitionService service, CancellationToken token)
    {
        var method = typeof(ShazamRecognitionService).GetMethod("RunPortedRecognizerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, ["audio.flac", null, token])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
    private static string State(object result) => result.GetType().GetProperty("State")!.GetValue(result)!.ToString()!;
    private sealed class EnvironmentFixture : IWebHostEnvironment, IDisposable
    {
        public string ContentRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "shazam-reliability-" + Guid.NewGuid().ToString("N"));
        public string WebRootPath { get; set; } = "";
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Development";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public void Dispose() { if (Directory.Exists(ContentRootPath)) Directory.Delete(ContentRootPath, true); }
    }
}
