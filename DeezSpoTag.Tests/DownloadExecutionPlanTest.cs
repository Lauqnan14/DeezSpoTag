using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DownloadExecutionPlanTest
{
    [Fact]
    public void RetryRefresh_PreservesChosenSecondaryAtmosWhenOnlyStereoQualityIsEnabled()
    {
        var settings = new DeezSpoTagSettings
        {
            MultiQuality = new MultiQualityDownloadSettings
            {
                Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal",
                AtmosFallbackEnabled = true
            },
            DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
        };
        settings.DownloadEngineOrder.Enabled = true;
        foreach (var engine in settings.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engine.Engine is "tidal" or "amazon";
            foreach (var quality in engine.Qualities)
                quality.Enabled = engine.Engine == "amazon"
                    ? quality.Quality == "DOLBY_ATMOS"
                    : quality.Quality != "DOLBY_ATMOS";
        }
        var payload = new JsonObject
        {
            ["multiQualityAtmosSecondary"] = true,
            ["contentType"] = "atmos",
            ["qualityBucket"] = "atmos",
            ["quality"] = "DOLBY_ATMOS",
            ["sourceSettingsSnapshot"] = JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(settings)),
            ["fallbackPlan"] = JsonSerializer.SerializeToNode(new List<FallbackPlanStep>
            {
                new("step-0", "tidal", "DOLBY_ATMOS", [], "mapped_url")
            })
        };

        var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, settings, preserveAcquiredAudio: false, out _);

        Assert.Equal("tidal", plan[0].Engine);
        Assert.Equal("DOLBY_ATMOS", plan[0].Quality);
        Assert.Equal("amazon", plan[1].Engine);
        Assert.True(payload["multiQualityAtmosSecondary"]!.GetValue<bool>());
    }

    [Fact]
    public void RetryRefresh_DisabledLastSecondaryAtmosEngineClearsOldPlanAndUpdatesSnapshot()
    {
        var previous = new DeezSpoTagSettings
        {
            MultiQuality = new MultiQualityDownloadSettings
            {
                Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal",
                AtmosFallbackEnabled = false
            },
            DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
        };
        previous.DownloadEngineOrder.Enabled = true;
        foreach (var engine in previous.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engine.Engine == "tidal";
            foreach (var quality in engine.Qualities)
                quality.Enabled = quality.Quality != "DOLBY_ATMOS";
        }
        var current = new DeezSpoTagSettings
        {
            MultiQuality = new MultiQualityDownloadSettings
            {
                Enabled = true, SecondaryEnabled = true, AtmosEngine = "tidal",
                AtmosFallbackEnabled = false
            },
            DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
        };
        current.DownloadEngineOrder.Enabled = true;
        foreach (var engine in current.DownloadEngineOrder.Engines)
            engine.Enabled = false;
        var payload = new JsonObject
        {
            ["multiQualityAtmosSecondary"] = true,
            ["contentType"] = "atmos",
            ["qualityBucket"] = "atmos",
            ["quality"] = "DOLBY_ATMOS",
            ["retryGeneration"] = 2,
            ["sourceSettingsSnapshot"] = JsonSerializer.SerializeToNode(QueueSourceSettingsSnapshot.Capture(previous)),
            ["fallbackPlan"] = JsonSerializer.SerializeToNode(new List<FallbackPlanStep>
            {
                new("step-0", "tidal", "DOLBY_ATMOS", [], "mapped_url")
            })
        };

        var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, current, preserveAcquiredAudio: false, out var refreshed);

        Assert.True(refreshed);
        Assert.Empty(plan);
        Assert.Empty(DownloadExecutionPlan.Read(payload));
        Assert.Equal(3, QueueSourceSettingsSnapshot.ReadRetryGeneration(payload));
        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(payload)!;
        Assert.False(snapshot.DownloadEngineOrder!.Engines.Single(engine => engine.Engine == "tidal").Enabled);
    }
    [Fact]
    public void SingleEnginePlan_ContainsOnlySelectedEngineAndHonorsQualityFallbackToggle()
    {
        var settings = new DeezSpoTagSettings
        {
            Service = "qobuz",
            FallbackBitrate = true
        };

        var fallback = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "qobuz",
            "27",
            strict: false,
            includeDeezer: true);
        var strict = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "qobuz",
            "27",
            strict: true,
            includeDeezer: true);

        Assert.Equal(["qobuz|27", "qobuz|7", "qobuz|6", "qobuz|5"], fallback);
        Assert.Equal(["qobuz|27"], strict);
    }

    [Fact]
    public void TidalSingleEnginePlan_KeepsStereoQualitiesSeparated()
    {
        var settings = new DeezSpoTagSettings
        {
            Service = "tidal",
            FallbackBitrate = true
        };

        var maxPlan = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "tidal",
            "HI_RES_LOSSLESS",
            strict: false,
            includeDeezer: true);
        var hiResPlan = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "tidal",
            "HI_RES",
            strict: false,
            includeDeezer: true);
        var cdPlan = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "tidal",
            "LOSSLESS",
            strict: false,
            includeDeezer: true);

        Assert.Equal(["tidal|HI_RES_LOSSLESS", "tidal|HI_RES", "tidal|LOSSLESS", "tidal|HIGH", "tidal|LOW"], maxPlan);
        Assert.Equal(["tidal|HI_RES", "tidal|LOSSLESS", "tidal|HIGH", "tidal|LOW"], hiResPlan);
        Assert.Equal(["tidal|LOSSLESS", "tidal|HIGH", "tidal|LOW"], cdPlan);
    }

    [Fact]
    public void TidalStrictPlan_KeepsOnlyTheSelectedStereoQuality()
    {
        var settings = new DeezSpoTagSettings
        {
            Service = "tidal",
            FallbackBitrate = false
        };

        var maxPlan = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "tidal",
            "HI_RES_LOSSLESS",
            strict: true,
            includeDeezer: true);
        var hiResPlan = DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            [],
            "tidal",
            "HI_RES",
            strict: true,
            includeDeezer: true);

        Assert.Equal(["tidal|HI_RES_LOSSLESS"], maxPlan);
        Assert.Equal(["tidal|HI_RES"], hiResPlan);
    }

    [Fact]
    public void TidalPersistedPlan_PreservesMaxAndHiResAsDistinctSteps()
    {
        var plan = DownloadExecutionPlan.FromEncodedSources([
            "tidal|HI_RES_LOSSLESS",
            "tidal|HI_RES",
            "tidal|LOSSLESS",
            "tidal|HIGH",
            "tidal|LOW"
        ]);

        Assert.Equal(
            new[] { "HI_RES_LOSSLESS", "HI_RES", "LOSSLESS", "HIGH", "LOW" },
            plan.Select(step => step.Quality).ToArray());
    }

    [Fact]
    public void AutoAndCustomShareCanonicalPriorityWhileCustomOnlyFiltersSelections()
    {
        var auto = new DeezSpoTagSettings { Service = "auto" };
        var custom = new DeezSpoTagSettings
        {
            Service = "custom",
            DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
        };
        custom.DownloadEngineOrder.Enabled = true;
        foreach (var engine in custom.DownloadEngineOrder.Engines)
        {
            engine.Enabled = engine.Engine is "tidal" or "deezer";
            foreach (var quality in engine.Qualities)
            {
                quality.Enabled = quality.Quality is "LOSSLESS" or "9";
            }
        }

        var autoSources = DownloadSourceOrder.ResolveQualityAutoSources(auto, true, null);
        var customSources = DownloadSourceOrder.ResolveQualityAutoSources(custom, true, null);

        Assert.Equal(["tidal|LOSSLESS", "deezer|9"], customSources);
        Assert.True(autoSources.IndexOf("tidal|LOSSLESS") < autoSources.IndexOf("deezer|9"));
    }

    [Fact]
    public void PersistedPlan_IsTheOnlyRuntimePlanPayload()
    {
        var plan = DownloadExecutionPlan.FromEncodedSources(["qobuz|27", "tidal|HI_RES_LOSSLESS"]);
        var payload = new JsonObject
        {
            ["FallbackPlan"] = JsonSerializer.SerializeToNode(plan)
        };

        var restored = DownloadExecutionPlan.Read(payload);

        Assert.Equal(2, restored.Count);
        Assert.Equal("qobuz", restored[0].Engine);
        Assert.Equal("tidal", restored[1].Engine);
        Assert.Null(payload["AutoSources"]);
        Assert.Null(payload["FallbackQueuedExternally"]);
    }

    [Fact]
    public void PersistedPlan_ResumesAtCurrentEngineAndQualityInsteadOfRestarting()
    {
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "27", [], "direct_url"),
            new("step-1", "qobuz", "7", [], "direct_url"),
            new("step-2", "tidal", "HI_RES_LOSSLESS", [], "direct_url"),
            new("step-3", "deezer", "9", [], "direct_url")
        };
        var payload = new JsonObject
        {
            ["AutoIndex"] = 2,
            ["Quality"] = "HI_RES_LOSSLESS"
        };
        var item = CreateQueueItem("tidal");

        var index = DownloadIntentService.ResolveSavedPlanStartIndex(item, payload, plan);

        Assert.Equal(2, index);
    }

    [Fact]
    public void PersistedStereoPlan_RemovesAtmosStepsAndResetsContaminatedRetryState()
    {
        var storedPlan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "7", [], "isrc"),
            new("step-1", "tidal", "HI_RES", [], "isrc"),
            new("step-2", "tidal", "DOLBY_ATMOS", [], "isrc"),
            new("step-3", "amazon", "DOLBY_ATMOS", [], "mapped_url")
        };
        var payload = new JsonObject
        {
            ["ContentType"] = "stereo",
            ["Engine"] = "tidal",
            ["SourceService"] = "tidal",
            ["Quality"] = "DOLBY_ATMOS",
            ["AutoIndex"] = 2,
            ["ResolvedEngine"] = "tidal",
            ["ResolvedQuality"] = "DOLBY_ATMOS",
            ["ResolvedSourceUrl"] = "https://tidal.com/browse/track/123",
            ["FallbackPlan"] = JsonSerializer.SerializeToNode(storedPlan)
        };

        var changed = DownloadExecutionPlan.NormalizePersistedRetryPlan(payload, out var normalized);

        Assert.True(changed);
        Assert.Equal(2, normalized.Count);
        Assert.All(normalized, step =>
            Assert.DoesNotContain("ATMOS", step.Quality ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["step-0", "step-1"], normalized.Select(step => step.StepId));
        Assert.Equal("qobuz", payload["Engine"]!.GetValue<string>());
        Assert.Equal("qobuz", payload["SourceService"]!.GetValue<string>());
        Assert.Equal("7", payload["Quality"]!.GetValue<string>());
        Assert.Equal(0, payload["AutoIndex"]!.GetValue<int>());
        Assert.Equal(string.Empty, payload["ResolvedEngine"]!.GetValue<string>());
        Assert.Equal(string.Empty, payload["ResolvedQuality"]!.GetValue<string>());
        Assert.Equal(string.Empty, payload["ResolvedSourceUrl"]!.GetValue<string>());
    }

    [Fact]
    public void RefreshPersistedRetryPlan_IncludesNewlyEnabledDeezerFlacAndRecapturesSnapshot()
    {
        var liveSettings = CreateLiveSettingsWithDeezerFlac();
        var oldSettings = CreateLiveSettingsWithDeezerFlac();
        oldSettings.DownloadEngineOrder!.Engines.Single(engine => engine.Engine == "deezer").Enabled = false;

        var payload = new JsonObject
        {
            ["Engine"] = "qobuz",
            ["SourceService"] = "qobuz",
            ["Quality"] = "7",
            ["ContentType"] = "stereo",
            ["AutoIndex"] = 1,
            ["Bitrate"] = 1,
            ["RetryGeneration"] = 3,
            ["SourceSettingsSnapshot"] = JsonSerializer.SerializeToNode(
                QueueSourceSettingsSnapshot.Capture(oldSettings)),
            ["FallbackPlan"] = JsonSerializer.SerializeToNode(new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "amazon", "HD_FLAC", [], "isrc")
            })
        };

        var refreshedPlan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, liveSettings, preserveAcquiredAudio: false, out var refreshed);

        Assert.True(refreshed);
        // The saved first step anchors the request; the enabled set comes from live settings,
        // so Deezer FLAC (newly enabled) joins the plan and disabled Deezer tiers stay out.
        Assert.Equal("qobuz", refreshedPlan[0].Engine);
        Assert.Equal("7", refreshedPlan[0].Quality);
        Assert.Contains(refreshedPlan, step =>
            step.Engine == "deezer" && step.Quality == "9");
        Assert.DoesNotContain(refreshedPlan, step =>
            step.Engine == "deezer" && step.Quality is "3" or "1");
        Assert.Equal("qobuz", payload["Engine"]!.GetValue<string>());
        Assert.Equal("7", payload["Quality"]!.GetValue<string>());
        Assert.Equal(0, payload["AutoIndex"]!.GetValue<int>());
        Assert.Equal(0, payload["Bitrate"]!.GetValue<int>());
        Assert.Equal(4, payload["RetryGeneration"]!.GetValue<int>());

        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(payload);
        Assert.NotNull(snapshot);
        var deezer = snapshot!.DownloadEngineOrder!.Engines.Single(engine => engine.Engine == "deezer");
        Assert.True(deezer.Enabled);
        Assert.True(deezer.Qualities.Single(quality => quality.Quality == "9").Enabled);
        Assert.False(deezer.Qualities.Single(quality => quality.Quality == "1").Enabled);
    }

    [Fact]
    public void RefreshPersistedRetryPlan_PreservesAcquiredAudioPlan()
    {
        var payload = CreateRefreshPayload(
            [new("step-0", "qobuz", "6", [], "isrc")], "qobuz", "6");

        var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, CreateLiveSettingsWithDeezerFlac(), preserveAcquiredAudio: true, out var refreshed);

        Assert.False(refreshed);
        Assert.Equal(["qobuz|6"], plan.Select(step => $"{step.Engine}|{step.Quality}"));
    }

    [Fact]
    public void RefreshPersistedRetryPlan_PreservesPinnedSoulseekPlan()
    {
        var payload = CreateRefreshPayload(
            [new("step-0", "soulseek", "FLAC", [], "direct_url")], "soulseek", "FLAC");
        payload["SoulseekQualityCode"] = "FLAC";
        payload["SoulseekUsername"] = "peer";
        payload["SoulseekRemotePath"] = "/music/file.flac";

        var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, CreateLiveSettingsWithDeezerFlac(), preserveAcquiredAudio: false, out var refreshed);

        Assert.False(refreshed);
        Assert.Equal(["soulseek|FLAC"], plan.Select(step => $"{step.Engine}|{step.Quality}"));
    }

    [Fact]
    public void RefreshPersistedRetryPlan_PreservesNonMusicPlan()
    {
        var payload = CreateRefreshPayload(
            [new("step-0", "deezer", "podcast", [], "direct_url")], "deezer", "podcast");
        payload["ContentType"] = "podcast";

        var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, CreateLiveSettingsWithDeezerFlac(), preserveAcquiredAudio: false, out var refreshed);

        Assert.False(refreshed);
        Assert.Equal(["deezer|podcast"], plan.Select(step => $"{step.Engine}|{step.Quality}"));
    }

    private static DeezSpoTagSettings CreateLiveSettingsWithDeezerFlac()
    {
        var order = DownloadEngineOrderSettings.CreateDefault();
        order.Enabled = true;
        var deezer = order.Engines.Single(engine => engine.Engine == "deezer");
        deezer.Enabled = true;
        foreach (var quality in deezer.Qualities)
        {
            quality.Enabled = quality.Quality == "9";
        }

        return new DeezSpoTagSettings
        {
            Service = "custom",
            FallbackBitrate = true,
            DownloadEngineOrder = order
        };
    }

    private static JsonObject CreateRefreshPayload(
        List<FallbackPlanStep> plan, string engine, string quality)
    {
        return new JsonObject
        {
            ["Engine"] = engine,
            ["SourceService"] = engine,
            ["Quality"] = quality,
            ["ContentType"] = "stereo",
            ["FallbackPlan"] = JsonSerializer.SerializeToNode(plan)
        };
    }

    [Fact]
    public void ExplicitStereoContentType_IsAuthoritativeOverContaminatedAtmosQuality()
    {
        Assert.False(DownloadExecutionPlan.IsAtmosRequest("stereo", "DOLBY_ATMOS"));
        Assert.True(DownloadExecutionPlan.IsAtmosRequest("atmos", "HI_RES"));
        Assert.True(DownloadExecutionPlan.IsAtmosRequest(null, "DOLBY_ATMOS"));
    }

    [Fact]
    public void PersistedAtmosPlan_RemovesStereoSteps()
    {
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "tidal", "HI_RES", [], "isrc"),
            new("step-1", "apple", "ATMOS", [], "catalog"),
            new("step-2", "tidal", "DOLBY_ATMOS", [], "isrc")
        };

        var normalized = DownloadExecutionPlan.NormalizeForRequest(plan, "atmos", "DOLBY_ATMOS");

        Assert.Equal(["apple|ATMOS", "tidal|DOLBY_ATMOS"], normalized
            .Select(step => $"{step.Engine}|{step.Quality}"));
        // Filtering preserves the persisted StepIds so attempt history stays attached to the
        // step it recorded; only the surviving steps and their order change.
        Assert.Equal(["step-1", "step-2"], normalized.Select(step => step.StepId));
    }

    private static DownloadQueueItem CreateQueueItem(string engine) => new(
        Id: 1,
        QueueUuid: "plan-resume",
        Engine: engine,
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
        ContentType: "track",
        FinalizationStatus: null,
        EnrichmentStatus: null,
        Status: "queued",
        PayloadJson: null,
        Progress: 0,
        Downloaded: 0,
        Failed: 0,
        Error: null,
        CreatedAt: DateTimeOffset.UtcNow,
        UpdatedAt: DateTimeOffset.UtcNow);
}
