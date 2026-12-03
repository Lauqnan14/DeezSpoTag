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
}
