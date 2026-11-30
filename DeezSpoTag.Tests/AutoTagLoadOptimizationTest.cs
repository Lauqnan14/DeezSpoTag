using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeezSpoTag.Web.Controllers;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the page-load reductions that keep the AutoTag screen responsive: one
/// shared settings request, deferred live status and download-queue work, and
/// rendering the remembered tab server-side so Profiles never flashes.
/// </summary>
public sealed class AutoTagLoadOptimizationTest : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "autotag-prefs-" + Guid.NewGuid());

    public AutoTagLoadOptimizationTest() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private UserPreferencesStore Store()
        => new(new TestEnvironment(_root), NullLogger<UserPreferencesStore>.Instance);

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray()));

    [Fact]
    public async Task AutoTagIndex_OptsOutOfUnusedGlobalScriptBundles()
    {
        var controller = new AutoTagController(Store());
        var result = Assert.IsType<ViewResult>(await controller.Index());

        Assert.Equal(false, controller.ViewData["IncludePlaybackScripts"] as bool?);
        Assert.Equal(false, controller.ViewData["IncludeDownloadScripts"] as bool?);
        Assert.NotNull(result);
    }

    [Fact]
    public async Task AutoTagIndex_RendersRememberedTabServerSide()
    {
        var store = Store();
        await store.SaveAsync(new UserPreferencesDto
        {
            AutoTagActiveProfileId = "profile-1",
            TabSelections = new System.Collections.Generic.Dictionary<string, string>
            {
                ["tabs:last:/AutoTag:autotagTabs"] = "#autotag-genre-intelligence-panel"
            }
        });

        var controller = new AutoTagController(store);
        await controller.Index();

        Assert.Equal("#autotag-genre-intelligence-panel",
            controller.ViewData["InitialAutotagTab"] as string);
    }

    [Fact]
    public async Task AutoTagIndex_DoesNotRememberATabWithoutAnActiveProfile()
    {
        var store = Store();
        await store.SaveAsync(new UserPreferencesDto
        {
            TabSelections = new System.Collections.Generic.Dictionary<string, string>
            {
                ["tabs:last:/AutoTag:autotagTabs"] = "#autotag-technical-panel"
            }
        });

        var controller = new AutoTagController(store);
        await controller.Index();

        Assert.Null(controller.ViewData["InitialAutotagTab"]);
    }

    [Fact]
    public void AutoTagView_RendersActiveTabFromTheServerValue()
    {
        var view = Read("DeezSpoTag.Web", "Views", "AutoTag", "Index.cshtml");

        Assert.Contains("InitialAutotagTab", view, StringComparison.Ordinal);
        Assert.Contains("Func<string, string> tabClass", view, StringComparison.Ordinal);
        Assert.Contains("Func<string, string> paneClass", view, StringComparison.Ordinal);
        Assert.Contains("@tabClass(tpGenre)", view, StringComparison.Ordinal);
        Assert.Contains("@paneClass(tpGenre)", view, StringComparison.Ordinal);
    }

    [Fact]
    public void Layout_GatesDownloadAndPlaybackScriptsButKeepsCoreScripts()
    {
        var layout = Read("DeezSpoTag.Web", "Views", "Shared", "_Layout.cshtml");
        var footer = Read("DeezSpoTag.Web", "Views", "Shared", "_CommonFooterScripts.cshtml");

        Assert.Contains("_includeDownloadScripts", layout, StringComparison.Ordinal);
        Assert.Contains("includePlaybackScripts", footer, StringComparison.Ordinal);
        Assert.Contains("~/js/site.js", footer, StringComparison.Ordinal);
        Assert.Contains("~/js/tab-preferences.js", footer, StringComparison.Ordinal);
        Assert.Contains("~/js/user-preferences.js", layout, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsAreFetchedOnceAndShared()
    {
        var site = Read("DeezSpoTag.Web", "wwwroot", "js", "site.js");
        var downloadClient = Read("DeezSpoTag.Web", "wwwroot", "js", "download-client.js");
        var shazam = Read("DeezSpoTag.Web", "wwwroot", "js", "shazam-listen.js");
        var autotag = Read("DeezSpoTag.Web", "wwwroot", "js", "autotag.js");

        Assert.Contains("installSharedSettingsLoader", site, StringComparison.Ordinal);
        Assert.Contains("globalThis.DeezSpoTagSharedSettings", site, StringComparison.Ordinal);
        foreach (var script in new[] { downloadClient, shazam, autotag })
        {
            Assert.Contains("DeezSpoTagSharedSettings?.get?.()", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LiveStatusAndDownloadQueueAreOffTheCriticalLoadPath()
    {
        var site = Read("DeezSpoTag.Web", "wwwroot", "js", "site.js");
        var autotag = Read("DeezSpoTag.Web", "wwwroot", "js", "autotag.js");

        Assert.Contains("requestIdleCallback(checkLiveStatus", site, StringComparison.Ordinal);
        Assert.Contains("reason: 'init-live-check'", site, StringComparison.Ordinal);
        Assert.Contains("function bindRecentDownloadTargetHint()", autotag, StringComparison.Ordinal);
        Assert.Contains("pointerenter", autotag, StringComparison.Ordinal);
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public TestEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = Path.Combine(root, "wwwroot");
        }

        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
    }
}
