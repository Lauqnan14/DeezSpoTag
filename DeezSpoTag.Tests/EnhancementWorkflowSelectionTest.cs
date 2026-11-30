using System.Text.Json.Nodes;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using System;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class EnhancementWorkflowSelectionTest
{
    [Theory]
    [InlineData(new[] { "folder-uniformity" }, "library-wide")]
    [InlineData(new[] { "tag-gap-fill", "folder-uniformity" }, "batch-scoped")]
    [InlineData(new[] { "sidecars", "folder-uniformity" }, "batch-scoped")]
    [InlineData(new[] { "tag-gap-fill", "sidecars", "folder-uniformity" }, "batch-scoped")]
    [InlineData(new[] { "tag-gap-fill", "sidecars" }, null)]
    public void FolderUniformityMode_DependsOnIndependentVersusCombinedSelection(
        string[] selected,
        string? expected)
    {
        Assert.Equal(expected, EnhancementWorkflowSelection.ResolveFolderUniformityRunMode(selected));
    }

    [Fact]
    public void OrderSelectedFeatures_UsesCanonicalWorkflowOrder()
    {
        var result = EnhancementWorkflowSelection.OrderSelectedFeatures(
            ["folder-uniformity", "unknown", "sidecars", "tag-gap-fill", "sidecars"]);

        Assert.Equal(["tag-gap-fill", "sidecars", "folder-uniformity"], result);
    }

    [Fact]
    public void FolderUniformityOnly_ClearsGapFillTags()
    {
        var config = Parse("""
            {
              "gapFillTags": ["title", "artist"],
              "enhancement": {
                "folderUniformity": { "enabled": true },
                "coverMaintenance": { "enabled": true },
                "qualityChecks": { "enabled": true, "flagMissingTags": true }
              }
            }
            """);

        EnhancementWorkflowSelection.ApplyFeatureSelection(
            config,
            ["folder-uniformity"],
            [7]);

        var enhancement = config["enhancement"]!.AsObject();
        Assert.True(enhancement["folderUniformity"]!["enabled"]!.GetValue<bool>());
        Assert.False(enhancement["coverMaintenance"]!["enabled"]!.GetValue<bool>());
        Assert.False(enhancement["qualityChecks"]!["enabled"]!.GetValue<bool>());
        Assert.Empty(config["gapFillTags"]!.AsArray());
    }


    public static TheoryData<string> CoverActionKeys => new()
    {
        "replaceMissingEmbeddedCovers",
        "syncExternalCovers",
        "queueAnimatedArtwork",
        "overwriteExistingAnimatedArtwork",
        "removeOldAnimatedArtwork",
        "upgradeLowResolutionCovers"
    };

    [Theory]
    [MemberData(nameof(CoverActionKeys))]
    public void CoverMaintenanceOptions_ReadTheStoredSettingNames(string key)
    {
        var options = ReadCoverOptions($$"""{ "coverMaintenance": { "enabled": true, "{{key}}": true } }""");

        Assert.NotNull(options);
        Assert.True((bool)OptionsProperty(options!, MappedPropertyName(key)).GetValue(options!)!,
            $"stored action '{key}' stayed disabled");
    }

    [Fact]
    public void CoverMaintenanceOptions_CombineEveryStoredAction()
    {
        var options = ReadCoverOptions("""
            { "coverMaintenance": {
                "enabled": true,
                "replaceMissingEmbeddedCovers": true,
                "syncExternalCovers": true,
                "queueAnimatedArtwork": true,
                "removeOldAnimatedArtwork": true,
                "upgradeLowResolutionCovers": true
            } }
            """);

        Assert.NotNull(options);
        foreach (var property in OptionsProperties())
        {
            if (property.Name is "RenameExistingAnimatedArtwork" or "OverwriteExistingAnimatedArtwork")
            {
                Assert.False((bool)property.GetValue(options!)!);
            }
            else
            {
                Assert.True((bool)property.GetValue(options!)!);
            }
        }
    }

    [Fact]
    public void CoverMaintenanceOptions_RenameKeyIsReadOnceTheWorkflowGatePasses()
    {
        // The committed workflow gate treats rename-only as not explicit: renaming existing
        // animated artwork accompanies another action. Once any gate-opening action is set,
        // the stored rename key must be honoured.
        var renameOnly = ReadCoverOptions(
            """{ "coverMaintenance": { "enabled": true, "renameExistingAnimatedArtwork": true } }""");
        Assert.Null(renameOnly);

        var paired = ReadCoverOptions("""
            { "coverMaintenance": {
                "enabled": true,
                "queueAnimatedArtwork": true,
                "renameExistingAnimatedArtwork": true
            } }
            """);
        Assert.NotNull(paired);
        Assert.True((bool)OptionsProperty(paired!, "RenameExistingAnimatedArtwork").GetValue(paired!)!);
    }

    [Fact]
    public void CoverMaintenanceOptions_ConflictingAnimatedArtworkPairEnablesNeither()
    {
        var options = ReadCoverOptions("""
            { "coverMaintenance": {
                "enabled": true,
                "renameExistingAnimatedArtwork": true,
                "overwriteExistingAnimatedArtwork": true,
                "syncExternalCovers": true
            } }
            """);

        Assert.NotNull(options);
        Assert.False((bool)OptionsProperty(options!, "RenameExistingAnimatedArtwork").GetValue(options!)!);
        Assert.False((bool)OptionsProperty(options!, "OverwriteExistingAnimatedArtwork").GetValue(options!)!);
        Assert.True((bool)OptionsProperty(options!, "SyncExternalCovers").GetValue(options!)!);
    }

    [Fact]
    public void CoverMaintenanceOptions_IgnoredWhenNoStoredActionIsEnabled()
    {
        var options = ReadCoverOptions("""{ "coverMaintenance": { "enabled": true } }""");

        Assert.Null(options);
    }

    private static object? ReadCoverOptions(string enhancementJson)
    {
        var optionsType = typeof(AutoTagService).GetNestedType(
            "CoverMaintenanceOptions", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(optionsType);
        var tryRead = optionsType!.GetMethod("TryRead", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Assert.NotNull(tryRead);
        var enhancement = Parse(enhancementJson);
        var arguments = new object?[] { enhancement, null };
        tryRead!.Invoke(null, arguments);
        return arguments[1];
    }

    private static string MappedPropertyName(string key)
        => key switch
        {
            "replaceMissingEmbeddedCovers" => "ReplaceMissingEmbedded",
            "syncExternalCovers" => "SyncExternalCovers",
            "queueAnimatedArtwork" => "QueueAnimatedArtwork",
            "renameExistingAnimatedArtwork" => "RenameExistingAnimatedArtwork",
            "overwriteExistingAnimatedArtwork" => "OverwriteExistingAnimatedArtwork",
            "removeOldAnimatedArtwork" => "RemoveOldAnimatedArtwork",
            "upgradeLowResolutionCovers" => "UpgradeLowResolution",
            _ => throw new ArgumentException($"Unknown cover action key '{key}'.", nameof(key))
        };

    private static System.Reflection.PropertyInfo OptionsProperty(object options, string name)
    {
        var property = options.GetType().GetProperty(name);
        Assert.NotNull(property);
        return property!;
    }

    private static System.Reflection.PropertyInfo[] OptionsProperties()
        => ReadCoverOptions("""{ "coverMaintenance": { "enabled": true, "syncExternalCovers": true } }""")!
            .GetType().GetProperties();

    [Fact]
    public void QualityChecksRun_KeepsTheProfilesSectionsAndLeavesTheLegacyFlagUntouched()
    {
        var config = Parse("""
            {
              "gapFillTags": ["title", "artist", "album"],
              "enhancement": {
                "folderUniformity": { "enabled": true },
                "coverMaintenance": { "enabled": true },
                "qualityChecks": { "enabled": false, "flagMissingTags": true }
              }
            }
            """);
        var request = new AutoTagEnhancementStartRequest { Features = ["quality-checks"] };

        AutoTagJobsController.ApplyEnhancementRunSelection(
            config,
            request,
            [7],
            ["/tmp/music/track.flac"]);

        // The profile decides what is switched on: a checks run carries the profile's own
        // configuration and no section is switched off. The legacy qualityChecks.enabled flag is
        // no longer written as a run marker — its stored value is left exactly as it was.
        Assert.True(config["enhancement"]!["folderUniformity"]!["enabled"]!.GetValue<bool>());
        Assert.True(config["enhancement"]!["coverMaintenance"]!["enabled"]!.GetValue<bool>());
        Assert.False(config["enhancement"]!["qualityChecks"]!["enabled"]!.GetValue<bool>());
        Assert.True(EnhancementWorkflowSelection.HasConfiguredQualityChecks(config["enhancement"]!.AsObject()));
        Assert.Equal(3, config["gapFillTags"]!.AsArray().Count);
        Assert.Equal("/tmp/music/track.flac", config["targetFiles"]![0]!.GetValue<string>());
    }

    [Fact]
    public void HasExplicitCoverActions_IgnoresRenameDefaultAndShazamOnly()
    {
        var enhancement = Parse("""
            {
              "sidecars": { "enabled": true },
              "coverMaintenance": {
                "renameExistingAnimatedArtwork": true,
                "useShazamForUntaggedFiles": true
              }
            }
            """);
        Assert.False(EnhancementWorkflowSelection.HasExplicitCoverActions(enhancement));
        Assert.False(EnhancementWorkflowSelection.IsSidecarsRunnable(enhancement));

        enhancement["coverMaintenance"]!["overwriteExistingAnimatedArtwork"] = true;
        Assert.True(EnhancementWorkflowSelection.HasExplicitCoverActions(enhancement));
        Assert.True(EnhancementWorkflowSelection.IsSidecarsRunnable(enhancement));
        enhancement["coverMaintenance"]!["overwriteExistingAnimatedArtwork"] = false;
        enhancement["coverMaintenance"]!["removeOldAnimatedArtwork"] = true;
        Assert.True(EnhancementWorkflowSelection.HasExplicitCoverActions(enhancement));
    }

    [Fact]
    public void Sidecars_TtmlCleanupFlagsAreRunnableWithoutCoverActions()
    {
        var enhancement = Parse("""
            {
              "sidecars": {
                "enabled": true,
                "removeLineSyncedTtml": true
              }
            }
            """);
        Assert.True(EnhancementWorkflowSelection.IsSidecarsRunnable(enhancement));
        Assert.True(EnhancementWorkflowSelection.HasSidecarLyricsActions(enhancement));
        Assert.False(EnhancementWorkflowSelection.HasExplicitCoverActions(enhancement));

        enhancement["sidecars"]!["removeLineSyncedTtml"] = false;
        Assert.False(EnhancementWorkflowSelection.IsSidecarsRunnable(enhancement));

        enhancement["sidecars"]!["rewriteLineSyncedTtml"] = true;
        Assert.True(EnhancementWorkflowSelection.IsSidecarsRunnable(enhancement));
    }

    /// <summary>
    /// Quality Checks is manual-only: its own action depends on checks being configured, not on
    /// the legacy "enabled" schedule flag, and legacy sidecar lyrics keys never count as checks.
    /// </summary>
    [Fact]
    public void HasConfiguredQualityChecks_IgnoresLegacyLyricsKeysAndTheEnabledFlag()
    {
        var enhancement = Parse("""
            {
              "qualityChecks": {
                "enabled": false,
                "queueLyricsRefresh": true,
                "removeLineSyncedTtml": true
              }
            }
            """);
        Assert.False(EnhancementWorkflowSelection.HasConfiguredQualityChecks(enhancement));

        enhancement["qualityChecks"]!["flagDuplicates"] = true;
        Assert.True(EnhancementWorkflowSelection.HasConfiguredQualityChecks(enhancement));
    }

    /// <summary>
    /// Configuring checks alone must not make a profile count as having scheduled enhancement
    /// work, because Quality Checks never joins a scheduled or combined run.
    /// </summary>
    [Fact]
    public void ConfiguringQualityChecksAloneDoesNotCountAsScheduledEnhancementWork()
    {
        var config = Parse("""
            {
              "enhancement": {
                "qualityChecks": { "enabled": true, "flagDuplicates": true }
              }
            }
            """);

        Assert.True(EnhancementWorkflowSelection.HasConfiguredQualityChecks(config["enhancement"]!.AsObject()));
        Assert.False(EnhancementWorkflowSelection.HasConfiguredEnhancementWorkflows(config));
    }

    [Fact]
    public void HasAnyRepairSectionsEnabled_DetectsWhetherAChecksRunCanRepair()
    {
        // All repair sections off: the run can only report, and the checks path warns about it.
        var config = Parse("""
            {
              "enhancement": { "qualityChecks": { "enabled": false, "flagMissingTags": true } }
            }
            """);
        Assert.False(EnhancementWorkflowSelection.HasAnyRepairSectionsEnabled(config));

        // Any one of gap filling / sidecars / folder tidy-up makes the run able to repair.
        config["enhancement"]!["sidecars"] = new JsonObject { ["enabled"] = true, ["queueLyricsRefresh"] = true };
        Assert.True(EnhancementWorkflowSelection.HasAnyRepairSectionsEnabled(config));

        config["enhancement"]!["sidecars"]!["enabled"] = false;
        config["enhancement"]!["folderUniformity"] = new JsonObject { ["enabled"] = true, ["enforceFolderStructure"] = true };
        Assert.True(EnhancementWorkflowSelection.HasAnyRepairSectionsEnabled(config));

        var configWithGapFillTags = Parse("""
            {
              "gapFillTags": ["title", "artist"],
              "enhancement": { "gapFilling": { "enabled": true } }
            }
            """);
        Assert.True(EnhancementWorkflowSelection.HasAnyRepairSectionsEnabled(configWithGapFillTags));

        // A section that is switched on but has nothing to do does not count.
        var inert = Parse("""
            {
              "enhancement": {
                "sidecars": { "enabled": true },
                "folderUniformity": { "enabled": true, "enforceFolderStructure": false, "runDedupe": false }
              }
            }
            """);
        Assert.False(EnhancementWorkflowSelection.HasAnyRepairSectionsEnabled(inert));
    }

    [Fact]
    public void NormalizeSelectedFeatures_DoesNotAddUnselectedSections()
    {
        var qualityOnly = EnhancementWorkflowSelection.NormalizeSelectedFeatures(["quality-checks"]);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureQualityChecks, qualityOnly);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureSidecars, qualityOnly);

        var coverOnly = EnhancementWorkflowSelection.NormalizeSelectedFeatures(["cover-maintenance"]);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureQualityChecks, coverOnly);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureSidecars, coverOnly);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureCoverMaintenance, coverOnly);

        var folderOnly = EnhancementWorkflowSelection.NormalizeSelectedFeatures(["folder-uniformity"]);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureFolderUniformity, folderOnly);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureQualityChecks, folderOnly);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureSidecars, folderOnly);
    }

    [Fact]
    public void NormalizeSelectedFeatures_MapsCoverMaintenanceToSidecars()
    {
        var selected = EnhancementWorkflowSelection.NormalizeSelectedFeatures(["cover-maintenance"]);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureSidecars, selected);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureCoverMaintenance, selected);
    }

    [Fact]
    public void NormalizeSelectedFeatures_RejectsLyricsRefreshAsStartFeature()
    {
        var selected = EnhancementWorkflowSelection.NormalizeSelectedFeatures(["lyrics-refresh"]);
        Assert.Empty(selected);
    }

    [Fact]
    public void ApplyEnhancementRunSelection_KeepsTheProfileConfigurationForAChecksRun()
    {
        var config = Parse("""
            {
              "gapFillTags": ["title"],
              "enhancement": {
                "qualityChecks": { "enabled": true, "flagMissingTags": true },
                "sidecars": { "enabled": true, "queueLyricsRefresh": true },
                "coverMaintenance": { "enabled": true, "upgradeLowResolutionCovers": true }
              }
            }
            """);
        var request = new AutoTagEnhancementStartRequest { Features = ["quality-checks"] };

        var selected = AutoTagJobsController.ApplyEnhancementRunSelection(config, request, [7], []);

        Assert.Contains(AutoTagLiterals.EnhancementFeatureQualityChecks, selected);
        Assert.DoesNotContain(AutoTagLiterals.EnhancementFeatureSidecars, selected);
        Assert.True(config["enhancement"]!["qualityChecks"]!["enabled"]!.GetValue<bool>());
        // The profile's sidecars and cover maintenance stay switched on: the checks run
        // repairs the audited files with exactly what the profile enables.
        Assert.True(config["enhancement"]!["sidecars"]!["enabled"]!.GetValue<bool>());
        Assert.True(config["enhancement"]!["coverMaintenance"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void NormalizeSelectedFeatures_KeepsKnownIdsOnly()
    {
        var selected = EnhancementWorkflowSelection.NormalizeSelectedFeatures(
            ["folder-uniformity", "nope", "TAG-GAP-FILL", "manual-enrichment"]);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureFolderUniformity, selected);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureGapFill, selected);
        Assert.Contains(AutoTagLiterals.EnhancementFeatureManualEnrichment, selected);
        Assert.DoesNotContain("nope", selected);
    }

    private static JsonObject Parse(string json)
        => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void MultiProviderEnhancementSelection_DoesNotAddADedicatedIdentityWriter()
    {
        var source = PartialSourceReader.ReadTypeSource(
            "DeezSpoTag.Web", "Services", "EnhancementWorkflowSelection.cs");
        Assert.DoesNotContain("ProviderIdentityField", source, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteProviderIdentityAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveFamily(", source, StringComparison.Ordinal);
    }
}
