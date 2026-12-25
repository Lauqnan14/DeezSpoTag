using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Reflection;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Web.Controllers;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class ActivitiesControllerContractTest
{
    [Theory]
    [InlineData("provider_rate_limited", "failed", true)]
    [InlineData("provider_transient", "failed", true)]
    [InlineData("unavailable", "unavailable", true)]
    [InlineData("provider_rate_limited", "unavailable", false)]
    public void SecondaryAtmosOutcome_UsesMultiQualitySelection(string errorClass, string expected, bool secondary)
    {
        var settings = new DeezSpoTagSettings();
        settings.MultiQuality = new MultiQualityDownloadSettings
        {
            Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal", AtmosFallbackEnabled = false
        };
        settings.DownloadEngineOrder.Enabled = true;
        foreach (var engine in settings.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engine.Engine == "tidal";
            foreach (var quality in engine.Qualities)
                quality.Enabled = quality.Quality == "LOSSLESS";
        }
        var payload = new DeezSpoTag.Services.Download.Tidal.TidalQueueItem
        {
            Engine = "tidal", ContentType = "atmos", QualityBucket = "atmos", Quality = "DOLBY_ATMOS",
            MultiQualityAtmosSecondary = secondary,
            SourceSettingsSnapshot = DeezSpoTag.Services.Download.Shared.QueueSourceSettingsSnapshot.Capture(settings),
            FallbackPlan = [new("step-0", "tidal", "DOLBY_ATMOS", [], "mapped_url")],
            FallbackHistory = [new("step-0", "failed", errorClass, "synthetic provider answer", Generation: 0)]
        };
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (Dictionary<string, object>)method.Invoke(null,
            [FailureItem("unavailable", "synthetic provider answer", System.Text.Json.JsonSerializer.Serialize(payload)),
                settings, null, null, null])!;
        Assert.Equal(expected, result["displayOutcome"]);
    }

    [Fact]
    public async System.Threading.Tasks.Task LyricsLookupMessage_UsesActiveGoalInsteadOfAllRemainingOutputs()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        var start = source.IndexOf("function getLyricsArtifactActivity(", StringComparison.Ordinal);
        var end = source.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        var script = source[start..end] + "\n" + """
            const assert = require('node:assert/strict');
            const artifacts = {status:'fetching', currentProvider:'lrclib', lookupGoal:'line-synced LRC',
                remainingOutputs:['word-ttml','enhanced-lrc','plain-text']};
            assert.equal(getLyricsArtifactActivity(artifacts), 'Fetching line-synced LRC from lrclib');
            assert.equal(getLyricsArtifactActivity({...artifacts, lookupGoal:null}), 'Fetching lyrics from lrclib');
            assert.equal(getLyricsArtifactActivity({...artifacts, currentProvider:null, lookupGoal:null}), 'Fetching lyrics');
            assert.equal(getLyricsArtifactActivity({...artifacts, status:'completed'}), '');
            assert.equal(getLyricsArtifactActivity({Status:'fetching', CurrentProvider:'apple', LookupGoal:'word-synced TTML'}),
                'Fetching word-synced TTML from apple');
            """;
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async System.Threading.Tasks.Task QueueRenderer_KeepsDetailedProviderFailureMessage()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        static string Extract(string source, string marker)
        {
            var start = source.IndexOf("function " + marker + "(", StringComparison.Ordinal);
            Assert.True(start >= 0, marker);
            var end = source.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
            return source[start..end];
        }

        var script = """
            const assert = require('node:assert/strict');
            const vm = require('node:vm');
            const html = %VIEW%;
            const stubs = `
              function resolveQueueDisplayEngine(item){ return item.engine || 'qobuz'; }
              function resolveQueueItemTitle(item){ return item.title || ''; }
              function resolveQueueItemArtist(item){ return item.artist || ''; }
              function normalizeEngine(e){ return e || 'qobuz'; }
              function readQueueItemText(item, keys){ for (const k of keys) if (item[k]) return item[k]; return ''; }
              function resolveQueueRawQuality(item){ return '27'; }
              function mapBitrate(q,e){ return q; }
              function updateTaskPrefetchStatus(task,item){ return task; }
              function mapStatus(s){ return s || 'failed'; }
              function resolveLyricsBadgesForQueueItem(item){ return []; }
              function getLyricsArtifactActivity(){ return ''; }
              function getLyricsArtifactRevision(){ return 0; }
              function resolveArtworkBadgesForQueueItem(){ return []; }
              function resolveVideoBadges(){ return []; }
              function getCoverFromPayload(){ return null; }
              function normalizeQueueProgressPercent(v){ return v || 0; }
              function parseQueueProgressGeneration(v){ if (v === undefined || v === null) return null; const n = Number(v); return Number.isFinite(n) ? Math.floor(n) : null; }
              function normalizeQueueCounter(v){ return v || 0; }
              function getQueueBoolFlag(){ return false; }
              function isQueueResetStatus(){ return false; }
              function resolveQueueTaskText(a,b){ return b || a; }
              function resolveMergedQueueProgress(a,b){ return b || 0; }
              function resolveMergedQueueStatus(a,b,p){ return b || a; }
            `;
            const mapFn = %MAP%;
            const mergeFn = %MERGE%;
            const context = vm.createContext({});
            vm.runInContext(stubs + '\n' + mapFn + '\n' + mergeFn, context);
            const detailed = 'qobuz: provider_rate_limited HTTP 429 throttled (official-isrc)';
            const details = [{stepId:'step-0', engine:'qobuz', quality:'7', routeKey:'qobuz:official-isrc',
              failureClass:'provider_rate_limited', httpStatusCode:429, detail:'throttled'}];
            const item = JSON.stringify({uuid:'u1', title:'T', artist:'A', status:'failed',
              engine:'qobuz', failureMessage:detailed, retryAttemptCount:3, retryNextAtUtc:'2026-11-23T10:00:00Z',
              retryExhausted:true, failureDetails:details, displayOutcome:'failed'});
            const mapped = vm.runInContext('mapQueueItem(' + item + ')', context);
            assert.equal(mapped.failureMessage, detailed);
            assert.equal(mapped.retryAttemptCount, 3);
            assert.equal(mapped.retryNextAtUtc, '2026-11-23T10:00:00Z');
            assert.equal(mapped.retryExhausted, true);
            assert.equal(mapped.failureDetails.length, 1);
            assert.equal(mapped.failureDetails[0].routeKey, 'qobuz:official-isrc');
            assert.equal(mapped.displayOutcome, 'failed');
            const existing = JSON.stringify({taskId:'u1', status:'failed', failureMessage:detailed, progress:0,
              retryAttemptCount:3, retryExhausted:true, failureDetails:details});
            const incoming = JSON.stringify({taskId:'u1', status:'failed', progress:0});
            const merged = vm.runInContext('mergeQueueTask(' + existing + ', ' + incoming + ')', context);
            assert.equal(merged.failureMessage, detailed);
            assert.equal(merged.retryAttemptCount, 3);
            assert.equal(merged.retryExhausted, true);
            assert.equal(merged.failureDetails.length, 1);

            // The real load sequence normalizes the incoming API item first. A partial
            // response must not erase retry details already held on the visible task.
            const partial = vm.runInContext('mapQueueItem(' + JSON.stringify({
              uuid:'u1', title:'T', artist:'A', status:'failed', engine:'qobuz', failureMessage:detailed
            }) + ')', context);
            const afterPartial = vm.runInContext('mergeQueueTask(' + existing + ', ' + JSON.stringify(partial) + ')', context);
            assert.equal(afterPartial.retryAttemptCount, 3);
            assert.equal(afterPartial.retryExhausted, true);
            assert.equal(afterPartial.failureDetails.length, 1);

            // An explicit null due date means the schedule was cleared; it must clear the
            // previously known date rather than being treated as an absent field.
            const cleared = vm.runInContext('mapQueueItem(' + JSON.stringify({
              uuid:'u1', title:'T', artist:'A', status:'failed', engine:'qobuz', failureMessage:detailed,
              retryAttemptCount:0, retryNextAtUtc:null, retryExhausted:false, failureDetails:[]
            }) + ')', context);
            const afterClear = vm.runInContext('mergeQueueTask(' + existing + ', ' + JSON.stringify(cleared) + ')', context);
            assert.equal(afterClear.retryNextAtUtc, null);
            assert.equal(afterClear.retryAttemptCount, 0);
            assert.equal(afterClear.retryExhausted, false);
            assert.equal(afterClear.failureDetails.length, 0);
            """.Replace("%VIEW%", System.Text.Json.JsonSerializer.Serialize(html))
                 .Replace("%MAP%", Extract(html, "mapQueueItem"))
                 .Replace("%MERGE%", Extract(html, "mergeQueueTask"));

        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async System.Threading.Tasks.Task RealtimeUpdate_CarriesAndClearsRetryEvidence()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        var script = """
            const vm=require('vm'),assert=require('node:assert/strict');
            const source=%VIEW%;
            const extract=(name)=>{const i=source.indexOf('function '+name+'(');assert(i>=0,name);return source.slice(i,source.indexOf('\n}',i)+2);};
            const context={console,setTimeout:()=>0,clearTimeout:()=>{}};vm.createContext(context);
            const task={taskId:'u1',status:'failed',progress:0,downloaded:0,failed:0,error:null,failureMessage:null,
              retryAttemptCount:0,retryNextAtUtc:null,retryExhausted:false,failureDetails:[],displayOutcome:'failed'};
            const tasks=[task];const noop=()=>{};const falseFn=()=>false;const zeroFn=()=>0;
            Object.assign(context,{
              tasks,normalizeQueueEventUuid:(p)=>p&&(p.uuid||p.id||''),
              updateTaskPrefetchStatus:falseFn,scheduleRenderTasks:noop,mapStatus:(s)=>s||'',
              scheduleQueueHydrationRefresh:()=>{context.hydrationCalls=(context.hydrationCalls||0)+1;},parseQueueRealtimeProgressValue:(v)=>Number.isFinite(Number(v))?Number(v):null,
              parseQueueProgressGeneration:(v)=>v===undefined||v===null?null:(Number.isFinite(Number(v))?Math.floor(Number(v)):null),
              resolveMergedQueueStatus:(s,t)=>t||s,resetQueueProgressCache:noop,clearTaskPrefetchStatus:noop,
              normalizeQueueProgressPercent:(v)=>v,resolveQueueItemTitle:()=>'',resolveQueueItemArtist:()=>'',
              resolveQueueDisplayEngine:()=>'',normalizeEngine:(v)=>v,readQueueItemText:()=>'',
              resolveQueueRawQuality:()=>'',mapBitrate:()=>'',resolveVideoBadges:()=>[],
              areSameBadgeSet:()=>false,normalizeQueueCounter:(v)=>v||0,getLyricsArtifactRevision:zeroFn,
              getLyricsBadgesFromRealtimeUpdate:()=>null,resolveArtworkBadgesForQueueItem:()=>[],
              setTaskActivity:noop,hasActivePrefetchStatus:falseFn,clearTaskActivity:noop,
              taskNeedsMetadataHydration:falseFn,refreshQueueViewState:noop,
              getCoverFromPayload:()=>null,resolveVideoBadgesForUpdate:()=>[],
              parseLyricsArtifacts:()=>null,getLyricsArtifactActivity:()=>'',
              resolveQueueBadges:()=>[],applyPrefetchArtworkStatus:noop
            });
            vm.runInContext(extract('isQueueDisplayOutcome'),context);
            vm.runInContext(extract('syncQueueTaskActionFlags'),context);
            vm.runInContext(extract('applyQueueRealtimeUpdate'),context);

            context.applyQueueRealtimeUpdate({uuid:'u1',status:'failed',retryAttemptCount:3,
              retryNextAtUtc:'2026-11-23T10:00:00Z',retryExhausted:true,
              failureDetails:[{routeKey:'qobuz:official-isrc',failureClass:'provider_rate_limited'}],
              displayOutcome:'failed'});
            assert.equal(task.retryAttemptCount,3);
            assert.equal(task.retryNextAtUtc,'2026-11-23T10:00:00Z');
            assert.equal(task.retryExhausted,true);
            assert.equal(task.failureDetails.length,1);
            assert.equal(task.displayOutcome,'failed');

            context.applyQueueRealtimeUpdate({uuid:'u1',status:'failed',retryNextAtUtc:null});
            assert.equal(task.retryNextAtUtc,null,'explicit null clears a stale due date');
            assert.equal(tasks.length,1);

            // A bad server value or an unknown status string must not become an outcome.
            context.applyQueueRealtimeUpdate({uuid:'u1',status:'failed',displayOutcome:'lookup failed'});
            assert.equal(task.displayOutcome,'failed','invalid values are ignored');
            const hydrationBefore = context.hydrationCalls || 0;
            context.applyQueueRealtimeUpdate({uuid:'u1',status:'failed'});
            assert.equal(task.displayOutcome,'failed');
            assert.equal(context.hydrationCalls||0, hydrationBefore,
                'an already known outcome does not need rehydration');

            // Requeue clears the obsolete outcome immediately; a later failure without a
            // projected outcome asks for authoritative hydration instead of guessing.
            context.applyQueueRealtimeUpdate({uuid:'u1',status:'queued'});
            assert.equal(task.displayOutcome,null,'requeue clears the outcome badge');
            const beforeMissing = context.hydrationCalls || 0;
            context.applyQueueRealtimeUpdate({uuid:'u1',status:'failed'});
            assert.equal(task.displayOutcome,null,'no outcome is invented from status alone');
            assert.equal(context.hydrationCalls||0, beforeMissing+1,
                'outcome state without a projection triggers queue hydration');

            // A stale event must not overwrite the current retry count first and then compare
            // against that overwritten value: count 3 / Unresolved must survive count 1 /
            // Unavailable, and authoritative state must be re-fetched.
            task.retryAttemptCount = 3;
            task.displayOutcome = 'failed';
            task.failureDetails = [{routeKey:'current:route'}];
            const beforeStale = context.hydrationCalls || 0;
            context.applyQueueRealtimeUpdate({uuid:'u1',status:'failed',retryAttemptCount:1,
              displayOutcome:'unavailable',failureDetails:[{routeKey:'old:route'}]});
            assert.equal(task.retryAttemptCount,3,'stale event cannot lower the retry count');
            assert.equal(task.displayOutcome,'failed','stale event cannot replace the outcome');
            assert.equal(task.failureDetails[0].routeKey,'current:route','stale event cannot replace current evidence');
            assert.equal(context.hydrationCalls||0, beforeStale+1,
                'stale event triggers authoritative hydration');
            """.Replace("%VIEW%", System.Text.Json.JsonSerializer.Serialize(html));
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    /// <summary>
    /// Attempt-scoped progress: a retry boundary (newer progressGeneration) resets the bar even
    /// when events arrive out of order, late events from the finished attempt are rejected,
    /// unversioned progress cannot override a versioned task, hydration cannot resurrect a
    /// stale snapshot, manual retry adopts the server generation, sub-1% values stay
    /// percentages, a requeued failure shows the queued lifecycle, and >=95% shows Finalizing.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task QueueProgress_IsAttemptScopedAcrossRetries()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        var script = """
            const assert = require('node:assert/strict');
            const vm = require('node:vm');
            (async () => {
            const src = %VIEW%;
            function extract(name) {
              const needle = 'function ' + name + '(';
              let i = src.indexOf(needle);
              assert(i >= 0, 'missing function ' + name);
              if (i >= 6 && src.slice(i - 6, i) === 'async ') i -= 6;
              let depth = 0, started = false, state = 'code', quote = '';
              for (let p = i; p < src.length; p++) {
                const c = src[p], n = src[p + 1];
                if (state === 'code') {
                  if (c === '/' && n === '/') { state = 'line'; p++; continue; }
                  if (c === '/' && n === '*') { state = 'block'; p++; continue; }
                  if (c === "'" || c === '"' || c === '`') { state = 'str'; quote = c; continue; }
                  if (c === '{') { depth++; started = true; }
                  else if (c === '}') { depth--; if (started && depth === 0) return src.slice(i, p + 1); }
                } else if (state === 'line') {
                  if (c === '\n') state = 'code';
                } else if (state === 'block') {
                  if (c === '*' && n === '/') { state = 'code'; p++; }
                } else if (state === 'str') {
                  if (c === '\\') { p++; continue; }
                  if (c === quote) state = 'code';
                }
              }
              throw new Error('unbalanced function ' + name);
            }
            const names = ['mapStatus', 'parseQueueProgressGeneration', 'clampQueueProgressPercent',
              'normalizeQueueProgressPercent', 'formatQueueProgressPercent', 'resetQueueProgressCache',
              'isQueueResetStatus', 'resolveQueueTaskText', 'resolveMergedQueueProgress',
              'resolveMergedQueueStatus', 'syncQueueTaskActionFlags', 'isQueueDisplayOutcome',
              'getQueueBoolFlag', 'normalizeQueueCounter', 'mapQueueItem', 'mergeQueueTask',
              'applyQueueRealtimeUpdate', 'getTaskById', 'beginTaskAction', 'endTaskAction', 'retryTask',
              'animateQueueProgress', 'smoothQueueProgressBars', 'renderTasks'];
            const code = names.map(extract).join('\n');
            const cardList = { innerHTML: '', querySelector: () => null };
            const noop = () => {};
            const falseFn = () => false;
            const context = {
              console, setTimeout: () => 0, clearTimeout: noop,
              requestAnimationFrame: () => 0, cancelAnimationFrame: noop,
              document: {
                getElementById: (id) => id === 'tasksList' ? cardList : null,
                querySelectorAll: () => []
              },
              tasks: [], queueProgressCache: {}, queueProgressTextAnimationByTask: {},
              lastAutoScrollTaskId: null, queueState: 'idle',
              isQueueTailVisible: () => true,
              resolveAutoScrollTask: () => null,
              scrollQueueCardIntoViewAtTop: noop,
              escapeJsString: (s) => String(s || '').replace(/'/g, "\\'"),
              escapeHtml: (s) => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;')
                .replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;'),
              escapeCssUrl: (s) => String(s || ''), escapeCssSelectorValue: (s) => String(s || ''),
              getTaskActivityText: () => '', getLyricsArtifactActivity: () => '', resolveQueueBadgeOutcome: () => null,
              getStatusIcon: () => '', getStatusBadgeClass: () => 'badge-status',
              renderQualityBadge: () => '', normalizeTaskQualityLabel: () => 'initial',
              activityActionIconSvg: () => '<i></i>',
              scheduleRenderTasks: noop,
              normalizeQueueEventUuid: (p) => p && (p.uuid || p.id || ''),
              updateTaskPrefetchStatus: falseFn, clearTaskPrefetchStatus: noop,
              scheduleQueueHydrationRefresh: () => { context.hydrationCalls = (context.hydrationCalls || 0) + 1; },
              parseQueueRealtimeProgressValue: (v) => Number.isFinite(Number(v)) ? Number(v) : null,
              resolveQueueItemTitle: (i) => i && i.title, resolveQueueItemArtist: (i) => i && i.artist,
              resolveQueueDisplayEngine: (i) => i && i.engine, normalizeEngine: (v) => v || 'qobuz',
              readQueueItemText: (i, keys) => { for (const k of keys) if (i && i[k]) return i[k]; return ''; },
              resolveQueueRawQuality: (i) => (i && (i.rawQuality || i.quality)) || '',
              mapBitrate: (q) => q, resolveVideoBadges: () => [], areSameBadgeSet: () => false,
              getLyricsArtifactRevision: () => 0, getLyricsBadgesFromRealtimeUpdate: () => null,
              resolveLyricsBadgesForQueueItem: () => [], resolveArtworkBadgesForQueueItem: () => [],
              setTaskActivity: noop, hasActivePrefetchStatus: falseFn, clearTaskActivity: noop,
              taskNeedsMetadataHydration: falseFn, refreshQueueViewState: noop,
              getCoverFromPayload: () => null,
              showDownloadActionError: noop,
              ensureJsonActionSuccess: async () => ({ newUuid: 'u1', engine: 'qobuz', progressGeneration: 4 }),
              loadQueueFromServer: async () => true,
              window: { DeezSpoTag: { showNotification: noop } }
            };
            vm.createContext(context);
            vm.runInContext(code, context);
            const rt = (code) => vm.runInContext(code, context);
            const render = () => { rt('renderTasks()'); return cardList.innerHTML; };

            // Percentages are never fractions.
            assert.equal(rt('clampQueueProgressPercent(0.5)'), 0.5, '0.5 means 0.5 percent');
            assert.equal(rt('clampQueueProgressPercent(50)'), 50);
            assert.equal(rt('clampQueueProgressPercent(150)'), 100);

            // Hydrate attempt 1 at 80%.
            const mapped1 = rt('mapQueueItem(' + JSON.stringify({
              uuid: 'u1', title: 'T', artist: 'A', status: 'running', engine: 'qobuz',
              progress: 80, progressGeneration: 1 }) + ')');
            assert.equal(mapped1.progressGeneration, 1);
            context.tasks = [mapped1];
            let out = render();
            assert(out.includes('Downloading...') && out.includes('80%'), 'attempt 1 renders at 80%');

            // The retry boundary arrives: the failed file returns to the queued state,
            // generation 2, zeroed progress — there is no separate retry mode.
            rt('applyQueueRealtimeUpdate({uuid:"u1",status:"queued",progress:0,progressGeneration:2,downloaded:0,failed:0})');
            assert.equal(context.tasks[0].progressGeneration, 2);
            assert.equal(context.tasks[0].progress, 0, 'new attempt starts at zero');
            assert.equal(context.tasks[0].status, 'queued');
            out = render();
            assert(!out.includes('80%'), 'previous attempt percentage is gone');
            assert(out.includes('badge-status'), 'queued lifecycle badge retained');

            // A late event from attempt 1 cannot resurrect its progress or lifecycle.
            const hydrationBefore = context.hydrationCalls || 0;
            rt('applyQueueRealtimeUpdate({uuid:"u1",status:"running",progress:95,progressGeneration:1})');
            assert.equal(context.tasks[0].progress, 0, 'stale generation progress is rejected');
            assert.equal(context.tasks[0].status, 'queued', 'stale generation lifecycle is rejected');
            assert.equal(context.hydrationCalls, hydrationBefore + 1, 'stale event re-hydrates');

            // An unversioned partial event cannot override the versioned attempt.
            rt('applyQueueRealtimeUpdate({uuid:"u1",progress:70})');
            assert.equal(context.tasks[0].progress, 0, 'unversioned progress is ignored for versioned tasks');

            // The new attempt runs: same-generation progress merges monotonically.
            rt('applyQueueRealtimeUpdate({uuid:"u1",status:"running",progress:10,progressGeneration:2})');
            assert.equal(context.tasks[0].progress, 10);
            rt('applyQueueRealtimeUpdate({uuid:"u1",progress:5,progressGeneration:2})');
            assert.equal(context.tasks[0].progress, 10, 'same-attempt progress never goes backwards');

            // Granular tracker progress is unversioned, but while the row is running it
            // belongs to the current attempt — on a retry exactly as on a first attempt.
            rt('applyQueueRealtimeUpdate({uuid:"u1",progress:40})');
            assert.equal(context.tasks[0].progress, 40, 'unversioned granular progress applies while running');

            // At 95% with audio acquired the bar is finalizing, not downloading.
            rt('applyQueueRealtimeUpdate({uuid:"u1",progress:95,progressGeneration:2,audioAcquired:true})');
            out = render();
            assert(out.includes('Finalizing...') && out.includes('data-progress-target="95"'), 'finalization is labelled honestly');

            // A stale hydration snapshot cannot overwrite the newer realtime generation.
            const staleMapped = rt('mapQueueItem(' + JSON.stringify({
              uuid: 'u1', title: 'T', artist: 'A', status: 'running', engine: 'qobuz',
              progress: 99, progressGeneration: 1 }) + ')');
            const afterStale = rt('mergeQueueTask(tasks[0], ' + JSON.stringify(staleMapped) + ')');
            assert.equal(afterStale.progressGeneration, 2, 'stale snapshot keeps the newer generation');
            assert.equal(afterStale.progress, 95, 'stale snapshot keeps current progress');

            // A newer hydration snapshot is accepted outright.
            const nextMapped = rt('mapQueueItem(' + JSON.stringify({
              uuid: 'u1', title: 'T', artist: 'A', status: 'queued', engine: 'qobuz',
              progress: 0, progressGeneration: 3 }) + ')');
            const afterNext = rt('mergeQueueTask(tasks[0], ' + JSON.stringify(nextMapped) + ')');
            assert.equal(afterNext.progressGeneration, 3);
            assert.equal(afterNext.progress, 0);
            assert.equal(afterNext.status, 'queued');

            // Manual retry adopts the generation the server returns.
            context.tasks = [{ taskId: 'u1', status: 'failed', progress: 88, progressGeneration: 3, downloaded: 0, failed: 1, error: 'boom' }];
            await rt('retryTask("u1")');
            assert.equal(context.tasks[0].progressGeneration, 4, 'manual retry adopts the server generation');
            assert.equal(context.tasks[0].progress, 0);
            assert.equal(context.tasks[0].status, 'queued');

            // Sub-1% progress survives as a percentage on the new attempt.
            rt('applyQueueRealtimeUpdate({uuid:"u1",status:"running",progress:0.5,progressGeneration:4})');
            assert.equal(context.tasks[0].progress, 0.5, '0.5 is stored as 0.5 percent');
            out = render();
            assert(out.includes('data-progress-target="0.5"'), 'bar target stays 0.5 percent');
            })();
            """.Replace("%VIEW%", System.Text.Json.JsonSerializer.Serialize(html));
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    /// <summary>
    /// Regression: realtime and local pause updates carry only a status, never the server's
    /// can* flags. The row's action flags must follow the new status immediately, or the
    /// Resume button stays hidden (and Pause stays shown) until a page reload publishes
    /// fresh flags — even when the reconciliation queue load fails or is coalesced.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task PauseResumeActions_FollowStatusWithoutReload()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        var script = """
            const assert = require('node:assert/strict');
            const vm = require('node:vm');
            (async () => {
            const src = %VIEW%;
            function extract(name) {
              const needle = 'function ' + name + '(';
              let i = src.indexOf(needle);
              assert(i >= 0, 'missing function ' + name);
              if (i >= 6 && src.slice(i - 6, i) === 'async ') i -= 6;
              let depth = 0, started = false, state = 'code', quote = '';
              for (let p = i; p < src.length; p++) {
                const c = src[p], n = src[p + 1];
                if (state === 'code') {
                  if (c === '/' && n === '/') { state = 'line'; p++; continue; }
                  if (c === '/' && n === '*') { state = 'block'; p++; continue; }
                  if (c === "'" || c === '"' || c === '`') { state = 'str'; quote = c; continue; }
                  if (c === '{') { depth++; started = true; }
                  else if (c === '}') { depth--; if (started && depth === 0) return src.slice(i, p + 1); }
                } else if (state === 'line') {
                  if (c === '\n') state = 'code';
                } else if (state === 'block') {
                  if (c === '*' && n === '/') { state = 'code'; p++; }
                } else if (state === 'str') {
                  if (c === '\\') { p++; continue; }
                  if (c === quote) state = 'code';
                }
              }
              throw new Error('unbalanced function ' + name);
            }
            const names = ['mapStatus', 'syncQueueTaskActionFlags', 'resolveMergedQueueStatus',
              'getTaskById', 'beginTaskAction', 'endTaskAction', 'isQueueDisplayOutcome',
              'applyQueueRealtimeUpdate', 'pauseTask', 'resumeTask', 'pauseQueue', 'resumeQueue'];
            const code = names.map(extract).join('\n');
            const noop = () => {};
            const falseFn = () => false;
            const zeroFn = () => 0;
            const actionErrors = [];
            const context = {
              console, tasks: [], queueState: 'running', queueActionInFlight: false,
              window: { DeezSpoTag: { showNotification: noop } },
              setTimeout: () => 0, clearTimeout: noop,
              scheduleRenderTasks: noop, updateQueueButtons: noop,
              normalizeQueueEventUuid: (p) => p && (p.uuid || p.id || ''),
              updateTaskPrefetchStatus: falseFn, scheduleQueueHydrationRefresh: noop,
              parseQueueRealtimeProgressValue: (v) => Number.isFinite(Number(v)) ? Number(v) : null,
              parseQueueProgressGeneration: (v) => v === undefined || v === null ? null : (Number.isFinite(Number(v)) ? Math.floor(Number(v)) : null),
              resolveMergedQueueProgress: (a, b) => b || 0,
              resetQueueProgressCache: noop, clearTaskPrefetchStatus: noop,
              normalizeQueueProgressPercent: (v) => Number(v) || 0,
              normalizeQueueCounter: (v) => v || 0,
              resolveQueueItemTitle: () => '', resolveQueueItemArtist: () => '',
              resolveQueueDisplayEngine: () => '', normalizeEngine: (v) => v,
              readQueueItemText: () => '', resolveQueueRawQuality: () => '',
              mapBitrate: () => '', resolveVideoBadges: () => [],
              areSameBadgeSet: () => false, getLyricsArtifactRevision: zeroFn,
              getLyricsBadgesFromRealtimeUpdate: () => null,
              resolveArtworkBadgesForQueueItem: () => [],
              setTaskActivity: noop, hasActivePrefetchStatus: falseFn, clearTaskActivity: noop,
              taskNeedsMetadataHydration: falseFn, refreshQueueViewState: noop,
              getCoverFromPayload: () => null,
              showDownloadActionError: (m, f) => actionErrors.push(m || f),
              ensureJsonActionSuccess: async () => ({ success: true }),
              ensureActionSuccess: async () => ({ success: true }),
              loadQueueFromServer: async () => false
            };
            vm.createContext(context);
            vm.runInContext(code, context);

            // 1. A realtime pause event (status only, no server can* flags) must swap the
            //    row's actions to Resume immediately — this is the reload-to-resume bug.
            const row = { taskId: 'u1', status: 'running', progress: 40, failed: 0,
              canPause: true, canResume: false, canCancel: true, canRetry: false, canDelete: false };
            context.tasks = [row];
            context.applyQueueRealtimeUpdate({ uuid: 'u1', status: 'paused' });
            assert.equal(row.status, 'paused');
            assert.equal(row.canResume, true, 'realtime pause exposes Resume without a reload');
            assert.equal(row.canPause, false, 'realtime pause no longer offers Pause');
            assert.equal(row.canCancel, true, 'a paused row can still be canceled');
            context.applyQueueRealtimeUpdate({ uuid: 'u1', status: 'running' });
            assert.equal(row.canPause, true, 'realtime running restores Pause');
            assert.equal(row.canResume, false, 'realtime running hides Resume');

            // 2. Per-task pause: even when the reconciliation load fails, the accepted
            //    pause is reflected locally and the click guard is released.
            const pauseRow = { taskId: 'u2', status: 'running', progress: 10, failed: 0,
              canPause: true, canResume: false, canCancel: true };
            context.tasks = [pauseRow];
            await vm.runInContext('pauseTask("u2")', context);
            assert.equal(pauseRow.status, 'paused');
            assert.equal(pauseRow.canResume, true, 'pauseTask exposes Resume even if the reload fails');
            assert.equal(pauseRow.canPause, false);
            assert.equal(pauseRow._actionInFlight, false, 'pauseTask releases the click guard');

            // 3. Per-task resume mirrors pause, and flips to queued BEFORE the POST settles:
            //    the row must not sit on Paused behind a disabled button while in flight.
            const resumeRow = { taskId: 'u3', status: 'paused', progress: 10, failed: 0,
              canPause: false, canResume: true, canCancel: true };
            context.tasks = [resumeRow];
            let releaseResume;
            context.ensureJsonActionSuccess = () => new Promise(res => { releaseResume = () => res({ success: true }); });
            const pendingResume = vm.runInContext('resumeTask("u3")', context);
            assert.equal(resumeRow.status, 'queued', 'resumeTask flips to queued before the POST settles');
            assert.equal(resumeRow.canPause, true, 'queued row offers Pause while the POST is pending');
            assert.equal(resumeRow._actionInFlight, true, 'click guard held while the POST is pending');
            releaseResume();
            await pendingResume;
            context.ensureJsonActionSuccess = async () => ({ success: true });
            assert.equal(resumeRow.status, 'queued');
            assert.equal(resumeRow.canPause, true, 'resumeTask restores Pause even if the reload fails');
            assert.equal(resumeRow.canResume, false);
            assert.equal(resumeRow._actionInFlight, false, 'resumeTask releases the click guard');

            // 4. A rejected pause POST must not flip the row locally.
            context.ensureJsonActionSuccess = async () => { throw new Error('pause rejected'); };
            const rejectRow = { taskId: 'u4', status: 'running', progress: 5, failed: 0,
              canPause: true, canResume: false };
            context.tasks = [rejectRow];
            await vm.runInContext('pauseTask("u4")', context);
            assert.equal(rejectRow.status, 'running', 'rejected pause leaves the row running');
            assert.equal(rejectRow.canResume, false);
            assert.equal(rejectRow._actionInFlight, false, 'rejected pause releases the click guard');
            context.ensureJsonActionSuccess = async () => ({ success: true });
            actionErrors.length = 0;

            // 4b. A rejected resume POST restores the paused row instead of stranding it queued.
            context.ensureJsonActionSuccess = async () => { throw new Error('resume rejected'); };
            const rejectResumeRow = { taskId: 'u5', status: 'paused', progress: 5, failed: 0,
              canPause: false, canResume: true, error: 'paused earlier' };
            context.tasks = [rejectResumeRow];
            await vm.runInContext('resumeTask("u5")', context);
            assert.equal(rejectResumeRow.status, 'paused', 'rejected resume restores paused');
            assert.equal(rejectResumeRow.canResume, true, 'rejected resume offers Resume again');
            assert.equal(rejectResumeRow.error, 'paused earlier', 'rejected resume restores the previous error');
            assert.equal(rejectResumeRow._actionInFlight, false, 'rejected resume releases the click guard');
            context.ensureJsonActionSuccess = async () => ({ success: true });
            actionErrors.length = 0;

            // 5. Global pause/resume reconcile every pausable row locally.
            const running = { taskId: 'g1', status: 'running', progress: 1, failed: 0, canPause: true, canResume: false };
            const queued = { taskId: 'g2', status: 'queued', progress: 0, failed: 0, canPause: true, canResume: false };
            const retrying = { taskId: 'g3', status: 'retrying', progress: 0, failed: 1, canPause: true, canResume: false };
            const done = { taskId: 'g4', status: 'complete', progress: 100, failed: 0, canPause: false, canResume: false };
            const canceled = { taskId: 'g6', status: 'canceled', progress: 25, failed: 0, canPause: false, canResume: false, canRetry: true };
            context.tasks = [running, queued, retrying, done, canceled];
            context.queueState = 'running';
            await vm.runInContext('pauseQueue()', context);
            for (const t of [running, queued, retrying]) {
              assert.equal(t.status, 'paused', 'global pause pauses active rows locally');
              assert.equal(t.canResume, true, 'global pause exposes per-row Resume');
            }
            assert.equal(done.status, 'complete', 'global pause leaves terminal rows alone');
            assert.equal(canceled.status, 'canceled', 'global pause leaves canceled rows alone');
            assert.equal(context.queueState, 'paused', 'global Resume button enables after pause');
            await vm.runInContext('resumeQueue()', context);
            for (const t of [running, queued, retrying]) {
              assert.equal(t.status, 'queued', 'global resume requeues paused rows locally');
              assert.equal(t.canResume, false);
              assert.equal(t.canPause, true);
            }
            assert.equal(canceled.status, 'queued', 'global resume also requeues canceled rows locally');
            assert.equal(canceled.canPause, true, 'resumed canceled row offers Pause');
            assert.equal(done.status, 'complete', 'global resume leaves terminal rows alone');
            assert.equal(context.queueState, 'running');

            // 6. A rejected global resume restores the paused rows it optimistically flipped.
            context.ensureActionSuccess = async () => { throw new Error('global resume rejected'); };
            const pausedRow = { taskId: 'g5', status: 'paused', progress: 3, failed: 0,
              canPause: false, canResume: true };
            const rejectedCanceledRow = { taskId: 'g7', status: 'canceled', progress: 9, failed: 0,
              canPause: false, canResume: false, canRetry: true };
            context.tasks = [pausedRow, rejectedCanceledRow];
            context.queueState = 'paused';
            await vm.runInContext('resumeQueue()', context);
            assert.equal(pausedRow.status, 'paused', 'rejected global resume restores paused rows');
            assert.equal(rejectedCanceledRow.status, 'canceled', 'rejected global resume restores canceled rows');
            assert.equal(rejectedCanceledRow.canRetry, true, 'restored canceled row offers Retry again');
            assert.equal(pausedRow.canResume, true, 'rejected global resume offers Resume again');
            assert.equal(context.queueState, 'paused', 'rejected global resume restores the paused queue state');
            assert.equal(context.queueActionInFlight, false, 'rejected global resume releases the toolbar guard');
            context.ensureActionSuccess = async () => ({ success: true });
            })();
            """.Replace("%VIEW%", System.Text.Json.JsonSerializer.Serialize(html));
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    /// <summary>
    /// Executes the REAL Activities view renderer against a minimal fake DOM. This is the
    /// screenshot regression: many Qobuz 429 route details and missing/zero retry metadata must
    /// produce one outcome badge and no diagnostic panels, retry lines or raw provider text.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task QueueRenderer_ExecutesRealCardMarkup()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        var script = """
            const assert = require('node:assert/strict');
            const vm = require('node:vm');
            (async () => {
            const src = %VIEW%;

            // Brace-balanced function extraction: skips strings, comments and template
            // interpolation so whole function bodies (not duplicated formatters) are executed.
            function extract(name) {
              const needle = 'function ' + name + '(';
              let i = src.indexOf(needle);
              assert(i >= 0, 'missing function ' + name);
              if (i >= 6 && src.slice(i - 6, i) === 'async ') i -= 6;
              let depth = 0, started = false, state = 'code', quote = '';
              for (let p = i; p < src.length; p++) {
                const c = src[p], n = src[p + 1];
                if (state === 'code') {
                  if (c === '/' && n === '/') { state = 'line'; p++; continue; }
                  if (c === '/' && n === '*') { state = 'block'; p++; continue; }
                  if (c === "'" || c === '"' || c === '`') { state = 'str'; quote = c; continue; }
                  if (c === '{') { depth++; started = true; }
                  else if (c === '}') { depth--; if (started && depth === 0) return src.slice(i, p + 1); }
                } else if (state === 'line') {
                  if (c === '\n') state = 'code';
                } else if (state === 'block') {
                  if (c === '*' && n === '/') { state = 'code'; p++; }
                } else if (state === 'str') {
                  if (c === '\\') { p++; continue; }
                  if (c === quote) state = 'code';
                }
              }
              throw new Error('unbalanced function ' + name);
            }

            const names = ['isQueueDisplayOutcome', 'resolveQueueBadgeOutcome', 'getStatusIcon',
              'getTaskById', 'beginTaskAction', 'showDownloadActionError', 'retryTask', 'endTaskAction', 'loadQueueFromServer',
              'getStatusBadgeClass', 'renderQualityBadge', 'normalizeTaskQualityLabel',
              'formatQueueProgressPercent', 'clampQueueProgressPercent', 'parseQueueProgressGeneration', 'renderTasks',
              'smoothQueueProgressBars', 'mapQueueItem', 'getQueueBoolFlag',
              'normalizeQueueCounter', 'isQueueResetStatus', 'resolveQueueTaskText',
              'mergeQueueTask', 'applyQueueRealtimeUpdate', 'syncQueueTaskActionFlags'];
            const code = names.map(extract).join('\n');

            const cardList = { innerHTML: '', querySelector: () => null };
            const noop = () => {};
            const falseFn = () => false;
            const zeroFn = () => 0;
            const context = {
              console, setTimeout: () => 0, clearTimeout: noop,
              requestAnimationFrame: () => 0, cancelAnimationFrame: noop,
              document: {
                getElementById: (id) => id === 'tasksList' ? cardList : null,
                querySelectorAll: () => []
              },
              tasks: [], queueProgressCache: {}, queueProgressTextAnimationByTask: {},
              lastAutoScrollTaskId: null,
              isQueueTailVisible: () => true,
              resolveAutoScrollTask: () => null,
              escapeJsString: (s) => String(s || '').replace(/'/g, "\\'"),
              escapeHtml: (s) => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;')
                .replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;'),
              escapeCssUrl: (s) => String(s || ''), escapeCssSelectorValue: (s) => String(s || ''),
              getTaskActivityText: () => '', mapStatus: (s) => s || 'queued',
              mapBitrate: (q) => q, activityActionIconSvg: () => '<i></i>',
              scheduleRenderTasks: noop, scheduleQueueHydrationRefresh: noop,
              normalizeQueueEventUuid: (p) => p && (p.uuid || p.id || ''),
              updateTaskPrefetchStatus: falseFn, parseQueueRealtimeProgressValue: (v) =>
                Number.isFinite(Number(v)) ? Number(v) : null,
              resolveMergedQueueStatus: (s, t) => t || s,
              resolveMergedQueueProgress: (a, b) => b || 0,
              resetQueueProgressCache: noop, clearTaskPrefetchStatus: noop,
              normalizeQueueProgressPercent: (v) => Number(v) || 0,
              resolveQueueItemTitle: (i) => i && i.title, resolveQueueItemArtist: (i) => i && i.artist,
              resolveQueueDisplayEngine: (i) => i && i.engine, normalizeEngine: (v) => v,
              readQueueItemText: () => '', resolveQueueRawQuality: (i) => i && i.rawQuality,
              resolveVideoBadges: () => [], areSameBadgeSet: () => false,
              getLyricsArtifactRevision: zeroFn, getLyricsBadgesFromRealtimeUpdate: () => null,
              resolveLyricsBadgesForQueueItem: (i) => (i && i.lyricsBadges) || [],
              resolveArtworkBadgesForQueueItem: (i) => (i && i.artworkBadges) || [],
              setTaskActivity: noop, hasActivePrefetchStatus: falseFn, clearTaskActivity: noop,
              taskNeedsMetadataHydration: falseFn, refreshQueueViewState: noop,
              getCoverFromPayload: () => null, resolveVideoBadgesForUpdate: () => [],
              parseLyricsArtifacts: () => null, getLyricsArtifactActivity: () => '',
              resolveQueueBadges: () => [], applyPrefetchArtworkStatus: noop
            };
            vm.createContext(context);
            vm.runInContext(code, context);

            function render(items) {
              context.tasks = items.map((item) =>
                vm.runInContext('mapQueueItem(' + JSON.stringify(item) + ')', context));
              vm.runInContext('renderTasks()', context);
              return cardList.innerHTML;
            }
            const detail = (i) => ({stepId: 'step-' + i, engine: 'qobuz', quality: '7',
              routeKey: 'qobuz:official-isrc', failureClass: 'provider_rate_limited',
              httpStatusCode: 429, detail: 'throttled at official-isrc'});
            const base = {uuid: 'u1', title: 'Screenshot Song', artist: 'Screenshot Artist',
              status: 'failed', engine: 'qobuz', rawQuality: '7',
              failureMessage: 'qobuz: provider_rate_limited HTTP 429 throttled (official-isrc)',
              retryAttemptCount: 0, retryNextAtUtc: null, retryExhausted: false,
              displayOutcome: 'failed'};

            // 1. Supplied screenshot: eight Qobuz 429 details, no retry metadata.
            let out = render([{...base, failureDetails: Array.from({length: 8}, (_, i) => detail(i))}]);
            assert.equal((out.match(/>Failed</g) || []).length, 1, 'exactly one outcome badge');
            assert(!out.includes('error-message'), 'no diagnostic panels');
            assert(!out.includes('Retry 0'), 'no invented retry count');
            assert(!out.includes('provider_rate_limited'), 'no internal failure class');
            assert(!out.includes('HTTP 429'), 'no raw HTTP status');
            assert(!out.includes('qobuz:official-isrc'), 'no internal route name');
            assert(!out.includes('throttled at official-isrc'), 'no raw provider message');
            assert(out.includes('badge-engine') && out.includes('qobuz'), 'engine badge retained');
            assert(out.includes('badge-quality'), 'quality badge retained');
            assert(out.includes('>Retry</span>') && out.includes('>Delete</span>'),
              'permitted actions retained');

            // 1b. A failure outcome is a terminal badge, never a mid-trial one. A row that is
            // retrying or waiting between attempts keeps its in-progress lifecycle badge.
            for (const midTrial of ['retrying', 'waiting', 'running', 'queued', 'paused']) {
              out = render([{...base, status: midTrial, displayOutcome: 'failed', failureDetails: []}]);
              assert(!out.includes('>Failed<'), 'no FAILED badge while ' + midTrial);
              assert(out.includes('badge-status'), 'lifecycle badge retained while ' + midTrial);
            }

            // 1c. There are only Complete, Unavailable, and Failed badges: the old
            // UNRESOLVED outcome and its dedicated badge class are gone.
            const view = %VIEW%;
            assert(!view.includes('badge-unresolved'), 'no unresolved badge class remains');
            assert(!view.includes("'unresolved'"), 'unresolved is not a display outcome');

            // 1d. A full queue reload replaces the task object while a retry is in flight.
            // Ending the action must clear both flags on the CURRENT object, otherwise the
            // replaced card keeps a permanently disabled/unresponsive Retry button.
            const stale = {taskId: 'u-stale', _actionInFlight: true, _retryInFlight: true};
            context.tasks = [stale];
            vm.runInContext("endTaskAction('u-stale')", context);
            assert(context.tasks[0]._actionInFlight === false && context.tasks[0]._retryInFlight === false,
              'action end clears both in-flight flags on the current task object');
            assert(stale._retryInFlight === false, 'the original object is cleared as well');
            context.tasks = [];

            // 1e. A retry is accepted before the queue refresh. A refresh failure must not
            // restore Failed or report that Retry itself failed.
            const notifications = [];
            const actionErrors = [];
            context.window = { DeezSpoTag: { showNotification: (m, t) => notifications.push([m, t]) } };
            context.ensureJsonActionSuccess = async () => ({ newUuid: 'u1', engine: 'qobuz' });
            // Exercise the REAL loader: its fetch fails, so the loader's own
            // failure path (not a stubbed throw) must report failure to the
            // retry flow without showing the generic load-error toast.
            context.activityFetch = async () => { throw new Error('queue refresh unavailable'); };
            context.queuePollInFlight = false;
            context.queuePollRefreshPending = false;
            context.queueLoadRequestSequence = 0;
            context.queueMicrotask = (fn) => fn();
            context.showDownloadActionError = (m, f) => actionErrors.push(m || f);
            context.tasks = [{ taskId: 'u1', status: 'failed', error: 'earlier failure' }];
            await vm.runInContext('retryTask("u1")', context);
            assert.equal(context.tasks[0].status, 'queued', 'accepted retry stays queued');
            assert.equal(context.tasks[0].error, null, 'old failure is not restored');
            assert.equal(actionErrors.length, 0, 'no Retry-failed error on refresh failure');
            assert(notifications.some(([m, t]) => t === 'warning' && m.includes('Retry accepted')),
              'refresh failure uses warning feedback');
            assert.equal(context.tasks[0]._retryInFlight, false, 'duplicate-click guard released');
            context.tasks = [];

            // 2. Distinct Unavailable and Failed badges from the same card structure.
            out = render([
              {...base, uuid: 'u-un', status: 'unavailable', displayOutcome: 'unavailable', failureDetails: []},
              {...base, uuid: 'u-fail', displayOutcome: 'failed', failureMessage: 'accepted id; timeout', failureDetails: []}
            ]);
            assert(out.includes('>Unavailable<') && out.includes('>Failed<'));
            assert(!out.includes('error-message'));

            // 3. Normalized partial load then a realtime update, re-rendered from real HTML.
            context.tasks = [vm.runInContext('mapQueueItem(' + JSON.stringify({
              ...base, failureDetails: Array.from({length: 6}, (_, i) => detail(i))
            }) + ')', context)];
            vm.runInContext('applyQueueRealtimeUpdate({uuid:"u1",status:"failed",displayOutcome:"failed",failureDetails:[]})', context);
            vm.runInContext('renderTasks()', context);
            out = cardList.innerHTML;
            assert(out.includes('>Failed<'), 'realtime outcome reaches the badge');
            assert(!out.includes('>Unresolved<'));
            assert(!out.includes('error-message'));

            // 4. Terminal and active rows ignore stale evidence and keep lifecycle badges.
            out = render([
              {...base, uuid: 'u-done', status: 'complete', displayOutcome: 'failed',
                failureDetails: Array.from({length: 4}, (_, i) => detail(i))},
              {...base, uuid: 'u-cancel', status: 'canceled', displayOutcome: 'failed'},
              {...base, uuid: 'u-queue', status: 'queued', progress: 0, lyricsBadges: ['synced'],
                artworkBadges: ['animated-artwork']},
              {...base, uuid: 'u-run', status: 'running', progress: 45, lyricsBadges: ['synced']}
            ]);
            assert(/<(span)[^>]*>complete</i.test(out), 'completed row keeps its lifecycle badge');
            assert(/<(span)[^>]*>canceled</i.test(out), 'cancelled row keeps its lifecycle badge');
            assert(!out.includes('>Failed<') && !out.includes('>Unresolved<'),
              'stale outcomes never label terminal rows');
            assert(out.includes('badge-lyrics-synced') && out.includes('badge-artwork-animated'));
            assert(out.includes('progress-bar'), 'running progress unchanged');
            assert(!out.includes('error-message'));

            // 5. Hostile provider text is absent, not merely escaped into a visible panel.
            out = render([{...base, uuid: 'u-hostile',
              failureMessage: '<script>alert(1)</script><img src=x onerror=alert(1)>',
              failureDetails: [{...detail(0), detail: '<script>alert(1)</script>'}]}]);
            assert(!out.includes('<script') && !out.includes('alert(1)'),
              'raw provider markup never reaches card HTML');

            // 6. Two cards with different outcomes; updating one does not leak into the other.
            out = render([
              {...base, uuid: 'a', displayOutcome: 'failed', failureDetails: [detail(0)]},
              {...base, uuid: 'b', status: 'unavailable', displayOutcome: 'unavailable', failureDetails: [detail(1)]}
            ]);
            assert(out.includes('>Failed<') && out.includes('>Unavailable<'));
            context.applyQueueRealtimeUpdate({uuid: 'a', status: 'failed', displayOutcome: 'failed', failureDetails: []});
            vm.runInContext('renderTasks()', context);
            out = cardList.innerHTML;
            assert(out.includes('>Failed<') && out.includes('>Unavailable<'));
            assert(!out.includes('>Unresolved<'), 'updated card has no duplicate/stale badge');
            const badges = out.match(/badge badge-failed">(Unavailable|Failed)</g) || [];
            assert.equal(badges.length, 2, 'exactly one outcome badge per outcome card');
            })();
            """.Replace("%VIEW%", System.Text.Json.JsonSerializer.Serialize(html));
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    /// <summary>
    /// A retried item judges its card from the generation it is executing: a finished
    /// generation's terminal answers are diagnostics, never the current attempt's verdict.
    /// The card must not say "Unavailable among the enabled services" while the retried walk
    /// has not answered a single step yet.
    /// </summary>
    [Fact]
    public void DownloadFailureMessage_RetriedGenerationDoesNotInheritStaleVerdicts()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            RetryGeneration = 1,
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = "qobuz", Quality = "7", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" },
                new { StepId = "step-1", Engine = "tidal", Quality = "LOSSLESS", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" }
            },
            FallbackHistory = new[]
            {
                new { StepId = "step-0", Status = "failed", ErrorClass = "unavailable", Detail = "prior generation", Generation = 0 },
                new { StepId = "step-1", Status = "failed", ErrorClass = "unavailable", Detail = "prior generation", Generation = 0 }
            }
        });
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        Assert.Null(method.Invoke(null, [json, "failed", "retry started", null, null, null, null]));

        // The legacy view (no generation bump on the payload) keeps its original meaning:
        // the same attempts still conclude for the payload they belong to.
        var legacyJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = "qobuz", Quality = "7", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" },
                new { StepId = "step-1", Engine = "tidal", Quality = "LOSSLESS", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" }
            },
            FallbackHistory = new[]
            {
                new { StepId = "step-0", Status = "failed", ErrorClass = "unavailable", Detail = "same generation", Generation = 0 },
                new { StepId = "step-1", Status = "failed", ErrorClass = "unavailable", Detail = "same generation", Generation = 0 }
            }
        });
        Assert.Equal("Unavailable among the enabled services",
            method.Invoke(null, [legacyJson, "failed", "conclusive", null, null, null, null]));
    }

    [Theory]
    [InlineData("provider_verification_required", "Session verification needed")]
    [InlineData("authentication_required", "Session verification needed")]
    [InlineData("quality_below_requested", "Quality unavailable")]
    [InlineData("unavailable", "Unavailable among the enabled services")]
    [InlineData("provider_transient", null)]
    [InlineData("catalog_lookup_failed", null)]
    [InlineData("identity_unresolved", null)]
    [InlineData("unresolved", null)]
    [InlineData("provider_timeout", null)]
    public void DownloadFailureMessage_UsesOnlyApprovedCopy(string reason, string? expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            FallbackPlan = new[] { new { StepId = "step-0", Engine = "qobuz", Quality = "7", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" } },
            FallbackHistory = new[] { new { StepId = "step-0", Status = "failed", ErrorClass = reason, Detail = "technical diagnostic" } }
        });
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(expected, method.Invoke(null, [json, "failed", "technical diagnostic", null, null, null, null]));
        Assert.Null(method.Invoke(null, [json, "complete", "technical diagnostic", null, null, null, null]));
        Assert.Null(method.Invoke(null, [json, "canceled", "technical diagnostic", null, null, null, null]));
    }

    [Fact]
    public void DownloadFailureMessage_UnknownOutcomesDoNotClaimUnavailability()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Null(method.Invoke(null, ["{}", "unavailable", "Track not found", null, null, null, null]));
        Assert.Null(method.Invoke(null, ["not json", "failed", "HTTP 503", null, null, null, null]));
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        // Presentation is badge-only: no red diagnostic panel, retry line or route rows.
        Assert.DoesNotContain("const displayedError =", source, StringComparison.Ordinal);
        Assert.DoesNotContain("const retryLine =", source, StringComparison.Ordinal);
        Assert.DoesNotContain("const detailLines =", source, StringComparison.Ordinal);
        Assert.DoesNotContain("const errorHtml =", source, StringComparison.Ordinal);
        Assert.DoesNotContain("${errorHtml}", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("provider_transient", null)]
    [InlineData("identity_unresolved", null)]
    [InlineData("quality_below_requested", "Quality unavailable")]
    [InlineData("unavailable", "Unavailable among the enabled services")]
    [InlineData("authentication_required", "Session verification needed")]
    public void DownloadFailureMessage_RequiresConclusiveResultsAcrossTheSelection(string secondReason, string? expected)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            FallbackPlan = new[]
            {
                new { StepId = "step-0", Engine = "qobuz", Quality = "7", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" },
                new { StepId = "step-1", Engine = "tidal", Quality = "LOSSLESS", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" }
            },
            FallbackHistory = new[]
            {
                new { StepId = "step-0", Status = "failed", ErrorClass = "unavailable", Detail = "confirmed" },
                new { StepId = "step-1", Status = "failed", ErrorClass = "authentication_required", Detail = "old result" },
                new { StepId = "step-1", Status = "failed", ErrorClass = secondReason, Detail = "latest result" }
            }
        });
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(expected, method.Invoke(null, [json, "failed", "technical diagnostic", null, null, null, null]));
    }

    [Fact]
    public void DownloadFailureMessage_IgnoresDisabledSourcesInSavedSettings()
    {
        var settings = new DeezSpoTagSettings();
        settings.DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault();
        settings.DownloadEngineOrder.Enabled = true;
        foreach (var engine in settings.DownloadEngineOrder.Engines) engine.Enabled = false;
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SourceSettingsSnapshot = DeezSpoTag.Services.Download.Shared.QueueSourceSettingsSnapshot.Capture(settings),
            FallbackPlan = new[] { new { StepId = "step-0", Engine = "qobuz", Quality = "7", RequiredInputs = Array.Empty<string>(), ResolutionStrategy = "isrc" } },
            FallbackHistory = new[] { new { StepId = "step-0", Status = "failed", ErrorClass = "authentication_required", Detail = "disabled source" } }
        });
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Null(method.Invoke(null, [json, "failed", "technical diagnostic", null, null, null, null]));
    }

    // ---- Task 3: "Session verification needed" must respect the recorded session state ----
    // The NAS stranded row still showed "Session verification needed" although all three
    // signed sessions report authenticated: the message preferred any auth-class outcome
    // without checking whether a session verification had already been recorded after the
    // failure. A verification recorded at/after the failure already had its chance to
    // recover the row, so claiming the session needs verification again is misleading.
    // Verification is tracked per provider: an Amazon verification must not silence a
    // Tidal failure, and a session that is currently usable counts as recovered even when
    // its last recorded verification predates the failure.

    private const string AuthOutcomePayload = """
        {
          "FallbackPlan": [
            {"StepId": "step-0", "Engine": "qobuz", "Quality": "27", "RequiredInputs": [], "ResolutionStrategy": "isrc"}
          ],
          "FallbackHistory": [
            {"StepId": "step-0", "Status": "skipped", "ErrorClass": "authentication_required", "Detail": "qobuz catalog lookup failed: 403 (Forbidden)"}
          ]
        }
        """;

    private static IReadOnlyDictionary<string, DateTimeOffset?> Verified(Dictionary<string, DateTimeOffset?> entries)
        => new Dictionary<string, DateTimeOffset?>(entries, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void DownloadFailureMessage_VerificationRecordedAfterTheFailure_DoesNotClaimSessionVerification()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var verifiedAt = failedAt.AddMinutes(5);

        Assert.Null(method.Invoke(null,
        [
            AuthOutcomePayload, "failed", "qobuz catalog lookup failed: 403", failedAt,
            Verified(new() { ["qobuz"] = verifiedAt }), new HashSet<string>(StringComparer.OrdinalIgnoreCase), "qobuz"
        ]));
    }

    [Fact]
    public void DownloadFailureMessage_NoVerificationRecordYet_StillClaimsSessionVerification()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var noSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Equal("Session verification needed",
            method.Invoke(null,
            [
                AuthOutcomePayload, "failed", "qobuz catalog lookup failed: 403", failedAt,
                Verified(new() { ["qobuz"] = (DateTimeOffset?)null }), noSlugs, "qobuz"
            ]));
        Assert.Equal("Session verification needed",
            method.Invoke(null, [AuthOutcomePayload, "failed", "qobuz catalog lookup failed: 403", null, null, null, null]));
    }

    [Fact]
    public void DownloadFailureMessage_VerificationPredatingTheFailure_StillClaimsSessionVerification()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var verifiedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var failedAt = verifiedAt.AddMinutes(5);

        Assert.Equal("Session verification needed",
            method.Invoke(null,
            [
                AuthOutcomePayload, "failed", "qobuz catalog lookup failed: 403", failedAt,
                Verified(new() { ["qobuz"] = verifiedAt }), new HashSet<string>(StringComparer.OrdinalIgnoreCase), "qobuz"
            ]));
    }

    [Fact]
    public void DownloadFailureMessage_VerificationOnAnotherProvider_DoesNotSuppressThisProvider()
    {
        // Verifying Amazon must not silence a failure caused by Tidal: only the providers the
        // failure involved count, and every one of them must be recovered.
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var verifiedAt = failedAt.AddMinutes(5);
        var json = """
            {
              "FallbackPlan": [
                {"StepId": "step-0", "Engine": "qobuz", "Quality": "7", "RequiredInputs": [], "ResolutionStrategy": "isrc"},
                {"StepId": "step-1", "Engine": "tidal", "Quality": "LOSSLESS", "RequiredInputs": [], "ResolutionStrategy": "isrc"}
              ],
              "FallbackHistory": [
                {"StepId": "step-0", "Status": "failed", "ErrorClass": "unavailable", "Detail": "confirmed"},
                {"StepId": "step-1", "Status": "failed", "ErrorClass": "authentication_required", "Detail": "tidal session rejected"}
              ]
            }
            """;

        Assert.Equal("Session verification needed",
            method.Invoke(null,
            [
                json, "failed", "tidal session rejected", failedAt,
                Verified(new() { ["qobuz"] = verifiedAt, ["amazon"] = verifiedAt }),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                "tidal"
            ]));

        // With Tidal verified as well, all involved providers are recovered.
        Assert.Null(method.Invoke(null,
        [
            json, "failed", "tidal session rejected", failedAt,
            Verified(new() { ["qobuz"] = verifiedAt, ["tidal"] = verifiedAt }),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            "tidal"
        ]));
    }

    [Fact]
    public void DownloadFailureMessage_OnlyTheVerificationFailedProviderMustBeRecovered()
    {
        // Attribution goes to the step that actually demanded verification: the plan's Tidal
        // step failed with a plain unavailability, so Tidal's session state is irrelevant to
        // the verification warning. A verification on Qobuz alone recovers the warning.
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var verifiedAt = failedAt.AddMinutes(5);
        var json = """
            {
              "FallbackPlan": [
                {"StepId": "step-0", "Engine": "qobuz", "Quality": "6", "RequiredInputs": [], "ResolutionStrategy": "isrc"},
                {"StepId": "step-1", "Engine": "tidal", "Quality": "LOSSLESS", "RequiredInputs": [], "ResolutionStrategy": "isrc"}
              ],
              "FallbackHistory": [
                {"StepId": "step-0", "Status": "failed", "ErrorClass": "authentication_required", "Detail": "qobuz session rejected"},
                {"StepId": "step-1", "Status": "failed", "ErrorClass": "unavailable", "Detail": "tidal has no copy"}
              ]
            }
            """;

        Assert.Null(method.Invoke(null,
        [
            json, "failed", "qobuz session rejected", failedAt,
            Verified(new() { ["qobuz"] = verifiedAt }),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            "qobuz"
        ]));
    }

    [Fact]
    public void DownloadFailureMessage_CurrentlyUsableSession_SuppressesEvenWhenVerifiedBeforeTheFailure()
    {
        // An older but still-valid session keeps the provider reachable right now: it had its
        // chance to recover this failure and the provider is usable, so the stale-verification
        // warning would mislead the user.
        var method = typeof(ActivitiesController).GetMethod("BuildDownloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var verifiedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var failedAt = verifiedAt.AddMinutes(5);

        Assert.Null(method.Invoke(null,
        [
            AuthOutcomePayload, "failed", "qobuz catalog lookup failed: 403", failedAt,
            Verified(new() { ["qobuz"] = verifiedAt }),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "qobuz" },
            "qobuz"
        ]));
    }

    [Fact]
    public void BuildQueuePayload_PassesTheItemFailureTimeAndRecordedVerification()
    {
        var buildQueuePayload = typeof(ActivitiesController).GetMethod(
            "BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(buildQueuePayload);

        var failedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var item = FailureItem("failed", "qobuz catalog lookup failed: 403 (Forbidden)", AuthOutcomePayload) with
        {
            UpdatedAt = failedAt
        };
        var verifiedAt = failedAt.AddMinutes(5);

        var payload = (Dictionary<string, object>)buildQueuePayload!.Invoke(null,
        [
            item,
            new DeezSpoTagSettings(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Verified(new() { ["qobuz"] = verifiedAt }),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        ])!;

        // The verification already happened after this failure; the card must not claim the
        // session needs verification again.
        Assert.True(payload.TryGetValue("failureMessage", out var failureMessage));
        Assert.Null(failureMessage);
    }

    [Fact]
    public void ActivitiesQualityLabels_ScopeSoulseekMappingsToSoulseek()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        Assert.Contains("function mapBitrate(bitrate, engine)", source, StringComparison.Ordinal);
        Assert.Contains("if (normalizeEngine(engine) === 'soulseek')", source, StringComparison.Ordinal);
        Assert.Contains("return soulseekQualityMap[upper] || qualityMap[upper] || bitrate.replace(/_/g, ' ');", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesQualityLabels_UseDownloaderAndRawQualityAcrossQueueUpdates()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        Assert.Contains("mapBitrate(rawQuality, resolvedEngine)", source, StringComparison.Ordinal);
        Assert.Contains("mapBitrate(nextRawQuality, nextEngine || task.engine)", source, StringComparison.Ordinal);
        Assert.Contains("String(task?.rawQuality || task?.quality || '')", source, StringComparison.Ordinal);
        Assert.Contains("mapBitrate(rawQuality, task?.engine)", source, StringComparison.Ordinal);
        var resolver = source[source.IndexOf("function isUnusableQueueQualityLabel", StringComparison.Ordinal)..source.IndexOf("function resolveQueueItemTitle", StringComparison.Ordinal)];
        Assert.Contains("quality unverified", resolver, StringComparison.OrdinalIgnoreCase);
        var delivered = resolver.IndexOf("deliveredQuality", StringComparison.Ordinal);
        var requested = resolver.IndexOf("'requestedQuality'", StringComparison.Ordinal);
        Assert.True(delivered >= 0 && requested > delivered, "The badge must prefer the delivered file quality, then the queued quality.");
    }

    [Fact]
    public void CancelDownloadRequest_RejectsEmptyUuid()
    {
        var request = new CancelDownloadRequest { Uuid = string.Empty };
        var validationResults = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            request,
            new ValidationContext(request),
            validationResults,
            validateAllProperties: true);

        Assert.False(isValid);
    }

    [Fact]
    public void BuildQueuePayload_IncludesPersistedErrorField()
    {
        var buildQueuePayload = typeof(ActivitiesController).GetMethod(
            "BuildQueuePayload",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(buildQueuePayload);

        var queueItem = new DownloadQueueItem(
            Id: 1,
            QueueUuid: "task-1",
            Engine: "deezer",
            ArtistName: "Artist",
            TrackTitle: "Track",
            Isrc: null,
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
            Status: "failed",
            PayloadJson: """
                {
                  "PrefetchArtworkStatus": "fetching",
                  "lyricsArtifacts": {
                    "revision": 12,
                    "status": "resolved",
                    "resolvedFormats": ["ttml"]
                  }
                }
                """,
            Progress: null,
            Downloaded: null,
            Failed: null,
            Error: "Network timeout",
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

        var payload = (Dictionary<string, object>)buildQueuePayload!.Invoke(
            null,
            [queueItem, new DeezSpoTagSettings(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null])!;

        Assert.True(payload.TryGetValue("error", out var error));
        Assert.Equal("Network timeout", error);
        Assert.Equal("fetching", payload["prefetchArtworkStatus"]);
        Assert.True(payload.ContainsKey("lyricsArtifacts"));
        Assert.False(payload.ContainsKey("prefetchLyricsStatus"));
    }

    // ---- Task 2: monitor eligibility requires saved absence evidence, not error substrings ----

    private const string ConclusiveEvidencePayload = """
        {
          "FallbackPlan": [
            {"StepId": "step-0", "Engine": "qobuz", "Quality": "27", "RequiredInputs": [], "ResolutionStrategy": "isrc"}
          ],
          "FallbackHistory": [
            {"StepId": "step-0", "Status": "skipped", "ErrorClass": "unavailable", "Detail": "Confirmed missing recording"}
          ]
        }
        """;

    private const string InconclusiveEvidencePayload = """
        {
          "FallbackPlan": [
            {"StepId": "step-0", "Engine": "qobuz", "Quality": "27", "RequiredInputs": [], "ResolutionStrategy": "isrc"}
          ],
          "FallbackHistory": [
            {"StepId": "step-0", "Status": "skipped", "ErrorClass": "provider_timeout", "Detail": "qobuz provider timed out"}
          ]
        }
        """;

    private static DownloadQueueItem FailureItem(string status, string error, string payloadJson) => new(
        Id: 1, QueueUuid: "monitor-evidence", Engine: "qobuz", ArtistName: "Artist",
        TrackTitle: "Track", Isrc: null, DeezerTrackId: null, DeezerAlbumId: null,
        DeezerArtistId: null, SpotifyTrackId: null, SpotifyAlbumId: null,
        SpotifyArtistId: null, AppleTrackId: null, AppleAlbumId: null,
        AppleArtistId: null, DurationMs: null, DestinationFolderId: null,
        QualityRank: null, QueueOrder: null, ContentType: "stereo",
        FinalizationStatus: null, EnrichmentStatus: null, Status: status,
        PayloadJson: payloadJson, Progress: 0, Downloaded: 0, Failed: 0,
        Error: error, CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow);

    // An accepted recording id whose acquisition failed temporarily: this is the only
    // evidence that may produce the Failed product outcome.
    private const string AcceptedIdAcquisitionFailurePayload = """
        {
          "FallbackPlan": [
            {"StepId": "step-0", "Engine": "qobuz", "Quality": "27", "RequiredInputs": [], "ResolutionStrategy": "isrc"}
          ],
          "FallbackHistory": [
            {"StepId": "step-0", "Status": "failed", "ErrorClass": "download_failed",
             "Detail": "accepted recording id; acquisition timed out", "Generation": 4}
          ],
          "RetryGeneration": 4,
          "QobuzTrackId": "qobuz-native-id"
        }
        """;

    [Fact]
    public void BuildQueuePayload_UnresolvedLookupIsFailedNotUnavailable()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var unresolved = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "identity_unresolved", InconclusiveEvidencePayload),
                new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", unresolved["displayOutcome"]);

        var operational = (Dictionary<string, object>)method.Invoke(
            null, [FailureItem("failed", "download failed", AcceptedIdAcquisitionFailurePayload),
                new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", operational["displayOutcome"]);
    }

    [Fact]
    public void BuildQueuePayload_KnownIdAcquisitionTransientAndCatalogueTransientAreBothFailed()
    {
        const string payload = """
            {
              "FallbackPlan":[
                {"StepId":"step-0","Engine":"qobuz","Quality":"7"},
                {"StepId":"step-2","Engine":"amazon","Quality":"HD_FLAC"}
              ],
              "FallbackHistory":[
                {"StepId":"step-0","Status":"skipped","ErrorClass":"unavailable","Detail":"absent","Generation":9,"FailureStage":"lookup"},
                {"StepId":"step-2","Status":"failed","ErrorClass":"provider_transient","Detail":"HTTP 404 upstream","Generation":9,
                 "FailureStage":"acquisition","ValidatedIdentity":"B09B93HVG2","HttpStatusCode":404}
              ],
              "RetryGeneration":9,"AmazonId":"B09B93HVG2"
            }
            """;
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var failed = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "temporarily unavailable", payload), new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", failed["displayOutcome"]);

        var catalogue = payload
            .Replace("\"FailureStage\":\"acquisition\"", "\"FailureStage\":\"lookup\"")
            .Replace("\"ValidatedIdentity\":\"B09B93HVG2\",", string.Empty);
        var unresolved = (Dictionary<string, object>)method.Invoke(
            null, [FailureItem("failed", "temporarily unavailable", catalogue), new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", unresolved["displayOutcome"]);
    }

    [Fact]
    public void BuildQueuePayload_ConclusiveWholePlanEvidenceProjectsUnavailable()
    {
        const string payload = """
            {
              "FallbackPlan": [
                {"StepId":"step-0","Engine":"qobuz","Quality":"7","RequiredInputs":[],"ResolutionStrategy":"isrc"},
                {"StepId":"step-1","Engine":"qobuz","Quality":"27","RequiredInputs":[],"ResolutionStrategy":"isrc"}
              ],
              "FallbackHistory": [
                {"StepId":"step-0","Status":"skipped","ErrorClass":"unavailable","Detail":"recording absent","Generation":2},
                {"StepId":"step-1","Status":"skipped","ErrorClass":"unavailable","Detail":"recording absent","Generation":2}
              ],
              "RetryGeneration":2
            }
            """;
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        var result = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "mixed", payload), new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("unavailable", result["displayOutcome"]);
        // The raw lifecycle status and action flags are not mutated by the outcome projection.
        Assert.Equal("failed", result["rawStatus"]);
    }

    [Fact]
    public void BuildQueuePayload_AcceptedIdFailureWithAnotherUnansweredStepStaysFailed()
    {
        const string payload = """
            {
              "FallbackPlan": [
                {"StepId":"step-0","Engine":"qobuz","Quality":"27","RequiredInputs":[],"ResolutionStrategy":"isrc"},
                {"StepId":"step-1","Engine":"tidal","Quality":"HI_RES","RequiredInputs":[],"ResolutionStrategy":"isrc"}
              ],
              "FallbackHistory": [
                {"StepId":"step-0","Status":"failed","ErrorClass":"download_failed","Detail":"accepted id; timeout","Generation":5},
                {"StepId":"step-1","Status":"skipped","ErrorClass":"identity_unresolved","Detail":"lookup unanswered","Generation":5}
              ],
              "RetryGeneration":5
            }
            """;
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        var result = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "mixed", payload), new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", result["displayOutcome"]);
    }

    [Fact]
    public void BuildQueuePayload_LegacyMissingEvidenceDefaultsToFailed()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        const string noHistory = """{"FallbackPlan":[{"StepId":"step-0","Engine":"qobuz","Quality":"27"}]}""";
        var result = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "download failed", noHistory), new DeezSpoTagSettings(), null, null, null])!;
        Assert.Equal("failed", result["displayOutcome"]);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("paused")]
    [InlineData("complete")]
    [InlineData("canceled")]
    public void BuildQueuePayload_NormalLifecycleHasNoDisplayOutcome(string status)
    {
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        var result = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem(status, "stale failure", InconclusiveEvidencePayload),
                new DeezSpoTagSettings(), null, null, null])!;
        Assert.Null(result["displayOutcome"]);
    }

    [Fact]
    public void BuildQueuePayload_QualityRestrictionCannotHideUnansweredStep()
    {
        const string payload = """
            {
              "FallbackPlan": [
                {"StepId":"step-0","Engine":"qobuz","Quality":"7","RequiredInputs":[],"ResolutionStrategy":"isrc"},
                {"StepId":"step-1","Engine":"tidal","Quality":"HI_RES","RequiredInputs":[],"ResolutionStrategy":"isrc"}
              ],
              "FallbackHistory": [
                {"StepId":"step-0","Status":"skipped","ErrorClass":"quality_below_requested","Detail":"only 16-bit","Generation":3},
                {"StepId":"step-1","Status":"skipped","ErrorClass":"identity_unresolved","Detail":"missing facts","Generation":3}
              ],
              "RetryGeneration":3
            }
            """;
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var result = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "mixed", payload), new DeezSpoTagSettings(), null, null, null])!;

        Assert.Equal("failed", result["displayOutcome"]);
    }

    [Fact]
    public void BuildQueuePayload_MixedUnansweredAndNegativeStepsStayFailed()
    {
        const string payload = """
            {
              "FallbackPlan": [
                {"StepId":"step-0","Engine":"qobuz","Quality":"7","RequiredInputs":[],"ResolutionStrategy":"isrc"},
                {"StepId":"step-1","Engine":"tidal","Quality":"HI_RES","RequiredInputs":[],"ResolutionStrategy":"isrc"}
              ],
              "FallbackHistory": [
                {"StepId":"step-0","Status":"skipped","ErrorClass":"unavailable","Detail":"absent","Generation":3},
                {"StepId":"step-1","Status":"skipped","ErrorClass":"identity_unresolved","Detail":"missing facts","Generation":3}
              ],
              "RetryGeneration":3
            }
            """;
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var result = (Dictionary<string, object>)method!.Invoke(
            null, [FailureItem("failed", "mixed", payload), new DeezSpoTagSettings(), null, null, null])!;

        Assert.Equal("failed", result["displayOutcome"]);
    }

    [Fact]
    public void BuildQueuePayload_ExposesPersistedRetryStateAndRouteDetails()
    {
        const string payload = """
            {
              "FallbackPlan": [
                {"StepId":"step-0","Engine":"qobuz","Quality":"27","RequiredInputs":[],"ResolutionStrategy":"isrc"}
              ],
              "FallbackHistory": [
                {"StepId":"step-0","Status":"skipped","ErrorClass":"provider_rate_limited",
                 "Detail":"qobuz rate limited","Generation":2,
                 "LookupEvidence":[{"RouteKey":"qobuz:official-isrc","RequiredForNegative":true,
                   "Completed":false,"Exhausted":false,"FailureClass":"provider_rate_limited",
                   "HttpStatusCode":429,"Detail":"throttled"}]}
              ],
              "RetryGeneration":2
            }
            """;
        var due = DateTimeOffset.UtcNow.AddMinutes(2);
        var item = FailureItem("failed", "provider throttled", payload) with
        {
            RetryAttemptCount = 3,
            RetryNextAtUtc = due,
            RetryReason = "provider_rate_limited",
            ProgressGeneration = 7
        };
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = (Dictionary<string, object>)method!.Invoke(
            null, [item, new DeezSpoTagSettings { MaxRetries = 3 }, null, null, null])!;

        Assert.Equal(3, result["retryAttemptCount"]);
        Assert.Equal(7L, result["progressGeneration"]);
        Assert.Equal(due.ToString("O", System.Globalization.CultureInfo.InvariantCulture), result["retryNextAtUtc"]);
        Assert.Equal(true, result["retryExhausted"]);
        var details = Assert.IsAssignableFrom<IReadOnlyList<Dictionary<string, object?>>>(result["failureDetails"]);
        Assert.Contains(details, row =>
            Equals(row["stepId"], "step-0") && Equals(row["engine"], "qobuz")
            && Equals(row["routeKey"], "qobuz:official-isrc")
            && Equals(row["httpStatusCode"], 429));
    }

    [Fact]
    public void BuildQueuePayload_ExhaustedRejectedRowsHaveNoTimerAndKeepManualRetry()
    {
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var overBudget = FailureItem("failed", "retry budget exhausted", "{}") with
        {
            RetryAttemptCount = 1768,
            RetryNextAtUtc = null
        };
        var overResult = (Dictionary<string, object>)method!.Invoke(
            null, [overBudget, new DeezSpoTagSettings { MaxRetries = 3 }, null, null, null])!;
        Assert.Equal("failed", overResult["rawStatus"]);
        Assert.Equal(true, overResult["retryExhausted"]);
        Assert.Null(overResult["retryNextAtUtc"]);
        Assert.Equal(true, overResult["canRetry"]);

        var zeroCap = FailureItem("failed", "no automatic retries", "{}") with
        {
            RetryAttemptCount = 0,
            RetryNextAtUtc = null
        };
        var zeroResult = (Dictionary<string, object>)method.Invoke(
            null, [zeroCap, new DeezSpoTagSettings { MaxRetries = 0 }, null, null, null])!;
        Assert.Equal("failed", zeroResult["rawStatus"]);
        Assert.Equal(true, zeroResult["retryExhausted"]);
        Assert.Null(zeroResult["retryNextAtUtc"]);
        Assert.Equal(true, zeroResult["canRetry"]);
    }

    [Fact]
    public void BuildQueuePayload_ExposesPreciseFinalizationCauseForWaitingConversion()
    {
        const string payload = """
            {"AudioAcquired":true,"FinalizationStage":"audio_conversion",
             "FinalizationError":"Audio downloaded; final verification will be retried.",
             "FinalizationInnerError":"ffmpeg version probe timed out; complete source retained for conversion retry."}
            """;
        var item = FailureItem("retry_waiting", "finalization pending", payload);
        var method = typeof(ActivitiesController).GetMethod("BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = (Dictionary<string, object>)method!.Invoke(
            null, [item, new DeezSpoTagSettings { MaxRetries = 3 }, null, null, null])!;

        Assert.Contains(result, entry =>
            string.Equals(entry.Key, "FinalizationInnerError", StringComparison.OrdinalIgnoreCase)
            && entry.Value?.ToString()?.Contains("probe timed out", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Equal("retry_waiting", result["rawStatus"]);
        Assert.Equal(false, result["retryExhausted"]);
    }

    [Fact]
    public void FailedItemWithUnavailableSubstringError_IsNotMonitorableWithoutEvidence()
    {
        // A "failed" row whose error text merely mentions unavailability is exactly how a
        // timeout or auth failure got mis-filed as a catalogue miss; only rows actually
        // persisted as unavailable with saved evidence are monitorable.
        var isMonitorable = typeof(ActivitiesController).GetMethod(
            "IsMonitorableUnavailableActivityItem", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(isMonitorable);

        var item = FailureItem("failed", "Tidal says the track is unavailable for this account.",
            InconclusiveEvidencePayload);
        Assert.False((bool)isMonitorable!.Invoke(null, [item])!);
    }

    [Fact]
    public void UnavailableStatusWithoutConclusiveSavedEvidence_IsNotMonitorable()
    {
        var isMonitorable = typeof(ActivitiesController).GetMethod(
            "IsMonitorableUnavailableActivityItem", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(isMonitorable);

        var item = FailureItem("unavailable", "qobuz provider timed out", InconclusiveEvidencePayload);
        Assert.False((bool)isMonitorable!.Invoke(null, [item])!);

        var evidenceless = FailureItem("unavailable", "qobuz had no copy", "{}");
        Assert.False((bool)isMonitorable.Invoke(null, [evidenceless])!);
    }

    [Fact]
    public void UnavailableStatusWithConclusiveSavedEvidence_IsMonitorable()
    {
        var isMonitorable = typeof(ActivitiesController).GetMethod(
            "IsMonitorableUnavailableActivityItem", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(isMonitorable);

        var item = FailureItem("unavailable", "Qobuz (27) had no copy of this track.", ConclusiveEvidencePayload);
        Assert.True((bool)isMonitorable!.Invoke(null, [item])!);
    }

    [Fact]
    public void BuildQueuePayload_FailedSubstringRowStaysFailedAndUnmonitorable()
    {
        var buildQueuePayload = typeof(ActivitiesController).GetMethod(
            "BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(buildQueuePayload);

        var item = FailureItem("failed", "Qobuz says the track is unavailable.", InconclusiveEvidencePayload);
        var payload = (Dictionary<string, object>)buildQueuePayload!.Invoke(null,
            [item, new DeezSpoTagSettings(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null])!;

        Assert.Equal("failed", payload["status"]);
        Assert.False((bool)payload["canMonitorUnavailable"]!);
    }

    [Fact]
    public void BuildQueuePayload_UnavailableConclusiveRowOffersMonitoring()
    {
        var buildQueuePayload = typeof(ActivitiesController).GetMethod(
            "BuildQueuePayload", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(buildQueuePayload);

        var item = FailureItem("unavailable", "Qobuz (27) had no copy of this track.", ConclusiveEvidencePayload);
        var payload = (Dictionary<string, object>)buildQueuePayload!.Invoke(null,
            [item, new DeezSpoTagSettings(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null])!;

        Assert.Equal("unavailable", payload["status"]);
        Assert.True((bool)payload["canMonitorUnavailable"]!);
    }

    [Fact]
    public void WatchlistRowsWithEvidenceStillUseWatchlistUnavailableTracking()
    {
        var canMonitor = typeof(ActivitiesController).GetMethod(
            "CanMonitorUnavailableItem", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(canMonitor);

        var item = FailureItem("unavailable", "Qobuz (27) had no copy of this track.", ConclusiveEvidencePayload);
        var payload = new Dictionary<string, object> { ["watchlistSource"] = "playlist" };

        Assert.False((bool)canMonitor!.Invoke(null,
            [item, payload, new HashSet<string>(StringComparer.OrdinalIgnoreCase)])!);
    }

    [Fact]
    public void MapStatusForUi_MapsSkippedToCompleted()
    {
        var mapStatusForUi = typeof(ActivitiesController).GetMethod(
            "MapStatusForUi",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(mapStatusForUi);

        var mapped = mapStatusForUi!.Invoke(null, ["skipped"]) as string;
        Assert.Equal("complete", mapped);
    }

    [Theory]
    [InlineData("completed", "complete")]
    [InlineData("complete", "complete")]
    [InlineData("finished", "complete")]
    [InlineData("download finished", "complete")]
    [InlineData("done", "complete")]
    [InlineData("success", "complete")]
    [InlineData("failed", "failed")]
    [InlineData("error", "failed")]
    [InlineData("canceled", "canceled")]
    [InlineData("cancelled", "canceled")]
    [InlineData("resolving", "queued")]
    [InlineData("inqueue", "queued")]
    [InlineData("downloading", "running")]
    public void MapStatusForUi_ReturnsCanonicalActivityStatus(string rawStatus, string expectedStatus)
    {
        var mapStatusForUi = typeof(ActivitiesController).GetMethod(
            "MapStatusForUi",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(mapStatusForUi);

        var mapped = mapStatusForUi!.Invoke(null, [rawStatus]) as string;
        Assert.Equal(expectedStatus, mapped);
    }

    [Fact]
    public void MapStatusForUi_KeepsRetryingActionable()
    {
        var mapStatusForUi = typeof(ActivitiesController).GetMethod(
            "MapStatusForUi",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(mapStatusForUi);

        var mapped = mapStatusForUi!.Invoke(null, ["retrying"]) as string;
        Assert.Equal("retrying", mapped);
    }

    [Fact]
    public void ActivitiesDownloadsTab_HandlesQueueRemovalEvents()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("connection.on('removedFromQueue'", source, StringComparison.Ordinal);
        Assert.Contains("connection.on('removedAllDownloads'", source, StringComparison.Ordinal);
        Assert.Contains("connection.on('removedFinishedDownloads'", source, StringComparison.Ordinal);
        Assert.Contains("connection.on('addedToQueue'", source, StringComparison.Ordinal);
        Assert.Contains("refreshQueueViewState", source, StringComparison.Ordinal);
        // The removedFromQueue handler must drop the card through removeVisibleQueueTasks. The
        // previously asserted isActiveQueueTask helper was dead code and no longer implemented this.
        var removedFromQueueHandler = source.IndexOf(
            "connection.on('removedFromQueue'",
            StringComparison.Ordinal);
        Assert.True(removedFromQueueHandler >= 0, "The removedFromQueue subscription is missing.");
        var removalCall = source.IndexOf(
            "removeVisibleQueueTasks(taskIds)",
            removedFromQueueHandler,
            StringComparison.Ordinal);
        Assert.True(removalCall >= 0, "The removedFromQueue handler must remove the visible queue tasks.");
        Assert.Contains("function removeVisibleQueueTasks(taskIds)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_RendersActionsFromBackendFlags()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("canPause: getQueueBoolFlag(item, 'canPause', 'CanPause')", source, StringComparison.Ordinal);
        Assert.Contains("const canCancel = task.canCancel === true", source, StringComparison.Ordinal);
        Assert.Contains("const canRetry = task.canRetry === true", source, StringComparison.Ordinal);
        Assert.DoesNotContain("clearVisibleQueueTasks(isCompletedQueueTask);", source, StringComparison.Ordinal);
        Assert.DoesNotContain("clearVisibleQueueTasks(isCanceledQueueTask);", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_ResetsProgressCacheWhenRetryResetsProgress()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("function resetQueueProgressCache(taskId)", source, StringComparison.Ordinal);
        Assert.Contains("resetQueueProgressCache(taskId);", source, StringComparison.Ordinal);
        Assert.Contains("resetQueueProgressCache(updatedId);", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_LyricsBadgesUseOnlyVersionedArtifactState()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("const lyricsBadges = resolveLyricsBadgesForQueueItem(item);", source, StringComparison.Ordinal);
        Assert.Contains("function getLyricsBadgesFromArtifacts(artifacts)", source, StringComparison.Ordinal);
        Assert.Contains("resolved.concat(downloaded)", source, StringComparison.Ordinal);
        Assert.Contains("incomingLyricsRevision >= (task.lyricsRevision || 0)", source, StringComparison.Ordinal);
        Assert.Contains("? incoming.lyricsBadges", source, StringComparison.Ordinal);
        Assert.DoesNotContain("getLyricsBadgesFromFiles", source, StringComparison.Ordinal);
        Assert.DoesNotContain("getLyricsBadgesFromPrefetch", source, StringComparison.Ordinal);
        Assert.DoesNotContain("prefetchLyricsType", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesHistorySidecar_ShowsFetchingAsActivityNotAColumn()
    {
        var historySource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/wwwroot/js/autotag-status.js"));
        var viewSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("task-activity", historySource, StringComparison.Ordinal);
        Assert.Contains("activityState", historySource, StringComparison.Ordinal);
        Assert.Contains("fetchingsidecars", historySource, StringComparison.Ordinal);
        Assert.Contains("findActiveSidecarKey", historySource, StringComparison.Ordinal);
        Assert.Contains("sortSidecarGroupByTimestamp", historySource, StringComparison.Ordinal);
        Assert.Contains("newestSidecarEntry", historySource, StringComparison.Ordinal);
        Assert.Contains("sidecarEntryTimestamp", historySource, StringComparison.Ordinal);
        Assert.Contains("String(inner.message || \"\")", historySource, StringComparison.Ordinal);
        Assert.DoesNotContain("parseSidecarFetchingKinds", historySource, StringComparison.Ordinal);
        Assert.DoesNotContain("formatSidecarFetchingActivity", historySource, StringComparison.Ordinal);
        Assert.Contains(".autotag-lyrics-list .task-activity", viewSource, StringComparison.Ordinal);
        Assert.Contains("var(--accent-blue)", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("lyrics-row-activity", historySource, StringComparison.Ordinal);
        Assert.DoesNotContain("lyrics-row-activity", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("<th scope=\"col\">Fetching</th>", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Fetching lyrics…", historySource, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoTagHistorySidecar_ShowsTitleArtistAndNeverANoLyricsBadge()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/wwwroot/js/autotag-status.js"));

        Assert.Contains("inner.sourceTitle", source, StringComparison.Ordinal);
        Assert.Contains("inner.sourceArtist", source, StringComparison.Ordinal);
        Assert.Contains("lyrics-row-title", source, StringComparison.Ordinal);
        Assert.Contains("lyrics-row-artist", source, StringComparison.Ordinal);
        Assert.Contains("lyricsBadges.map(lyricsBadgeMarkup)", source, StringComparison.Ordinal);
        Assert.Contains("const settled = sorted.filter((entry) => !isSidecarFetchingRecord(entry?.status?.status || {}));", source, StringComparison.Ordinal);
        Assert.Contains("const badgeSources = settled.length ? settled : [display];", source, StringComparison.Ordinal);
        Assert.Contains("message.startsWith(\"sidecars finished\")", source, StringComparison.Ordinal);
        Assert.Contains("!looksLikeAudio", source, StringComparison.Ordinal);
        Assert.DoesNotContain("function lyricsMissingMarkup", source, StringComparison.Ordinal);
        Assert.DoesNotContain("inner.sourceTitle || toFileName", source, StringComparison.Ordinal);
        Assert.DoesNotContain("badge-lyrics-unsynced\">No lyrics</span>", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesLyricsBadges_MatchLyricsSettingsLabels()
    {
        var historySource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/wwwroot/js/autotag-status.js"));
        var viewSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains(">Word Synced Lyrics</span>", historySource, StringComparison.Ordinal);
        Assert.Contains(">Word Synced Lyrics</span>", viewSource, StringComparison.Ordinal);
        Assert.Contains(">Enhanced lyrics</span>", historySource, StringComparison.Ordinal);
        Assert.Contains(">Enhanced lyrics</span>", viewSource, StringComparison.Ordinal);
        Assert.Contains(">Synced lyrics</span>", historySource, StringComparison.Ordinal);
        Assert.Contains(">Synced lyrics</span>", viewSource, StringComparison.Ordinal);
        Assert.Contains(">Unsynced lyrics</span>", historySource, StringComparison.Ordinal);
        Assert.DoesNotContain(">TTML lyrics</span>", historySource, StringComparison.Ordinal);
        Assert.DoesNotContain(">TTML lyrics</span>", viewSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_DerivesAnimatedArtworkBadgeFromGeneratedSidecars()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("const artworkBadges = resolveArtworkBadgesForQueueItem(item);", source, StringComparison.Ordinal);
        Assert.Contains("function resolveArtworkBadgesForQueueItem(item)", source, StringComparison.Ordinal);
        Assert.Contains("artworkKind === 'album-animated'", source, StringComparison.Ordinal);
        Assert.Contains("function isAlbumAnimatedArtworkPath(path)", source, StringComparison.Ordinal);
        Assert.Contains("stem === 'cover'", source, StringComparison.Ordinal);
        Assert.Contains("stem === 'cover_tall'", source, StringComparison.Ordinal);
        Assert.DoesNotContain("stem === 'folder'", source, StringComparison.Ordinal);
        Assert.DoesNotContain("return path.endsWith('.mp4')", source, StringComparison.Ordinal);
        Assert.Contains("Animated Artwork", source, StringComparison.Ordinal);
        Assert.Contains("badge-artwork-animated", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_RendersSidecarPrefetchDownloadInfo()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("connection.on('downloadInfo'", source, StringComparison.Ordinal);
        Assert.Contains("state !== 'post' && state !== 'fetchingsidecars'", source, StringComparison.Ordinal);
        Assert.Contains("setTaskActivity(taskId, message);", source, StringComparison.Ordinal);
        var realtimeIndex = source.IndexOf("const realtime = queueActivityByTask[task.taskId];", StringComparison.Ordinal);
        var prefetchIndex = source.IndexOf("const prefetchText = getPrefetchActivityText(task.taskId);", StringComparison.Ordinal);
        Assert.True(realtimeIndex >= 0, "Realtime queue activity lookup is missing.");
        Assert.True(prefetchIndex >= 0, "Prefetch queue activity lookup is missing.");
        Assert.True(realtimeIndex < prefetchIndex, "Realtime sidecar messages must render before generic prefetch status.");
    }

    [Fact]
    public void AutoTag_ProtectsExistingAlbumFromLossyPlatformMatches()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

        Assert.Contains("ApplyAlbumLossyOverwriteGuard(effectiveTagSettings, sourceTrack, file.Tag.Album);", source, StringComparison.Ordinal);
        Assert.Contains("sourceTrack.Album = currentAlbum;", source, StringComparison.Ordinal);
        Assert.Contains("effectiveTagSettings.Album = false;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ResumeEndpoints_DoNotAwaitQueueProcessorLifetime()
    {
        // Regression: ResumeTask/ResumeAll awaited EnsureQueueProcessorRunningAsync, which
        // awaits the workers' whole lifetime when the processor is stopped — the response
        // stayed open until the resumed downloads drained (11.6s observed live) and the
        // row sat Paused behind a disabled button. The endpoints must start the processor
        // in the background instead; the background service keeps the awaiting form.
        var controllerSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));
        var appSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Shared/DeezSpoTagApp.cs"));
        var extensionsSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Shared/DeezSpoTagServiceExtensions.cs"));

        Assert.DoesNotContain("await GetDeezSpoTagApp().EnsureQueueProcessorRunningAsync()", controllerSource, StringComparison.Ordinal);
        Assert.Equal(1, controllerSource.Split("EnsureQueueProcessorRunningInBackground()").Length - 1);
        Assert.Contains("GetDeezSpoTagApp().ResumePausedAndCanceledAsync()", controllerSource, StringComparison.Ordinal);
        Assert.Contains("public void EnsureQueueProcessorRunningInBackground()", appSource, StringComparison.Ordinal);
        Assert.Contains("public async Task ResumePausedAndCanceledAsync()", appSource, StringComparison.Ordinal);
        Assert.Contains("_cancellationRegistry.ClearUserCanceled(queueUuid)", appSource, StringComparison.Ordinal);
        Assert.Contains("await _deezSpoTagApp.EnsureQueueProcessorRunningAsync()", extensionsSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadEngines_UseCanonicalRunningStartEvent()
    {
        var queueHelperSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Queue/QueueHelperUtils.cs"));
        var deezerSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Deezer/DeezerEngineProcessor.cs"));
        var qobuzSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"));
        var appleSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Apple/AppleEngineProcessor.cs"));
        var sharedSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Shared/EngineAudioPostDownloadHelper.cs"));

        Assert.Contains("SendRunningStartedAsync", queueHelperSource, StringComparison.Ordinal);
        Assert.Contains("status = \"running\"", queueHelperSource, StringComparison.Ordinal);
        Assert.Contains("progress = 0", queueHelperSource, StringComparison.Ordinal);
        Assert.Contains("QueueHelperUtils.SendRunningStartedAsync", deezerSource, StringComparison.Ordinal);
        Assert.Contains("QueueHelperUtils.SendRunningStartedAsync", qobuzSource, StringComparison.Ordinal);
        Assert.Contains("QueueHelperUtils.SendRunningStartedAsync", appleSource, StringComparison.Ordinal);
        Assert.Contains("QueueHelperUtils.SendRunningStartedAsync", sharedSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDeleteFailed_EmitsRemovedFromQueue()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));

        Assert.Contains("_deezspotagListener.SendRemovedFromQueue(request.Uuid);", source, StringComparison.Ordinal);
        Assert.Contains("MarkActivitiesClearedByUuidAsync(request.Uuid", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteFailed_DeletesBeforeHidingAndReportsFailureWhenNothingRemoved()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));

        var deleteFailed = ExtractMethodSource(source, "DeleteFailed");
        var deleteIndex = deleteFailed.IndexOf("DeleteClearableByUuidAsync", StringComparison.Ordinal);
        var hideIndex = deleteFailed.IndexOf("MarkActivitiesClearedByUuidAsync", StringComparison.Ordinal);

        Assert.True(deleteIndex >= 0, "DeleteFailed must delete the queue row.");
        Assert.True(hideIndex >= 0, "DeleteFailed must still clear the activities marker.");
        Assert.True(
            deleteIndex < hideIndex,
            "DeleteFailed must delete the row before hiding it, otherwise a refused delete leaves an invisible orphan.");

        // A refused delete has to surface as a failure instead of a success the UI trusts.
        Assert.Contains("if (deleted == 0)", deleteFailed, StringComparison.Ordinal);
        Assert.Contains("Conflict(", deleteFailed, StringComparison.Ordinal);
        var conflictIndex = deleteFailed.IndexOf("Conflict(", StringComparison.Ordinal);
        Assert.True(
            conflictIndex < hideIndex,
            "DeleteFailed must return the conflict before hiding the row.");
    }

    [Fact]
    public void QueueClearRoutes_ClearRemovedWatchlistQueueOwnership()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));

        Assert.Contains("ClearWatchlistQueueStateForRemovedQueueItemsAsync", source, StringComparison.Ordinal);
        Assert.Contains("ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync", source, StringComparison.Ordinal);

        var clearByStatuses = ExtractMethodSource(source, "ClearByStatusesAsync");
        Assert.Contains("GetTasksAsync", clearByStatuses, StringComparison.Ordinal);

        var deleteFailed = ExtractMethodSource(source, "DeleteFailed");
        var deleteIndex = deleteFailed.IndexOf("DeleteClearableByUuidAsync", StringComparison.Ordinal);
        var watchlistClearIndex = deleteFailed.IndexOf("ClearWatchlistQueueStateForRemovedQueueItemsAsync", StringComparison.Ordinal);
        Assert.True(deleteIndex >= 0 && watchlistClearIndex > deleteIndex,
            "DeleteFailed must clear Watchlist ownership only after the queue row was actually removed.");

        var clearAll = ExtractMethodSource(source, "ClearAll");
        Assert.Contains("ClearWatchlistQueueStateForRemovedQueueItemsAsync", clearAll, StringComparison.Ordinal);

        // If the direct Watchlist update fails after the queue rows are gone, the
        // route must run the same recovery reconciliation used at startup instead
        // of leaving stale failed ownership behind.
        var clearStart = source.IndexOf("private async Task ClearWatchlistQueueStateForRemovedQueueItemsAsync(", StringComparison.Ordinal);
        Assert.True(clearStart >= 0, "ClearWatchlistQueueStateForRemovedQueueItemsAsync was not found.");
        var clearEnd = source.IndexOf("private async Task<(int Canceled, int Failed)> CancelActivityItemsAsync(", clearStart, StringComparison.Ordinal);
        Assert.True(clearEnd > clearStart);
        var clearWatchlist = source[clearStart..clearEnd];
        Assert.Contains("RecoverInvalidPendingWatchClaimsAsync", clearWatchlist, StringComparison.Ordinal);
    }

    [Fact]
    public void BulkClear_ReallyDeletesRowsInsteadOfHidingThem()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));

        var clearByStatuses = ExtractMethodSource(source, "ClearByStatusesAsync");
        Assert.Contains("DeleteStatusesForClearAsync", clearByStatuses, StringComparison.Ordinal);
        Assert.DoesNotContain("MarkActivitiesClearedByStatusesAsync", clearByStatuses, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteClearableByStatusesAsync", clearByStatuses, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden until", clearByStatuses, StringComparison.Ordinal);

        var clearAll = ExtractMethodSource(source, "ClearAll");
        Assert.Contains("DeleteAllTerminalAsync", clearAll, StringComparison.Ordinal);
        Assert.DoesNotContain("MarkTerminalActivitiesClearedAsync", clearAll, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteClearableAllAsync", clearAll, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden until", clearAll, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshBanner_ShowsAllDownloadCountsWithServicesAndFailures()
    {
        var controllerSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));
        Assert.Contains("failed = refreshStatus.Failed", controllerSource, StringComparison.Ordinal);
        Assert.Contains("services = refreshStatus.Services", controllerSource, StringComparison.Ordinal);

        var viewSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        Assert.Contains("refreshStatus.failed", viewSource, StringComparison.Ordinal);
        Assert.Contains("waiting to retry", viewSource, StringComparison.Ordinal);
        Assert.Contains("services.join", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Target library refresh running", viewSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PauseTask_DelegatesToDownloadAppPauseSoRetryScheduleIsCleared()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Controllers/ActivitiesController.cs"));

        var pauseTask = ExtractMethodSource(source, "PauseTask");

        // A queued or retrying item must go through the app so the retry schedule is cleared and the
        // user-pause intent is recorded; a raw status write lets the processor overwrite the pause.
        Assert.Contains("PauseDownloadAsync(request.Uuid)", pauseTask, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateStatusAsync(request.Uuid, PausedStatus", pauseTask, StringComparison.Ordinal);
    }

    private static string ExtractMethodSource(string source, string methodName)
    {
        var signatureIndex = source.IndexOf("Task<IActionResult> " + methodName + "(", StringComparison.Ordinal);
        Assert.True(signatureIndex >= 0, $"{methodName} was not found.");
        var bodyStart = source.IndexOf('{', signatureIndex);
        Assert.True(bodyStart >= 0, $"{methodName} has no body.");

        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source[bodyStart..(index + 1)];
                }
            }
        }

        Assert.Fail($"{methodName} has an unterminated body.");
        return string.Empty;
    }

    [Fact]
    public void DownloadClient_DoesNotOwnQueueRealtimeConnectionOrQueueUi()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/wwwroot/js/download-client.js"));
        var layoutSource = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Shared/_Layout.cshtml"));

        Assert.Contains("DeezSpoTag.DownloadClient", source, StringComparison.Ordinal);
        Assert.Contains("globalThis.DeezSpoTagDownload = DeezSpoTag.DownloadClient", source, StringComparison.Ordinal);
        Assert.Contains("addToQueue(url", source, StringComparison.Ordinal);
        Assert.Contains("addMultipleToQueue(urls", source, StringComparison.Ordinal);
        Assert.Contains("ensureDestinationSelects()", source, StringComparison.Ordinal);
        Assert.Contains("getDestinationFolderId(requireSelection", source, StringComparison.Ordinal);
        Assert.Contains("~/js/download-client.js", layoutSource, StringComparison.Ordinal);
        Assert.DoesNotContain("~/js/download.js", layoutSource, StringComparison.Ordinal);
        Assert.DoesNotContain("/deezerQueueHub", source, StringComparison.Ordinal);
        Assert.DoesNotContain("connection.on(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("cancelDownload(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("retryDownload(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("download-queue", source, StringComparison.Ordinal);
        Assert.DoesNotContain("queue-list", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesHistoryAndLogsTabs_AreDirectChildrenOfTabContent()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));
        var htmlStart = source.IndexOf("<div class=\"container-fluid activities-container\">", StringComparison.Ordinal);
        var htmlEnd = source.IndexOf("@section Scripts", StringComparison.Ordinal);
        Assert.True(htmlStart >= 0 && htmlEnd > htmlStart, "Activities markup bounds are missing.");
        var html = source[htmlStart..htmlEnd];

        Assert.Equal("activitiesTabsContent", FindParentDivId(html, "history-content"));
        Assert.Equal("activitiesTabsContent", FindParentDivId(html, "logs-content"));
        Assert.Equal("activitiesTabsContent", FindParentDivId(html, "media-operations-content"));
    }

    private static string? FindParentDivId(string html, string childId)
    {
        var stack = new Stack<string?>();
        var index = 0;
        while (index < html.Length)
        {
            var nextOpen = html.IndexOf("<div", index, StringComparison.OrdinalIgnoreCase);
            var nextClose = html.IndexOf("</div>", index, StringComparison.OrdinalIgnoreCase);
            if (nextOpen < 0 && nextClose < 0)
            {
                break;
            }

            if (nextOpen >= 0 && (nextClose < 0 || nextOpen < nextClose))
            {
                var tagEnd = html.IndexOf('>', nextOpen);
                if (tagEnd < 0)
                {
                    break;
                }

                var tag = html[nextOpen..tagEnd];
                var id = ReadHtmlAttribute(tag, "id");
                stack.Push(id);
                if (string.Equals(id, childId, StringComparison.Ordinal))
                {
                    foreach (var parentId in stack)
                    {
                        if (!string.Equals(parentId, childId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(parentId))
                        {
                            return parentId;
                        }
                    }

                    return null;
                }

                index = tagEnd + 1;
                continue;
            }

            if (stack.Count > 0)
            {
                stack.Pop();
            }

            index = nextClose + 6;
        }

        return null;
    }

    private static string? ReadHtmlAttribute(string tag, string name)
    {
        var needle = $" {name}=\"";
        var start = tag.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += needle.Length;
        var end = tag.IndexOf('"', start);
        return end < 0 ? null : tag[start..end];
    }

    [Fact]
    public void ActivitiesDownloadsTab_OwnsQueueRealtimeConnection()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains(".withUrl('/deezerQueueHub')", source, StringComparison.Ordinal);
        Assert.Contains("connection.on('updateQueue'", source, StringComparison.Ordinal);
        Assert.Contains("connection.on('downloadProgress'", source, StringComparison.Ordinal);
        Assert.Contains("connection.on('startDownload'", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DeezSpoTagDownload?.connection", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DeezSpoTag?.Download?.connection", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_AllowsCancelDuringRetrying()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("allowDuringRetry === true", source, StringComparison.Ordinal);
        Assert.Contains("statusForUi === 'retrying'", source, StringComparison.Ordinal);
        Assert.Contains("beginTaskAction(taskId, { allowDuringRetry: true })", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivitiesDownloadsTab_UnavailableRowsKeepRetryDeleteAndMonitorActions()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Activities/Index.cshtml"));

        Assert.Contains("statusForUi === 'unavailable'", source, StringComparison.Ordinal);
        Assert.Contains("const retryButton = canRetry", source, StringComparison.Ordinal);
        Assert.Contains("const monitorUnavailableButton = canMonitorUnavailable", source, StringComparison.Ordinal);
        Assert.Contains("const deleteUnavailableButton = canDelete && statusForUi === 'unavailable'", source, StringComparison.Ordinal);
        Assert.Contains("${retryButton}${monitorUnavailableButton}${deleteFailedButton}${deleteUnavailableButton}", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PauseQueuedAsync_CoversAllPendingActiveStatuses()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Queue/DownloadQueueRepository.cs"));

        Assert.Contains("lower(status) IN ('queued', 'inqueue', 'resolving', 'retrying', 'retry_waiting')", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovedAllDownloadsEvent_AlwaysSendsPayload()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Shared/Models/IDeezSpoTagListener.cs"));

        Assert.Contains("Send(\"removedAllDownloads\", new { currentItem });", source, StringComparison.Ordinal);
    }
}
