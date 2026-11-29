using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Executes the real saved-rule actions in the page script, binds the resulting
/// body to the real request model, calls the real controller/store and reopens
/// SQLite to prove the effective normalization changed.
/// </summary>
public sealed class GenreSavedRuleApiContractTest
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static bool NodeIsAvailable()
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("node", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            return probe is not null && probe.WaitForExit(10000) && probe.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Directory = System.IO.Directory.CreateTempSubdirectory("genre-ui-api-").FullName;

        public PersonalGenreStore Store()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(Directory, "library.db")
            }).Build();
            return new PersonalGenreStore(configuration);
        }

        public PersonalGenreApiController Controller(PersonalGenreStore store)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(Directory, "library.db")
            }).Build();
            var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            var service = new PersonalGenreService(store, repository, NullLogger<PersonalGenreService>.Instance);
            return new PersonalGenreApiController(service);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, true);
            }
        }
    }

    private static string Harness(string scenario, string revision, bool initiallyDisabled, bool failWithConflict)
        => $$"""
        const assert = require('node:assert/strict');
        const elements = new Map();
        const element = (id) => {
            const node = { id, innerHTML: '', dataset: {}, listeners: {}, value: '',
                addEventListener(event, handler) { this.listeners[event] = handler; },
                closest() { return null; } };
            elements.set(id, node);
            return node;
        };
        element('pgTaxonomyTable');
        element('pgCompositeReviewBody');
        element('pgTaxonomySearch');
        element('pgTaxonomyKindFilter');
        element('pgTaxonomyOriginFilter');
        element('pgRebuildButton');
        element('pgTaxonKind');
        const pageMode = { editing: true };
        elements.set('personalGenrePage', { classList: { contains: n => n === 'pg-editing' && pageMode.editing } });
        const byId = id => elements.get(id) || null;
        const document = { getElementById: byId, querySelectorAll: () => [] };

        const state = {
            taxonomy: [], region: 'global', country: '', compositeProposals: [], savedRuleEdit: null,
            settings: {
                revision: {{JsonSerializer.Serialize(revision)}},
                normalizeGenreTags: true,
                customGenreTagAliasRules: [{ alias: 'Custom Old', canonical: 'Custom New', enabled: {{(!initiallyDisabled).ToString().ToLowerInvariant()}} }],
                genreTagAliasRules: [{ alias: 'Custom Old', canonical: 'Custom New', enabled: {{(!initiallyDisabled).ToString().ToLowerInvariant()}} }],
                splitRules: [], consolidations: []
            }
        };
        const posts = [];
        const statuses = [];
        async function requestJson(url, options = {}) {
            if (options.method === 'POST' && url.endsWith('/settings')) {
                const body = JSON.parse(options.body);
                posts.push({ url, body });
                if ({{failWithConflict.ToString().ToLowerInvariant()}}) {
                    throw new Error('Personal Genre settings changed in another tab or host. Reload before saving.');
                }
                for (const key of Object.keys(body)) {
                    if (key !== 'expectedRevision') state.settings[key] = body[key];
                }
                state.settings.revision = 'next-revision';
                return state.settings;
            }
            return [];
        }
        async function saveSettings(payload) {
            state.settings = await requestJson('/api/personal-genre/settings', {
                method: 'POST', body: JSON.stringify(payload)
            });
            return state.settings;
        }
        async function reloadTaxonomy() {}
        async function loadCompositeProposals() {}
        const setStatus = (message, kind) => statuses.push({ message, kind });
        const spellKey = value => String(value || '').toLowerCase().replace(/[^0-9a-z]/g, '');
        const spellingKey = spellKey;
        const matchesRegion = () => true;
        const bindTokenAutocomplete = () => {};
        const syncParentFieldVisibility = () => {};
        const rebuildExistingResults = async () => {};
        function escapeHtml(value) { return String(value ?? '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;'); }
        const escapeAttribute = escapeHtml;

        {{File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).Substring(
            File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).IndexOf("    function originalNameForValue(", StringComparison.Ordinal),
            File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).IndexOf("    function readRegionDirectory(", StringComparison.Ordinal)
            - File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).IndexOf("    function originalNameForValue(", StringComparison.Ordinal))}}

        {{File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).Substring(
            File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).IndexOf("    function bindMaintenance()", StringComparison.Ordinal),
            File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).IndexOf("    /// Builds the settings payload this tab still owns.", StringComparison.Ordinal)
            - File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js")).IndexOf("    function bindMaintenance()", StringComparison.Ordinal))}}

        (async () => {
            bindMaintenance();
            renderCompositeReview();
            const html = byId('pgCompositeReviewBody').innerHTML;
            const table = byId('pgTaxonomyTable');
            const click = (attribute, datasetKey) => {
                const button = {
                    dataset: { [datasetKey]: 'alias:0' },
                    closest(selector) { return selector.includes(attribute) || selector === 'tr' ? this : null; },
                    querySelector(selector) {
                        const field = selector.match(/data-pg-saved-field="([^"]+)"/)[1];
                        const values = { alias: 'Custom Old', canonical: 'Custom Edited', enabled: true };
                        return { value: values[field] || '', checked: values[field] === true };
                    }
                };
                table.listeners.click({ target: button, preventDefault() {} });
            };
            switch ('{{scenario}}') {
                case 'disable':
                case 'enable': click('data-pg-saved-toggle', 'pgSavedToggle'); break;
                case 'delete': click('data-pg-saved-delete', 'pgSavedDelete'); break;
                case 'edit':
                    click('data-pg-saved-edit', 'pgSavedEdit');
                    renderCompositeReview();
                    assert.match(byId('pgCompositeReviewBody').innerHTML, /data-pg-saved-save="alias:0"/);
                    click('data-pg-saved-save', 'pgSavedSave');
                    break;
                case 'cancel':
                    click('data-pg-saved-edit', 'pgSavedEdit');
                    assert.deepEqual(state.savedRuleEdit, { kind: 'alias', index: 0 });
                    click('data-pg-saved-cancel', 'pgSavedCancel');
                    assert.equal(state.savedRuleEdit, null);
                    break;
                case 'conflict': click('data-pg-saved-toggle', 'pgSavedToggle'); break;
            }
            // Allow the async delegated handler to finish before reporting.
            await new Promise(resolve => setTimeout(resolve, 0));
            console.log(JSON.stringify({ posts, statuses, savedRuleEdit: state.savedRuleEdit }));
        })().catch(error => { console.error(error); process.exitCode = 1; });
        """;

    private static JsonElement RunNode(string scenario, string revision, bool disabled, bool conflict)
    {
        if (!NodeIsAvailable())
        {
            return JsonSerializer.SerializeToElement(new { posts = Array.Empty<object>(), statuses = Array.Empty<object>() });
        }
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        process.StandardInput.Write(Harness(scenario, revision, disabled, conflict));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000), error);
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    private static PersonalGenreSettingsRequest Bind(JsonElement post)
        => JsonSerializer.Deserialize<PersonalGenreSettingsRequest>(post.GetProperty("body").GetRawText(), WebJson)!;

    private static async Task<IReadOnlyList<string>> EffectiveAsync(PersonalGenreStore store, string value)
    {
        var settings = await store.GetSettingsAsync();
        var snapshot = GenreNormalizationSnapshot.Create(settings, PersonalGenreCatalog.Default);
        return GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            [value], snapshot.AliasMap, snapshot.Enabled, snapshot.BlockList,
            candidate => PersonalGenreCatalog.Default.TryMatch(candidate, out _),
            snapshot.SpellingConventions);
    }

    [Theory]
    [InlineData("disable", false, "Custom Old", false, "Custom Old")]
    [InlineData("enable", true, "Custom Old", true, "Custom New")]
    [InlineData("delete", false, "Custom Old", null, "Custom Old")]
    [InlineData("edit", false, "Custom Old", true, "Custom Edited")]
    public async Task RealUiActionsBindToTheApiAndChangeEffectiveNormalization(
        string scenario, bool initiallyDisabled, string initialCanonical,
        bool? expectedEnabled, string expectedOutput)
    {
        using var fixture = new Fixture();
        var store = fixture.Store();
        var controller = fixture.Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Custom Old", initialCanonical, !initiallyDisabled)]
        }, default);
        var revision = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await controller.GetSettings(default)).Value, WebJson)
            .GetProperty("revision").GetString()!;

        var output = RunNode(scenario, revision, initiallyDisabled, conflict: false);
        var post = Assert.Single(output.GetProperty("posts").EnumerateArray());
        Assert.Equal("/api/personal-genre/settings", post.GetProperty("url").GetString());

        var result = await controller.UpdateSettings(Bind(post), default);
        Assert.IsType<OkObjectResult>(result);

        var reopened = fixture.Store();
        Assert.Equal(new[] { expectedOutput }, await EffectiveAsync(reopened, "Custom Old"));
        var saved = await reopened.GetSettingsAsync();
        var rules = saved.GenreTagAliasRules ?? [];
        if (expectedEnabled is null)
        {
            Assert.DoesNotContain(rules, rule => string.Equals(rule.Alias, "Custom Old", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            var rule = Assert.Single(rules.Where(item => string.Equals(item.Alias, "Custom Old", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(expectedEnabled, rule.Enabled);
        }
    }

    [Fact]
    public void RealCancelButtonExitsEditingWithoutSaving()
    {
        if (!NodeIsAvailable()) return;
        var output = RunNode("cancel", "revision", false, false);
        Assert.Empty(output.GetProperty("posts").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, output.GetProperty("savedRuleEdit").ValueKind);
    }

    [Fact]
    public void RevisionConflictIsReportedAsErrorNotSuccess()
    {
        if (!NodeIsAvailable()) return;
        var output = RunNode("conflict", "revision", false, true);
        Assert.Single(output.GetProperty("posts").EnumerateArray());
        var statuses = output.GetProperty("statuses").EnumerateArray().ToArray();
        Assert.Contains(statuses, item =>
            item.GetProperty("kind").GetString() == "error"
            && (item.GetProperty("message").GetString() ?? string.Empty).Contains("changed in another tab", StringComparison.Ordinal));
        Assert.DoesNotContain(statuses, item => item.GetProperty("kind").GetString() == "success");
    }
}
