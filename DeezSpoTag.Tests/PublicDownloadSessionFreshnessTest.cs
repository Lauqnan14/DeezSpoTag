using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Executes the real inline JavaScript from the Login view in Node's vm with a controlled clock,
/// timer queue, DOM and fetch. These are behavioral tests of the browser refresh path, not
/// source-substring checks.
/// </summary>
public sealed class PublicDownloadSessionFreshnessTest
{
    [Fact]
    public void ProviderPanelRendersWhileRequestsStallAndCanRetryAfterDeadline()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml"))) root = root.Parent;
        Assert.NotNull(root);
        const string script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        const slice=(a,b)=>source.slice(source.indexOf(a),source.indexOf(b,source.indexOf(a)));
        const timers=new Map();let timerId=0,requests=[];
        const element=()=>({children:[],dataset:{},setAttribute(){},
          get textContent(){return this._text!==undefined?this._text:this.children.map(c=>c.textContent).join('')},
          set textContent(value){this._text=value},
          append(...items){this.children.push(...items)},replaceChildren(...items){this.children=items}});
        const rows=element(),button=element();
        const text=()=>rows.children.map(x=>x.textContent).join(' ');
        const ctx=vm.createContext({console,AbortController,document:{
          getElementById:id=>id==='amazonMusicProviderRows'?rows:button,createElement:element},
          window:{setTimeout:(fn,delay)=>{const id=++timerId;timers.set(id,{fn,delay});return id},clearTimeout:id=>timers.delete(id)},
          fetch:(_url,options)=>new Promise(resolve=>requests.push({resolve,options})),
          getApiErrorMessage:async()=> 'failed',buildLoginApiHeaders:()=>({}),
          refreshPublicApiProviderSidebar:()=>{},showToast:()=>{},
          createPublicApiProviderRow:(config,provider)=>({textContent:(provider&&provider.name)||((config&&config.label)||'provider')+' provider'})});
        vm.runInContext(slice('const PUBLIC_API_PROVIDER_CONFIG =','function isTabPreferenceEnabled')+
          slice('function getPublicApiProviderState(','function createPublicApiProviderRow(')+
          slice('async function checkPublicApiProviders(','function buildLoginApiHeaders('),ctx);
        const response={ok:true,json:async()=>({sessionValid:true,providers:[{id:'zarz-api',name:'',enabled:true,status:'online'}]})};
        (async()=>{
          const state=vm.runInContext('getPublicApiProviderState("amazonmusic")',ctx);
          const first=ctx.loadPublicApiProviders('amazonmusic',{force:true});
          const rejected=assert.rejects(first,/timed out|unavailable/i);
          assert.match(text(),/loading/i,'the panel must render before a slow endpoint responds');
          assert.equal(requests.length,1);
          const deadline=[...timers.values()].find(t=>t.delay<=5000);
          assert.ok(deadline,'initial provider read must have a bounded UI deadline');deadline.fn();
          await rejected;
          assert.equal(requests[0].options.signal.aborted,true);
          assert.equal(state.loadState,'failed');assert.equal(state.requestPromise,null);
          assert.match(text(),/Retry/);assert.equal(state.summary,null,'timeout cannot invent offline state');
          const retry=ctx.loadPublicApiProviders('amazonmusic',{force:true});
          requests[1].resolve(response);await retry;
          assert.match(text(),/Amazon Music/,'the retried provider row renders its known identity');assert.equal(state.summary.sessionValid,true);
          requests[0].resolve({ok:true,json:async()=>({providers:[],sessionValid:false})});
          await new Promise(resolve=>setImmediate(resolve));
          assert.equal(state.summary.sessionValid,true,'late response must not replace the successful retry');
          const check=ctx.checkPublicApiProviders('amazonmusic');
          assert.match(text(),/Amazon Music/,'known provider rows stay visible during health checks');
          assert.equal(button.disabled,true);
          for(const timer of [...timers.values()]) timer.fn();
          await check;
          assert.equal(button.disabled,false,'timed-out check must release its button');
          assert.equal(state.summary.sessionValid,true,'health timeout cannot expire a session');
          assert.match(text(),/timed out|unavailable/i,'a failed check needs visible feedback');
          // Headers arriving is not completion: stalled JSON bodies must also time out.
          const body=ctx.loadPublicApiProviders('amazonmusic',{force:true});
          const bodyRejected=assert.rejects(body,/timed out|unavailable/i);
          requests[3].resolve({ok:true,json:()=>new Promise(()=>{})});
          await new Promise(resolve=>setImmediate(resolve));
          for(const timer of [...timers.values()]) timer.fn();
          await bodyRejected;assert.equal(state.requestPromise,null);
        })().catch(error=>{console.error(error);process.exitCode=1});
        """;
        var start = new ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(script); start.ArgumentList.Add(root!.FullName);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void RealLoginJavaScript_RefreshesAtTheExpiryBoundaryAndCoalescesResumeEvents()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);

        const string script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        const slice=(startMarker,endMarker)=>{
          const start=source.indexOf(startMarker);
          const end=source.indexOf(endMarker,start);
          assert.ok(start>=0&&end>start,'missing JS marker '+startMarker);
          return source.slice(start,end);
        };
        let now=1_800_000, timerId=0;
        const timers=new Map();
        const addTimer=(fn,delay)=>{const id=++timerId;timers.set(id,{fn,delay,due:now+delay});return id};
        const removeTimer=id=>timers.delete(id);
        const fireDue=()=>{
          for(const [id,timer] of [...timers]) {
            if(timer.due<=now){timers.delete(id);timer.fn();}
          }
        };
        const RealDate=Date;
        const FakeDate=class extends RealDate { static now(){return now;} };
        const status={textContent:'',dataset:{}};
        const pane={hidden:false};
        const editor={hidden:false,closest:()=>pane};
        const elements={'qobuzPublicDownloadSessionStatus':status,'qobuzProviderEditor':editor};
        let calls=[],failStatus=false,payload={authenticated:true,status:'verified',expiresAtUtc:new RealDate(now+1000).toISOString(),checkedAtUtc:new RealDate(now).toISOString()};
        let validities=[];
        const ctx=vm.createContext({
          console,encodeURIComponent,URLSearchParams,
          Date:FakeDate,
          setTimeout:addTimer,clearTimeout:removeTimer,
          window:{setTimeout:addTimer,clearTimeout:removeTimer,addEventListener:()=>{}},
          document:{getElementById:id=>elements[id]||null,addEventListener:()=>{},hidden:false},
          fetch:async url=>{
            calls.push(url);
            if(failStatus) return {ok:false,json:async()=>({})};
            return {ok:true,json:async()=>({...payload,checkedAtUtc:new RealDate(now).toISOString()})};
          },
          getApiErrorMessage:async()=> 'status failed',
          updatePublicDownloadSessionValidity:(_platform,valid)=>validities.push(valid)
        });
        vm.runInContext(
          slice('const PUBLIC_API_PROVIDER_CONFIG =','const publicApiProviderStates')+
          slice('const publicApiProviderStates','function isTabPreferenceEnabled')+
          slice('function getPublicApiProviderState(','function normalizePublicApiProviderSummary')+
          slice('async function loadPublicDownloadSession(','function updatePublicDownloadSessionValidity')+
          slice('const PUBLIC_SESSION_REFRESH_MS','// The verification itself'),ctx);

        (async()=>{
          const state=vm.runInContext('getPublicApiProviderState("qobuz")',ctx);
          state.sessionVisible=true;

          // A session expiring in one second must not wait the full 30-second cadence.
          await ctx.refreshPublicDownloadSession('qobuz','timer');
          assert.match(status.textContent,/locally available; download access has not been confirmed/i);
          assert.doesNotMatch(status.textContent,/downloads are verified/i);
          assert.equal(calls.length,1);
          assert.equal(state.sessionExpiresAtMs,now+1000);
          assert.equal(timers.size,1);
          const scheduled=[...timers.values()][0].delay;
          assert.equal(scheduled,1000,'expiry boundary must schedule a 1s refresh, not 30s');

          now+=1000;
          fireDue();
          if(state.sessionPromise) await state.sessionPromise;
          await new Promise(resolve=>setImmediate(resolve));
          assert.equal(calls.length,2,'the expiry-boundary timer must issue a refresh');

          // Two resume events in one turn must collapse into one request.
          calls=[];now+=2000;
          const first=ctx.requestPublicSessionRefresh('qobuz','resume');
          const second=ctx.requestPublicSessionRefresh('qobuz','resume');
          await Promise.all([first,second]);
          assert.equal(calls.length,1,'duplicate resume events must coalesce');

          // Later, separated events are allowed to refresh again, but still only once per burst.
          calls=[];now+=2000;
          await ctx.requestPublicSessionRefresh('qobuz','resume');
          await ctx.requestPublicSessionRefresh('qobuz','resume');
          assert.equal(calls.length,1);

          // Unknown expiry uses the 30-second cadence and is never labelled "never expires".
          calls=[];payload.expiresAtUtc=null;now+=2000;
          await ctx.refreshPublicDownloadSession('qobuz','manual');
          assert.match(status.textContent,/has not supplied an expiry time/i);
          assert.doesNotMatch(status.textContent,/never expires/i);
          payload.gatewayConfirmedAtUtc=new RealDate(now).toISOString();
          await ctx.refreshPublicDownloadSession('qobuz','manual');
          assert.match(status.textContent,/renewed by the gateway/i);
          assert.match(status.textContent,/download access has not yet been confirmed/i);
          assert.doesNotMatch(status.textContent,/last confirmed by the gateway/i);
          payload.downloadEntitlementConfirmedAtUtc=new RealDate(now).toISOString();
          await ctx.refreshPublicDownloadSession('qobuz','manual');
          assert.match(status.textContent,/last confirmed by the gateway/i);
          const delays=[...timers.values()].map(t=>t.delay);
          assert.ok(delays.includes(30000),'unknown expiry must use the 30s cadence');

          // An already-expired session must not degenerate into one-second polling.
          calls=[];now+=2000;
          payload={authenticated:false,status:'expired',
                   expiresAtUtc:new RealDate(now-5000).toISOString(),checkedAtUtc:new RealDate(now).toISOString()};
          await ctx.requestPublicSessionRefresh('qobuz','manual');
          assert.match(status.textContent,/expired/i);
          assert.equal([...timers.values()].map(t=>t.delay).includes(30000),true,
                       'expired sessions must fall back to the 30s cadence');
          const beforeExpiredCalls=calls.length;
          now+=30000;fireDue();
          if(state.sessionPromise) await state.sessionPromise;
          await new Promise(resolve=>setImmediate(resolve));
          assert.equal(calls.length,beforeExpiredCalls+1,'only the 30s timer may refresh an expired session');
          assert.equal([...timers.values()].map(t=>t.delay).includes(1000),false,
                       'no one-second expiry loop for an already-expired session');

          // A failed status probe is uncertainty: keep the last-known validity, mark stale.
          failStatus=true;const before=validities.length;now+=2000;
          await assert.rejects(()=>ctx.requestPublicSessionRefresh('qobuz','resume'));
          assert.match(status.textContent,/status unavailable/i);
          assert.equal(status.dataset.stale,'true');
          assert.equal(validities.length,before,'a network failure must not declare expiry');

          // Hiding the panel stops the timer.
          ctx.setPublicSessionPanelVisibility('qobuz',false);
          assert.equal(timers.size,0);
        })().catch(error=>{console.error(error);process.exitCode=1});
        """;

