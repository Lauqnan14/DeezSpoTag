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

        var resolution = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, null, ["/srv/music/Album A/file.flac", "/srv/music2/Other/file.flac"]);

        Assert.Empty(resolution.FailedPaths);
        Assert.Equal(2, resolution.Scopes.Count);
        Assert.Contains(resolution.Scopes, item => item.SectionKey == "7" && item.Directory == "/music/Album A");
        Assert.Contains(resolution.Scopes, item => item.SectionKey == "7" && item.Directory == "/music2/Other");
        Assert.DoesNotContain(resolution.Scopes, item => item.SectionKey == "8");
    }

    [Fact]
    public void ResolveScope_DoesNotConfuseMusicWithMusic2Prefix()
    {
        var sections = new[] { Section("7", "/music"), Section("9", "/music2") };
        var mappings = new[] { Mapping("/srv/music", "/music"), Mapping("/srv/music2", "/music2") };

        var scope = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music2", ["/srv/music2/Artist/file.flac"]).Scopes;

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
            ["/srv/music/Artist/file.flac", "/srv/music/Artist/file.flac"]).Scopes;

        var item = Assert.Single(scope);
        Assert.Equal("/music/Artist", item.Directory);
    }

    [Fact]
    public void ResolveScope_CollectsUnmappablePathsAsFailuresWithoutPoisoningCoveredPaths()
    {
        var sections = new[] { Section("7", "/music") };
        var mappings = new[] { Mapping("/srv/music", "/music") };

        var resolution = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections,
            mappings,
            "/srv/music",
            ["/srv/music/Album/file.flac", "/elsewhere/file.flac", "/srv/music2/file.flac"]);

        var scope = Assert.Single(resolution.Scopes);
        Assert.Equal("/music/Album", scope.Directory);
        Assert.Contains("/srv/music/Album/file.flac", scope.ChangedPaths);
        Assert.Equal(2, resolution.FailedPaths.Count);
        Assert.Contains("/elsewhere/file.flac", resolution.FailedPaths);
        Assert.Contains("/srv/music2/file.flac", resolution.FailedPaths);
    }

    [Fact]
    public void ResolveScope_EmptyInputYieldsNoScopesOrFailures()
    {
        var sections = new[] { Section("7", "/music") };
        var mappings = new[] { Mapping("/srv/music", "/music") };

        var resolution = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music", Array.Empty<string>());

        Assert.Empty(resolution.Scopes);
        Assert.Empty(resolution.FailedPaths);
    }

    [Fact]
    public void ResolveScope_CollectsAmbiguousEqualRootMappingAsFailure()
    {
        var sections = new[] { Section("7", "/music"), Section("9", "/other") };
        var mappings = new[] { Mapping("/srv/music", "/music"), Mapping("/srv/music", "/other") };

        var resolution = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/srv/music", ["/srv/music/file.flac"]);

        Assert.Empty(resolution.Scopes);
        Assert.Equal(["/srv/music/file.flac"], resolution.FailedPaths);
    }

    [Fact]
    public void ResolveScope_IdentitySectionCoverWithoutMappingSubmitsDirectory()
    {
        // Same-host Plex libraries: server paths are identical to local paths, so
        // ingest binds by exact path and never learns a root mapping. The section
        // location itself is then the cover: submit the changed directory scoped
        // to that section instead of rejecting every file forever.
        var sections = new[] { Section("7", "/music") };
        var mappings = Array.Empty<MediaServerPathMappingDto>();

        var resolution = MediaServerLibraryRefreshService.ResolvePlexScanScope(
            sections, mappings, "/music",
            ["/music/Artist/Album/file.flac", "/elsewhere/file.flac"]);

        var scope = Assert.Single(resolution.Scopes);
        Assert.Equal("7", scope.SectionKey);
        Assert.Equal("/music/Artist/Album", scope.Directory);
        Assert.Equal(["/elsewhere/file.flac"], resolution.FailedPaths);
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
