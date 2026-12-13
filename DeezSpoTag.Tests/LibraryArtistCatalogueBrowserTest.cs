using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Browsing authority for the four cached Spotify catalogue sections. Page visits render
/// server-persisted content only: no page-triggered Spotify fetch, no browser-cache merging
/// over server responses, and no workaround for legitimately empty sections.
/// </summary>
public class LibraryArtistCatalogueBrowserTest
{
    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && Directory.GetParent(current.FullName) is not null
               && !File.Exists(Path.Combine(current.FullName, "DeezSpoTag.Web", "DeezSpoTag.Web.csproj")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? Directory.GetCurrentDirectory();
    }

    [Fact]
    public void Similar_artist_click_waits_for_library_lookup_and_otherwise_opens_spotify()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function renderSpotifyRelatedArtists(');
            const end=source.indexOf('\nfunction renderSpotifyTopTracks(',start);
            let handler, releaseLookup;
            const button={dataset:{artistName:'Example Artist',spotifyId:'spotify-id',deezerId:'123',spotifyUrl:''},
                addEventListener:(_,fn)=>handler=fn};
            const container={innerHTML:'',querySelectorAll:()=>[button]};
            const state={localArtistIndex:new Map()};
            const context={document:{getElementById:()=>container},libraryState:state,
                selectImage:()=>'',toSafeHttpUrl:x=>x,escapeHtml:x=>x,getInitials:()=>'',
                normalizeArtistName:x=>String(x||'').toLowerCase(),buildLibraryScopedUrl:x=>x+'?folderId=7',
                spotifyUrlHelpers:{parseSpotifyUrl:()=>({type:'artist',id:'url-id'})},
                showToast:()=>{},location:{href:''},
                ensureLocalArtistIndex:()=>new Promise(resolve=>releaseLookup=resolve)};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            context.renderSpotifyRelatedArtists([{id:'spotify-id',name:'Example Artist',deezerId:'123'}]);
            const clicking=handler();
            assert.equal(context.location.href,'','must wait for pending library lookup');
            assert.equal(typeof releaseLookup,'function','click must check library before leaving');
            state.localArtistIndex.set('example artist',42);releaseLookup();await clicking;
            assert.equal(context.location.href,'/Library/Artist/42?folderId=7');
            state.localArtistIndex.clear();context.ensureLocalArtistIndex=async()=>{};
            context.renderSpotifyRelatedArtists([{id:'spotify-id',name:'Example Artist',deezerId:'123'}]);
            await handler();
            assert.equal(context.location.href,'/Artist?id=spotify-id&source=spotify');
            button.dataset.spotifyId='';button.dataset.deezerId='123';
            await handler();
            assert.equal(context.location.href,'/Artist?id=url-id&source=spotify');
            state.localArtistIndex.set('example artist',42);
            context.renderSpotifyRelatedArtists([{id:'spotify-id',name:'Example Artist'}]);
            assert.ok(container.innerHTML.includes('/Library/Artist/42?folderId=7'));
            """);
    }

    [Fact]
    public void Spotify_artist_page_renders_persisted_catalogue_without_forcing_a_refresh()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Artist/Index.cshtml','utf8');
            const start=source.indexOf('async function loadArtist(');
            const end=source.indexOf('\nfunction hasArtistExtras(',start);
            for(const [artistSource,search,expected] of [
                ['spotify','',''],
                ['spotify','?refresh=1','&refresh=1'],
                ['deezer','',''],
                ['deezer','?refresh=1','&refresh=1']]) {
                const requests=[];
                const context={currentArtistSource:artistSource,performance:{now:()=>0},console,
                    window:{location:{search}},URLSearchParams,
                    document:{getElementById:()=>({innerHTML:''})},
                    loadArtistPayloadFromCache:()=>null,formatArtistData:x=>x,displayArtist:()=>{},
                    mergeArtistPayload:x=>x,saveArtistPayloadToCache:()=>{},hasArtistExtras:()=>true,
                    showArtistToast:()=>{},
                    fetch:async url=>{requests.push(url);return {ok:true,json:async()=>({name:'Artist'})}}};
                vm.createContext(context);vm.runInContext(source.slice(start,end),context);
                await context.loadArtist('spotify-id');
                assert.equal(requests.length,1);
                assert.equal(requests[0],'/api/artist-page?id=spotify-id&source='+artistSource+expected);
            }
            """);
    }

    [Fact]
    public void Spotify_cache_miss_initializes_once_but_operational_errors_do_not_refresh()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Artist/Index.cshtml','utf8');
            const start=source.indexOf('async function loadArtist(');
            const end=source.indexOf('\nfunction hasArtistExtras(',start);
            for(const [firstStatus,secondStatus,search,expectedCalls] of [
                [404,200,'',2],[404,404,'',2],[503,200,'',1],[429,200,'',1],
                [200,200,'',1],[404,200,'?refresh=1',1]]) {
                const requests=[];let saved=null;let rendered=null;
                const content={innerHTML:''};
                const context={currentArtistSource:'spotify',performance:{now:()=>0},console,
                    window:{location:{search}},URLSearchParams,
                    document:{getElementById:()=>content},
                    loadArtistPayloadFromCache:()=>null,formatArtistData:x=>x,displayArtist:x=>rendered=x,
                    mergeArtistPayload:x=>x,saveArtistPayloadToCache:(_,__,x)=>saved=x,
                    hasArtistExtras:()=>true,showArtistToast:()=>{},
                    fetch:async url=>{requests.push(url);const status=requests.length===1?firstStatus:secondStatus;
                        return {ok:status===200,status,json:async()=>({name:'Discovered Artist',releases:{album:[{id:'release'}]}})};}};
                vm.createContext(context);vm.runInContext(source.slice(start,end),context);
                await context.loadArtist('spotify-id');
                assert.equal(requests.length,expectedCalls,`HTTP ${firstStatus}, ${search}`);
                if(expectedCalls===2)assert.equal(requests[1],'/api/artist-page?id=spotify-id&source=spotify&refresh=1');
                if(firstStatus===404 && secondStatus===200 && !search){
                    assert.equal(rendered.name,'Discovered Artist');assert.equal(saved.name,'Discovered Artist');
                }
                if(firstStatus===404 && secondStatus===404)assert.ok(content.innerHTML.includes('Failed to Load Artist'));
            }
            """);
    }

    [Fact]
    public void Non_spotify_cache_miss_initializes_once_but_operational_errors_do_not_refresh()
    {
        // Regression: /Artist?id=5512457&source=deezer returned 404 ("Artist not found")
        // on an ordinary visit because the server serves the persisted artist-page only
        // and no library scan warms that cache for Deezer. The browse client must
        // initialize through refresh=1 once on a 404, exactly as it does for Spotify,
        // while operational failures and explicit refresh visits never retry.
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Artist/Index.cshtml','utf8');
            const start=source.indexOf('async function loadArtist(');
            const end=source.indexOf('\nfunction hasArtistExtras(',start);
            for(const [artistSource,firstStatus,secondStatus,search,expectedCalls] of [
                ['deezer',404,200,'',2],['deezer',404,404,'',2],['deezer',503,200,'',1],
                ['deezer',429,200,'',1],['deezer',200,200,'',1],['deezer',404,200,'?refresh=1',1],
                ['tidal',404,200,'',2],['apple',404,200,'',2]]) {
                const requests=[];let saved=null;let rendered=null;
                const content={innerHTML:''};
                const context={currentArtistSource:artistSource,performance:{now:()=>0},console,
                    window:{location:{search}},URLSearchParams,
                    document:{getElementById:()=>content},
                    loadArtistPayloadFromCache:()=>null,formatArtistData:x=>x,displayArtist:x=>rendered=x,
                    mergeArtistPayload:x=>x,saveArtistPayloadToCache:(_,__,x)=>saved=x,
                    hasArtistExtras:()=>true,showArtistToast:()=>{},
                    fetch:async url=>{requests.push(url);const status=requests.length===1?firstStatus:secondStatus;
                        return {ok:status===200,status,json:async()=>({name:'Ben Pol',releases:{album:[{id:'release'}]}})};}};
                vm.createContext(context);vm.runInContext(source.slice(start,end),context);
                await context.loadArtist('5512457');
                assert.equal(requests.length,expectedCalls,`${artistSource} HTTP ${firstStatus}, ${search}`);
                assert.equal(requests[0],`/api/artist-page?id=5512457&source=${artistSource}${search?'&refresh=1':''}`,
                    `${artistSource} first request must stay cache-first unless explicitly refreshing`);
                if(expectedCalls===2)assert.equal(requests[1],`/api/artist-page?id=5512457&source=${artistSource}&refresh=1`);
                if(firstStatus===404 && secondStatus===200 && !search){
                    assert.equal(rendered.name,'Ben Pol');assert.equal(saved.name,'Ben Pol');
                }
                if(firstStatus===404 && secondStatus===404)assert.ok(content.innerHTML.includes('Failed to Load Artist'));
            }
            """);
    }

    [Fact]
    public void Spotify_saved_catalogue_survives_failed_fetch_and_never_expires_by_age()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Artist/Index.cshtml','utf8');
            const cacheStart=source.indexOf('function loadArtistPayloadFromCache(');
            const cacheEnd=source.indexOf('\nfunction saveArtistPayloadToCache(',cacheStart);
            let removed=0;
            const storage={getItem:()=>JSON.stringify({savedAtUtc:Date.now()-3*60*60*1000,
                payload:{name:'Saved Artist',releases:{albums:[{title:'Old album'}]}}}) ,
                removeItem:()=>removed++};
            const cacheContext={localStorage:storage,getArtistPayloadCacheKey:()=> 'key',
                artistPageCacheTtlMs:2*60*60*1000,Date,Number};
            vm.createContext(cacheContext);vm.runInContext(source.slice(cacheStart,cacheEnd),cacheContext);
            const cached=cacheContext.loadArtistPayloadFromCache('id','spotify');
            assert.equal(cached.name,'Saved Artist','a two-hour-old catalogue must still render');
            assert.equal(removed,0,'age alone must never delete a saved catalogue for Spotify');
            const expired=cacheContext.loadArtistPayloadFromCache('id','deezer');
            assert.equal(expired,null,'non-Spotify browser caches keep their expiry contract');
            assert.equal(removed,1);

            const start=source.indexOf('async function loadArtist(');
            const end=source.indexOf('\nfunction hasArtistExtras(',start);
            let rendered=cached;let status='';
            const context={currentArtistSource:'spotify',performance:{now:()=>0},console,
                window:{location:{search:''}},URLSearchParams,
                document:{getElementById:()=>({innerHTML:''})},
                loadArtistPayloadFromCache:()=>cached,formatArtistData:x=>x,
                displayArtist:x=>rendered=x,mergeArtistPayload:x=>x,saveArtistPayloadToCache:()=>{},
                hasArtistExtras:()=>true,showArtistToast:(m,e)=>status=m,
                fetch:async()=>({ok:false,status:503})};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            await context.loadArtist('spotify-id');
            assert.equal(rendered.name,'Saved Artist','failed update must keep saved content rendered');
            assert.ok(status.includes('saved'),'failure must be reported through the status channel');
            """);
    }

    [Fact]
    public void Spotify_empty_server_revision_replaces_browser_cache_without_merging()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Artist/Index.cshtml','utf8');
            const start=source.indexOf('function mergeArtistPayload(');
            const end=source.indexOf('\nfunction capitalizeFirst(',start);
            const context={};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            const server={releases:{albums:[]},top_tracks:[],related:[]};
            const browser={releases:{albums:[{title:'Stale'}]},top_tracks:[{title:'Old'}],related:[{name:'Old'}]};
            const result=context.mergeArtistPayload(server,browser);
            assert.deepEqual(result.releases.albums,[],'verified empty section must stay empty');
            assert.deepEqual(result.top_tracks,[]);
            assert.deepEqual(result.related,[]);
            """);
    }

    [Fact]
    public void AlbumEditionMerge_IsAManualActionOnTheArtistLibraryPage()
    {
        var page = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "Views", "Library", "Artist.cshtml"));
        Assert.Contains("Merge album editions", page, StringComparison.Ordinal);
        Assert.Contains("id=\"albumMergeOpenSelected\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"albumMergePanel\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"albumMergeModal\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"previewAlbumMerge\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"applyAlbumMerge\"", page, StringComparison.Ordinal);
        Assert.Contains("Stereo", page, StringComparison.Ordinal);
        Assert.Contains("Atmos", page, StringComparison.Ordinal);
    }

    [Fact]
    public void AlbumEditionMerge_ClientRequiresAReviewedPreviewAndHonoursAudioChannel()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function albumMergeArtistId(');
            const end=source.indexOf('\nfunction albumMergeSetStatus(',start);
            const context={document:{querySelector:selector=>selector==='[data-artist-id]'
                ?{dataset:{artistId:'42'}}:null}};
            vm.createContext(context);vm.runInContext(source.slice(start,end)+'\nfunction albumMergeSetStatus(){}',context);
            assert.equal(context.albumMergeArtistId(),'42');
            let checked={value:'atmos'};
            context.document.querySelector=()=>checked;
            assert.equal(context.albumMergeSelectedChannel(),'atmos');
            checked={value:'stereo'};
            assert.equal(context.albumMergeSelectedChannel(),'stereo');
            context.document.querySelector=()=>null;
            assert.equal(context.albumMergeSelectedChannel(),'stereo');
            const rest=source.slice(end,source.indexOf('(function bindAlbumMergeOnLoad()',end));
            assert.ok(rest.includes("fetchJson('/api/library/album-merge/preview'"),'must preview before writing');
            assert.ok(rest.includes("fetchJson('/api/library/album-merge/apply'"),'must apply after preview');
            assert.ok(rest.includes('fingerprint: preview.fingerprint'),'apply must carry the reviewed fingerprint');
            assert.ok(rest.includes('Only ${channel} files are moved'),'UI must state the channel restriction');
            """);
    }

    [Fact]
    public void AlbumMerge_selection_is_limited_to_two_in_library_local_ids()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function albumMergeSelectionContext(');
            const end=source.indexOf('\nfunction renderDiscography(filter)',start);
            const button={hidden:true,setAttribute:(k,v)=>button[k]=v};
            const modal={classList:{contains:()=>true,add(){},remove(){}}};
            let selectingClass=false;
            const context={document:{getElementById:id=>id==='albumMergeOpenSelected'?button:modal,
                    querySelectorAll:()=>[],
                    documentElement:{classList:{toggle:(name,on)=>{selectingClass=on;}}}},
                albumMergeArtistId:()=> '42',resolveLibraryScopeFolderIdForNavigation:()=>null,closeAlbumMergeModal:()=>{},
                visibleDiscographyAlbums:()=>({availabilityFilter:'in-library',
                    albums:context.libraryState.discography}),
                syncAppModalOpenState:()=>{},loadAlbumMergeOptions:()=>{},
                matchesDiscographyAvailability:(a,f)=>f!=='in-library'||a.inLibrary,
                libraryState:{currentFolderId:'',discographyAvailabilityFilter:'in-library',
                    discographyTypeFilter:'popular',discography:[
                        {localId:11,inLibrary:true},{localId:22,inLibrary:true},
                        {localId:33,inLibrary:true},{localId:99,inLibrary:false}],
                    albumMergeSelection:[],albumMergePendingPair:null,albumMergePairToken:0}};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            const selected=()=>JSON.stringify(context.libraryState.albumMergeSelection);
            context.toggleAlbumMergeSelection('11');
            assert.equal(selected(),'["11"]');
            assert.equal(context.libraryState.albumMergeSelecting,true,'first circle reveals candidate circles');
            assert.equal(selectingClass,true);
            context.toggleAlbumMergeSelection('22');
            assert.equal(selected(),'["11","22"]');
            assert.equal(button.hidden,false,'Merge appears at exactly two selections');
            context.toggleAlbumMergeSelection('33');
            assert.equal(selected(),'["11","22"]','third is ignored');
            context.toggleAlbumMergeSelection('11');
            assert.equal(selected(),'["22"]');
            assert.equal(button.hidden,true,'Merge hides below two selections');
            context.toggleAlbumMergeSelection('99');
            assert.equal(selected(),'["22"]','remote-only cards are ineligible');
            context.libraryState.discographyAvailabilityFilter='all';
            context.clearAlbumMergeSelection();
            assert.equal(selected(),'[]');
            assert.equal(context.libraryState.albumMergeSelecting,false);
            assert.equal(button.hidden,true,'leaving In Library clears selection');
            """);
    }

    [Fact]
    public void AlbumMerge_recommended_winner_is_matched_from_string_selection_ids()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('async function loadAlbumMergeOptions(');
            const end=source.indexOf('\nfunction setSelectValue(',start);
            const values={};
            const context={document:{getElementById:id=>({value:values[id]||'',set value(v){values[id]=String(v);}})},
                albumMergeArtistId:()=> '42',resolveLibraryScopeFolderIdForNavigation:()=>null,albumMergeSelectionContext:()=> 'ctx',
                albumMergeSetStatus:()=>{},renderAlbumMergeSelects:()=>{},
                updateAlbumMergeRecommendation:()=>{},
                setSelectValue:(id,value)=>{values[id]=String(value);},
                fetchJson:async()=>({albums:[],suggestedPairs:[
                    {firstAlbumId:10,secondAlbumId:20,recommendedWinnerAlbumId:20}]}),
                libraryState:{albumMergePendingPair:{context:'ctx',ids:['10','20'],token:1},
                    albumMergePairToken:1}};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            await context.loadAlbumMergeOptions();
            assert.equal(values.albumMergeWinner,'20','the numeric recommended winner must win');
            assert.equal(values.albumMergeSource,'10');
            """);
    }

    [Fact]
    public void AlbumMerge_hidden_release_type_selections_are_not_eligible()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function visibleDiscographyAlbums(');
            const end=source.indexOf('\nfunction toggleAlbumMergeSelection(',start);
            const context={normalizeDiscographySection:(s)=>s||'popular',
                resolveDiscographyTypeFilter:()=> context.libraryState.discographyTypeFilter,
                matchesDiscographyAvailability:(a,f)=>a.inLibrary,
                getDiscographyTypeCounts:()=>({popular:1,albums:1,'singles-eps':0}),
                albumMergeArtistId:()=> '42',resolveLibraryScopeFolderIdForNavigation:()=>null,
                document:{querySelectorAll:()=>[],getElementById:()=>null},
                closeAlbumMergeModal:()=>{},
                libraryState:{currentFolderId:'',discographyAvailabilityFilter:'in-library',
                    discographyTypeFilter:'albums',discographyTypeTouched:true,
                    discography:[
                        {localId:11,inLibrary:true,discographySection:'albums'},
                        {localId:22,inLibrary:true,discographySection:'singles_eps'}],
                    albumMergeSelection:['11','22'],albumMergePendingPair:{},albumMergePairToken:2}};
            vm.createContext(context);vm.runInContext(source.slice(start,end)+'\nfunction clearAlbumMergeSelection(){libraryState.albumMergeSelection=[];libraryState.albumMergePendingPair=null;libraryState.albumMergePairToken++;}',context);
            const eligible=context.albumMergeEligibleIds();
            assert.equal(eligible.has('11'),true);
            assert.equal(eligible.has('22'),false,'a hidden single must not remain eligible');
            context.reconcileAlbumMergeSelection();
            assert.equal(JSON.stringify(context.libraryState.albumMergeSelection),'[]',
                'reconciliation must clear a selection hidden by the release-type filter');
            """);
    }

    [Fact]
    public void AlbumMerge_card_control_is_only_rendered_for_eligible_in_library_releases()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function renderDiscographyAlbumCard(');
            const end=source.indexOf('\nfunction tryRenderDiscography(',start);
            const context={toSafeHttpUrl:x=>x,selectImage:()=>'',escapeHtml:x=>String(x),
                getReleaseTagLabel:()=>'',buildDiscographyCardDataAttrs:()=>''};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            const local={title:'Local',inLibrary:true,localId:11};
            const remote={title:'Remote',inLibrary:false};
            const inLibrary=context.renderDiscographyAlbumCard(local,'in-library');
            assert.ok(inLibrary.includes('data-album-merge-id="11"'));
            assert.ok(inLibrary.indexOf('data-album-merge-id')<inLibrary.indexOf('album-title'),'control is top-left of artwork');
            assert.ok(!context.renderDiscographyAlbumCard(local,'all').includes('data-album-merge-id'));
            assert.ok(!context.renderDiscographyAlbumCard(remote,'in-library').includes('data-album-merge-id'));
            """);
    }

    [Fact]
    public void AlbumMerge_card_control_is_a_circular_checkbox_revealed_after_first_click()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function renderDiscographyAlbumCard(');
            const end=source.indexOf('\nfunction tryRenderDiscography(',start);
            const context={toSafeHttpUrl:x=>x,selectImage:()=>'',escapeHtml:x=>String(x),
                getReleaseTagLabel:()=>'',buildDiscographyCardDataAttrs:()=>''};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            const card=context.renderDiscographyAlbumCard({title:'Local',inLibrary:true,localId:11},'in-library');
            assert.ok(card.includes('class="album-merge-select"'));
            assert.ok(card.includes('>✓</button>'),'the control is a check, not a Merge label');
            assert.ok(!card.includes('>Merge</button>'));

            const page=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Library/Artist.cshtml','utf8');
            assert.ok(page.includes('width: 28px; height: 28px; padding: 0; border-radius: 50%'));
            assert.ok(page.includes('.album-merge-select.available'));
            assert.ok(page.includes('@@media (hover: none)'),'touch devices show the control without hover');
            assert.ok(page.includes('album-merge-settings-modal'),'modal uses the watchlist-settings styled class');
            assert.ok(page.includes('playlist-settings-panel watchlist-playlist-settings'),'reuse the real Watchlist panel');
            assert.ok(page.includes('playlist-settings-section'),'reuse Watchlist sections');
            assert.ok(!page.includes('ams-grid'),'edition names must not be squeezed into three columns');
            """);
    }

    [Fact]
    public void AlbumMerge_review_modal_remains_centered_and_keeps_server_preview_contract()
    {
        var page = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "Views", "Library", "Artist.cshtml"));
        Assert.Contains("class=\"app-modal-dialog playlist-settings-modal album-merge-settings-modal\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"albumMergeWinner\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"albumMergeSource\"", page, StringComparison.Ordinal);
        Assert.Contains("name=\"albumMergeChannel\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"albumMergeOverlap\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"previewAlbumMerge\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"applyAlbumMerge\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"retryAlbumMergeEnhancement\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"recoverAlbumMerge\"", page, StringComparison.Ordinal);

        var site = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "wwwroot", "css", "site.css"));
        var modalStart = site.IndexOf(".app-modal {", StringComparison.Ordinal);
        var modalBlock = site.Substring(modalStart, site.IndexOf('}', modalStart) - modalStart);
        Assert.Contains("place-items: center", modalBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void AlbumMerge_dedupe_keeps_native_policy_values_and_full_width_controls()
    {
        RunBrowserScript("""
            const page=fs.readFileSync(root+'/DeezSpoTag.Web/Views/Library/Artist.cshtml','utf8');
            assert.ok(page.includes('<label for="albumMergeOverlap">Dedupe</label>'));
            assert.ok(page.includes('class="form-control" id="albumMergeWinner"'));
            assert.ok(page.includes('class="form-control" id="albumMergeSource"'));
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function buildAlbumMergeSelection(');
            const end=source.indexOf('\nasync function previewAlbumMerge(',start);
            const fields={albumMergeWinner:{value:'10'},albumMergeSource:{value:'20'},albumMergeOverlap:{value:''}};
            let channel='stereo';
            const context={document:{getElementById:id=>fields[id]},albumMergeArtistId:()=> '42',resolveLibraryScopeFolderIdForNavigation:()=>null,albumMergeSelectedChannel:()=>channel};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            const options=[...page.matchAll(/<option value="(keep-both|skip-loser)">([^<]+)<\/option>/g)];
            assert.equal(options.length,2);
            assert.deepEqual(options.map(x=>x[2]),['Keep both copies','Keep the kept edition’s copy']);
            for(const option of options) for(channel of ['stereo','atmos']) {
                fields.albumMergeOverlap.value=option[1];
                assert.equal(JSON.stringify(context.buildAlbumMergeSelection()),JSON.stringify({
                    artistId:42,winnerAlbumId:10,sourceAlbumId:20,channel,overlapPolicy:option[1]}));
            }
            """);
    }

    [Fact]
    public void AlbumMerge_preview_separates_blockers_and_expandable_file_details_without_enabling_apply()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function renderAlbumMergePreview(');
            const end=source.indexOf('\nasync function applyAlbumMerge(',start);
            const container={innerHTML:''};
            const apply={disabled:true};
            const context={document:{getElementById:id=>id==='albumMergePreview'?container:apply},
                escapeHtml:x=>String(x).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;')};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            context.renderAlbumMergePreview({blockers:['<unsafe> missing identity','Second blocker'],winnerOverridden:false,
                moves:[{title:'Track',sourcePath:'/source',destinationPath:'/target',trackNo:1,assignedTrackNo:2}],
                overlaps:[{title:'Duplicate',resolution:'Both copies kept'}],exclusions:[{reason:'Other channel',path:'/excluded'}]});
            assert.ok(container.innerHTML.includes('<summary>Merge blocked (2)</summary>'));
            assert.ok(container.innerHTML.includes('&lt;unsafe&gt; missing identity'));
            assert.ok(!container.innerHTML.includes('<unsafe>'));
            assert.ok(container.innerHTML.includes('<summary>Files to move (1)</summary>'));
            assert.ok(container.innerHTML.includes('<summary>Dedupe decisions (1)</summary>'));
            assert.ok(container.innerHTML.includes('<summary>Excluded files (1)</summary>'));
            assert.ok(container.innerHTML.includes('/source') && container.innerHTML.includes('/target'));
            assert.ok(container.innerHTML.includes('track 2'));
            assert.equal(apply.disabled,true,'rendering must never authorize a merge');
            context.renderAlbumMergePreview(null);assert.equal(container.innerHTML,'');
            context.renderAlbumMergePreview({blockers:[],moves:[],overlaps:[],exclusions:[]});
            assert.ok(!container.innerHTML.includes('Merge blocked'));
            """);
    }

    [Fact]
    public void AlbumMerge_preview_renders_two_edition_columns_without_absolute_paths()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function renderAlbumMergePreview(');
            const end=source.indexOf('\nasync function applyAlbumMerge(',start);
            const container={innerHTML:''};
            const apply={disabled:true};
            const context={document:{getElementById:id=>id==='albumMergePreview'?container:apply},
                escapeHtml:x=>String(x).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;')};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            context.renderAlbumMergePreview({blockers:[],winnerOverridden:false,moves:[],
                overlaps:[],exclusions:[],comparisons:[{
                    sourceTitle:'File A',keptTitle:'File A',sourceDisc:1,sourceTrackNo:3,
                    keptDisc:1,keptTrackNo:5,sourceFileLabel:'01.wav',keptFileLabel:'05.wav',
                    sourceAlbum:'Standard',keptAlbum:'Deluxe',sourceArtist:'Artist',keptArtist:'Artist',
                    sourceAlbumIds:'spotify:old',keptAlbumIds:'spotify:kept',
                    sourceRelease:'2020',keptRelease:'2021',sourceTotals:'12',keptTotals:'16',
                    sourceArtwork:'source.jpg',keptArtwork:'kept.jpg',
                    intendedFolder:'Artist/Deluxe',intendedFilename:'05.wav'}]});
            assert.ok(container.innerHTML.includes('album-merge-columns'),'two-column layout missing');
            assert.ok(container.innerHTML.includes('Source') && container.innerHTML.includes('Kept'),'edition headers missing');
            assert.ok(container.innerHTML.includes('disc 1, track 3') && container.innerHTML.includes('disc 1, track 5'));
            assert.ok(!container.innerHTML.includes('Standard') || container.innerHTML.includes('Deluxe'),'both editions represented');
            assert.ok(!container.innerHTML.includes('/source') && !container.innerHTML.includes('/target'),'absolute paths leaked into preview');
            """);
    }

    [Fact]
    public void AlbumMerge_preview_posts_dedupe_selection_and_only_enables_apply_when_server_allows()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('async function previewAlbumMerge(');
            const end=source.indexOf('\nfunction renderAlbumMergePreview(',start);
            const button={disabled:true};let posted,rendered,lastStatus,allowed=false;
            const selection={artistId:42,winnerAlbumId:10,sourceAlbumId:20,channel:'atmos',overlapPolicy:'skip-loser'};
            const context={document:{getElementById:()=>button},
                libraryState:{albumMergePairToken:7,albumMergePendingPair:{context:'pair',ids:['10','20']}},
                buildAlbumMergeSelection:()=>selection,albumMergeSelectionContext:()=> 'pair',
                albumMergeSetStatus:x=>lastStatus=x,updateAlbumMergeRecommendation:()=>{},renderAlbumMergePreview:x=>rendered=x,
                fetchJson:async(url,options)=>{assert.equal(url,'/api/library/album-merge/preview');
                    posted=JSON.parse(options.body);return {canApply:allowed,moves:[],overlaps:[],blockers:allowed?[]:['Missing identity']};}};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            await context.previewAlbumMerge();
            assert.equal(JSON.stringify(posted),JSON.stringify(selection));
            assert.equal(button.disabled,true);assert.equal(rendered.blockers[0],'Missing identity');
            allowed=true;selection.overlapPolicy='keep-both';selection.channel='stereo';
            await context.previewAlbumMerge();
            assert.equal(JSON.stringify(posted),JSON.stringify(selection));
            assert.equal(button.disabled,false);
            assert.ok(lastStatus.includes('Dedupe decision(s)'));
            """);
    }

    [Fact]
    public void AlbumMerge_folder_scope_is_sent_with_the_reviewed_pair()
    {
        RunBrowserScript("""
            const source=fs.readFileSync(root+'/DeezSpoTag.Web/wwwroot/js/library.js','utf8');
            const start=source.indexOf('function buildAlbumMergeSelection(');
            const end=source.indexOf('\nasync function previewAlbumMerge(',start);
            const fields={albumMergeWinner:{value:'10'},albumMergeSource:{value:'20'},albumMergeOverlap:{value:'keep-both'}};
            let folderId=17;
            const context={document:{getElementById:id=>fields[id]},albumMergeArtistId:()=> '42',
                albumMergeSelectedChannel:()=> 'stereo',resolveLibraryScopeFolderIdForNavigation:()=>folderId};
            vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            assert.equal(context.buildAlbumMergeSelection().folderId,17);
            folderId=null;assert.equal(context.buildAlbumMergeSelection().folderId,undefined);
            folderId=17;let requested;
            Object.assign(context,{libraryState:{albumMergePairToken:1,albumMergePendingPair:{context:'pair',ids:['10','20']}},
                albumMergeSelectionContext:()=> 'pair',albumMergeSetStatus:()=>{},renderAlbumMergeSelects:()=>{},
                updateAlbumMergeRecommendation:()=>{},setSelectValue:()=>{},fetchJson:async url=>{requested=url;return {albums:[],suggestedPairs:[]};}});
            const loadStart=source.indexOf('async function loadAlbumMergeOptions(');
            const loadEnd=source.indexOf('\nfunction setSelectValue(',loadStart);
            vm.runInContext(source.slice(loadStart,loadEnd),context);
            await context.loadAlbumMergeOptions();
            assert.equal(requested,'/api/library/album-merge/42/options?folderId=17');
            """);
    }

    private static void RunBrowserScript(string script)
    {
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        info.ArgumentList.Add("--input-type=module");
        using var process = System.Diagnostics.Process.Start(info)!;
        process.StandardInput.Write("import fs from 'node:fs';import vm from 'node:vm';import assert from 'node:assert/strict';\nconst root="
            + System.Text.Json.JsonSerializer.Serialize(RepositoryRoot()) + ";\n" + script);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(20000), "Similar artist browser test timed out.");
        Assert.True(process.ExitCode == 0, error + output);
    }

    [Fact]
    public void Page_loads_never_trigger_spotify_provider_work()
    {
        var libraryJs = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "wwwroot", "js", "library.js"));

        // The page-triggered background discography refresh is retired: the retained catalogue
        // is served as-is and only Refresh cache runs replace it.
        Assert.DoesNotContain("queueDiscographyBackgroundRefresh", libraryJs, StringComparison.Ordinal);
        Assert.DoesNotContain("discography/refresh", libraryJs, StringComparison.Ordinal);

        // An empty section from the server is authoritative content, not a "warmup" signal.
        Assert.DoesNotContain("cache warmup", libraryJs, StringComparison.Ordinal);
        Assert.Contains("selectSpotifyPayloadForRender(spotifyData, browserCached)", libraryJs, StringComparison.Ordinal);
    }

    [Fact]
    public void Server_responses_are_never_merged_with_browser_cache()
    {
        var libraryJs = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "wwwroot", "js", "library.js"));

        // Merging browser content back into server data resurrected older lists; the render
        // selection is server-authoritative and valid-empty replaces retained content.
        Assert.DoesNotContain("mergeSpotifyArtistPayload", libraryJs, StringComparison.Ordinal);
        Assert.DoesNotContain("mergeArtistPagePayload", libraryJs, StringComparison.Ordinal);
        Assert.DoesNotContain("mergeSpotifyArtistProfile", libraryJs, StringComparison.Ordinal);
        Assert.DoesNotContain("mergeSpotifyTopTracks", libraryJs, StringComparison.Ordinal);
        Assert.DoesNotContain("countArtistPageReleases", libraryJs, StringComparison.Ordinal);
        Assert.Contains("server content is authoritative", libraryJs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("preserveExistingAlbums: false", libraryJs, StringComparison.Ordinal);
    }

    [Fact]
    public void Artist_page_cache_api_retains_the_spotify_catalogue()
    {
        var controller = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "Controllers", "Api", "LibraryArtistCacheApiController.cs"));

        // Clearing the artist page cache keeps the four Spotify sections readable: only a
        // Refresh cache run replaces or discards them.
        Assert.Contains("preserveSource: \"spotify\"", controller, StringComparison.Ordinal);
        Assert.Contains("retained = new[] { \"spotify\" }", controller, StringComparison.Ordinal);
    }

    [Fact]
    public void Discography_refresh_reroutes_through_the_shared_lifecycle()
    {
        var controller = File.ReadAllText(Path.Combine(RepositoryRoot(), "DeezSpoTag.Web", "Controllers", "Api", "LibraryArtistSourceMetadataApiController.cs"));

        // The direct-discography publication path is gone; the refresh executor is the only
        // writer of a validated catalogue revision.
        Assert.Contains("EnqueueArtistCacheRefreshAsync", controller, StringComparison.Ordinal);
        Assert.Contains("lifecycle = true", controller, StringComparison.Ordinal);
        Assert.Contains("cachedComposition: true", controller, StringComparison.Ordinal);
        Assert.Contains("retainedCatalogue = true", controller, StringComparison.Ordinal);
        Assert.Contains("complete = catalogue.IsComplete", controller, StringComparison.Ordinal);
        // Legacy client-visible keys are retired with the direct path.
        Assert.DoesNotContain("RefreshLatestDiscographyAsync", controller, StringComparison.Ordinal);
    }

    [Fact]
    public void Refresh_executor_is_the_only_catalogue_publisher()
    {
        var root = RepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Services", "SpotifyArtistService.cs"));
        var cacheRefresh = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Services", "ArtistMetadataCacheRefreshService.cs"));

        // Lazy librespot fallback and ISRC enrichment never rewrite the whole payload: they
        // conditionally update the currently stored envelope, so a delayed write cannot roll
        // back a newer revision.
        Assert.Contains("UpsertIfUnchangedAsync", service, StringComparison.Ordinal);
        Assert.Contains("TryReadArtistCatalogueStatusAsync", service, StringComparison.Ordinal);
        Assert.Contains("GetStoredEnvelopeAsync", service, StringComparison.Ordinal);
        Assert.Contains("catalogue preserved", service, StringComparison.Ordinal);
        Assert.Contains("catalogue revision published", service, StringComparison.Ordinal);

        // The executor reports the metadata stage complete only against the stored catalogue.
        Assert.Contains("ReasonCode: \"catalogue-unresolved\"", cacheRefresh, StringComparison.Ordinal);
        Assert.Contains("IncludeCatalogue = stage == \"metadata\"", cacheRefresh, StringComparison.Ordinal);
    }
}
