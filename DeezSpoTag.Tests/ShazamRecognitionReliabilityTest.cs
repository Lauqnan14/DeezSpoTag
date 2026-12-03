using System;
using System.Diagnostics;
using System.IO;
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
        var context = Activator.CreateInstance(contextType, file, info, config, true, true, cache, (Action<string>)(_ => { }))!;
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

    [Theory]
    [InlineData("success", true, "complete")]
    [InlineData("fingerprint", false, "fingerprint")]
    [InlineData("request", false, "request")]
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
            fake.HTTPClient=lambda **kw:kw
            fake.SearchParams=lambda **kw:kw
            class Core:
                async def recognize_path(self,value,options):
                    assert value=='audio.flac' and options['segment_duration_seconds']==12
                    if scenario=='fingerprint': await asyncio.sleep(1)
                    return 'verified-signature'
            class Shazam:
                def __init__(self,**kw):
                    assert kw['language']=='en-US' and kw['endpoint_country']=='US'
                    self.core_recognizer=Core()
                async def send_recognize_request_v2(self,sig):
                    assert sig=='verified-signature'
                    if scenario=='request': await asyncio.sleep(1)
                    return {'matches':[{}],'track':{'key':'123','title':'Song','subtitle':'Artist','hub':{'options':[{'actions':[{'uri':'https://music.apple.com/us/album/song/99?i=42'}]}]}}}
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
        if (scenario is "success" or "request") Assert.Contains("\"stage\": \"request\"", stderr);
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
