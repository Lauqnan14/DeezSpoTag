using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DeezSpoTag.Web.Services.Notifications;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationPreferenceWiringTest
{
    [Fact]
    public async System.Threading.Tasks.Task DisconnectOpenWaUsesAppDialogAndClearsOnlyAfterSuccessfulRemoval()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            const start=source.indexOf("disconnectOpenWa?.addEventListener('click'");
            const handlerSource=source.slice(start,source.indexOf('\n    });',start)+8);
            let handler,confirmed=true,result='success',calls=0;
            const toasts=[],dialogs=[],keyStatuses=[],key={value:'typed-key',placeholder:'Saved — leave blank to keep'};
            const base={value:'http://host:2785'},session={value:'session'},chat={value:'chat',placeholder:'Saved'};
            const button={disabled:false,addEventListener:(event,fn)=>handler=fn};
            const context={disconnectOpenWa:button,openWaApiKey:key,openWaBaseUrl:base,openWaSessionId:session,openWaChatId:chat,setOpenWaSessionVisible:()=>{},
                setOpenWaApiKeyStatus:(status)=>keyStatuses.push(status),
                window:{DeezSpoTag:{ui:{confirm:async(message,options)=>{dialogs.push(options);return confirmed;}}},
                    confirm:()=>{throw Error('Native confirmation must not be used');}},
                document:{querySelector:()=>({getAttribute:()=> 'csrf-fixture'})},
                showToast:(message,type)=>toasts.push({message,type}),
                fetch:async(url,options)=>{calls++;assert.equal(url,'/api/notifications/preferences/openwa/disconnect');
                    assert.equal(options.headers['X-CSRF-TOKEN'],'csrf-fixture');
                    if(result==='network')throw Error('Connection lost');
                    return {ok:result==='success',json:async()=>({error:'Outstanding deliveries use this key'})};}};
            vm.createContext(context);vm.runInContext(handlerSource,context);
            (async()=>{
                confirmed=false;await handler();assert.equal(calls,0);assert.equal(key.value,'typed-key');
                confirmed=true;result='conflict';await handler();assert.equal(key.value,'typed-key');assert.equal(button.disabled,false);assert.equal(toasts.at(-1).type,'error');
                result='network';await handler();assert.equal(key.value,'typed-key');assert.equal(button.disabled,false);assert.match(toasts.at(-1).message,/Connection lost/);
                result='success';await handler();assert.equal(key.value,'');assert.equal(key.placeholder,'');assert.equal(button.disabled,true);assert.equal(toasts.at(-1).type,'success');
                assert.equal(base.value,'');assert.equal(session.value,'');assert.equal(chat.value,'');assert.equal(chat.placeholder,'');
                assert.deepEqual(keyStatuses,['missing']);
                assert.equal(dialogs.at(-1).title,'Disconnect OpenWA');
            })().catch(error=>{console.error(error);process.exitCode=1});
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task NotificationSettingsUseTooltipsAndSerializeQuietHours()
    {
        const string script = """
            const assert=require('node:assert/strict'),fs=require('fs');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            const settingsCss=fs.readFileSync('DeezSpoTag.Web/wwwroot/css/settings.css','utf8');
            const rows=fs.readFileSync('DeezSpoTag.Web/Views/Settings/_NotificationEventRows.cshtml','utf8');
            assert.match(rows, /@foreach \(var item in Model\)/);
            assert.match(rows, /class="notification-event-title">@item.Label\s*<span class="settings-tooltip-icon" title="@item.Description" aria-label="@item.Description" tabindex="0">/);
            assert.doesNotMatch(rows + source, /notification-event-description/);
            assert.match(settingsCss, /notification-event-list,\s*\.notification-settings-grid\s*\{[^}]*grid-template-columns: repeat\(2, minmax\(0, 1fr\)\)/);
            assert.match(settingsCss, /@media \(min-width: 1024px\)\s*\{\s*\.notification-event-list\s*\{\s*grid-template-columns: repeat\(4, minmax\(0, 1fr\)\)/);


            assert.doesNotMatch(source,/notificationQuietTimezone|notificationDeliveryStatus|notificationDeliveryRows|loadDeliveryStatus/);
            const quietAnchor='<div class="notification-section-label">Quiet hours';
            const quietIndex=source.indexOf(quietAnchor);
            const section=source.slice(quietIndex,source.indexOf('<div class="settings-section',quietIndex+quietAnchor.length));
            assert.match(section, /class="settings-tooltip-icon"[^>]*title="In-app alerts remain active\. Outbound messages wait until quiet hours end\. Session warnings clear automatically after successful verification\."/);
            assert.doesNotMatch(section, /<p\b|notificationQuietStatus|notificationPreferencesStatus/);
            assert.doesNotMatch(source, /function notificationQuietHoursMessage|Choose where each event is delivered|notificationPreferencesStatus|notificationQuietStatus/);
            assert.match(source, /<input type="password" id="notificationOpenWaSessionId" autocomplete="off">/);
            const quietEnabled={checked:true},quietStart={value:'22:00'},quietEnd={value:'07:00'};
            const selectedProvider=()=> 'openwa',selectedAppriseMode=()=> 'universalCompatibility',collectNotificationEventRows=()=>({});
            const retention={value:'30'},openWaBaseUrl={value:'http://fixture:2785'},openWaSessionId={value:'session'},openWaChatId={value:''},openWaApiKey={value:''},outageGrace={value:'7'},recoveryStability={value:'3'};
            // The rendered form must not contain the removed setting at all.
            assert.doesNotMatch(source,/notificationPublicAppBaseUrl|publicAppBaseUrl/);
            const start=source.indexOf('function collectPreferences()');
            eval(source.slice(start,source.indexOf('\n    }',start)+6));
            const payload=JSON.parse(collectPreferences());
            assert.deepEqual(payload.quietHours,{enabled:true,start:'22:00',end:'07:00'});
            assert.equal(payload.openWaApiKey,'');
            assert.equal(payload.outageGraceMinutes,7);
            assert.equal(payload.recoveryStabilityMinutes,3);
            // The collected browser request omits the setting even for OpenWA.
            assert.equal(Object.hasOwn(payload,'publicAppBaseUrl'),false);
            quietEnabled.checked=false;
            assert.equal(JSON.parse(collectPreferences()).quietHours.enabled,false);
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task OpenWaCredentialStatusIsExplicitAndMaskIsDisplayOnly()
    {
        const string script = """
            const assert=require('node:assert/strict'),fs=require('fs');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml','utf8');
            assert.doesNotMatch(source,/id="notificationOpenWaApiKeyStatus"/);
            assert.match(source,/id="notificationReplaceOpenWaApiKey"/);
            assert.doesNotMatch(source,/notificationOpenWaConnectionStatus|setOpenWaConnectionStatus|not delivery-tested/);
            const openWaApiKey={value:'',dataset:{},readOnly:false,focus(){this.focused=true;}};
            let replace;
            const replaceOpenWaApiKey={hidden:false,textContent:'',addEventListener:(event,fn)=>replace=fn};
            const start=source.indexOf('function setOpenWaApiKeyStatus(status)');
            const end=source.indexOf('    if (!container)',start);
            eval(source.slice(start,end));
            setOpenWaApiKeyStatus('configured');
            assert.equal(openWaApiKey.value,'••••••••••••');
            assert.equal(openWaApiKey.readOnly,true);
            assert.equal(replaceOpenWaApiKey.textContent,'Replace');
            assert.equal(replaceOpenWaApiKey.hidden,false);
            // Run the real browser serializer: the displayed mask must never become a key.
            const quietEnabled={checked:false},quietStart={value:'21:00'},quietEnd={value:'08:00'},
                retention={value:30},outageGrace={value:5},recoveryStability={value:2},
                openWaBaseUrl={value:'http://fixture:2785'},openWaSessionId={value:'session'},openWaChatId={value:''};
            const selectedProvider=()=> 'openwa',selectedAppriseMode=()=> 'universalCompatibility',
                collectNotificationEventRows=()=>({});
            const cStart=source.indexOf('function collectPreferences()');
            const cEnd=source.indexOf('\n    }',cStart)+6;
            eval(source.slice(cStart,cEnd));
            assert.equal(JSON.parse(collectPreferences()).openWaApiKey,'');
            replace();assert.equal(openWaApiKey.value,'');assert.equal(openWaApiKey.readOnly,false);
            assert.equal(replaceOpenWaApiKey.textContent,'Cancel');
            openWaApiKey.value='new-private-fixture';
            assert.equal(JSON.parse(collectPreferences()).openWaApiKey,'new-private-fixture');
            replace();assert.equal(openWaApiKey.value,'••••••••••••');assert.equal(openWaApiKey.readOnly,true);
            assert.equal(JSON.parse(collectPreferences()).openWaApiKey,'');
            setOpenWaApiKeyStatus('unreadable');assert.equal(openWaApiKey.value,'');
            assert.equal(openWaApiKey.readOnly,false);assert.match(openWaApiKey.placeholder,/cannot be read/);
            setOpenWaApiKeyStatus('missing');assert.equal(openWaApiKey.value,'');
            assert.equal(openWaApiKey.readOnly,false);assert.equal(replaceOpenWaApiKey.hidden,true);
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public void HomeLoadsSharedDownloadClientBeforeYouTubeActions()
    {
        var home = ReadSource("DeezSpoTag.Web/Views/Home/Index.cshtml");
        var logger = home.IndexOf("~/js/download-logger.js", StringComparison.Ordinal);
        var client = home.IndexOf("~/js/download-client.js", StringComparison.Ordinal);
        var actions = home.IndexOf("~/js/home-view-helpers.js", StringComparison.Ordinal);
        Assert.True(logger >= 0, "Home must load the existing download logger.");
        Assert.True(client > logger, "Home must load the shared download client after its logger.");
        Assert.True(actions > client, "YouTube actions require the shared download client before they run.");
    }

    [Fact]
    public async System.Threading.Tasks.Task UnresolvedYouTubeRecordingIsNotReportedAsABlocklistMatch()
    {
        Assert.Contains("Could not find a verified match for this YouTube Music song. Download blocked.",
            ReadSource("DeezSpoTag.Web/Services/DownloadIntentService.cs"), StringComparison.Ordinal);
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            const message='Could not find a verified match for this YouTube Music song. Nothing was queued.';
            assert.equal(client.isSkipReason(['unresolved_engine_identity'],message),false);
            assert.notEqual(client.classifySkipReason(['unresolved_engine_identity'],message),'blocked');
            assert.equal(client.resolveSkipToastMessage(['unresolved_engine_identity'],message),message);
            assert.equal(client.isSkipReason(['blocklist_match'],'Track is blocked.'),true);
            assert.equal(client.classifySkipReason(['blocklist_match'],'Track is blocked.'),'blocked');
            assert.equal(client.classifySkipReason([],'Blocked by your Media Management blocklist.'),'blocked');
            """;
        await RunNotificationNodeAsync(script);
    }

    private static readonly string RepoRoot = ResolveRepoRoot();

    [Fact]
    public async System.Threading.Tasks.Task ActivitiesHtmlFailuresProduceCompactToastsWithoutClearingTheQueue()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Activities/Index.cshtml','utf8');
            const notifications=[],requests=[],originalTasks=[{taskId:'existing-download'}];
            const ctx={Headers,Response,Set,console:{error(){}},queuePollInFlight:false,queuePollRefreshPending:false,queueLoadRequestSequence:0,tasks:originalTasks,
                activityCsrfUnsafeMethods:new Set(['POST','PUT','PATCH','DELETE']),
                document:{querySelector:()=>({getAttribute:()=> 'csrf-token'})},
                activityNativeFetch:async(url,options)=>{requests.push({url,options});return ctx.response;},
                DeezSpoTag:{showNotification:(message,type)=>notifications.push({message,type})}};
            ctx.window=ctx;vm.createContext(ctx);
            for(const name of ['readActivityCsrfRequestToken','buildActivityFetchOptions','activityFetch','showDownloadActionError','loadQueueFromServer']){
                const start=source.indexOf('function '+name+'(');assert(start>=0);
                const begin=source.slice(start-6,start)==='async '?start-6:start;
                vm.runInContext(source.slice(begin,source.indexOf('\n}',start)+2),ctx);
            }
            (async()=>{
                for(const contentType of ['text/html','text/plain']){
                    ctx.response=new Response('<!doctype html><html><title>Cloudflare Tunnel error</title><script>var properties={errorCode:1033}</script>'+ 'private page markup '.repeat(1000)+'</html>',{status:530,headers:{'content-type':contentType}});
                    await ctx.loadQueueFromServer();
                    const toast=notifications.pop();assert.equal(toast.type,'error');assert.match(toast.message,/Cloudflare.*1033/i);
                    assert(toast.message.length<200);assert(!toast.message.includes('<'));assert(!toast.message.includes('private page markup'));
                    assert.equal(ctx.tasks,originalTasks);assert.equal(ctx.queuePollInFlight,false);
                }
                ctx.response=new Response('<html><body>Gateway error</body></html>',{status:502,headers:{'content-type':'text/html'}});
                await ctx.loadQueueFromServer();assert.match(notifications.pop().message,/HTTP 502/);
                for(const response of [new Response('{"error":"Permission denied"}',{status:403,headers:{'content-type':'application/json'}}),new Response('Provider unavailable',{status:503}),new Response('{"success":true}',{status:200,headers:{'content-type':'application/json'}})]){
                    ctx.response=response;const result=await ctx.activityFetch('/api/test',{method:'POST',headers:{'X-Custom':'kept'}});
                    assert.equal(result,response);assert.equal(response.bodyUsed,false);assert((await response.text()).length>0);
                    assert.equal(requests.at(-1).options.headers.get('X-CSRF-TOKEN'),'csrf-token');assert.equal(requests.at(-1).options.headers.get('X-Custom'),'kept');
                }
            })().catch(error=>{console.error(error);process.exitCode=1});
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task YouTubeQueueUsesVisibleIntentAndRequiresPersistedQueueIds()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[],requests=[];
            const context={document:{addEventListener(){},querySelector(){return null;}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;
            vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag.ui={showToast:(message,options)=>notifications.push({message,type:options.type})};
            client.ensureSettingsLoaded=async()=>{};
            client.getPreferredEngineFromUi=()=> 'tidal';client.getPreferredQualityForEngine=()=> 'LOSSLESS';
            client.logDownloadEvent=()=>{};client.removePendingQueueItem=()=>{};
            client.handleDeezerDownload=()=>{throw Error('YouTube fell through to legacy Deezer background matching');};
            let response={success:true,queued:['persisted-id']};
            client.apiFetch=async(endpoint,options)=>{requests.push({endpoint,body:JSON.parse(options.body)});return {ok:true,json:async()=>response};};
            (async()=>{
             for(const url of ['https://music.youtube.com/watch?v=dQw4w9WgXcQ','https://www.youtube.com/watch?v=dQw4w9WgXcQ','https://youtu.be/dQw4w9WgXcQ']){
              const result=await client.addToQueue(url,0,17,{skipPending:true,metadata:{title:'Song',artist:'Artist',durationMs:180000}});
              assert.equal(result.success,true,'YouTube must use the visible intent endpoint');
              assert.equal(result.downloadId,'persisted-id');
              const sent=requests.at(-1);assert.equal(sent.endpoint,'/api/download/intent');assert.equal(sent.body.intents[0].sourceService,'ytmusic');
              assert.equal(sent.body.destinationFolderId,17);assert.equal(sent.body.intents[0].title,'Song');assert.equal(sent.body.intents[0].preferredEngine,'tidal');
              assert.equal(notifications.at(-1).type,'success');
             }
             notifications.length=0;response={success:true,queued:[],message:'Nothing queued.'};
             const empty=await client.addToQueue('https://music.youtube.com/watch?v=dQw4w9WgXcQ',0,17,{skipPending:true});
             assert.equal(empty.success,false);assert(!notifications.some(n=>n.type==='success'));
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task YouTubeHomeNeverClaimsAnEmptyQueueResponseSucceeded()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[],requests=[];
            const context={document:{addEventListener(){},querySelector(){return null;}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;
            vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag.ui={showToast:(message,options)=>notifications.push({message,type:options.type})};
            client.ensureSettingsLoaded=async()=>{};
            client.getPreferredEngineFromUi=()=> 'tidal';client.getPreferredQualityForEngine=()=> 'LOSSLESS';
            client.logDownloadEvent=()=>{};client.removePendingQueueItem=()=>{};
            client.handleDeezerDownload=()=>{throw Error('YouTube fell through to legacy Deezer background matching');};
            let response={success:true,queued:['persisted-id']};
            client.apiFetch=async(endpoint,options)=>{requests.push({endpoint,body:JSON.parse(options.body)});return {ok:true,json:async()=>response};};
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/home-view-helpers.js','utf8'),context);
            context.DeezSpoTag.showNotification=(message,type)=>notifications.push({message,type});
            client.getDestinationFolderId=()=>17;
            client.addPendingQueueIfNeeded=()=>{};
            const button={dataset:{youtubeId:'dQw4w9WgXcQ',trackTitle:'Song',trackArtist:'Artist'},disabled:false};
            (async()=>{
             await context.HomeViewHelpers.downloadYouTubeBrowse(button);
             assert.equal(requests.at(-1).endpoint,'/api/download/intent');
             assert.equal(requests.at(-1).body.intents[0].title,'Song');
             assert.equal(notifications.filter(n=>n.type==='success').length,1,'Shared client alone confirms the persisted entry');
             notifications.length=0;response={success:true,queued:[]};
             await context.HomeViewHelpers.downloadYouTubeBrowse(button);
             assert(!notifications.some(n=>n.type==='success'),'HTTP success without queue IDs is not a queued download');
             assert.equal(button.disabled,false);
             notifications.length=0;response={success:false,queued:[],reasonCodes:['unresolved_engine_identity'],message:'Could not find a verified match for this YouTube Music song. Nothing was queued.'};
             await context.HomeViewHelpers.downloadYouTubeBrowse(button);
             assert(!notifications.some(n=>n.type==='success'));assert.equal(notifications.at(-1).message,response.message);
             notifications.length=0;response={success:true,queued:[],deferred:true,deferredCount:1};
             await context.HomeViewHelpers.downloadYouTubeBrowse(button);
             assert.equal(notifications.at(-1).type,'warning');assert.match(notifications.at(-1).message,/Check Downloads/);
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunNotificationNodeAsync(script);
    }

    private static async System.Threading.Tasks.Task RunNotificationNodeAsync(string script)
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

    [Fact]
    public void SettingsEventRows_ComeFromTheCatalogRatherThanADuplicatedLabelMap()
    {
        var settings = ReadSource("DeezSpoTag.Web/Views/Settings/Index.cshtml");
        var partial = ReadSource("DeezSpoTag.Web/Views/Settings/_NotificationEventRows.cshtml");

        Assert.Contains("_NotificationEventRows", settings, StringComparison.Ordinal);
        Assert.Contains("NotificationEventCatalog.All", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("NOTIFICATION_EVENT_LABELS", settings, StringComparison.Ordinal);
        Assert.Contains("data-channel=\"inApp\"", partial, StringComparison.Ordinal);
        Assert.Contains("data-channel=\"webhook\"", partial, StringComparison.Ordinal);
        Assert.Contains("item.Kind", partial, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("in-app", "inApp", "In-app")]
    [InlineData("webhook", "webhook", "Outbound")]
    public void NotificationChannelsReuseTheSettingsCheckboxAndRetainTheirLabelAndBinding(
        string suffix, string channel, string label)
    {
        var settings = ReadSource("DeezSpoTag.Web/Views/Settings/Index.cshtml");
        var rows = ReadSource("DeezSpoTag.Web/Views/Settings/_NotificationEventRows.cshtml");
        var id = $"notify-@(item.Kind)-{suffix}";
        Assert.Matches(
            $"""<label class="checkbox-item" for="{Regex.Escape(id)}">\s*<input type="checkbox" id="{Regex.Escape(id)}" data-channel="{channel}"[^>]*>\s*<span class="checkbox-label">{label}</span>""",
            rows);
        Assert.DoesNotContain(".notification-channel-option", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsNotificationSaves_SendCsrfAndPersistAppleDownloadMode()
    {
        var settings = ReadSource("DeezSpoTag.Web/Views/Settings/Index.cshtml");

        Assert.Contains("headers['X-CSRF-TOKEN'] = csrf;", settings, StringComparison.Ordinal);
        Assert.Contains("fetch('/api/notifications/preferences'", settings, StringComparison.Ordinal);
        Assert.Contains("fetch('/api/notifications/webhook-test'", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("notification-option-card", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("saveNotificationPreferencesBtn", settings, StringComparison.Ordinal);
        Assert.Contains("document.getElementById('appleDownloadNotificationMode')?.addEventListener('change', persistAppleNotificationPreference);", settings, StringComparison.Ordinal);
        Assert.Contains("UserPrefs.set('appleDownloadNotificationMode', mode);", settings, StringComparison.Ordinal);
        Assert.Contains("new StorageEvent('storage'", settings, StringComparison.Ordinal);
    }

    [Fact]
    public async System.Threading.Tasks.Task PageSavePersistsOnlyEditedNotificationSettingsAndReportsPartialFailure()
    {
        const string script = """
            const assert = require('node:assert/strict'), fs = require('fs'), vm = require('vm');
            const source = fs.readFileSync('DeezSpoTag.Web/Views/Settings/Index.cshtml', 'utf8');
            const elements = new Map(), requests = [], toasts = [];
            const field = id => {
                if (!elements.has(id)) elements.set(id, { value: '', type: 'password', dataset: {}, handlers: {}, addEventListener(event, handler) { this.handlers[event] = handler; }, setAttribute(name, value) { this[name] = value; } });
                return elements.get(id);
            };
            field('notificationProviderApprise').value = 'apprise';
            let prefs = { provider: 'apprise', retentionDays: 30, webhookPreview: 'saved' };
            let failNotifications = false, failGeneral = false, failLoad = false;
            const context = {
                document: {
                    getElementById: id => id.startsWith('notificationDelivery') ? null : field(id),
                    querySelector: () => ({ getAttribute: () => 'csrf-fixture' }),
                    querySelectorAll: selector => selector.includes('notificationProvider') ? [field('notificationProviderApprise')] : []
                },
                settingsReady: true,
                settingsSaveInFlight: false, settingsSaveQueued: false, settingsSaveQueuedToast: false,
                window: { dispatchEvent() {} }, CustomEvent: class {},
                console: { error() {} }, showToast: (...args) => toasts.push(args),
                updateDailyRecommendationAllocation: () => true, updateWeeklyRecommendationTotal: () => true,
                collectFormData: () => ({ service: 'deezer' }), saveLibraryScanSettings: async () => {},
                publishDownloadSourceSetting() {}, persistAppleNotificationPreference() {},
                applyNotificationEventValues() {}, collectNotificationEventRows: () => ({}),
                fetch: async (url, options) => {
                    if (!options) return { ok: !failLoad, json: async () => prefs };
                    requests.push([url, options]);
                    if (url === '/api/settings') return { ok: !failGeneral, text: async () => '{}' };
                    assert.equal(url, '/api/notifications/preferences');
                    if (failNotifications) return { ok: false, json: async () => ({ error: 'Invalid provider' }) };
                    prefs = { ...prefs, ...JSON.parse(options.body) };
                    return { ok: true, json: async () => prefs };
                }
            };
            vm.createContext(context);
            for (const [start, end] of [
                ['async function initNotificationPreferences(', 'function bindApiTokenActions('],
                ['async function saveSettings(', 'function publishDownloadSourceSetting(']
            ]) vm.runInContext(source.slice(source.indexOf(start), source.indexOf(end, source.indexOf(start))), context);
            (async () => {
                context.notificationPreferencesReady = context.initNotificationPreferences();
                await context.notificationPreferencesReady;
                const session=field('notificationOpenWaSessionId'), toggle=field('notificationToggleOpenWaSessionId');
                session.value='private-session';
                assert.equal(session.type,'password');
                toggle.handlers.click();
                assert.equal(session.type,'text');
                assert.equal(toggle.textContent,'Hide');
                assert.equal(toggle['aria-pressed'],'true');
                toggle.handlers.click();
                assert.equal(session.type,'password');
                assert.equal(toggle.textContent,'Show');
                assert.equal(toggle['aria-pressed'],'false');
                assert.equal(session.value,'private-session');
                await context.saveSettings();
                assert.deepEqual(requests.map(r => r[0]), ['/api/settings']);
                field('notificationRetentionDays').value = '60';
                failGeneral = true;
                await context.saveSettings();
                assert.equal(requests.at(-1)[0], '/api/settings');
                failGeneral = false;
                failNotifications = true;
                await context.saveSettings();
                assert.match(toasts.at(-1)[0], /Settings saved.*notification settings.*Invalid provider/);
                assert.equal(field('notificationRetentionDays').value, '60');
                failNotifications = false;
                toggle.handlers.click();
                assert.equal(session.type,'text');
                await context.saveSettings();
                assert.equal(session.type,'password');
                assert.equal(toggle.textContent,'Show');
                const [url, post] = requests.at(-1);
                assert.equal(url, '/api/notifications/preferences');
                assert.equal(post.headers['X-CSRF-TOKEN'], 'csrf-fixture');
                assert.equal(JSON.parse(post.body).retentionDays, 60);
                assert.equal(toasts.at(-1)[1], 'success');
                await context.saveSettings();
                assert.equal(requests.at(-1)[0], '/api/settings');
                failLoad = true;
                context.notificationPreferencesReady = context.initNotificationPreferences();
                await context.saveSettings();
                assert.equal(requests.at(-1)[0], '/api/settings');
                assert.equal(field('notificationEventRows').textContent, 'Failed to load notification preferences.');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;
        await RunNotificationNodeAsync(script);
    }

    [Theory]
    [InlineData("notificationProviderApprise", "apprise", "Apprise")]
    [InlineData("notificationProviderGeneric", "genericWebhook", "Generic webhook")]
    [InlineData("notificationProviderOpenWa", "openwa", "OpenWA")]
    [InlineData("notificationAppriseModeUniversal", "universalCompatibility", "Universal compatibility")]
    [InlineData("notificationAppriseModeNative", "nativeTitleBody", "Native title/body")]
    public void NotificationProviderChoicesUseTheGlobalRadioOptionStyle(string id, string value, string label)
    {
        var settings = ReadSource("DeezSpoTag.Web/Views/Settings/Index.cshtml");
        var pattern = "<label class=\"checkbox-item\" for=\"" + id + "\">\\s*"
            + "<input type=\"radio\" name=\"[^\"]+\" id=\"" + id + "\" value=\"" + value + "\"[^>]*>\\s*"
            + "<span class=\"checkbox-label\">" + Regex.Escape(label) + "</span>";
        Assert.Matches(pattern, settings);
    }

    [Fact]
    public void KnownKinds_AreRaisedFromRealProductPaths()
    {
        var autoTagHistory = ReadSource("DeezSpoTag.Web/Services/AutoTagService.RunHistory.cs");
        var autoTagPipeline = ReadSource("DeezSpoTag.Web/Services/AutoTagService.StagePipeline.cs");
        var autoTagRecovery = ReadSource("DeezSpoTag.Web/Services/AutoTagService.JobRecovery.cs");
        var autoTagResume = ReadSource("DeezSpoTag.Web/Services/AutoTagService.Resume.cs");
        var watchlist = ReadSource("DeezSpoTag.Web/Services/WatchlistEngine.cs");
        var watchlistReadiness = ReadSource("DeezSpoTag.Web/Services/WatchlistPublicApiReadinessService.cs");
        var fallback = ReadSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs");
        var orchestration = ReadSource("DeezSpoTag.Web/Services/DownloadOrchestrationService.cs");
        var tidal = ReadSource("DeezSpoTag.Web/Services/TidalPublicProviderRegistry.cs");
        var qobuz = ReadSource("DeezSpoTag.Web/Services/QobuzPublicProviderRegistry.cs");
        var amazon = ReadSource("DeezSpoTag.Web/Services/AmazonPublicProviderRegistry.cs");

        Assert.Contains("\"verification_required\"", watchlistReadiness, StringComparison.Ordinal);
        Assert.Contains("\"artist_new_release\"", watchlist, StringComparison.Ordinal);
        Assert.Contains("\"playlist_updated\"", watchlist, StringComparison.Ordinal);
        Assert.Contains("\"download_failed\"", fallback, StringComparison.Ordinal);
        Assert.Contains("\"download_blocked\"", orchestration, StringComparison.Ordinal);
        Assert.Contains("\"provider_unhealthy\"", tidal, StringComparison.Ordinal);
        Assert.Contains("\"provider_unhealthy\"", qobuz, StringComparison.Ordinal);
        Assert.Contains("\"provider_unhealthy\"", amazon, StringComparison.Ordinal);
        Assert.Contains("NotifyProviderRecovered", tidal, StringComparison.Ordinal);
        Assert.Contains("NotifyProviderRecovered", qobuz, StringComparison.Ordinal);
        Assert.Contains("NotifyProviderRecovered", amazon, StringComparison.Ordinal);
        Assert.Contains("\"run_paused\"", autoTagHistory, StringComparison.Ordinal);
        Assert.Contains("NotifyRunStopped(job, job.Status, job.Error ?? string.Empty);", autoTagPipeline, StringComparison.Ordinal);
        Assert.Contains("NotifyRunStopped(job, job.Status, job.Error);", autoTagRecovery, StringComparison.Ordinal);
        Assert.Contains("\"run_resumed\"", autoTagHistory, StringComparison.Ordinal);
        Assert.Contains("NotifyRunResumed(job, resumed.Id);", autoTagResume, StringComparison.Ordinal);
        Assert.Contains("\"run_completed\"", autoTagHistory, StringComparison.Ordinal);
        Assert.Contains("NotifyRunFinished(job);", autoTagPipeline, StringComparison.Ordinal);
        Assert.Contains("NotifyRunFinished(job);", autoTagRecovery, StringComparison.Ordinal);
        Assert.Contains("\"run_resumed\"", orchestration, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadClient_HonorsAppleDownloadNotificationMode()
    {
        var client = ReadSource("DeezSpoTag.Web/wwwroot/js/download-client.js");

        Assert.Contains("notifyAppleAware(kind, message, type = 'info', context = {})", client, StringComparison.Ordinal);
        Assert.Contains("this.refreshAppleNotificationMode();", client, StringComparison.Ordinal);
        Assert.Contains("createQueueNotifier(options = {}, url = '')", client, StringComparison.Ordinal);
        Assert.Contains("presentQueueResults(results, options = {})", client, StringComparison.Ordinal);
        Assert.Contains("this.queueAppleOutcome(context.outcome || this.normalizeQueueOutcome({ message }));", client, StringComparison.Ordinal);
        Assert.Contains("if (appleMode !== 'off')", client, StringComparison.Ordinal);
        Assert.Contains("this.getAppleNotificationMode() === 'detailed'", client, StringComparison.Ordinal);
        Assert.Contains("if (mode === 'off')", client, StringComparison.Ordinal);
        Assert.Contains("if (mode === 'merged')", client, StringComparison.Ordinal);
        // Apple no longer keeps its own started/completed/failed summary counters or wording.
        Assert.DoesNotContain("appleNotifications.started", client, StringComparison.Ordinal);
        Assert.DoesNotContain("Downloads: ${parts.join(', ')}", client, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadBlocked_IsAKnownKind()
    {
        Assert.Contains(NotificationKinds.DownloadBlocked, NotificationKinds.All);
        Assert.True(NotificationKinds.IsKnown("download_blocked"));
        Assert.True(NotificationKinds.IsKnown("provider_recovered"));
    }

    private static string ExtractBetween(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker: {endMarker}");
        return source[start..end];
    }

    private static string ReadSource(string relativePath)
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
    [Fact]
    public async System.Threading.Tasks.Task DeezerQueueConfirmationCountsPersistedIdsAndExplicitPending()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const context={document:{addEventListener(){}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload,seen=[];
            client.logDownloadEvent=()=>{};client.clearPendingDownload=()=>{};client.removePendingQueueIfNeeded=()=>{};
            client.apiFetch=async()=>({ok:true,json:async()=>response});
            client.getCurrentUserId=()=>null;
            client.showQueueToast=(message,type)=>seen.push({message,type});
            client.notifyAppleAware=(_kind,message,type)=>seen.push({message,type});
            const request={url:'https://www.deezer.com/track/123',bitrate:9,destinationId:17,
                options:{},intentContext:{},notifyQueue:(message,type)=>seen.push({message,type})};
            let response={success:true,deferred:true,deferredCount:1,downloadId:'saved-id',downloadIds:['saved-id']};
            (async()=>{
                const result=await client.handleDeezerDownload(request);
                assert.equal(result.success,true);assert.equal(result.downloadId,'saved-id');
                assert.equal(seen.length,1);assert.equal(seen[0].type,'warning');
                assert.match(seen[0].message,/^Added 1 item to the queue\./);
                assert.match(seen[0].message,/Status pending for 1 download request\(s\)/);
                seen.length=0;response={success:true,deferred:true,deferredCount:1,downloadIds:[]};
                const pending=await client.handleDeezerDownload(request);
                assert.equal(pending.success,false);assert(!seen.some(item=>item.type==='success'));
                assert(!seen.some(item=>/Matching pending|not yet added/.test(item.message)));
                assert(!/Matching pending|not yet added/.test(client.buildDeferredBatchQueueMessage({deferred:2})));
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task OnlyPersistedQueueEntriesUseTheOriginalGreenToast()
    {
        const string script = """
            const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict');
            const context = { document: { addEventListener() {} }, console, URL, setTimeout, clearTimeout };
            context.globalThis = context;
            vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js', 'utf8'), context);
            const client = context.DeezSpoTag.DownloadClient, seen = [];
            client.logDownloadEvent = () => {};
            client.clearPendingDownload = () => {};
            client.tryParseAbsoluteUrl = () => null;
            client.notifyAppleAware = (_kind, _message, type) => seen.push(type);
            client.handleDeferredResult({ deferred: true }, { url: 'https://open.spotify.com/track/id', options: {}, linkType: 'spotify' });
            assert.equal(seen.pop(), 'warning');
            client.tryParseAbsoluteUrl = () => new URL('https://music.youtube.com/watch?v=abc');
            client.showQueueToast = (_message, type) => seen.push(type);
            client.handleDeferredResult({ deferred: true }, { url: 'https://music.youtube.com/watch?v=abc', options: {}, linkType: 'ytmusic' });
            assert.equal(seen.pop(), 'warning');
            client.buildDeferredBatchQueueMessage = () => 'Queued for background processing';
            client.showBatchQueueSummary({ success: 0, deferred: 2, failed: 0 });
            assert.equal(seen.pop(), 'warning');
            assert.equal(client.getBatchQueueToastType({ failed: 0, alreadyQueued: 0, skipped: 0, deferred: 2 }), 'warning');
            assert.equal(client.getBatchQueueToastType({ failed: 1, alreadyQueued: 0, skipped: 0, deferred: 2 }), 'warning');
            client.showNotification = (_message, type) => seen.push(type);
            client.appleNotifications = { mode: 'merged', pendingResults: [], timer: null };
            client.queueAppleOutcome(client.normalizeQueueOutcome({ queued: ['a', 'b'] }));
            client.flushAppleNotificationSummary();
            assert.equal(seen.pop(), 'success');
            client.queueAppleOutcome(client.normalizeQueueOutcome({ deferred: true, deferredCount: 1 }));
            client.flushAppleNotificationSummary();
            assert.equal(seen.pop(), 'warning');
            client.queueAppleOutcome(client.normalizeQueueOutcome({ failed: 1, message: 'HTTP 500' }));
            client.flushAppleNotificationSummary();
            assert.equal(seen.pop(), 'error');
            """;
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

    [Fact]
    public async System.Threading.Tasks.Task GroupedToastShowsAllItemsAndPausesWhileExpanded()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const site=fs.readFileSync('DeezSpoTag.Web/wwwroot/js/site.js','utf8');
            const timers=[], nodes=[];
            const element=(tag)=>{
                const node={tagName:tag.toUpperCase(),children:[],textContent:'',className:'',style:{},attributes:{},
                    isConnected:true, dataset:{}, open:false, listeners:{},
                    setAttribute(name,value){this.attributes[name]=value;},
                    getAttribute(name){return this.attributes[name];},
                    appendChild(child){this.children.push(child);return child;},
                    addEventListener(name,fn){(this.listeners[name]||=[]).push(fn);},
                    replaceChildren(...children){this.children=children;},
                    remove(){this.isConnected=false;},
                    contains(){return false;}
                };
                nodes.push(node);
                return node;
            };
            const context={
                console, URL, Date, Set,
                setTimeout:(fn,ms)=>{timers.push({fn,ms,cancelled:false});return timers.length;},
                clearTimeout:(id)=>{if(timers[id-1])timers[id-1].cancelled=true;},
                document:{createElement:element,body:{appendChild(){}},addEventListener(){}},
                globalThis:{location:{href:'https://example.test/'}}
            };
            context.globalThis=context;
            vm.createContext(context);
            vm.runInContext('globalThis.location={href:"https://example.test/"}',context);
            const start=site.indexOf('globalThis.DeezSpoTag = {');
            const end=site.indexOf('\n};',site.indexOf('calculateNotificationPosition()',start));
            vm.runInContext(site.slice(start,end)+'\n};',context);
            const api=context.globalThis.DeezSpoTag;
            const close=()=>{};
            const summary={id:'downloads:run-1',items:[
                {label:'Artist — Track',detail:'All sources failed',href:'https://example.test/Activities?tab=downloads-content'},
                {label:'<img src=x>',detail:'unsafe'},
                {label:'Third item'}
            ]};
            api.showNotification('3 downloads failed','warning',{summary});
            api.showNotification('3 downloads failed','warning',{summary});
            const detailNode=nodes.find(n=>n.tagName==='DETAILS');
            assert.ok(detailNode);
            assert.equal(detailNode.children[0].textContent,'Details (3)');
            assert.equal(detailNode.children[1].children.length,3);
            assert.equal(detailNode.children[1].children[0].children[0].tagName,'A');
            assert.equal(detailNode.children[1].children[0].children[0].href,'https://example.test/Activities?tab=downloads-content');
            assert.equal(detailNode.children[1].children[1].children[0].textContent,'<img src=x>');
            assert.equal(api.notifications.shownSummaries.size,1);
            const before=timers.filter(t=>!t.cancelled).length;
            detailNode.open=true;
            detailNode.listeners.toggle[0]();
            assert.ok(timers.some(t=>t.cancelled),'Expanding pauses dismissal');
            const toast=nodes.find(n=>n.className.includes('deezspot-notification') && n.listeners.mouseleave);
            toast.listeners.mouseenter[0]();
            toast.listeners.mouseleave[0]();
            assert.ok(timers.filter(t=>!t.cancelled).length===0,'Leaving an expanded toast keeps it paused');
            detailNode.open=false;
            detailNode.listeners.toggle[0]();
            assert.ok(timers.filter(t=>!t.cancelled).length>0,'Collapsing resumes dismissal after pointer leaves');
            assert.ok(before>0);
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public void NotificationRefreshUsesTheExistingGlobalConnectionWithoutDuplicateActivitiesHandlers()
    {
        var site = ReadSource("DeezSpoTag.Web/wwwroot/js/site.js");
        var activities = ReadSource("DeezSpoTag.Web/Views/Activities/Index.cshtml");
        Assert.Contains("connection.on('notificationRaised'", site, StringComparison.Ordinal);
        Assert.Contains("connection.on('notificationsChanged'", site, StringComparison.Ordinal);
        Assert.DoesNotContain("connection.on('notificationRaised'", activities, StringComparison.Ordinal);
        Assert.DoesNotContain("connection.on('toastNotification'", activities, StringComparison.Ordinal);
        Assert.DoesNotContain("withUrl('/deezerQueueHub')", site, StringComparison.Ordinal);
        Assert.Contains("if (!response.ok) throw new Error(`Mark read failed:", site, StringComparison.Ordinal);
    }

    [Fact]
    public async System.Threading.Tasks.Task BatchSummaryCountsPersistedItemsAndSilentHandlersStaySilent()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const notifications=[],requests=[];
            const context={document:{addEventListener(){},querySelector(){return null;}},console,URL,setTimeout,clearTimeout};
            context.globalThis=context;
            vm.createContext(context);
            vm.runInContext(fs.readFileSync('DeezSpoTag.Web/wwwroot/js/download-client.js','utf8'),context);
            const client=context.DeezSpoTagDownload;
            context.DeezSpoTag.ui={showToast:(message,options)=>notifications.push({message,...options})};
            client.ensureSettingsLoaded=async()=>{};
            client.getPreferredEngineFromUi=()=> 'qobuz';
            client.getPreferredQualityForEngine=()=> '27';
            client.getDestinationFolderId=()=>17;
            client.logDownloadEvent=()=>{};
            client.removePendingQueueItem=()=>{};
            client.enqueuePendingQueueItems=()=>{};
            client.addPendingQueueIfNeeded=()=>{};
            let response={queued:['id-1','id-2','id-3']};
            client.apiFetch=async(endpoint,options)=>{
                requests.push({endpoint,body:JSON.parse(options.body)});
                const requestIndex=requests.length;
                // Distinct requests persist distinct entries; duplicate IDs are tested separately.
                return {ok:true,json:async()=>({...response,queued:response.queued?.map(id=>`${requestIndex}:${id}`)})};
            };

            (async()=>{
             // Two album requests, three persisted entries each: the summary must report six queue items.
             await client.addMultipleToQueue(['https://www.qobuz.com/album/example/one','https://www.qobuz.com/album/example/two']);
             const summary=notifications.pop();
             assert.match(summary.message,/^Added 6 items to the queue\.$/);
             assert.equal(summary.type,'success');
             assert.equal(summary.action.label,'View');
             assert.equal(summary.action.href,'/Activities?tab=downloads-content');
             assert.equal(notifications.length,0,'A two-album batch produces exactly one aggregate notice; a popped summary must leave nothing behind.');

             // silent:true children of a batch must not leak per-item notices.
             notifications.length=0;
             response={queued:['isrc-a','isrc-b','isrc-c']};
             await client.addMultipleToQueue(['isrc:USAAA0000002','isrc:USAAA0000003']);
             assert.equal(notifications.length,1,'silent batch children stay silent; only the aggregate remains');
             assert.match(notifications[0].message,/^Added 6 items to the queue\.$/);

             // A partial result must preserve the skipped outcome for batch aggregation.
             notifications.length=0;
             response={queued:['p-1'],skipped:2,reasonCodes:['unresolved_engine_identity']};
             const partial=await client.addToQueue('https://www.qobuz.com/album/example/partial',0,17,{skipPending:true});
             assert.equal(notifications.length,1,'a single result still emits exactly one notice');
             assert.equal(partial.skippedCount,2);
             assert.equal(partial.queuedCount,1);
             assert.equal(JSON.stringify(partial.reasonCodes),JSON.stringify(['unresolved_engine_identity']));

             // An HTTP 400 already-queued answer must classify as already queued, not failed.
             const duplicate=client.handleAlreadyQueuedApiError({status:400},{alreadyQueued:true,message:'Already queued'},{url:'x',options:{silent:true},returnsSuccess:false,linkType:'qobuz'});
             assert.equal(duplicate.alreadyQueued,true);
             const counts={success:0,queuedItems:0,deferred:0,failed:0,alreadyQueued:0,skipped:0,errors:[],reasonCounts:{}};
             client.recordBatchQueueOutcome(counts,duplicate,'url',0,17);
             assert.equal(counts.failed,0);
             assert.equal(counts.alreadyQueued,1);
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunNotificationNodeAsync(script);
    }

    [Fact]
    public async System.Threading.Tasks.Task VideoBatchWaitsForOutcomesAndNeverAnnouncesEarlySuccess()
    {
        const string script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/Views/Search/Index.cshtml','utf8');
            const grab=(name)=>{
                const start=source.indexOf('async function '+name+'(');assert(start>=0,name);
                return source.slice(start,source.indexOf('\n}',start)+2);
            };
            const notices=[];
            const videos={console,Set,selectedVideoKeys:new Set(['one','two']),currentSearchSource:'apple',
                getResultsForType:()=>[{appleUrl:'https://music.apple.com/video/one',key:'one'},{appleUrl:'https://music.apple.com/video/two',key:'two'}],
                getVideoKey:item=>item.key,resolveResultImageUrl:()=> '',
                saveSearchPageState(){},updateVideoSelectionBar(){},
                DeezSpoTag:{ui:{showToast:(message,options)=>notices.push({message,...options})}}};
            videos.window=videos;
            vm.createContext(videos);
            vm.runInContext(grab('downloadAppleVideo'),videos);
            vm.runInContext(grab('downloadTidalVideoFromSearch'),videos);
            vm.runInContext(grab('downloadSelectedVideos'),videos);
            let stubOutcome={success:false,errorMessage:'HTTP 500'};
            videos.DeezSpoTagDownload={addToQueue:async()=>stubOutcome};
            (async()=>{
             // Both submissions fail: the batch must report failure instead of a success it never observed.
             await videos.downloadSelectedVideos();
             assert.equal(notices.length,1);
             assert.equal(notices[0].type,'error');
             assert.equal(notices[0].message,'HTTP 500');
             assert(!notices.some(n=>/Started/.test(n.message)),'A failed batch must never announce Started.');

             // One queued, one failed: an honest mixed summary at warning severity.
             notices.length=0;
             stubOutcome={success:true,queuedCount:1};
             let calls=0;
             videos.DeezSpoTagDownload={addToQueue:async()=>{calls++;return calls===1?stubOutcome:{success:false,errorMessage:'HTTP 502'};},downloadIds:[]};
             await videos.downloadSelectedVideos();
             assert.equal(notices.length,1);
             assert.equal(notices[0].type,'warning');
             assert.match(notices[0].message,/Started 1 video download\(s\) \(1 failed\)/);
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """;
        await RunNotificationNodeAsync(script);
    }

}
