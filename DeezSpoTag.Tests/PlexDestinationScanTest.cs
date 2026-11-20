using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Controllers.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PlexDestinationScanTest
{
    [Fact]
    public void ResolveScope_MapsChangedFilesToMatchingSectionDirectoryOnly()
    {
        var sections = new[]
        {
            Section("7", "/music", "/music2"),
            Section("8", "/podcasts")
        };
        var mappings = new[]
        {
            Mapping("/srv/music", "/music"),
            Mapping("/srv/music2", "/music2")
        };

        var scope = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, null, ["/srv/music/Album A/file.flac", "/srv/music2/Other/file.flac"]);

        Assert.Equal(2, scope.Count);
        Assert.Contains(scope, item => item.SectionKey == "7" && item.Directory == "/music/Album A");
        Assert.Contains(scope, item => item.SectionKey == "7" && item.Directory == "/music2/Other");
        Assert.DoesNotContain(scope, item => item.SectionKey == "8");
    }

    [Fact]
    public void ResolveScope_DoesNotConfuseMusicWithMusic2Prefix()
    {
        var sections = new[] { Section("7", "/music"), Section("9", "/music2") };
        var mappings = new[] { Mapping("/srv/music", "/music"), Mapping("/srv/music2", "/music2") };

        var scope = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music2", ["/srv/music2/Artist/file.flac"]);

        var item = Assert.Single(scope);
        Assert.Equal("9", item.SectionKey);
        Assert.Equal("/music2/Artist", item.Directory);
    }

    [Fact]
    public void ResolveScope_UsesLongestMatchingMappingAndDeduplicatesRepeatedPaths()
    {
        var sections = new[] { Section("7", "/music") };
        var mappings = new[] { Mapping("/srv", "/music/root"), Mapping("/srv/music", "/music") };

        var scope = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music",
            ["/srv/music/Artist/file.flac", "/srv/music/Artist/file.flac"]);

        var item = Assert.Single(scope);
        Assert.Equal("/music/Artist", item.Directory);
    }

    [Fact]
    public void ResolveScope_RejectsMissingMappingAndUnmappedSection()
    {
        var sections = new[] { Section("7", "/music") };
        var mappings = new[] { Mapping("/srv/music", "/music") };

        Assert.Throws<InvalidOperationException>(() => MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music", ["/elsewhere/file.flac"]));
        Assert.Throws<InvalidOperationException>(() => MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music", ["/srv/music2/file.flac"]));
        Assert.Empty(MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music", Array.Empty<string>()));
    }

    [Fact]
    public void ResolveScope_RejectsAmbiguousEqualRootMapping()
    {
        var sections = new[] { Section("7", "/music"), Section("9", "/other") };
        var mappings = new[] { Mapping("/srv/music", "/music"), Mapping("/srv/music", "/other") };

        Assert.Throws<InvalidOperationException>(() => MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music", ["/srv/music/file.flac"]));
    }

    [Fact]
    public void AutomaticPlexScan_FollowsSettingsPreference()
    {
        var settings = new MutableSettingsService();
        var service = new MediaServerLibraryRefreshService(null!, null!, null!, null!, null!,
            NullLogger<MediaServerLibraryRefreshService>.Instance, settings);

        Assert.True(service.IsAutomaticScanEnabled("plex"));
        Assert.True(service.IsAutomaticScanEnabled("jellyfin"));

        settings.Current.PlexAutomaticLibraryScanEnabled = false;
        Assert.False(service.IsAutomaticScanEnabled("plex"));
        Assert.True(service.IsAutomaticScanEnabled("jellyfin"));
    }

    private sealed class MutableSettingsService : DeezSpoTag.Services.Settings.ISettingsService
    {
        public DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings Current { get; set; } = new();
        public DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings LoadSettings() => Current;
        public void SaveSettings(DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings) => Current = settings;
    }

    private static PlexLibrarySection Section(string key, params string[] locations)
        => new() { Key = key, Type = "artist", Locations = locations };

    private static MediaServerPathMappingDto Mapping(string localRoot, string serverRoot)
        => new("plex", serverRoot, localRoot, 1);
}
