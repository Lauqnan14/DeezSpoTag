using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Audiomack home canvas layout contracts: Audiomack sits in the Trending
/// Songs provider selector, gets its own category row with YouTube Music
/// last, uses the shipped Audiomack SVG, routes pasted Audiomack links from
/// Home and Search, and resolves Deezer playback the same way other external
/// sources do. String-level guardrails over the shipped views/scripts.
/// </summary>
public sealed class AudiomackHomeCategoriesGuardrailTest
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, Path.Join(parts)));

    private static string Slice(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        var end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker {endMarker} after {startMarker}");
        return text[start..end];
    }

    [Fact]
    public void HomeCategoryRows_KeepProviderOrderWithAudiomackOwnRowAndYoutubeLast()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        var rows = Slice(js, "function selectHomeCategoryRows", "function renderHomeCategoryRows");

        var deezer = rows.IndexOf("{ source: 'deezer'", StringComparison.Ordinal);
        var spotify = rows.IndexOf("{ source: 'spotify'", StringComparison.Ordinal);
        var apple = rows.IndexOf("{ source: 'apple'", StringComparison.Ordinal);
        var audiomack = rows.IndexOf("{ source: 'audiomack'", StringComparison.Ordinal);
        var youtube = rows.IndexOf("{ source: 'ytmusic'", StringComparison.Ordinal);
        Assert.True(deezer >= 0 && spotify > deezer && apple > spotify && audiomack > apple && youtube > audiomack,
            "Home category rows must be Deezer, Spotify, Apple Music, Audiomack (own row), then YouTube Music last.");

        // YouTube Music keeps its four cards plus the trailing Show more card.
        var render = Slice(js, "function renderHomeCategoryRows", "function renderHomeTopGenresCards");
        Assert.Contains("const count = source === 'ytmusic' ? 4 : 5;", render, StringComparison.Ordinal);
        Assert.Contains("Show more", render, StringComparison.Ordinal);
        Assert.Contains("audiomack: 'Audiomack'", render, StringComparison.Ordinal);

        // Audiomack dedupes within its own catalog so earlier rows cannot starve it.
        Assert.Contains("homeAudiomackCategories", rows, StringComparison.Ordinal);
        Assert.Contains("audiomackSeen", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void TrendingSelector_IncludesAudiomackWithShippedSvg()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        var providers = Slice(js, "function renderHomeTrendingProviders", "function renderHomeTrendingHeading");
        Assert.Contains("'audiomack'", providers, StringComparison.Ordinal);
        Assert.Contains("/images/availability/audiomack.svg", providers, StringComparison.Ordinal);
        Assert.Contains("'Audiomack'", providers, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "images", "availability", "audiomack.svg")),
            "The shipped Audiomack SVG must exist at its existing path.");

        Assert.Contains("renderAudiomackHomeTrending", js, StringComparison.Ordinal);
        Assert.Contains("homeTrendingProvider === 'audiomack'", js, StringComparison.Ordinal);
        Assert.Contains("Top Playlists · Audiomack", js, StringComparison.Ordinal);
        Assert.Contains("getBrowserTimeZone()", js, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/browse/", js, StringComparison.Ordinal);
    }

    [Fact]
    public void HomeCategoryCards_UseAudiomackIconAndBrowseRouting()
    {
        var helpers = Read("DeezSpoTag.Web", "wwwroot", "js", "home-view-helpers.js");
        Assert.Contains("/images/availability/audiomack.svg", helpers, StringComparison.Ordinal);
        Assert.Contains("buildAudiomackHomeClick", helpers, StringComparison.Ordinal);
        Assert.Contains("function renderAudiomackBrowseItem(item)", helpers, StringComparison.Ordinal);
        Assert.Contains("function renderAudiomackCollectionCard(item)", helpers, StringComparison.Ordinal);
        Assert.Contains("playlist-card--playlist", helpers, StringComparison.Ordinal);
        Assert.Contains("home-top-song-item__thumb", helpers, StringComparison.Ordinal);
        Assert.Contains("playAudiomackBrowsePreview", helpers, StringComparison.Ordinal);
        Assert.Contains("openAudiomackCategory", helpers, StringComparison.Ordinal);
        Assert.Contains("source=audiomack", helpers, StringComparison.Ordinal);

        var home = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        Assert.Contains("function openAudiomackCategory(id)", home, StringComparison.Ordinal);
        Assert.Contains("/Categories?provider=audiomack&id=", home, StringComparison.Ordinal);
        Assert.Contains("type === 'browse-hub'", helpers, StringComparison.Ordinal);
    }

    [Fact]
    public void HomePlaylistCards_DoNotShowTrackCountBadgesForAudiomack()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        var badges = Slice(js, "function buildHomePlaylistBadges", "function renderHomePlaylistBadgesMarkup");
        Assert.Contains("isAudiomackItem", badges, StringComparison.Ordinal);
        Assert.Contains("isAudiomackItem || parsedPlaylistTracks === null", badges, StringComparison.Ordinal);
    }

    [Fact]
    public void UnifiedSearch_RoutesAudiomackSongAlbumPlaylistLinks()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        Assert.Contains("return 'audiomack';", js, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/parse-link?url=", js, StringComparison.Ordinal);
        Assert.Contains("Audiomack song, album, and playlist URLs", js, StringComparison.Ordinal);
        Assert.Contains("Audiomack", Read("DeezSpoTag.Web", "Views", "Home", "Index.cshtml"), StringComparison.Ordinal);

        var search = Read("DeezSpoTag.Web", "Views", "Search", "Index.cshtml");
        Assert.Contains("/api/audiomack/parse-link?url=", search, StringComparison.Ordinal);
        Assert.Contains("'audiomack'", search, StringComparison.Ordinal);
    }

    [Fact]
    public void HomePlayback_ResolvesAudiomackTracksToDeezerBeforePlaying()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        Assert.Contains("data-audiomack-url", js, StringComparison.Ordinal);
        Assert.Contains("deezerAlbumId", js, StringComparison.Ordinal);
        Assert.Contains("resolveAudiomackTrendingButton", js, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/resolve-deezer?", js, StringComparison.Ordinal);
        Assert.Contains("primeAudiomackTrendingTrackMappings", js, StringComparison.Ordinal);
    }

    [Fact]
    public void TrendingAudiomackPlayability_RequiresRealAudiomackHost()
    {
        var root = TestSourcePaths.RepositoryRoot;
        var script = """
        const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
        const source=fs.readFileSync(process.argv[1]+'/DeezSpoTag.Web/wwwroot/js/home-index.js','utf8');
        function extract(name){
          const m=source.match(new RegExp('function '+name+'\\('));
          assert(m,name+' must exist');
          const start=m.index, rest=source.slice(start+m[0].length);
          const end=rest.search(/\nfunction /);
          return source.slice(start,end<0?undefined:start+m[0].length+end);
        }
        const ctx=vm.createContext({console,URL});
        vm.runInContext(`
        function escapeHtml(v){return String(v??'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');}
        function buildHomeTrendingCardInteractivity(){return {spotifyAttr:'',clickAttr:'',clickableAttr:''};}
        function resolveHomeTrendingCover(){return null;}
        function resolveHomeTrendingDeezerTrackId(){return '';}
        function resolveHomeTrendingSpotifyTrackUrl(){return '';}
        function normalizeHomeDeezerPlaybackContext(){return null;}
        function appendHomeTrendingDeezerContextAttributes(){}
        function appendHomeTrendingUrlAttributes(){}
        function appendHomeTrendingTrackMetadataAttributes(){}
        function buildHomeTrendingPlayButton(canPlay){return canPlay?'<button class="home-top-song-item__play">play</button>':'';}
        function buildHomeTrendingSubtitle(){return '';}
        `,ctx);
        vm.runInContext(extract('isAudiomackTrendingUrl'),ctx);
        vm.runInContext(extract('buildHomeTrendingPlayAttributes'),ctx);
        vm.runInContext(extract('renderHomeTrendingSongItem'),ctx);
        const cases=[
          ['https://audiomack.com/alikiba/song/fallen-angel',true],
          ['https://www.audiomack.com/alikiba/song/fallen-angel',true],
          ['https://m.audiomack.com/alikiba/song/fallen-angel',true],
          ['https://evil.example/alikiba/song/x?audiomack.com/',false],
          ['https://audiomack.com.evil.example/alikiba/song/x',false],
          ['https://evilaudiomack.com/alikiba/song/x',false],
          ['https://audiomack.com@evil.example/alikiba/song/x',false],
          ['https://evil.example/?next=https://audiomack.com/',false],
          ['audiomack.com/alikiba/song/x',false],
          ['javascript://audiomack.com/%0aalert(1)',false],
          ['',false],
          [null,false],
        ];
        for(const [url,want] of cases) assert.equal(ctx.isAudiomackTrendingUrl(url),want,String(url));
        function render(url){return ctx.renderHomeTrendingSongItem({source:'audiomack',url,name:'Song',artists:'Artist'});}
        const legit=render('https://audiomack.com/alikiba/song/fallen-angel');
        assert(legit.includes('home-top-song-item__play'),'legit Audiomack URL stays playable');
        assert(legit.includes('data-home-play-thumb'),'legit Audiomack URL keeps thumbnail play');
        const evil=render('https://evil.example/?next=audiomack.com/');
        assert(!evil.includes('home-top-song-item__play'),'substring lookalike must not become playable');
        assert(!evil.includes('data-home-play-thumb'),'substring lookalike must not get thumbnail play');
        for(const [url,want] of cases){
          const attrs=ctx.buildHomeTrendingPlayAttributes({source:'audiomack',url},'','','');
          assert.equal(attrs.some(attr=>attr.startsWith('data-audiomack-url=')),want,'attribute safety: '+String(url));
        }
        assert(!source.includes(".includes('audiomack.com/')"),'substring URL check must not return');
        """;
        var start = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardError = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(root);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void CategoriesPage_HasAudiomackTabInExistingDesign()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Categories", "Index.cshtml");
        Assert.Contains("categories-audiomack-tab", view, StringComparison.Ordinal);
        Assert.Contains("categories-audiomack", view, StringComparison.Ordinal);
        Assert.Contains("loadAudiomackCategories", view, StringComparison.Ordinal);
        Assert.Contains("openAudiomackHub", view, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/browse/hub?id=", view, StringComparison.Ordinal);
        // Tracks use the track design; playlists/albums use the home playlist-card
        // design; hubs/categories keep the collection thumb card.
        Assert.Contains("audiomackType === 'track' || audiomackType === 'song'", view, StringComparison.Ordinal);
        Assert.Contains("HomeViewHelpers.renderAudiomackBrowseItem(item)", view, StringComparison.Ordinal);
        Assert.Contains("audiomackType === 'playlist' || audiomackType === 'album'", view, StringComparison.Ordinal);
        Assert.Contains("HomeViewHelpers.renderAudiomackCollectionCard(item)", view, StringComparison.Ordinal);
        // Playlist/album sections use homepage row sizing, not the stretched categories grid.
        Assert.Contains("isAudiomackCollectionSection ? 'home-row' : 'top-genres-grid'", view, StringComparison.Ordinal);
        Assert.Contains("openAudiomackGenre", view, StringComparison.Ordinal);
        Assert.Contains("provider') === 'audiomack'", view, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/browse/categories", view, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/browse/genre?genre=", view, StringComparison.Ordinal);
        Assert.Contains("buildAudiomackBrowseClick", view, StringComparison.Ordinal);
        Assert.Contains("source=audiomack", view, StringComparison.Ordinal);
        // Existing tabs and cards stay.
        Assert.Contains("categories-youtube-tab", view, StringComparison.Ordinal);
        Assert.Contains("top-genres-grid", view, StringComparison.Ordinal);
    }

    [Fact]
    public void Tracklist_KnowsAudiomackSourceAndDeezerMatching()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");
        var matchedSources = Slice(view, "const deezerMatchedExternalSources", "]);");
        Assert.Contains("'audiomack'", matchedSources, StringComparison.Ordinal);
        Assert.Contains("async function loadAudiomackTracklist", view, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/tracklist?", view, StringComparison.Ordinal);
        Assert.Contains("/api/audiomack/resolve-deezer?", view, StringComparison.Ordinal);
        Assert.Contains("applyDeezerAlbumToRow", view, StringComparison.Ordinal);
        Assert.Contains("deezerAlbumId", view, StringComparison.Ordinal);
        Assert.Contains("dataset.trackAlbumId", view, StringComparison.Ordinal);
        Assert.Contains("'audiomack', 'Audiomack'", view, StringComparison.Ordinal);
        Assert.Contains("tracklistSource === 'audiomack'", view, StringComparison.Ordinal);
        // Audiomack playlists flow through the generic monitored-playlist path
        // (WatchlistEngine has an Audiomack snapshot adapter); the eligibility
        // check must not special-case Audiomack out.
        var eligibility = Slice(view, "function isMonitoredPlaylistTracklistEligible", "async function loadAmazonTracklist");
        Assert.DoesNotContain("audiomack", eligibility, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("normalizedType === 'playlist'", eligibility, StringComparison.Ordinal);
    }

    [Fact]
    public void Tracklist_HomeTrendingCarriesMarketIntoMonitorEnrolment()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");

        // The browse-trending payload market (Apple storefront / Audiomack country)
        // must reach the rendered tracklist so enrolment persists it per provider.
        var load = Slice(view, "async function loadBrowseTrendingTracklist()", "async function hydrateBrowseTrackMetadata");
        Assert.Contains("storefront: payload.storefront", load, StringComparison.Ordinal);
        Assert.Contains("country: payload.country", load, StringComparison.Ordinal);

        var meta = Slice(view, "currentTracklistMeta = {", "const isPlaylistLike");
        Assert.Contains("data.tracklist?.storefront || data.storefront", meta, StringComparison.Ordinal);
        Assert.Contains("data.country || data.storefront", meta, StringComparison.Ordinal);

        // An already-monitored Audiomack row enrolled before its market was persisted
        // gets the country filled in by the same storefront repost Apple uses.
        var monitor = Slice(view, "async function updateMonitorButtonState()", "\nfunction setIgnoreVisibility");
        Assert.Contains("currentTracklistMeta.source === 'audiomack'", monitor, StringComparison.Ordinal);
    }
}
