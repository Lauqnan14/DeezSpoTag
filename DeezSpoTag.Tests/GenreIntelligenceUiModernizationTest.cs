using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the modernised vocabulary table and the editing capabilities it
/// exposes: changing Original name, promoting aliases, changing a term's kind and
/// correcting its research notes.
///
/// The markup and script are asserted rather than driven through a browser, in
/// line with the other Genre Intelligence guardrails. The backend tests exercise
/// the real store, service and controller so a saved override is proved to reach
/// both the effective catalog and the taxonomy payload.
/// </summary>
public sealed class GenreIntelligenceUiModernizationTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "gi-ui-modern-" + Guid.NewGuid());

    public GenreIntelligenceUiModernizationTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private PersonalGenreStore NewStore()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            })
            .Build();
        return new PersonalGenreStore(configuration);
    }

    // ---------------------------------------------------------------- the surface

    [Fact]
    public void VocabularyMarkup_HasTheModernTableAndGroupedToolbar()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));

        Assert.Contains("class=\"autotag-diff-table gi-table\"", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"pgSelectAllTaxa\"", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"pgSelectedCount\"", markup, StringComparison.Ordinal);
        Assert.Contains("class=\"gi-vocab-toolbar\"", markup, StringComparison.Ordinal);
        // Associations is an edit-only, read-only column: the browse-mode table
        // keeps its previous shape.
        Assert.Contains("<th class=\"genre-intelligence-edit-only\">Associations</th>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain(">Research</th>", markup, StringComparison.Ordinal);
        // The controls the existing edit flows bind to are still present.
        foreach (var id in new[] { "pgVocabularySave", "pgExportButton", "pgImportButton", "pgTaxonomyTable", "pgCompositeReviewBody" })
        {
            Assert.Contains("id=\"" + id + "\"", markup, StringComparison.Ordinal);
        }
        Assert.Contains("<th>Original name</th>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<th>Written as</th>", markup, StringComparison.Ordinal);
        Assert.Contains("data-pg-original-name", File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")), StringComparison.Ordinal);
        Assert.Contains("<th class=\"genre-intelligence-edit-only\">Actions</th>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"pgSpellingAdd\"", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void CreationFormsShareOneOpenSection()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        Assert.DoesNotContain("pgVocabularyOptionDetails", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("pgTaxonContextOnly", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Non-genre dimension", markup, StringComparison.Ordinal);
        var xml = Regex.Replace(markup, @"\s(required|checked)(?=\s|/?>)",
            match => $" {match.Groups[1].Value}=\"{match.Groups[1].Value}\"");
        var root = XDocument.Parse(xml).Root!;
        var details = root.Descendants("details")
            .Single(node => node.Attribute("id")?.Value == "pgTaxonDetails");

        // Collapsed by default; Edit and add-taxon open it at runtime.
        Assert.Null(details.Attribute("open"));
        foreach (var id in new[] { "pgTaxonForm", "pgVocabularyEdit", "pgTaxonReset" })
        {
            Assert.Contains(details.Descendants(), node => node.Attribute("id")?.Value == id);
        }
        var splitSetup = Assert.Single(details.Descendants().Where(node =>
            node.Attribute("id")?.Value == "pgSplitReviewSetup"));
        var separators = Assert.Single(splitSetup.Descendants().Where(node =>
            node.Attribute("id")?.Value == "pgSplitSeparators"));
        Assert.Equal(4, separators.Descendants("input").Count());
        Assert.Single(details.Descendants("form"));
        Assert.DoesNotContain(markup, "id=\"pgVocabularyOptionForm\"", StringComparison.Ordinal);
        var descendants = details.Descendants().ToList();
        var blockList = descendants.Single(node => node.Attribute("id")?.Value == "pgBlockListGroup");
        var actionBar = descendants.Single(node => ClassesOf(node).Contains("gi-section-actions"));
        Assert.True(descendants.IndexOf(splitSetup) < descendants.IndexOf(blockList));
        Assert.True(descendants.IndexOf(blockList) < descendants.IndexOf(actionBar));
        Assert.DoesNotContain(details.Descendants(), node => node.Attribute("id")?.Value == "pgVocabularyEditTools");
        Assert.Contains(root.Descendants(), node => node.Attribute("id")?.Value == "pgVocabularyEditTools");
        Assert.DoesNotContain("id=\"pgVocabularyDone\"", markup, StringComparison.Ordinal);
        var taxonForm = details.Descendants("form").Single(node => node.Attribute("id")?.Value == "pgTaxonForm");
        Assert.Contains("gi-term-grid", ClassesOf(taxonForm));
        var kindSelect = taxonForm.Descendants().Single(node => node.Attribute("id")?.Value == "pgTaxonKind");
        foreach (var value in new[] { "genre", "style", "context", "scene", "language", "label", "era", "region", "place", "country" })
        {
            Assert.Contains(kindSelect.Descendants("option"), option => option.Attribute("value")?.Value == value);
        }
        var termGridStart = css.IndexOf("#autotag-genre-intelligence-panel .gi-term-grid {", StringComparison.Ordinal);
        Assert.True(termGridStart >= 0);
        Assert.Contains("grid-template-columns: repeat(5, minmax(0, 1fr))",
            css[termGridStart..css.IndexOf('}', termGridStart)], StringComparison.Ordinal);
        Assert.Contains(details.Descendants(), node => ClassesOf(node).Contains("gi-region-grid"));
        Assert.True(descendants.FindIndex(node => node.Attribute("id")?.Value == "pgTaxonForm")
            < descendants.FindIndex(node => ClassesOf(node).Contains("gi-region-grid")));

        // One shared action bar at the bottom of the section, not one floating
        // row per form. Each submit button still targets its own form.
        var actions = details.Descendants()
            .Single(node => ClassesOf(node).Contains("gi-section-actions"));
        foreach (var id in new[] { "pgVocabularyEdit", "pgTaxonReset" })
        {
            Assert.Contains(actions.Descendants(), node => node.Attribute("id")?.Value == id);
        }
        Assert.Contains("gi-btn--primary", ClassesOf(actions.Descendants().Single(node =>
            node.Attribute("id")?.Value == "pgVocabularyEdit")));
        Assert.Contains("btn-danger", ClassesOf(actions.Descendants().Single(node =>
            node.Attribute("id")?.Value == "pgTaxonReset")));
        Assert.Contains(actions.Descendants(), node =>
            node.Attribute("type")?.Value == "submit" && node.Attribute("form")?.Value == "pgTaxonForm");
        Assert.DoesNotContain(details.Descendants("form"), form =>
            form.Descendants().Any(node => ClassesOf(node).Contains("autotag-actions")));

        // Every action, including Edit, sits on the right side of one bar.
        var start = css.IndexOf("#autotag-genre-intelligence-panel .gi-section-actions {", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var block = css[start..css.IndexOf('}', start)];
        Assert.Contains("justify-content: flex-end", block, StringComparison.Ordinal);

        static IReadOnlyList<string> ClassesOf(XElement element)
            => (element.Attribute("class")?.Value ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void CleanedUpTab_HasOneCardPerRemainingResponsibility()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var css = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));
        var xml = Regex.Replace(markup, @"\s(required|checked)(?=\s|/?>)",
            match => $" {match.Groups[1].Value}=\"{match.Groups[1].Value}\"");
        var cards = XDocument.Parse(xml).Root!.Elements("article").ToList();

        Assert.Equal(
            new[] { "Genre vocabulary", "Style Construction - Under Construction!!!", "Maintenance", "Help" },
            cards.Select(card => card.Element("div")?.Element("h5")?.Value.Trim()).ToArray());

        // Style Construction is visibly marked as under construction.
        Assert.Contains("#autotag-genre-intelligence-panel .gi-under-construction", css, StringComparison.Ordinal);
        Assert.Contains("filter: grayscale(0.7)", css, StringComparison.Ordinal);

        // Writing rules are a subsection of the vocabulary, not a fifth card.
        Assert.Contains(cards[0].Descendants(), node => node.Attribute("id")?.Value == "pgWritingRules");
        // Maintenance keeps only the rebuild action; profile runtime owns the rest.
        var maintenance = cards[2];
        Assert.Contains(maintenance.Descendants(), node => node.Attribute("id")?.Value == "pgRebuildButton");
        Assert.DoesNotContain(maintenance.Descendants(), node => node.Attribute("id")?.Value == "pgEnabled");
        Assert.DoesNotContain(maintenance.Descendants(), node => node.Attribute("id")?.Value == "pgMaxGenres");
    }

    [Fact]
    public void StyleConstruction_UsesTheFixedDecisionsApi()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        foreach (var id in new[]
                 {
                     "pgDecisionForm", "pgDecisionId", "pgDecisionValue", "pgDecisionInputField",
                     "pgDecisionAction", "pgDecisionTarget", "pgDecisionOrigin", "pgDecisionPriority", "pgDecisionEnabled",
                     "pgDecisionReset", "pgDecisionsBody"
                 })
        {
            Assert.Contains("id=\"" + id + "\"", markup, StringComparison.Ordinal);
        }

        foreach (var label in new[]
                 {
                     "Value found", "File field", "Decision", "Strength", "Target term", "Priority", "Enabled"
                 })
        {
            Assert.Contains(">" + label + "</label>", markup, StringComparison.Ordinal);
        }

        foreach (var option in new[]
                 {
                     "<option value=\"0\">Use as target term</option>",
                     "<option value=\"1\">Context only</option>",
                     "<option value=\"2\">Ignore</option>",
                     "<option value=\"3\">Ambiguous</option>"
                 })
        {
            Assert.Contains(option, markup, StringComparison.Ordinal);
        }

        Assert.Contains("id=\"pgDecisionPriority\" type=\"number\" value=\"100\"", markup, StringComparison.Ordinal);
        Assert.Contains("A higher priority wins", markup, StringComparison.Ordinal);
        Assert.Contains("locks remain absolute", markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("priority 1000", markup, StringComparison.OrdinalIgnoreCase);

        foreach (var fragment in new[]
                 {
                     "apiBase + '/decisions'",
                     "apiBase + '/decisions/' + id",
                     "method: 'DELETE'",
                     "sourceValue: sourceValue",
                     "targetTaxonId: action === 0 ? target : null",
                     "origin: byId('pgDecisionOrigin').value === 'rule' ? 'rule' : 'mapping'",
                     "priority: toInt(byId('pgDecisionPriority').value, 100)",
                     "function syncDecisionTargetRequirement()",
                     "target.required = needed",
                     "function formatDecisionAction(",
                     "data-pg-edit-decision",
                     "data-pg-delete-decision"
                 })
        {
            Assert.Contains(fragment, script, StringComparison.Ordinal);
        }

        // The retired cards and their endpoints are not bound by this tab any more.
        foreach (var retired in new[] { "'/mappings'", "'/rules'", "pgMappingsBody", "pgRulesBody" })
        {
            Assert.DoesNotContain(retired, script, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("Tag Mappings", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("User Rules", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared resolver settings", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanedUpTab_HasExactlyTheThreeExpectedSaveActions()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));

        // Vocabulary Save update, the editing toolbar's Save vocabulary, and the
        // Style Construction save. Nothing else writes settings from this tab.
        Assert.Single(Regex.Matches(markup, "form=\"pgTaxonForm\""));
        Assert.Contains("id=\"pgVocabularySave\"", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"pgDecisionForm\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"pgSaveNormalization\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Save Resolver Settings", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"pgPreserveUnmappedTags\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"pgSettingsForm\"", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void VocabularyTable_IsFluidAndAdaptsToSmallScreens()
    {
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        var start = css.IndexOf("#autotag-genre-intelligence-panel .gi-table {", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var block = css[start..css.IndexOf('}', start)];
        Assert.Contains("min-width: 0", block, StringComparison.Ordinal);
        Assert.Matches(@"\.gi-table th:nth-child\(2\) \{ width: \d+%", css);
        // Research and Actions are edit-mode columns and must be wide enough
        // to use, not residual slivers at the right edge of the table.
        var research = Regex.Match(css, @"\.gi-table th:nth-child\(8\) \{ width: (\d+)%");
        var actions = Regex.Match(css, @"\.gi-table th:nth-child\(9\) \{ width: (\d+)%");
        Assert.True(research.Success && int.Parse(research.Groups[1].Value) >= 10);
        Assert.True(actions.Success && int.Parse(actions.Groups[1].Value) >= 6);

        var mobile = css.IndexOf("@media (max-width: 760px)", StringComparison.Ordinal);
        Assert.True(mobile >= 0, "the vocabulary table needs a small-screen layout");
        var mobileBlock = css[mobile..css.IndexOf("gi-table thead th", mobile)];
        Assert.Contains(".gi-table td:nth-child(5)", mobileBlock, StringComparison.Ordinal);
        Assert.DoesNotContain(".gi-table td:nth-child(8)", mobileBlock, StringComparison.Ordinal);
        Assert.DoesNotContain(".gi-table th:nth-child(9) { width: 88px;", mobileBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowseModeColumns_FillTheWholeTableIncludingEmptyStates()
    {
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));
        var browse = css.IndexOf("#personalGenrePage:not(.pg-editing) .gi-table th:nth-child(1)",
            StringComparison.Ordinal);
        Assert.True(browse >= 0, "browse mode must reclaim the edit-only column widths");
        var browseBlock = css[browse..css.IndexOf("gi-table thead th", browse)];

        foreach (var hidden in new[] { 1, 8, 9 })
        {
            Assert.Matches(
                new Regex($@"th:nth-child\({hidden}\)[^}}]*width: 0;"),
                browseBlock);
        }

        var visibleWidths = Enumerable.Range(2, 6).Select(index =>
        {
            var match = Regex.Match(browseBlock,
                $@"th:nth-child\({index}\) \{{ width: (\d+)%; }}");
            Assert.True(match.Success, $"browse column {index} has no width");
            return int.Parse(match.Groups[1].Value);
        }).Sum();
        Assert.Equal(100, visibleWidths);

        Assert.Contains("#personalGenrePage:not(.pg-editing) .gi-table th:nth-child(2) { width: 72%; }",
            browseBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void StyleConstructionTable_HasItsOwnReadableColumnWidths()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        Assert.Contains("class=\"autotag-diff-table gi-table gi-decisions-table\"", markup, StringComparison.Ordinal);
        Assert.Contains("<th>Value found</th>", markup, StringComparison.Ordinal);

        var start = css.IndexOf("#autotag-genre-intelligence-panel .gi-decisions-table {", StringComparison.Ordinal);
        Assert.True(start >= 0, "the decisions table needs its own sizing rule");
        var block = css[start..css.IndexOf('}', start)];
        Assert.Contains("table-layout: auto", block, StringComparison.Ordinal);
        var minWidth = Regex.Match(block, @"min-width:\s*(\d+)(?:px)?");
        Assert.True(minWidth.Success);
        Assert.True(int.Parse(minWidth.Groups[1].Value) < 1460,
            "it must not inherit the vocabulary table's scroll-inducing min-width");

        var first = css.IndexOf(
            "#autotag-genre-intelligence-panel .gi-decisions-table th:nth-child(1)",
            StringComparison.Ordinal);
        Assert.True(first >= 0, "the Value found column must override the vocabulary checkbox width");
        var firstBlock = css[first..css.IndexOf('}', first)];
        var width = Regex.Match(firstBlock, @"width:\s*(\d+)px");
        Assert.True(width.Success && int.Parse(width.Groups[1].Value) >= 180,
            "the Value found header must fit on one line");
    }

    [Fact]
    public void VocabularyStyles_UseThemeTokensForTheNewSurface()
    {
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        foreach (var rule in new[]
                 {
                     "#autotag-genre-intelligence-panel .gi-table-wrap",
                     "#autotag-genre-intelligence-panel .pg-token-field",
                     "#autotag-genre-intelligence-panel .pg-associations",
                     "#autotag-genre-intelligence-panel .pg-table-state",
                     "#autotag-genre-intelligence-panel .gi-vocab-toolbar",
                     "@keyframes pg-shimmer"
                 })
        {
            Assert.Contains(rule, css, StringComparison.Ordinal);
        }

        // The new surface derives its colours from the active theme rather than
        // hard-coding another palette.
        var start = css.IndexOf("#autotag-genre-intelligence-panel .pg-token-field", StringComparison.Ordinal);
        var end = css.IndexOf("#autotag-genre-intelligence-panel .pg-kind-select", StringComparison.Ordinal);
        var block = css[start..end];
        Assert.Contains("var(--", block, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", block);
        Assert.DoesNotMatch(@"rgba?\(", block);
    }

    [Fact]
    public void VocabularyPrimaryActions_InheritGlobalActionButtonColours()
    {
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));
        foreach (var container in new[] { "gi-vocab-toolbar", "gi-section-actions" })
        {
            var rule = Regex.Match(css, Regex.Escape(
                "#autotag-genre-intelligence-panel ." + container + " .gi-btn--primary")
                + @"\s*\{([^}]*)\}");
            Assert.True(rule.Success);
            Assert.DoesNotMatch(@"(?i)(?:background(?:-color)?|border(?:-color)?|color)\s*:",
                rule.Groups[1].Value);
        }
        var theme = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "themes.css"));
        var global = Regex.Match(theme, @"(?m)^\.action-btn\s*\{([^}]*)\}").Groups[1].Value;
        Assert.Contains("background-color: var(--text-secondary)", global);
        Assert.Contains("color: var(--bg-tertiary)", global);
    }

    [Fact]
    public void PickerSearch_StaysVisibleWhileOptionsScroll()
    {
        var css = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        var menu = Regex.Match(css, @"\.pg-picker-menu\s*\{([^}]*)\}").Groups[1].Value;
        var search = Regex.Match(css, @"\.pg-picker-search\s*\{([^}]*)\}").Groups[1].Value;
        var options = Regex.Match(css, @"\.pg-picker-options\s*\{([^}]*)\}").Groups[1].Value;

        Assert.Contains("overflow: hidden", menu, StringComparison.Ordinal);
        Assert.Contains("display: flex", menu, StringComparison.Ordinal);
        Assert.Contains("position: sticky", search, StringComparison.Ordinal);
        Assert.Contains("overflow-y: auto", options, StringComparison.Ordinal);
        Assert.Contains("min-height: 0", options, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientScript_UsesOnePickerActionLabel()
    {
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        Assert.Contains("\">Choose</button>", script, StringComparison.Ordinal);
        Assert.DoesNotContain("'+ Add'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientScript_RendersKindResearchAndTheFourTableStates()
    {
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        foreach (var fragment in new[]
                 {
                     "function renderTokenCell(",
                     "data-pg-kind",
                     "function renderResearch(",
                     "function renderPicker(",
                     "data-pg-picker-option",
                     "function renderTaxonomyState(",
                     "data-pg-table-action",
                     "function syncRowEdit(",
                     "edit.kind = kindToNumber(kindSelect.value)",
                     "function collectResearch(",
                     "const MULTIPLE_RESEARCH",
                     "function refreshResearchPicker(",
                     "Association added. Add more here",
                     "data-pg-original-name",
                     "class=\"gi-original-name-input genre-intelligence-edit-only\"",
                     "data-pg-make-original",
                     "Make original",
                     "pg-table-state--error"
                 })
        {
            Assert.Contains(fragment, script, StringComparison.Ordinal);
        }

        foreach (var state in new[] { "'loading'", "'empty'", "'filtered'" })
        {
            Assert.Contains("renderTaxonomyState(" + state + ")", script, StringComparison.Ordinal);
        }
        Assert.Contains("renderTaxonomyState('error',", script, StringComparison.Ordinal);

        // Every term can update its Original name; only custom terms expose Delete.
        Assert.Contains("const actions = '<div class=\"genre-intelligence-row-actions", script, StringComparison.Ordinal);
        Assert.Contains("item.editable === true", script, StringComparison.Ordinal);
    }

    [Fact]
    public void EditingShowsOneControlPerCellInsteadOfStackingBothModes()
    {
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        // The browse rendering and the editor are mutually exclusive. The edit
        // half was already hidden outside edit mode; the view half must be hidden
        // inside it, or a badge sits on top of its select and a research summary
        // sits on top of its editor.
        var start = css.IndexOf(
            "#autotag-genre-intelligence-panel #personalGenrePage.pg-editing .view-only",
            StringComparison.Ordinal);
        Assert.True(start >= 0, "the edit-mode view-hiding rule is missing");
        var end = css.IndexOf('}', start);
        Assert.Contains("display: none", css[start..end], StringComparison.Ordinal);
        Assert.Contains(
            "#personalGenrePage:not(.pg-editing) .genre-intelligence-edit-only",
            css,
            StringComparison.Ordinal);

        foreach (var fragment in new[]
                 {
                     "class=\"view-only genre-intelligence-badge genre-intelligence-badge-kind",
                     "pg-associations-editor-grid"
                 })
        {
            Assert.Contains(fragment, script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EmptyTokenCellsAreBlankAndAssociationsAreEditOnly()
    {
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        // No placeholder prose for empty parent/alias lists, in either mode.
        Assert.DoesNotContain("No parents", script, StringComparison.Ordinal);
        Assert.DoesNotContain("No aliases", script, StringComparison.Ordinal);

        // Associations is a read-only, always-visible cell.
        Assert.Contains(
            "'<td class=\"genre-intelligence-edit-only\">' + renderResearch(item) + '</td>'",
            script,
            StringComparison.Ordinal);
    }

    [Fact]
    public void VocabularyRender_DefersPickerOptionsUntilOneIsOpened()
    {
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        // Building thousands of options for every picker on every row was the
        // dominant cost of entering edit mode. Menus are now empty until clicked.
        Assert.Contains("function pickerOptionHtml(", script, StringComparison.Ordinal);
        Assert.Contains("data-pg-option-key=", script, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "const optionHtml = options.length", script, StringComparison.Ordinal);
        Assert.Contains(
            "if (list && !list.childElementCount)", script, StringComparison.Ordinal);

        // The mapping/rule taxon selects hold the whole taxonomy, so they are
        // filled on first use rather than on page load.
        Assert.Contains("select.addEventListener('focus', fill, { once: true })",
            script, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoTagPage_RestoresRememberedTabBeforeScriptsRun()
    {
        var view = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "AutoTag", "Index.cshtml"));
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        Assert.Contains("restoreAutoTagTabBeforePaint", view, StringComparison.Ordinal);
        Assert.Contains("tabs:last:", view, StringComparison.Ordinal);
        Assert.Contains("autotag-active-profile-id", view, StringComparison.Ordinal);

        // Sorting a 4,000-term vocabulary used thousands of localeCompare calls
        // per render. Collators are now shared.
        Assert.Contains("new Intl.Collator(", script, StringComparison.Ordinal);
        Assert.Contains("nameCollator.compare(", script, StringComparison.Ordinal);
        Assert.DoesNotContain(".localeCompare(\n            String(right.name", script, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- the overrides

    [Fact]
    public void KindOverride_ReclassifiesTheTermWithoutChangingItsIdentity()
    {
        var edit = new PersonalGenreTermEdit("hip-hop", Kind: PersonalGenreTaxonKind.Style);
        var catalog = new PersonalGenreCatalog(edits: [edit]);

        var original = PersonalGenreCatalog.Default.Taxa.Single(item => item.Id == "hip-hop");
        Assert.Equal(PersonalGenreTaxonKind.Genre, original.Kind);

        Assert.True(catalog.TryGetById("hip-hop", out var changed));
        Assert.Equal(PersonalGenreTaxonKind.Style, changed.Kind);
        Assert.Equal(original.Name, changed.Name);
        Assert.Equal(original.Id, changed.Id);
    }

    [Fact]
    public async Task VocabularyOverrides_RoundTripThroughTheStore()
    {
        var store = NewStore();
        var edits = new[]
        {
            new PersonalGenreTermEdit(
                "hip-hop",
                Kind: PersonalGenreTaxonKind.Style,
                OriginalName: "HipHop"),
            new PersonalGenreTermEdit(
                "kapuka",
                Research: new PersonalGenreResearchEdit(
                    Status: "Verified",
                    Label: "Kapuka, corrected",
                    Era: "1990s–today",
                    RegionTokens: ["africa"],
                    Places: ["Nairobi"],
                    Countries: ["Kenya"]))
        };

        await store.SaveSettingsAsync(new PersonalGenreSettings(TermEdits: edits));
        var stored = await new PersonalGenreStore(ConfigurationForThisStore()).GetSettingsAsync();

        var kind = Assert.Single(stored.TermEdits!, item => item.TaxonId == "hip-hop");
        Assert.Equal(PersonalGenreTaxonKind.Style, kind.Kind);
        Assert.Equal("HipHop", kind.OriginalName);
        var research = Assert.Single(stored.TermEdits!, item => item.TaxonId == "kapuka").Research;
        Assert.NotNull(research);
        Assert.Equal("Kapuka, corrected", research.Label);
        Assert.Equal("1990s–today", research.Era);
        Assert.Equal(["Nairobi"], research.Places);
        Assert.Equal(["Kenya"], research.Countries);
    }

    [Fact]
    public async Task TaxonomyPayload_ReportsTheOverriddenKindAndResearch()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(TermEdits:
        [
            new PersonalGenreTermEdit("hip-hop", Kind: PersonalGenreTaxonKind.Style, OriginalName: "HipHop"),
            new PersonalGenreTermEdit("kapuka", Research: new PersonalGenreResearchEdit(
                Label: "Kapuka, corrected",
                Era: "1990s–today",
                Places: ["Nairobi"],
                Countries: ["Kenya"]))
        ]));

        var service = new PersonalGenreService(
            store, null!, NullLogger<PersonalGenreService>.Instance);
        var controller = new PersonalGenreApiController(service);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var browse = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await controller.GetTaxonomy(default)).Value, options);
        var edit = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await controller.GetTaxonomy(default, includeResearch: true)).Value, options);
        var taxa = edit.GetProperty("taxa").EnumerateArray().ToList();

        var hipHop = taxa.Single(item => item.GetProperty("id").GetString() == "hip-hop");
        Assert.Equal("style", hipHop.GetProperty("kind").GetString());
        Assert.Equal("HipHop", hipHop.GetProperty("name").GetString());
        Assert.False(hipHop.TryGetProperty("writtenAs", out _));
        Assert.Equal("custom", hipHop.GetProperty("origin").GetString());

        var kapuka = taxa.Single(item => item.GetProperty("id").GetString() == "kapuka");
        var research = kapuka.GetProperty("research");
        Assert.Equal(JsonValueKind.Object, research.ValueKind);
        Assert.Equal("Kapuka, corrected", research.GetProperty("label").GetString());
        Assert.Equal("Nairobi", research.GetProperty("places")[0].GetProperty("name").GetString());
        Assert.Equal("Kenya", research.GetProperty("countries")[0].GetProperty("name").GetString());
        // A user-supplied era has no year ranges, so the research renderer falls
        // back to the label rather than implying a machine-matched period.
        Assert.Empty(research.GetProperty("era").GetProperty("ranges").EnumerateArray());

        // Browse still carries no research graph: that is what made the page wait.
        var browseKapuka = browse.GetProperty("taxa").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "kapuka");
        Assert.Equal(JsonValueKind.Null, browseKapuka.GetProperty("research").ValueKind);
    }

    [Fact]
    public async Task SettingsSave_RejectsAnOriginalNameOwnedByAnotherTerm()
    {
        var store = NewStore();
        var controller = new PersonalGenreApiController(
            new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance));

        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = [new PersonalGenreTermEdit("hip-hop", OriginalName: "R&B")]
        }, default);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null((await store.GetSettingsAsync()).TermEdits);
    }

    [Fact]
    public async Task SettingsSave_AcceptsANewOriginalNameForTheSameTerm()
    {
        var store = NewStore();
        var controller = new PersonalGenreApiController(
            new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance));

        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = [new PersonalGenreTermEdit("rnb", OriginalName: "RnB")]
        }, default);

        Assert.IsType<OkObjectResult>(result);
        var saved = await store.GetSettingsAsync();
        Assert.Equal("RnB", Assert.Single(saved.TermEdits!).OriginalName);
    }

    private IConfiguration ConfigurationForThisStore()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            })
            .Build();
}