        var startInfo = new ProcessStartInfo("node") { RedirectStandardError = true };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(root!.FullName);
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void CollapsedDeezerPanel_ShowsVerificationAndRefreshesExpiredSession()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml")))
            root = root.Parent;
        Assert.NotNull(root);

        const string script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        const slice=(start,end)=>{
          const a=source.indexOf(start),b=source.indexOf(end,a);
          assert.ok(a>=0&&b>a,'missing JS marker '+start);
          return source.slice(a,b);
        };
        const pane={hidden:false},editor={hidden:true,closest:()=>pane};
        const toggle={textContent:'Edit providers',setAttribute(_key,value){this.expanded=value}};
        const status={textContent:'',dataset:{}};
        const elements={deezerProviderEditor:editor,deezerPublicDownloadSessionStatus:status,
          deezerProviderToggle:toggle};
        const timers=new Map();let id=0,now=1_800_000,requests=0,fail=false,verified=false,providerLoads=0;
        const DateReal=Date,Clock=class extends DateReal{static now(){return now;}};
        const ctx=vm.createContext({console,Date:Clock,
          clearTimeout:key=>timers.delete(key),
          document:{getElementById:key=>elements[key]||null},
          window:{setTimeout:(fn,delay)=>{const key=++id;timers.set(key,{fn,delay});return key},
                  clearTimeout:key=>timers.delete(key)},
          fetch:async()=>{requests++;return fail?{ok:false}:{
            ok:true,json:async()=>({authenticated:verified,status:verified?'verified':'expired',
              expiresAtUtc:new DateReal(now-5000).toISOString()})}},
          getApiErrorMessage:async()=> 'status failed',
          updatePublicDownloadSessionValidity:()=>{},
          setProviderPanelExpanded:(button,section,expanded)=>{
            section.hidden=!expanded;button.textContent=expanded?'Done':'Edit providers';
            button.setAttribute('aria-expanded',expanded?'true':'false')},
          ensurePublicApiProvidersLoaded:async()=>{providerLoads++}});
        vm.runInContext(slice('const PUBLIC_API_PROVIDER_CONFIG =','const publicApiProviderStates')+
          slice('const publicApiProviderStates','function isTabPreferenceEnabled')+
          slice('function getPublicApiProviderState(','function normalizePublicApiProviderSummary')+
          slice('async function loadPublicDownloadSession(','function updatePublicDownloadSessionValidity')+
          slice('const PUBLIC_SESSION_REFRESH_MS','// The verification itself')+
          slice('async function startPublicDownloadVerification(config)','// One click covering every platform'),ctx);
        (async()=>{
          const state=vm.runInContext('getPublicApiProviderState("deezer")',ctx);
          state.sessionVisible=true;
          assert.equal(ctx.isPublicApiPanelVisible('deezer'),true,'collapsed editor must not hide session refresh');
          await ctx.refreshPublicDownloadSession('deezer','open');
          assert.match(status.textContent,/expired/i);
          assert.equal(editor.hidden,false,'existing Verify controls must surface in the provider row');
          assert.equal(toggle.expanded,'true');
          assert.equal(providerLoads,1);
          assert.equal([...timers.values()][0].delay,30000,'expired session uses bounded refresh cadence');
          editor.hidden=true;
          await ctx.refreshPublicDownloadSession('deezer','manual');
          assert.equal(editor.hidden,true,'polling must respect a user-dismissed provider section');
          pane.hidden=true;
          assert.equal(ctx.isPublicApiPanelVisible('deezer'),false);
          pane.hidden=false;verified=true;now+=30000;
          const pending=[...timers.values()][0];timers.clear();pending.fn();
          if(state.sessionPromise) await state.sessionPromise;
          assert.equal(requests,3);
          assert.equal(editor.hidden,true,'verified status does not expand the editor');
          verified=false;
          await ctx.refreshPublicDownloadSession('deezer','manual');
          assert.equal(editor.hidden,false,'a new verification-needed transition must surface Verify again');
          editor.hidden=true;
          pane.hidden=true;verified=true;
          await ctx.refreshPublicDownloadSession('deezer','manual');
          assert.equal(editor.hidden,true,'hidden tabs must not open on a background status response');
          verified=false;pane.hidden=false;
          await ctx.refreshPublicDownloadSession('deezer','open');
          assert.equal(editor.hidden,false,'returning to Deezer surfaces outstanding verification');
          verified=false;fail=true;
          await assert.rejects(()=>ctx.refreshPublicDownloadSession('deezer','manual'));
          assert.equal(editor.hidden,false,'a failed probe must not invent a verified state');
        })().catch(error=>{console.error(error);process.exitCode=1});
        """;
        var startInfo = new ProcessStartInfo("node") { RedirectStandardError = true };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(root!.FullName);
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void SessionTransitionDuringRead_QueuesExactlyOneTrailingRefresh()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml")))
            root = root.Parent;
        Assert.NotNull(root);

        const string script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        const slice=(start,end)=>{
          const a=source.indexOf(start),b=source.indexOf(end,a);
          assert.ok(a>=0&&b>a,'missing JS marker '+start);
          return source.slice(a,b);
        };
        let now=1_800_000,resolvers=[],verified=false,calls=0;
        const timers=new Map();let id=0;
        const RealDate=Date,Clock=class extends RealDate{static now(){return now;}};
        const status={textContent:'',dataset:{}};
        const pane={hidden:false},editor={hidden:false,closest:()=>pane};
        const elements={'qobuzPublicDownloadSessionStatus':status,'qobuzProviderEditor':editor};
        const ctx=vm.createContext({console,Date:Clock,
          clearTimeout:key=>timers.delete(key),
          document:{getElementById:key=>elements[key]||null,addEventListener:()=>{},hidden:false},
          window:{setTimeout:(fn,delay)=>{const key=++id;timers.set(key,{fn,delay});return key},
                  clearTimeout:key=>timers.delete(key),addEventListener:()=>{}},
          setTimeout:(fn,delay)=>{const key=++id;timers.set(key,{fn,delay});return key},
          fetch:()=>{calls++;return new Promise(resolve=>resolvers.push(()=>resolve({
            ok:true,json:async()=>({authenticated:verified,status:verified?'verified':'expired',
              expiresAtUtc:new RealDate(now+3600000).toISOString(),checkedAtUtc:new RealDate(now).toISOString()})})))},
          getApiErrorMessage:async()=> 'status failed',
          updatePublicDownloadSessionValidity:()=>{},
          setProviderPanelExpanded:()=>{}});
        vm.runInContext(
          slice('const PUBLIC_API_PROVIDER_CONFIG =','const publicApiProviderStates')+
          slice('const publicApiProviderStates','function isTabPreferenceEnabled')+
          slice('function getPublicApiProviderState(','function normalizePublicApiProviderSummary')+
          slice('async function loadPublicDownloadSession(','function updatePublicDownloadSessionValidity')+
          slice('const PUBLIC_SESSION_REFRESH_MS','// The verification itself'),ctx);
        (async()=>{
          const state=vm.runInContext('getPublicApiProviderState("qobuz")',ctx);
          state.sessionVisible=true;
          const first=ctx.refreshPublicDownloadSession('qobuz','open');
          assert.equal(calls,1,'first read starts one fetch');
          // A distinct server-side transition arrives while that read is still in flight.
          now+=2000;verified=true;
          ctx.requestPublicSessionRefresh('qobuz','open');
          assert.equal(calls,1,'the in-flight read must not be duplicated immediately');
          resolvers[0]();
          await first;
          await new Promise(resolve=>setImmediate(resolve));
          assert.equal(calls,2,'exactly one trailing read must follow the settled read');
          resolvers[1]();
          if(state.sessionPromise) await state.sessionPromise;
          await new Promise(resolve=>setImmediate(resolve));
          assert.equal(calls,2,'no further read is queued after the trailing read');
          assert.match(status.textContent,/locally available/i,'the panel converges on the recovered local session state');
        })().catch(error=>{console.error(error);process.exitCode=1});
        """;
        var startInfo = new ProcessStartInfo("node") { RedirectStandardError = true };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(root!.FullName);
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void DeezerProviderToggle_CanTurnOnAndOff_WhilePendingMutationIsLocked()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml")))
            root = root.Parent;
        Assert.NotNull(root);

