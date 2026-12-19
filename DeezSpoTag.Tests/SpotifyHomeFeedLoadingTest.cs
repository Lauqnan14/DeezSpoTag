using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Hubs;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[CollectionDefinition(nameof(SpotifyHomeFeedLoadingCollection), DisableParallelization = true)]
public sealed class SpotifyHomeFeedLoadingCollection
{
}

/// <summary>
/// Regressions for the Spotify homepage loading/cache gaps. The browser-side checks drive the
/// real home-index.js functions through the repository's Node vm harness; the API checks drive the
/// real controller with HTTP/cache fixtures.
/// </summary>
[Collection(nameof(SpotifyHomeFeedLoadingCollection))]
public sealed class SpotifyHomeFeedFrontendLoadingTest
{
    private const string JsHarness = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const root=process.argv[1];
        const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/home-index.js','utf8');
        let search='';
        const fetchCalls=[];
        const container={innerHTML:'',querySelector:()=>null,querySelectorAll:()=>[],insertAdjacentHTML:()=>{}};
        let baseSections=[{title:'Discover',items:[{title:'Base'}]}];
        let fullRenders=0,categoryRenders=0,syncCalls=0;
        const ctx=vm.createContext({
          console:{warn:()=>{},log:()=>{},error:console.error},URL,URLSearchParams,Date,Map,Set,Promise,Error,JSON,String,Number,Array,Object,setTimeout,clearTimeout,
          location:{origin:'https://app.test',get search(){return search}},
          document:{getElementById:id=>id==='home-sections'?container:null,querySelector:()=>null},
          getBrowserTimeZone:()=>'UTC',
          fetch:async url=>{fetchCalls.push(String(url));throw Error('unexpected '+url)},
          loadHomeCategories:async()=>{},loadAudiomackHome:async()=>{},loadAppleHomeSections:async()=>{},loadYouTubeHomeTrending:async()=>{},loadYouTubeHomeSections:async()=>{},
          fetchHomeSections:async()=>baseSections,
          renderHomeSectionsWithLazyImages:sections=>{fullRenders++;ctx.syncHomeTrendingPlaybackFromSession();container.innerHTML='<div data-render>'+sections.map(s=>String(s.title||'')+':'+(s.items||[]).map(i=>String(i.name||i.title||'')).join(',')).join('|')+'</div>';},
          refreshHomeCategories:()=>{categoryRenders++;},
          syncHomeTrendingPlaybackFromSession:()=>{syncCalls++;},
          observeLazyImages:()=>{},observeHomeDeferredRows:()=>{}
        });
        vm.runInContext("let homeLoadRequestSeq=1,homeLatestSections=[],homeBaseSections=[],homeAppleStatus='ready',homeSpotifyStatus='loading',homeTrendingProvider='spotify',spotifyHomeSections=[],spotifyHomeCategories=[],homeAppleCategories=[],homeYouTubeCategories=[],homeSpotifyAccountKey='',homeSpotifyFeedStamp=0;const homeCategoryStatus={apple:'ready',ytmusic:'ready',spotify:'loading'};",ctx);
        function load(name){const m=source.match(new RegExp('(?:async )?function '+name+'\\('));assert(m,name+' missing');const start=m.index,end=source.slice(start+m[0].length).search(/\n(?:async )?function /);vm.runInContext(source.slice(start,end<0?undefined:start+m[0].length+end),ctx);}
        ['fetchSpotifyHomeJson','fetchSpotifyHomeEnhancements','settleHomeEnhancement','applySpotifyHomeEnhancements','applySpotifyHomeCategories','mapSpotifyHomeCategories','mergeSpotifySectionsIntoHomeSections','loadHomeData'].forEach(load);
        function withTimeout(promise,message){return Promise.race([promise,new Promise((_,reject)=>setTimeout(()=>reject(Error(message)),700))]);}
        function sectionsReply(song){return{ok:true,json:async()=>({sections:[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:song,id:song}]}]})};}
        function categoriesReply(){return{ok:true,json:async()=>({categories:[{id:'pop',name:'Pop'}]})};}
        function done(){if(process.exitCode)throw Error('node test reported failure');}
        """;

    private static void Run(string repoRoot, string body)
    {
        var start = new ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(JsHarness + "\n" + body);
        start.ArgumentList.Add(repoRoot);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "home-index.js")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        return root.FullName;
    }

    [Fact]
    public void SectionsRenderImmediatelyWhileCategoriesRemainStalled()
    {
        Run(RepoRoot(), """
            let releaseCategories;
            const gate=new Promise(resolve=>releaseCategories=resolve);
            ctx.fetch=async url=>{
              if(String(url).includes('/sections'))return sectionsReply('Song A');
              await gate; return categoriesReply();
            };
            (async()=>{
              const pending=ctx.fetchSpotifyHomeEnhancements(false);
              await withTimeout(ctx.applySpotifyHomeEnhancements(pending,[{title:'Discover'}],1),'sections were blocked by the stalled categories request');
              assert(container.innerHTML.includes('Song A'),'successful sections must render before categories finish');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
              assert.equal(vm.runInContext('homeCategoryStatus.spotify',ctx),'loading');
              releaseCategories();
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void CategoryFailureKeepsSuccessfulSectionsVisible()
    {
        Run(RepoRoot(), """
            ctx.fetch=async url=>{
              if(String(url).includes('/sections'))return sectionsReply('Song B');
              throw Error('browse unavailable');
            };
            (async()=>{
              const pending=ctx.fetchSpotifyHomeEnhancements(false);
              await withTimeout(ctx.applySpotifyHomeEnhancements(pending,[{title:'Discover'}],1),'category failure blocked section rendering');
              assert(container.innerHTML.includes('Song B'));
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready','a category failure must not mark songs unavailable');
              assert.equal(vm.runInContext('homeCategoryStatus.spotify',ctx),'error');
              assert.equal(vm.runInContext('spotifyHomeCategories.length',ctx),0);
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void SectionFailureKeepsCategoriesUsableAndReportsAccurateState()
    {
        Run(RepoRoot(), """
            ctx.fetch=async url=>{
              if(String(url).includes('/sections'))throw Error('sections unavailable');
              return categoriesReply();
            };
            (async()=>{
              const pending=ctx.fetchSpotifyHomeEnhancements(false);
              await withTimeout(ctx.applySpotifyHomeEnhancements(pending,[{title:'Discover'}],1),'section failure blocked category handling');
              await withTimeout(new Promise(resolve=>setImmediate(resolve)),'category handler stalled');
              assert.equal(vm.runInContext('spotifyHomeCategories.length',ctx),1,'categories remain usable');
              assert.equal(vm.runInContext('homeCategoryStatus.spotify',ctx),'ready');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'error');
              assert.equal(categoryRenders>0,true,'categories must be redrawn independently');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void RefreshStartKeepsExistingRowsAndProviderWithoutLoadingPlaceholder()
    {
        Run(RepoRoot(), """
            vm.runInContext("homeLatestSections=[{title:'Discover'}];spotifyHomeSections=[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Song Old'}]}];homeSpotifyStatus='ready';homeCategoryStatus.spotify='ready';homeTrendingProvider='apple';",ctx);
            let releaseSections;
            const gate=new Promise(resolve=>releaseSections=resolve);
            ctx.fetch=async url=>{
              fetchCalls.push(String(url));
              if(String(url).includes('/sections')){await gate;return sectionsReply('Song New');}
              return categoriesReply();
            };
            const captured=[];
            const original=ctx.applySpotifyHomeEnhancements;
            ctx.applySpotifyHomeEnhancements=(...args)=>{const p=original(...args);captured.push(p);return p;};
            search='?refresh=1';
            (async()=>{
              await withTimeout(ctx.loadHomeData(),'refresh start blocked on the sections response');
              assert(container.innerHTML.includes('Song Old'),'rows must remain while refresh is in flight');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
              assert.equal(vm.runInContext('homeTrendingProvider',ctx),'apple');
              assert(!container.innerHTML.includes('Loading Spotify'),'no misleading loading placeholder when content exists');
              releaseSections();
              await withTimeout(Promise.all(captured),'refresh completion stalled');
              assert(container.innerHTML.includes('Song New'),'new rows must replace old ones');
              assert(!container.innerHTML.includes('Song Old'));
              assert.equal((container.innerHTML.match(/Trending Songs/g)||[]).length,1,'no duplicated sections');
              assert.equal(vm.runInContext('homeTrendingProvider',ctx),'apple');
              assert(syncCalls>0,'playback state must be restored after rows update');
              const sectionsCall=fetchCalls.find(u=>u.includes('/api/spotify/home-feed/sections'));
              assert(sectionsCall&&sectionsCall.includes('refresh=true'),'explicit refresh must reach the sections endpoint');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void FailedRefreshRetainsLastSuccessfulSpotifyRows()
    {
        Run(RepoRoot(), """
            vm.runInContext("homeLatestSections=[{title:'Discover'}];spotifyHomeSections=[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Song Old'}]}];homeSpotifyStatus='ready';homeCategoryStatus.spotify='ready';",ctx);
            ctx.fetch=async url=>{
              if(String(url).includes('/sections'))throw Error('refresh failed');
              return categoriesReply();
            };
            const captured=[];
            const original=ctx.applySpotifyHomeEnhancements;
            ctx.applySpotifyHomeEnhancements=(...args)=>{const p=original(...args);captured.push(p);return p;};
            search='?refresh=1';
            (async()=>{
              await ctx.loadHomeData();
              await withTimeout(Promise.all(captured),'failed refresh stalled');
              assert(container.innerHTML.includes('Song Old'),'last successful rows must survive a failed refresh');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
              assert(!container.innerHTML.includes('Loading Spotify'));
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void OlderRequestFinishingLastCannotOverwriteNewerContent()
    {
        Run(RepoRoot(), """
            (async()=>{
              function deferred(){let resolve;const promise=new Promise(r=>resolve=r);return{promise,resolve};}
              const older=deferred(),newer=deferred();
              vm.runInContext('homeLoadRequestSeq=2',ctx);
              const base=[{title:'Discover'}];
              const oldPromise=ctx.applySpotifyHomeEnhancements({sections:older.promise,categories:Promise.resolve({categories:[]})},base,1);
              const newPromise=ctx.applySpotifyHomeEnhancements({sections:newer.promise,categories:Promise.resolve({categories:[]})},base,2);
              newer.resolve({sections:[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Newer'}]}]});
              await withTimeout(newPromise,'newer response stalled');
              older.resolve({sections:[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Older'}]}]});
              await withTimeout(oldPromise,'older response stalled');
              assert(container.innerHTML.includes('Newer'));
              assert(!container.innerHTML.includes('Older'),'stale response overwrote newer content');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void SupplementalUpdateMergesOnceAndKeepsProviderAndPlayback()
    {
        Run(RepoRoot(), """
            load('mergeSpotifySupplementalSections');
            vm.runInContext("homeSpotifyAccountKey='acct-1';homeSpotifyFeedStamp=100;homeTrendingProvider='apple';homeLatestSections=[{title:'Base Row',items:[]},{title:'Trending Songs',items:[{name:'Old Song'}]}];",ctx);
            const ok=ctx.mergeSpotifySupplementalSections({accountKey:'acct-1',fetchedAt:200,sections:[{title:'Trending Songs',source:'spotify',items:[{source:'spotify',name:'New Song'}]}]});
            assert.equal(ok,true);
            assert(container.innerHTML.includes('New Song'));
            assert(!container.innerHTML.includes('Old Song'));
            assert.equal((container.innerHTML.match(/Trending Songs/g)||[]).length,1);
            assert.equal(vm.runInContext('homeTrendingProvider',ctx),'apple');
            assert(syncCalls>0,'playback state must be restored after a supplemental update');
            assert.equal(ctx.mergeSpotifySupplementalSections({accountKey:'other-account',fetchedAt:300,sections:[{title:'X',items:[]}]}),false,'another account must be ignored');
            assert.equal(ctx.mergeSpotifySupplementalSections({accountKey:'acct-1',fetchedAt:150,sections:[{title:'Y',items:[]}]}),false,'an older update must be ignored');
            """);
    }

    [Fact]
    public void TrendingTileRendersValidatedSpotifySectionsInsteadOfPlaceholder()
    {
        Run(RepoRoot(), """
            load('renderHomeTrendingSectionContent');
            ctx.renderHomeTrendingSongItem=item=>`<song>${item.name}</song>`;
            vm.runInContext("homeTrendingProvider='spotify';homeSpotifyStatus='ready';spotifyHomeSections=[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Validated Song'}]}];",ctx);
            const html=ctx.renderHomeTrendingSectionContent();
            assert(html.includes('Validated Song'),'validated Spotify rows must be visible in the Trending tile');
            assert(!html.includes('Loading Spotify'),'no loading placeholder when rows are available');
            vm.runInContext("spotifyHomeSections=[];homeSpotifyStatus='loading';",ctx);
            const empty=ctx.renderHomeTrendingSectionContent();
            assert(empty.includes('Loading Spotify'),'placeholder remains for the genuine empty/loading case');
            """);
    }

    [Fact]
    public void ReadyCategoriesRenderBeforeStalledSectionsSettle()
    {
        Run(RepoRoot(), """
            let releaseSections;
            const gate=new Promise(resolve=>releaseSections=resolve);
            ctx.fetch=async url=>{
              if(String(url).includes('/sections')){await gate;return sectionsReply('Late Song');}
              return categoriesReply();
            };
            (async()=>{
              const pending=ctx.fetchSpotifyHomeEnhancements(false);
              const enhancement=ctx.applySpotifyHomeEnhancements(pending,[{title:'Discover'}],1);
              // Categories resolve immediately; sections are still deliberately stalled.
              await new Promise(resolve=>setImmediate(resolve));
              await new Promise(resolve=>setImmediate(resolve));
              await new Promise(resolve=>setImmediate(resolve));
              assert.equal(vm.runInContext('homeCategoryStatus.spotify',ctx),'ready','category status must be ready before sections settle');
              assert.equal(vm.runInContext('spotifyHomeCategories.length',ctx),1);
              assert(categoryRenders>0,'categories must render without waiting for sections');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'loading','sections remain pending');

              releaseSections();
              await withTimeout(enhancement,'sections did not settle after release');
              assert(container.innerHTML.includes('Late Song'));
              assert.equal((container.innerHTML.match(/Late Song/g)||[]).length,1,'no duplicated song rows');
              assert.equal(vm.runInContext('homeTrendingProvider',ctx),'spotify');
              assert(syncCalls>0,'playback state must be restored');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }

    [Fact]
    public void ExplicitRefreshSendsRefreshIntentToBothSpotifyEndpoints()
    {
        Run(RepoRoot(), """
            (async()=>{
              ctx.fetch=async url=>{fetchCalls.push(String(url));return{ok:true,json:async()=>({sections:[],categories:[]})}};
              ctx.fetchSpotifyHomeEnhancements(true);
              await new Promise(resolve=>setImmediate(resolve));
              const sections=fetchCalls.find(u=>u.includes('/api/spotify/home-feed/sections'));
              const browse=fetchCalls.find(u=>u.includes('/api/spotify/home-feed/browse'));
              assert(sections,'sections endpoint must be requested');
              assert(sections.includes('refresh=true'),'sections endpoint must receive the refresh flag');
              assert(browse&&browse.includes('refresh=true'),'browse endpoint must receive the refresh flag');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
    }
}

/// <summary>
/// Drives the real loadHomeData/fetchHomeSections path, including the Deezer "channels/explore"
/// request that the other harness intentionally stubs out.
/// </summary>
[Collection(nameof(SpotifyHomeFeedLoadingCollection))]
public sealed class SpotifyHomeFeedRealPathLoadingTest
{
    private const string RealPathHarness = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const root=process.argv[1];
        const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/home-index.js','utf8');
        const exploreFails=process.argv[2]==='fail';
        let releaseExplore;
        const exploreGate=new Promise(resolve=>releaseExplore=resolve);
        const fetchCalls=[],rendered=[];
        let categoryRefreshes=0,syncCalls=0;
        const categoryRow={dataset:{deezerItems:encodeURIComponent(JSON.stringify([{title:'Base Category'}]))}};
        const container={innerHTML:'',querySelector:sel=>sel.includes('[data-deezer-items]')?categoryRow:null,querySelectorAll:()=>[],insertAdjacentHTML:()=>{}};
        const ctx=vm.createContext({
          console:{warn:()=>{},log:()=>{},error:console.error},URL,URLSearchParams,Date,Map,Set,Promise,Error,JSON,String,Number,Array,Object,setTimeout,clearTimeout,
          location:{origin:'https://app.test',search:''},
          document:{getElementById:id=>id==='home-sections'?container:null,querySelector:sel=>sel.includes('#home-categories')?categoryRow:null},
          getBrowserTimeZone:()=>'UTC',
          fetch:async()=>{throw Error('fetch not configured')},
          loadHomeCategories:async()=>{},loadAudiomackHome:async()=>{},loadAppleHomeSections:async()=>{},loadYouTubeHomeTrending:async()=>{},loadYouTubeHomeSections:async()=>{},
          renderHomeSectionsWithLazyImages:sections=>{rendered.push(sections);ctx.syncHomeTrendingPlaybackFromSession();container.innerHTML='<div data-render>'+sections.map(s=>String(s.title||'')+':'+(s.items||[]).map(i=>String(i.name||i.title||'')).join(',')).join('|')+'</div>';},
          refreshHomeCategories:()=>{categoryRefreshes++;},
          renderHomeTrendingSectionContent:()=>'<div>placeholder</div>',
          syncHomeTrendingPlaybackFromSession:()=>{syncCalls++;},
          observeLazyImages:()=>{},observeHomeDeferredRows:()=>{},
          escapeHtml:String,renderTopGenresItem:i=>`<article>${i.title}</article>`
        });
        vm.runInContext("let homeLoadRequestSeq=0,homeLatestSections=[],homeAppleStatus='ready',homeSpotifyStatus='loading',homeTrendingProvider='spotify',spotifyHomeSections=[],spotifyHomeCategories=[],homeAppleCategories=[],homeYouTubeCategories=[],homeDeezerExploreCategories=null;const homeCategoryStatus={apple:'ready',ytmusic:'ready',spotify:'loading'};const homeAppleRefresh={intervalMs:28800000,loadedAt:0,retryAt:0,inFlight:null,timer:null};",ctx);
        function tryLoad(name){const m=source.match(new RegExp('(?:async )?function '+name+'\\('));if(!m)return false;const start=m.index,end=source.slice(start+m[0].length).search(/\n(?:async )?function /);vm.runInContext(source.slice(start,end<0?undefined:start+m[0].length+end),ctx);return true;}
        ['buildHomeRequestUrl','fetchHomeSections','fetchDeezerExploreCategories','applyDeezerExploreCategories','loadHomeData','fetchSpotifyHomeJson','fetchSpotifyHomeEnhancements','settleHomeEnhancement','applySpotifyHomeEnhancements','applySpotifyHomeCategories','mapSpotifyHomeCategories','mergeSpotifySectionsIntoHomeSections'].forEach(tryLoad);
        function withTimeout(promise,message){return Promise.race([promise,new Promise((_,reject)=>setTimeout(()=>reject(Error(message)),700))]);}
        const baseSections=[{title:'Discover',items:[{title:'Base'}]},{title:'Explore',items:[{title:'Base Category'}]}];
        const exploreSections=[{title:'categories',items:[{id:'explore-1',title:'Explore Category'}]}];
        ctx.fetch=async url=>{
          fetchCalls.push(String(url));
          if(String(url).includes('channel=channels')||String(url).includes('channels/explore')){
            if(exploreFails)throw Error('explore unavailable');
            await exploreGate;
            return {ok:true,json:async()=>({sections:exploreSections})};
          }
          if(String(url).includes('/api/spotify/home-feed/sections'))return {ok:true,json:async()=>({sections:[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Song From Spotify',id:'s1'}]}]})};
          if(String(url).includes('/api/spotify/home-feed/browse'))return {ok:true,json:async()=>({categories:[{id:'pop',name:'Pop'}]})};
          if(String(url).includes('/api/home'))return {ok:true,json:async()=>({sections:baseSections})};
          throw Error('unexpected '+url);
        };
        (async()=>{
          await withTimeout(ctx.loadHomeData(),'base render was blocked by the Deezer Explore request');
          await new Promise(resolve=>setImmediate(resolve));
          await new Promise(resolve=>setImmediate(resolve));
          assert(container.innerHTML.includes('Song From Spotify'),'a validated Spotify song must render while Explore is pending/failed');
          assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
          assert(!container.innerHTML.includes('Loading Spotify'),'no misleading loading placeholder while content exists');
          assert.equal((container.innerHTML.match(/Song From Spotify/g)||[]).length,1,'songs must not be duplicated');
          if(!exploreFails){
            releaseExplore();
            await new Promise(resolve=>setImmediate(resolve));
            await new Promise(resolve=>setImmediate(resolve));
            const items=JSON.parse(decodeURIComponent(categoryRow.dataset.deezerItems));
            assert(items.some(item=>item.title==='Explore Category'),'restored Explore categories must reach the rendered category row');
            assert(categoryRefreshes>0,'categories must be redrawn independently of songs');
          }
          assert.equal(vm.runInContext('homeTrendingProvider',ctx),'spotify');
          assert(syncCalls>0,'playback state must be restored after rendering');
          assert(fetchCalls.some(u=>u.includes('/api/home')&&!u.includes('channels')),'the real /api/home request must be issued');
        })().catch(e=>{console.error(e);process.exitCode=1});
        """;

    private static void Run(string mode)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "home-index.js")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        var start = new ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(RealPathHarness);
        start.ArgumentList.Add(root.FullName);
        start.ArgumentList.Add(mode);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void StalledDeezerExploreDoesNotBlockSpotifySongsOrCategories()
        => Run("stall");

    [Fact]
    public void FailedDeezerExploreDoesNotBlockSpotifySongs()
        => Run("fail");
}

/// <summary>
/// End-to-end independence regressions: these load and drive the real loadHomeData, base-feed
/// loader and Spotify handlers from home-index.js, with gates on /api/home and the Spotify
/// endpoints. Assertions are made BEFORE stalled requests are released.
/// </summary>
[Collection(nameof(SpotifyHomeFeedLoadingCollection))]
public sealed class SpotifyHomeFeedBaseIndependenceTest
{
    private const string IndependenceHarness = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const root=process.argv[1];
        const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/home-index.js','utf8');
        let baseMode='ok',sectionsMode='ok',browseMode='ok';
        let releaseBase,releaseSections;
        let baseGate=new Promise(resolve=>releaseBase=resolve);
        let sectionsGate=new Promise(resolve=>releaseSections=resolve);
        const fetchCalls=[],rendered=[];
        let categoryRefreshes=0,syncCalls=0,fullRenders=0,mounted=false,baseRequestNo=0;
        const categoryRow={dataset:{deezerItems:encodeURIComponent(JSON.stringify([{title:'Base Category'}]))},innerHTML:''};
        const container={innerHTML:'',querySelector:sel=>mounted&&sel.includes('[data-deezer-items]')?categoryRow:null,querySelectorAll:()=>[],insertAdjacentHTML:()=>{}};
        const ctx=vm.createContext({
          console:{warn:()=>{},log:()=>{},error:console.error},URL,URLSearchParams,Date,Map,Set,Promise,Error,JSON,String,Number,Array,Object,setTimeout,clearTimeout,
          location:{origin:'https://app.test',search:''},
          document:{getElementById:id=>id==='home-sections'?container:null,querySelector:sel=>mounted&&sel.includes('#home-categories')?categoryRow:null},
          getBrowserTimeZone:()=>'UTC',
          fetch:async()=>{throw Error('fetch not configured')},
          loadHomeCategories:async()=>{},loadAudiomackHome:async()=>{},loadAppleHomeSections:async()=>{},loadYouTubeHomeTrending:async()=>{},loadYouTubeHomeSections:async()=>{},
          renderHomeSectionsWithLazyImages:sections=>{
            fullRenders++;mounted=true;ctx.syncHomeTrendingPlaybackFromSession();
            let html='<div data-render>'+sections.map(s=>String(s.title||'')+':'+(s.items||[]).map(i=>String(i.name||i.title||'')).join(',')).join('|')+'</div>';
            const cats=vm.runInContext('spotifyHomeCategories',ctx)||[];
            if(cats.length)html+='<div class="home-categories">'+cats.map(c=>c.title||c.name).join(',')+'</div>';
            container.innerHTML=html;rendered.push(html);
          },
          refreshHomeCategories:()=>{categoryRefreshes++;},
          renderHomeTrendingSectionContent:()=>'<div>placeholder</div>',
          syncHomeTrendingPlaybackFromSession:()=>{syncCalls++;},
          observeLazyImages:()=>{},observeHomeDeferredRows:()=>{},
          escapeHtml:String,renderTopGenresItem:i=>`<article>${i.title}</article>`
        });
        vm.runInContext("let homeLoadRequestSeq=0,homeLatestSections=[],homeBaseSections=[],homeAppleStatus='ready',homeAppleSections=[],homeYouTubeSections=[],homeSpotifyStatus='loading',homeTrendingProvider='spotify',spotifyHomeSections=[],spotifyHomeCategories=[],homeAppleCategories=[],homeYouTubeCategories=[],homeDeezerExploreCategories=null;const homeCategoryStatus={apple:'ready',ytmusic:'ready',spotify:'loading'};const homeAppleRefresh={intervalMs:28800000,loadedAt:0,retryAt:0,inFlight:null,timer:null};",ctx);
        function load(name,optional){const m=source.match(new RegExp('(?:async )?function '+name+'\\('));if(!m){if(optional)return;assert(false,name+' missing');}const start=m.index,end=source.slice(start+m[0].length).search(/\n(?:async )?function /);vm.runInContext(source.slice(start,end<0?undefined:start+m[0].length+end),ctx);}
        ['buildHomeRequestUrl','fetchHomeSections','fetchDeezerExploreCategories','applyDeezerExploreCategories','loadHomeData','fetchSpotifyHomeJson','fetchSpotifyHomeEnhancements','settleHomeEnhancement','applySpotifyHomeEnhancements','applySpotifyHomeCategories','mapSpotifyHomeCategories','mergeSpotifySectionsIntoHomeSections'].forEach(name=>load(name));
        load('loadHomeBaseContent',true);
        ctx.fetch=async url=>{
          const u=String(url);fetchCalls.push(u);
          if(u.includes('channel=channels')||u.includes('channels/explore'))return{ok:true,json:async()=>({sections:[{title:'categories',items:[{id:'e1',title:'Explore Category'}]}]})};
          if(u.includes('/api/spotify/home-feed/sections')){
            if(sectionsMode==='fail')throw Error('sections down');
            if(sectionsMode==='stall')await sectionsGate;
            return{ok:true,json:async()=>({sections:[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Spotify Song'}]}]})};
          }
          if(u.includes('/api/spotify/home-feed/browse')){
            if(browseMode==='fail')throw Error('browse down');
            return{ok:true,json:async()=>({categories:[{id:'pop',name:'Pop'}]})};
          }
          if(u.includes('/api/home')){
            const number=++baseRequestNo;
            if(baseMode==='fail')throw Error('base down');
            if(baseMode==='stall')await baseGate;
            return{ok:true,json:async()=>({sections:[{title:'Base Row '+number,items:[{title:'Base Item'}]},{title:'Explore',items:[{title:'Base Category'}]}]})};
          }
          throw Error('unexpected '+u);
        };
        const tick=()=>new Promise(resolve=>setImmediate(resolve));
        const ticks=async()=>{await tick();await tick();await tick();await tick();};
        function withTimeout(promise,message){return Promise.race([promise,new Promise((_,reject)=>setTimeout(()=>reject(Error(message)),700))]);}
        const count=(needle)=>(container.innerHTML.match(new RegExp(needle,'g'))||[]).length;
        """;

    private static void Run(string body)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "DeezSpoTag.Web", "wwwroot", "js", "home-index.js")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        var start = new ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(IndependenceHarness + "\n" + body);
        start.ArgumentList.Add(root.FullName);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void StalledBaseDoesNotBlockReadySpotifySections()
        => Run("""
            (async()=>{
              baseMode='stall';
              const load=ctx.loadHomeData();
              await ticks();
              assert(container.innerHTML.includes('Spotify Song'),'Spotify songs must render while /api/home is stalled');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
              assert(!container.innerHTML.includes('Loading Spotify'));
              releaseBase();await withTimeout(load,'base load did not settle');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void FailedBasePreservesSuccessfulSpotifyContent()
        => Run("""
            (async()=>{
              baseMode='fail';
              await withTimeout(ctx.loadHomeData(),'base failure blocked the page load');
              await ticks();
              assert(container.innerHTML.includes('Spotify Song'),'Spotify content must survive a base failure');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
              assert(!container.innerHTML.includes('Failed to load home sections'),'base failure must not replace provider rows with the global error');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void SpotifyRenderedFirstAndBaseLaterAppearsOnce()
        => Run("""
            (async()=>{
              baseMode='stall';
              const load=ctx.loadHomeData();
              await ticks();
              assert(container.innerHTML.includes('Spotify Song'));
              assert.equal(count('Spotify Song'),1);
              releaseBase();await withTimeout(load,'base load did not settle');
              await ticks();
              assert(container.innerHTML.includes('Base Row'),'base rows must appear after the late response');
              assert.equal(count('Base Row'),1,'base rows must not be duplicated');
              assert.equal(count('Spotify Song'),1,'Spotify rows must not be erased or duplicated');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void BaseRenderedFirstAndSpotifyLaterMergesOnce()
        => Run("""
            (async()=>{
              sectionsMode='stall';
              const load=ctx.loadHomeData();
              await withTimeout(load,'base load blocked');
              await ticks();
              assert(container.innerHTML.includes('Base Row'));
              assert(!container.innerHTML.includes('Spotify Song'),'songs are still pending');
              releaseSections();await ticks();
              assert(container.innerHTML.includes('Spotify Song'),'Spotify songs must merge into the rendered base feed');
              assert.equal(count('Spotify Song'),1);
              assert.equal(count('Base Row'),1);
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void ReadyCategoriesProcessWhileBaseAndSectionsStall()
        => Run("""
            (async()=>{
              baseMode='stall';sectionsMode='stall';
              const load=ctx.loadHomeData();
              await ticks();
              assert.equal(vm.runInContext('homeCategoryStatus.spotify',ctx),'ready');
              assert.equal(vm.runInContext('spotifyHomeCategories.length',ctx),1);
              assert(!container.innerHTML.includes('Pop'),'no container exists yet; categories are held in state');
              releaseSections();await ticks();
              assert(container.innerHTML.includes('Pop')||categoryRefreshes>0,'categories must render once a container exists');
              releaseBase();await withTimeout(load,'base load did not settle');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void RefreshKeepsExistingContentVisible()
        => Run("""
            (async()=>{
              vm.runInContext("homeLatestSections=[{title:'Base Row'},{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Old Song'}]}];homeBaseSections=[{title:'Base Row'}];spotifyHomeSections=[{source:'spotify',title:'Trending Songs',items:[{source:'spotify',name:'Old Song'}]}];homeSpotifyStatus='ready';",ctx);
              baseMode='stall';sectionsMode='stall';
              const load=ctx.loadHomeData();
              await ticks();
              assert(container.innerHTML.includes('Old Song'),'existing rows must remain during refresh');
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'ready');
              releaseBase();await withTimeout(load,'base load did not settle');
              await ticks();
              assert(container.innerHTML.includes('Base Row'));
              assert.equal(count('Old Song'),1);
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void OlderLoadCompletesAfterNewerAndIsIgnored()
        => Run("""
            (async()=>{
              baseMode='stall';
              const first=ctx.loadHomeData();
              const olderGate=baseGate,olderRelease=releaseBase;
              baseGate=new Promise(resolve=>releaseBase=resolve);
              const second=ctx.loadHomeData();
              olderRelease();await ticks();
              await withTimeout(first,'older load did not settle');
              assert(!container.innerHTML.includes('Base Row 1'),'older base response must not render');
              releaseBase();await withTimeout(second,'newer load did not settle');
              await ticks();
              assert(container.innerHTML.includes('Base Row 2'),'newer base response must render');
              assert(!container.innerHTML.includes('Base Row 1'),'older base response must never overwrite newer content');
              assert.equal(count('Base Row'),1);
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void AllSourcesFailReportsAccurateEmptyState()
        => Run("""
            (async()=>{
              baseMode='fail';sectionsMode='fail';browseMode='fail';
              await withTimeout(ctx.loadHomeData(),'failed load blocked');
              await ticks();
              assert.equal(vm.runInContext('homeSpotifyStatus',ctx),'error');
              assert.equal(vm.runInContext('homeCategoryStatus.spotify',ctx),'error');
              assert(container.innerHTML.includes('Failed to load home sections'),'a genuine total failure still reports the empty state');
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);

    [Fact]
    public void RowsUpdateKeepsProviderAndPlaybackControls()
        => Run("""
            (async()=>{
              vm.runInContext("homeTrendingProvider='apple';",ctx);
              sectionsMode='stall';
              const load=ctx.loadHomeData();
              await withTimeout(load,'base load blocked');
              await ticks();
              releaseSections();await ticks();
              assert.equal(vm.runInContext('homeTrendingProvider',ctx),'apple');
              assert(syncCalls>0,'playback state must be restored after rows update');
              assert.equal(count('Spotify Song'),1);
            })().catch(e=>{console.error(e);process.exitCode=1});
            """);
}

[Collection(nameof(SpotifyHomeFeedLoadingCollection))]
public sealed class SpotifyHomeFeedCacheLoadingTest
{
    [Fact]
    public async Task PersistedFeedIsRestoredAfterMemoryStateIsRecreated()
    {
        var fixture = new Fixture();
        var previousRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", fixture.DataRoot);
            var controller = fixture.CreateController();
            var sections = new List<object>
            {
                new { title = "Made for you", items = new[] { new { name = "Persisted Song", id = "1", type = "track", source = "spotify" } } }
            };
            var store = typeof(SpotifyHomeFeedApiController)
                .GetMethod("StoreHomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(string), typeof(string), typeof(List<object>) }, null)!;
            store.Invoke(null, new object[] { "default", "Greeting", sections });

            var persistedFiles = Directory.GetFiles(fixture.DataRoot, "home-feed-*.json", SearchOption.AllDirectories);
            Assert.NotEmpty(persistedFiles);

            // Simulate a fresh process: keep the persisted files but drop the in-memory cache.
            var cache = (System.Collections.IDictionary)typeof(SpotifyHomeFeedApiController)
                .GetField("HomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            lock (cache.SyncRoot) { cache.Clear(); }
            // Upstream stays stalled: the response must come entirely from restored content.

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var restored = await controller.GetHomeFeedSections(null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            sw.Stop();
            Console.WriteLine($"RESTORED_CACHE_RESPONSE_MS={sw.ElapsedMilliseconds}");
            AssertOkWithSong(restored, "Persisted Song");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousRoot);
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task SupplementalUpdateIsTargetedToOnlyTheOwningAccountGroup()
    {
        var fixture = new Fixture();
        try
        {
            var sections = new List<object>
            {
                new { title = "Trending songs", items = new[] { new { name = "Account Song", id = "1", type = "track", source = "spotify" } } }
            };
            var publish = typeof(SpotifyHomeFeedApiController)
                .GetMethod("PublishSupplementalUpdateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var aliceHub = new RecordingHubContext();
            var aliceController = CreateController(fixture, aliceHub);
            await ((Task)publish.Invoke(aliceController, new object[] { "user_alice_accountA", sections })!);
            Assert.Equal(new[] { "Group:spotify-home-feed:user_alice_accountA" }, aliceHub.Targets);
            Assert.DoesNotContain("All", aliceHub.Targets);
            var alicePayload = Assert.Single(aliceHub.Messages);
            Assert.Equal("spotifyHomeFeedUpdated", alicePayload.Method);
            using var aliceJson = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Serialize(alicePayload.Args[0]));
            Assert.Equal("user_alice_accountA", aliceJson.RootElement.GetProperty("accountKey").GetString());

            var bobHub = new RecordingHubContext();
            var bobController = CreateController(fixture, bobHub);
            await ((Task)publish.Invoke(bobController, new object[] { "user_bob_accountB", sections })!);
            Assert.Equal(new[] { "Group:spotify-home-feed:user_bob_accountB" }, bobHub.Targets);
            Assert.DoesNotContain("Group:spotify-home-feed:user_alice_accountA", bobHub.Targets);
            Assert.DoesNotContain("All", bobHub.Targets);
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    private static SpotifyHomeFeedApiController CreateController(Fixture fixture, RecordingHubContext hub)
    {
        var collaborators = new SpotifyHomeFeedCollaborators
        {
            PathfinderClient = fixture.Pathfinder,
            SettingsService = fixture.Settings,
            BlobService = fixture.BlobService,
            PlatformAuthService = fixture.PlatformAuth,
            UserAuthStore = fixture.AuthStore,
            UserContextAccessor = fixture.User
        };
        return new SpotifyHomeFeedApiController(
            collaborators,
            NullLogger<SpotifyHomeFeedApiController>.Instance,
            fixture.Environment,
            hub);
    }

    internal sealed class RecordingHubContext : IHubContext<CrossDeviceSyncHub>, IHubContext
    {
        public List<string> Targets { get; } = new();
        public List<(string Method, object?[] Args)> Messages { get; } = new();
        public IHubClients Clients { get; }
        public IGroupManager Groups { get; } = new NoopGroupManager();
        public IHubContext GlobalHubContext => this;

        public RecordingHubContext() => Clients = new RecordingHubClients(this);

        private sealed class RecordingHubClients(RecordingHubContext owner) : IHubClients
        {
            public IClientProxy All => new Proxy(owner, "All");
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new Proxy(owner, "AllExcept");
            public IClientProxy Client(string connectionId) => new Proxy(owner, "Client:" + connectionId);
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new Proxy(owner, "Clients");
            public IClientProxy Group(string groupName) => new Proxy(owner, "Group:" + groupName);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new Proxy(owner, "GroupExcept:" + groupName);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy(owner, "Groups");
            public IClientProxy User(string userId) => new Proxy(owner, "User:" + userId);
            public IClientProxy Users(IReadOnlyList<string> userIds) => new Proxy(owner, "Users");
        }

        private sealed class Proxy(RecordingHubContext owner, string target) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                owner.Targets.Add(target);
                owner.Messages.Add((method, args));
                return Task.CompletedTask;
            }
        }

        private sealed class NoopGroupManager : IGroupManager
        {
            public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
                => Task.CompletedTask;
            public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
                => Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CacheDisabledNeitherReadsNorWritesPersistedFeed()
    {
        var fixture = new Fixture(cacheEnabled: false);
        var previousRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", fixture.DataRoot);
            var sections = new List<object>
            {
                new { title = "Made for you", items = new[] { new { name = "Disabled Cache Song", id = "1", type = "track", source = "spotify" } } }
            };
            var enabledFlag = typeof(SpotifyHomeFeedApiController)
                .GetField("PersistedHomeFeedEnabled", BindingFlags.Static | BindingFlags.NonPublic)!;
            enabledFlag.SetValue(null, true);
            typeof(SpotifyHomeFeedApiController)
                .GetMethod("StoreHomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(string), typeof(string), typeof(List<object>) }, null)!
                .Invoke(null, new object[] { "default", "Greeting", sections });
            var path = Path.Join(fixture.DataRoot, "spotify", "home-feed-persisted-default.json");
            Assert.True(File.Exists(path));

            var cache = (System.Collections.IDictionary)typeof(SpotifyHomeFeedApiController)
                .GetField("HomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            lock (cache.SyncRoot) { cache.Clear(); }
            var controller = fixture.CreateController();
            await Assert.ThrowsAsync<TimeoutException>(() => controller.GetHomeFeedSections(null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromMilliseconds(400)));
            Assert.True(File.Exists(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousRoot);
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task CorruptPersistedFeedIsIgnoredSafely()
    {
        var fixture = new Fixture();
        var previousRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", fixture.DataRoot);
            var path = Path.Join(fixture.DataRoot, "spotify", "home-feed-persisted-default.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "{ not json");
            var controller = fixture.CreateController();
            fixture.Handler.Release();
            var result = await controller.GetHomeFeedSections(null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.NotNull(ok.Value);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousRoot);
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task ClearCacheRemovesMemoryAndPersistedFeed()
    {
        var fixture = new Fixture();
        var previousRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", fixture.DataRoot);
            var sections = new List<object>
            {
                new { title = "Made for you", items = new[] { new { name = "Clear Me", id = "1", type = "track", source = "spotify" } } }
            };
            typeof(SpotifyHomeFeedApiController)
                .GetMethod("StoreHomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(string), typeof(string), typeof(List<object>) }, null)!
                .Invoke(null, new object[] { "default", "Greeting", sections });
            Assert.NotEmpty(Directory.GetFiles(fixture.DataRoot, "home-feed-persisted-*.json", SearchOption.AllDirectories));

            SpotifyHomeFeedApiController.ClearRuntimeAndPersistedCaches();

            Assert.Empty(Directory.GetFiles(fixture.DataRoot, "home-feed-persisted-*.json", SearchOption.AllDirectories));
            Assert.False(SpotifyHomeFeedApiController.HasCachedHomeFeed());
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousRoot);
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task AccountSwitchNeverReturnsAnotherAccountsPersistedFeed()
    {
        var fixture = new Fixture();
        var previousRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", fixture.DataRoot);
            var aliceKey = fixture.UserKey("alice");
            var bobKey = fixture.UserKey("bob");
            var store = typeof(SpotifyHomeFeedApiController)
                .GetMethod("StoreHomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(string), typeof(string), typeof(List<object>) }, null)!;
            object[] Feed(string song) => new object[]
            {
                aliceKey, "Greeting",
                new List<object> { new { title = "Made for you", items = new[] { new { name = song, id = "1", type = "track", source = "spotify" } } } }
            };
            var aliceArgs = Feed("Alice Persisted");
            aliceArgs[0] = aliceKey;
            store.Invoke(null, aliceArgs);
            var bobArgs = Feed("Bob Persisted");
            bobArgs[0] = bobKey;
            store.Invoke(null, bobArgs);

            var cache = (System.Collections.IDictionary)typeof(SpotifyHomeFeedApiController)
                .GetField("HomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            lock (cache.SyncRoot) { cache.Clear(); }
            fixture.Handler.Release();

            fixture.User.UserId = "bob";
            var bob = fixture.CreateController();
            AssertOkWithSong(await bob.GetHomeFeedSections(null, CancellationToken.None), "Bob Persisted");
            fixture.User.UserId = "alice";
            var alice = fixture.CreateController();
            AssertOkWithSong(await alice.GetHomeFeedSections(null, CancellationToken.None), "Alice Persisted");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", previousRoot);
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task CachedFeedWithoutTrendingReturnsBeforeBackfillCompletes()
    {
        var fixture = new Fixture();
        try
        {
            await fixture.PrimeFreshCacheAsync("default", "Cached Song");
            var controller = fixture.CreateController();
            var result = await controller.GetHomeFeedSections(null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            AssertOkWithSong(result, "Cached Song");
            Assert.True(fixture.Handler.Blocked, "fixture gate must still be held while the response is served");
            // The backfill is asynchronous; give it a moment to reach the provider without
            // allowing it to hold up the response that already completed above.
            for (var i = 0; i < 40 && fixture.Handler.CallCount == 0; i++)
            {
                await Task.Delay(25);
            }
            Assert.True(fixture.Handler.CallCount > 0, "the existing trending backfill should still be started in the background");
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task ExpiredCacheServesContentWhileOneRefreshRuns()
    {
        var fixture = new Fixture();
        try
        {
            await fixture.PrimeExpiredCacheAsync("default", "Stale Song");
            var controller = fixture.CreateController();
            var first = controller.GetHomeFeedSections(null, CancellationToken.None);
            var second = controller.GetHomeFeedSections(null, CancellationToken.None);
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
            AssertOkWithSong(results[0], "Stale Song");
            AssertOkWithSong(results[1], "Stale Song");
            Assert.Equal(1, fixture.CoordinatorCount());
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task ExplicitAndScheduledRefreshesCoalescePerCacheKey()
    {
        var fixture = new Fixture();
        try
        {
            await fixture.PrimeExpiredCacheAsync("default", "Stale Song");
            var controller = fixture.CreateController();
            var scheduled = await controller.GetHomeFeedSections(null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            AssertOkWithSong(scheduled, "Stale Song");
            Assert.Equal(1, fixture.CoordinatorCount());
            var explicitRefresh = controller.GetHomeFeedSections(null, CancellationToken.None, refresh: true);
            Assert.False(explicitRefresh.IsCompleted, "explicit refresh must actually revalidate the feed");
            Assert.Equal(1, fixture.CoordinatorCount()); // explicit refresh joins the in-flight per-key refresh
            fixture.Handler.Release();
            AssertOkWithSong(await explicitRefresh.WaitAsync(TimeSpan.FromSeconds(15)), "Stale Song");
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task DifferentAccountsNeverShareCachedContent()
    {
        var fixture = new Fixture();
        try
        {
            await fixture.PrimeFreshCacheAsync(fixture.UserKey("alice"), "Alice Song");
            await fixture.PrimeFreshCacheAsync(fixture.UserKey("bob"), "Bob Song");
            fixture.User.UserId = "alice";
            var alice = fixture.CreateController();
            AssertOkWithSong(await alice.GetHomeFeedSections(null, CancellationToken.None), "Alice Song");
            fixture.User.UserId = "bob";
            var bob = fixture.CreateController();
            AssertOkWithSong(await bob.GetHomeFeedSections(null, CancellationToken.None), "Bob Song");
            fixture.User.UserId = "alice";
            var aliceAgain = fixture.CreateController();
            AssertOkWithSong(await aliceAgain.GetHomeFeedSections(null, CancellationToken.None), "Alice Song");
            // Any provider traffic is background backfill only; it must never change which
            // account's cached content is returned to the caller.
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    private static void AssertOkWithSong(IActionResult result, string song)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(ok.Value));
        var sections = json.RootElement.GetProperty("sections");
        Assert.True(sections.GetArrayLength() > 0);
        Assert.Contains(song, System.Text.Json.JsonSerializer.Serialize(sections), StringComparison.Ordinal);
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("spotify-home-feed-").FullName;
        private readonly DeezSpoTag.Services.Settings.DeezSpoTagSettingsService _settings;
        private readonly SpotifyUserAuthStore _authStore;
        private readonly PlatformAuthService _platformAuth;
        private readonly SpotifyBlobService _blobService;
        private readonly SpotifyPathfinderMetadataClient _pathfinder;
        public readonly FakeUser User = new();
        public readonly BlockingHandler Handler = new();

        public Fixture(bool cacheEnabled = true, HttpMessageHandler? providerHandler = null)
        {
            SpotifyHomeFeedApiController.ClearRuntimeAndPersistedCaches();
            ResetTrendingCooldown();
            _settings = new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(
                NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance);
            typeof(DeezSpoTag.Services.Settings.DeezSpoTagSettingsService)
                .GetField("_configFolder", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_settings, _root);
            typeof(DeezSpoTag.Services.Settings.DeezSpoTagSettingsService)
                .GetField("_settingsFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_settings, Path.Join(_root, "config.json"));
            File.WriteAllText(Path.Join(_root, "config.json"), cacheEnabled ? "{}" : "{\"spotifyHomeFeedCacheEnabled\":false}");
            var environment = new StubEnvironment(_root);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["IsSingleUser"] = "false" })
                .Build();
            IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
            _authStore = new SpotifyUserAuthStore(environment, config, NullLogger<SpotifyUserAuthStore>.Instance, protection);
            _platformAuth = new PlatformAuthService(environment, NullLogger<PlatformAuthService>.Instance, protection);
            _blobService = new SpotifyBlobService(environment, NullLogger<SpotifyBlobService>.Instance, protection);
            _pathfinder = new SpotifyPathfinderMetadataClient(
                _blobService, _platformAuth, _authStore, User, new ClientFactory(providerHandler ?? Handler),
                NullLogger<SpotifyPathfinderMetadataClient>.Instance);
            PrimeBlobPath();
        }

        public string DataRoot => _root;
        public SpotifyPathfinderMetadataClient Pathfinder => _pathfinder;
        public DeezSpoTag.Services.Settings.DeezSpoTagSettingsService Settings => _settings;
        public SpotifyBlobService BlobService => _blobService;
        public PlatformAuthService PlatformAuth => _platformAuth;
        public SpotifyUserAuthStore AuthStore => _authStore;
        public IWebHostEnvironment Environment => new StubEnvironment(_root);

        public string UserKey(string id) => SpotifyHomeFeedCacheKey.BuildUserCacheKey("default", id, null);

        public SpotifyHomeFeedCollaborators CreateCollaborators()
            => new()
            {
                PathfinderClient = _pathfinder,
                SettingsService = _settings,
                BlobService = _blobService,
                PlatformAuthService = _platformAuth,
                UserAuthStore = _authStore,
                UserContextAccessor = User
            };

        public SpotifyHomeFeedApiController CreateController()
            => new(
                CreateCollaborators(),
                NullLogger<SpotifyHomeFeedApiController>.Instance,
                new StubEnvironment(_root),
                updateHub: null);

        public Task PrimeFreshCacheAsync(string key, string song)
            => PrimeCacheAsync(key, song, DateTimeOffset.UtcNow);

        public Task PrimeExpiredCacheAsync(string key, string song)
            // Older than the eight-hour freshness window (+15m grace) so stale-while-refresh paths engage.
            => PrimeCacheAsync(key, song, DateTimeOffset.UtcNow.AddHours(-9));

        private Task PrimeCacheAsync(string key, string song, DateTimeOffset stamp)
        {
            var cache = (System.Collections.IDictionary)typeof(SpotifyHomeFeedApiController)
                .GetField("HomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var section = new { title = "Made for you", items = new[] { new { name = song, id = "1", type = "track", source = "spotify" } } };
            var sections = new List<object> { section };
            var tupleType = typeof(SpotifyHomeFeedApiController)
                .GetField("HomeFeedCache", BindingFlags.Static | BindingFlags.NonPublic)!.FieldType
                .GetGenericArguments()[1];
            var value = Activator.CreateInstance(tupleType, stamp, "Greeting", sections)!;
            lock (cache.SyncRoot)
            {
                cache[key] = value;
            }
            return Task.CompletedTask;
        }

        public int CoordinatorCount()
        {
            var field = typeof(SpotifyHomeFeedApiController)
                .GetField("HomeFeedRefreshCoordinators", BindingFlags.Static | BindingFlags.NonPublic);
            return field is null ? 0 : ((System.Collections.ICollection)field.GetValue(null)!).Count;
        }

        private static void ResetTrendingCooldown()
        {
            typeof(SpotifyHomeFeedApiController)
                .GetField("TrendingBackfillRetryAfterUtc", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, DateTimeOffset.MinValue);
        }

        private void PrimeBlobPath()
        {
            var type = typeof(SpotifyPathfinderMetadataClient);
            const string path = "loading-test-blob";
            type.GetField("_backgroundUserBlobCachedPath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_pathfinder, path);
            type.GetField("_backgroundUserBlobCheckedAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_pathfinder, DateTimeOffset.UtcNow);
            var context = Activator.CreateInstance(
                type.GetNestedType("PathfinderAuthContext", BindingFlags.NonPublic)!,
                "access", "client", "version", "device")!;
            var stateType = type.GetNestedType("BlobAuthState", BindingFlags.NonPublic)!;
            var state = Activator.CreateInstance(stateType, nonPublic: true)!;
            stateType.GetProperty("Context")!.SetValue(state, context);
            stateType.GetProperty("AccessTokenExpiresAt")!.SetValue(state, DateTimeOffset.UtcNow.AddHours(1));
            stateType.GetProperty("ClientTokenExpiresAt")!.SetValue(state, DateTimeOffset.UtcNow.AddHours(1));
            ((System.Collections.IDictionary)type.GetField("_blobAuthStates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_pathfinder)!).Add(path, state);
        }

        public void Dispose()
        {
            SpotifyHomeFeedApiController.ClearRuntimeAndPersistedCaches();
            ResetTrendingCooldown();
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    internal sealed class FakeUser : ISpotifyUserContextAccessor
    {
        public string? UserId { get; set; }
    }

    internal sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;
        public bool Blocked => !_gate.Task.IsCompleted;
        public int CallCount => Volatile.Read(ref _callCount);
        public void Release() => _gate.TrySetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            await _gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    internal sealed class StubEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SpotifyHomeFeedLoadingTest";
        public string EnvironmentName { get; set; } = "Production";
        public string ContentRootPath { get; set; } = root;
        public string WebRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
