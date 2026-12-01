using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Behavioral regressions for the single queue-outcome presenter owned by DownloadClient.
/// Every queue entry point supplies structured results; this suite executes the real scripts
/// and asserts the exact message, count, severity, action and single-confirmation behavior.
/// </summary>
public sealed class QueueNotificationContractTest
{
    private static readonly string RepoRoot = ResolveRepoRoot();

    [Fact]
    public async System.Threading.Tasks.Task Contract_ProducesSharedWordingCountsSeverityAndAction()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            const show=(raw,options={})=>{notifications.length=0;const summary=client.presentQueueResults([raw],options);return {summary,toast:notifications[0]};};
            const view={label:'View',href:'/Activities?tab=downloads-content'};

            let result=show({queued:['a','b','c']});
            assert.equal(result.toast.message,'Added 3 items to the queue.');
            assert.equal(result.toast.type,'success');
            assert.equal(result.toast.action.label,view.label);
            assert.equal(result.toast.action.href,view.href);

            result=show({queued:['a']});
            assert.equal(result.toast.message,'Added 1 item to the queue.');

            result=show({queued:['a','b','c'],skipped:2});
            assert.equal(result.toast.message,'Added 3 items to the queue. 2 skipped.');
            assert.equal(result.toast.type,'warning');

            result=show({alreadyQueued:true,message:'Item already queued'});
            assert.equal(result.toast.message,'Item already queued.');
            assert.equal(result.toast.type,'warning');
            assert.equal(result.summary.failed,0,'already queued is never a failure');

            result=show({deferred:true,deferredCount:2});
            assert.equal(result.toast.type,'warning');
            assert.match(result.toast.message,/Status pending for 2 download request\(s\)/);
            assert(!/Added .* to the queue|started/i.test(result.toast.message));

            result=show({success:false,errorMessage:'HTTP 500'});
            assert.equal(result.toast.type,'error');
            assert(!result.toast.action,'a rejection does not carry a View Downloads action');

            result=show({queued:['a'],skipped:1,failed:1});
            assert.equal(result.toast.type,'error');
            assert.match(result.toast.message,/Added 1 item to the queue\. 1 skipped\. 1 failed\./);
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Contract_RequiresQueueIdsAndCountsPersistedItems()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            const show=(raw)=>{notifications.length=0;const s=client.presentQueueResults([raw]);return {s,toast:notifications[0]};};

            // One request expanding into several persisted entries (multi-quality) counts every entry.
            let result=show({success:true,queued:['id-1','id-2','id-3','id-4']});
            assert.equal(result.s.queuedCount,4);
            assert.equal(result.toast.message,'Added 4 items to the queue.');

            // HTTP success without queue IDs is not an admission.
            result=show({success:true,queued:[]});
            assert.equal(result.s.queuedCount,0);
            assert.equal(result.toast.type,'error');
            assert(!/Added|started/i.test(result.toast.message));

            // Persisted IDs count as admitted entries, while an explicit pending count describes
            // separate requests and must not disappear from the message.
            result=show({success:true,deferred:true,deferredCount:1,downloadIds:['saved-id']});
            assert.equal(result.s.queuedCount,1);
            assert.equal(result.s.pending,1);
            assert.equal(result.toast.type,'warning');
            assert.match(result.toast.message,/Added 1 item to the queue\. Status pending for 1 download request\(s\)/);

            // A skipped item is counted once and never classified as failed.
            result=show({skipped:true,reasonCodes:['queue_duplicate'],message:'already in queue'});
            assert.equal(result.s.skipped,1);
            assert.equal(result.s.failed,0);
            assert.equal(result.toast.type,'warning');
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Contract_PreservesAppleModesSilentAndSingleConfirmation()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            client.logDownloadEvent=()=>{};client.clearPendingDownload=()=>{};client.removePendingQueueItem=()=>{};
            const apple={engine:'apple',linkType:'apple',sourceService:'apple'};

            client.appleNotifications.mode='off';
            notifications.length=0;
            client.presentQueueResults([{queued:['a']}],apple);
            assert.equal(notifications.length,0,'off mode shows nothing');