        const string script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        const start=source.indexOf('function createPublicApiProviderRow(');
        const end=source.indexOf('function formatPublicApiProviderHealth(',start);
        assert.ok(start>=0&&end>start);
        const element=(tag)=>({tag,children:[],dataset:{},className:'',textContent:'',
          append(...items){this.children.push(...items)},setAttribute(){}});
        const ctx=vm.createContext({document:{createElement:element},
          PUBLIC_API_PROVIDER_CONFIG:{qobuz:{label:'Qobuz'},tidal:{label:'Tidal'},amazonmusic:{label:'Amazon Music'},deezer:{label:'Deezer'}},
          formatPublicApiProviderDetail:()=>'',isPublicApiProviderCoolingDown:()=>false,
          resolvePublicApiCooldownHealth:()=>'',formatPublicApiProviderHealth:()=> 'Unknown'});
        vm.runInContext(source.slice(start,end),ctx);
        const toggle=(platformId,enabled,pending=false)=>{
          const row=ctx.createPublicApiProviderRow(
            {platformId,label:platformId,verificationProviderId:'zarz-api'},
            {id:'zarz-api',name:'',enabled,status:enabled?'online':'disabled'},
            true,false,pending);
          return row.children[1].children[1].children[0];
        };
        assert.equal(toggle('deezer',false).disabled,false,'a disabled Deezer provider can be enabled');
        assert.equal(toggle('deezer',false).checked,false);
        assert.equal(toggle('deezer',true).disabled,false,'an existing Deezer provider can still be disabled');
        assert.equal(toggle('deezer',true).checked,true);
        assert.equal(toggle('qobuz',false).disabled,false,'other providers are unchanged');
        assert.equal(toggle('tidal',false).disabled,false);
        assert.equal(toggle('amazonmusic',false).disabled,false);
        assert.equal(toggle('deezer',false,true).disabled,true,'an enable request locks the switch while pending');
        assert.equal(toggle('deezer',true,true).disabled,true,'pending mutations stay locked');
        const providerRow=(platformId,enabled,sessionValid)=>{
          return ctx.createPublicApiProviderRow(
            {platformId,label:platformId,verificationProviderId:'zarz-api'},
            {id:'zarz-api',name:'',enabled,status:enabled?'online':'disabled'},
            sessionValid,false,false);
        };
        const sessionBadgeText=row=>row.children[1].children[0].children[2].children[1].textContent;
        const controlCount=row=>row.children[1].children.length;
        assert.equal(sessionBadgeText(providerRow('deezer',false,false)),'Disabled');
        assert.equal(sessionBadgeText(providerRow('deezer',false,true)),'Disabled','a verified session is not surfaced while the provider is disabled');
        assert.equal(controlCount(providerRow('deezer',false,false)),2,'disabled Deezer renders no Verify buttons');
        assert.equal(sessionBadgeText(providerRow('deezer',true,false)),'Not verified');
        assert.equal(controlCount(providerRow('deezer',true,false)),4,'enabled unverified Deezer renders Verify and Verify all');
        assert.equal(sessionBadgeText(providerRow('qobuz',false,true)),'Disabled');
        assert.equal(controlCount(providerRow('tidal',false,false)),2,'disabled providers render no verification controls');
        """;
        var startInfo = new ProcessStartInfo("node") { RedirectStandardError = true };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(root!.FullName);
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void DisabledDeezerPanel_DoesNotSurfaceVerificationOrPollSession()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "Views", "Login", "Index.cshtml")))
            root = root.Parent;
        Assert.NotNull(root);

        const string script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/Views/Login/Index.cshtml','utf8');
        const slice=(start,end)=>{
          const a=source.indexOf(start),b=source.indexOf(end,a);
          assert.ok(a>=0&&b>a,'missing JS marker '+start);
          return source.slice(a,b);
        };
        const pane={hidden:false},editor={hidden:true,closest:()=>pane};
        const toggle={textContent:'Edit providers',setAttribute(_key,value){this.expanded=value}};
        const status={textContent:'',dataset:{}};
        const elements={deezerProviderEditor:editor,deezerPublicDownloadSessionStatus:status,
          deezerProviderToggle:toggle};
        const timers=new Map();let id=0,now=1_800_000,requests=0;
        const DateReal=Date,Clock=class extends DateReal{static now(){return now;}};
        const ctx=vm.createContext({console,Date:Clock,
          clearTimeout:key=>timers.delete(key),
          document:{getElementById:key=>elements[key]||null},
          window:{setTimeout:(fn,delay)=>{const key=++id;timers.set(key,{fn,delay});return key},
                  clearTimeout:key=>timers.delete(key),addEventListener:()=>{}},
          fetch:async()=>{requests++;return {ok:true,json:async()=>({
            authenticated:false,status:'expired',
            expiresAtUtc:new DateReal(now-5000).toISOString()})}},
          getApiErrorMessage:async()=> 'status failed',
          updatePublicDownloadSessionValidity:()=>{},
          setProviderPanelExpanded:(button,section,expanded)=>{
            section.hidden=!expanded;button.textContent=expanded?'Done':'Edit providers';
            button.setAttribute('aria-expanded',expanded?'true':'false')},
          ensurePublicApiProvidersLoaded:async()=>{}});
        vm.runInContext(slice('const PUBLIC_API_PROVIDER_CONFIG =','const publicApiProviderStates')+
          slice('const publicApiProviderStates','function isTabPreferenceEnabled')+
          slice('function getPublicApiProviderState(','function normalizePublicApiProviderSummary')+
          slice('async function loadPublicDownloadSession(','function updatePublicDownloadSessionValidity')+
          slice('const PUBLIC_SESSION_REFRESH_MS','// The verification itself'),ctx);
        (async()=>{
          const state=vm.runInContext('getPublicApiProviderState("deezer")',ctx);
          state.sessionVisible=true;
          state.providers=[{id:'zarz-api',enabled:false}];
          await ctx.refreshPublicDownloadSession('deezer','open');
          assert.match(status.textContent,/disabled/i,'disabled Deezer reports disabled, not expired or verified');
          assert.equal(editor.hidden,true,'verification must not auto-open a disabled provider section');
          assert.equal(timers.size,0,'a disabled provider must not poll its session');
          state.providers=[{id:'zarz-api',enabled:true}];
          now+=1000;
          await ctx.refreshPublicDownloadSession('deezer','manual');
          assert.equal(editor.hidden,false,'enabling Deezer surfaces outstanding verification again');
          assert.equal(timers.size,1,'an enabled provider resumes session polling');
          assert.equal([...timers.values()][0].delay,30000);
        })().catch(error=>{console.error(error);process.exitCode=1});
        """;
        var startInfo = new ProcessStartInfo("node") { RedirectStandardError = true };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(root!.FullName);
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }
}
