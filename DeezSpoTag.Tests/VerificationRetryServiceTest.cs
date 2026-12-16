using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the repository surface that verification-driven retry selects on: the enqueue stamp,
/// the failed-item query, and the release clear.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class VerificationRetryServiceTest : IDisposable
{
    private readonly string _tempRoot;

    public VerificationRetryServiceTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-verify-retry-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("engine")]
    [InlineData("combined")]
    [InlineData("conditional-payload")]
    [InlineData("conditional-identity")]
    [InlineData("identity")]
    [InlineData("destinations")]
    public async Task PublicPlanAddedAfterEnqueueBecomesEligibleWithoutRestart(string update)
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "plan-update"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var configuration = settings.LoadSettings();
        configuration.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(configuration);
        var repository = CreateRepository();
        var item = CreateItem("changed-plan") with { Engine = "apple" };
        await repository.EnqueueAsync(item);
        var before = await ReadStampAsync(repository, item.QueueUuid);
        Assert.False(before.Flag);
        const string plan = "{\"fallbackPlan\":[{\"engine\":\"tidal\",\"quality\":\"LOSSLESS\"}]}";
        var changed = item with { Engine = "tidal", PayloadJson = "{}" };
        switch (update)
        {
            case "payload": await repository.UpdatePayloadAsync(item.QueueUuid, plan); break;
            case "engine": await repository.UpdateEngineAsync(item.QueueUuid, "tidal"); break;
            case "combined": await repository.UpdatePayloadAndEngineAsync(item.QueueUuid, "apple", plan); break;
            case "conditional-payload": Assert.True(await repository.TryUpdateQueuedPayloadIfCurrentAsync(item.QueueUuid, "{}", plan)); break;
            case "conditional-identity": Assert.True(await repository.TryUpdateQueuedIdentityIfCurrentAsync(changed, "{}")); break;
            case "identity": await repository.UpdateQueueIdentityAsync(changed); break;
            case "destinations": await repository.UpdateFinalDestinationsAsync(item.QueueUuid, "{}", plan); break;
        }
        var after = await ReadStampAsync(repository, item.QueueUuid);
        Assert.True(after.Flag);
        Assert.Equal(before.QueuedAt, after.QueuedAt);
        await repository.UpdateStatusAsync(item.QueueUuid, "failed");
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(1, await service.OnSessionVerifiedAsync("tidal", async (uuid, verifiedAt, providers, token) =>
        {
            await repository.UpdateStatusAsync(uuid, "queued", cancellationToken: token);
            return true;
        }));
        await repository.UpdateStatusAsync(item.QueueUuid, "failed");
        await repository.UpdateEngineAsync(item.QueueUuid, "qobuz");
        Assert.Equal(0, await service.RecoverPendingAsync((_, _, _, _) => throw new Exception("Verification already consumed")));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("cancelled")]
    [InlineData("canceled")]
    public async Task ChangingTerminalItemEngineDoesNotRestoreRecoveryEligibility(string status)
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("terminal") with { Engine = "deezer" });
        await repository.UpdateStatusAsync("terminal", status);
        await repository.UpdateEngineAsync("terminal", "tidal");
        Assert.False((await ReadStampAsync(repository, "terminal")).Flag);
        Assert.Empty(await repository.GetFailedForVerificationRetryAsync(true));
    }

    [Fact]
    public void VerifyAllDefersRecoveryUntilAllPlatformsHaveBeenAttempted()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml"))) root = root.Parent;
        Assert.NotNull(root);
        var script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        let calls=[],failTidal=false,reloads=0,challenge=false,completeBody;
        let listener;
        const window={location:{origin:'http://localhost:8668'},setTimeout,clearTimeout,setInterval,clearInterval,addEventListener:(event,handler)=>listener=handler,removeEventListener:()=>{},open:()=>{const popup={closed:false,close(){this.closed=true}};setTimeout(()=>listener({origin:'http://localhost:8668',data:{type:'zarz_grant',grant:'fixture'}}),0);return popup}};
        const ctx=vm.createContext({URLSearchParams,console,encodeURIComponent,document:{querySelectorAll:()=>[]},
          window,
          fetch:async (url,options)=>{calls.push(url);if(url.endsWith('/complete'))completeBody=JSON.parse(options.body);return {ok:!(failTidal&&url.includes('/tidal/')),json:async()=>({authenticated:!challenge||url.endsWith('/complete')||!url.includes('deferRetry='),verificationUrl:'https://api.zarz.moe/verify',releasedFailedItems:2})}},
          buildLoginApiHeaders:()=>({}),reloadPublicDownloadSession:async()=>reloads++,getApiErrorMessage:async()=> 'unavailable',showToast:()=>{}});
        const runStart=source.indexOf('async function runPublicDownloadVerification('),runEnd=source.indexOf('async function startPublicDownloadVerification(',runStart);
        const allStart=source.indexOf('async function startAllPublicDownloadVerifications()'),allEnd=source.indexOf('function extractPublicDownloadGrant(',allStart);
        const configStart=source.indexOf('const PUBLIC_API_PROVIDER_CONFIG ='),configEnd=source.indexOf('const publicApiProviderStates',configStart);
        const grantStart=source.indexOf('function extractPublicDownloadGrant('),grantEnd=source.indexOf('function renderTidalInfo(',grantStart);
        vm.runInContext(source.slice(configStart,configEnd)+source.slice(runStart,runEnd)+source.slice(allStart,allEnd)+source.slice(grantStart,grantEnd)+'\nglobalThis.testConfig=PUBLIC_API_PROVIDER_CONFIG;',ctx);
        (async()=>{
          await ctx.startAllPublicDownloadVerifications();
          assert.equal(calls.length,5);assert(calls.slice(0,4).every(url=>url.endsWith('?deferRetry=true')));
          assert.equal(new URLSearchParams(calls[4].split('?')[1]).get('verifiedProviders'),'qobuz,tidal,amazon,deezer');assert.equal(reloads,4);
          calls=[];failTidal=true;
          await ctx.startAllPublicDownloadVerifications();
          assert.equal(calls.length,5);assert.equal(new URLSearchParams(calls[4].split('?')[1]).get('verifiedProviders'),'qobuz,amazon,deezer');
          calls=[];failTidal=false;
          await ctx.runPublicDownloadVerification(ctx.testConfig.qobuz);
          assert(calls[0].endsWith('?deferRetry=false'),'Already-authenticated single verification must invoke recovery');
          calls=[];challenge=true;
          await ctx.runPublicDownloadVerification(ctx.testConfig.qobuz,{deferRetry:true});
          assert.equal(completeBody.deferRetry,true);assert.equal(completeBody.grant,'fixture');
          assert.equal(calls.length,2);assert(calls[1].endsWith('/complete'));
        })().catch(e=>{console.error(e);process.exitCode=1});
        """;
        var start = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(script); start.ArgumentList.Add(root!.FullName);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEnd(); process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async Task CentralEnqueueTracksPublicApiFilesAfterEarlierVerifications()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "central"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var store = new PublicApiSessionVerificationStore(settings);
        foreach (var slug in PublicApiSessionVerificationStore.PublicApiSlugs) store.RecordVerified(slug);
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("public-path"), CancellationToken.None);
        Assert.True((await ReadStampAsync(repository, "public-path")).Flag);
        await repository.EnqueueAsync(CreateItem("public-plan") with { Engine = "deezer", PayloadJson = "{\"FallbackPlan\":[{\"StepId\":\"step-0\",\"Engine\":\"tidal\",\"Quality\":\"flac\",\"RequiredInputs\":[],\"ResolutionStrategy\":\"direct_url\"}]}" }, CancellationToken.None);
        Assert.True((await ReadStampAsync(repository, "public-plan")).Flag);
    }

    [Fact]
    public async Task EnqueueAsync_DefaultsToNotStampedAndRecordsQueuedAt()
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("unstamped") with { Engine = "apple" }, CancellationToken.None);

        var (flag, queuedAt) = await ReadStampAsync(repository, "unstamped");

        // Existing callers that never set the flag must behave exactly as before this column existed.
        Assert.False(flag);
        Assert.NotNull(queuedAt);
    }

    [Fact]
    public async Task EnqueueAsync_PersistsTheStampWhenTheCallerSetsIt()
    {
        var repository = CreateRepository();
        var queuedAt = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
        await repository.EnqueueAsync(
            CreateItem("stamped") with
            {
                PublicApiUnverifiedWhenQueued = true,
                LastQueuedAtUtc = queuedAt
            },
            CancellationToken.None);

        var (flag, persistedAt) = await ReadStampAsync(repository, "stamped");

        Assert.True(flag);
        Assert.Equal(queuedAt, persistedAt);
    }

    [Fact]
    public async Task MarkPublicApiUnverifiedWhenQueuedAsync_StampsAnExistingRow()
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("late-stamp"), CancellationToken.None);

        var stampedAt = new DateTimeOffset(2026, 6, 7, 8, 9, 10, TimeSpan.Zero);
        await repository.MarkPublicApiUnverifiedWhenQueuedAsync("late-stamp", true, stampedAt, CancellationToken.None);

        var (flag, persistedAt) = await ReadStampAsync(repository, "late-stamp");
        Assert.True(flag);
        Assert.Equal(stampedAt, persistedAt);
    }

    [Fact]
    public async Task GetFailedForVerificationRetryAsync_ReturnsOnlyStampedFailedItems()
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("stamped-failed") with { Status = "failed", PublicApiUnverifiedWhenQueued = true },
            CancellationToken.None);
        await repository.EnqueueAsync(
            CreateItem("unstamped-failed") with { Engine = "apple", Status = "failed" },
            CancellationToken.None);
        await repository.EnqueueAsync(
            CreateItem("stamped-queued") with { Status = "queued", PublicApiUnverifiedWhenQueued = true },
            CancellationToken.None);

        var candidates = await repository.GetFailedForVerificationRetryAsync(
            requireUnverifiedFlag: true,
            CancellationToken.None);

        Assert.Equal(new[] { "stamped-failed" }, candidates.ToArray());
    }

    [Fact]
    public async Task GetFailedForVerificationRetryAsync_InitialSweepReturnsEveryFailedItem()
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("stamped-failed") with { Status = "failed", PublicApiUnverifiedWhenQueued = true },
            CancellationToken.None);
        await repository.EnqueueAsync(
            CreateItem("unstamped-failed") with { Engine = "apple", Status = "failed" },
            CancellationToken.None);

        var candidates = await repository.GetFailedForVerificationRetryAsync(
            requireUnverifiedFlag: false,
            CancellationToken.None);

        Assert.Equal(2, candidates.Count);
        Assert.Contains("stamped-failed", candidates);
        Assert.Contains("unstamped-failed", candidates);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("cancelled")]
    public async Task GetFailedForVerificationRetryAsync_NeverReturnsUserCancelledItems(string status)
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("cancelled-item") with
            {
                Status = status,
                PublicApiUnverifiedWhenQueued = true
            },
            CancellationToken.None);

        // A user cancellation is final in both modes: the initial sweep included.
        Assert.Empty(await repository.GetFailedForVerificationRetryAsync(true, CancellationToken.None));
        Assert.Empty(await repository.GetFailedForVerificationRetryAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task ClearPublicApiRetryFlagAsync_StopsFurtherReleases()
    {
        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("released") with { Status = "failed", PublicApiUnverifiedWhenQueued = true },
            CancellationToken.None);

        await repository.ClearPublicApiRetryFlagAsync("released", CancellationToken.None);

        var (flag, _) = await ReadStampAsync(repository, "released");
        Assert.False(flag);
        Assert.Empty(await repository.GetFailedForVerificationRetryAsync(true, CancellationToken.None));
    }

    [Fact]
    public async Task OnSessionVerifiedAsync_ReleasesRegardlessOfEnabledEngines()
    {
        // Soulseek enabled alongside the public APIs must not disable this mechanism. There is no
        // configuration gate: verification always releases the items that were waiting on it.
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "always"));
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.Service = "qobuz";
        settings.Soulseek.AutomationEnabled = true;
        settingsService.SaveSettings(settings);

        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("mixed-engine-item") with { Status = "failed", PublicApiUnverifiedWhenQueued = true },
            CancellationToken.None);

        var releasedUuids = new List<string>();
        var service = new VerificationRetryService(
            repository,
            new PublicApiSessionVerificationStore(settingsService),
            settingsService,
            new NullActivityLogWriter(),
            NullLogger<VerificationRetryService>.Instance);

        var released = await service.OnSessionVerifiedAsync(
            "qobuz",
            (uuid, verifiedAt, providers, _) =>
            {
                releasedUuids.Add(uuid);
                return Task.FromResult(true);
            },
            CancellationToken.None);

        Assert.Equal(1, released);
        Assert.Equal(new[] { "mixed-engine-item" }, releasedUuids.ToArray());
    }

    [Fact]
    public async Task CentralEnqueueTracksPublicFilesRegardlessOfOtherEnabledEngines()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "stamp"));
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.Service = "qobuz";
        settings.Soulseek.AutomationEnabled = true;
        settingsService.SaveSettings(settings);

        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("to-stamp"), CancellationToken.None);
        var (flag, _) = await ReadStampAsync(repository, "to-stamp");
        Assert.True(flag);
    }

    [Fact]
    public async Task OnSessionVerifiedAsync_InitialSweepReleasesEveryFailedItemThenOnlyStampedOnes()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "sweep"));
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.Service = "qobuz";
        settingsService.SaveSettings(settings);

        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("first-sweep-stamped") with { Status = "failed", PublicApiUnverifiedWhenQueued = true },
            CancellationToken.None);
        await repository.EnqueueAsync(
            CreateItem("first-sweep-unstamped") with { Engine = "deezer", Status = "failed" },
            CancellationToken.None);

        var service = new VerificationRetryService(
            repository,
            new PublicApiSessionVerificationStore(settingsService),
            settingsService,
            new NullActivityLogWriter(),
            NullLogger<VerificationRetryService>.Instance);

        // Recovery keeps the flag until success; the verification epoch prevents duplicate release.
        async Task<bool> ReleaseAsync(string uuid, CancellationToken token)
        {
            await repository.UpdateStatusAsync(uuid, "queued", cancellationToken: token);
            return true;
        }

        var firstSweep = new List<string>();
        Assert.Equal(2, await service.OnSessionVerifiedAsync(
            "qobuz",
            (uuid, verifiedAt, providers, token) =>
            {
                firstSweep.Add(uuid);
                return ReleaseAsync(uuid, token);
            },
            CancellationToken.None));
        Assert.Equal(2, firstSweep.Count);

        // A second verification must not repeat the unfiltered sweep.
        await repository.EnqueueAsync(
            CreateItem("second-unstamped") with { Engine = "deezer", Status = "failed" },
            CancellationToken.None);
        var secondSweep = new List<string>();
        Assert.Equal(0, await service.OnSessionVerifiedAsync(
            "tidal",
            (uuid, verifiedAt, providers, token) =>
            {
                secondSweep.Add(uuid);
                return ReleaseAsync(uuid, token);
            },
            CancellationToken.None));
        Assert.Empty(secondSweep);
    }

    [Fact]
    public async Task OnSessionVerifiedAsync_IgnoresNonPublicSlugs()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "slug"));
        var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var settings = settingsService.LoadSettings();
        settings.Service = "qobuz";
        settingsService.SaveSettings(settings);

        var store = new PublicApiSessionVerificationStore(settingsService);
        var service = new VerificationRetryService(
            CreateRepository(),
            store,
            settingsService,
            new NullActivityLogWriter(),
            NullLogger<VerificationRetryService>.Instance);

        var released = await service.OnSessionVerifiedAsync(
            "apple",
            (_, _, _, _) => Task.FromResult(true),
            CancellationToken.None);

        Assert.Equal(0, released);
        Assert.Null(store.GetLastVerifiedAtUtc("apple"));
    }

    [Fact]
    public async Task RecoveryCatchesLateFailureWithoutLoopingAndRetriesAfterNewVerification()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "late"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("late") with { Status = "running" }, CancellationToken.None);
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        async Task<bool> Release(string uuid, DateTimeOffset verifiedAt, IReadOnlyCollection<string> providers, CancellationToken token)
        {
            var observed = await repository.GetByUuidAsync(uuid, token);
            return observed is not null
                && await repository.TryRequeueVerifiedRetryAsync(observed, null, null, 3, verifiedAt, token);
        }
        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", Release));
        await repository.UpdateStatusAsync("late", "failed");
        Assert.Equal(1, await service.RecoverPendingAsync(Release));
        Assert.True((await ReadStampAsync(repository, "late")).Flag);
        await repository.UpdateStatusAsync("late", "failed");
        Assert.Equal(0, await service.RecoverPendingAsync(Release));
        await Task.Delay(5);
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", Release));
        await repository.UpdateStatusAsync("late", "completed");
        Assert.False((await ReadStampAsync(repository, "late")).Flag);
    }

    [Fact]
    public async Task RecoveryOutcomeDistinguishesReleaseFailureFromCleanZeroRelease()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "outcome"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var store = new PublicApiSessionVerificationStore(settings);
        store.RecordVerified("qobuz", DateTimeOffset.UtcNow);
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("outcome-bad") with
        {
            Status = "running", PublicApiUnverifiedWhenQueued = true
        }, CancellationToken.None);
        await repository.EnqueueAsync(CreateItem("outcome-good") with
        {
            Status = "running", PublicApiUnverifiedWhenQueued = true
        }, CancellationToken.None);

        var service = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", (_, _, _, _) => Task.FromResult(false)));
        await repository.UpdateStatusAsync("outcome-bad", "failed");
        await repository.UpdateStatusAsync("outcome-good", "failed");
        var first = await service.RecoverPendingDetailedAsync((uuid, _, _, _) =>
            uuid == "outcome-bad"
                ? throw new InvalidOperationException("release stalled")
                : Task.FromResult(true));
        Assert.Equal(1, first.Released);
        Assert.True(first.Failed);
        Assert.Equal("failed", (await repository.GetByUuidAsync("outcome-bad"))!.Status);

        // The failed row and its persisted verification epoch remain available to a later sweep.
        var reopened = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        var alreadyReleased = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "outcome-good" };
        var second = await reopened.RecoverPendingDetailedAsync((uuid, _, _, _) =>
            Task.FromResult(!alreadyReleased.Contains(uuid)));
        Assert.Equal(1, second.Released);
        Assert.False(second.Failed);
    }

    [Fact]
    public async Task CancellationPropagatesDirectlyThroughCompatibilityWrappers()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "cancelled-wrappers"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var repository = CreateRepository();
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var recoverError = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.RecoverPendingAsync((_, _, _, _) => Task.FromResult(true), cts.Token));
        Assert.IsNotType<AggregateException>(recoverError);
        var verifyError = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.OnSessionsVerifiedAsync(["qobuz"], (_, _, _, _) => Task.FromResult(true), cts.Token));
        Assert.IsNotType<AggregateException>(verifyError);
    }

    [Fact]
    public async Task MissingReadinessInfrastructureReportsRecoveryFailureAndPreservesWork()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "missing-readiness"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var store = new PublicApiSessionVerificationStore(settings);
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("missing-readiness-row") with
        {
            Status = "running", PublicApiUnverifiedWhenQueued = true
        }, CancellationToken.None);
        var recorder = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await recorder.OnSessionVerifiedAsync("qobuz", (_, _, _, _) => Task.FromResult(false)));
        await repository.UpdateStatusAsync("missing-readiness-row", "failed");

        await using var services = new ServiceCollection()
            .AddSingleton(repository)
            .AddSingleton(settings)
            .AddSingleton<VerificationRetryService>(_ => new VerificationRetryService(
                repository, store, settings, new NullActivityLogWriter(),
                NullLogger<VerificationRetryService>.Instance))
            .BuildServiceProvider();

        var outcome = await DeezSpoTag.Web.Services.PublicApiVerificationRetry.RecoverPendingDetailedAsync(
            services, CancellationToken.None);
        Assert.Equal(0, outcome.Released);
        Assert.True(outcome.Failed);
        Assert.Equal("failed", (await repository.GetByUuidAsync("missing-readiness-row"))!.Status);
    }

    [Fact]
    public async Task RecoveryDoesNotUseAVerificationOlderThanTheQueuedFile()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "old"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var store = new PublicApiSessionVerificationStore(settings);
        store.RecordVerified("qobuz", DateTimeOffset.UtcNow.AddHours(-1));
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("new-failure") with { Status = "failed" }, CancellationToken.None);
        var service = new VerificationRetryService(repository, store, settings, new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await service.RecoverPendingAsync((_, _, _, _) => throw new Exception("Must not release against an old verification")));
    }

    [Fact]
    public async Task RecoveryDoesNotConsumeInitialSweepWhenReleaseIsUnavailable()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "unavailable"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var repository = CreateRepository();
        await repository.EnqueueAsync(CreateItem("unavailable") with { Status = "failed" }, CancellationToken.None);
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", (_, _, _, _) => Task.FromResult(false)));
        Assert.False(settings.LoadSettings().VerificationRetryInitialSweepCompleted);
        Assert.True((await ReadStampAsync(repository, "unavailable")).Flag);
    }

    [Fact]
    public async Task SchemaRecoveryBackfillsOldPublicFailuresAndKeepsTerminalRowsExcluded()
    {
        var repository = CreateRepository("legacy.db");
        await repository.EnqueueAsync(CreateItem("old-public") with { Status = "failed" });
        await repository.EnqueueAsync(CreateItem("old-plan") with { Engine = "deezer", Status = "failed",
            PayloadJson = "{\"FallbackPlan\":[{\"Engine\":\"tidal\"}]}" });
        await repository.EnqueueAsync(CreateItem("old-cancelled") with { Status = "cancelled" });
        await repository.EnqueueAsync(CreateItem("old-completed") with { Status = "completed" });
        await using (var connection = new SqliteConnection("Data Source=" + Path.Join(_tempRoot, "legacy.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE download_task SET public_api_unverified_when_queued=0; ALTER TABLE download_task DROP COLUMN last_public_api_retry_verification_at_utc;";
            await command.ExecuteNonQueryAsync();
        }
        var restarted = CreateRepository("legacy.db");
        var eligible = await restarted.GetFailedForVerificationRetryAsync(true);
        Assert.Contains("old-public", eligible);
        Assert.Contains("old-plan", eligible);
        Assert.Equal(2, eligible.Count);
        Assert.False((await ReadStampAsync(restarted, "old-cancelled")).Flag);
        Assert.False((await ReadStampAsync(restarted, "old-completed")).Flag);
    }

    private DownloadQueueRepository CreateRepository(string? databaseName = null)
    {
        var queueDbPath = Path.Join(_tempRoot, databaseName ?? Guid.NewGuid().ToString("N") + ".db");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={queueDbPath}",
                ["DataDirectory"] = _tempRoot
            })
            .Build();
        return new DownloadQueueRepository(config, NullLogger<DownloadQueueRepository>.Instance);
    }

    private static async Task<(bool Flag, DateTimeOffset? QueuedAt)> ReadStampAsync(
        DownloadQueueRepository repository,
        string queueUuid)
    {
        var stamp = await repository.GetPublicApiRetryStampAsync(queueUuid, CancellationToken.None);
        Assert.NotNull(stamp);
        return stamp!.Value;
    }

    // ---- Task 4: public recovery is per-provider, not "latest verification wins" ----

    private async Task SeedTidalOnlyFailureAsync(DownloadQueueRepository repository, string queueUuid)
    {
        await repository.EnqueueAsync(CreateItem(queueUuid) with
        {
            Engine = "tidal",
            Status = "failed",
            PayloadJson = "{\"FallbackPlan\":[{\"StepId\":\"step-0\",\"Engine\":\"tidal\",\"Quality\":\"LOSSLESS\",\"RequiredInputs\":[],\"ResolutionStrategy\":\"isrc\"}]}"
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RecoverPendingAsync_DoesNotReopenAnItemForAnUnrelatedProviderVerification()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "unrelated-route"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var store = new PublicApiSessionVerificationStore(settings);
        store.RecordVerified("amazon", DateTimeOffset.UtcNow.AddSeconds(2));
        var repository = CreateRepository();
        await SeedTidalOnlyFailureAsync(repository, "tidal-only");

        var service = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        var released = new List<string>();

        var count = await service.RecoverPendingAsync((uuid, verifiedAt, providers, _) =>
        {
            released.Add(uuid);
            return Task.FromResult(true);
        });

        Assert.Equal(0, count);
        Assert.Empty(released);
    }

    [Fact]
    public async Task RecoverPendingAsync_ReleasesAnItemForItsOwnVerifiedProvider()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "related-route"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var store = new PublicApiSessionVerificationStore(settings);
        store.RecordVerified("tidal", DateTimeOffset.UtcNow.AddSeconds(2));
        var repository = CreateRepository();
        await SeedTidalOnlyFailureAsync(repository, "tidal-related");

        var service = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        var released = new List<string>();

        var count = await service.RecoverPendingAsync((uuid, verifiedAt, providers, _) =>
        {
            released.Add(uuid);
            return Task.FromResult(true);
        });

        Assert.Equal(1, count);
        Assert.Equal(new[] { "tidal-related" }, released.ToArray());
    }

    // ---- Task 3: verification releases eligible waiting rows once per epoch ----

    private static string VerificationPayload(
        string engine,
        int historyGeneration,
        string errorClass = FallbackFailureClassifier.ProviderVerificationRequired,
        int currentGeneration = -1)
        => JsonSerializer.Serialize(new
        {
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = engine, Quality = "LOSSLESS", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" }
            },
            FallbackHistory = new[]
            {
                new { StepId = "step-0", Status = "failed", ErrorClass = errorClass, Detail = "verification required", Generation = historyGeneration }
            },
            RetryGeneration = currentGeneration < 0 ? historyGeneration : currentGeneration
        });

    private async Task<DownloadQueueItem> SeedVerificationRowAsync(
        DownloadQueueRepository repository,
        string uuid,
        string payload,
        string status = "retry_waiting",
        int count = 3,
        DateTimeOffset? due = null,
        string dbName = "verify.db")
    {
        await repository.EnqueueAsync(CreateItem(uuid) with { Status = status, PayloadJson = payload }, CancellationToken.None);
        Assert.NotNull(await repository.GetByUuidAsync(uuid, CancellationToken.None));
        await using var db = new SqliteConnection($"Data Source={Path.Join(_tempRoot, dbName)}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = @"UPDATE download_task SET retry_attempt_count = $count, retry_next_at = $due WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$due", (object?)due?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
        return (await repository.GetByUuidAsync(uuid, CancellationToken.None))!;
    }

    private static Func<string, DateTimeOffset, IReadOnlyCollection<string>, CancellationToken, Task<bool>> GuardedRelease(
        DownloadQueueRepository repository, int maxRetries)
        => async (uuid, epoch, providers, token) =>
        {
            var observed = await repository.GetByUuidAsync(uuid, token);
            return observed is not null
                && await repository.TryRequeueVerifiedRetryAsync(observed, null, null, maxRetries, epoch, token);
        };

    private async Task<(string Status, long Count, string? Epoch, string? Due)> ReadRetryStateAsync(string uuid, string dbName)
    {
        await using var db = new SqliteConnection($"Data Source={Path.Join(_tempRoot, dbName)}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = @"SELECT status, retry_attempt_count, last_public_api_retry_verification_at_utc, retry_next_at FROM download_task WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$uuid", uuid);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    private static string DatedVerificationPayload(string engine, DateTimeOffset blockedAt, int generation = 1)
        => JsonSerializer.Serialize(new
        {
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = engine, Quality = "LOSSLESS", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" }
            },
            FallbackHistory = new[]
            {
                new
                {
                    StepId = "step-0",
                    Status = "failed",
                    ErrorClass = FallbackFailureClassifier.ProviderVerificationRequired,
                    Detail = "verification required",
                    Generation = generation,
                    FailureStage = FallbackFailureClassifier.AcquisitionStage,
                    RecordedAtUtc = blockedAt.ToString("O")
                }
            },
            RetryGeneration = generation
        });

    private async Task SetRowTimesAsync(string uuid, DateTimeOffset createdAt, DateTimeOffset updatedAt, string dbName = "verify.db")
    {
        await using var db = new SqliteConnection($"Data Source={Path.Join(_tempRoot, dbName)}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE download_task SET created_at = $created, last_queued_at_utc = $created, updated_at = $updated WHERE queue_uuid = $uuid";
        command.Parameters.AddWithValue("$created", createdAt.ToString("O"));
        command.Parameters.AddWithValue("$updated", updatedAt.ToString("O"));
        command.Parameters.AddWithValue("$uuid", uuid);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task VerificationRelease_IgnoresDatedEvidenceAndConsumesEachEpochOnce()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "dated-block"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        var blockedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await SeedVerificationRowAsync(repository, "dated-block", DatedVerificationPayload("qobuz", blockedAt),
            status: "failed", count: 0);
        await SetRowTimesAsync("dated-block", blockedAt.AddHours(-1), blockedAt);
        var store = new PublicApiSessionVerificationStore(settings);
        var service = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        // The restored release path does not compare the attempt's dated evidence with the
        // verification epoch: a recorded epoch for the row's provider releases it once.
        store.RecordVerified("qobuz", blockedAt.AddMinutes(-1));
        Assert.Equal(1, await service.RecoverPendingAsync(GuardedRelease(repository, 3)));
        Assert.Equal("queued", (await repository.GetByUuidAsync("dated-block"))!.Status);
        Assert.Equal(0, await service.RecoverPendingAsync(GuardedRelease(repository, 3)));

        // A re-blocked row waits for a fresh verification epoch; reopening does not replay
        // the consumed epoch.
        var epoch = store.GetLastVerifiedAtUtc("qobuz")!.Value;
        var blockedAgainAt = epoch.AddSeconds(1);
        await repository.UpdatePayloadAsync("dated-block", DatedVerificationPayload("qobuz", blockedAgainAt));
        await repository.UpdateStatusAsync("dated-block", "failed", "blocked again", cancellationToken: CancellationToken.None);
        var reopenedRepository = CreateRepository("verify.db");
        var reopened = new VerificationRetryService(reopenedRepository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await reopened.RecoverPendingAsync(GuardedRelease(reopenedRepository, 3)));
        Assert.Equal("failed", (await reopenedRepository.GetByUuidAsync("dated-block"))!.Status);

        Assert.Equal(1, await reopened.OnSessionVerifiedAsync("qobuz", GuardedRelease(reopenedRepository, 3)));
        Assert.Equal("queued", (await reopenedRepository.GetByUuidAsync("dated-block"))!.Status);
    }

    [Fact]
    public async Task VerificationCompletedBeforeFailedRowWrite_StillReleasesOnceTheWriteLands()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "dated-race"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        var blockedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await SeedVerificationRowAsync(repository, "dated-race", DatedVerificationPayload("qobuz", blockedAt),
            status: "running", count: 0);
        await SetRowTimesAsync("dated-race", blockedAt.AddHours(-1), blockedAt);
        var store = new PublicApiSessionVerificationStore(settings);
        var service = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        // Verification completes after the rejection but before the failed-row write lands.
        store.RecordVerified("qobuz", blockedAt.AddMinutes(1));
        await repository.UpdateStatusAsync("dated-race", "failed", "verification required", cancellationToken: CancellationToken.None);

        Assert.Equal(1, await service.RecoverPendingAsync(GuardedRelease(repository, 3)));
        Assert.Equal("queued", (await repository.GetByUuidAsync("dated-race"))!.Status);
        Assert.Equal(0, await service.RecoverPendingAsync(GuardedRelease(repository, 3)));
    }

    [Fact]
    public async Task OnSessionVerified_ReleasesFailedRowOnceAndConsumesEpoch()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "failed-release"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        await SeedVerificationRowAsync(repository, "failed-release", VerificationPayload("qobuz", 1),
            status: "failed", due: DateTimeOffset.UtcNow.AddHours(1));
        var store = new PublicApiSessionVerificationStore(settings);
        var service = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        var released = await ReadRetryStateAsync("failed-release", "verify.db");
        Assert.Equal("queued", released.Status);
        // A verified release is a fresh first-time entry: the pass budget restarts and the
        // eligibility gate is cleared.
        Assert.Equal(0L, released.Count);
        Assert.False(string.IsNullOrWhiteSpace(released.Epoch));
        Assert.Null(released.Due);

        await Task.Delay(5);
        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        Assert.Equal(0, await service.RecoverPendingAsync(GuardedRelease(repository, 3)));
        var restarted = new VerificationRetryService(repository, store, settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await restarted.RecoverPendingAsync(GuardedRelease(repository, 3)));
        Assert.Equal("queued", (await ReadRetryStateAsync("failed-release", "verify.db")).Status);
    }

    [Fact]
    public async Task UnrelatedVerificationAndOldGenerationEvidence_DoNotReleaseWaitingRows()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "waiting-unrelated"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        await SeedVerificationRowAsync(repository, "other-provider", VerificationPayload("tidal", 1));
        await SeedVerificationRowAsync(repository, "old-generation", VerificationPayload("qobuz", 0, currentGeneration: 1));
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        Assert.Equal("retry_waiting", (await repository.GetByUuidAsync("other-provider"))!.Status);
        Assert.Equal("retry_waiting", (await repository.GetByUuidAsync("old-generation"))!.Status);
        Assert.Null((await ReadRetryStateAsync("old-generation", "verify.db")).Epoch);
    }

    [Fact]
    public async Task FutureDueQueuedRow_IsAdvancedByTheWorkerNotTheSweep()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "queued-future"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        current.MaxRetries = 3;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        await SeedVerificationRowAsync(repository, "future-wait", VerificationPayload("qobuz", 1),
            status: "queued", due: DateTimeOffset.UtcNow.AddHours(1));
        var retry = new DownloadRetryScheduler(repository, settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());

        // A cooldown-gated row stays queued with its due time; neither the compatibility
        // sweep nor a verification releases it — only the worker's due wake does.
        Assert.False(await retry.RunRetrySweepAsync());
        var row = (await repository.GetByUuidAsync("future-wait"))!;
        Assert.Equal("queued", row.Status);
        Assert.NotNull(row.RetryNextAtUtc);

        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        Assert.Equal("queued", (await repository.GetByUuidAsync("future-wait"))!.Status);
    }

    [Fact]
    public async Task ExhaustedFailedRow_VerificationGrantsAFreshFirstTimeEntry()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "exhausted-verification"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        current.MaxRetries = 3;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        await SeedVerificationRowAsync(repository, "exhausted", VerificationPayload("qobuz", 1),
            status: "failed", count: 1768);
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        var released = await ReadRetryStateAsync("exhausted", "verify.db");
        Assert.Equal("queued", released.Status);
        // The verified release is a fresh first-time entry: the historical counter is not
        // carried, and the fresh budget is a real budget — a later real failure requeues once more.
        Assert.Equal(0L, released.Count);
        Assert.True(await repository.UpdateStatusAsync(
            "exhausted", "failed", "failed again", cancellationToken: CancellationToken.None));
        Assert.True(await repository.ScheduleRetryAsync("exhausted", "qobuz", "failed again", 3));
        Assert.Equal(1L, (await ReadRetryStateAsync("exhausted", "verify.db")).Count);

        await repository.UpdateStatusAsync("exhausted", "completed", cancellationToken: CancellationToken.None);

        await SeedVerificationRowAsync(repository, "zero-cap", VerificationPayload("qobuz", 1),
            status: "failed", count: 0);
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 0)));
        Assert.Equal(0L, (await ReadRetryStateAsync("zero-cap", "verify.db")).Count);
        Assert.False(await repository.ScheduleRetryAsync("zero-cap", "qobuz", "failed again", 0));
    }

    [Fact]
    public async Task WaitingRowWithoutTypedVerificationEvidence_StaysOnOrdinaryRetry()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "legacy-waiting"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        current.MaxRetries = 3;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify.db");
        await SeedVerificationRowAsync(repository, "legacy-wait", "{}",
            due: DateTimeOffset.UtcNow.AddMinutes(-1));
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        Assert.Equal(0, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        Assert.Equal("retry_waiting", (await repository.GetByUuidAsync("legacy-wait"))!.Status);
        var retry = new DownloadRetryScheduler(repository, settings, new NullActivityLogWriter(),
            new DeezSpoTagListener(), NullLogger<DownloadRetryScheduler>.Instance, new DownloadCancellationRegistry());
        Assert.True(await retry.RunRetrySweepAsync());
        Assert.Equal("queued", (await repository.GetByUuidAsync("legacy-wait"))!.Status);
    }

    [Fact]
    public async Task InitialSweep_PreservesFailedCompatibilityButRequiresWaitingEvidence()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "initial-sweep-evidence"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        // The first sweep is the unfiltered legacy failed-row recovery path.
        var repository = CreateRepository("verify.db");
        await SeedVerificationRowAsync(repository, "legacy-failed", "{}", status: "failed");
        await SeedVerificationRowAsync(repository, "unproven-waiting", "{}",
            due: DateTimeOffset.UtcNow.AddMinutes(-1));
        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        // One legacy failed row is released; the waiting row has no typed evidence and is not.
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        Assert.Equal("queued", (await repository.GetByUuidAsync("legacy-failed"))!.Status);
        Assert.Equal("retry_waiting", (await repository.GetByUuidAsync("unproven-waiting"))!.Status);
        Assert.Null((await ReadRetryStateAsync("unproven-waiting", "verify.db")).Epoch);
    }

    [Fact]
    public async Task FailedRowRelease_RequiresVerifiedProviderRelevantToTheSavedRoute()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "failed-route-relevance"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        settings.SaveSettings(current);

        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("failed-route") with
            {
                Status = "failed",
                PublicApiUnverifiedWhenQueued = true,
                PayloadJson = VerificationPayload("qobuz", 1)
            },
            CancellationToken.None);

        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);
        var released = new List<string>();

        // A provider that the saved route never mentions must not release the row.
        Assert.Equal(0, await service.OnSessionVerifiedAsync("amazon", (uuid, verifiedAt, providers, token) =>
        {
            released.Add(uuid);
            return Task.FromResult(true);
        }));
        Assert.Empty(released);
        Assert.Equal("failed", (await repository.GetByUuidAsync("failed-route"))!.Status);

        // The verified provider named in the saved route releases it as a fresh first-time
        // queue entry: queued with a restarted pass budget.
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", async (uuid, verifiedAt, providers, token) =>
        {
            released.Add(uuid);
            return await GuardedRelease(repository, 3)(uuid, verifiedAt, providers, token);
        }));
        Assert.Equal(new[] { "failed-route" }, released.ToArray());
        var requeued = (await repository.GetByUuidAsync("failed-route"))!;
        Assert.Equal("queued", requeued.Status);
        Assert.Equal(0, requeued.RetryAttemptCount);
    }

    [Fact]
    public async Task VerificationRelease_ReentersFreshWhileKeepingItsQueuedPosition()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "verification-fresh-entry"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var current = settings.LoadSettings();
        current.VerificationRetryInitialSweepCompleted = true;
        current.MaxRetries = 3;
        settings.SaveSettings(current);
        var repository = CreateRepository("verify-fresh-entry.db");
        await SeedVerificationRowAsync(repository, "verified-failed", VerificationPayload("qobuz", 1),
            status: "failed", due: DateTimeOffset.UtcNow.AddHours(1), dbName: "verify-fresh-entry.db");
        await repository.EnqueueAsync(
            CreateItem("untried-queued") with { Engine = "deezer", Status = "queued" },
            CancellationToken.None);

        var service = new VerificationRetryService(repository, new PublicApiSessionVerificationStore(settings), settings,
            new NullActivityLogWriter(), NullLogger<VerificationRetryService>.Instance);

        // No drain gate: the release happens immediately. The row re-enters with a fresh
        // pass budget and KEEPS its queued position — a release never moves a file.
        Assert.Equal(1, await service.OnSessionVerifiedAsync("qobuz", GuardedRelease(repository, 3)));
        var released = (await repository.GetByUuidAsync("verified-failed"))!;
        Assert.Equal("queued", released.Status);
        Assert.Equal(0, released.RetryAttemptCount);
        var untried = (await repository.GetByUuidAsync("untried-queued"))!;
        Assert.Equal("queued", untried.Status);
        Assert.True(released.QueueOrder < untried.QueueOrder);
        var next = (await repository.DequeueNextAnyAsync(newestFirst: false))!;
        Assert.Equal("verified-failed", next.QueueUuid);
    }

    [Fact]
    public async Task AppRelease_RequeuesFailedRowAsFreshFirstTimeEntry()
    {
        using var scope = new TestConfigRootScope(Path.Join(_tempRoot, "app-route-relevance"));
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var repository = CreateRepository();
        await repository.EnqueueAsync(
            CreateItem("app-release") with
            {
                Status = "failed",
                PublicApiUnverifiedWhenQueued = true,
                PayloadJson = VerificationPayload("qobuz", 1)
            },
            CancellationToken.None);

        var listener = new DeezSpoTagListener();
        var registry = new DownloadCancellationRegistry();
        var retryScheduler = new DownloadRetryScheduler(repository, settings, new NullActivityLogWriter(), listener,
            NullLogger<DownloadRetryScheduler>.Instance, registry);
        using var services = new ServiceCollection().BuildServiceProvider();
        var app = new DeezSpoTagApp(
            NullLogger<DeezSpoTagApp>.Instance,
            new DeezSpoTagApp.Dependencies(settings, listener, retryScheduler, repository, registry, new ClosedExecutionGate()),
            services);

        // The app-side acceptance requeues the failed row as a fresh first-time entry; the
        // provider-relevance decision is owned by VerificationRetryService (see
        // FailedRowRelease_RequiresVerifiedProviderRelevantToTheSavedRoute).
        Assert.True(await app.RetryDownloadAsync(
            "app-release", DateTimeOffset.UtcNow, new[] { "qobuz" }, verificationRecovery: true));
        var released = (await repository.GetByUuidAsync("app-release"))!;
        Assert.Equal("queued", released.Status);
        Assert.Equal(0, released.RetryAttemptCount);
        Assert.Equal(0, released.MatrixLookupFailureCount);
    }

    private sealed class ClosedExecutionGate : IDownloadQueueExecutionGate
    {
        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(false, "closed", "test harness"));
    }

    private static DownloadQueueItem CreateItem(string queueUuid)
        => new(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: "qobuz",
            // Distinct per uuid: the repository treats identical artist/title/duration as a
            // duplicate and silently drops the second insert, which would hide these rows.
            ArtistName: "Artist-" + queueUuid,
            TrackTitle: "Track-" + queueUuid,
            Isrc: "ISRC" + queueUuid.ToUpperInvariant(),
            DeezerTrackId: null,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: null,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: null,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: null,
            DestinationFolderId: null,
            QualityRank: null,
            QueueOrder: null,
            ContentType: null,
            Status: "queued",
            PayloadJson: "{}",
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private sealed class NullActivityLogWriter : IActivityLogWriter
    {
        public void Info(string message)
        {
        }

        public void Warn(string message)
        {
        }

        public void Error(string message)
        {
        }
    }
}
