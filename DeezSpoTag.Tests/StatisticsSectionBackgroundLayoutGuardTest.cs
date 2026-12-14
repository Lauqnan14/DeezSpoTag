using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class StatisticsSectionBackgroundLayoutGuardTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot,
        "DeezSpoTag.Web",
        "Views",
        "Statistics",
        "Index.cshtml"));

    private static string CssRuleFor(string selector)
    {
        var ruleAt = View.IndexOf(selector, StringComparison.Ordinal);
        Assert.True(ruleAt >= 0, $"CSS selector is missing: {selector}");

        var ruleEnd = View.IndexOf('}', ruleAt);
        Assert.True(ruleEnd > ruleAt, $"CSS rule is not closed: {selector}");
        return View.Substring(ruleAt, ruleEnd - ruleAt + 1);
    }

    [Fact]
    public void StatisticsModulesUseTheAutoTagBackgroundHierarchy()
    {
        // Modules themselves carry no surface: an unpadded --bg-secondary
        // slab behind the module heading rendered as a stray dark rectangle.
        // The bordered subsection panels below remain the card surfaces.
        Assert.DoesNotContain(".statistics-container .statistics-module {", View, StringComparison.Ordinal);

        var subsectionRule = CssRuleFor(".statistics-subsection {");
        Assert.Contains(
            "border: 1px solid color-mix(in srgb, var(--primary-color) 18%, transparent);",
            subsectionRule,
            StringComparison.Ordinal);
        Assert.Contains("border-radius: 12px;", subsectionRule, StringComparison.Ordinal);
        Assert.Contains(
            "background: color-mix(in srgb, var(--bg-secondary) 94%, black 6%);",
            subsectionRule,
            StringComparison.Ordinal);

        Assert.Contains(
            "<div class=\"statistics-subsection\">\n            <div class=\"stats-grid\">\n                <div class=\"stat-card\">\n                    <h4>Active Downloads</h4>",
            View,
            StringComparison.Ordinal);

        foreach (var selector in new[]
        {
            ".stat-card",
            ".library-card",
            ".library-breakdown-grid > .text-muted",
            ".detail-panel",
            ".breakdown-list .text-muted"
        })
        {
            Assert.Contains(
                "background: var(--bg-tertiary);",
                CssRuleFor($"{selector} {{"),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void StatisticsHeadersAndLabelsUseOneLocalHierarchy()
    {
        // No blanket descendant color rule flattening muted labels to primary.
        Assert.DoesNotContain(
            ".statistics-container .playlist-settings-section *",
            View,
            StringComparison.Ordinal);

        // library.css is not loaded here, so the borrowed playlist-settings
        // header pieces must be defined locally with their intended styles.
        var titleRow = CssRuleFor(".statistics-container .playlist-settings-title-row {");
        Assert.Contains("display: flex;", titleRow, StringComparison.Ordinal);
        Assert.Contains("justify-content: space-between;", titleRow, StringComparison.Ordinal);

        var ruleCount = CssRuleFor(".statistics-container .playlist-settings-rule-count {");
        Assert.Contains("font-size: 11px;", ruleCount, StringComparison.Ordinal);
        Assert.Contains("color: var(--text-muted);", ruleCount, StringComparison.Ordinal);
        Assert.Contains("border-radius: 999px;", ruleCount, StringComparison.Ordinal);
        Assert.Contains("padding: 2px 9px;", ruleCount, StringComparison.Ordinal);

        var sectionTitle = CssRuleFor(".statistics-container .playlist-settings-section-title {");
        Assert.Contains("font-size: 11px;", sectionTitle, StringComparison.Ordinal);
        Assert.Contains("text-transform: uppercase;", sectionTitle, StringComparison.Ordinal);
        Assert.Contains("letter-spacing: 0.08em;", sectionTitle, StringComparison.Ordinal);
        Assert.Contains("color: var(--text-muted);", sectionTitle, StringComparison.Ordinal);
        Assert.Contains("font-weight: 600;", sectionTitle, StringComparison.Ordinal);

        // All three module headers share the tooltip structure.
        var tooltipCount = View.Split("statistics-title-with-tooltip").Length - 1;
        Assert.Equal(4, tooltipCount); // 1 CSS rule + 3 module headers

        // Card padding does not grow on smaller screens.
        Assert.DoesNotContain("padding: 14px;", View, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryAndScanBreakdownsExposeClearInternalBoundaries()
    {
        foreach (var selector in new[] { ".library-card", ".detail-panel" })
        {
            var rule = CssRuleFor($"{selector} {{");
            Assert.Contains(
                "border: 1px solid color-mix(in srgb, var(--primary-color) 18%, transparent);",
                rule,
                StringComparison.Ordinal);
            Assert.Contains("border-radius: 12px;", rule, StringComparison.Ordinal);
        }

        foreach (var selector in new[] { ".library-card-header", ".detail-panel h4" })
        {
            var headerRule = CssRuleFor($"{selector} {{");
            Assert.Contains("padding-bottom: 10px;", headerRule, StringComparison.Ordinal);
            Assert.Contains(
                "border-bottom: 1px solid color-mix(in srgb, var(--primary-color) 18%, transparent);",
                headerRule,
                StringComparison.Ordinal);
        }

        foreach (var selector in new[] { ".library-card-stats .library-stat", ".breakdown-item" })
        {
            var itemRule = CssRuleFor($"{selector} {{");
            Assert.Contains("padding: 8px 10px;", itemRule, StringComparison.Ordinal);
            Assert.Contains(
                "border: 1px solid color-mix(in srgb, var(--primary-color) 18%, transparent);",
                itemRule,
                StringComparison.Ordinal);
            Assert.Contains("border-radius: 8px;", itemRule, StringComparison.Ordinal);
            Assert.Contains(
                "background: color-mix(in srgb, var(--bg-secondary) 94%, black 6%);",
                itemRule,
                StringComparison.Ordinal);
        }
    }
}
