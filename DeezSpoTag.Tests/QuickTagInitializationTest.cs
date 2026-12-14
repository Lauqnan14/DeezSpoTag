using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Regression coverage for the Tag Editor startup failure
/// "QUICKTAG_TAG_SOURCE_ACOUSTID_ENABLED is not defined": the storage-key constants are
/// declared with a <c>_KEY</c> suffix, and one call site read the bare name, throwing a
/// ReferenceError inside <c>loadTagSourceSettings()</c> and aborting initialization.
/// </summary>
public sealed class QuickTagInitializationTest
{
    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string ReadQuickTagJs() =>
        File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "quicktag.js"));

    [Fact]
    public void EveryQuickTagStorageKeyConstantUsedInQuickTagJsIsDeclared()
    {
        var script = ReadQuickTagJs();

        var declared = Regex.Matches(script, @"const\s+(QUICKTAG_[A-Z0-9_]+)\s*=")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(declared);

        var used = Regex.Matches(script, @"\bQUICKTAG_[A-Z0-9_]+\b")
            .Select(match => match.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var undeclared = used.Where(token => !declared.Contains(token)).ToList();
        Assert.True(
            undeclared.Count == 0,
            "quicktag.js uses undeclared storage-key constants (ReferenceError at startup): " +
            string.Join(", ", undeclared));
    }

    [Fact]
    public void LoadTagSourceSettings_InitializesAcoustIdAvailabilityFromStorage()
    {
        if (!NodeIsAvailable()) return;

        var script = ReadQuickTagJs();
        string Slice(string start, string end)
        {
            var from = script.IndexOf(start, StringComparison.Ordinal);
            var to = script.IndexOf(end, from, StringComparison.Ordinal);
            Assert.True(from >= 0 && to > from, "The AcoustID settings surface must stay findable: " + start);
            return script[from..to];
        }

        var keys = Slice(
            "    const QUICKTAG_TAG_SOURCE_PROVIDER_KEY",
            "    const DEFAULT_SEPARATORS");
        var providers = Slice(
            "    const TAG_SOURCE_PROVIDERS = {",
            "    const state = {");
        var load = Slice(
            "    function loadTagSourceSettings()",
            "\n    // AcoustID opt-in/out:");
        var apply = Slice(
            "    function applyTagSourceAcoustidAvailability()",
            "    function setTagSourceStatus(");

        var harness = """
            const assert = require('node:assert/strict');

            const storage = new Map();
            const localStorage = {
                getItem(key) { return storage.has(key) ? storage.get(key) : null; },
                setItem(key, value) { storage.set(key, String(value)); }
            };
            const state = { tagSourceProvider: 'spotify', tagSourceAcoustidEnabled: true };
            const dom = {
                tagSourceProvider: null,
                tagSourceAcoustidEnabled: { checked: false }
            };
            function clearTagSourceSearchState() {}

            """ + keys + """

            """ + providers + """

            """ + load + """

            """ + apply + """

            function resetScenario(entries) {
                storage.clear();
                for (const [key, value] of Object.entries(entries)) storage.set(key, value);
                state.tagSourceProvider = 'spotify';
                state.tagSourceAcoustidEnabled = true;
                dom.tagSourceProvider = {
                    value: '',
                    options: [
                        { value: 'acoustid', hidden: false, disabled: false },
                        { value: 'spotify', hidden: false, disabled: false }
                    ]
                };
                dom.tagSourceAcoustidEnabled.checked = false;
            }
            function acoustidOption() {
                return dom.tagSourceProvider.options.find(option => option.value === 'acoustid');
            }

            // Nothing stored yet: AcoustID defaults to enabled and visible.
            resetScenario({});
            loadTagSourceSettings();
            assert.equal(state.tagSourceAcoustidEnabled, true);
            assert.equal(state.tagSourceProvider, 'spotify');
            assert.equal(dom.tagSourceProvider.value, 'spotify');
            assert.equal(dom.tagSourceAcoustidEnabled.checked, true);
            assert.equal(acoustidOption().hidden, false);
            assert.equal(acoustidOption().disabled, false);

            // Stored opt-out with AcoustID selected: fall back to Spotify and hide the option.
            resetScenario({
                [QUICKTAG_TAG_SOURCE_PROVIDER_KEY]: 'acoustid',
                [QUICKTAG_TAG_SOURCE_ACOUSTID_ENABLED_KEY]: 'false'
            });
            loadTagSourceSettings();
            assert.equal(state.tagSourceAcoustidEnabled, false);
            assert.equal(state.tagSourceProvider, 'spotify');
            assert.equal(dom.tagSourceAcoustidEnabled.checked, false);
            assert.equal(acoustidOption().hidden, true);
            assert.equal(acoustidOption().disabled, true);

            // Stored opt-in with AcoustID selected: keep the provider, option stays visible.
            resetScenario({
                [QUICKTAG_TAG_SOURCE_PROVIDER_KEY]: 'acoustid',
                [QUICKTAG_TAG_SOURCE_ACOUSTID_ENABLED_KEY]: 'true'
            });
            loadTagSourceSettings();
            assert.equal(state.tagSourceAcoustidEnabled, true);
            assert.equal(state.tagSourceProvider, 'acoustid');
            assert.equal(dom.tagSourceProvider.value, 'acoustid');
            assert.equal(dom.tagSourceAcoustidEnabled.checked, true);
            assert.equal(acoustidOption().hidden, false);
            assert.equal(acoustidOption().disabled, false);
            """;

        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        process.StandardInput.Write(harness);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30000));
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.ExitCode == 0, error);
    }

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
}
