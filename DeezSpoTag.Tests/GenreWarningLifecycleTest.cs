using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Runs the real loadAll → renderSettings sequence with the exact warning probe
/// response, so a successful load cannot silently clear a data-integrity warning.
/// </summary>
public sealed class GenreWarningLifecycleTest
{
    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static bool NodeIsAvailable()
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("node", "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            });
            return probe is not null && probe.WaitForExit(10000) && probe.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Harness(bool recovered, string assertions)
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var loadStart = script.IndexOf("    async function loadAll()", StringComparison.Ordinal);
        var loadEnd = script.IndexOf("    function bindMaintenance()", StringComparison.Ordinal);
        var settingsStart = script.IndexOf("    function renderSettings(", StringComparison.Ordinal);
        var settingsEnd = script.IndexOf("    async function loadCompositeProposals(", StringComparison.Ordinal);
        Assert.True(loadStart >= 0 && loadEnd > loadStart, "loadAll must stay findable.");
        Assert.True(settingsStart >= 0 && settingsEnd > settingsStart, "renderSettings must stay findable.");
        var loadAll = script[loadStart..loadEnd];
        var renderSettings = script[settingsStart..settingsEnd];

        return $$"""
            const assert = require('node:assert/strict');
            const apiBase = '/api/personal-genre';
            const state = { taxonomy: [] };
            const statuses = [];
            const setStatus = (text, kind = '') => statuses.push({ text, kind });
            const byId = () => null;
            const isVocabularyEditing = () => false;
            const taxonomyUrl = () => '/taxonomy';
            async function requestJson(url) {
                if (url.endsWith('/settings')) return {
                    dataIssues: ['block list'],
                    dataIssuesRecovered: {{(recovered ? "true" : "false")}},
                    genreTagBlockList: ['Keep']
                };
                return url === '/taxonomy' ? { taxa: [] } : [];
            }
            const renderTaxonomyLoading = () => {};
            const readRegionDirectory = () => {};
            const readBrowseContinents = () => {};
            const readCountryDirectory = () => {};
            async function loadCompositeProposals() {}
            const renderTaxonomy = () => {};
            const scheduleTaxonSelects = () => {};
            const renderDecisions = () => {};
            const ensureResearch = async () => {};
            async function ensureVocabularyOptions() {}

            {{loadAll}}

            {{renderSettings}}

            (async () => {
                await loadAll();
                {{assertions}}
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;
    }

    private static void Run(bool recovered, string assertions)
    {
        if (!NodeIsAvailable()) return;
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, UseShellExecute = false
        })!;
        process.StandardInput.Write(Harness(recovered, assertions));
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000), error);
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void WarningProbeSequenceKeepsTheWarningVisible()
    {
        Run(recovered: true, """
            assert.ok(statuses.length >= 2);
            assert.equal(statuses[0].text, 'Loading Personal Genre…');
            const final = statuses.at(-1);
            assert.match(final.text, /could not be read/);
            assert.equal(final.kind, 'error');
            assert.ok(!statuses.some(item => item.text === ''),
                'a successful load must not clear the warning');
            """);
    }

    [Fact]
    public void ColdStartWarningDoesNotClaimRecoveredPersonalValues()
    {
        Run(recovered: false, """
            const final = statuses.at(-1);
            assert.match(final.text, /defaults/);
            assert.doesNotMatch(final.text, /last known/i);
            assert.equal(final.kind, 'error');
            """);
    }
}
