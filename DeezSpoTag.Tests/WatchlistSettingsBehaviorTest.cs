using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class WatchlistSettingsBehaviorTest : IDisposable
{
    [Fact]
    public void ArtistSettingsReusePlaylistDownloadOptionsAndCustomEngineOrder()
    {
        var source = File.ReadAllText(Path.Join(ResolveRepoRoot(), "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var start = source.IndexOf("async function openArtistSettingsPanel", StringComparison.Ordinal);
        var end = source.IndexOf("async function openSharedPlaylistArtworkPickerViaShared", start, StringComparison.Ordinal);
        var body = source[start..end];

        Assert.DoesNotContain(".filter(option => String(option.value || '').trim().toLowerCase() !== 'custom')", body, StringComparison.Ordinal);
        Assert.Contains("...playlistDownloadModeOptions", body, StringComparison.Ordinal);
        Assert.Contains("createWatchlistDownloadEngineOrderSection", body, StringComparison.Ordinal);
        Assert.Contains("downloadEngineOrder", body, StringComparison.Ordinal);
    }

    [Fact]
    public void WatchInterval_ExplainsCompletionAnchoredFullRunSchedule()
    {
        var repoRoot = ResolveRepoRoot();
        var settingsView = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

        Assert.Contains("data-tooltip-target=\"watchPollIntervalSeconds\"", settingsView, StringComparison.Ordinal);
        Assert.Contains("min=\"21600\"", settingsView, StringComparison.Ordinal);
        Assert.Contains("value=\"21600\"", settingsView, StringComparison.Ordinal);
        Assert.Contains("Minimum 6 hours (21600 seconds) between snapshot fetches.", settingsView, StringComparison.Ordinal);
        Assert.Contains("Finished batches of 50 keep releasing the next batch and syncing", settingsView, StringComparison.Ordinal);
        Assert.Contains("current batch has finished downloading and been imported", settingsView, StringComparison.Ordinal);
    }

    private const string WatchMaxItemsPerRunName = "WatchMaxItemsPerRun";
    private const string WatchMaxReleasesPerArtistName = "WatchMaxReleasesPerArtist";
    private const string WatchMaxReleasesPerArtistJsonName = "watchMaxReleasesPerArtist";
    private const string WatchMaxTracksPerPlaylistCheckJsonName = "watchMaxTracksPerPlaylistCheck";
    private const string WatchArtistTopSongsEnabledJsonName = "watchArtistTopSongsEnabled";
    private const string WatchArtistLatestReleasesOnlyJsonName = "watchArtistLatestReleasesOnly";
    private const string AlbumGroup = "album";
    private const string SingleGroup = "single";
    private const string AppearsOnGroup = "appears_on";
    private const string CompilationGroup = "compilation";

    private readonly string _tempRoot;
    private readonly TestConfigRootScope _configScope;
    private readonly DeezSpoTagSettingsService _settingsService;

    public WatchlistSettingsBehaviorTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watchlist-settings-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _configScope = new TestConfigRootScope(_tempRoot);
        _settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
    }

    [Fact]
    public void SaveSettings_EmptyWatchlistAlbumGroups_RestoresDefaultGroups()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchedArtistAlbumGroup = new List<string>();

        _settingsService.SaveSettings(settings);

        var persisted = _settingsService.LoadSettings();
        Assert.Equal(new[] { AlbumGroup, SingleGroup }, persisted.WatchedArtistAlbumGroup);
    }

    [Fact]
    public void SaveSettings_WatchlistAlbumGroups_AreCanonicalAndDropUnknownValues()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchedArtistAlbumGroup = new List<string>
        {
            " Single ",
            "appearson",
            "compilations",
            "unsupported",
            SingleGroup
        };

        _settingsService.SaveSettings(settings);

        var persisted = _settingsService.LoadSettings();
        Assert.Equal(new[] { AppearsOnGroup, CompilationGroup, SingleGroup }, persisted.WatchedArtistAlbumGroup);
    }

    [Fact]
    public void SaveSettings_WatchIntervalBelowSixHours_RestoresMinimum()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchPollIntervalSeconds = 3600;

        _settingsService.SaveSettings(settings);

        var persisted = _settingsService.LoadSettings();
        Assert.Equal(DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings.MinimumWatchPollIntervalSeconds, persisted.WatchPollIntervalSeconds);
        Assert.Equal(6 * 60 * 60, persisted.WatchPollIntervalSeconds);
    }

    [Fact]
    public void SaveSettings_WatchMaxItemsPerRunAboveFifty_RestoresDefault()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchMaxItemsPerRun = 100;
        settings.WatchMaxReleasesPerArtist = 100;
        settings.WatchMaxTracksPerPlaylistCheck = 500;

        _settingsService.SaveSettings(settings);

        var persisted = _settingsService.LoadSettings();
        Assert.Equal(50, persisted.WatchMaxItemsPerRun);
        Assert.Equal(100, persisted.WatchMaxReleasesPerArtist);
        Assert.Equal(500, persisted.WatchMaxTracksPerPlaylistCheck);
    }

    [Fact]
    public void SaveSettings_InvalidNestedWatchLimits_NormalizeIndependently()
    {
        var settings = _settingsService.LoadSettings();
        settings.WatchMaxItemsPerRun = 25;
        settings.WatchMaxReleasesPerArtist = 101;
        settings.WatchMaxTracksPerPlaylistCheck = 501;

        _settingsService.SaveSettings(settings);

        var persisted = _settingsService.LoadSettings();
        Assert.Equal(25, persisted.WatchMaxItemsPerRun);
        Assert.Equal(50, persisted.WatchMaxReleasesPerArtist);
        Assert.Equal(50, persisted.WatchMaxTracksPerPlaylistCheck);
    }

    [Fact]
    public void ArtistWatch_NormalizesProviderAlbumGroups_ConsistentlyForSpotifyAppleAndDeezer()
    {
        var normalized = ArtistWatchService.NormalizeAlbumGroups(new[]
        {
            " Single ",
            "appears-on",
            "compile",
            "unsupported",
            SingleGroup
        });

        Assert.Equal(new[] { AppearsOnGroup, CompilationGroup, SingleGroup }, normalized);
    }

    [Fact]
    public void SettingsView_DoesNotExposeGlobalArtistAlbumGroupPreferences()
    {
        var repoRoot = ResolveRepoRoot();
        var viewPath = Path.Join(repoRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml");
        Assert.True(File.Exists(viewPath), $"Missing settings view: {viewPath}");

        var source = File.ReadAllText(viewPath);
        Assert.DoesNotContain("Artist Album Groups", source, StringComparison.Ordinal);
        Assert.DoesNotContain("watchAlbumGroupAlbum", source, StringComparison.Ordinal);
        Assert.DoesNotContain("watchAlbumGroupSingle", source, StringComparison.Ordinal);
        Assert.DoesNotContain("watchAlbumGroupCompilation", source, StringComparison.Ordinal);
        Assert.DoesNotContain("watchAlbumGroupAppearsOn", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Select at least one artist album group.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("settings.watchedArtistAlbumGroup.length === 0", source, StringComparison.Ordinal);
        Assert.Contains("Max Missing Tracks Queued Per Run", source, StringComparison.Ordinal);
        Assert.Contains(WatchMaxReleasesPerArtistJsonName, source, StringComparison.Ordinal);
        Assert.Contains(WatchMaxTracksPerPlaylistCheckJsonName, source, StringComparison.Ordinal);
        Assert.Contains(WatchArtistTopSongsEnabledJsonName, source, StringComparison.Ordinal);
        Assert.Contains(WatchArtistLatestReleasesOnlyJsonName, source, StringComparison.Ordinal);
        Assert.Contains("watchedArtistAlbumGroup: Array.isArray(baseSettings.watchedArtistAlbumGroup) ? [...baseSettings.watchedArtistAlbumGroup] : []", source, StringComparison.Ordinal);
    }

    [Fact]
    public void WatchlistSettings_DoNotExposeObsoleteSmoothSyncToggle()
    {
        var repoRoot = ResolveRepoRoot();
        var viewSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));
        var admission = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistQueueAdmissionService.cs"));
        var settingsModel = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Core", "Models", "Settings", "DeezSpoTagSettings.cs"));
        Assert.DoesNotContain("WatchSmoothSyncEnabled", settingsModel, StringComparison.Ordinal);
        Assert.DoesNotContain("watchSmoothSyncEnabled", viewSource, StringComparison.Ordinal);
        Assert.DoesNotContain("HasActiveDownloadPipelineAsync", admission, StringComparison.Ordinal);
        Assert.Contains("EvaluateDownloadGateAsync", admission, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsView_DoesNotExposeWatchlistAutomaticDownloadSource()
    {
        var repoRoot = ResolveRepoRoot();
        var settingsSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

        Assert.DoesNotContain("id=\"automaticDownloadSource\"", settingsSource, StringComparison.Ordinal);
        Assert.DoesNotContain("automaticDownloadSource:", settingsSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Automatic source", settingsSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistSettings_UseIndependentSyncTargetCheckboxes()
    {
        var repoRoot = ResolveRepoRoot();
        var watchlistScriptSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Contains("createPlaylistSyncTargetsSection", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("playlistSyncTargetOptions", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("data-playlist-sync-target", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("syncTargets:", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ps-service-select", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("data-playlist-service", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("playlistServerOptions", watchlistScriptSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ArtistSettings_UseCreatedDownloadModeSectionAndShowEveryMonitoredSource()
    {
        var repoRoot = ResolveRepoRoot();
        var watchlistScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Contains("const artistDownloadMode = createPlaylistSettingsSelectSection", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("panel.appendChild(downloadModeSection);", watchlistScript, StringComparison.Ordinal);
        Assert.DoesNotContain("downloadModeSection.appendChild(downloadModeTitle)", watchlistScript, StringComparison.Ordinal);
        Assert.DoesNotContain("downloadModeSection.appendChild(downloadModeSelect)", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("item.spotifyId ?", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("item.deezerId ?", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("item.appleId ?", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("item.qobuzId ?", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("item.tidalId ?", watchlistScript, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsView_CustomDownloadSourceOrderIsCollapsible()
    {
        var repoRoot = ResolveRepoRoot();
        var settingsSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

        Assert.Contains("id=\"downloadEngineOrderToggle\"", settingsSource, StringComparison.Ordinal);
        Assert.Contains("id=\"downloadEngineOrderSummary\"", settingsSource, StringComparison.Ordinal);
        Assert.Contains("id=\"downloadEngineOrderEditor\" hidden", settingsSource, StringComparison.Ordinal);
        Assert.Contains("setDownloadEngineOrderEditorExpanded", settingsSource, StringComparison.Ordinal);
        Assert.Contains("updateDownloadEngineOrderSummary", settingsSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatchCustomDownloadSource_IsPerPlaylistAndQueuedWithIntentOrder()
    {
        var repoRoot = ResolveRepoRoot();
        var catalogSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Download", "DownloadSourceCatalog.cs"));
        var controllerSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "LibraryPlaylistWatchlistApiController.cs"));
        var repositorySource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var playlistWatchSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var downloadIntentSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "DownloadIntentService.cs"));
        var intentModelSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Download", "Shared", "Models", "DownloadIntent.cs"));
        var watchlistScriptSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Equal("custom", WatchlistPreferenceNormalizer.PreferredEngine(" Custom "));
        Assert.Contains("new(Custom, \"Custom\")", catalogSource, StringComparison.Ordinal);
        Assert.Contains("DownloadEngineOrderSettings? DownloadEngineOrder", controllerSource, StringComparison.Ordinal);
        Assert.Contains("NormalizePlaylistDownloadEngineOrder", controllerSource, StringComparison.Ordinal);
        Assert.Contains("download_engine_order_json", repositorySource, StringComparison.Ordinal);
        Assert.Contains("DownloadEngineOrder = options.DownloadEngineOrder ?? DownloadEngineOrderSettings.CreateDefault()", playlistWatchSource, StringComparison.Ordinal);
        Assert.Contains("ApplyIntentDownloadEngineOrder", downloadIntentSource, StringComparison.Ordinal);
        Assert.Contains("public DownloadEngineOrderSettings? DownloadEngineOrder { get; set; }", intentModelSource, StringComparison.Ordinal);
        Assert.Contains("createWatchlistDownloadEngineOrderSection", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("downloadEngineOrder: values.downloadEngineOrder", watchlistScriptSource, StringComparison.Ordinal);
    }

    [Fact]
    public void WatchMaxItemsPerRun_IsOnlyUsedBySchedulerAndSettingsContract()
    {
        var repoRoot = ResolveRepoRoot();
        var serviceRoot = Path.Join(repoRoot, "DeezSpoTag.Web", "Services");

        var artistWatchSource = File.ReadAllText(Path.Join(serviceRoot, "ArtistWatchService.cs"));
        var playlistWatchSource = File.ReadAllText(Path.Join(serviceRoot, "WatchlistEngine.cs"));
        var hostedSource = File.ReadAllText(Path.Join(serviceRoot, "WatchlistRunCoordinator.cs"));
        var repoSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var artistControllerSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "LibraryWatchlistApiController.cs"));
        var watchlistScriptSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.DoesNotContain(WatchMaxItemsPerRunName, artistWatchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("BeginRunIfInactive(watchSettings.WatchMaxItemsPerRun)", playlistWatchSource, StringComparison.Ordinal);
        Assert.DoesNotContain(
            WatchMaxItemsPerRunName,
            playlistWatchSource,
            StringComparison.Ordinal);
        Assert.Contains(WatchMaxItemsPerRunName, hostedSource, StringComparison.Ordinal);
        Assert.Contains(WatchMaxReleasesPerArtistName, artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("ResolveArtistAlbumGroups(artist)", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("DefaultArtistAlbumGroups = new[] { AlbumGroup, SingleGroup }", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("artist.TopSongsEnabled ?? false", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("artist.LatestReleasesOnly ?? false", artistWatchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("artist.WatchedAlbumGroups ?? settings.WatchedArtistAlbumGroup", artistWatchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("settings.WatchArtistTopSongsEnabled", artistWatchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("settings.WatchArtistLatestReleasesOnly", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("top-track:", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("artist-top:", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("UpdateWatchlistPreferencesAsync", repoSource, StringComparison.Ordinal);
        Assert.Contains("{artistId:long}/preferences", artistControllerSource, StringComparison.Ordinal);
        Assert.Contains("/api/library/watchlist/${encodeURIComponent(artistId)}/preferences", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("watchedArtistAlbumGroup", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("watchArtistTopSongsEnabled", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("watchArtistLatestReleasesOnly", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("const selectedGroups = Array.isArray(currentGroups) && currentGroups.length > 0", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains(": ['album', 'single'];", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("globalSettings.watchedArtistAlbumGroup", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("globalSettings.watchArtistTopSongsEnabled", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("globalSettings.watchArtistLatestReleasesOnly", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("preferredEngine", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("routingRules", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("Apply globally", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("/routing-rules/apply-globally", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("data-artist-engine", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("data-artist-routing-rules", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("fetchJson('/api/library/playlists', { signal })", watchlistScriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/library/playlists?refreshFromSource=true", watchlistScriptSource, StringComparison.Ordinal);
        Assert.Contains("PreferredEngine", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("RoutingRules", artistWatchSource, StringComparison.Ordinal);
        Assert.Contains("preferred_engine", repoSource, StringComparison.Ordinal);
        Assert.Contains("routing_rules_json", repoSource, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.PreferredEngine", artistControllerSource, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.RoutingRules", artistControllerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_RefreshesFullSnapshotAndUsesSnapshotCache()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));

        Assert.Contains("WatchUseSnapshotIdChecking", source, StringComparison.Ordinal);
        // One shared, configurable snapshot ceiling replaces the former int.MaxValue sentinel.
        Assert.Contains("var maxCandidates = ResolveSnapshotTrackLimit();", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CompletePlaylistCandidateFetchCount", source, StringComparison.Ordinal);
        Assert.Contains("FetchLivePlaylistSnapshotAsync(source, sourceId, maxCandidates, cancellationToken)", source, StringComparison.Ordinal);
        Assert.Contains("UpdatePlaylistWatchlistMetadataAsync", source, StringComparison.Ordinal);
        Assert.Contains("RemovePlaylistWatchTracksNotInAsync", source, StringComparison.Ordinal);
        Assert.Contains("FetchPlaylistTrackPageAsync(", source, StringComparison.Ordinal);
        Assert.Contains("Math.Min(100, maxCandidates)", source, StringComparison.Ordinal);
        Assert.Contains("while (candidates.Count < maxCandidates)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaxPlaylistCandidateFetchCount = 1000", source, StringComparison.Ordinal);
        Assert.DoesNotContain("LimitLivePlaylistSnapshot", source, StringComparison.Ordinal);
        Assert.Contains("GetBoomplayPlaylistWatchDataAsync", source, StringComparison.Ordinal);
        Assert.Contains("GetPlaylistAsync(playlistId, cancellationToken, bypassCache: true)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlaylistAsync(playlistId, includeTracks:", source, StringComparison.Ordinal);
        Assert.Contains("IsComplete: playlistData != null", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IsBoomplayCandidateMappingComplete", source, StringComparison.Ordinal);
        Assert.Contains("BuildCurrentPlaylistDto(playlist, source, sourceId, liveSnapshot, liveTrackCount)", source, StringComparison.Ordinal);
        Assert.Contains("HasPlaylistSourceChanged(", source, StringComparison.Ordinal);
        Assert.Contains("artworkInspection?.Changed == true", source, StringComparison.Ordinal);
        // The snapshot visit itself never schedules target sync; the coordinator records
        // the request only after the run has stored snapshots and reconciled the library.
        Assert.DoesNotContain("SchedulePlaylistTargetSyncAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SyncPlaylistAsync(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildMediaSyncNotReadyStatus", source, StringComparison.Ordinal);
        Assert.DoesNotContain("media_sync_not_ready_", source, StringComparison.Ordinal);
        Assert.Contains("ShouldKeepSharedQueueClaimPending(result)", source, StringComparison.Ordinal);
        Assert.Contains("UpsertPlaylistWatchDownloadClaimsAsync", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistHistoryStatus.DuplicateSharedTrackLinked", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistHistoryStatus.MetadataRefreshed", source, StringComparison.Ordinal);
        Assert.DoesNotContain("source_unchanged", source, StringComparison.Ordinal);
        Assert.DoesNotContain("pre_sync_run", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TryNotifyDuplicateWatchClaimAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_UsesSingleQueuePlannerBeforeQueueAdmission()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var dedupeSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Download", "DownloadDedupeService.cs"));

        Assert.Contains(": await SelectMissingPlaylistTracksAsync(", source, StringComparison.Ordinal);
        Assert.Contains("queueOptions,", source, StringComparison.Ordinal);
        Assert.Contains("GetRequiredService<DownloadDedupeService>()", source, StringComparison.Ordinal);
        Assert.Contains("DownloadDedupeService.FromDownloadIntent", source, StringComparison.Ordinal);
        Assert.Contains("preparedIntent", source, StringComparison.Ordinal);
        Assert.Contains("HandlePreQueueDedupeDecisionAsync", source, StringComparison.Ordinal);
        Assert.Contains("RecoverInvalidPendingWatchClaimsAsync", source, StringComparison.Ordinal);
        Assert.Contains("GetPlaylistWatchDownloadClaimsForPlaylistAsync", source, StringComparison.Ordinal);
        Assert.Contains("TryHandleQueueDuplicateForWatchlistAsync", source, StringComparison.Ordinal);
        Assert.Contains("IsPendingWatchClaimStillOwnedByQueue", source, StringComparison.Ordinal);
        Assert.Contains("queue_duplicate", source, StringComparison.Ordinal);
        Assert.Contains("library_quality_not_higher", source, StringComparison.Ordinal);
        Assert.Contains("case \"library_quality_not_higher\":", source, StringComparison.Ordinal);
        Assert.Contains("case \"library_duplicate\":", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PersistReviewLocalMatchAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ShouldMarkWatchTrackAsReview", source, StringComparison.Ordinal);
        Assert.Contains("identity.IsAmbiguous", source, StringComparison.Ordinal);
        Assert.Contains("\"review\"", source, StringComparison.Ordinal);
        Assert.Contains("decision.LocalTrackId", source, StringComparison.Ordinal);
        Assert.Contains("UpdatePlaylistWatchTrackVerificationsAsync", source, StringComparison.Ordinal);
        Assert.Contains("blocklist_match", source, StringComparison.Ordinal);
        Assert.Contains("TryRecordWatchDownloadClaimsAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TryMarkWatchTrackCompletedAsync", source, StringComparison.Ordinal);
        Assert.Contains("CheckLibraryPresenceAsync", source, StringComparison.Ordinal);
        Assert.True(
            source.IndexOf(": await SelectMissingPlaylistTracksAsync(", StringComparison.Ordinal)
            < source.IndexOf("UpsertPlaylistWatchMissingTracksAsync(", StringComparison.Ordinal),
            "Missing-track selection must populate the durable missing-track ledger.");
        var coordinatorSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        Assert.True(
            coordinatorSource.IndexOf("ReconcilePlaylistWatchMissingTracksWithLibraryAsync(stoppingToken)", StringComparison.Ordinal)
            < coordinatorSource.IndexOf("RequestTargetSyncAfterLibraryReconciliationAsync(", StringComparison.Ordinal),
            "Watchlist sync is requested only after the run has reconciled the library contents.");
        Assert.True(
            source.IndexOf("public async Task<IReadOnlyList<PlaylistReconciliationResult>> AdmitDueMissingTracksFromLedgerAsync(", StringComparison.Ordinal) > 0,
            "Queue admission must use the cached missing-track ledger and must not wait for target sync.");
        Assert.DoesNotContain("AdmitMissing" + "TrackRowsAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PlaylistReconciliationMode.QueueMissingOnly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ShouldBlockTrack(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("HandleBlockedWatchIntentAsync", source, StringComparison.Ordinal);
        Assert.Contains("public static DownloadDedupeRequest FromDownloadIntent(", dedupeSource, StringComparison.Ordinal);
        Assert.Contains("options.WatchlistOrigin", source, StringComparison.Ordinal);
        // The artist-origin budget bypass was removed: every queue admission enforces the
        // per-run budget through the shared ledger path.
        Assert.DoesNotContain("ArtistWatchOrigin", source, StringComparison.Ordinal);
        Assert.DoesNotContain("enforcePlaylistRunBudget", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_PersistsIncompleteUntilNoOutstandingWorkRemains()
    {
        var repoRoot = ResolveRepoRoot();
        var engine = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var admission = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistQueueAdmissionService.cs"));
        var ui = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Contains("WatchlistPlaylistState.Incomplete", engine, StringComparison.Ordinal);
        Assert.Contains("WatchQueueStopReason.Incomplete", engine, StringComparison.Ordinal);
        Assert.Contains("remainingQueueableTracks > 0", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("SchedulePlaylistTargetSyncAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("hasIncompleteTargetSync", engine, StringComparison.Ordinal);
        Assert.Contains("Incomplete,", admission, StringComparison.Ordinal);
        Assert.DoesNotContain("const visitFinished =", ui, StringComparison.Ordinal);
        Assert.DoesNotContain("presentation?.hasIncompleteSync && visitFinished", ui, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_DownloadOnlyPlaylistsSkipTargetSyncWithoutBlockingQueuePlanning()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));

        Assert.Contains("PlaylistSyncDisabledDownloadMonitoringMessage", source, StringComparison.Ordinal);
        Assert.Contains("\"Playlist sync disabled; continuing with download monitoring.\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("await SchedulePlaylistTargetSyncAsync(", source, StringComparison.Ordinal);
        Assert.Contains("var forcedSyncWithoutTargets = forceMediaServerSync && !hasConfiguredPlaylistSyncTargets;", source, StringComparison.Ordinal);
        Assert.Contains("NoTargetServerSelectedMessage", source, StringComparison.Ordinal);
        // Download-only playlists (no configured targets/destination) record no sync
        // request at trigger 1 and keep planning downloads exactly as before.
        Assert.DoesNotContain("EnqueueWatchlistPlaylistSyncJobsAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("No playlist sync targets configured", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TrySyncAvailablePlaylistTracksAsync(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("await WatchlistPerformanceMeasurement.TimeAsync(\"target_membership\", () => ApplyKnownTargetMembershipInlineAsync(", source, StringComparison.Ordinal);

        var syncCallIndex = source.IndexOf("PlaylistSyncDisabledDownloadMonitoringMessage", StringComparison.Ordinal);
        var queueAdmissionIndex = source.IndexOf("public async Task<IReadOnlyList<PlaylistReconciliationResult>> AdmitDueMissingTracksFromLedgerAsync(", StringComparison.Ordinal);
        Assert.True(syncCallIndex >= 0);
        Assert.True(queueAdmissionIndex > syncCallIndex);
        Assert.DoesNotContain("AdmitMissing" + "TrackRowsAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_DoesNotReuseCachedSnapshotsAsCurrentEvidence()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));

        Assert.DoesNotContain("cachedCandidatesComplete", source, StringComparison.Ordinal);
        Assert.Contains("return Prepared(snapshot, wasExpanded: true);", source, StringComparison.Ordinal);
        Assert.Contains("FetchLivePlaylistSnapshotAsync(source, sourceId, maxCandidates, cancellationToken)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_FollowGlobalRemainsDistinctFromExplicitAuto()
    {
        var repoRoot = ResolveRepoRoot();
        var serviceSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var uiSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Contains("{ value: '', label: 'Follow global download source' }", uiSource, StringComparison.Ordinal);
        Assert.Contains("preferredEngine: value?.preferredEngine || null", uiSource, StringComparison.Ordinal);
        Assert.Contains("var globalSettings = _settingsService.LoadSettings();", serviceSource, StringComparison.Ordinal);
        Assert.Contains("ManualDownloadPreferenceResolver.ResolvePreferredEngine(globalSettings)", serviceSource, StringComparison.Ordinal);
        Assert.Contains("itemDownloadEngineOrder ?? globalSettings.DownloadEngineOrder", serviceSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_ActivePlaylistRetentionCannotOverridePriorityOrder()
    {
        var repoRoot = ResolveRepoRoot();
        var serviceSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var hostedSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));

        Assert.DoesNotContain("ShouldKeepPlaylistActive", serviceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("KeepActivePlaylist", serviceSource, StringComparison.Ordinal);
        Assert.Contains("RunBudget", serviceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolutionBudget", serviceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("if (result.QueuedTracks <= 0)", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("if (result.KeepActivePlaylist)", hostedSource, StringComparison.Ordinal);
        Assert.Contains("var remainingQuota = _queueAdmission.GetRemaining();", serviceSource, StringComparison.Ordinal);
        Assert.Contains("if (remainingQuota <= 0)", serviceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveInitialPlaylistItem", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("AdvanceToNextPlaylistAsync", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveNextPlaylistItemAfter", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IsRecentExplicitPlaylistFocus", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("state.LastProgressUtc.HasValue", hostedSource, StringComparison.Ordinal);
        Assert.Contains("foreach (var activeItem in playlistItems)", hostedSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_StatusesRemainSpecificInsteadOfGenericQueueFailures()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));

        Assert.Contains("ResolveQueueFailureMessage", source, StringComparison.Ordinal);
        Assert.Contains("ResolveQueueStopStatus", source, StringComparison.Ordinal);
        Assert.Contains("queue_budget_reached", source, StringComparison.Ordinal);
        Assert.DoesNotContain("resolution_budget_reached", source, StringComparison.Ordinal);
        Assert.Contains("track_queue_deferred", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Playlist reconciled with queue failures.", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistTrackStatus_PreservesUpgradedLiveQueuePrecedence()
    {
        var synced = CreatePlaylistTrackStatus(
            status: "completed",
            localTrackId: 42,
            identityStatus: "verified",
            syncStatus: "playlist_synced");
        var local = CreatePlaylistTrackStatus(
            status: "completed",
            localTrackId: 42,
            identityStatus: "verified");

        Assert.Equal(
            "downloading",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(false, synced, "running").Status);
        Assert.Equal(
            "synced",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(false, synced, "failed").Status);
        Assert.Equal(
            "failed",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(false, null, "failed").Status);
        Assert.Equal(
            "library",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(false, local, "cancelled").Status);
        Assert.Equal(
            "missing",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(false, null, null).Status);
        Assert.Equal(
            "missing",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(
                false,
                CreatePlaylistTrackStatus(status: "queued"),
                null).Status);
        Assert.Equal(
            "blocked",
            WatchlistApiController.ResolvePlaylistTrackLocationStatus(true, synced, "running").Status);
    }

    [Fact]
    public void PlaylistTrackStatus_UnmappedShowsUnmappedState()
    {
        var unmapped = CreatePlaylistTrackStatus(status: "failed", syncStatus: "unmapped");
        var location = WatchlistApiController.ResolvePlaylistTrackLocationStatus(false, unmapped, null);
        Assert.Equal("unmapped", location.Status);
        Assert.Equal("Unmapped", location.Label);
    }

    [Fact]
    public void PlaylistTrackStatus_NotDownloadedRendersBlankMissingState()
    {
        // Design on every platform: a file that has not downloaded shows no State pill
        // ("missing" renders blank). A stale watch-status of failed/canceled must not
        // resurrect a Failed pill for a never-queued missing track.
        Assert.Equal("missing", WatchlistApiController.ResolvePlaylistTrackLocationStatus(
            false, CreatePlaylistTrackStatus(status: "failed", syncStatus: "missing"), null).Status);
        Assert.Equal("missing", WatchlistApiController.ResolvePlaylistTrackLocationStatus(
            false, CreatePlaylistTrackStatus(status: "failed", syncStatus: "failed"), null).Status);
        Assert.Equal("missing", WatchlistApiController.ResolvePlaylistTrackLocationStatus(
            false, CreatePlaylistTrackStatus(status: "missing", syncStatus: "missing"), null).Status);
        Assert.Equal("missing", WatchlistApiController.ResolvePlaylistTrackLocationStatus(
            false, CreatePlaylistTrackStatus(status: "canceled", syncStatus: "missing"), null).Status);

        // A live claimed queue failure is still surfaced as Failed.
        Assert.Equal("failed", WatchlistApiController.ResolvePlaylistTrackLocationStatus(
            false, CreatePlaylistTrackStatus(status: "failed", syncStatus: "missing"), "failed").Status);
    }

    [Fact]
    public void PlaylistTrackStatus_UsesOnlyExplicitPlaylistQueueClaims()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));

        Assert.Contains("GetPlaylistWatchDownloadClaimsForPlaylistAsync", source, StringComparison.Ordinal);
        Assert.Contains("return (claimedTasks ?? [])", source, StringComparison.Ordinal);
        Assert.DoesNotContain("QueueTaskMatchesCandidate", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ReadQueuePayloadId", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistTrackStatus_DoesNotTreatEngineCompletionAsLibraryPresence()
    {
        var repoRoot = ResolveRepoRoot();
        var controllerSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));
        var appSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Download",
            "Shared",
            "DeezSpoTagApp.cs"));
        var helperSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Download",
            "Shared",
            "EngineAudioPostDownloadHelper.cs"));

        Assert.Contains("InLocalLibrary = persistedStatus?.LocalTrackId.HasValue == true", controllerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("NormalizeStatusText(persistedStatus?.Status) is \"completed\" or \"complete\"", controllerSource, StringComparison.Ordinal);
        Assert.Contains("private const string DownloadedStatus = \"downloaded\";", appSource, StringComparison.Ordinal);
        Assert.Contains("private const string DownloadedStatus = \"downloaded\";", helperSource, StringComparison.Ordinal);
        Assert.Contains("MarkSharedWatchDownloadClaimsDownloadedAsync", appSource, StringComparison.Ordinal);
        Assert.Contains("MarkSharedWatchDownloadClaimsDownloadedAsync", helperSource, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatePlaylistWatchDownloadClaimStatusAsync(\n                queueUuid,\n                CompletedStatus", appSource, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatePlaylistWatchDownloadClaimStatusAsync(\n                resolvedQueueUuid,\n                CompletedStatus", helperSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatchClaims_CompleteOnlyAfterFinalizationVerification()
    {
        var repoRoot = ResolveRepoRoot();
        var repositorySource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Library",
            "LibraryRepository.cs"));
        var finalizationSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistFinalizationService.cs"));
        var watchSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));
        var hostedSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistRunCoordinator.cs"));
        var recoveryPolicySource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Services",
            "Download",
            "Queue",
            "DownloadQueueRecoveryPolicy.cs"));

        Assert.Contains("WHEN @localTrackId IS NOT NULL AND @identityStatus <> 'review' THEN 'completed'", repositorySource, StringComparison.Ordinal);
        Assert.Contains("WHEN @identityStatus = 'missing' AND lower(status) IN ('completed', 'complete', 'downloaded') THEN 'missing'", repositorySource, StringComparison.Ordinal);
        Assert.Contains("UpdatePlaylistWatchDownloadClaimStatusAsync(\n                item.QueueUuid,\n                notification.Source,", finalizationSource, StringComparison.Ordinal);
        // Finalization no longer depends on settings or the run signal: it verifies and
        // completes claims only, and never requests a reconciliation cycle.
        Assert.DoesNotContain("DeezSpoTagSettingsService settingsService", finalizationSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_settingsService.LoadSettings().WatchEnabled", finalizationSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_runSignal.Request", finalizationSource, StringComparison.Ordinal);
        Assert.Contains("DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue", hostedSource, StringComparison.Ordinal);
        Assert.Contains("PostDownloadPendingLease", recoveryPolicySource, StringComparison.Ordinal);
        Assert.Contains("enrichmentStatus == \"running\" || finalizationStatus == \"running\"", recoveryPolicySource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatch_InitialTargetSyncDoesNotBlockQueueAdmission()
    {
        var repoRoot = ResolveRepoRoot();
        var watchSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var syncSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));
        var postDownloadSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistPostDownloadSyncService.cs"));

        Assert.DoesNotContain("ShouldBlockUnsafeMirrorSync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Mirror sync blocked because", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("\"sync_incomplete\"", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("\"sync_failed\"", watchSource, StringComparison.Ordinal);
        Assert.Contains("queueResult.FailedCount == 0,", watchSource, StringComparison.Ordinal);
        // Neither the snapshot visit nor artwork refresh schedules sync work inline; the
        // coordinator records requests after reconciliation and the worker executes them,
        // so admission is never behind a remote target call.
        Assert.DoesNotContain("SchedulePlaylistTargetSyncAsync", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ScheduleArtworkForTargetAsync", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("await WatchlistPerformanceMeasurement.TimeAsync(\"target_membership\", () => ApplyKnownTargetMembershipInlineAsync(", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueMembershipJobsForResolvedUnsyncedIdentitiesAsync", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueMembershipJobsForResolvedUnsyncedIdentitiesAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistPlaylistSyncJobAsync", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("WatchlistPlaylistState.WaitingForTargetSync", watchSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IsTerminalPlaylistSyncFailure", watchSource, StringComparison.Ordinal);
        Assert.Contains("SyncAvailablePlaylistTracksAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResumePlaylistReconciliationAfterInitialSyncAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistReconciliationRequestAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TransitionPlaylistStateAsync(", postDownloadSource, StringComparison.Ordinal);
        Assert.Contains("ResolvePersistedAvailableTrackRowsAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveAvailableTrackRowsAndPersistVerificationAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IsFinalizedTrackSyncedAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPlaylistWatchTrackSyncedToTargetAsync", postDownloadSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewResolution_UsesOneShazamAssistedResolverAcrossWatchlistSyncFinalizationAndDedupe()
    {
        var repoRoot = ResolveRepoRoot();
        var resolverSource = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistLocalIdentityResolver.cs"));
        var watchSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var syncSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));
        var finalizationSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistFinalizationService.cs"));
        var dedupeSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Download", "DownloadDedupeService.cs"));
        var organizerSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "AutoTagLibraryOrganizer.cs"));

        Assert.Contains("if (!initial.IsAmbiguous", resolverSource, StringComparison.Ordinal);
        Assert.Contains("_shazam.RecognizeAttemptAsync", resolverSource, StringComparison.Ordinal);
        Assert.Contains("attempt.Outcome is not (ShazamRecognitionOutcome.Matched or ShazamRecognitionOutcome.NoMatch)", resolverSource, StringComparison.Ordinal);
        Assert.Contains("SourceIdentityScore", resolverSource, StringComparison.Ordinal);
        Assert.Contains("ThenByDescending(static candidate => candidate.Candidate.QualityRank)", resolverSource, StringComparison.Ordinal);
        Assert.Contains("ThenByDescending(static candidate => candidate.ProfileTagScore)", resolverSource, StringComparison.Ordinal);
        Assert.Contains("ThenByDescending(static candidate => candidate.Candidate.MetadataRichness)", resolverSource, StringComparison.Ordinal);
        Assert.Contains("Shazam identified the competing local files as different recordings; manual review is required.", resolverSource, StringComparison.Ordinal);
        Assert.DoesNotContain("PersistReviewLocalMatchAsync", watchSource, StringComparison.Ordinal);
        Assert.Contains("ThenBy(static candidate => candidate.Candidate.TrackId)", resolverSource, StringComparison.Ordinal);
        Assert.Contains("QuarantineConfirmedDuplicateAsync", resolverSource, StringComparison.Ordinal);
        Assert.Contains("MoveAssociatedDuplicateSidecarsToQuarantine", organizerSource, StringComparison.Ordinal);
        Assert.Contains("_localIdentityResolver.ResolveAsync", watchSource, StringComparison.Ordinal);
        Assert.Contains("_localIdentityResolver.ResolveAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("_localIdentityResolver.ResolveAsync", finalizationSource, StringComparison.Ordinal);
        Assert.Contains("_ambiguityResolver.ResolveAsync", dedupeSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Multiple local files match the playlist metadata equally", resolverSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistSync_AppliesCurrentArtworkAccordingToPreference()
    {
        var repoRoot = ResolveRepoRoot();
        var syncSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));
        var watchSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var postDownloadSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistPostDownloadSyncService.cs"));
        var controllerSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "LibraryPlaylistWatchlistApiController.cs"));
        var visualSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "PlaylistVisualService.cs"));

        Assert.Contains("GetActiveStoredStillVisual", syncSource, StringComparison.Ordinal);
        Assert.Contains("GetTargetArtworkRevision", syncSource, StringComparison.Ordinal);
        Assert.Contains("UpdatePlaylistPosterFromFileAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("UpdateItemPrimaryImageFromFileAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("VerifyJellyfinPrimaryImageChangedAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetJellyfinPrimaryImageTagAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveJellyfinVisualFromPlaylistImage", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveJellyfinVisualFromManagedImage", syncSource, StringComparison.Ordinal);
        Assert.Contains("SyncPlaylistArtworkOnlyAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("SyncPlaylistArtworkOnlyAsync", controllerSource, StringComparison.Ordinal);
        Assert.Contains("var previousRevision = _playlistVisualService.GetActiveArtworkRevision", controllerSource, StringComparison.Ordinal);
        Assert.Contains("var artworkChanged =", controllerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveStoredVisualForArtworkSync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveManagedVisualUrlAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("ResolveUnmaterializedVisualUrl(remoteUrl, reuseSavedArtwork, existingUrl)", visualSource, StringComparison.Ordinal);
        Assert.Contains("return remoteUrl;", visualSource, StringComparison.Ordinal);
        Assert.Contains("ResolveActiveFileName", visualSource, StringComparison.Ordinal);
        Assert.Contains("GetCachedPlaylistTrackCandidatesAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.Contains("SyncAvailablePlaylistTracksAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SyncAvailablePlaylistTracksToTargetAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("RunChangedFilesAndWaitForIngestionAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("RunChangedFoldersAsync", postDownloadSource, StringComparison.Ordinal);

        var artworkOnlyBody = ExtractMethodBody(syncSource, "public async Task<PlaylistSyncResult> SyncPlaylistArtworkOnlyAsync(");
        Assert.Contains("ResolveTargetServicesAsync(preference, cancellationToken)", artworkOnlyBody, StringComparison.Ordinal);
        Assert.Contains("CombinePlaylistSyncTargetResults(results)", artworkOnlyBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveTargetServiceAsync(preference, cancellationToken)", artworkOnlyBody, StringComparison.Ordinal);

        var jellyfinArtworkBody = ExtractMethodBody(syncSource, "private async Task<bool> SyncJellyfinPlaylistArtworkAsync(");
        Assert.Contains("GetActiveStoredStillVisual", jellyfinArtworkBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveManagedVisualUrlAsync", jellyfinArtworkBody, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateItemPrimaryImageFromUrlAsync", jellyfinArtworkBody, StringComparison.Ordinal);
        Assert.Contains("UpdateItemPrimaryImageFromFileAsync", jellyfinArtworkBody, StringComparison.Ordinal);

        var jellyfinArtworkOnlyBody = ExtractMethodBody(syncSource, "private async Task<PlaylistSyncResult> SyncJellyfinPlaylistArtworkOnlyAsync(");
        Assert.Contains("ResolveExistingTargetPlaylistId(preference, JellyfinService)", jellyfinArtworkOnlyBody, StringComparison.Ordinal);
        Assert.Contains("ResolveAuthoritativeJellyfinPlaylistIdAsync", jellyfinArtworkOnlyBody, StringComparison.Ordinal);
        Assert.Contains("RecreateMissingTargetPlaylistAsync", jellyfinArtworkOnlyBody, StringComparison.Ordinal);

        var plexArtworkBody = ExtractMethodBody(syncSource, "private async Task<bool> SyncPlexPlaylistArtworkAsync(");
        var navidromeArtworkBody = ExtractMethodBody(syncSource, "private async Task<bool> SyncNavidromePlaylistArtworkAsync(");
        Assert.DoesNotContain("GetStoredVisualFromManagedUrl", plexArtworkBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveJellyfinVisual", plexArtworkBody, StringComparison.Ordinal);
        Assert.DoesNotContain("GetStoredVisualFromManagedUrl", navidromeArtworkBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveJellyfinVisual", navidromeArtworkBody, StringComparison.Ordinal);
        Assert.Contains("SyncPlaylistArtworkToTargetAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("IsArtworkJob(request.TrackId)", postDownloadSource, StringComparison.Ordinal);
        Assert.Contains("GetTargetArtworkRevision", postDownloadSource, StringComparison.Ordinal);
        Assert.Contains("IsPlaylistWatchArtworkRevisionAppliedAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.Contains("SetPlaylistWatchArtworkTargetStateAsync", postDownloadSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TryApplyOrScheduleMembershipArtworkAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyArtworkToNewTargetAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ScheduleArtworkForActiveRevisionAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("PlaylistArtworkTargetSyncScheduler", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("HasPlaylistImageAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyArtworkInlineForTargetAsync", watchSource, StringComparison.Ordinal);
        // Artwork refresh in the engine never schedules target sync; the coordinator
        // enqueues missing artwork jobs after library reconciliation (asserted above).
        Assert.DoesNotContain("ScheduleArtworkForTargetAsync", watchSource, StringComparison.Ordinal);
        Assert.Contains("IsStreamingPlaylistArtworkSource(source)", watchSource, StringComparison.Ordinal);
        Assert.Contains("fullSnapshotForArtwork = await WatchlistPerformanceMeasurement.TimeAsync(\"snapshot_expand\", () => FetchLivePlaylistSnapshotAsync(", watchSource, StringComparison.Ordinal);
        Assert.Contains("fullSnapshotForArtwork?.IsComplete == true", watchSource, StringComparison.Ordinal);
        Assert.Contains("GetQobuzSnapshotHeadAsync", watchSource, StringComparison.Ordinal);
        Assert.Contains("GetTidalSnapshotHeadAsync", watchSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlaylistVisualService_DetectsChangedPlatformArtworkAfterCacheExists()
    {
        var first = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var second = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2nkwAAAAASUVORK5CYII=");
        var handler = new SequentialImageHandler(first, first, second);
        var service = new PlaylistVisualService(
            new StubHttpClientFactory(handler),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);

        var initial = await service.InspectSourceArtworkAsync(
            "spotify", "changed-art", "Playlist", "https://example.com/art.png",
            activateChangedArtwork: true, authoritativeRemoval: false, CancellationToken.None);
        var unchanged = await service.InspectSourceArtworkAsync(
            "spotify", "changed-art", "Playlist", "https://example.com/art.png",
            activateChangedArtwork: true, authoritativeRemoval: false, CancellationToken.None);
        var changed = await service.InspectSourceArtworkAsync(
            "spotify", "changed-art", "Playlist", "https://example.com/art.png",
            activateChangedArtwork: true, authoritativeRemoval: false, CancellationToken.None);

        // First-ever materialization is not a change (nothing to change from);
        // only a later differing visual counts.
        Assert.False(initial.Changed);
        Assert.False(unchanged.Changed);
        Assert.True(changed.Changed);
        Assert.NotEqual(unchanged.Revision, changed.Revision);
    }

    [Fact]
    public async Task PlaylistVisualService_TreatsCachedStaticWebpAsStillArtworkForEveryTarget()
    {
        var service = new PlaylistVisualService(
            new StubHttpClientFactory(),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);
        var bytes = Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEAAUAmJaQAA3AA/v89WAAAAA==");

        await service.StoreUploadedVisualAsync(
            "spotify", "static-webp", bytes, "image/webp", CancellationToken.None);

        Assert.Null(service.GetStoredAnimatedVisual("spotify", "static-webp"));
        Assert.NotNull(service.GetStoredStillVisual("spotify", "static-webp"));
        Assert.NotNull(service.GetTargetArtworkRevision("spotify", "static-webp", "plex"));
        Assert.NotNull(service.GetTargetArtworkRevision("spotify", "static-webp", "jellyfin"));
        Assert.NotNull(service.GetTargetArtworkRevision("spotify", "static-webp", "navidrome"));
    }

    [Fact]
    public async Task PlaylistVisualService_NormalizesLegacySpotifyArtworkHostBeforeCaching()
    {
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var handler = new CapturingImageHandler(image);
        var service = new PlaylistVisualService(
            new StubHttpClientFactory(handler),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);

        var result = await service.InspectSourceArtworkAsync(
            "spotify",
            "legacy-cdn",
            "Playlist",
            "https://image-cdn-ak.spotifycdn.com/image/ab67706c0000d72ctest",
            activateChangedArtwork: true,
            authoritativeRemoval: false,
            CancellationToken.None);

        Assert.Equal("i.scdn.co", handler.RequestUri?.Host);
        Assert.NotNull(result.Revision);
    }

    [Fact]
    public async Task PlaylistVisualService_ResolvesExactManagedVisualFileBeforeActiveFallback()
    {
        var service = new PlaylistVisualService(
            new StubHttpClientFactory(),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);
        const string source = "spotify";
        const string sourceId = "playlist-1";

        await service.StoreUploadedVisualAsync(
            source,
            sourceId,
            new byte[] { 0xFF, 0xD8, 0x01, 0xFF, 0xD9 },
            "image/jpeg",
            CancellationToken.None);
        var oldVisual = service.GetStoredVisuals(source, sourceId).Single();

        await service.StoreUploadedVisualAsync(
            source,
            sourceId,
            new byte[] { 0xFF, 0xD8, 0x02, 0xFF, 0xD9 },
            "image/jpeg",
            CancellationToken.None);
        var newVisual = service.GetStoredVisuals(source, sourceId)
            .Single(visual => !string.Equals(visual.FilePath, oldVisual.FilePath, StringComparison.OrdinalIgnoreCase));

        Assert.True(service.SetActiveVisual(source, sourceId, Path.GetFileName(oldVisual.FilePath)));

        var resolved = service.GetStoredVisualFromManagedUrl(source, sourceId, newVisual.Url);

        Assert.NotNull(resolved);
        Assert.Equal(Path.GetFileName(newVisual.FilePath), Path.GetFileName(resolved!.FilePath));
        Assert.Equal(
            Path.GetFileName(oldVisual.FilePath),
            Path.GetFileName(service.GetActiveStoredStillVisual(source, sourceId)!.FilePath));
    }

    [Fact]
    public async Task PlaylistVisualService_PrefersAnimatedVisualForApplicationRendering_ButExposesStillSeparately()
    {
        var service = new PlaylistVisualService(
            new StubHttpClientFactory(),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);
        const string source = "apple";
        const string sourceId = "playlist-animated";

        await service.StoreUploadedVisualAsync(
            source,
            sourceId,
            new byte[] { 0xFF, 0xD8, 0x01, 0xFF, 0xD9 },
            "image/jpeg",
            CancellationToken.None);
        var still = service.GetStoredStillVisual(source, sourceId);
        Assert.NotNull(still);
        var animatedPath = Path.Join(Path.GetDirectoryName(still!.FilePath)!, "cover.webp");
        await File.WriteAllBytesAsync(animatedPath, new byte[] { 0x52, 0x49, 0x46, 0x46 });

        var rendered = service.GetStoredVisual(source, sourceId);
        var isolatedStill = service.GetStoredStillVisual(source, sourceId);
        var isolatedAnimated = service.GetStoredAnimatedVisual(source, sourceId);

        Assert.NotNull(rendered);
        Assert.Equal("cover.webp", Path.GetFileName(rendered!.FilePath));
        Assert.Equal("image/webp", rendered.ContentType);
        Assert.NotNull(isolatedStill);
        Assert.Equal("image/jpeg", isolatedStill!.ContentType);
        Assert.NotNull(isolatedAnimated);
        Assert.Equal("cover.webp", Path.GetFileName(isolatedAnimated!.FilePath));
        var plexRevision = service.GetTargetArtworkRevision(source, sourceId, "plex");
        var jellyfinRevision = service.GetTargetArtworkRevision(source, sourceId, "jellyfin");
        var navidromeRevision = service.GetTargetArtworkRevision(source, sourceId, "navidrome");
        Assert.False(string.IsNullOrWhiteSpace(plexRevision));
        Assert.Equal(plexRevision, jellyfinRevision);
        Assert.NotEqual(plexRevision, navidromeRevision);
    }

    [Fact]
    public async Task PlaylistVisualService_NeutralizesLineBreaksInLoggedIdentifiers()
    {
        var logger = new CaptureLogger<PlaylistVisualService>();
        var service = new PlaylistVisualService(
            new StubHttpClientFactory(new FailingHttpMessageHandler()),
            new StubWebHostEnvironment(_tempRoot),
            logger);

        var result = await service.ResolveManagedVisualUrlAsync(
            "spotify\r\nFORGED-SOURCE",
            "playlist-1\r\nFORGED-ID",
            "Playlist",
            "https://example.com/cover.jpg",
            reuseSavedArtwork: false,
            CancellationToken.None,
            forceRefresh: true);

        Assert.Equal("https://example.com/cover.jpg", result);
        var message = Assert.Single(logger.Messages);
        Assert.DoesNotContain('\r', message);
        Assert.DoesNotContain('\n', message);
        Assert.Contains("FORGED-SOURCE", message, StringComparison.Ordinal);
        Assert.Contains("FORGED-ID", message, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistPreferenceApi_NormalizesAndValidatesIncomingSettings()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));

        Assert.Contains("GetValidFolderIdsAsync", source, StringComparison.Ordinal);
        Assert.Contains("ValidatePlaylistPreferenceRequest", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.PreferredEngine", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.DownloadVariantMode", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.SyncMode", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.RoutingRules", source, StringComparison.Ordinal);
        Assert.Contains("WatchlistPreferenceNormalizer.BlockRules", source, StringComparison.Ordinal);
        Assert.Contains("ApplyRoutingRulesGlobally", source, StringComparison.Ordinal);
        Assert.Contains("routing-rules/apply-globally", source, StringComparison.Ordinal);
        Assert.Contains("SaveGlobalRoutingTemplateAsync", source, StringComparison.Ordinal);
        Assert.Contains("ApplyGlobalRoutingTemplateToPlaylistAsync", source, StringComparison.Ordinal);
        Assert.Contains("GlobalRoutingTemplateSource", source, StringComparison.Ordinal);
        Assert.Contains("GlobalRoutingTemplateSourceId", source, StringComparison.Ordinal);
        Assert.Contains("Routing destination folder was not found or is disabled.", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ArtistPreferenceApi_RejectsNullRequestBody()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryWatchlistApiController.cs"));

        Assert.Contains("if (request is null)", source, StringComparison.Ordinal);
        Assert.Contains("Artist watchlist preference request is required.", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectWatchlistTriggers_UseHostedSchedulerInsteadOfDirectQueueing()
    {
        var repoRoot = ResolveRepoRoot();
        var playlistController = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));
        var artistController = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryWatchlistApiController.cs"));

        Assert.DoesNotContain("CheckPlaylistWatchItemAsync", playlistController, StringComparison.Ordinal);
        Assert.DoesNotContain("CheckArtistWatchItemAsync", artistController, StringComparison.Ordinal);
        Assert.Contains("_watchlistCoordinator.TriggerRunOnceAsync", playlistController, StringComparison.Ordinal);
        Assert.Contains("_watchlistCoordinator.TriggerRunOnceAsync", artistController, StringComparison.Ordinal);
        Assert.Contains("RefreshPlaylistMetadataOnlyAsync", playlistController, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistSettingsModal_UsesReliableMobileActionsAndWaitsForSave()
    {
        var repoRoot = ResolveRepoRoot();
        var siteScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "site.js"));
        var watchlistScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var siteCss = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "css", "site.css"));

        Assert.Contains("matchMedia?.('(max-width: 768px)')", siteScript, StringComparison.Ordinal);
        Assert.Contains("if (!enabled || mobileViewport)", siteScript, StringComparison.Ordinal);
        Assert.Contains("typeof button.onClick === 'function'", siteScript, StringComparison.Ordinal);
        Assert.Contains("modal.toggleAttribute('aria-busy', busy)", siteScript, StringComparison.Ordinal);
        Assert.Contains("busyLabel: 'Saving...'", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("onClick: () => savePlaylistSettingsFromPanel", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("const settingsResult = await globalThis.DeezSpoTag.ui.showModal", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("openPlaylistSettingsPanel(source, sourceId, playlistName, playlistPrefsPromise)", watchlistScript, StringComparison.Ordinal);
        var openSettingsFunction = ExtractMethodBody(watchlistScript, "async function openPlaylistSettingsPanel");
        Assert.Contains("const trackCandidatesPromise = fetchJson(", openSettingsFunction, StringComparison.Ordinal);
        Assert.DoesNotContain("trackCandidatesResponse] = await Promise.all", openSettingsFunction, StringComparison.Ordinal);
        Assert.True(
            openSettingsFunction.IndexOf("const settingsResult = await globalThis.DeezSpoTag.ui.showModal", StringComparison.Ordinal)
            < openSettingsFunction.IndexOf("if (settingsResult?.value === 'save')", StringComparison.Ordinal));
        Assert.Contains("if (settingsResult?.value === 'save')", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("void refreshPlaylistSettingsViewsAfterSave();", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("return true;", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("return false;", watchlistScript, StringComparison.Ordinal);
        var saveFunction = ExtractMethodBody(watchlistScript, "async function savePlaylistSettingsFromPanel");
        Assert.DoesNotContain("loadPlaylistBlockedRules()", saveFunction, StringComparison.Ordinal);
        Assert.DoesNotContain("loadPlaylistWatchlist()", saveFunction, StringComparison.Ordinal);
        var refreshFunction = ExtractMethodBody(watchlistScript, "async function refreshPlaylistSettingsViewsAfterSave");
        Assert.Contains("watchlist-blocked-content", refreshFunction, StringComparison.Ordinal);
        Assert.Contains("refreshAfterSuccessfulAction(() => loadPlaylistWatchlist()", refreshFunction, StringComparison.Ordinal);
        Assert.Contains("refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules()", refreshFunction, StringComparison.Ordinal);
        // A direct await would put the refresh back inside the mutation's failure path.
        Assert.DoesNotContain("await loadPlaylistBlockedRules();", refreshFunction, StringComparison.Ordinal);
        Assert.DoesNotContain("await loadPlaylistWatchlist();", refreshFunction, StringComparison.Ordinal);
        Assert.Contains(".app-modal-dialog.playlist-settings-modal.is-resizable", siteCss, StringComparison.Ordinal);
        Assert.Contains(".app-modal-resize-handle", siteCss, StringComparison.Ordinal);
        Assert.DoesNotContain(".app-modal-action {\n        flex: 1 1 0;", siteCss, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistSettingsModal_DoesNotRenderTrackStateSection()
    {
        var repoRoot = ResolveRepoRoot();
        var watchlistScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var libraryCss = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "css", "library.css"));

        Assert.DoesNotContain("Track state", watchlistScript, StringComparison.Ordinal);
        Assert.DoesNotContain("playlist-track-status-section", watchlistScript, StringComparison.Ordinal);
        Assert.DoesNotContain("playlist-track-status-section", libraryCss, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistWatchlistLoading_DoesNotEagerLoadHiddenBlockedTabOrBlindRefreshOnLibraryUpdate()
    {
        var repoRoot = ResolveRepoRoot();
        var libraryScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library.js"));
        var watchlistScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var playlistController = File.ReadAllText(Path.Join(
            repoRoot,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs"));

        var initialLoadQueue = ExtractMethodBody(libraryScript, "function queueStandardInitialLoadTasks");
        Assert.Contains("targets.shouldLoadPlaylistWatchlist && isMediaManagementPlaylistWatchlistActive()", initialLoadQueue, StringComparison.Ordinal);
        Assert.Contains("targets.shouldLoadPlaylistBlockedRules && isMediaManagementBlockedWatchlistActive()", initialLoadQueue, StringComparison.Ordinal);

        var libraryUpdateRefresh = ExtractMethodBody(libraryScript, "async function refreshLibraryViewsAfterLibraryUpdate");
        Assert.Contains("playlistWatchlistContainer && isMediaManagementPlaylistWatchlistActive()", libraryUpdateRefresh, StringComparison.Ordinal);
        Assert.Contains("playlistWatchlistContainer.dataset.stale = 'true';", libraryUpdateRefresh, StringComparison.Ordinal);
        Assert.Contains("blockedWatchlistContainer && isMediaManagementBlockedWatchlistActive()", libraryUpdateRefresh, StringComparison.Ordinal);
        Assert.Contains("blockedWatchlistContainer.dataset.stale = 'true';", libraryUpdateRefresh, StringComparison.Ordinal);

        var tabHydration = ExtractMethodBody(watchlistScript, "function bindPlaylistWatchlistTabHydration");
        Assert.Contains("watchlist-blocked-tab", tabHydration, StringComparison.Ordinal);
        Assert.Contains("watchlist-blocked-content", tabHydration, StringComparison.Ordinal);
        Assert.Contains("const ensureActiveWatchlistSubTabLoaded", tabHydration, StringComparison.Ordinal);
        Assert.Contains("watchlistTab?.addEventListener('shown.bs.tab', ensureActiveWatchlistSubTabLoaded)", tabHydration, StringComparison.Ordinal);
        Assert.Contains("blockedSubTab?.addEventListener('shown.bs.tab', ensureBlockedWatchlistLoaded)", tabHydration, StringComparison.Ordinal);
        Assert.Contains("void loadPlaylistBlockedRules();", tabHydration, StringComparison.Ordinal);
        Assert.Contains("!isWatchlistParentActive()", tabHydration, StringComparison.Ordinal);

        var getAll = ExtractMethodBody(playlistController, "private async Task<IActionResult> GetAllMeasuredCore");
        Assert.DoesNotContain("BuildPlaylistPresentationSummaryAsync", getAll, StringComparison.Ordinal);
        Assert.DoesNotContain("[HttpGet(\"presentation-summaries\")]", playlistController, StringComparison.Ordinal);
        Assert.DoesNotContain("fetchJson('/api/library/playlists/presentation-summaries')", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("renderPlaylistWatchlistPresentationBadges(item)", watchlistScript, StringComparison.Ordinal);

        var runtimeLoad = ExtractMethodBody(playlistController, "private async Task<IActionResult> GetWatchRuntimeMeasuredCore");
        Assert.DoesNotContain("GetTasksAsync", getAll, StringComparison.Ordinal);
        Assert.DoesNotContain("GetTasksAsync", runtimeLoad, StringComparison.Ordinal);
        Assert.Contains("LoadQueueStatesAsync", getAll, StringComparison.Ordinal);
        Assert.Contains("LoadQueueStatesAsync", runtimeLoad, StringComparison.Ordinal);
        Assert.Contains("playlists,", runtimeLoad, StringComparison.Ordinal);
        Assert.Contains("queueStatusAvailable", runtimeLoad, StringComparison.Ordinal);

        var blockedLoad = ExtractMethodBody(watchlistScript, "async function loadPlaylistBlockedRulesCore");
        Assert.Contains("/api/library/blocklist", blockedLoad, StringComparison.Ordinal);
        // The Blocked tab loads both the global blocklist and the saved ignore
        // records; the per-playlist ignore-details endpoint stays out of the bulk path.
        Assert.Contains("/api/library/playlists/blocked-track-details", blockedLoad, StringComparison.Ordinal);
        Assert.DoesNotContain("/ignore-details", blockedLoad, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistSyncCompletion_RefreshesMonitoredPlaylistBadgesWithoutWaitingForTabReload()
    {
        var repoRoot = ResolveRepoRoot();
        var syncSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));
        var crossDeviceSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "CrossDeviceSyncService.cs"));
        var siteScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "site.js"));
        var watchlistScript = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Contains("PublishWatchlistSyncUpdatedAsync(playlist, result, cancellationToken)", syncSource, StringComparison.Ordinal);
        Assert.Contains("PublishWatchlistUpdatedAsync(", syncSource, StringComparison.Ordinal);
        Assert.Contains("playlist_sync_completed", syncSource, StringComparison.Ordinal);
        Assert.Contains("SendAsync(\"watchlistUpdated\"", crossDeviceSource, StringComparison.Ordinal);
        Assert.Contains("connection.on('watchlistUpdated'", siteScript, StringComparison.Ordinal);
        Assert.Contains("deezspotag:watchlist-updated", siteScript, StringComparison.Ordinal);
        Assert.Contains("bindPlaylistWatchlistRealtimeRefresh", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("deezspotag:watchlist-updated", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("void loadPlaylistWatchlist();", watchlistScript, StringComparison.Ordinal);
        Assert.Contains("container.dataset.stale = 'true';", watchlistScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Watchlist_HasOneControllerType_AndPreservesExistingUiRoutes()
    {
        var controllerTypes = typeof(WatchlistApiController).Assembly.GetTypes()
            .Where(type => typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(type))
            .Where(type => type.Name.Contains("Watchlist", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.Equal(typeof(WatchlistApiController), Assert.Single(controllerTypes));

        var repoRoot = ResolveRepoRoot();
        var artistSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "LibraryWatchlistApiController.cs"));
        var playlistSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "LibraryPlaylistWatchlistApiController.cs"));
        var historySource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "WatchlistHistoryApiController.cs"));
        Assert.Contains("~/api/library/watchlist", artistSource, StringComparison.Ordinal);
        Assert.Contains("[Route(\"api/library/playlists\")]", playlistSource, StringComparison.Ordinal);
        Assert.Contains("~/api/history/watchlist", historySource, StringComparison.Ordinal);
    }

    [Fact]
    public void Watchlist_UiSettingIsTheOnlyEnablementAuthority()
    {
        var repoRoot = ResolveRepoRoot();
        var hostedSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        var settingsControllerSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "SettingsApiController.cs"));
        var appSettingsSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "appsettings.json"));
        Assert.DoesNotContain("BackgroundAutomationPolicy.IsEnabled(_configuration, \"Watchlist\")", hostedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Watchlist\": { \"Enabled\"", appSettingsSource, StringComparison.Ordinal);
        Assert.Contains("!previousSettings.WatchEnabled && settings.WatchEnabled", settingsControllerSource, StringComparison.Ordinal);
        Assert.Contains("StartEnabledWatchlistAsync", settingsControllerSource, StringComparison.Ordinal);
        Assert.Contains("previousSettings.WatchEnabled && !settings.WatchEnabled", settingsControllerSource, StringComparison.Ordinal);
        Assert.Contains("DisableWatchlistAsync", settingsControllerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResumePendingJobsAsync", settingsControllerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Watchlist_FinalizationRunsInCoordinatorAndTargetSyncOnlyInWorker()
    {
        var repoRoot = ResolveRepoRoot();
        var syncSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistPostDownloadSyncService.cs"));
        var coordinatorSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        var workerSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistTargetSyncWorker.cs"));
        var engineSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var programSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Program.cs"));
        // The post-download sync notifier is deleted: nothing in the sync/finalization
        // services may enqueue a reconciliation request (launch a full run) any more.
        Assert.DoesNotContain("RequestPlaylistSyncAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistReconciliationRequestAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IWatchlistPostDownloadSyncNotifier", programSource, StringComparison.Ordinal);
        Assert.Contains("ClaimDueWatchlistSyncJobsAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("public async Task ProcessFinalizationWorkAsync(", syncSource, StringComparison.Ordinal);
        Assert.Contains("public async Task<int> ProcessTargetSyncWorkAsync(", syncSource, StringComparison.Ordinal);
        Assert.Contains("ProcessFinalizationWorkAsync(", coordinatorSource, StringComparison.Ordinal);
        // Target sync execution lives only in the independent worker; the coordinator
        // records requests and never drains them on a Watchlist loop.
        Assert.DoesNotContain("ProcessTargetSyncWorkAsync(", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("ProcessTargetSyncWorkAsync(", workerSource, StringComparison.Ordinal);
        Assert.Contains("RequestWatchlistTargetSyncAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("WatchlistPostDownloadSyncService", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("TargetSyncBudget", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TimeBudget", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("protected override async Task ExecuteAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("AddDeferredHostedService<DeezSpoTag.Web.Services.WatchlistPostDownloadSyncService>", programSource, StringComparison.Ordinal);
        Assert.Contains("RenewWatchlistSyncJobLeaseAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("HasWatchlistReconciliationRequestAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ignoreReconciliationLeaseOwner", syncSource, StringComparison.Ordinal);
        Assert.Contains("SyncAvailablePlaylistTracksAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("request.TargetService", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SyncAvailablePlaylistTracksToTargetAsync", syncSource, StringComparison.Ordinal);
        Assert.Contains("TargetSyncAttemptDeadline", syncSource, StringComparison.Ordinal);
        Assert.Contains("RenewWatchlistSyncJobLeaseAsync", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.WhenAll(jobs", syncSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TrySyncAvailablePlaylistTracksAsync", engineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistPlaylistSyncJobAsync", engineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistPlaylistSyncJobsAsync", engineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("target_service', 'all'", File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Library", "LibraryRepository.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void SchedulerWait_UsesDueReconciliationRequestsAndContentSummaryIdentity()
    {
        var repoRoot = ResolveRepoRoot();
        var coordinatorSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));

        // The wait decision must key on newly requested (pending, due) work only, never
        // on the raw row count or on recovery state: retry rows and expired leases are
        // claimed by the next authorized cycle and must not start full snapshot runs.
        var waitBody = ExtractMethodBody(coordinatorSource, "private async Task WaitForFullRunDeadlineAsync(CancellationToken cancellationToken)");
        Assert.Contains("CountPendingDueWatchlistReconciliationRequestsAsync", waitBody, StringComparison.Ordinal);
        Assert.DoesNotContain("CountDueWatchlistReconciliationRequestsAsync", waitBody, StringComparison.Ordinal);
        Assert.DoesNotContain("GetNextWatchlistReconciliationDueUtcAsync", waitBody, StringComparison.Ordinal);
        Assert.DoesNotContain("GetWatchlistReconciliationRequestCountAsync", waitBody, StringComparison.Ordinal);

        // The grouped notification reuses the summary's content-derived identity as its
        // dedupe key; no timestamp-based identity may mint a fresh one per run.
        var publishBody = ExtractMethodBody(coordinatorSource, "private async Task PublishRunSummaryAsync(");
        Assert.Contains("run_completed:{summary.Id}", publishBody, StringComparison.Ordinal);
        Assert.DoesNotContain("startedUtc:O", publishBody, StringComparison.Ordinal);

        var builderSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "Notifications", "WatchlistRunSummaryBuilder.cs"));
        Assert.DoesNotContain("string runId", builderSource, StringComparison.Ordinal);
        Assert.Contains("ComputeIdentity", builderSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BoomplayMetadataRefresh_DoesNotMapTracksOrRewriteCandidateCache()
    {
        var repoRoot = ResolveRepoRoot();
        var source = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var refreshBody = ExtractMethodBody(source, "public async Task<PlaylistWatchlistDto> RefreshPlaylistMetadataOnlyAsync(");
        var metadataBody = ExtractMethodBody(source, "private async Task<LivePlaylistSnapshot> FetchPlaylistMetadataSnapshotAsync(");

        Assert.Contains("FetchPlaylistMetadataSnapshotAsync", refreshBody, StringComparison.Ordinal);
        Assert.DoesNotContain("UpsertPlaylistTrackCandidateCacheAsync", refreshBody, StringComparison.Ordinal);
        Assert.Contains("GetBoomplayPlaylistWatchDataAsync", metadataBody, StringComparison.Ordinal);
        Assert.DoesNotContain("MapBoomplayWatchIntentTrackCandidatesAsync", metadataBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TargetSync_UsesCachedCandidatesAndQueuesTargetedIdentityRefresh()
    {
        var source = File.ReadAllText(Path.Join(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "Services",
            "WatchlistPostDownloadSyncService.cs"));

        Assert.DoesNotContain("RefreshConfiguredMediaServerAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MediaServerLibraryRefreshService", source, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateTrackMetadataIndexAsync(request.TargetService", source, StringComparison.Ordinal);
        Assert.Contains("GetCachedPlaylistTrackCandidatesAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Watchlist_DisabledCleanupPreservesAdmittedDownloadFinalization()
    {
        var repoRoot = ResolveRepoRoot();
        var repositorySource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var coordinatorSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));

        Assert.Contains("ClearWatchlistRuntimeAsync", repositorySource, StringComparison.Ordinal);
        Assert.Contains("FinalizationOutboxDeleted", repositorySource, StringComparison.Ordinal);
        Assert.Contains("DELETE FROM watchlist_finalization_outbox;", repositorySource, StringComparison.Ordinal);
        Assert.Contains("DELETE FROM watchlist_sync_job;", repositorySource, StringComparison.Ordinal);
        Assert.Contains("DELETE FROM playlist_watch_download_claim;", repositorySource, StringComparison.Ordinal);
        Assert.Contains("ClearDisabledWatchlistRuntimeAsync", coordinatorSource, StringComparison.Ordinal);
        var disabledCycle = ExtractMethodBody(coordinatorSource, "private async Task RunOneWatchCycleAsync(");
        Assert.Contains("ClearDisabledWatchlistRuntimeAsync", disabledCycle, StringComparison.Ordinal);
        Assert.DoesNotContain("ClearWatchlistRuntimeAsync(stoppingToken)", disabledCycle, StringComparison.Ordinal);
        Assert.Contains("finalizationOutbox={FinalizationOutbox}", coordinatorSource, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _configScope.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void WatchlistConsolidation_HasSingleCoordinatorStateHistoryAndAdmissionOwners()
    {
        var repoRoot = ResolveRepoRoot();
        var serviceRoot = Path.Join(repoRoot, "DeezSpoTag.Web", "Services");
        var coordinator = File.ReadAllText(Path.Join(serviceRoot, "WatchlistRunCoordinator.cs"));
        var admission = File.ReadAllText(Path.Join(serviceRoot, "WatchlistQueueAdmissionService.cs"));
        var playlist = File.ReadAllText(Path.Join(serviceRoot, "WatchlistEngine.cs"));
        var postSync = File.ReadAllText(Path.Join(serviceRoot, "WatchlistPostDownloadSyncService.cs"));

        Assert.False(File.Exists(Path.Join(serviceRoot, "PlaylistWatchHostedService.cs")));
        Assert.False(File.Exists(Path.Join(serviceRoot, "WatchlistRunQueueBudgetService.cs")));
        Assert.Contains("WatchlistTriggerRequest", coordinator, StringComparison.Ordinal);
        Assert.Contains("TriggerPlaylistOnceAsync", coordinator, StringComparison.Ordinal);
        Assert.Contains("EvaluateQueueGateAsync", admission, StringComparison.Ordinal);
        Assert.DoesNotContain("EvaluateBatchAsync", admission, StringComparison.Ordinal);
        Assert.Contains("WatchlistStateService", admission, StringComparison.Ordinal);
        Assert.Contains("WatchlistHistoryService", postSync, StringComparison.Ordinal);
        Assert.Contains("PlaylistWatchReconciler", playlist, StringComparison.Ordinal);
        // The direct artist queuing facade was removed; artist tracks flow through the shared
        // ledger admission owned by the reconciler.
        Assert.DoesNotContain("WatchlistQueueService", playlist, StringComparison.Ordinal);
        Assert.DoesNotContain("AdmitArtistWatchMissingTracksFromLedgerAsync", playlist, StringComparison.Ordinal);
        Assert.Contains("AdmitDueMissingTracksFromLedgerAsync", playlist, StringComparison.Ordinal);
        Assert.Contains("IPlaylistSourceAdapter", playlist, StringComparison.Ordinal);
        Assert.Contains("WatchlistSelectionPolicy", playlist, StringComparison.Ordinal);
    }

    [Fact]
    public void WatchlistHistory_UsesStableItemIdentityAndOneWriter()
    {
        var repoRoot = ResolveRepoRoot();
        var serviceRoot = Path.Join(repoRoot, "DeezSpoTag.Web", "Services");
        var historyOwner = File.ReadAllText(Path.Join(serviceRoot, "WatchlistPostDownloadSyncService.cs"));
        var artist = File.ReadAllText(Path.Join(serviceRoot, "ArtistWatchService.cs"));
        var playlist = File.ReadAllText(Path.Join(serviceRoot, "WatchlistEngine.cs"));
        var ui = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

        Assert.Contains("ArtistItemKey(long artistId)", historyOwner, StringComparison.Ordinal);
        Assert.Contains("PlaylistItemKey(string source, string sourceId)", historyOwner, StringComparison.Ordinal);
        Assert.Contains("_watchlistHistory.RecordAsync", artist, StringComparison.Ordinal);
        Assert.Contains("_watchlistHistory.RecordAsync", playlist, StringComparison.Ordinal);
        Assert.DoesNotContain("AddWatchlistHistoryAsync", artist, StringComparison.Ordinal);
        Assert.DoesNotContain("AddWatchlistHistoryAsync", playlist, StringComparison.Ordinal);
        Assert.Contains("detectedByItemKey", ui, StringComparison.Ordinal);
        Assert.DoesNotContain("detectedByName", ui, StringComparison.Ordinal);
    }

    [Fact]
    public void ManualUnavailableApi_IsOutsideWatchlistControllerWithRoutesPreserved()
    {
        var repoRoot = ResolveRepoRoot();
        var watchlistController = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "Api", "LibraryPlaylistWatchlistApiController.cs"));
        var activitiesController = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "Controllers", "ActivitiesController.cs"));

        Assert.DoesNotContain("manual-unavailable", watchlistController, StringComparison.Ordinal);
        Assert.Contains("~/api/library/playlists/manual-unavailable", activitiesController, StringComparison.Ordinal);
        Assert.Contains("~/api/library/playlists/manual-unavailable/summary", activitiesController, StringComparison.Ordinal);
        Assert.Contains("GetManualUnavailableCountAsync", activitiesController, StringComparison.Ordinal);
        Assert.Contains("~/api/library/playlists/manual-unavailable/tracklist", activitiesController, StringComparison.Ordinal);
        Assert.Contains("~/api/library/playlists/manual-unavailable/{id:long}", activitiesController, StringComparison.Ordinal);
    }

    private static PlaylistWatchTrackStatusDto CreatePlaylistTrackStatus(
        string status,
        long? localTrackId = null,
        string? identityStatus = null,
        string? syncStatus = null)
        => new(
            TrackSourceId: "track-1",
            Isrc: null,
            Status: status,
            UpdatedAt: DateTimeOffset.UtcNow,
            UnavailableReason: null,
            UnavailableSinceUtc: null,
            UnavailableLastCheckedUtc: null,
            UnavailableNextRecheckUtc: null,
            UnavailableSettingsFingerprint: null,
            LocalTrackId: localTrackId,
            IdentityStatus: identityStatus,
            SyncStatus: syncStatus,
            TargetService: "plex");

    [Fact]
    public void ArtistWatchCard_TidalBadgeUsesTheOfficialTidalMark()
    {
        var repoRoot = ResolveRepoRoot();
        var scriptSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));
        var cssSource = File.ReadAllText(Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "css", "library.css"));

        // The official Tidal mark ships in the repo; the badge must not fall back to a
        // generic Font Awesome glyph just because there is no FA brand icon for Tidal.
        Assert.Contains("watchlist-card-badge-icon--tidal", scriptSource, StringComparison.Ordinal);
        Assert.DoesNotContain("fa-wave-square", scriptSource, StringComparison.Ordinal);
        Assert.Contains(
            "mask-image: url(\"/images/availability/tidal.svg\");",
            cssSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "-webkit-mask-image: url(\"/images/availability/tidal.svg\");",
            cssSource,
            StringComparison.Ordinal);

        var tidalAsset = Path.Join(repoRoot, "DeezSpoTag.Web", "wwwroot", "images", "availability", "tidal.svg");
        Assert.True(File.Exists(tidalAsset), $"Missing official Tidal mark: {tidalAsset}");
    }

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Join(current.FullName, "Directory.Build.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Unable to locate repository root from test output path.");
    }

    private static string ExtractMethodBody(string source, string methodMarker)
    {
        var methodIndex = source.IndexOf(methodMarker, StringComparison.Ordinal);
        Assert.True(methodIndex >= 0, $"Missing method marker: {methodMarker}");

        var bodyStart = source.IndexOf('{', methodIndex);
        Assert.True(bodyStart >= 0, $"Missing method body start for: {methodMarker}");
        if (bodyStart + 1 < source.Length
            && source[bodyStart + 1] == '}'
            && source.IndexOf('{', bodyStart + 2) is var nextBodyStart
            && nextBodyStart >= 0)
        {
            bodyStart = nextBodyStart;
        }

        var depth = 0;
        for (var i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{')
            {
                depth++;
            }
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source.Substring(bodyStart, i - bodyStart + 1);
                }
            }
        }

        throw new InvalidOperationException($"Missing method body end for: {methodMarker}");
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
            WebRootPath = rootPath;
            WebRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler? _handler;

        public StubHttpClientFactory(HttpMessageHandler? handler = null)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name) => _handler is null
            ? new HttpClient()
            : new HttpClient(_handler, disposeHandler: false);
    }

    private sealed class FailingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new HttpRequestException("Simulated playlist visual failure.");
    }

    private sealed class SequentialImageHandler(params byte[][] images) : HttpMessageHandler
    {
        private int _index;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var bytes = images[Math.Min(Interlocked.Increment(ref _index) - 1, images.Length - 1)];
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class CapturingImageHandler(byte[] image) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            var content = new ByteArrayContent(image);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
