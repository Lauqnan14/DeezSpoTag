using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class MonitoredPlaylistPresentationGuardrailTest
{
    [Fact]
    public void WatchlistServerPickerOffersOnlyLoggedInServers()
    {
        var script = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var start = script.IndexOf("function createPlaylistSyncTargetsSection(", StringComparison.Ordinal);
        var end = script.IndexOf("\nfunction collectPlaylistSyncTargets(", start, StringComparison.Ordinal);
        if (start >= 6 && script[(start - 6)..start] == "async ") start -= 6;
        var harness = """
            const assert = require('node:assert/strict');
            const document = {createElement: () => ({children: [], dataset: {}, appendChild(v){this.children.push(v)}})};
            const normalizePlaylistSyncTargets = v => v || [];
            const playlistSyncTargetOptions = [{value:'plex'},{value:'jellyfin'},{value:'navidrome'}];
            let targets = [{value:'plex',label:'Plex'},{value:'spotify',label:'Spotify'}];
            async function loadMergeTargetServers(){return targets;}
            """ + script[start..end] + """
            (async () => {
              let section = await createPlaylistSyncTargetsSection('spotify','test',['plex','jellyfin']);
              let inputs = section.children[1].children.map(row => row.children[0]);
              assert.deepEqual(inputs.map(i=>i.value),['plex']);
              assert.equal(inputs[0].checked,true);
              targets = [];
              section = await createPlaylistSyncTargetsSection('spotify','test',['jellyfin']);
              assert.equal(section.children[1].children.length,0);
            })().catch(e=>{console.error(e);process.exitCode=1});
            """;
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, UseShellExecute = false
        };
        using var node = System.Diagnostics.Process.Start(info)!;
        node.StandardInput.Write(harness);
        node.StandardInput.Close();
        Assert.True(node.WaitForExit(30000));
        Assert.True(node.ExitCode == 0, node.StandardError.ReadToEnd());
    }

    [Fact]
    public void Current_snapshot_is_fetched_even_when_the_marker_matches()
    {
        var source = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));

        Assert.DoesNotContain("cachedCandidatesComplete", source, StringComparison.Ordinal);
        Assert.Contains("return Prepared(snapshot, wasExpanded: true);", source, StringComparison.Ordinal);
        Assert.Contains("FetchPlaylistTrackPageAsync(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Monitored_playlist_metadata_persists_owner_without_a_cached_tracklist_author_path()
    {
        var watchServiceSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));
        var controllerSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));

        Assert.Contains("OwnerName", watchServiceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("creator = new { name = playlist.Source },", controllerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Monitored_tracklist_does_not_use_a_separate_cached_tracklist_renderer()
    {
        var viewSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Views",
            "Tracklist",
            "Index.cshtml"));

        Assert.DoesNotContain("loadMonitoredPlaylistGlobalTracklist", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/library/playlists/tracklist/", viewSource, StringComparison.Ordinal);
        Assert.Contains("preloadMonitoredPlaylistTrackStatuses", viewSource, StringComparison.Ordinal);
        Assert.Contains("shouldShowMonitoredStateColumn", viewSource, StringComparison.Ordinal);

        var controllerSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));

        Assert.DoesNotContain("[HttpGet(\"tracklist/{source}/{sourceId}\")]", controllerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Monitored_playlist_state_column_accepts_every_backend_location_status()
    {
        var viewSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Views",
            "Tracklist",
            "Index.cshtml"));
        var controllerSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));

        string[] statuses =
        [
            "blocked",
            "queued",
            "downloading",
            "paused",
            "retrying",
            "failed",
            "cancelled",
            "review",
            "redirected",
            "synced",
            "mapping_retry",
            "downloaded",
            "library",
            "unavailable",
            "missing"
        ];

        foreach (var status in statuses)
        {
            Assert.Contains($"\"{status}\"", controllerSource, StringComparison.Ordinal);
            Assert.Contains($"'{status}'", viewSource, StringComparison.Ordinal);
        }

        string[] styledStatuses =
        [
            "synced",
            "redirected",
            "mapping_retry",
            "downloaded",
            "review"
        ];

        foreach (var status in styledStatuses)
        {
            Assert.Contains($"track-location-status-pill--{status}", viewSource, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Audiomack_monitored_tracklist_is_eligible_for_the_state_column()
    {
        var viewSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Views",
            "Tracklist",
            "Index.cshtml"));

        // Audiomack has a watchlist source adapter and persisted track statuses like every
        // other monitored source; the tracklist must not exclude it from the State column.
        Assert.DoesNotContain("the watchlist pipeline has no Audiomack source", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("String(source || '').trim().toLowerCase() === 'audiomack'", viewSource, StringComparison.Ordinal);
        Assert.Contains("isMonitoredPlaylistTracklistEligible", viewSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Audiomack_uses_current_snapshot_fetch_in_engine_and_coordinator()
    {
        var engineSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));
        var coordinatorSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Services",
            "PlaylistPlatformSnapshotCoordinator.cs"));

        Assert.Contains("AudiomackSource, StringComparison.OrdinalIgnoreCase", engineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SupportsStrictSnapshotReuse", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("[\"audiomack\"] = 2", coordinatorSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Monitored_playlist_state_column_refreshes_from_the_authoritative_endpoint()
    {
        var viewSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Views",
            "Tracklist",
            "Index.cshtml"));

        Assert.Contains("monitoredPlaylistTrackStatusRefreshIntervalMs", viewSource, StringComparison.Ordinal);
        Assert.Contains("fetchMonitoredPlaylistTrackStatuses(source, sourceId)", viewSource, StringComparison.Ordinal);
        Assert.Contains("updateRenderedMonitoredPlaylistTrackStatuses()", viewSource, StringComparison.Ordinal);
        Assert.Contains("data-monitor-status-keys", viewSource, StringComparison.Ordinal);
        Assert.Contains("startMonitoredPlaylistTrackStatusRefresh();", viewSource, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('pagehide', stopMonitoredPlaylistTrackStatusRefresh)", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("window.setInterval", viewSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Review_state_pill_links_to_the_matching_review_block()
    {
        var viewSource = File.ReadAllText(FindSourceFile(
            "DeezSpoTag.Web",
            "Views",
            "Tracklist",
            "Index.cshtml"));

        // The review pill renders as a link carrying the track's match keys...
        Assert.Contains("normalizedStatus === 'review'", viewSource, StringComparison.Ordinal);
        Assert.Contains("buildReviewTabUrl(match)", viewSource, StringComparison.Ordinal);
        Assert.Contains("reviewMatch: collectReviewMatchParams(track)", viewSource, StringComparison.Ordinal);
        Assert.Contains("renderTrackLocationStatusCell(resolveMonitoredTrackLocationStatus(track, playbackSource), track)", viewSource, StringComparison.Ordinal);
        // ...and the link targets the Activities Review tab with those keys.
        Assert.Contains("tab: 'review-content'", viewSource, StringComparison.Ordinal);
        Assert.Contains("params.set('reviewDeezer', match.deezerId)", viewSource, StringComparison.Ordinal);
        Assert.Contains("params.set('reviewIsrc', match.isrc)", viewSource, StringComparison.Ordinal);
        Assert.Contains("Open in the Review tab.", viewSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// The runtime health summary is the only worker-status surface the watchlist page shows.
    /// It must run in the real script: a failed or retrying worker is named as such with its
    /// failure stage and sanitized error, a stopped worker is stopped, and an ordinary pending
    /// trigger never reads as a dead or healthy-unknown worker.
    /// </summary>
    [Fact]
    public void Worker_health_renders_retrying_failed_and_stopped_states_distinctly()
    {
        RunHealthHarness("""
            const render = parts => `<div class="watchlist-runtime-health">${parts.join(' • ')}</div>`;

            const failed = buildWatchlistRuntimeHealthSummary({
                runtime: {
                    workerState: 'failed',
                    workerFailureStage: 'startup-recovery',
                    workerLastError: 'Transient DB failure <script>alert(1)</script>',
                    workerFailureUtc: '2026-11-11T10:00:00Z',
                    triggerPending: false
                }
            });
            assert.ok(failed.some(p => p.includes('failed')), failed.join(' | '));
            assert.ok(failed.some(p => p.includes('startup-recovery')), failed.join(' | '));
            assert.ok(failed.some(p => p.includes('Transient DB failure')), failed.join(' | '));
            const failedHtml = render(failed);
            assert.ok(!failedHtml.includes('<script>'), failedHtml);
            assert.ok(failedHtml.includes('&lt;script&gt;'), failedHtml);
            // A dead worker must not be dressed up as an ordinary idle worker.
            assert.ok(!failed.some(p => p.includes('has not completed a cycle yet')), failed.join(' | '));
            assert.ok(!failed.some(p => /^Last cycle /.test(p)), failed.join(' | '));

            const retrying = buildWatchlistRuntimeHealthSummary({
                runtime: {
                    workerState: 'retrying',
                    workerFailureStage: 'scheduler-wait',
                    workerLastError: 'transient storage failure',
                    workerNextRetryUtc: '2026-11-11T10:05:00Z',
                    triggerPending: true
                }
            });
            assert.ok(retrying.some(p => p.includes('retrying')), retrying.join(' | '));
            assert.ok(retrying.some(p => p.includes('scheduler-wait')), retrying.join(' | '));
            assert.ok(retrying.some(p => p.includes('transient storage failure')), retrying.join(' | '));
            assert.ok(retrying.some(p => p.includes('retry')), retrying.join(' | '));
            assert.ok(retrying.some(p => p.includes('trigger queued')), retrying.join(' | '));

            const stopped = buildWatchlistRuntimeHealthSummary({
                runtime: { workerState: 'stopped', triggerPending: false }
            });
            assert.ok(stopped.some(p => p.includes('stopped')), stopped.join(' | '));

            const healthy = buildWatchlistRuntimeHealthSummary({
                runtime: { workerState: 'waiting', triggerPending: false, lastCycleCompletedUtc: '2026-11-11T09:00:00Z' }
            });
            assert.ok(healthy.some(p => /^Last cycle /.test(p)), healthy.join(' | '));
            assert.ok(!healthy.some(p => p.includes('failed') || p.includes('retrying')), healthy.join(' | '));

            // Legacy record without worker state: unknown, never healthy-claimed.
            const legacy = buildWatchlistRuntimeHealthSummary({ runtime: { triggerPending: false } });
            assert.ok(legacy.some(p => p.includes('has not completed a cycle yet')), legacy.join(' | '));
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_messages_label_historical_waits_and_platform_results_without_hiding_failures()
    {
        await RunMessageHarnessAsync("""
            const summary = buildWatchlistRuntimeHealthSummary({
                runtime: {workerState:'waiting', isRunning:false, lastCycleCompletedUtc:'2026-11-13T20:32:16Z',
                    lastAdmissionBlockReason:'Waiting for 1 watchlist download claim(s) to finish.'},
                claims:{pending:19, orphanedPending:19},
                finalization:{blockingAdmission:0},
                platforms:[{label:'Boomplay', completedUtc:'2026-11-13T20:26:51Z',
                    summary:'20/20 checked · 20 prepared · 18 failed'}],
                targetSyncJobs:{retryWaiting:6,lastError:'Playlist synced (append). Removals held.'},
                presentation:{mappingRetry:106,blocked:5,queued:0,downloading:0}
            });
            assert.ok(summary.includes('Last admission check: Waiting for 1 watchlist download claim(s) to finish.'), summary);
            assert.ok(!summary.some(line => line.startsWith('Waiting for 1')), summary);
            assert.ok(summary.includes('Boomplay (last check) · 20/20 checked · 20 snapshots prepared · 18 failed'), summary);
            assert.ok(summary.includes('Last target sync result: Playlist synced (append). Removals held.'), summary);
            assert.ok(summary.includes('106 unmapped') && summary.includes('5 blocked'), summary);
            assert.ok(summary.includes('19 orphaned pending claim(s)'), summary);
            assert.ok(summary.includes('6 target sync request(s)'), summary);
            const running = buildWatchlistRuntimeHealthSummary({runtime:{workerState:'running',isRunning:true},
                platforms:[{label:'Spotify',summary:'1/28 checked · 1 prepared'}]});
            assert.ok(running.includes('Spotify (current check) · 1/28 checked · 1 snapshots prepared'), running);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_cards_use_current_sync_counts_and_preserve_last_check_and_elapsed_restrictions()
    {
        await RunMessageHarnessAsync("""
            assert.equal(typeof formatPlaylistWatchlistSnapshotStatus, 'undefined');
            assert.equal(typeof formatPlaylistWatchlistRunStatus, 'undefined');
            const recentChange = new Date(Date.now() - 3600e3).toISOString();
            const oldChange = new Date(Date.now() - 25*3600e3).toISOString();
            assert.ok(renderPlaylistWatchlistStatusMessages({trackCount:30,queuedTrackCount:2,queuedSinceUtc:recentChange}).includes('Changes detected — 2 files queued'));
            assert.equal(renderPlaylistWatchlistStatusMessages({trackCount:30,queuedTrackCount:2,queuedSinceUtc:oldChange}), '');
            assert.ok(renderPlaylistWatchlistStatusMessages({trackCount:30,artworkChangedUtc:recentChange}).includes('Artwork changed'));
            assert.equal(renderPlaylistWatchlistStatusMessages({trackCount:30,artworkChangedUtc:oldChange}), '');
            assert.ok(!renderPlaylistWatchlistStatusMessages({trackCount:30,mappingRetryCount:5}).includes('unmapped'));
            assert.ok(renderPlaylistWatchlistStatusMessages({trackCount:250,destinationFolderId:null}).includes('Disabled — no destination folder'));
            assert.ok(renderPlaylistWatchlistStatusMessages({trackCount:30}, true).includes('Checking playlist'));
            assert.equal(renderPlaylistWatchlistStatusMessages({trackCount:30,destinationFolderId:7}), '');
            const synced = {trackCount:129,syncedTrackCount:129,incompleteTrackCount:0,lastRunStatus:'incomplete'};
            assert.equal(formatPlaylistWatchlistSyncStatus(synced), 'Target sync: 129/129 synced');
            const pending = {trackCount:74,syncedTrackCount:72,incompleteTrackCount:2,lastRunStatus:'completed'};
            assert.equal(formatPlaylistWatchlistSyncStatus(pending), 'Target sync: 72/74 synced · 2 not synced');
            assert.equal(formatPlaylistWatchlistSyncStatus({trackCount:null}), 'Target sync not checked');
            assert.equal(formatPlaylistWatchlistSyncStatus({trackCount:0,syncedTrackCount:0}), 'No tracked tracks');
            assert.equal(formatPlaylistWatchlistSyncStatus({trackCount:10,ignoredBlockedTrackCount:2,syncedTrackCount:8}), 'Target sync: 8/8 synced');
            playlistWatchlistConnectedTargets = new Set(['plex','jellyfin','navidrome']);
            const discoverWeekly = {trackCount:30,syncedTrackCount:24,missingTrackCount:1,configuredTargets:['plex','jellyfin','navidrome'],targetSyncCounts:[{targetService:'plex',syncedTrackCount:24},{targetService:'jellyfin',syncedTrackCount:24},{targetService:'navidrome',syncedTrackCount:24}]};
            assert.equal(typeof formatPlaylistWatchlistReason, 'undefined');
            assert.equal(renderPlaylistWatchlistStatusMessages(discoverWeekly), '');
            const discoverBadges = renderPlaylistWatchlistTargetBadges(discoverWeekly, 30);
            assert.ok(discoverBadges.includes('24/30') && discoverBadges.includes('/images/icons/plex.png') && discoverBadges.includes('/images/icons/jellyfin.png') && discoverBadges.includes('/images/icons/navidrome.png'), discoverBadges);
            const plexOnlyBadges = renderPlaylistWatchlistTargetBadges({...discoverWeekly,configuredTargets:['plex'],targetSyncCounts:[{targetService:'plex',syncedTrackCount:30}]}, 30);
            assert.ok(plexOnlyBadges.includes('/images/icons/plex.png') && !plexOnlyBadges.includes('/images/icons/jellyfin.png') && !plexOnlyBadges.includes('/images/icons/navidrome.png') && !plexOnlyBadges.includes('muted'), plexOnlyBadges);
            const expired = getWatchlistSourceCircuitPresentation({isOpen:true,openUntilUtc:'2026-11-13T20:30:37Z',reason:'Empty source snapshot'}, '2026-11-13T22:29:42Z');
            assert.equal(expired.isActive, false);
            assert.equal(expired.label, 'Source cooldown elapsed; awaiting next check');
            assert.ok(expired.detail.includes('Last source restriction: Empty source snapshot'), expired);
            const active = getWatchlistSourceCircuitPresentation({isOpen:true,openUntilUtc:'2026-11-13T23:30:37Z',reason:'Rate limited'}, '2026-11-13T22:29:42Z');
            assert.equal(active.isActive, true);
            assert.equal(active.label, 'Source cooling down');
            assert.ok(active.detail.includes('Rate limited'), active);
            assert.equal(getWatchlistSourceCircuitPresentation({isOpen:true}, '2026-11-13T22:29:42Z').isActive, true);
            assert.equal(getWatchlistSourceCircuitPresentation({isOpen:false}, '2026-11-13T22:29:42Z').label, '');
            const healthCards = buildWatchlistRuntimeHealthCards({
                runtime:{workerState:'waiting',isRunning:false,lastCycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleCompletedUtc:'2026-11-13T20:13:00Z',lastAdmissionBlockReason:'Waiting for 1 watchlist download claim(s) owned by live queue rows to finish downloading and importing.',pendingReconciliationRequests:1},
                scheduler:{nextCycleUtc:'2026-11-14T02:13:00Z',lastCycleTrackChanges:3,lastCycleArtworkChanges:2},
                claims:{pending:12,orphanedPending:12},
                targetSyncJobs:{due:5,oldestPendingUtc:'2026-11-01T00:00:00Z',lastError:'Playlist synced (append). Appended 99 track(s).'},
                platforms:[{label:'Spotify',completed:28,totalPlaylists:28,changed:0,new:0,completedUtc:'2026-11-13T20:10:00Z'}],
                presentation:{missing:13,mappingRetry:88,blocked:4,failed:5}});
            assert.ok(healthCards.includes('Watchlist cycle') && healthCards.includes('Downloads &amp; sync jobs') && healthCards.includes('Sources &amp; targets'), healthCards);
            assert.ok(healthCards.includes('28/28 · 5 changed') && !healthCards.includes('no changes') && !healthCards.includes('(6h interval)'), healthCards);
            assert.ok(healthCards.includes('Blocked — 1 watchlist downloading') && healthCards.includes('5 due') && healthCards.includes('oldest 2026-11-01T00:00:00Z'), healthCards);
            assert.ok(healthCards.includes('OK · appended 99') && healthCards.includes('13 missing · 88 unmapped · 4 blocked · 5 failed'), healthCards);
            assert.ok(healthCards.includes('13m 00s'), healthCards);
            const lastRunText = healthCards.split('Last run')[1].split('Next run')[0].replace(/title="[^"]*"/, '');
            assert.ok(!/:\d\d:\d\d/.test(lastRunText), lastRunText);
            assert.ok(healthCards.includes('Due now') && !healthCards.includes('(6h interval)'), healthCards);
            const pausedCards = buildWatchlistRuntimeHealthCards({
                runtime:{workerState:'waiting',isRunning:false,lastAdmissionBlockReason:'Waiting for 2 paused watchlist download(s) to resume.'},
                scheduler:{},claims:{},targetSyncJobs:{},platforms:[],
                playlists:[{source:'spotify',sourceId:'p1',destinationFolderId:7}],presentation:{}});
            assert.ok(pausedCards.includes('Blocked — 2 paused watchlist') && !pausedCards.includes('2 finalizing'), pausedCards);
            assert.ok(healthCards.includes('Changes') && healthCards.includes('3 tracklist') && healthCards.includes('2 artwork'), healthCards);
            const fallbackCards = buildWatchlistRuntimeHealthCards({
                runtime:{workerState:'waiting',isRunning:false,lastCycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleCompletedUtc:'2026-11-13T20:13:00Z'},
                scheduler:{cycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleTrackChanges:0,lastCycleArtworkChanges:0},
                claims:{},targetSyncJobs:{},platforms:[],
                playlists:[
                    {source:'spotify',sourceId:'a',destinationFolderId:7,lastCheckedUtc:'2026-11-13T20:05:00Z'},
                    {source:'spotify',sourceId:'b',destinationFolderId:7,lastCheckedUtc:'2026-11-13T19:00:00Z'},
                    {source:'apple',sourceId:'c',destinationFolderId:null,lastCheckedUtc:'2026-09-22T16:14:24Z'}]});
            assert.ok(fallbackCards.includes('1/2 checked'), fallbackCards);
            assert.ok(fallbackCards.includes('Spotify checked') && !fallbackCards.includes('Apple Music checked'), fallbackCards);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_summary_change_counts_match_the_playlist_cards()
    {
        // Regression: the Checked/Changes summary reported "no changes" while the
        // playlist cards on the same page showed detected changes. The summary must
        // derive its change counts from the same playlist rows (queued within 24h,
        // artwork changed within 24h) that drive the card messages.
        await RunMessageHarnessAsync("""
            const recentChange = new Date(Date.now() - 3600e3).toISOString();
            const oldChange = new Date(Date.now() - 25*3600e3).toISOString();
            const syncCards = buildWatchlistRuntimeHealthCards({
                runtime:{workerState:'waiting',isRunning:false,lastCycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleCompletedUtc:'2026-11-13T20:13:00Z'},
                scheduler:{cycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleTrackChanges:0,lastCycleArtworkChanges:0},
                claims:{},targetSyncJobs:{},
                platforms:[{label:'Spotify',completed:3,totalPlaylists:3,changed:0,new:0,completedUtc:'2026-11-13T20:10:00Z'}],
                playlists:[
                    {source:'spotify',sourceId:'a',destinationFolderId:7,queuedTrackCount:5,queuedSinceUtc:recentChange},
                    {source:'spotify',sourceId:'b',destinationFolderId:7,queuedTrackCount:2,queuedSinceUtc:oldChange},
                    {source:'boomplay',sourceId:'c',destinationFolderId:7,queuedTrackCount:1,queuedSinceUtc:recentChange,artworkChangedUtc:recentChange},
                    {source:'spotify',sourceId:'d',destinationFolderId:7,artworkChangedUtc:oldChange}],
                presentation:{}});
            assert.ok(syncCards.includes('3/3 · 2 changed'), syncCards);
            assert.ok(syncCards.includes('2 tracklist') && syncCards.includes('1 artwork'), syncCards);
            assert.ok(!syncCards.includes('no changes') && !syncCards.includes('None detected'), syncCards);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_summary_artwork_only_change_agrees_with_cards_changes_and_fallback()
    {
        // Regression: with only an artwork change (nothing queued), Checked read
        // "no changes" while the playlist card said "Artwork changed" and Changes
        // said "1 artwork". A playlist counts as changed for Checked when either of
        // its card messages would show (queued or artwork), and the no-playlist-rows
        // fallback must agree with the Changes row built from the same counters.
        await RunMessageHarnessAsync("""
            const recentChange = new Date(Date.now() - 3600e3).toISOString();
            const oldChange = new Date(Date.now() - 25*3600e3).toISOString();
            const artworkOnly = {source:'spotify',sourceId:'a',destinationFolderId:7,artworkChangedUtc:recentChange};
            assert.ok(renderPlaylistWatchlistStatusMessages(artworkOnly).includes('Artwork changed'));
            const artworkCards = buildWatchlistRuntimeHealthCards({
                runtime:{workerState:'waiting',isRunning:false,lastCycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleCompletedUtc:'2026-11-13T20:13:00Z'},
                scheduler:{cycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleTrackChanges:0,lastCycleArtworkChanges:0},
                claims:{},targetSyncJobs:{},
                platforms:[{label:'Spotify',completed:3,totalPlaylists:3,changed:0,new:0,completedUtc:'2026-11-13T20:10:00Z'}],
                playlists:[
                    artworkOnly,
                    {source:'spotify',sourceId:'b',destinationFolderId:7,artworkChangedUtc:oldChange},
                    {source:'spotify',sourceId:'c',destinationFolderId:7,queuedTrackCount:3,queuedSinceUtc:oldChange}],
                presentation:{}});
            assert.ok(artworkCards.includes('3/3 · 1 changed'), artworkCards);
            assert.ok(artworkCards.includes('1 artwork') && !artworkCards.includes('tracklist'), artworkCards);
            assert.ok(!artworkCards.includes('no changes') && !artworkCards.includes('None detected'), artworkCards);

            const fallbackArtworkCards = buildWatchlistRuntimeHealthCards({
                runtime:{workerState:'waiting',isRunning:false,lastCycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleCompletedUtc:'2026-11-13T20:13:00Z'},
                scheduler:{cycleStartedUtc:'2026-11-13T20:00:00Z',lastCycleTrackChanges:0,lastCycleArtworkChanges:2},
                claims:{},targetSyncJobs:{},
                platforms:[{label:'Spotify',completed:2,totalPlaylists:2,changed:0,new:0,completedUtc:'2026-11-13T20:10:00Z'}],
                presentation:{}});
            assert.ok(fallbackArtworkCards.includes('2/2 · 2 changed'), fallbackArtworkCards);
            assert.ok(fallbackArtworkCards.includes('2 artwork'), fallbackArtworkCards);
            assert.ok(!fallbackArtworkCards.includes('no changes') && !fallbackArtworkCards.includes('None detected'), fallbackArtworkCards);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_page_renders_current_counts_and_historical_details_from_NAS_shaped_responses()
    {
        await RunMessageHarnessAsync("""
            const container = {dataset:{},innerHTML:'',querySelectorAll:()=>[]};
            globalThis.document = {getElementById:id=>id==='playlistWatchlistContainer'?container:null,addEventListener:()=>{}};
            globalThis.libraryState = {folders:[{id:1}]};
            globalThis.escapeHtml = value=>String(value).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;');
            globalThis.toSafeHttpUrl = () => '';
            globalThis.hydratePlaylistPreferences = async()=>[];
            globalThis.renderPlaylistWatchlistPresentationBadges = ()=>'';
            globalThis.renderPlaylistWatchlistPriorityBadge = ()=>'';
            globalThis.renderSharedPlaylistActions = ()=>'';
            globalThis.renderPlaylistReorderActions = ()=>'';
            globalThis.setMonitoredPlaylistPreferenceKeys = ()=>new Set();
            globalThis.bindPlaylistWatchlistDragOrdering = ()=>{};
            globalThis.tryOpenPendingPlaylistSettings = ()=>{};
            const runtime = {utcNow:'2026-11-13T22:29:42Z',queueStatusAvailable:true,runtime:{workerState:'waiting',isRunning:false},
                scheduler:{activeSource:'boomplay',activeSourceId:'fixture'},
                circuits:[{source:'boomplay',isOpen:true,openUntilUtc:'2026-11-13T20:30:37Z',reason:'Empty snapshot'}]};
            const item = {source:'boomplay',sourceId:'fixture',name:'Fixture',trackCount:74,syncedTrackCount:72,
                incompleteTrackCount:2,snapshotStatus:'complete',mappingRetryCount:2,lastRunStatus:'completed',lastRunMessage:'Sync scheduled <unsafe>'};
            runtime.playlists = [item];
            globalThis.fetchJson = async(url,options)=>{
                assert.equal(options?.signal?.aborted,false,'Rendering must not mutate the queue or scheduler');
                if(url==='/api/library/playlists/watch-runtime') return runtime;
                if(url==='/api/library/playlists') return [item];
                if(url==='/api/library/playlists/manual-unavailable/summary') return {count:0,imageUrl:'/images/unavailable/unavailable.jpg'};
                throw new Error('Unexpected request '+url);
            };
            (async()=>{
                await loadPlaylistWatchlist();
                assert.equal(container.dataset.loadState,'ready',container.innerHTML);
                assert.ok(!container.innerHTML.includes('Files 74/74'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Target sync: 72/74 synced'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Snapshot:'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('unmapped — cannot be downloaded'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Last check:'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Last check details'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('<unsafe>'),container.innerHTML);
                assert.ok(container.innerHTML.includes('Source cooldown elapsed; awaiting next check'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('checking playlist'),container.innerHTML);
                runtime.runtime.isRunning=true;
                runtime.circuits[0].openUntilUtc='2026-11-13T23:30:37Z';
                item.syncedTrackCount=74; item.incompleteTrackCount=0; item.lastRunStatus='source_failure';
                await loadPlaylistWatchlist();
                assert.equal(container.dataset.loadState,'ready',container.innerHTML);
                assert.ok(!container.innerHTML.includes('Files 74/74'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Missing:'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Snapshot:'),container.innerHTML);
                assert.ok(!container.innerHTML.includes('Last check:'),container.innerHTML);
                assert.ok(container.innerHTML.includes('Source cooling down'),container.innerHTML);
                assert.ok(container.innerHTML.includes('Checking playlist'),container.innerHTML);
                delete runtime.playlists;
                await loadPlaylistWatchlist();
                assert.equal(container.dataset.loadState,'ready',container.innerHTML);
                assert.ok(container.innerHTML.includes('Fixture'),container.innerHTML);
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_loaders_coalesce_concurrent_requests_and_blocked_details_are_bulk()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const calls = [];
            let releaseRuntime;
            const runtimeGate = new Promise(resolve => { releaseRuntime = resolve; });
            const playlistContainer = {dataset:{},innerHTML:'',querySelectorAll:()=>[]};
            const blockedContainer = {dataset:{},innerHTML:'',querySelectorAll:()=>[]};
            let playlistVisible = true;
            let blockedVisible = true;
            const watchlistPane = {classList:{contains:()=>true}};
            const playlistPane = {classList:{contains:()=>playlistVisible}};
            const blockedPane = {classList:{contains:()=>blockedVisible}};
            globalThis.document = {
                getElementById:id => id==='playlistWatchlistContainer' ? playlistContainer
                    : id==='blockedWatchlistContainer' ? blockedContainer
                    : id==='watchlist-content' ? watchlistPane
                    : id==='watchlist-playlists-content' ? playlistPane
                    : id==='watchlist-blocked-content' ? blockedPane : null,
                addEventListener:()=>{}
            };
            globalThis.libraryState = {folders:[{id:1}]};
            globalThis.hydratePlaylistPreferences = async()=>({});
            globalThis.fetchJson = async url => {
                calls.push(url);
                if (url==='/api/library/playlists/watch-runtime') {
                    await runtimeGate;
                    return {playlists:[],queueStatusAvailable:true};
                }
                if (url==='/api/library/playlists/manual-unavailable/summary') return {count:0};
                if (url==='/api/library/playlists?includeQueueCounts=false') return [];
                if (url==='/api/library/blocklist') return [{
                    id:1,field:'track',value:'Blocked Fixture',enabled:true,createdAt:'2026-01-01T00:00:00Z'
                }];
                if (url==='/api/library/playlists/blocked-track-details') return [];
                throw new Error('Unexpected request '+url);
            };
            (async()=>{
                const first = loadPlaylistWatchlist();
                const second = loadPlaylistWatchlist();
                assert.equal(first, second, 'Concurrent playlist loads must share one promise');
                assert.equal(calls.filter(url=>url==='/api/library/playlists/watch-runtime').length,1);
                releaseRuntime();
                await Promise.all([first,second]);
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(calls.filter(url=>url==='/api/library/playlists/watch-runtime').length,2,
                    'A refresh requested while loading may queue at most one follow-up');

                const blockedFirst = loadPlaylistBlockedRules();
                const blockedSecond = loadPlaylistBlockedRules();
                assert.equal(blockedFirst, blockedSecond, 'Concurrent blocked loads must share one promise');
                await Promise.all([blockedFirst,blockedSecond]);
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(calls.filter(url=>url==='/api/library/blocklist').length,2,
                    'A refresh requested while loading may queue at most one follow-up');
                assert.equal(calls.filter(url=>url==='/api/library/playlists/blocked-track-details').length,2,
                    'Saved ignores must share the blocked pane refresh cadence');
                assert.equal(calls.some(url=>url.includes('/ignore-details')),false);
                assert.ok(blockedContainer.innerHTML.includes('Blocked Fixture'),blockedContainer.innerHTML);

                playlistVisible = false;
                blockedVisible = false;
                const hiddenPlaylistFirst = loadPlaylistWatchlist();
                const runtimeCallsAfterHiddenStart = calls.filter(url=>url==='/api/library/playlists/watch-runtime').length;
                await Promise.all([hiddenPlaylistFirst,loadPlaylistWatchlist()]);
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(calls.filter(url=>url==='/api/library/playlists/watch-runtime').length,runtimeCallsAfterHiddenStart,
                    'Hidden playlists must not run a queued follow-up');
                assert.equal(playlistContainer.dataset.stale,'true');

                const hiddenBlockedFirst = loadPlaylistBlockedRules();
                const blockedCallsAfterHiddenStart = calls.filter(url=>url==='/api/library/blocklist').length;
                await Promise.all([hiddenBlockedFirst,loadPlaylistBlockedRules()]);
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(calls.filter(url=>url==='/api/library/blocklist').length,blockedCallsAfterHiddenStart,
                    'Hidden blocked items must not run a queued follow-up');
                assert.equal(blockedContainer.dataset.stale,'true');
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task Watchlist_pagehide_aborts_active_pane_loads_without_error_ui()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const playlistContainer = {dataset:{},innerHTML:'',querySelectorAll:()=>[]};
            const blockedContainer = {dataset:{},innerHTML:'',querySelectorAll:()=>[]};
            globalThis.document = {
                getElementById:id => id==='playlistWatchlistContainer' ? playlistContainer
                    : id==='blockedWatchlistContainer' ? blockedContainer : null,
                addEventListener:()=>{}
            };
            globalThis.libraryState = {folders:[{id:1}]};
            globalThis.fetchJson = (url,options) => new Promise((resolve,reject) => {
                options.signal.addEventListener('abort', () => reject(new Error('aborted')), {once:true});
            });
            (async()=>{
                const playlistLoad = loadPlaylistWatchlist();
                globalThis.__pagehideHandlers.forEach(handler=>handler());
                await playlistLoad;
                assert.notEqual(playlistContainer.dataset.loadState,'error');

                const blockedLoad = loadPlaylistBlockedRules();
                globalThis.__pagehideHandlers.forEach(handler=>handler());
                await blockedLoad;
                assert.notEqual(blockedContainer.dataset.loadState,'error');
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task WatchlistRuntimeCards_RefreshPeriodicallyWithoutReloadingPlaylists()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const grid = {outerHTML:''};
            const playlistContainer = {dataset:{},innerHTML:'',querySelectorAll:()=>[],querySelector:selector=>selector==='.watchlist-summary-grid'?grid:null};
            const watchlistPane = {classList:{contains:()=>true}};
            const playlistPane = {classList:{contains:()=>true}};
            globalThis.document = {
                hidden:false,
                getElementById:id => id==='playlistWatchlistContainer' ? playlistContainer
                    : id==='watchlist-content' ? watchlistPane
                    : id==='watchlist-playlists-content' ? playlistPane : null,
                addEventListener:()=>{}
            };
            globalThis.libraryState = {folders:[{id:1}]};
            globalThis.hydratePlaylistPreferences = async()=>({});
            let intervalCallback = null;
            let intervalMs = null;
            let cleared = false;
            globalThis.setInterval = (callback, ms) => { intervalCallback = callback; intervalMs = ms; return 123; };
            globalThis.clearInterval = () => { cleared = true; intervalCallback = null; };
            let runtimeCalls = 0;
            globalThis.fetchJson = async url => {
                if (url==='/api/library/playlists/watch-runtime') {
                    runtimeCalls++;
                    return runtimeCalls === 1
                        ? {playlists:[],queueStatusAvailable:true,runtime:{},claims:{},targetSyncJobs:{due:3},scheduler:{}}
                        : {playlists:[],queueStatusAvailable:true,runtime:{},claims:{},targetSyncJobs:{due:0},scheduler:{}};
                }
                if (url==='/api/library/playlists/manual-unavailable/summary') return {count:0};
                throw new Error('Unexpected request '+url);
            };
            (async()=>{
                await loadPlaylistWatchlist();
                assert.ok(intervalCallback, 'runtime refresh timer must start after load');
                assert.equal(intervalMs, 10000);
                assert.equal(runtimeCalls, 1);

                intervalCallback();
                await new Promise(resolve=>setImmediate(resolve));
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(runtimeCalls, 2, 'timer tick must re-fetch only the runtime payload');
                assert.ok(grid.outerHTML.includes('Target sync requests'), grid.outerHTML);
                assert.ok(grid.outerHTML.includes('None'), grid.outerHTML);

                // A failed first load leaves only the telemetry fallback bar; the next
                // poll must heal it into the full cards instead of giving up forever.
                const fallback = {outerHTML:'Watchlist runtime telemetry unavailable'};
                playlistContainer.querySelector = selector => selector==='.watchlist-runtime-health' ? fallback : null;
                await refreshPlaylistWatchlistRuntimeCards();
                assert.ok(fallback.outerHTML.includes('Target sync requests'), fallback.outerHTML);
                playlistContainer.querySelector = selector=>selector==='.watchlist-summary-grid'?grid:null;

                // Neither grid nor fallback present on a ready (empty) watchlist: there is
                // nothing to refresh, so the poll must not reload the whole page every tick.
                playlistContainer.querySelector = () => null;
                playlistContainer.dataset.loadState = 'ready';
                const callsForEmptyWatchlist = runtimeCalls;
                await refreshPlaylistWatchlistRuntimeCards();
                await new Promise(resolve=>setImmediate(resolve));
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(runtimeCalls, callsForEmptyWatchlist, 'an empty watchlist must not trigger a full reload every 10s');

                // A failed first load is different: the poll must recover by reloading in
                // full, not give up forever.
                playlistContainer.dataset.loadState = 'error';
                await refreshPlaylistWatchlistRuntimeCards();
                await new Promise(resolve=>setImmediate(resolve));
                await new Promise(resolve=>setImmediate(resolve));
                assert.ok(runtimeCalls > callsForEmptyWatchlist, 'poll must reload after a failed initial load');
                playlistContainer.querySelector = selector=>selector==='.watchlist-summary-grid'?grid:null;

                globalThis.document.hidden = true;
                intervalCallback();
                await new Promise(resolve=>setImmediate(resolve));
                assert.equal(runtimeCalls, 4, 'hidden tab must not poll');

                globalThis.__pagehideHandlers.forEach(handler=>handler());
                assert.equal(cleared, true, 'pagehide must stop the runtime refresh timer');
            })().catch(error=>{console.error(error);process.exitCode=1;});
            """);
    }

    [Fact]
    public void WatchlistView_HasNoBadgeKeySection_SymbolsCarryTheirDefinitions()
    {
        var view = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "Views", "MediaManagement", "Index.cshtml"));
        Assert.DoesNotContain("watchlist-badge-key", view, StringComparison.Ordinal);

        // Hover definitions only work if the badges receive pointer events again
        // (their row is pointer-transparent so card clicks pass through) and the
        // tooltip is rendered from data-definition.
        var css = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "css", "library.css"));
        Assert.Contains(".playlist-watchlist-state-badge:hover::after", css, StringComparison.Ordinal);
        Assert.Contains("content: attr(data-definition)", css, StringComparison.Ordinal);
        Assert.Contains("pointer-events: auto", css, StringComparison.Ordinal);
    }

    [Fact]
    public async System.Threading.Tasks.Task WatchlistStateBadges_CarryDefinitionsForHover()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            playlistWatchlistConnectedTargets = new Set(['plex']);
            const badges = renderPlaylistWatchlistPresentationBadges({
                trackCount: 20, syncedTrackCount: 0, missingTrackCount: 1, mappingRetryCount: 2,
                blockedTrackCount: 1, ignoredBlockedTrackCount: 2, failedTrackCount: 1,
                reviewTrackCount: 1, reroutedTrackCount: 1,
                configuredTargets: ['plex'],
                targetSyncCounts: [{targetService: 'plex', syncedTrackCount: 0}]});
            assert.ok(badges.includes('data-definition="1 track requiring review — identity not confirmed"'), badges);
            assert.ok(badges.includes('data-definition="1 missing downloadable track"'), badges);
            assert.ok(badges.includes('data-definition="2 unmapped tracks — cannot be downloaded until mapped"'), badges);
            assert.ok(badges.includes('data-definition="1 ignored track — excluded from download and sync"'), badges);
            assert.ok(badges.includes('data-definition="1 failed track"'), badges);
            assert.ok(badges.includes('data-definition="1 rerouted track"'), badges);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task RuntimePanel_ShowsAccurateSyncBreakdownAndVisibleFailureReasons()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.formatRelativeTime = value => String(value);
            const threeHoursAgo = new Date(Date.now() - 3 * 3600e3).toISOString();
            const html = buildWatchlistRuntimeHealthCards({
                utcNow: new Date().toISOString(),
                runtime: { workerState: 'waiting', isRunning: false, pendingReconciliationRequests: 0,
                    lastAdmissionBlockReason: 'Waiting for 6 watchlist download claim(s) owned by live queue rows to finish downloading and importing.' },
                scheduler: { cycleCompletedUtc: new Date().toISOString(), nextCycleUtc: new Date(Date.now() + 3600e3).toISOString() },
                claims: { orphanedPending: 0, pending: 2 },
                targetSyncJobs: { due: 1, processing: 1, retryWaiting: 1, repairRequired: 0, blocked: 0,
                    oldestPendingUtc: threeHoursAgo,
                    lastError: 'plex did not expose the requested track IDs within 10 minutes of the scan finishing.' },
                platforms: []
            });
            assert.ok(html.includes('6 watchlist downloading'), html);
            assert.ok(html.includes('1 due'), html);
            assert.ok(html.includes('1 processing'), html);
            assert.ok(html.includes('plex did not expose'), html);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task RuntimePanel_BlockedCountUsesVisibleQueueRowText()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.formatRelativeTime = value => String(value);
            const html = buildWatchlistRuntimeHealthCards({
                utcNow: new Date().toISOString(),
                runtime: { workerState: 'waiting', isRunning: false, pendingReconciliationRequests: 0,
                    lastAdmissionBlockReason: 'Waiting for 19 watchlist download claim(s) owned by live queue rows to finish downloading and importing.' },
                scheduler: { cycleCompletedUtc: new Date().toISOString(), nextCycleUtc: new Date(Date.now() + 3600e3).toISOString() },
                claims: { orphanedPending: 0, pending: 2 },
                targetSyncJobs: {},
                platforms: []
            });
            assert.ok(html.includes('Blocked — 19 watchlist downloading'), html);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task RuntimePanel_StateShowsDisabledWhenWatchPreferenceOff()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.formatRelativeTime = value => String(value);
            const html = buildWatchlistRuntimeHealthCards({
                utcNow: new Date().toISOString(),
                runtime: { workerState: 'waiting', isRunning: false, pendingReconciliationRequests: 0 },
                scheduler: { cycleCompletedUtc: new Date().toISOString(), nextCycleUtc: new Date(Date.now() + 3600e3).toISOString() },
                claims: { orphanedPending: 0, pending: 0 },
                targetSyncJobs: {},
                watchEnabled: false,
                platforms: []
            });
            assert.ok(html.includes('Disabled'), html);
            assert.ok(!html.includes('· Waiting</span>'), html);
            const nextRunCell = html.split('Next run')[1].split('</div>')[0];
            assert.ok(!/in \\d+h/.test(nextRunCell) && !nextRunCell.includes('Due now'), nextRunCell);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task DisabledPlaylistBadges_RenderNothing()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            playlistWatchlistConnectedTargets = new Set(['plex']);
            const badges = renderPlaylistWatchlistPresentationBadges({
                trackCount: 163, syncedTrackCount: 2, missingTrackCount: 5, mappingRetryCount: 2,
                blockedTrackCount: 1, failedTrackCount: 1, destinationFolderId: null,
                configuredTargets: ['plex'],
                targetSyncCounts: [{targetService: 'plex', syncedTrackCount: 2}]});
            assert.equal(badges, '', badges);
            """);
    }

    [Fact]
    public async System.Threading.Tasks.Task WatchlistSourceFilter_RendersYouTubeMusicNameAndPreservesSourceKey()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const container = {
                innerHTML: '',
                querySelector: () => ({ dataset: { watchlistSourceFilter: 'ytmusic' } })
            };
            document.getElementById = id => id === 'playlistWatchlistSourcePills' ? container : null;
            refreshPlaylistWatchlistSourceFilter([{ source: 'ytmusic' }, { source: 'spotify' }, { source: 'boomplay' }, { source: 'deezer' }, { source: 'apple' }, { source: 'tidal' }, { source: 'audiomack' }]);
            assert.match(container.innerHTML, /class="soundtrack-pill watchlist-filter-button is-active" data-watchlist-source-filter="ytmusic" aria-pressed="true"><img class="watchlist-filter-source-icon" src="\/images\/icons\/youtube-music\.png" alt="" aria-hidden="true">YouTube Music<\/button>/);
            assert.ok(!container.innerHTML.includes('>ytmusic</button>'), container.innerHTML);
            assert.match(container.innerHTML, /data-watchlist-source-filter="spotify" aria-pressed="false"><img class="watchlist-filter-source-icon" src="\/images\/icons\/spotify\.png" alt="" aria-hidden="true">Spotify<\/button>/);
            for (const icon of ['boomplay.png', 'deezer.png', 'applemusic-dark.png', 'tidal.png', 'audiomack.png']) {
                assert.ok(container.innerHTML.includes(`/images/icons/${icon}`), `${icon} icon must render on its watchlist pill`);
            }
            assert.match(container.innerHTML, /data-watchlist-source-filter="apple"[^>]*><img[^>]*data-platform-icon="applemusic"/);
            assert.match(container.innerHTML, /data-watchlist-source-filter="boomplay" aria-pressed="false">.*Boomplay<\/button>/);
            assert.match(container.innerHTML, /data-watchlist-source-filter="audiomack" aria-pressed="false"><img class="watchlist-filter-source-icon" src="\/images\/icons\/audiomack\.png" alt="" aria-hidden="true">Audiomack<\/button>/);
            """);
    }

    [Fact]
    public void WatchlistFilters_SitInOneTrackWithAmberAttentionAndGreenSyncedStates()
    {
        var view = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "Views", "MediaManagement", "Index.cshtml"));
        var track = view.IndexOf("watchlist-filter-track", StringComparison.Ordinal);
        var statusGroup = view.IndexOf("watchlist-filter-chips", StringComparison.Ordinal);
        var sourceGroup = view.IndexOf("playlistWatchlistSourcePills", StringComparison.Ordinal);
        Assert.True(track >= 0 && track < statusGroup && statusGroup < sourceGroup,
            "Both filter groups must sit inside the single enclosing filter track.");

        var css = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "css", "library.css"));
        foreach (var (selector, token) in new[]
        {
            ("[data-watchlist-filter=\"attention\"]:not(.is-active)", "--warning-color"),
            ("[data-watchlist-filter=\"synced\"]:not(.is-active)", "--success-color")
        })
        {
            var start = css.IndexOf(selector, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing filter state rule for {selector}.");
            var block = css[start..Math.Min(css.Length, start + 480)];
            Assert.Contains(token, block, StringComparison.Ordinal);
            Assert.Contains("--filter-text:", block, StringComparison.Ordinal);
            Assert.Contains("--filter-surface:", block, StringComparison.Ordinal);
            Assert.Contains("--filter-edge:", block, StringComparison.Ordinal);
        }

        Assert.Contains(".watchlist-filter-source-icon", css, StringComparison.Ordinal);
        Assert.Contains("transform: skewX(-20deg);", css, StringComparison.Ordinal);
        Assert.Contains("min(l, 0.64)", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WatchlistMobileSearchSpansFullWidthAndFilterSectionsHaveClearGap()
    {
        var css = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "css", "library.css"));
        var mobileStart = css.IndexOf("@media (max-width: 720px)", StringComparison.Ordinal);
        Assert.True(mobileStart >= 0);
        var mobileBlock = css[mobileStart..(mobileStart + 900)];
        Assert.Contains(".watchlist-search-group", mobileBlock, StringComparison.Ordinal);
        Assert.Contains("flex: 1 1 100%;", mobileBlock, StringComparison.Ordinal);
        Assert.Contains("gap: 14px 14px;", mobileBlock, StringComparison.Ordinal);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        await page.SetContentAsync("""
            <style>:root { --primary-color:#00a8ff; --bg-secondary:#0a1222; --border-secondary:#26334d; --text-primary:#fff; --text-muted:#8fa0b8; }</style>
            <div class="watchlist-filter-row">
              <div class="watchlist-search-group">
                <label class="soundtrack-search-wrapper" for="playlistWatchlistSearchInput">
                  <input id="playlistWatchlistSearchInput" type="search" placeholder="Search playlists...">
                </label>
              </div>
              <div class="watchlist-filter-track">
                <div class="soundtrack-pill-row watchlist-filter-chips" role="group" aria-label="Filter playlists">
                  <button type="button" class="soundtrack-pill watchlist-filter-button is-active">All</button>
                  <button type="button" class="soundtrack-pill watchlist-filter-button">Needs attention</button>
                  <button type="button" class="soundtrack-pill watchlist-filter-button">Fully synced</button>
                </div>
                <div class="soundtrack-pill-row watchlist-filter-sources" role="group" aria-label="Source">
                  <button type="button" class="soundtrack-pill watchlist-filter-button is-active">All sources</button>
                  <button type="button" class="soundtrack-pill watchlist-filter-button">Spotify</button>
                </div>
              </div>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = css });

        var mobile = await page.EvaluateAsync<double[]>("""
            () => {
                const row = document.querySelector('.watchlist-filter-row').getBoundingClientRect();
                const input = document.getElementById('playlistWatchlistSearchInput').getBoundingClientRect();
                const chips = document.querySelector('.watchlist-filter-chips').getBoundingClientRect();
                const sources = document.querySelector('.watchlist-filter-sources').getBoundingClientRect();
                return [row.width, input.width, sources.top - chips.bottom];
            }
            """);
        Assert.InRange(Math.Abs(mobile[1] - mobile[0]), 0, 2);
        Assert.True(mobile[2] >= 12, $"space between filter sections must be clear on mobile, got {mobile[2]}px");

        // Desktop layout is unchanged: the search stays in its 300px slot.
        await page.SetViewportSizeAsync(1280, 900);
        var desktop = await page.EvaluateAsync<double[]>("""
            () => {
                const row = document.querySelector('.watchlist-filter-row').getBoundingClientRect();
                const input = document.getElementById('playlistWatchlistSearchInput').getBoundingClientRect();
                return [row.width, input.width];
            }
            """);
        Assert.True(desktop[1] <= 302 && desktop[1] < desktop[0],
            $"desktop search must keep its fixed slot, got {desktop[1]}px of {desktop[0]}px");
    }

    [Fact]
    public async System.Threading.Tasks.Task WatchlistFilterGroups_KeepIndependentSelectionAndPressedState()
    {
        await RunFullWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const button = (key, active = false) => ({
                dataset: key, pressed: String(active), active,
                classList: { toggle(_, on) { this.owner.active = on; } },
                setAttribute(name, value) { if (name === 'aria-pressed') this.pressed = value; },
                addEventListener(_, handler) { this.click = handler; }
            });
            const status = [
                button({ watchlistFilter: 'all' }, true),
                button({ watchlistFilter: 'attention' })
            ];
            const sources = [
                button({ watchlistSourceFilter: 'all' }, true),
                button({ watchlistSourceFilter: 'ytmusic' })
            ];
            [...status, ...sources].forEach(b => { b.classList.owner = b; });
            const row = {
                dataset: {},
                querySelectorAll(selector) {
                    return selector === '[data-watchlist-filter]' ? status : sources;
                }
            };
            const sourceGroup = {
                addEventListener(_, handler) { this.click = handler; }
            };
            const cards = { querySelectorAll() { return []; } };
            document.querySelector = selector => {
                if (selector === '.watchlist-filter-row') return row;
                if (selector.includes('SourcePills')) return sources.find(b => b.active);
                return status.find(b => b.active);
            };
            document.getElementById = id => ({
                playlistWatchlistSearchInput: { value: '', addEventListener() {} },
                playlistWatchlistSourcePills: sourceGroup,
                playlistWatchlistContainer: cards,
                playlistWatchlistFilterCount: { textContent: '' }
            })[id] || null;
            bindPlaylistWatchlistFilters();
            status[1].click();
            assert.equal(status[1].pressed, 'true');
            assert.equal(status[0].pressed, 'false');
            assert.equal(sources[0].pressed, 'true');
            sourceGroup.click({ target: { closest: () => sources[1] } });
            assert.equal(status[1].pressed, 'true');
            assert.equal(sources[0].pressed, 'false');
            assert.equal(sources[1].pressed, 'true');
            assert.equal(row.dataset.filtersBound, 'true');
            """);
    }

    private static async System.Threading.Tasks.Task RunFullWatchlistHarnessAsync(string assertions)
    {
        var source = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        const string bootstrap =
            "globalThis.document = { addEventListener:()=>{} };\n" +
            "globalThis.__pagehideHandlers = [];\n" +
            "globalThis.addEventListener = (type, handler) => { if (type === 'pagehide') globalThis.__pagehideHandlers.push(handler); };\n";
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(bootstrap + source + "\n" + assertions);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    private static async System.Threading.Tasks.Task RunMessageHarnessAsync(string assertions)
    {
        var source = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var healthStart = source.IndexOf("function buildWatchlistRuntimeHealthSummary(", StringComparison.Ordinal);
        var healthEnd = source.IndexOf("\nfunction ", healthStart + 10, StringComparison.Ordinal);
        var cardsStart = source.IndexOf("function toNonNegativeCount(", StringComparison.Ordinal);
        var cardsEnd = source.IndexOf("function renderPlaylistWatchlistPresentationBadges(", cardsStart, StringComparison.Ordinal);
        var loaderStart = source.IndexOf("let playlistWatchlistLoadPromise", StringComparison.Ordinal);
        var loaderEnd = source.IndexOf("\nglobalThis.loadPlaylistWatchlist", loaderStart, StringComparison.Ordinal);
        var harness = "const assert = require('node:assert/strict'); function formatRelativeTime(v){return String(v); } function escapeHtml(text){ if (text === null || text === undefined) return ''; return String(text).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('\"','&quot;').replaceAll(\"'\",'&#39;'); }\n"
            + source[healthStart..healthEnd] + "\n" + source[cardsStart..cardsEnd]
            + "\n" + source[loaderStart..loaderEnd] + "\n" + assertions;
        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    private void RunHealthHarness(string assertions)
    {
        if (!NodeIsAvailable())
        {
            return;
        }

        var script = File.ReadAllText(FindSourceFile("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var start = script.IndexOf("function buildWatchlistRuntimeHealthSummary(", StringComparison.Ordinal);
        var formatStart = script.IndexOf("function formatRelativeTime(", StringComparison.Ordinal);
        Assert.True(start >= 0, "the runtime health summary must stay liftable for this harness.");
        var end = script.IndexOf("\nfunction ", start + 10, StringComparison.Ordinal);
        Assert.True(end > start, "the runtime health summary function must be closed by the next function.");
        var summary = script[start..end];
        string format;
        if (formatStart >= 0)
        {
            var formatEnd = script.IndexOf("\nfunction ", formatStart + 10, StringComparison.Ordinal);
            format = formatEnd > formatStart ? script[formatStart..formatEnd] : script[formatStart..];
        }
        else
        {
            format = "function formatRelativeTime(value){ return 'at ' + String(value); }";
        }

        var harness = $$"""
            const assert = require('node:assert/strict');
            function escapeHtml(text) {
                if (text === null || text === undefined) return '';
                return String(text).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;').replaceAll("'","&#39;");
            }
            {{format}}
            {{summary}}
            {{assertions}}
            """;
        var process = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var node = System.Diagnostics.Process.Start(process)!;
        node.StandardInput.Write(harness);
        node.StandardInput.Close();
        Assert.True(node.WaitForExit(30000), node.StandardError.ReadToEnd());
        var error = node.StandardError.ReadToEnd();
        Assert.True(node.ExitCode == 0, error);
    }

    private static bool NodeIsAvailable()
    {
        try
        {
            using var probe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (probe is null)
            {
                return false;
            }

            return probe.WaitForExit(10000) && probe.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string FindSourceFile(params string[] pathParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(new[] { directory.FullName }.Concat(pathParts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Unable to locate {Path.Combine(pathParts)}.");
    }
}
