using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the "Remember last Tab" behaviour on Search. The source tab is handled
/// by tab-preferences.js; result-type filters behave as sub-tabs and must be
/// remembered per source through the same server-backed preference store.
/// </summary>
public sealed class SearchTabPreferenceTest
{
    private static string View => File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..",
        "DeezSpoTag.Web", "Views", "Search", "Index.cshtml"));

    [Fact]
    public void SearchTypeFilters_ArePersistedPerSourceThroughTabPreferences()
    {
        var view = View;

        Assert.Contains("function getSearchTypePreferenceKey(source)", view, StringComparison.Ordinal);
        Assert.Contains("'searchSourceTabs:type:'", view, StringComparison.Ordinal);
        Assert.Contains("function readRememberedSearchType(source)", view, StringComparison.Ordinal);
        Assert.Contains("function persistRememberedSearchType(source, type)", view, StringComparison.Ordinal);
        Assert.Contains("persistRememberedSearchType(currentSearchSource, type);", view, StringComparison.Ordinal);
    }

    [Fact]
    public void RememberedTypeIsAppliedBeforeSessionStateAndUrlStillWins()
    {
        var view = View;

        var urlCheck = view.IndexOf("const typeParam = (urlParams.get('type')", StringComparison.Ordinal);
        var rememberedCheck = view.IndexOf("readRememberedSearchType(currentSearchSource)", StringComparison.Ordinal);
        var sessionCheck = view.IndexOf("const restoredState = restoreSearchPageState()", StringComparison.Ordinal);
        Assert.True(urlCheck >= 0 && rememberedCheck > urlCheck && sessionCheck > rememberedCheck,
            "URL -> remembered type -> session state order is required");
    }

    [Fact]
    public void TabSelectionsAreFlushedImmediately()
    {
        var preferences = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "wwwroot", "js", "user-preferences.js"));

        var start = preferences.IndexOf("function setTabSelection(", StringComparison.Ordinal);
        var end = preferences.IndexOf("function syncFromLocalStorage(", start);
        var body = preferences[start..end];

        Assert.Contains("_dirty = true;", body, StringComparison.Ordinal);
        Assert.Contains("void _flush(true);", body, StringComparison.Ordinal);
        Assert.DoesNotContain("_scheduleSave();", body, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionState_DoesNotOverrideTheRememberedSourceOrType()
    {
        var view = View;
        var start = view.IndexOf("function restoreSearchPageState()", StringComparison.Ordinal);
        var end = view.IndexOf("function isRememberLastTabEnabled()", start);
        var body = view[start..end];

        Assert.DoesNotContain("currentSearchSource = activeSource;", body, StringComparison.Ordinal);
        Assert.DoesNotContain("currentSearchType = normalizeTypeForSource(currentSearchSource, activeType);",
            body, StringComparison.Ordinal);
        // It still restores the result cache and scroll position.
        Assert.Contains("cachedResults = state.cachedResults", body, StringComparison.Ordinal);
        Assert.Contains("window.scrollTo", body, StringComparison.Ordinal);
    }
}