            client.appleNotifications.mode='detailed';
            notifications.length=0;
            client.presentQueueResults([{queued:['a']}],apple);
            assert.equal(notifications.length,1,'detailed mode shows one shared confirmation');
            assert.equal(notifications[0].message,'Added 1 item to the queue.');
            assert.equal(notifications[0].action.href,'/Activities?tab=downloads-content');

            client.appleNotifications.mode='merged';
            client.appleNotifications.pendingResults=[];client.appleNotifications.timer=null;
            notifications.length=0;
            client.presentQueueResults([{queued:['a','b']}],apple);
            client.presentQueueResults([{skipped:1}],apple);
            assert.equal(notifications.length,0,'merged mode defers until the debounce');
            client.flushAppleNotificationSummary();
            assert.equal(notifications.length,1,'merged mode aggregates into one message');
            assert.match(notifications[0].message,/Added 2 items to the queue\. 1 skipped\./);

            notifications.length=0;
            client.presentQueueResults([{queued:['a']}],{silent:true,bypassAppleGate:true});
            assert.equal(notifications.length,0,'silent submissions never notify');

            // Recovery adapter routes explicit counts through the same contract.
            notifications.length=0;
            const recovery=client.presentRecoveryCount(3);
            assert.equal(recovery.queuedCount,3);
            assert.equal(notifications.length,1);
            assert.equal(notifications[0].message,'Added 3 items to the queue.');
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Tracklist_PodcastDeferredResponseIsNeverCountedAsQueued()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Tracklist/Index.cshtml','utf8');
            const helperStart=source.indexOf('function presentTracklistQueueResults(');assert(helperStart>=0);
            const helper=source.slice(helperStart,source.indexOf('\n}',helperStart)+2);
            const start=source.indexOf('async function downloadEpisodeTracks(',helperStart);assert(start>=0);
            const fn=source.slice(start,source.indexOf('\n}',start)+2);
            const notifications=[];
            const context={console,URL,setTimeout,clearTimeout,document:{addEventListener(){}},
                stereoDestinationSelect:null,getStereoDestinationFolderId:()=>17,
                getTracklistDownloadActionButton:()=>null,buildCsrfFetchOptions:(options)=>options,
                showTracklistToast:()=>{},window:null};
            context.globalThis=context;context.window=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            client.addPendingQueueItem=()=>{};client.removePendingQueueItem=()=>{};
            client.logDownloadEvent=()=>{};
            client.addToQueue=async()=>({deferred:true,deferredCount:1});
            vm.runInContext(helper,context);
            vm.runInContext(fn,context);
            (async()=>{
              await context.downloadEpisodeTracks([{dataset:{trackId:'123',trackTitle:'Episode'}}],null);
              assert.equal(notifications.length,1,'one shared confirmation for the podcast submission');
              assert.equal(notifications[0].type,'warning');
              assert.match(notifications[0].message,/Status pending for 1 download request\(s\)/);
              assert(!/Queued|Added .*to the queue|started/i.test(notifications[0].message));
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Library_AlbumDownloadUsesSharedPresenterOnly()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('async function queueAlbumDownloads(');assert(start>=0);
            const fn=source.slice(start,source.indexOf('\nfunction collectAlbumQueueIntents(',start));
            const notifications=[];
            const context={console,URL,setTimeout,clearTimeout,document:{addEventListener(){},getElementById:()=>({value:'17'})},
                showToast:()=>{},collectAlbumQueueIntents:()=>({intents:[{}],linkedTrackCount:1}),
                requestAlbumQueueIntents:async()=>({queued:['a','b','c']})};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            context.DeezSpoTagDownload=client;
            vm.runInContext(fn,context);
            (async()=>{
              await context.queueAlbumDownloads([{title:'Track'}]);
              assert.equal(notifications.length,1,'the shared presenter is the only confirmation');
              assert.equal(notifications[0].message,'Added 3 items to the queue.');
              assert.equal(notifications[0].type,'success');
              assert.equal(notifications[0].action.href,'/Activities?tab=downloads-content');
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Artist_QueueResultUsesSharedPresenterInsteadOfAModal()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Artist/Index.cshtml','utf8');
            const start=source.indexOf('async function downloadUsingApi(');assert(start>=0);
            const fn=source.slice(start,source.indexOf('\nfunction isAppleMusicVideoUrl(',start));
            const notifications=[],alerts=[];
            const context={console,URL,setTimeout,clearTimeout,document:{addEventListener(){},querySelector:()=>null},
                fetch:async()=>({ok:true,json:async()=>({queued:['a','b']})}),window:null};
            context.globalThis=context;context.window=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            client.getDestinationFolderId=()=>17;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action}),
                alert:(message)=>alerts.push(message)}};
            context.DeezSpoTagDownload=client;
            vm.runInContext(fn,context);
            (async()=>{
              await context.downloadUsingApi('https://www.qobuz.com/track/example',{});
              assert.equal(alerts.length,0,'queue results no longer use the modal');
              assert.equal(notifications.length,1);
              assert.equal(notifications[0].message,'Added 2 items to the queue.');
              assert.equal(notifications[0].type,'success');
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Soulseek_SingleBatchAndSidecarOnlyUseSharedClassification()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/wwwroot/js/soulseek.js','utf8');
            const start=source.indexOf('function presentSoulseekQueueResults(');assert(start>=0);
            const fn=source.slice(start,source.indexOf('async function queueCandidate(',start));
            const notifications=[];
            const context={console,URL,setTimeout,clearTimeout,document:{addEventListener(){}},global:null};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            context.global={DeezSpoTagDownload:client};
            vm.runInContext(fn,context);
            const submit=(response,results)=>{notifications.length=0;context.presentSoulseekQueueResults(context.soulseekBatchOutcomes(response,results));return notifications[0];};

            let toast=submit({queued:1,skipped:0,failed:0},[
                {status:'queued',remotePath:'folder/a.flac',queueUuids:['uuid-1']}]);
            assert.equal(toast.message,'Added 1 item to the queue.');assert.equal(toast.type,'success');

            toast=submit({queued:2,skipped:1,failed:0},[
                {status:'queued',remotePath:'a.flac',queueUuids:['uuid-1']},
                {status:'queued',remotePath:'b.flac',queueUuids:['uuid-2']},
                {status:'skipped',message:'already in queue',reasonCodes:['queue_duplicate']}]);
            assert.match(toast.message,/^Added 2 items to the queue\. 1 skipped\./);assert.equal(toast.type,'warning');

            // A status flag without returned UUIDs is not an admission; no id is manufactured.
            toast=submit({queued:1},[{status:'queued',remotePath:'folder/a.flac'}]);
            assert.match(toast.message,/Status pending for 1 download request\(s\)/);
            assert(!/Added .*to the queue/.test(toast.message));

            toast=submit({queued:0,skipped:0,failed:0},[]);
            assert.match(toast.message,/^1 skipped\./,'a sidecar-only selection admits no audio item');
            assert(!/Added .*to the queue|queued ·/.test(toast.message));

            toast=submit({queued:0,skipped:0,failed:1},[{status:'failed',message:'peer browse failed'}]);
            assert.equal(toast.type,'error');
            assert.match(toast.message,/peer browse failed/,'rejection detail is preserved');
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Contract_RejectsNonIdValuesAndKeepsExplicitPending()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            const show=(raw)=>{notifications.length=0;const s=client.presentQueueResults([raw]);return {s,toast:notifications[0]};};

            let result=show({queued:false});
            assert.equal(result.s.queuedCount,0,'a boolean is never a queue id');
            assert.equal(result.toast.type,'error');
            result=show({queued:[true,{},null,'   ',42]});
            assert.equal(result.s.queuedCount,1,'only the real identifier counts');

            result=show({queued:['a'],deferredCount:2});
            assert.equal(result.s.queuedCount,1);
            assert.equal(result.s.pending,2,'pending requests survive alongside queue ids');
            assert.equal(result.toast.type,'warning');
            assert.match(result.toast.message,/Added 1 item to the queue\. Status pending for 2 download request\(s\)/);

            result=show({queued:['a'],deferred:true});
            assert.equal(result.s.pending,0,'a bare legacy flag is still superseded by persisted ids');
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Contract_ReasonOnlyDuplicateIsSkippedOnceWithItsExplanation()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            const show=(raw)=>{notifications.length=0;const s=client.presentQueueResults([raw]);return {s,toast:notifications[0]};};

            let result=show({reasonCodes:['queue_duplicate'],message:'already in queue'});
            assert.equal(result.s.skipped,1);
            assert.equal(result.s.failed,0,'a reason-only duplicate is not also a failure');
            assert.equal(result.toast.type,'warning');
            assert.match(result.toast.message,/1 skipped\./);
            assert.match(result.toast.message,/already in the download queue|already in queue/i);

            result=show({queued:['a','b','c'],skipped:2,reasonCodes:['library_duplicate']});
            assert.match(result.toast.message,/Added 3 items to the queue\. 2 skipped\./);
            assert.match(result.toast.message,/already exists in your library/i);
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task Callers_SupplySourceContextAndStructuredSkipOutcomes()
    {
        var tracklist = Read("DeezSpoTag.Web/Views/Tracklist/Index.cshtml");
        var library = Read("DeezSpoTag.Web/wwwroot/js/library.js");
        var artist = Read("DeezSpoTag.Web/Views/Artist/Index.cshtml");
        var soulseek = Read("DeezSpoTag.Web/wwwroot/js/soulseek.js");
        Assert.Contains("sourceService: context.sourceService || context.engine", tracklist, StringComparison.Ordinal);
        Assert.Contains("engine: source,\n        sourceService: source,", library, StringComparison.Ordinal);
        Assert.Contains("engine: queueSource,", artist, StringComparison.Ordinal);
        Assert.Contains("engine: 'soulseek',", soulseek, StringComparison.Ordinal);

        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};
            const apple={engine:'apple',sourceService:'apple',linkType:'apple'};

            client.appleNotifications.mode='off';
            client.presentQueueResults([{queued:['a']}],apple);
            assert.equal(notifications.length,0,'off mode honored when callers supply source context');

            client.appleNotifications.mode='detailed';
            client.presentQueueResults([{queued:['a']}],apple);
            assert.equal(notifications.length,1);
            assert.equal(notifications[0].message,'Added 1 item to the queue.');

            // Skip/error notifications reach merged mode as structured outcomes, not message text.
            client.appleNotifications.mode='merged';
            client.appleNotifications.pendingResults=[];client.appleNotifications.timer=null;
            notifications.length=0;
            const notifier=client.createQueueNotifier({metadata:{sourceService:'apple'}},'https://music.apple.com/track/x');
            notifier.notify('Not queued: this item is already in your library.','warning',{},{
                skipped:1,reasonCodes:['library_duplicate'],
                skipDetail:'Not queued: this item is already in your library.'});
            assert.equal(notifications.length,0);
            client.flushAppleNotificationSummary();
            assert.equal(notifications.length,1);
            assert.match(notifications[0].message,/1 skipped/);
            assert.match(notifications[0].message,/Not queued: this item is already in your library\./i);
            """;
        await RunAsync(script);
    }

    [Fact]
    public void EntryPoints_NoLongerMaintainCompetingQueueSummaryBuilders()
    {
        var tracklist = Read("DeezSpoTag.Web/Views/Tracklist/Index.cshtml");
        var library = Read("DeezSpoTag.Web/wwwroot/js/library.js");
        var artist = Read("DeezSpoTag.Web/Views/Artist/Index.cshtml");
        var soulseek = Read("DeezSpoTag.Web/wwwroot/js/soulseek.js");
        var login = Read("DeezSpoTag.Web/Views/Login/Index.cshtml");
        var client = Read("DeezSpoTag.Web/wwwroot/js/download-client.js");

        Assert.DoesNotContain("Successfully added ${results.queuedItems}", client, StringComparison.Ordinal);
        Assert.DoesNotContain("buildAlbumQueueSummary", library, StringComparison.Ordinal);
        Assert.DoesNotContain("Queued ${queuedCount}", library, StringComparison.Ordinal);
        Assert.DoesNotContain("Queued ${queued} item(s).", artist, StringComparison.Ordinal);
        Assert.DoesNotContain("for background intent resolution.", artist, StringComparison.Ordinal);
        Assert.DoesNotContain("${outcome.queued} queued ·", soulseek, StringComparison.Ordinal);
        Assert.DoesNotContain("batchOutcome", soulseek, StringComparison.Ordinal);
        Assert.DoesNotContain("${result.releasedFailedItems} failed downloads queued.", login, StringComparison.Ordinal);
        Assert.DoesNotContain("Queued ${success} episode(s)", tracklist, StringComparison.Ordinal);
        Assert.DoesNotContain("Added ${queuedItemCount || successCount}", tracklist, StringComparison.Ordinal);
        Assert.DoesNotContain("All ${alreadyQueuedCount} track(s) were already queued.", tracklist, StringComparison.Ordinal);

        Assert.Contains("presentTracklistQueueResults(downloader, outcomes, queueContext)", tracklist, StringComparison.Ordinal);
        Assert.Contains("presenter.call(globalThis.DeezSpoTagDownload, [outcome], {", library, StringComparison.Ordinal);
        Assert.Contains("presenter.call(window.DeezSpoTagDownload, [result && typeof result === 'object' ? result : {}], {", artist, StringComparison.Ordinal);
        Assert.Contains("presentRecoveryCount", login, StringComparison.Ordinal);
    }

    [Fact]
    public async System.Threading.Tasks.Task UntrustedErrorText_IsPlainTextThroughTheRealNotificationPath()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notifications.push({message,type:options?.type,action:options?.action})}};

            // Exercise the real site toast renderer with a fake DOM that records textContent.
            const site=fs.readFileSync('DeezSpoTag.Web/wwwroot/js/site.js','utf8');
            const methodStart=site.indexOf('    showNotification(message, type =');assert(methodStart>=0);
            const methodEnd=site.indexOf('\n    },',methodStart);assert(methodEnd>methodStart);
            const methodSource=site.slice(methodStart,methodEnd+6);
            const nodes=[];
            const makeNode=()=>{const node={textContent:'',innerHTML:'',style:{},classList:{add(){},remove(){}},dataset:{},children:[],
                appendChild(child){this.children.push(child);return child;},replaceChildren(...children){this.children=children;},
                setAttribute(){},addEventListener(){},remove(){}};nodes.push(node);return node;};
            const dom={document:{createElement:makeNode,body:{appendChild(){}}},console,setTimeout:()=>0,clearTimeout(){}};
            vm.createContext(dom);
            const renderer=vm.runInContext('({'+methodSource+'})',dom);
            renderer.notifications={shownSummaries:new Set(),active:[]};
            renderer.normalizeToastSummary=()=>null;
            renderer.calculateNotificationPosition=()=>0;
            renderer.sanitizeActionHref=(href)=>href;
            renderer.normalizeNotificationActionHref=(action)=>action?.href;
            renderer.scheduleNotificationDismissal=()=>0;

            const payloads=[
                ['HTTP 500 <scr<script>ipt>alert(1)</script> bad','HTTP 500'],
                ['<img src=x onerror=alert(1)>','<img src=x onerror=alert(1)>'],
                ['&lt;script&gt;alert(1)&lt;/script&gt;','&lt;script&gt;'],
                ['R&B','R&B']
            ];
            for(const [raw,expected] of payloads){
                notifications.length=0;nodes.length=0;
                const outcome=client.normalizeQueueOutcome({failed:1,message:raw});
                const presentation=client.composeQueueOutcome(outcome);
                assert.equal(presentation.type,'error','pure rejection stays an error');
                assert.equal(presentation.action,false,'pure rejection has no View action');
                assert(presentation.message.includes(expected),'plain text detail is preserved: '+presentation.message);
                assert.equal(JSON.stringify(outcome.failures),JSON.stringify([raw.trim()]),'no regex tag stripping in normalized failures');

                client.presentQueueResults([{failed:1,message:raw}]);
                const toast=notifications[0];assert(toast,'the real notification path produced a toast');
                assert.equal(toast.type,'error');assert.equal(toast.action,undefined);
                renderer.showNotification(toast.message,toast.type,{});
                const messageNode=nodes.find(node=>node.textContent===toast.message);
                assert(messageNode,'the toast message was rendered as a text node');
                assert.equal(messageNode.innerHTML,'','no executable markup was created');
                for(const node of nodes){
                    assert(!node.innerHTML.includes('<script'),'no script node');
                    assert(!node.innerHTML.includes('onerror'),'no event-handler markup');
                }
            }

            // Mixed aggregation keeps counts, severity, skip detail and action intact.
            notifications.length=0;
            const summary=client.presentQueueResults([{queued:['a','b'],skipped:1,skipDetail:'R&B already queued',failed:1,message:'<b>bad</b>'}]);
            const mixed=notifications[0];
            assert.equal(summary.queuedCount,2);assert.equal(summary.skipped,1);assert.equal(summary.failed,1);
            assert.equal(mixed.type,'error','a confirmed failure dominates the mixed outcome');
            assert.match(mixed.message,/Added 2 items to the queue\. 1 skipped\./);
            assert(mixed.message.includes('R&B already queued'));
            assert(JSON.stringify(summary.failures).includes('<b>bad</b>'),'raw plain-text failure detail is retained');
            assert.equal(mixed.action.label,'View');
            assert.equal(mixed.action.href,'/Activities?tab=downloads-content');
            """;
        await RunAsync(script);
    }

    [Theory]
    [InlineData("merged-details")]
    [InlineData("batch-pending")]
    [InlineData("batch-no-ids")]
    public async System.Threading.Tasks.Task QueueOutcome_RetainsEvidenceAcrossEveryPresentationPath(string scenario)
    {
        var script = "const scenario = " + System.Text.Json.JsonSerializer.Serialize(scenario) + ";\n" + """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notices=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notices.push({message,...options})}};
            if(scenario==='merged-details') {
                client.appleNotifications.mode='merged';
                client.presentQueueResults([{skipped:1,skipDetail:'The exact file is already in your library.'}],{sourceService:'apple'});
                assert.equal(notices.length,0);
                client.flushAppleNotificationSummary();
                assert.equal(notices.length,1);
                assert.match(notices[0].message,/The exact file is already in your library/);
                assert.equal(notices[0].type,'warning');
                const raw=[{skipped:2,reasonCodes:['queue_duplicate'],skipDetail:'Keep this reason.'},
                    {skipped:1,reasonCodes:['queue_duplicate'],skipDetail:'Keep this second reason too.'},
                    {failed:2,message:'HTTP 502',failures:['HTTP 502','Provider B timed out']}];
                const once=client.aggregateQueueOutcomes(raw.map(x=>client.normalizeQueueOutcome(x)));
                assert.deepEqual(JSON.parse(JSON.stringify(client.normalizeQueueOutcome(once))),JSON.parse(JSON.stringify(once)),
                    'normalizing the stored aggregate must preserve every count, reason and detail');
            } else {
                const batch={success:0,queuedItems:0,deferred:0,failed:0,alreadyQueued:0,skipped:0,errors:[],reasonCounts:{}};
                const outcome=scenario==='batch-pending'
                    ? {success:true,queuedCount:1,downloadIds:['persisted-1'],deferredCount:2}
                    : {success:true,queuedCount:0,downloadIds:[]};
                client.recordBatchQueueOutcome(batch,outcome,'url',0,7);
                client.showBatchQueueSummary(batch);
                assert.equal(notices.length,1);
                if(scenario==='batch-pending') {
                    assert.equal(notices[0].type,'warning');
                    assert.match(notices[0].message,/Added 1 item to the queue/);
                    assert.match(notices[0].message,/Status pending for 2 download request/);
                    assert.equal(notices[0].action.href,'/Activities?tab=downloads-content');
                } else {
                    assert.equal(notices[0].type,'error');
                    assert(!/Added|started/i.test(notices[0].message));
                }
            }
            """;
        await RunAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task BatchQueue_UsesRealIdsAndTheSameClassificationAsSingleResults()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notices=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notices.push({message,...options})}};
            const batch={success:0,queuedItems:0,deferred:0,failed:0,alreadyQueued:0,skipped:0,errors:[],reasonCounts:{}};
            const raw=[{success:true,downloadIds:['real-1','real-2']},{success:true,downloadIds:['real-2','real-3'],deferredCount:2},
                {alreadyQueued:true},{skipped:true,reasonCodes:['queue_duplicate'],errorMessage:'Already in queue'},
                {success:false,errorMessage:'Provider returned HTTP 502'}];
            raw.forEach(x=>client.recordBatchQueueOutcome(batch,x,'url',0,7));
            client.showBatchQueueSummary(batch);
            const fromBatch=notices.pop();
            client.presentQueueResults(raw,{bypassAppleGate:true});
            assert.deepEqual(fromBatch,notices.pop(),'bulk submissions must not classify differently from single results');
            assert.match(fromBatch.message,/Added 3 items to the queue/);
            assert.match(fromBatch.message,/Status pending for 2 download request/);
            assert.match(fromBatch.message,/1 skipped/);
            assert.match(fromBatch.message,/Item already queued/);
            assert.match(fromBatch.message,/1 failed/);
            assert.equal(fromBatch.type,'warning');
            const failed={};client.recordBatchQueueError(failed,'request',new Error('HTTP 503'));
            client.showBatchQueueSummary(failed);assert.match(notices.pop().message,/HTTP 503/);
            """;
        await RunAsync(script);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("deezer")]
    [InlineData("deferred")]
    public async System.Threading.Tasks.Task QueuedHandlers_PreserveStructuredOutcomeForBatch(string handler)
    {
        var script = "const handler = " + System.Text.Json.JsonSerializer.Serialize(handler) + ";\n" + """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notices=[];
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag={ui:{showToast:(message,options)=>notices.push({message,...options})}};
            client.logDownloadEvent=()=>{};client.clearPendingDownload=()=>{};
            client.removePendingQueueIfNeeded=()=>{};client.tryParseAbsoluteUrl=()=>null;
            const raw={skipped:1,skipDetail:'A second recording was rejected.',deferredCount:2};
            const request={url:'https://example.org/track',options:{silent:true}};
            let outcome;
            if(handler==='standard')outcome=client.handleQueuedResult({...raw,queued:['persisted']},request);
            if(handler==='deezer')outcome=client.handleDeezerCompletedResult({...raw,downloadIds:['persisted']},request);
            if(handler==='deferred')outcome=client.handleDeferredResult({...raw,deferred:true},request);
            assert.equal(notices.length,0,'silent children never notify individually');
            const batch={};client.recordBatchQueueOutcome(batch,outcome,'url',0,7);
            client.showBatchQueueSummary(batch);
            assert.equal(notices.length,1);
            assert.match(notices[0].message,/Status pending for 2 download request/);
            assert.match(notices[0].message,/1 skipped/);
            assert.match(notices[0].message,/A second recording was rejected/);
            assert.equal(notices[0].type,'warning');
            if(handler!=='deferred')assert.match(notices[0].message,/Added 1 item to the queue/);
            const batchNotice=notices.pop();
            const singleRequest={...request,options:{silent:false}};
            if(handler==='standard')client.handleQueuedResult({...raw,queued:['persisted']},singleRequest);
            if(handler==='deezer')client.handleDeezerCompletedResult({...raw,downloadIds:['persisted']},singleRequest);
            if(handler==='deferred')client.handleDeferredResult({...raw,deferred:true},singleRequest);
            assert.equal(notices.length,1);
            assert.deepEqual(notices.pop(),batchNotice,'single and batch confirmations preserve the same evidence');
            """;
        await RunAsync(script);
    }

    private static async System.Threading.Tasks.Task RunAsync(string script)
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new("node") { RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = RepoRoot, UseShellExecute = false }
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

    private static string Read(string relativePath)
        => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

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
