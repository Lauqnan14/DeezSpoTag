using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class GenreIntelligenceAutoTagTest
{
    [Theory]
    [InlineData("flac", false)]
    [InlineData("flac", true)]
    [InlineData("mp3", false)]
    [InlineData("mp3", true)]
    [InlineData("m4a", false)]
    [InlineData("m4a", true)]
    public void ProviderStylePathsRespectCapitalizationAndCustomTag(string extension, bool enabled)
    {
        var expectedStyle = enabled ? "Alternative CCM" : "alternative ccm";
        var expectedGenre = enabled ? "Album Rock" : "album rock";
        var suffix = "." + extension;
        var directory = Path.Combine(Path.GetTempPath(), "genre-cap-provider-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "test" + suffix);
        try
        {
            CreateSilentAudio(path);
            SetRawTag(path, extension, "PERSONAL_STYLE", ["my private style", "World"]);
            using var file = TagLib.File.Create(path);
            var config = JsonSerializer.Deserialize<LocalAutoTagRunner.AutoTagRunnerConfig>("""
                {"Tags":["genre","style"],"OverwriteTags":["genre","style"],"MergeGenres":true,
                 "StylesOptions":"customTag","StylesCustomTag":{"Id3":"PERSONAL_STYLE","Vorbis":"PERSONAL_STYLE","Mp4":"PERSONAL_STYLE"}}
                """)!;
            config.CapitalizeGenres = enabled;
            var track = new AutoTagTrack { Styles = ["alternative ccm", "r&b/swing"] };
            var normalization = GenreNormalizationSnapshot.Create(
                new PersonalGenreSettings(SplitRules: [new("r&b/swing", [], KeepCombined: true)]),
                PersonalGenreCatalog.Default);
            bool IsAtomic(string value) => normalization.AtomicKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(value));
            var customWrites = (System.Collections.IEnumerable)typeof(LocalAutoTagRunner)
                .GetMethod("BuildCustomTagWrites", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [track, config, "test", suffix, file,
                     normalization.AliasMap, normalization.BlockList, false,
                     (Func<string, bool>)IsAtomic])!;
            // Style has one authoritative writer (the main provider writer
            // exercised below); the later custom-tag pass must not recompute
            // or rewrite it.
            Assert.DoesNotContain(customWrites.Cast<object>(), item =>
                (string)item.GetType().GetProperty("TagKey")!.GetValue(item)! == "style");
            var values = new List<string> { "my private style", expectedStyle, "r&b/swing" };

            var execution = (LocalAutoTagRunner.TagWriteExecutionContext)Activator.CreateInstance(typeof(LocalAutoTagRunner.TagWriteExecutionContext))!;
            void Set(string name, object value) => execution.GetType().GetProperty(name)!.SetValue(execution, value);
            Set("FilePath", path); Set("SourceTrack", track);
            Set("CoreTrack", new DeezSpoTag.Core.Models.Track { Album = new DeezSpoTag.Core.Models.Album("Test Album") { Genre = ["album rock"] } });
            Set("EffectiveTagSettings", new DeezSpoTag.Core.Models.Settings.TagSettings { Genre = true });
            Set("Config", config); Set("Extension", suffix); Set("Separator", "; ");
            Set("EnabledTags", new HashSet<string> { "genre", "style" });
            Set("GenreAliasMap", normalization.AliasMap); Set("GenreBlockList", normalization.BlockList);
            Set("SplitCompositeGenres", false); Set("GenreIsAtomic", (Func<string, bool>)IsAtomic);
            Set("GenreSpellingConventions", Array.Empty<GenreSpellingConventionOption>());
            var writeContext = new LocalAutoTagRunner.TagWriteContext(file, suffix, config, "; ", "test", false,
                normalization.AliasMap, normalization.BlockList, false, new HashSet<SupportedTag>(), IsAtomic);
            typeof(LocalAutoTagRunner).GetMethod("ApplyGenreAndStyleTagWrites", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [file, writeContext, execution]);
            file.Save();
            using var verified = TagLib.File.Create(path);
            Assert.Equal(expectedGenre, Assert.Single(ReadGenres(verified, extension)));
            Assert.Equal(values, ReadRawTag(path, extension, "PERSONAL_STYLE"));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("flac", true)]
    [InlineData("flac", false)]
    [InlineData("mp3", true)]
    [InlineData("mp3", false)]
    [InlineData("m4a", true)]
    [InlineData("m4a", false)]
    public async Task FinalGenreIntelligenceHonoursCapitalizationAndIsIdempotent(string extension, bool enabled)
    {
        var expected = enabled ? "Alternative CCM" : "alternative ccm";
        var directory = Path.Combine(Path.GetTempPath(), "genre-cap-final-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "test." + extension);
        try
        {
            CreateSilentAudio(path);
            SetRawTag(path, extension, "PERSONAL_STYLE", ["alternative ccm"]);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db") }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            var outcome = await RunAutoTagAsync(services, path, directory, true, false, false, _ => { }, _ => { },
                 capitalizeGenres: enabled, styleField: "PERSONAL_STYLE");
            Assert.True(outcome.Success, outcome.Error);
            Assert.Equal(expected, Assert.Single(ReadRawTag(path, extension, "PERSONAL_STYLE")));
            var before = await File.ReadAllBytesAsync(path);
            var rerun = await RunAutoTagAsync(services, path, directory, true, false, false, _ => { }, _ => { },
                capitalizeGenres: enabled, styleField: "PERSONAL_STYLE");
            Assert.True(rerun.Success, rerun.Error);
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(10, true, true)]
    public async Task AutoTagResolutionUsesProfileSettingsInsteadOfSharedSettings(int maxGenres, bool preserve, bool parents)
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db") }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var shared = new PersonalGenreSettings(true, maxGenres == 1 ? 10 : 1, !preserve, !parents);
            await store.SaveSettingsAsync(shared);
            await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon("profile-parent-test", "Profile Parent Test",
                PersonalGenreTaxonKind.Style, ParentIds: ["hip-hop"]));
            using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            var snapshot = new GenreSemanticSnapshot([
                new GenreTagObservation("Rock", PersonalGenreTaxonKind.Genre, 0),
                new GenreTagObservation("Jazz", PersonalGenreTaxonKind.Genre, 1),
                new GenreTagObservation("My Personal Genre", PersonalGenreTaxonKind.Genre, 2),
                new GenreTagObservation("Profile Parent Test", PersonalGenreTaxonKind.Style, 3)
            ], DateTimeOffset.UtcNow);
            var result = await services.GetRequiredService<PersonalGenreService>().ResolveFileAsync(
                null, Path.Combine(directory, "track.flac"), snapshot, null,
                new DeezSpoTag.Core.Models.Settings.AutoTagGenreIntelligenceSettings {
                    Enabled = true, MaxGenres = maxGenres, PreserveUnmappedTags = preserve, IncludeParentGenres = parents
                }, CancellationToken.None);
            // Profile runtime choices win, while shared normalization preferences
            // and taxonomy edits are preserved from the store.
            Assert.True(result.Context.Settings.Enabled);
            Assert.Equal(maxGenres, result.Context.Settings.MaxGenres);
            Assert.Equal(preserve, result.Context.Settings.PreserveUnmappedTags);
            Assert.Equal(parents, result.Context.Settings.IncludeParentGenres);
            Assert.Equal(preserve, result.Result.Resolution.Preserved.Any(value => value.Value == "My Personal Genre"));
            // MaxGenres is a retired stored value. It does not drop Rock or Jazz.
            Assert.Contains("Rock", result.Result.Resolution.Genres);
            Assert.Contains("Jazz", result.Result.Resolution.Genres);
            Assert.Equal(parents, result.Result.Resolution.Classifications.Any(value => value.Status == "derived_parent"));
            var stored = await store.GetSettingsAsync();
            Assert.Equal(shared.MaxGenres, stored.MaxGenres);
            Assert.Equal(shared.PreserveUnmappedTags, stored.PreserveUnmappedTags);
            Assert.Equal(shared.IncludeParentGenres, stored.IncludeParentGenres);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void GenreTabUsesTheSameCardAndSectionHierarchyAsOtherAutoTagTabs()
    {
        var root = XDocument.Parse(LoadGenreMarkup()).Root!;

        Assert.Equal("personalGenrePage", root.Attribute("id")?.Value);
        Assert.DoesNotContain(root.Descendants(), node => HasClass(node, "playlist-settings-section"));
        // The tab follows the AutoTag card idiom, so it must not leak the
        // per-track page's "pg-" utility classes onto the card or section elements.
        // `pg-muted` is the one permitted helper class, and only as inline text.
        Assert.DoesNotContain(root.Descendants(), node =>
            (node.Attribute("class")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(value => value.StartsWith("pg-", StringComparison.Ordinal) && value != "pg-muted"));

        var cards = root.Elements("article").ToList();
        Assert.Equal(
            new[] { "Genre vocabulary", "Style Construction - Under Construction!!!", "Maintenance", "Help" },
            cards.Select(card => card.Element("div")?.Element("h5")?.Value.Trim()).ToArray());
        Assert.All(cards, card =>
        {
            Assert.True(HasClass(card, "card"));
            Assert.Contains(card.Elements("div"), node => HasClass(node, "card-header"));
            var body = Assert.Single(card.Elements("div"), node => HasClass(node, "card-body"));
            Assert.NotEmpty(body.Descendants().Where(node => HasClass(node, "download-section")));
        });
        Assert.True(HasClass(cards[1], "gi-under-construction"));

        var checkboxGroups = root.Descendants().Where(node => HasClass(node, "checkbox-group")).ToList();
        Assert.NotEmpty(checkboxGroups);
        Assert.All(checkboxGroups, checkbox =>
            Assert.Contains(checkbox.AncestorsAndSelf(), node => HasClass(node, "genre-intelligence-checkbox-grid")));

        var actionRows = root.Descendants().Where(node => HasClass(node, "autotag-actions")).ToList();
        Assert.NotEmpty(actionRows);
        Assert.All(actionRows, row => Assert.True(HasClass(row, "genre-intelligence-actions")));

        static bool HasClass(XElement element, string expected) =>
            (element.Attribute("class")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(expected);
    }

    /// <summary>
    /// The provider authority model and its vocabulary must not survive anywhere
    /// in the Genre Intelligence surface. The UI is where a user would otherwise
    /// still be told the stage votes on provider labels.
    /// </summary>
    [Fact]
    public void GenreManagementUiHasNoProviderAuthorityVocabulary()
    {
        var markup = LoadGenreMarkup();
        var script = File.ReadAllText(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/personal-genre.js"));

        foreach (var banned in new[]
        {
            "Authority Model", "authority", "Source</th>", "confidence",
            "provider fallback", "single_source", "agreement"
        })
        {
            Assert.DoesNotContain(banned, markup, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotMatch(@"item\.source(?![A-Za-z])", script);
        Assert.DoesNotContain("preserveProviderFallback", script, StringComparison.Ordinal);
        Assert.Contains("inputField", script, StringComparison.Ordinal);

        // The architecture the UI describes must be the file.
        Assert.Contains("audio files", markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Style Construction", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag Mappings", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("User Rules", markup, StringComparison.Ordinal);
    }

    /// <summary>
    /// The genre-normalization settings moved here from the general Settings page.
    /// There must be exactly one place to edit them, and it must be this one.
    /// </summary>
    [Fact]
    public void GenreNormalizationLivesOnlyInTheGenreIntelligenceTab()
    {
        var genreTab = LoadGenreMarkup();
        var settingsPage = File.ReadAllText(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/Views/Settings/Index.cshtml"));
        var settingsScript = Path.Combine(ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/settings.js");
        var settingsJs = File.Exists(settingsScript) ? File.ReadAllText(settingsScript) : string.Empty;

        // Normalization is no longer a separate card: original names and aliases
        // are always authoritative. The retired toggle survives only as a hidden,
        // disabled field and the blocked list is a read-only legacy view.
        Assert.Contains("id=\"pgNormalizeGenreTags\" type=\"checkbox\" checked=\"checked\" hidden=\"hidden\" disabled=\"disabled\"", genreTab);
        Assert.Contains("id=\"pgGenreBlockList\" rows=\"4\"", genreTab);
        Assert.Contains("form=\"pgTaxonForm\">Save update</button>", genreTab);
        Assert.Contains("id=\"pgVocabularyEdit\"", genreTab);
        Assert.DoesNotContain("id=\"pgAliasRulesBody\"", genreTab);
        Assert.DoesNotContain("id=\"pgSaveNormalization\"", genreTab);
        Assert.DoesNotContain("Genre Normalization", genreTab.Replace(
            "If you previously enabled automatic splitting in Genre Normalization, that setting still applies.", ""));
        Assert.Contains("Profile runtime settings", genreTab);
        Assert.Contains("Flag New tags", genreTab);

        // Absent from the general Settings page, markup and script alike.
        foreach (var gone in new[]
                 {
                     "genre-normalization-settings", "id=\"normalizeGenreTags\"",
                     "genreTagAliasRows", "genreTagBlockList", "addGenreTagAliasRule",
                     "renderGenreTagAliasRules", "collectGenreTagAliasRules",
                     "renderGenreTagBlockList", "collectGenreTagBlockList"
                 })
        {
            Assert.DoesNotContain(gone, settingsPage, StringComparison.Ordinal);
            Assert.DoesNotContain(gone, settingsJs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GenreManagementLoadsEvidenceEditorsWithAutoTagActions()
    {
        var scriptPath = Path.Combine(ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/personal-genre.js");
        var script = """
            const fs = require('fs'), vm = require('vm'), assert = require('assert');
            const nodes = new Map();
            const get = id => {
                if (!nodes.has(id)) nodes.set(id, {value:'', checked:false, innerHTML:'', textContent:'', listeners:{},
                    dataset:{}, querySelector(){return null;}, insertAdjacentHTML(){},
                    addEventListener(type, handler){this.listeners[type]=handler;}, classList:{toggle(){}, contains(){return false;}}});
                return nodes.get(id);
            };
            let start;
            const confirmations = [];
            const fixtures = {
                // The endpoint reports origin and editable separately. Every row can
                // update its Original name; only editable custom rows expose Delete.
                taxonomy: {taxa:[{id:'custom',name:'Custom & Genre',kind:'genre',parentIds:[],
                    aliases:[],builtIn:false,origin:'custom',editable:true}]},
                settings: {advancedCompositeNormalization:false},
                decisions: [
                    {id:1,sourceValue:'Raw & value',inputField:'Style',targetTaxonId:'custom',action:0,priority:100,enabled:true},
                    {id:2,sourceValue:'Migrated rule',inputField:null,targetTaxonId:null,action:2,priority:1000,enabled:true}
                ]
            };
            const context = {console,Headers,
                // The sandbox simulates a browser, and the page defers the taxon
                // select population until after the first paint via setTimeout.
                setTimeout,
                DeezSpoTag:{ui:{confirm:async(message, options)=>{confirmations.push({message,options}); return false;}}},
                document:{getElementById:get,querySelectorAll:()=>[],addEventListener:(_,fn)=>{start=fn;}},
                fetch:async url=>({ok:true,status:200,text:async()=>JSON.stringify(fixtures[url.split('?')[0].split('/').pop()])})};
            vm.runInNewContext(fs.readFileSync(process.argv[1],'utf8'), context);
            start();
            setImmediate(async()=>{
                // The load banner is intentionally silent; the status line is
                // reserved for errors and the result of an explicit action.
                assert.equal(get('pgStatus').textContent,'');
                for (const id of ['pgTaxonomyBody','pgDecisionsBody']) {
                    assert.match(get(id).innerHTML,/class="action-btn action-btn-sm/);
                    assert.match(get(id).innerHTML,/genre-intelligence-row-actions/);
                    assert.doesNotMatch(get(id).innerHTML,/pg-btn/);
                }
                assert.match(get('pgTaxonomyBody').innerHTML,/Custom &amp; Genre/);
                assert.match(get('pgTaxonomyBody').innerHTML,/genre-intelligence-badge/);
                assert.doesNotMatch(get('pgTaxonomyBody').innerHTML,/text-bg-secondary/);
                assert.match(get('pgDecisionsBody').innerHTML,/Raw &amp; value/);
                assert.match(get('pgDecisionsBody').innerHTML,/Use as target term/);
                assert.match(get('pgDecisionsBody').innerHTML,/Style/);
                assert.match(get('pgDecisionsBody').innerHTML,/1000/);
                assert.match(get('pgDecisionsBody').innerHTML,/Not used/);

                await get('pgTaxonomyTable').listeners.click({target:{closest(selector){
                    return selector === '[data-pg-delete-taxon]' ? {dataset:{pgDeleteTaxon:'custom'}} : null;
                }}});
                assert.equal(confirmations.length,1);
                assert.equal(confirmations[0].options.title,'Delete custom taxon?');
                assert.equal(confirmations[0].options.okText,'Delete');
            });
            """;
        var start = new ProcessStartInfo("node") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(script); start.ArgumentList.Add(scriptPath);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd(); process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void ProfileConfigBuilderRetainsGenreRuntimeSettings()
    {
        var profile = new DeezSpoTag.Core.Models.Settings.TaggingProfile
        {
            AutoTag = new DeezSpoTag.Core.Models.Settings.AutoTagSettings
            {
                Data = new Dictionary<string, JsonElement> { ["genreIntelligence"] = JsonSerializer.SerializeToElement(new { enabled = true, maxGenres = 2, writeContext = true }) }
            }
        };
        using var config = JsonDocument.Parse(new AutoTagConfigBuilder().BuildConfigJson(profile)!);
        var options = config.RootElement.GetProperty("genreIntelligence");
        Assert.True(options.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, options.GetProperty("maxGenres").GetInt32());
        Assert.True(options.GetProperty("writeContext").GetBoolean());
    }

    /// <summary>
    /// The end-to-end proof the phase requires: a real file is tagged, a real
    /// AutoTag run executes the terminal stage, and then the file is opened again
    /// from disk and every semantic field is read back and checked against what
    /// Genre Intelligence decided.
    ///
    /// The fixture deliberately mixes a canonical genre, a term that belongs in
    /// another dimension, an umbrella term that must become Context, and a purely
    /// personal value that must survive in the field it was read from. The
    /// provider stage is simulated by writing the file first, because AutoTag
    /// cannot call real metadata services from a test.
    /// </summary>
    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public async Task TerminalStageRewritesTheFileAndRereadConfirmsTheFinalSemanticState(string extension)
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-verify-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track." + extension);
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Title = "Original Title";
                file.Tag.Album = "Original Album";
                file.Tag.Performers = ["Original Artist"];
                file.Tag.Year = 1999;
                file.Tag.Comment = "Original Comment";
                // What the user had before AutoTag: a personal value the taxonomy
                // has never heard of, plus a term that will be replaced.
                // "Jazz" is a term the taxonomy knows, and the provider replaces
                // it; "My Personal Genre" is one it does not, and the provider
                // drops it. One is a correction, the other is a loss to prevent.
                file.Tag.Genres = ["My Personal Genre", "Jazz"];
                file.Save();
            }
                SetRawTag(path, extension, "STYLE", ["Southern Hip-Hop"]);

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                // The pre-AutoTag snapshot is the user's file as it stands now. It
                // is recorded before the run starts, exactly as a real run records
                // it before its first provider.
                await store.SaveSnapshotAsync(
                    "job",
                    path,
                    GenreSnapshotStage.PreAutoTag,
                    PersonalGenreService.ReadFileSnapshot(path),
                    null);

                // Now the provider pass. A test cannot reach real metadata
                // services, so its effect on the file is written directly: it
                // overwrites GENRE with its own opinion, dropping the personal
                // value, and leaves STYLE alone.
                using (var file = TagLib.File.Create(path))
                {
                    file.Tag.Genres = ["Hip-Hop", "Trap", "Afrosounds"];
                    file.Save();
                }

                var before = await RunTerminalStageAsync(services, path, directory, writeSubstyle: true, writeContext: true);

                // ── The decision record, read from the store ──
                Assert.Equal("Hip-Hop", before.Resolution.PrimaryGenre);
                // Trap is a Style and Afrosounds is Context, so neither is a Genre
                // even though the provider wrote both into GENRE.
                Assert.Equal(new[] { "Hip-Hop" }, before.Resolution.Genres);
                // "Southern Hip-Hop" was, until the researched master was adopted, a
                // value the 156-term taxonomy did not know, so it was preserved back
                // into STYLE untouched. The researched vocabulary contains it as a
                // Style, so it is now classified and written under its canonical
                // researched spelling. That is the improvement this change exists for,
                // so the old expectation is intentionally replaced.
                Assert.Equal("Trap", before.Resolution.Styles[0]);
                Assert.Contains("southern hip hop", before.Resolution.Styles);
                Assert.Contains("Afrosounds", before.Resolution.Contexts);
                // The provider overwrote GENRE and dropped "My Personal Genre", so
                // that value is gone from the post-AutoTag read. The run restores
                // it: uninterpretable, replaced by nothing, preservation on.
                var personal = Assert.Single(before.Resolution.Preserved, item => item.Value == "My Personal Genre");
                Assert.Equal(PersonalGenreTaxonKind.Genre, personal.InputField);
                Assert.Equal(GenreObservationOrigin.PreservedOriginal, personal.Origin);
                // Only the personal value is preserved now. A value the researched
                // vocabulary recognises is classified rather than left in place, so
                // the STYLE value must no longer appear as unmapped.
                Assert.DoesNotContain(before.Resolution.Preserved, item => item.Value == "Southern Hip-Hop");
                Assert.Contains(
                    before.Resolution.Decisions,
                    d => d.RawValue == "Southern Hip-Hop"
                         && d.Outcome == "canonical_match"
                         && d.CanonicalValue == "southern hip hop");

                // Every observation has an inspectable outcome.
                Assert.All(before.Resolution.Decisions, decision => Assert.False(string.IsNullOrWhiteSpace(decision.Outcome)));
                Assert.Contains(before.Resolution.Decisions, d => d.RawValue == "Trap" && d.Outcome == "canonical_match");
                Assert.Contains(before.Resolution.Decisions, d => d.RawValue == "My Personal Genre" && d.Outcome == "preserved_unmapped");
                Assert.Contains(before.Resolution.Decisions, d => d.RawValue == "Afrosounds" && d.Outcome == "context_only");

                // §25: both snapshots are retained and neither overwrote the
                // other. The pre-snapshot is the user's file before the provider
                // pass; the post-snapshot is what the provider left.
                Assert.NotNull(before.PreAutoTagSnapshot);
                Assert.NotNull(before.PostAutoTagSnapshot);
                Assert.Contains(before.PreAutoTagSnapshot!.Observations, o => o.RawValue == "My Personal Genre");
                Assert.Contains(before.PreAutoTagSnapshot!.Observations, o => o.RawValue == "Jazz");
                Assert.DoesNotContain(before.PreAutoTagSnapshot!.Observations, o => o.RawValue == "Hip-Hop");
                Assert.Contains(before.PostAutoTagSnapshot!.Observations, o => o.RawValue == "Hip-Hop");
                Assert.DoesNotContain(before.PostAutoTagSnapshot!.Observations, o => o.RawValue == "My Personal Genre");

                // ── The file, reopened from disk ──
                using (var verify = TagLib.File.Create(path))
                {
                    var genres = ReadGenres(verify, extension);
                    // §17: the personal value returns to GENRE, and §16: the
                    // provider's Genre mess is replaced, not appended to. "Trap"
                    // and "Afrosounds" are gone from GENRE because they were
                    // reclassified to other dimensions.
                    Assert.Equal(new[] { "Hip-Hop", "My Personal Genre" }, genres);
                    // Non-genre metadata is untouched.
                    Assert.Equal("Original Title", verify.Tag.Title);
                    Assert.Equal("Original Album", verify.Tag.Album);
                    Assert.Equal(new[] { "Original Artist" }, verify.Tag.Performers);
                    Assert.Equal(1999u, verify.Tag.Year);
                    Assert.Equal("Original Comment", verify.Tag.Comment);
                }

                // STYLE holds the classified Trap and the classified researched
                // Style. The shipped Original name stays lowercase in the
                // resolution, but the Capitalize genres run setting formats it
                // for display in the file.
                var styles = ReadRawTag(path, extension, "STYLE");
                Assert.Contains("Trap", styles);
                Assert.Contains("Southern Hip Hop", styles);
                // Afrosounds moved out of GENRE into its own dimension (§12).
                Assert.Contains("Afrosounds", ReadRawTag(path, extension, "CONTEXT"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// §15: a disabled dimension must not be written, and must not be reported as
    /// missing afterwards either.
    /// </summary>
    [Fact]
    public async Task DisabledDimensionsAreNeitherWrittenNorDemanded()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-disabled-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["Hip-Hop", "Afrosounds", "Zilizopendwa"];
                file.Save();
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                // Every optional dimension is off.
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: false, writeContext: false, writeScene: false);

                Assert.Contains("Afrosounds", result.Resolution.Contexts);
                Assert.Contains("Zilizopendwa", result.Resolution.Scenes);
                // The write succeeded even though those dimensions were not written,
                // which is the point: a disabled dimension is not a failed write.
                Assert.Equal("Hip-Hop", result.Resolution.PrimaryGenre);
                Assert.DoesNotContain("Afrosounds", ReadGenres(TagLib.File.Create(path), "flac"));
                Assert.Empty(ReadRawTag(path, "flac", "CONTEXT"));
                Assert.Empty(ReadRawTag(path, "flac", "SCENE"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// §18: a value present in both snapshots is written once, and the provider's
    /// superseded value is gone.
    /// </summary>
    [Fact]
    public async Task SupersededProviderValueIsReplacedRatherThanKept()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-dedupe-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            // Rap is a provider-era value the platform replaced; Hip-Hop is what
            // it replaced it with. Both existed in the pre-AutoTag snapshot.
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["Rap", "hip hop"];
                file.Save();
            }
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["Hip-Hop"];
                file.Save();
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                var result = await RunTerminalStageAsync(services, path, directory, writeSubstyle: false, writeContext: false);

                // "Rap" is a built-in term the platform deliberately replaced, so
                // it is not resurrected. "hip hop" is an alias of Hip-Hop, and it
                // was also replaced, so it is not written a second time.
                var genres = ReadGenres(TagLib.File.Create(path), "flac");
                Assert.Equal(new[] { "Hip-Hop" }, genres);
                Assert.DoesNotContain("Rap", genres);
                Assert.DoesNotContain("hip hop", genres);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// §3: with Genre Intelligence disabled the run must behave exactly as it does
    /// without it — no snapshot, no resolution, no rewrite, so the provider's own
    /// Genre value is left alone.
    /// </summary>
    [Fact]
    public async Task DisabledGenreIntelligenceLeavesTheFileUntouched()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-optin-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["Afrosounds", "Pop"];
                file.Save();
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                var statuses = new List<TaggingStatusWrap>();
                var logs = new List<string>();
                var result = await RunAutoTagAsync(
                    services, path, directory, enabled: false, writeSubstyle: false, writeContext: false,
                    statuses.Add, logs.Add);
                Assert.True(result.Success, result.Error);

                Assert.DoesNotContain(statuses, status => status.Platform == "genre-intelligence");
                Assert.Null(await store.GetSnapshotAsync("job", path, GenreSnapshotStage.PreAutoTag));
                using (var verify = TagLib.File.Create(path))
                {
                    Assert.Equal(new[] { "Afrosounds", "Pop" }, ReadGenres(verify, "flac"));
                }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>Runs the real AutoTag pipeline and returns the stored resolution.</summary>
    private static async Task<PersonalGenreTrackResult> RunTerminalStageAsync(
        IServiceProvider services,
        string path,
        string directory,
        bool writeSubstyle,
        bool writeContext,
        bool writeScene = true)
    {
        PersonalGenreTrackResult? stored = null;
        var logs = new List<string>();
        var result = await RunAutoTagAsync(
            services, path, directory, enabled: true, writeSubstyle, writeContext,
            _ => { },
            logs.Add,
            trackId => stored = trackId,
            writeScene);
        Assert.True(result.Success, result.Error);
        return stored ?? throw new InvalidOperationException(
            "Genre Intelligence stored no result. Logs: " + string.Join(" | ", logs));
    }

    private static async Task<(bool Success, string? Error)> RunAutoTagAsync(
        IServiceProvider services,
        string path,
        string directory,
        bool enabled,
        bool writeSubstyle,
        bool writeContext,
        Action<TaggingStatusWrap> onStatus,
        Action<string> onLog,
        Action<PersonalGenreTrackResult>? capture = null,
        bool writeScene = true,
        bool capitalizeGenres = true,
        string? styleField = null)
    {
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        void Set(string name, object value) => collaborators.GetType().GetProperty(name)!.SetValue(collaborators, value);
        Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
        Set("ServiceScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
        Set("ShazamRecognitionService", new ShazamRecognitionService(null!, null!, NullLogger<ShazamRecognitionService>.Instance));
        var runner = new LocalAutoTagRunner(collaborators);

        var configPath = Path.Combine(directory, "config.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            platforms = Array.Empty<string>(),
            tags = new[] { "genre", "style" },
            targetFiles = new[] { path },
            capitalizeGenres,
            stylesCustomTag = styleField is null ? null : new { id3 = styleField, vorbis = styleField, mp4 = styleField },
            enableShazam = false,
            parseFilename = false,
            genreIntelligence = new
            {
                enabled,
                writeSubstyle,
                writeContext,
                writeScene
            }
        }));

        var outcome = await runner.RunAsync(
            new AutoTagRunRequest("job", directory, configPath, onStatus, onLog,
                (_, _) => Task.CompletedTask, null),
            CancellationToken.None);

        if (capture is not null)
        {
            var store = services.GetRequiredService<PersonalGenreStore>();
            var record = await store.GetLatestAutoTagResultAsync(0, path);
            if (record is not null)
            {
                capture(record);
            }
        }

        return (outcome.Success, outcome.Error);
    }

    /// <summary>
    /// Writes a raw semantic tag using the application's own writer, so the test
    /// fixture is encoded exactly as a real run would encode it.
    /// </summary>
    private static void SetRawTag(string path, string extension, string name, string[] values)
    {
        _ = extension;
        var setter = typeof(LocalAutoTagRunner)
            .GetMethod("SetSemanticRawTagForTest", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(setter);
        setter!.Invoke(null, [path, name, values]);
    }

    /// <summary>
    /// Reads a raw semantic tag the way the application reads it.
    ///
    /// An MP3 stores a multi-value frame as one separator-joined string, so the
    /// raw read is split exactly as the production reader splits it. Asserting
    /// against the unsplit value would test the container's storage quirk rather
    /// than the tag's content.
    /// </summary>
    private static IReadOnlyList<string> ReadRawTag(string path, string extension, string name)
    {
        using var file = TagLib.File.Create(path);
        var read = typeof(LocalAutoTagRunner).GetMethod("ReadRawTagValues", BindingFlags.NonPublic | BindingFlags.Static)!;
        var raw = (List<string>)read.Invoke(null, [file, "." + extension, name])!;
        return raw
            .SelectMany(value => GenreSemanticTagIo.SplitComposite(value, "." + extension))
            .ToList();
    }

    /// <summary>
    /// §12: the input field is not the output classification. A value the user
    /// placed in GENRE that the taxonomy calls a Style must be written to STYLE,
    /// and the reverse must also work.
    /// </summary>
    [Theory]
    [InlineData("Trap", PersonalGenreTaxonKind.Genre, "STYLE")]
    [InlineData("Bongo Flava", PersonalGenreTaxonKind.Style, "GENRE")]
    public async Task ValueMovesBetweenFieldsWhenTheTaxonomySaysSo(string value, PersonalGenreTaxonKind inputField, string expectedTarget)
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-move-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            if (inputField == PersonalGenreTaxonKind.Genre)
            {
                using var file = TagLib.File.Create(path);
                file.Tag.Genres = [value];
                file.Save();
            }
            else
            {
                SetRawTag(path, "flac", "STYLE", [value]);
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: true, writeContext: true);

                // The decision names the field it was read from, so the move is
                // visible rather than implied.
                var decision = Assert.Single(result.Resolution.Decisions, d => d.RawValue == value);
                Assert.Equal(inputField, decision.InputField);

                var written = expectedTarget == "GENRE"
                    ? ReadGenres(TagLib.File.Create(path), "flac")
                    : ReadRawTag(path, "flac", "STYLE");
                Assert.Contains(value, written);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// §26: a personal alias and an explicit rule must each be recognisable in the
    /// decision trail, and the display spelling must be the term's own.
    /// </summary>
    [Fact]
    public async Task AliasAndRuleAreVisibleInTheDecisionTrailAndUseTheDisplaySpelling()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-alias-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["R and B", "Sunday Chill"];
                file.Save();
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            // "Sunday Chill" is an alias of a term the user defines.
            await store.UpsertCustomTaxonAsync(
                new PersonalGenreTaxon("sunday-chill", "Sunday Chill", PersonalGenreTaxonKind.Style));
            await store.UpsertRuleAsync(new PersonalGenreRule(0, "Sunday Chill", "worship", Priority: 10));

            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: true, writeContext: true);

                // "R and B" is normalized to the term's Original name before
                // matching, so the decision trail records a canonical match while
                // retaining the file's original spelling.
                var alias = Assert.Single(result.Resolution.Decisions, d => d.RawValue == "R and B");
                Assert.Equal("canonical_match", alias.Outcome);
                Assert.Equal("rnb", alias.TaxonId);
                Assert.False(string.IsNullOrWhiteSpace(alias.Reason));
                Assert.Equal("R&B", alias.NormalizedValue);
                Assert.Contains("R&B", result.Resolution.Genres);
                Assert.DoesNotContain("R and B", result.Resolution.Genres);

                // The rule outranks the custom term and is named.
                var ruled = Assert.Single(result.Resolution.Decisions, d => d.RawValue == "Sunday Chill");
                Assert.Equal("rule_applied", ruled.Outcome);
                Assert.Equal("worship", ruled.TaxonId);
                Assert.Contains("1", result.Resolution.AppliedRuleIds);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// R&amp;B-family spellings are autodetected from an existing file tag and written
    /// back in the taxon's canonical Original name. No manual rule is involved: the
    /// shipped vocabulary itself supplies the identity and the spelling.
    /// </summary>
    [Theory]
    [InlineData("R And B", "rnb", "R&B")]
    [InlineData("Rhythm And Blues", "rnb", "R&B")]
    [InlineData("Alternative RnB", "alt-rnb", "Alternative R&B")]
    [InlineData("Alternative Rnb", "alt-rnb", "Alternative R&B")]
    [InlineData("RnB/Swing", "rnb-swing", "R&B/Swing")]
    public async Task RBVariantsAreAutodetectedAndWrittenCanonically(
        string value, string taxonId, string canonical)
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-rnb-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = [value];
                file.Save();
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: true, writeContext: true);

                var decision = Assert.Single(result.Resolution.Decisions, d => d.RawValue == value);
                Assert.Equal("canonical_match", decision.Outcome);
                Assert.Equal(taxonId, decision.TaxonId);
                Assert.Equal(canonical, decision.NormalizedValue);

                var resolved = result.Resolution.Genres.Concat(result.Resolution.Styles).ToList();
                Assert.Contains(canonical, resolved);
                Assert.DoesNotContain(value, resolved);

                var written = ReadGenres(TagLib.File.Create(path), "flac")
                    .Concat(ReadRawTag(path, "flac", "STYLE"))
                    .ToList();
                Assert.Contains(canonical, written);
                Assert.DoesNotContain(value, written);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>§29: nothing to classify is a valid outcome, and nothing is invented.</summary>
    [Fact]
    public async Task NoCanonicalGenreIsNotAnErrorAndInventsNothing()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-empty-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path)) { file.Tag.Genres = ["Afrosounds"]; file.Save(); }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: true, writeContext: true);

                Assert.Null(result.Resolution.PrimaryGenre);
                Assert.Empty(result.Resolution.Genres);
                Assert.Contains("Afrosounds", result.Resolution.Contexts);
                // Afrosounds is Context. The enabled Genre field is cleared, and
                // the value is written to CONTEXT. Leaving it in GENRE would keep
                // a classification in the wrong field.
                using var file = TagLib.File.Create(path);
                Assert.Empty(ReadGenres(file, "flac"));
                Assert.Contains("Afrosounds", ReadRawTag(path, "flac", "CONTEXT"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// §31: a run that pauses before the terminal stage and resumes must produce
    /// the same result as one that never paused, because the pre-AutoTag snapshot
    /// is durable.
    /// </summary>
    [Fact]
    public async Task ResumeAfterAPauseProducesTheSameResult()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-resume-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var build = async (string suffix) =>
            {
                var path = Path.Combine(directory, "track" + suffix + ".flac");
                CreateSilentAudio(path);
                using (var file = TagLib.File.Create(path))
                {
                    file.Tag.Genres = ["My Personal Genre", "Jazz"];
                    file.Save();
                }
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, suffix + ".db")
                }).Build();
                await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                var store = new PersonalGenreStore(configuration);
                var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                    .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                // The provider pass, then the terminal stage.
                using (var file = TagLib.File.Create(path))
                {
                    file.Tag.Genres = ["Hip-Hop"];
                    file.Save();
                }
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: true, writeContext: true);
                return (Genres: ReadGenres(TagLib.File.Create(path), "flac"), Result: result, Store: store, Services: services);
            };

            var uninterrupted = await build("-a");
            // The resumed run starts from the same durable snapshot; the only
            // difference is that the job id is reused, as a real resume does.
            var resumed = await build("-b");

            Assert.Equal(uninterrupted.Genres, resumed.Genres);
            Assert.Equal(uninterrupted.Result.Resolution.PrimaryGenre, resumed.Result.Resolution.PrimaryGenre);
            Assert.Equal(
                uninterrupted.Result.Resolution.Preserved.Select(item => item.Value),
                resumed.Result.Resolution.Preserved.Select(item => item.Value));
            // The snapshot survived: it is still readable after the run.
            Assert.NotNull(await resumed.Store.GetSnapshotAsync(
                "job",
                Path.Combine(directory, "track-b.flac"),
                GenreSnapshotStage.PreAutoTag));

            uninterrupted.Services.Dispose();
            resumed.Services.Dispose();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("flac", true, "HipHop", "TRAP")]
    [InlineData("mp3", true, "HipHop", "TRAP")]
    [InlineData("m4a", true, "HipHop", "TRAP")]
    [InlineData("flac", false, "HipHop", "TRAP")]
    public async Task TerminalWriteHonorsOriginalNameForRecognizedTerms(
        string extension, bool normalize, string expectedGenre, string expectedStyle)
    {
        var directory = Directory.CreateTempSubdirectory("genre-preferred-spelling-").FullName;
        try
        {
            var path = Path.Join(directory, "track." + extension);
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["Hip-Hop"];
                file.Save();
            }
            LocalAutoTagRunner.SetSemanticRawTagForTest(path, "STYLE", ["Trap"]);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Join(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            await store.SaveSettingsAsync(new PersonalGenreSettings(
                Enabled: true, NormalizeGenreTags: normalize,
                TermEdits:
                [
                    new("hip-hop", OriginalName: "HipHop"),
                    new("trap", OriginalName: "TRAP")
                ],
                GenreTagBlockList: []));
            using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>()
                .AddSingleton<GenreNormalizationProvider>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            await store.SaveSnapshotAsync("job", path, GenreSnapshotStage.PreAutoTag,
                PersonalGenreService.ReadFileSnapshot(path), null);
            var result = await RunTerminalStageAsync(services, path, directory, false, false);
            using var verify = TagLib.File.Create(path);
            Assert.Equal(expectedGenre, Assert.Single(ReadGenres(verify, extension)));
            Assert.Equal(expectedStyle, Assert.Single(LocalAutoTagRunner.ReadRawTagValues(verify, "." + extension, "STYLE")));
            Assert.Contains(result.Resolution.Classifications, item => item.TaxonId == "hip-hop");
            Assert.Contains(result.Resolution.Classifications, item => item.TaxonId == "trap");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// The terminal stage preprocesses through the shared Genre Normalization
    /// authority, so a term's Original name is applied to the file's values
    /// before classification sees them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This test previously asserted the opposite and was named
    /// <c>TerminalWriteIsNotAlteredByTheNormalizationSettings</c>. Its old
    /// expectation was that the terminal write is constructed with an empty alias
    /// map and block list so the user's preferences could never touch its output,
    /// and that a stored alias of Hip-Hop to something else entirely would leave
    /// the file holding Hip-Hop.
    /// </para>
    /// <para>
    /// That behaviour was declared incorrect: Genre Intelligence must preprocess
    /// through the same authority AutoTag, QuickTag and the downloads use, and a
    /// second rule set could disagree with the user's own configuration. The new
    /// expectation is that the preference is honoured, the resulting value is
    /// classified on its merits, and a value the taxonomy does not know is still
    /// preserved rather than deleted.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task TerminalWritePreprocessesThroughTheSharedNormalizationAuthority()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-nofight-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path)) { file.Tag.Genres = ["Hip-Hop"]; file.Save(); }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            // The user's Original name preference, plus a block list that does not
            // touch this value, so the vocabulary spelling is the only change.
            await store.SaveSettingsAsync(new PersonalGenreSettings(
                Enabled: true,
                NormalizeGenreTags: true,
                TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "Something Else Entirely")],
                GenreTagBlockList: ["Afrosounds"]));

            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>()
                .AddSingleton<DeezSpoTag.Services.Genre.GenreNormalizationProvider>()
                .AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: false, writeContext: false);

                // The saved Original name was applied before classification. The
                // taxonomy still resolves the new spelling to the same identity.
                using var verify = TagLib.File.Create(path);
                var genres = ReadGenres(verify, "flac");
                Assert.Contains("Something Else Entirely", genres);
                Assert.DoesNotContain("Hip-Hop", genres);

                // The decision trail records both the file's spelling and the
                // normalized one, so the change is inspectable rather than silent.
                var decision = Assert.Single(
                    result.Resolution.Decisions.Where(item => item.RawValue == "Hip-Hop"));
                Assert.Equal("Something Else Entirely", decision.NormalizedValue);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// The terminal stage removes a blocked value and preserves a personal one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This test previously asserted the opposite. Its old expectation was that
    /// "Worldwide" survives the terminal stage because the block list is applied
    /// only where a provider writes genres, and that both file values are therefore
    /// preserved unrecognised. Its comment said the terminal classifier has no
    /// provider value to strip.
    /// </para>
    /// <para>
    /// That was declared incorrect: a value the user's block list forbids must not
    /// survive merely because the stage that would have removed it is the terminal
    /// one. The new expectation is that the blocked value is removed and reported
    /// as such, while a value the user wrote themselves is still preserved, because
    /// unknown is not the same as forbidden.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ABlockedValueIsRemovedAndAPersonalValueIsPreserved()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-blocked-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path)) { file.Tag.Genres = ["Worldwide", "My Personal Genre"]; file.Save(); }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            await store.SaveSettingsAsync(new PersonalGenreSettings(
                Enabled: true, NormalizeGenreTags: true, GenreTagBlockList: ["other", "others", "Worldwide"]));

            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>()
                .AddSingleton<DeezSpoTag.Services.Genre.GenreNormalizationProvider>()
                .AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                await store.SaveSnapshotAsync(
                    "job", path, GenreSnapshotStage.PreAutoTag, PersonalGenreService.ReadFileSnapshot(path), null);
                var result = await RunTerminalStageAsync(
                    services, path, directory, writeSubstyle: false, writeContext: false);

                // "My Personal Genre" is unknown to the taxonomy, so it is preserved
                // rather than classified or deleted. Unknown is not forbidden: the
                // user's own tagging has to survive the stage that cleans up.
                var preserved = result.Resolution.Preserved.ToList();
                var preservedValue = Assert.Single(preserved);
                Assert.Equal("My Personal Genre", preservedValue.Value);
                using var verify = TagLib.File.Create(path);
                var genres = ReadGenres(verify, "flac");
                Assert.Contains("My Personal Genre", genres);

                // "Worldwide" is on the saved block list, so the shared authority
                // removes it before classification. It must not reach the file, and
                // it must not be resurrected by carry-forward either, which is why
                // the pre-AutoTag snapshot holding the same value does not bring it
                // back.
                Assert.DoesNotContain("Worldwide", genres);
                var blocked = Assert.Single(
                    result.Resolution.Decisions.Where(item => item.Outcome == "blocked"));
                Assert.Equal("Worldwide", blocked.RawValue);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealTerminalPassReadsTheFileItJustWroteAndPreservesPersonalTags(bool batched)
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-run-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            CreateSilentAudio(path);
            // A personal tag the taxonomy has never heard of, plus one it knows.
            // The unknown one must survive the whole run.
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Title = "Original Title";
                file.Tag.Performers = ["Artist"];
                file.Tag.Album = "Album";
                file.Tag.Genres = ["My Personal Genre", "Pop"];
                file.Save();
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
                void Set(string name, object value) => collaborators.GetType().GetProperty(name)!.SetValue(collaborators, value);
                Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
                Set("ServiceScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
                Set("ShazamRecognitionService", new ShazamRecognitionService(null!, null!, NullLogger<ShazamRecognitionService>.Instance));
                var runner = new LocalAutoTagRunner(collaborators);
                var configPath = Path.Combine(directory, "config.json");
                await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
                {
                    platforms = Array.Empty<string>(),
                    tags = new[] { "genre" },
                    targetFiles = new[] { path },
                    enableShazam = false,
                    parseFilename = false,
                    libraryWideEnhancementBatchSize = batched ? 1 : 0,
                    genreIntelligence = new { enabled = true }
                }));

                var statuses = new List<TaggingStatusWrap>(); var logs = new List<string>(); var batches = 0;
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, logs.Add,
                        (_, _) => { batches++; return Task.CompletedTask; }, new AutoTagResumeCursor(0, 0, 1, 1)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);
                Assert.Contains(statuses, status => status.Platform == "genre-intelligence");

                if (batched)
                {
                    Assert.Equal(1, batches);
                }

                // Pop is canonical; the personal value is kept in the field it was
                // read from rather than deleted.
                using var tagged = TagLib.File.Create(path);
                Assert.Contains("Pop", tagged.Tag.Genres);
                Assert.Contains("My Personal Genre", tagged.Tag.Genres);
                Assert.Equal("Original Title", tagged.Tag.Title);

                // The observed snapshot is recorded before the rewrite.
                var record = await store.GetLatestAutoTagResultAsync(0, path);
                Assert.NotNull(record);
                Assert.Equal("My Personal Genre", record!.Resolution.Preserved.Single().Value);
                Assert.Equal(PersonalGenreTaxonKind.Genre, record.Resolution.Preserved.Single().InputField);
                var observed = record.Resolution.Observations;
                Assert.Contains(observed, item => item.RawValue == "My Personal Genre" && item.InputField == PersonalGenreTaxonKind.Genre);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Builds the real runner over a real (temporary) library database, with the
    /// SoundCloud matcher stubbed at its client seam so a provider pass writes
    /// <paramref name="providerGenre"/> offline through the real writer.
    /// </summary>
    private static (IConfiguration Configuration, PersonalGenreStore Store, ServiceProvider Services, LocalAutoTagRunner Runner)
        BuildCheckpointHarness(string directory, string providerGenre)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
        }).Build();
        var store = new PersonalGenreStore(configuration);
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
            .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        void Set(string name, object value) => collaborators.GetType().GetProperty(name)!.SetValue(collaborators, value);
        Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
        Set("ServiceScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
        Set("ShazamRecognitionService", new ShazamRecognitionService(null!, null!, NullLogger<ShazamRecognitionService>.Instance));
        Set("SoundcloudMatcher", new SoundcloudMatcher(new CheckpointSoundCloudClient(providerGenre), NullLogger<SoundcloudMatcher>.Instance));
        return (configuration, store, services, new LocalAutoTagRunner(collaborators));
    }

    private static async Task<string> WriteCheckpointRunConfigAsync(
        string directory, string path, string[] platforms, bool batched, bool genreIntelligenceEnabled = true)
    {
        var configPath = Path.Combine(directory, "checkpoint-config.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            platforms,
            tags = new[] { "genre" },
            overwrite = true,
            overwriteTags = new[] { "genre" },
            mergeGenres = false,
            targetFiles = new[] { path },
            enableShazam = false,
            parseFilename = false,
            libraryWideEnhancementBatchSize = batched ? 1 : 0,
            genreIntelligence = new { enabled = genreIntelligenceEnabled }
        }));
        return configPath;
    }

    private static void SeedCheckpointFile(string path)
    {
        CreateSilentAudio(path);
        using var file = TagLib.File.Create(path);
        file.Tag.Title = "Example";
        file.Tag.Performers = ["Example Artist"];
        file.Tag.Album = "Album";
        file.Tag.Genres = ["My Personal Genre", "Pop"];
        file.Save();
    }

    /// <summary>
    /// Takes a real SQLite write lock on the library database (BEGIN IMMEDIATE
    /// plus a write), so snapshot persistence genuinely contends.
    /// </summary>
    private static async Task<SqliteConnection> BeginLibraryWriteLockAsync(string directory)
    {
        var connection = new SqliteConnection("Data Source=" + Path.Combine(directory, "library.db"));
        await connection.OpenAsync();
        await using (var begin = new SqliteCommand("BEGIN IMMEDIATE;", connection))
        {
            await begin.ExecuteNonQueryAsync();
        }
        await using (var write = new SqliteCommand(
                         "UPDATE personal_genre_settings SET updated_at_utc = updated_at_utc WHERE id = 1;", connection))
        {
            await write.ExecuteNonQueryAsync();
        }
        return connection;
    }

    private static async Task ReleaseLibraryWriteLockAsync(SqliteConnection connection)
    {
        try
        {
            await using var commit = new SqliteCommand("COMMIT;", connection);
            await commit.ExecuteNonQueryAsync();
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// Takes a real SQLite EXCLUSIVE lock: even readers contend, so a terminal
    /// Genre Intelligence database operation genuinely cannot proceed.
    /// </summary>
    private static async Task<SqliteConnection> BeginLibraryExclusiveLockAsync(string directory)
    {
        var connection = new SqliteConnection("Data Source=" + Path.Combine(directory, "library.db"));
        await connection.OpenAsync();
        await using (var begin = new SqliteCommand("BEGIN EXCLUSIVE;", connection))
        {
            await begin.ExecuteNonQueryAsync();
        }
        await using (var write = new SqliteCommand(
                         "UPDATE personal_genre_settings SET updated_at_utc = updated_at_utc WHERE id = 1;", connection))
        {
            await write.ExecuteNonQueryAsync();
        }
        return connection;
    }

    /// <summary>
    /// Seeds a legacy snapshot-failure marker row exactly as an older build
    /// would have left it. The corrected boundary must ignore such rows for
    /// provider purposes entirely.
    /// </summary>
    private static async Task InsertLegacySnapshotMarkerAsync(string directory, string jobId, string path, string status)
    {
        await using var connection = new SqliteConnection("Data Source=" + Path.Combine(directory, "library.db"));
        await connection.OpenAsync();
        await using var command = new SqliteCommand(
            "INSERT INTO personal_genre_autotag (job_id, file_path, evidence_json, write_status) VALUES (@job, @path, '[]', @status) ON CONFLICT(job_id, file_path) DO UPDATE SET write_status = @status;",
            connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", path);
        command.Parameters.AddWithValue("status", status);
        await command.ExecuteNonQueryAsync();
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenreIntelligenceRecoversWhenLockReleasesWithinWindow(bool batched)
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-lock-releases-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var previousWindow = LocalAutoTagRunner.GenreIntelligenceRetryWindow;
        SqliteConnection? writeLock = null;
        try
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = TimeSpan.FromSeconds(10);
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);
            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            await new LibraryDbService(
                services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            // Materialise the genre schema (and its settings row) before locking.
            _ = await store.GetSettingsAsync();
            var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["soundcloud"], batched);

            var statuses = new List<TaggingStatusWrap>();
            var batches = 0;
            writeLock = await BeginLibraryWriteLockAsync(directory);
            var run = runner.RunAsync(
                new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                    (_, _) => { batches++; return Task.CompletedTask; }, null),
                CancellationToken.None);
            // Hold the write lock well into the run. Providers do not touch
            // the Genre Intelligence database at entry, so the provider has
            // already written while the lock is still held.
            await Task.Delay(1500);
            using (var duringLock = TagLib.File.Create(path))
            {
                Assert.Equal(new[] { "Pop" }, duringLock.Tag.Genres);
            }

            await ReleaseLibraryWriteLockAsync(writeLock);
            writeLock = null;
            var result = await run;
            Assert.True(result.Success, result.Error);
            if (batched)
            {
                Assert.Equal(1, batches);
            }

            // No error was reported for the file at any platform.
            Assert.DoesNotContain(statuses, status => status.Status?.Status == "error");

            // The provider wrote, and the terminal stage cleaned up exactly
            // once from the tags the provider left, while the user's own
            // personal value — observed in memory before the provider write
            // in this same run — came back.
            using (var tagged = TagLib.File.Create(path))
            {
                Assert.Contains("Pop", tagged.Tag.Genres);
                Assert.Contains("My Personal Genre", tagged.Tag.Genres);
            }

            var terminal = Assert.Single(statuses, status =>
                status.Platform == "genre-intelligence" && status.Status?.Status == "tagged");
            Assert.Equal("genre_intelligence_written", terminal.Status!.Outcome);

            // History is retained where it belongs: the post-AutoTag snapshot
            // of what the provider left, readable after reopening the store.
            var post = await store.GetSnapshotAsync("job", path, GenreSnapshotStage.PostAutoTag);
            Assert.Contains(post!.Observations, item => item.RawValue == "Pop");
            Assert.DoesNotContain(post.Observations, item => item.RawValue == "My Personal Genre");

            services.Dispose();
            var (_, reopenedStore, reopenedServices, _) = BuildCheckpointHarness(directory, "Pop");
            using (reopenedServices)
            {
                var reopenedPost = await reopenedStore.GetSnapshotAsync("job", path, GenreSnapshotStage.PostAutoTag);
                Assert.Equal(post.Observations.Select(item => item.RawValue),
                    reopenedPost!.Observations.Select(item => item.RawValue));
            }
        }
        finally
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = previousWindow;
            if (writeLock is not null)
            {
                await ReleaseLibraryWriteLockAsync(writeLock);
            }
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task GenreIntelligenceDatabaseContentionDoesNotBlockProvidersAndCleanupRetries()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-contention-independent-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var previousWindow = LocalAutoTagRunner.GenreIntelligenceRetryWindow;
        SqliteConnection? writeLock = null;
        try
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = TimeSpan.FromMilliseconds(1200);
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);
            var (_, store, services, runner) = BuildMultiProviderCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["shazam", "soundcloud"], batched: false);

                var statuses = new List<TaggingStatusWrap>();
                // The library database is exclusively locked for the whole first
                // run: Genre Intelligence cannot even read its settings. That is
                // a terminal-stage problem only.
                writeLock = await BeginLibraryExclusiveLockAsync(directory);
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);

                // The provider matched and physically wrote its tag while the
                // database was locked.
                Assert.Contains(statuses, status => status.Platform == "soundcloud" && status.Status?.Status == "tagged");
                using (var providerWritten = TagLib.File.Create(path))
                {
                    Assert.Equal(new[] { "Pop" }, providerWritten.Tag.Genres);
                }

                // Shazam reported its own outcome and was never turned into a
                // Genre Intelligence error or a review decision.
                Assert.DoesNotContain(statuses, status => status.Platform == "shazam"
                    && (status.Status?.Status == "error" || status.Status?.Status == "review"));

                // Exactly one failure, under genre-intelligence only, and no
                // provider was skipped because of Genre Intelligence.
                var failure = Assert.Single(statuses, status => status.Status?.Status == "error");
                Assert.Equal("genre-intelligence", failure.Platform);
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");

                await ReleaseLibraryWriteLockAsync(writeLock);
                writeLock = null;

                // Retrying cleanup alone needs no provider acquisition: this
                // run has no provider platforms at all, yet the terminal stage
                // now succeeds and leaves the provider-written tags cleaned
                // rather than corrupted.
                var retryConfigPath = await WriteCheckpointRunConfigAsync(directory, path, Array.Empty<string>(), batched: false);
                var retryStatuses = new List<TaggingStatusWrap>();
                var retried = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, retryConfigPath, retryStatuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    CancellationToken.None);
                Assert.True(retried.Success, retried.Error);
                Assert.DoesNotContain(retryStatuses, status => status.Platform is "soundcloud" or "shazam");
                Assert.Contains(retryStatuses, status => status.Platform == "genre-intelligence" && status.Status?.Status == "tagged");
                using var cleaned = TagLib.File.Create(path);
                // The durable originals recorded at capture time survived the
                // locked first run, so the cleanup retry carries the personal
                // value back instead of losing it.
                Assert.Contains("Pop", cleaned.Tag.Genres);
                Assert.Contains("My Personal Genre", cleaned.Tag.Genres);
                Assert.Equal(2, cleaned.Tag.Genres.Length);
                Assert.Equal("Example", cleaned.Tag.Title);
            }
        }
        finally
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = previousWindow;
            if (writeLock is not null)
            {
                await ReleaseLibraryWriteLockAsync(writeLock);
            }
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task GenreIntelligenceContentionHonoursCancellationAndRetries()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-contention-cancel-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        SqliteConnection? writeLock = null;
        try
        {
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);
            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["soundcloud"], batched: false);

                writeLock = await BeginLibraryWriteLockAsync(directory);
                using var cancellation = new CancellationTokenSource();
                var statuses = new List<TaggingStatusWrap>();
                void OnStatus(TaggingStatusWrap status)
                {
                    statuses.Add(status);
                    // Cancel deterministically inside the terminal stage, while
                    // its bounded database retry is contending for the lock.
                    if (status.Platform == "genre-intelligence" && status.Status?.Status == "tagging")
                    {
                        cancellation.Cancel();
                    }
                }
                var stopped = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, OnStatus, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    cancellation.Token);
                Assert.Equal(AutoTagRunOutcome.Stopped, stopped.Outcome);

                // The provider had already written before cancellation reached
                // the terminal stage, and nothing blamed a provider for it.
                using (var providerWritten = TagLib.File.Create(path))
                {
                    Assert.Equal(new[] { "Pop" }, providerWritten.Tag.Genres);
                }
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");

                await ReleaseLibraryWriteLockAsync(writeLock);
                writeLock = null;

                var retried = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, _ => { }, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    CancellationToken.None);
                Assert.True(retried.Success, retried.Error);
                using var tagged = TagLib.File.Create(path);
                Assert.Contains("Pop", tagged.Tag.Genres);
            }
        }
        finally
        {
            if (writeLock is not null)
            {
                await ReleaseLibraryWriteLockAsync(writeLock);
            }
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task ProvidersRunOnResumedFileWithoutOriginalSnapshotWithoutFabricatingOriginals()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-resumed-no-original-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);
            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();

                // An earlier segment already wrote provider tags; recorded
                // post-write evidence exists, but no original snapshot does.
                using (var file = TagLib.File.Create(path))
                {
                    file.Tag.Genres = ["Provider Genre"];
                    file.Save();
                }
                var postWrite = PersonalGenreService.ReadFileSnapshot(path);
                await store.SaveSnapshotAsync("job", path, GenreSnapshotStage.PostAutoTag, postWrite, null);
                Assert.Null(await store.GetSnapshotAsync("job", path, GenreSnapshotStage.PreAutoTag));

                var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["soundcloud"], batched: false);
                var statuses = new List<TaggingStatusWrap>();
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, new AutoTagResumeCursor(0, 0, 2, 1)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);

                // Providers are never blocked by the missing original snapshot,
                // and the terminal stage resolves the file as it now stands
                // instead of inventing originals from already-modified tags.
                Assert.Contains(statuses, status => status.Platform == "soundcloud" && status.Status?.Status == "tagged");
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");
                Assert.DoesNotContain(statuses, status => status.Platform == "genre-intelligence" && status.Status?.Status == "error");
                using var tagged = TagLib.File.Create(path);
                Assert.Equal(new[] { "Pop" }, tagged.Tag.Genres);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    /// <summary>
    /// Checkpoint harness with a Shazam matcher wired to an unavailable
    /// recognizer, so a shazam platform pass reports its own non-match
    /// instead of failing on a missing collaborator.
    /// </summary>
    private static (IConfiguration Configuration, PersonalGenreStore Store, ServiceProvider Services, LocalAutoTagRunner Runner)
        BuildMultiProviderCheckpointHarness(string directory, string providerGenre)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
        }).Build();
        var store = new PersonalGenreStore(configuration);
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
            .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        void Set(string name, object value) => collaborators.GetType().GetProperty(name)!.SetValue(collaborators, value);
        Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
        Set("ServiceScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
        var recognition = new ShazamRecognitionService(new CheckpointEnvironment(directory), null!, NullLogger<ShazamRecognitionService>.Instance);
        Set("ShazamRecognitionService", recognition);
        Set("ShazamMatcher", new ShazamMatcher(recognition, NullLogger<ShazamMatcher>.Instance));
        Set("SoundcloudMatcher", new SoundcloudMatcher(new CheckpointSoundCloudClient(providerGenre), NullLogger<SoundcloudMatcher>.Instance));
        return (configuration, store, services, new LocalAutoTagRunner(collaborators));
    }

    /// <summary>
    /// Checkpoint harness variant for manual-enrichment runs: manual preparation
    /// fingerprints through Shazam first, so the recognizer service is backed by
    /// a fake ported script that always reports a clean no-match.
    /// </summary>
    private static (IConfiguration Configuration, PersonalGenreStore Store, ServiceProvider Services, LocalAutoTagRunner Runner)
        BuildManualCheckpointHarness(string directory, string providerGenre)
    {
        var scriptDirectory = Path.Join(directory, "Tools", "shazam_port");
        Directory.CreateDirectory(scriptDirectory);
        File.WriteAllText(
            Path.Join(scriptDirectory, "recognize.py"),
            "import json\nprint(json.dumps({\"ok\": True, \"matched\": False}))\n");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
        }).Build();
        var store = new PersonalGenreStore(configuration);
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
            .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
        var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
        void Set(string name, object value) => collaborators.GetType().GetProperty(name)!.SetValue(collaborators, value);
        Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
        Set("ServiceScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
        Set("ShazamRecognitionService", new ShazamRecognitionService(
            new CheckpointEnvironment(directory), null!, NullLogger<ShazamRecognitionService>.Instance));
        Set("SoundcloudMatcher", new SoundcloudMatcher(new CheckpointSoundCloudClient(providerGenre), NullLogger<SoundcloudMatcher>.Instance));
        return (configuration, store, services, new LocalAutoTagRunner(collaborators));
    }

    private sealed class CheckpointEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRootPath;
        public string WebRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static void SeedCheckpointFileWith(
        string path, string album, string[] genres, string[] performers)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CreateSilentAudio(path);
        using var file = TagLib.File.Create(path);
        file.Tag.Title = "Example";
        file.Tag.Performers = performers;
        file.Tag.Album = album;
        file.Tag.Genres = genres;
        file.Save();
    }

    private static async Task<string> WriteCustomCheckpointConfigAsync(
        string directory,
        string[] targetFiles,
        string[] tags,
        bool batched,
        bool parseFilename,
        bool manual)
    {
        var configPath = Path.Combine(directory, "checkpoint-custom-config-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            platforms = new[] { "soundcloud" },
            tags,
            overwrite = true,
            overwriteTags = tags,
            mergeGenres = false,
            targetFiles,
            enableShazam = false,
            parseFilename,
            libraryWideEnhancementBatchSize = batched ? 1 : 0,
            manualReleasePreference = manual ? "album" : null,
            manualDestinationFolderId = manual ? (int?)1 : null,
            genreIntelligence = new { enabled = true }
        }));
        return configPath;
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacySnapshotMarkerDoesNotBlockAlbumReconciliationOrProviderWrites(bool batched)
    {
        // A legacy snapshot-failure marker must have no effect on ordinary
        // processing: album reconciliation and provider writes run normally.
        var directory = Path.Combine(Path.GetTempPath(), "genre-marker-album-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var siblingPath = Path.Combine(directory, "Album", "Sibling.flac");
            var markedPath = Path.Combine(directory, "Album", "Marked.flac");
            SeedCheckpointFileWith(siblingPath, "Album", ["My Personal Genre"], ["Example Artist"]);
            SeedCheckpointFileWith(markedPath, "Album", ["My Personal Genre"], ["Example Artist"]);

            var (_, store, services, runner) = BuildManualCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                await InsertLegacySnapshotMarkerAsync(directory, "job", markedPath, "snapshot_unreadable");

                var configPath = await WriteCustomCheckpointConfigAsync(
                    directory,
                    [siblingPath, markedPath],
                    ["genre", "album", "albumArtist"],
                    batched,
                    parseFilename: false,
                    manual: true);
                var statuses = new List<TaggingStatusWrap>();
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");

                // Both files were processed normally, including the formerly
                // marker-blocked one: provider genre written and the album
                // artist reconciled from the shared album context.
                using (var sibling = TagLib.File.Create(siblingPath))
                {
                    Assert.Contains("Pop", sibling.Tag.Genres);
                }
                using var marked = TagLib.File.Create(markedPath);
                Assert.Contains("Pop", marked.Tag.Genres);
                Assert.Contains("Example Artist", marked.Tag.AlbumArtists);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task FilenameFallbackAppliesRegardlessOfGenreIntelligenceSnapshotState()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-fallback-independent-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "Fallback Artist", "Album", "Fallback Title.flac");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["My Personal Genre"];
                file.Save();
            }

            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                await InsertLegacySnapshotMarkerAsync(directory, "job", path, "snapshot_unreadable");

                var configPath = Path.Combine(directory, "fallback-independent-config.json");
                await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
                {
                    platforms = Array.Empty<string>(),
                    tags = new[] { "genre" },
                    targetFiles = new[] { path },
                    enableShazam = false,
                    parseFilename = true,
                    genreIntelligence = new { enabled = true }
                }));
                var statuses = new List<TaggingStatusWrap>();
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, new AutoTagResumeCursor(0, 0, 2, 1)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");

                // Ordinary filename/path handling ran: artist credits and the
                // title were derived from the path, and the personal genre
                // survived terminal cleanup.
                using var tagged = TagLib.File.Create(path);
                Assert.Equal("Fallback Title", tagged.Tag.Title);
                Assert.Contains("Fallback Artist", tagged.Tag.Performers);
                Assert.Contains("Fallback Artist", tagged.Tag.AlbumArtists);
                Assert.Contains("My Personal Genre", tagged.Tag.Genres);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task ResumeCursorPastFileStillSkipsFileWithoutGenreIntelligenceErrors()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-resume-past-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);
            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                await InsertLegacySnapshotMarkerAsync(directory, "job", path, "snapshot_unreadable");

                var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["soundcloud"], batched: false);
                var statuses = new List<TaggingStatusWrap>();
                // Cursor already past the only file/platform: resume
                // positioning (not Genre Intelligence) skips the file.
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, new AutoTagResumeCursor(1, 1, 2, 1)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);
                Assert.DoesNotContain(statuses, status => status.Status?.Status == "error");

                using var untouched = TagLib.File.Create(path);
                Assert.Equal(new[] { "My Personal Genre", "Pop" }, untouched.Tag.Genres);
                Assert.Null(await store.GetSnapshotAsync("job", path, GenreSnapshotStage.PreAutoTag));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task ResumedFileWithoutSnapshotProvidersStillWriteAndGenreIntelligenceDoesNotFabricate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-resumed-legacy-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);
            // Tags already hold an earlier provider's value, with no original
            // snapshot recorded anywhere.
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Genres = ["Provider Genre"];
                file.Save();
            }

            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                Assert.Null(await store.GetSnapshotAsync("job", path, GenreSnapshotStage.PreAutoTag));

                var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["soundcloud"], batched: false);
                var statuses = new List<TaggingStatusWrap>();
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, new AutoTagResumeCursor(0, 0, 2, 1)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);

                // The provider ran and wrote; the terminal stage resolved the
                // file as it stood and invented no originals.
                Assert.Contains(statuses, status => status.Platform == "soundcloud" && status.Status?.Status == "tagged");
                Assert.Contains(statuses, status => status.Platform == "genre-intelligence" && status.Status?.Status == "tagged");
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");
                using var tagged = TagLib.File.Create(path);
                Assert.Equal(new[] { "Pop" }, tagged.Tag.Genres);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static async Task<T> InvokeGenreDatabaseRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        var method = typeof(LocalAutoTagRunner).GetMethod(
            "RetryOnGenreIntelligenceDatabaseBusyAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(T));
        return await (Task<T>)method.Invoke(null, [operation, token])!;
    }

    [Fact]
    public async Task GenreDatabaseRetryBudgetBoundsInFlightOperation()
    {
        var previousWindow = LocalAutoTagRunner.GenreIntelligenceRetryWindow;
        try
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = TimeSpan.FromMilliseconds(800);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(async () =>
                await InvokeGenreDatabaseRetryAsync<bool>(
                    async ct =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        return true;
                    },
                    CancellationToken.None));
            stopwatch.Stop();
            Assert.Equal(5, error.SqliteErrorCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
                $"in-flight operation outlived the database budget: {stopwatch.Elapsed}");
        }
        finally
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = previousWindow;
        }
    }

    [Fact]
    public async Task GenreDatabaseRetryHonoursCancellationPromptly()
    {
        using var cancellation = new CancellationTokenSource();
        var operation = InvokeGenreDatabaseRetryAsync<bool>(
            async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return true;
            },
            cancellation.Token);
        await Task.Delay(300);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await operation);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
            $"cancellation did not interrupt the in-flight operation promptly: {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task GenreDatabaseRetryRetriesBusyThenSucceeds()
    {
        var attempts = 0;
        var result = await InvokeGenreDatabaseRetryAsync<bool>(
            _ =>
            {
                attempts++;
                return attempts < 3
                    ? Task.FromException<bool>(new Microsoft.Data.Sqlite.SqliteException("database is locked", 5))
                    : Task.FromResult(true);
            },
            CancellationToken.None);
        Assert.True(result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task GenreDatabaseRetryBudgetBoundsRealLockedSqliteOperation()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-checkpoint-realdb-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var previousWindow = LocalAutoTagRunner.GenreIntelligenceRetryWindow;
        SqliteConnection? holder = null;
        try
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = TimeSpan.FromMilliseconds(200);
            var dbPath = Path.Combine(directory, "library.db");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + dbPath
            }).Build();
            var store = new PersonalGenreStore(configuration);
            _ = await store.GetSettingsAsync();

            holder = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await holder.OpenAsync();
            await using (var setup = holder.CreateCommand())
            {
                setup.CommandText = "CREATE TABLE IF NOT EXISTS lock_probe (v INTEGER); INSERT INTO lock_probe VALUES (0); BEGIN IMMEDIATE; UPDATE lock_probe SET v = 1;";
                await setup.ExecuteNonQueryAsync();
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(async () =>
                await InvokeGenreDatabaseRetryAsync<bool>(
                    async ct =>
                    {
                        await store.SaveSnapshotAsync("job", "/nope.flac", GenreSnapshotStage.PostAutoTag, new GenreSemanticSnapshot([], DateTimeOffset.UtcNow), null, ct);
                        return true;
                    },
                    CancellationToken.None));
            stopwatch.Stop();
            Assert.Equal(5, error.SqliteErrorCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
                $"real locked SQLite operation outlived the database budget: {stopwatch.Elapsed}");
        }
        finally
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = previousWindow;
            if (holder is not null)
            {
                try
                {
                    await using var rollback = holder.CreateCommand();
                    rollback.CommandText = "ROLLBACK;";
                    await rollback.ExecuteNonQueryAsync();
                }
                catch { /* Best effort. */ }
                await holder.DisposeAsync();
            }
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task GenreDatabaseRetryCancellationBoundsRealLockedSqliteOperation()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-checkpoint-realdb-cancel-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var previousWindow = LocalAutoTagRunner.GenreIntelligenceRetryWindow;
        SqliteConnection? holder = null;
        try
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = TimeSpan.FromSeconds(30);
            var dbPath = Path.Combine(directory, "library.db");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + dbPath
            }).Build();
            var store = new PersonalGenreStore(configuration);
            _ = await store.GetSettingsAsync();

            holder = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await holder.OpenAsync();
            await using (var setup = holder.CreateCommand())
            {
                setup.CommandText = "CREATE TABLE IF NOT EXISTS lock_probe (v INTEGER); INSERT INTO lock_probe VALUES (0); BEGIN IMMEDIATE; UPDATE lock_probe SET v = 1;";
                await setup.ExecuteNonQueryAsync();
            }

            using var cancellation = new CancellationTokenSource();
            var operation = InvokeGenreDatabaseRetryAsync<bool>(
                async ct =>
                {
                    await store.SaveSnapshotAsync("job", "/nope.flac", GenreSnapshotStage.PostAutoTag, new GenreSemanticSnapshot([], DateTimeOffset.UtcNow), null, ct);
                    return true;
                },
                cancellation.Token);
            await Task.Delay(300);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await operation);
            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
                $"cancellation did not bound the real locked operation promptly: {stopwatch.Elapsed}");
        }
        finally
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = previousWindow;
            if (holder is not null)
            {
                try
                {
                    await using var rollback = holder.CreateCommand();
                    rollback.CommandText = "ROLLBACK;";
                    await rollback.ExecuteNonQueryAsync();
                }
                catch { /* Best effort. */ }
                await holder.DisposeAsync();
            }
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task ResumedFilenameFallbackAppliesWithoutGenreIntelligenceGate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-resumed-fallback-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "12 - Should Stay Blank.flac");
            SeedCheckpointFile(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Title = null;
                file.Tag.Performers = [];
                file.Tag.Album = null;
                file.Tag.AlbumArtists = [];
                file.Save();
            }

            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                await InsertLegacySnapshotMarkerAsync(directory, "job", path, "snapshot_unreadable");

                var configPath = await WriteCustomCheckpointConfigAsync(
                    directory, [path], ["genre"], batched: false, parseFilename: true, manual: false);
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, _ => { }, _ => { },
                        (_, _) => Task.CompletedTask, new AutoTagResumeCursor(1, 1, 2, 1)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);

                // Filename-derived title applied as ordinary handling, despite
                // the legacy marker and the resumed cursor.
                using var tagged = TagLib.File.Create(path);
                Assert.Equal("Should Stay Blank", tagged.Tag.Title);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AbandonedOlderSnapshotSaveDoesNotOverwriteNewerSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-checkpoint-snap-cas-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var previousWindow = LocalAutoTagRunner.GenreIntelligenceRetryWindow;
        SqliteConnection? holder = null;
        try
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = TimeSpan.FromMilliseconds(200);
            var dbPath = Path.Combine(directory, "library.db");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + dbPath
            }).Build();
            var store = new PersonalGenreStore(configuration);
            _ = await store.GetSettingsAsync();

            var newer = new GenreSemanticSnapshot(
                [new GenreTagObservation("Newer", PersonalGenreTaxonKind.Genre)],
                DateTimeOffset.UtcNow);
            await store.SaveSnapshotAsync("job", "/x.flac", GenreSnapshotStage.PreAutoTag, newer, null);

            var older = new GenreSemanticSnapshot(
                [new GenreTagObservation("Older", PersonalGenreTaxonKind.Genre)],
                DateTimeOffset.UtcNow.AddHours(-1));
            holder = await BeginLibraryWriteLockAsync(directory);
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(async () =>
                await InvokeGenreDatabaseRetryAsync<bool>(
                    async ct =>
                    {
                        await store.SaveSnapshotAsync("job", "/x.flac", GenreSnapshotStage.PreAutoTag, older, null, ct);
                        return true;
                    },
                    CancellationToken.None));

            await ReleaseLibraryWriteLockAsync(holder);
            holder = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var saved = await store.GetSnapshotAsync("job", "/x.flac", GenreSnapshotStage.PreAutoTag);
                Assert.Contains(saved!.Observations, item => item.RawValue == "Newer");
                Assert.DoesNotContain(saved.Observations, item => item.RawValue == "Older");
                await Task.Delay(100);
            }
        }
        finally
        {
            LocalAutoTagRunner.GenreIntelligenceRetryWindow = previousWindow;
            if (holder is not null)
            {
                await ReleaseLibraryWriteLockAsync(holder);
            }
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task ResumedTerminalUsesOnlyPerFileOriginalSnapshots()
    {
        // Cross-file evidence is not per-file evidence: the anchor file's
        // recorded snapshot applies only to the anchor. The later file
        // resolves without originals instead of borrowing its neighbour's.
        var directory = Path.Combine(Path.GetTempPath(), "genre-per-file-originals-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var anchorPath = Path.Combine(directory, "anchor.flac");
            var targetPath = Path.Combine(directory, "target.flac");
            SeedCheckpointFile(anchorPath);
            SeedCheckpointFile(targetPath);
            using (var file = TagLib.File.Create(targetPath))
            {
                file.Tag.Genres = ["Provider Genre"];
                file.Save();
            }
            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                await store.SaveSnapshotAsync(
                    "job", anchorPath, GenreSnapshotStage.PreAutoTag,
                    PersonalGenreService.ReadFileSnapshot(anchorPath), null);
                Assert.Null(await store.GetSnapshotAsync("job", targetPath, GenreSnapshotStage.PreAutoTag));

                var configPath = await WriteCustomCheckpointConfigAsync(
                    directory, [anchorPath, targetPath], ["genre"], batched: false, parseFilename: false, manual: false);
                var statuses = new List<TaggingStatusWrap>();
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, new AutoTagResumeCursor(0, 0, 2, 2)),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");

                // Anchor: its own recorded originals carry the personal value
                // back. Target: no originals were borrowed or fabricated, so
                // only the provider's cleaned value remains.
                using (var anchor = TagLib.File.Create(anchorPath))
                {
                    Assert.Contains("Pop", anchor.Tag.Genres);
                    Assert.Contains("My Personal Genre", anchor.Tag.Genres);
                }
                using var target = TagLib.File.Create(targetPath);
                Assert.Equal(new[] { "Pop" }, target.Tag.Genres);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task UnreadableSourceFileLeavesBytesUntouchedWithoutProviderNotAttemptedOutcomes()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-unreadable-independent-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            var garbage = System.Text.Encoding.ASCII.GetBytes("this is not a flac file at all");
            await File.WriteAllBytesAsync(path, garbage);
            var (_, store, services, runner) = BuildCheckpointHarness(directory, "Pop");
            using (services)
            {
                await new LibraryDbService(
                    services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                _ = await store.GetSettingsAsync();
                var configPath = await WriteCheckpointRunConfigAsync(directory, path, ["soundcloud"], batched: false);

                var statuses = new List<TaggingStatusWrap>();
                // The provider path now reaches its own read of the garbage
                // file (and fails there on its own terms, if it fails); Genre
                // Intelligence preparation must not pre-empt it with a
                // snapshot-blocked verdict under any provider.
                var exception = await Record.ExceptionAsync(() => runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    CancellationToken.None));

                Assert.Equal(garbage, await File.ReadAllBytesAsync(path));
                Assert.DoesNotContain(statuses, status => status.Status?.Outcome == "provider_not_attempted_genre_intelligence_preparation");
                Assert.DoesNotContain(statuses, status => status.Status?.Message?.Contains("snapshot", StringComparison.OrdinalIgnoreCase) == true);
                Assert.Null(await store.GetSnapshotAsync("job", path, GenreSnapshotStage.PreAutoTag));
                _ = exception;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private sealed class CheckpointSoundCloudClient : ISoundCloudClient
    {
        private readonly string _providerGenre;

        public CheckpointSoundCloudClient(string providerGenre) => _providerGenre = providerGenre;

        private SoundCloudTrack Track() => new()
        {
            Id = 1,
            Urn = "soundcloud:tracks:1",
            Title = "Example",
            MetadataArtist = "Example Artist",
            UploaderUsername = "some-artist",
            Artist = "some-artist",
            Isrc = "ABCDE1234567",
            DurationMs = 200_000,
            Genre = _providerGenre,
            PermalinkUrl = "https://soundcloud.com/some-artist/some-track"
        };

        public Task<SoundCloudTrack> ResolveTrackAsync(string url, CancellationToken cancellationToken)
            => Task.FromResult(Track());

        public Task<SoundCloudTrack?> ResolveTrackByIdAsync(string idOrUrn, CancellationToken cancellationToken)
            => Task.FromResult<SoundCloudTrack?>(Track());

        public Task<SoundCloudSet> ResolveSetAsync(string url, CancellationToken cancellationToken)
            => Task.FromResult(new SoundCloudSet());

        public Task<IReadOnlyList<SoundCloudTrack>> SearchTracksAsync(
            string query, int limit, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<SoundCloudTrack>>([Track()]);

        public Task<SoundCloudStream> ResolveStreamAsync(
            SoundCloudTrack track, string? requestedQuality, CancellationToken cancellationToken)
            => Task.FromResult(new SoundCloudStream("https://example/playlist.m3u8", "sq"));

        public Task<bool> ValidateCredentialsAsync(string token, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }

    /// <summary>
    /// The defining reconciliation case: a platform wrote its own genre and dropped
    /// the user's personal value, and the value came back anyway.
    /// </summary>

    [Fact]
    public async Task GenreIntelligenceEnabledDoesNotChangeProviderSkipWhenNoTagsAreEligible()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-skip-parity-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var providerOutcomes = new List<string[]>();
            foreach (var enabled in new[] { true, false })
            {
                var subdir = Path.Combine(directory, enabled ? "enabled" : "disabled");
                Directory.CreateDirectory(subdir);
                var path = Path.Combine(subdir, "track.flac");
                // Every selected field is already populated and overwrite is
                // disabled, so the provider has no eligible tags to write.
                SeedCheckpointFile(path);
                var (_, skipStore, services, runner) = BuildCheckpointHarness(subdir, "Pop");
                using (services)
                {
                    await new LibraryDbService(
                        services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                    _ = await skipStore.GetSettingsAsync();
                    var configPath = Path.Combine(subdir, "skip-config.json");
                    await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
                    {
                        platforms = new[] { "soundcloud" },
                        tags = new[] { "genre" },
                        targetFiles = new[] { path },
                        enableShazam = false,
                        parseFilename = false,
                        genreIntelligence = new { enabled }
                    }));
                    var statuses = new List<TaggingStatusWrap>();
                    var result = await runner.RunAsync(
                        new AutoTagRunRequest("job", subdir, configPath, statuses.Add, _ => { },
                            (_, _) => Task.CompletedTask, null),
                        CancellationToken.None);
                    Assert.True(result.Success, result.Error);
                    providerOutcomes.Add(statuses
                        .Where(status => status.Platform == "soundcloud")
                        .Select(status => $"{status.Status?.Status}:{status.Status?.Outcome}")
                        .ToArray());
                    using var final = TagLib.File.Create(path);
                    Assert.Contains("Pop", final.Tag.Genres);
                }
            }

            // Identical provider execution either way: skipped without a match
            // call, never matched_no_changes merely because GI is enabled.
            Assert.Equal(providerOutcomes[1], providerOutcomes[0]);
            Assert.Equal(new[] { "skipped:no_eligible_tags" }, providerOutcomes[0]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task PersonalTagDroppedByAPlatformIsReconciledBackIntoTheFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-reconcile-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "track.flac");
            SeedCheckpointFile(path);

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory, "library.db")
            }).Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var store = new PersonalGenreStore(configuration);
            var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging()
                .AddSingleton(store).AddSingleton<LibraryRepository>().AddSingleton<PersonalGenreService>().BuildServiceProvider();
            using (services)
            {
                var collaborators = (LocalAutoTagRunner.LocalAutoTagRunnerCollaborators)Activator.CreateInstance(typeof(LocalAutoTagRunner.LocalAutoTagRunnerCollaborators))!;
                void Set(string name, object value) => collaborators.GetType().GetProperty(name)!.SetValue(collaborators, value);
                Set("Logger", NullLogger<LocalAutoTagRunner>.Instance);
                Set("ServiceScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
                Set("ShazamRecognitionService", new ShazamRecognitionService(null!, null!, NullLogger<ShazamRecognitionService>.Instance));
                Set("SoundcloudMatcher", new SoundcloudMatcher(new CheckpointSoundCloudClient("Bongo Flava"), NullLogger<SoundcloudMatcher>.Instance));
                var runner = new LocalAutoTagRunner(collaborators);

                var configPath = Path.Combine(directory, "config.json");
                await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
                {
                    platforms = new[] { "soundcloud" },
                    tags = new[] { "genre" },
                    overwrite = true,
                    overwriteTags = new[] { "genre" },
                    mergeGenres = false,
                    targetFiles = new[] { path },
                    enableShazam = false,
                    parseFilename = false,
                    genreIntelligence = new { enabled = true }
                }));

                var statuses = new List<TaggingStatusWrap>();
                var result = await runner.RunAsync(
                    new AutoTagRunRequest("job", directory, configPath, statuses.Add, _ => { },
                        (_, _) => Task.CompletedTask, null),
                    CancellationToken.None);
                Assert.True(result.Success, result.Error);

                // The platform overwrote GENRE with its own opinion, dropping
                // the personal value; the terminal stage reconciled it back
                // from the originals observed before that write in this run.
                Assert.Contains(statuses, status => status.Platform == "soundcloud" && status.Status?.Status == "tagged");
                using var tagged = TagLib.File.Create(path);
                Assert.Contains("Bongo Flava", tagged.Tag.Genres);
                Assert.Contains("My Personal Genre", tagged.Tag.Genres);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public async Task GenreIntelligenceEnabledDoesNotChangeProviderWritesBeforeTerminalCleanup()
    {
        var directory = Path.Combine(Path.GetTempPath(), "genre-parity-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var runs = new List<(List<TaggingStatusWrap> Statuses, string[] FinalGenres, string[]? PreCleanupGenres)>();
            foreach (var enabled in new[] { true, false })
            {
                var subdir = Path.Combine(directory, enabled ? "enabled" : "disabled");
                Directory.CreateDirectory(subdir);
                var path = Path.Combine(subdir, "track.flac");
                SeedCheckpointFile(path);
                var (_, parityStore, services, runner) = BuildCheckpointHarness(subdir, "hip-hop");
                using (services)
                {
                    await new LibraryDbService(
                        services.GetRequiredService<IConfiguration>(), NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
                    _ = await parityStore.GetSettingsAsync();
                    var configPath = await WriteCheckpointRunConfigAsync(subdir, path, ["soundcloud"], batched: false, enabled);
                    var statuses = new List<TaggingStatusWrap>();
                    string[]? preCleanupGenres = null;
                    void OnStatus(TaggingStatusWrap status)
                    {
                        statuses.Add(status);
                        // The terminal stage announces itself before cleaning up;
                        // read the file exactly as the providers left it.
                        if (enabled && status.Platform == "genre-intelligence" && status.Status?.Status == "tagging")
                        {
                            using var atCleanup = TagLib.File.Create(path);
                            preCleanupGenres = atCleanup.Tag.Genres.ToArray();
                        }
                    }
                    var result = await runner.RunAsync(
                        new AutoTagRunRequest("job", subdir, configPath, OnStatus, _ => { },
                            (_, _) => Task.CompletedTask, null),
                        CancellationToken.None);
                    Assert.True(result.Success, result.Error);
                    using var final = TagLib.File.Create(path);
                    runs.Add((statuses, final.Tag.Genres.ToArray(), preCleanupGenres));
                }
            }

            var (enabledRun, disabledRun) = (runs[0], runs[1]);

            // Provider outcomes are identical whether Genre Intelligence is on or off.
            string[] ProviderOutcomes(List<TaggingStatusWrap> all) => all
                .Where(status => status.Platform == "soundcloud")
                .Select(status => $"{status.Status?.Status}:{status.Status?.Outcome}")
                .ToArray();
            Assert.Equal(ProviderOutcomes(disabledRun.Statuses), ProviderOutcomes(enabledRun.Statuses));
            Assert.Contains(enabledRun.Statuses, status => status.Platform == "soundcloud" && status.Status?.Status == "tagged");

            // What the providers physically wrote before terminal cleanup in
            // the enabled run is exactly what the disabled run keeps.
            Assert.NotNull(enabledRun.PreCleanupGenres);
            Assert.Equal(disabledRun.FinalGenres, enabledRun.PreCleanupGenres);

            // Only the terminal stage changed the enabled run's file: it
            // canonicalized the provider value and carried the personal value
            // (observed before the provider write) back.
            Assert.Contains("My Personal Genre", enabledRun.FinalGenres);
            Assert.DoesNotContain("My Personal Genre", disabledRun.FinalGenres);
            Assert.NotEqual(enabledRun.FinalGenres, disabledRun.FinalGenres);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AutoTagHostsGenreIntelligenceBetweenEnhancementAndTechnical()
    {
        var root = ResolveRoot();
        var view = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Views/AutoTag/Index.cshtml"));
        var enhancement = view.IndexOf("id=\"autotag-stage3-tab\"", StringComparison.Ordinal);
        var genre = view.IndexOf("id=\"autotag-genre-intelligence-tab\"", StringComparison.Ordinal);
        var technical = view.IndexOf("id=\"autotag-technical-tab\"", StringComparison.Ordinal);
        Assert.True(enhancement < genre && genre < technical);
        Assert.Contains("@await Html.PartialAsync(\"_GenreIntelligence\")", view);
        Assert.DoesNotContain("<partial name=\"_GenreIntelligence\"", view);
        // The profile run settings live inside the vocabulary disclosure, not in
        // their own card in the host view.
        Assert.DoesNotContain("Profile runtime settings", view, StringComparison.Ordinal);
        var layout = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Views/Shared/_Layout.cshtml"));
        Assert.DoesNotContain("class=\"menu-item genre-intelligence\"", layout);
        Assert.DoesNotContain("id=\"autotagGenreIntelligenceEnabled\"", view, StringComparison.Ordinal);
        var result = Assert.IsType<Microsoft.AspNetCore.Mvc.RedirectResult>(new DeezSpoTag.Web.Controllers.GenreIntelligenceController().Index());
        Assert.Equal("/AutoTag?tab=autotag-genre-intelligence-panel", result.Url);
    }

    /// <summary>
    /// The three profile run choices live inside the vocabulary disclosure. The
    /// two semantic write options belong to the Style Construction card. Retired
    /// settings stay in stored config for old profiles, but must not appear as
    /// controls or be read back out.
    /// </summary>
    [Fact]
    public void ProfileRuntimeSettingsAndStyleConstructionOwnTheirOwnControls()
    {
        var root = ResolveRoot();
        var view = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Views/AutoTag/Index.cshtml"));
        var partial = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Views/Shared/_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/wwwroot/js/autotag.js"));

        Assert.DoesNotContain("autotagGenreIntelligenceMaxGenres", view, StringComparison.Ordinal);
        Assert.DoesNotContain("Retired genre limit", view, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("retired genre-limit", view, StringComparison.OrdinalIgnoreCase);

        foreach (var id in new[]
                 {
                     "autotagGenreIntelligenceEnabled",
                     "autotagGenreIntelligenceProviderFallback",
                     "autotagGenreIntelligenceIncludeParents"
                 })
        {
            Assert.DoesNotContain($"id=\"{id}\"", view, StringComparison.Ordinal);
            Assert.Contains($"id=\"{id}\"", partial, StringComparison.Ordinal);
        }
        foreach (var id in new[]
                 {
                     "autotagGenreIntelligenceWriteContext",
                     "autotagGenreIntelligenceWriteScene"
                 })
        {
            Assert.DoesNotContain($"id=\"{id}\"", view, StringComparison.Ordinal);
            Assert.Contains($"id=\"{id}\"", partial, StringComparison.Ordinal);
        }

        var sectionStart = partial.IndexOf("id=\"pgTaxonDetails\"", StringComparison.Ordinal);
        var sectionEnd = partial.IndexOf("id=\"pgWritingRules\"", sectionStart, StringComparison.Ordinal);
        var section = partial[sectionStart..sectionEnd];
        Assert.Contains("Profile runtime settings", section, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(section, "<input type=\"checkbox\" id=\"autotagGenreIntelligence").Count);
        Assert.DoesNotContain("<input type=\"number\"", section, StringComparison.Ordinal);
        // One row, and the first row in the disclosure — above the vocabulary form.
        // The combined-tag trigger is the fourth control in that same row.
        Assert.Contains("id=\"pgAdvancedCompositeNormalization\" type=\"checkbox\"", section, StringComparison.Ordinal);
        Assert.DoesNotContain(">Execution</div>", section, StringComparison.Ordinal);
        Assert.DoesNotContain(">Resolution</div>", section, StringComparison.Ordinal);
        var settingsIndex = section.IndexOf("Profile runtime settings", StringComparison.Ordinal);
        var formIndex = section.IndexOf("id=\"pgTaxonForm\"", StringComparison.Ordinal);
        Assert.True(settingsIndex >= 0 && settingsIndex < formIndex);
        Assert.Single(Regex.Matches(section[..formIndex], "download-grid download-grid-4 genre-intelligence-checkbox-grid"));
        Assert.Contains(">Enable Genre Intelligence</label>", section, StringComparison.Ordinal);
        Assert.Contains(">Preserve Unrecognizable Tags</label>", section, StringComparison.Ordinal);
        Assert.Contains(">Include Parent Genres</label>", section, StringComparison.Ordinal);
        Assert.Contains(">Flag New tags</label>", section, StringComparison.Ordinal);
        Assert.DoesNotContain("Enable Genre Intelligence as the final AutoTag platform", partial, StringComparison.Ordinal);

        // Markup stays collapsed; the page script opens it only when the profile
        // has Genre Intelligence disabled.
        Assert.DoesNotContain("id=\"pgTaxonDetails\" open", partial, StringComparison.Ordinal);
        Assert.Contains("details.open = state.config?.genreIntelligence?.enabled !== true;", script, StringComparison.Ordinal);
        Assert.Contains("syncVocabularyDisclosureToGenreEnablement();", script, StringComparison.Ordinal);

        var constructionStart = partial.IndexOf("Style Construction - Under Construction!!!", StringComparison.Ordinal);
        var constructionEnd = partial.IndexOf(">Maintenance</h5>", constructionStart, StringComparison.Ordinal);
        var construction = partial[constructionStart..constructionEnd];
        Assert.Contains("Additional semantic tags", construction, StringComparison.Ordinal);
        Assert.Contains("id=\"autotagGenreIntelligenceWriteContext\"", construction, StringComparison.Ordinal);
        Assert.Contains("id=\"autotagGenreIntelligenceWriteScene\"", construction, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"autotagGenreIntelligenceEnabled\"", construction, StringComparison.Ordinal);

        Assert.DoesNotContain("autotagGenreIntelligenceMaxGenres", script, StringComparison.Ordinal);
        Assert.Contains("maxGenres: storedGenreIntelligence.maxGenres ?? 3", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ProfileRuntimeSaveKeepsTheStoredRetiredLimitAndUsesTheRemainingToggles()
    {
        var script = """
            const fs = require('fs'), vm = require('vm'), assert = require('assert');
            const source = fs.readFileSync(process.argv[1], 'utf8');
            const match = source.match(/state\.config\.genreIntelligence = \{[\s\S]*?\n        \};/);
            assert(match, 'the profile runtime block was not found');
            const fields = {
                autotagGenreIntelligenceEnabled: {checked: true},
                autotagGenreIntelligenceProviderFallback: {checked: false},
                autotagGenreIntelligenceIncludeParents: {checked: true},
                autotagGenreIntelligenceWriteContext: {checked: true},
                autotagGenreIntelligenceWriteScene: {checked: false}
            };
            const el = id => fields[id] || null;

            // An old profile's stored value survives a save, though no field shows it.
            const state = {config: {genreIntelligence: {enabled: false, maxGenres: 7}}};
            vm.runInNewContext(match[0], {state, storedGenreIntelligence: state.config.genreIntelligence, el});
            const saved = state.config.genreIntelligence;
            assert.equal(saved.maxGenres, 7);
            assert.equal(saved.enabled, true);
            assert.equal(saved.preserveUnmappedTags, false);
            assert.equal(saved.includeParentGenres, true);
            assert.equal(saved.writeContext, true);
            assert.equal(saved.writeScene, false);
            assert.equal(saved.writeSubstyle, false);
            assert.ok(!('autotagGenreIntelligenceMaxGenres' in fields));

            // A fresh profile has no stored value and no UI field: defaults still win.
            const fresh = {config: {}};
            vm.runInNewContext(match[0], {state: fresh, storedGenreIntelligence: {}, el: () => null});
            assert.equal(fresh.config.genreIntelligence.maxGenres, 3);
            assert.equal(fresh.config.genreIntelligence.enabled, false);
            assert.equal(fresh.config.genreIntelligence.preserveUnmappedTags, true);
            """;
        var start = new ProcessStartInfo("node") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(script);
        start.ArgumentList.Add(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/autotag.js"));
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd(); process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void TechnicalGenreControlsAreLabeledAsRuntimeRoutingNotTaxonomyRules()
    {
        var view = File.ReadAllText(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/Views/AutoTag/Index.cshtml"));
        const string note = "Runtime routing and formatting only. Genre taxonomy and spelling rules are managed in Genre Intelligence.";

        // One note by Capitalize genres, one by Style/Genre Handling; neither
        // control was moved out of the Technical tab.
        Assert.Equal(2, view.Split([note], StringSplitOptions.None).Length - 1);
        var capitalize = view.IndexOf("id=\"autotag-capitalize-genres\"", StringComparison.Ordinal);
        var styleHeading = view.IndexOf("<!-- Style/Genre Handling -->", StringComparison.Ordinal);
        var firstNote = view.IndexOf(note, StringComparison.Ordinal);
        var secondNote = view.IndexOf(note, firstNote + note.Length, StringComparison.Ordinal);
        Assert.True(capitalize >= 0 && capitalize < firstNote && firstNote - capitalize < 500);
        var overwriteHeading = view.IndexOf("<!-- Tag Overwrite Settings -->", StringComparison.Ordinal);
        Assert.True(styleHeading >= 0 && styleHeading < secondNote && secondNote < overwriteHeading,
            "The Style/Genre Handling note must stay inside that card, before Tag Overwrite Settings.");
        Assert.Contains("id=\"autotag-styles-options\"", view, StringComparison.Ordinal);
    }

    [Fact]
    public void CamelotKeyNotationLivesInFormattingNotStyleGenreHandling()
    {
        var view = File.ReadAllText(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/Views/AutoTag/Index.cshtml"));

        // One Camelot control, bound by its long-standing id so saved profiles
        // keep working: it now sits in Text Processing -> Formatting (after
        // Featured To Title) rather than beside the merge settings.
        Assert.Equal(1, view.Split(["id=\"autotag-camelot\""], StringSplitOptions.None).Length - 1);
        var featured = view.IndexOf("id=\"featuredToTitle\"", StringComparison.Ordinal);
        var camelot = view.IndexOf("id=\"autotag-camelot\"", StringComparison.Ordinal);
        var styleHeading = view.IndexOf("<!-- Style/Genre Handling -->", StringComparison.Ordinal);
        Assert.True(featured >= 0 && camelot > featured && camelot < styleHeading,
            "Camelot key notation must stay in Formatting, before the Style/Genre Handling card.");
    }

    [Fact]
    public void MoodHandlingAndMergeControlsExistInTechnicalUi()
    {
        var root = ResolveRoot();
        var view = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/Views/AutoTag/Index.cshtml"));
        var script = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web/wwwroot/js/autotag.js"));

        // Mood sits beside Genre/Style in the same handling dropdown, following
        // the same routing patterns, with its own conditional custom-tag group.
        Assert.Contains("<optgroup label=\"Mood\">", view, StringComparison.Ordinal);
        Assert.Contains("value=\"onlyMoods\"", view, StringComparison.Ordinal);
        Assert.Contains("value=\"moodCustomTag\"", view, StringComparison.Ordinal);
        Assert.Equal(1, view.Split(["id=\"autotag-mood-custom-group\""], StringSplitOptions.None).Length - 1);
        Assert.Equal(1, view.Split(["id=\"autotag-mood-id3\""], StringSplitOptions.None).Length - 1);

        // Independent merge controls replace the combined genres/styles switch.
        Assert.Equal(1, view.Split(["id=\"autotag-merge-styles\""], StringSplitOptions.None).Length - 1);
        Assert.Equal(1, view.Split(["id=\"autotag-merge-moods\""], StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("Merge genres/styles instead of overwrite", view, StringComparison.Ordinal);
        Assert.Contains("getChecked(\"autotag-merge-styles\"", script, StringComparison.Ordinal);
        Assert.Contains("getChecked(\"autotag-merge-moods\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void NormalizeConfig_MergeSettingsInheritGenreAndPreserveExplicitValues()
    {
        var type = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!;
        var normalize = typeof(LocalAutoTagRunner).GetMethod("NormalizeConfig", BindingFlags.NonPublic | BindingFlags.Static)!;
        object Normalized(string json)
            => normalize.Invoke(null, [JsonSerializer.Deserialize(json, type)])!;

        // A pre-switch profile: Style inherits the saved Genre merge value in
        // both directions, and Mood merge stays off (today's behaviour).
        var genreOff = Normalized("{\"MergeGenres\":false}");
        Assert.False((bool)type.GetProperty("MergeGenres")!.GetValue(genreOff)!);
        Assert.False((bool)type.GetProperty("MergeStyles")!.GetValue(genreOff)!);
        Assert.False((bool)type.GetProperty("MergeMoods")!.GetValue(genreOff)!);

        var genreOn = Normalized("{\"MergeGenres\":true}");
        Assert.True((bool)type.GetProperty("MergeStyles")!.GetValue(genreOn)!);
        Assert.False((bool)type.GetProperty("MergeMoods")!.GetValue(genreOn)!);

        // Explicit values always win, including explicit false.
        var explicitValues = Normalized(
            "{\"MergeGenres\":true,\"MergeStyles\":false,\"MergeMoods\":true," +
            "\"MoodCustomTag\":{\"Id3\":\"MY_MOOD\",\"Vorbis\":\"MY_MOOD\",\"Mp4\":\"MY_MOOD\"}}");
        Assert.False((bool)type.GetProperty("MergeStyles")!.GetValue(explicitValues)!);
        Assert.True((bool)type.GetProperty("MergeMoods")!.GetValue(explicitValues)!);
        var moodCustom = type.GetProperty("MoodCustomTag")!.GetValue(explicitValues)!;
        Assert.Equal("MY_MOOD", (string?)moodCustom.GetType().GetProperty("Id3")!.GetValue(moodCustom));
        Assert.Equal("MY_MOOD", (string?)moodCustom.GetType().GetProperty("Vorbis")!.GetValue(moodCustom));
        Assert.Equal("MY_MOOD", (string?)moodCustom.GetType().GetProperty("Mp4")!.GetValue(moodCustom));

        var explicitStyleOn = Normalized("{\"MergeGenres\":false,\"MergeStyles\":true,\"MergeMoods\":false}");
        Assert.True((bool)type.GetProperty("MergeStyles")!.GetValue(explicitStyleOn)!);
        Assert.False((bool)type.GetProperty("MergeMoods")!.GetValue(explicitStyleOn)!);

        // Nothing saved at all: Genre keeps its long-standing true default.
        var empty = Normalized("{}");
        Assert.True((bool)type.GetProperty("MergeGenres")!.GetValue(empty)!);
        Assert.True((bool)type.GetProperty("MergeStyles")!.GetValue(empty)!);
        Assert.False((bool)type.GetProperty("MergeMoods")!.GetValue(empty)!);
        Assert.Null(type.GetProperty("MoodCustomTag")!.GetValue(empty));
    }

    [Fact]
    public void StageAllowedKeys_RetainIndependentMergeSettingsAndMoodCustomTag()
    {
        var serviceType = typeof(AutoTagService);
        var build = serviceType.GetMethod("BuildStageAllowedKeys", BindingFlags.NonPublic | BindingFlags.Static)!;
        var keys = (HashSet<string>)build.Invoke(null, [false, false, false, false])!;
        Assert.Contains("mergeGenres", keys);
        Assert.Contains("mergeStyles", keys);
        Assert.Contains("mergeMoods", keys);
        Assert.Contains("moodCustomTag", keys);
        Assert.Contains("stylesCustomTag", keys);
        Assert.Contains("stylesOptions", keys);
    }

    [Fact]
    public void ProfileLoad_ResolvesStyleMergeInheritanceFromTheSavedProfile()
    {
        // Exercises the actual resolver applyProfileConfig now calls, with the
        // saved profile as the inheritance source (not the cloned defaults).
        var script = """
            const fs = require('fs'), vm = require('vm'), assert = require('assert');
            const source = fs.readFileSync(process.argv[1], 'utf8');
            const match = source.match(/function resolveProfileMergeDefaults\(merged, savedConfig\) \{[\s\S]*?\n    \}/);
            assert(match, 'resolveProfileMergeDefaults was not found');
            const sandbox = {console};
            vm.runInNewContext(match[0], sandbox);
            const resolve = sandbox.resolveProfileMergeDefaults || this.resolveProfileMergeDefaults;
            function loadedDefaults() { return {mergeGenres: true, mergeStyles: true, mergeMoods: false}; }

            // Old profile, Genre merge off, no Style key: Style must stay off.
            let merged = loadedDefaults();
            Object.assign(merged, {mergeGenres: false});
            resolve(merged, {mergeGenres: false});
            assert.equal(merged.mergeStyles, false);
            assert.equal(merged.mergeMoods, false);

            // Old profile, Genre merge on: Style inherits on.
            merged = loadedDefaults();
            Object.assign(merged, {mergeGenres: true});
            resolve(merged, {mergeGenres: true});
            assert.equal(merged.mergeStyles, true);

            // Explicit independent values survive untouched.
            merged = loadedDefaults();
            Object.assign(merged, {mergeGenres: false, mergeStyles: true, mergeMoods: true});
            resolve(merged, {mergeGenres: false, mergeStyles: true, mergeMoods: true});
            assert.equal(merged.mergeStyles, true);
            assert.equal(merged.mergeMoods, true);

            merged = loadedDefaults();
            Object.assign(merged, {mergeGenres: true, mergeStyles: false, mergeMoods: false});
            resolve(merged, {mergeGenres: true, mergeStyles: false, mergeMoods: false});
            assert.equal(merged.mergeStyles, false);
            assert.equal(merged.mergeMoods, false);

            // No saved config at all: defaults win.
            merged = loadedDefaults();
            resolve(merged, {});
            assert.equal(merged.mergeStyles, true);
            assert.equal(merged.mergeMoods, false);
            """;
        var start = new ProcessStartInfo("node") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(script);
        start.ArgumentList.Add(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/autotag.js"));
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd(); process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void ConstructionPreviewHeadingNamesEvidenceAndPointsToTheRuleEditor()
    {
        var script = File.ReadAllText(Path.Combine(
            ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/library-track-analysis-page.js"));

        Assert.Contains("'Style Construction evidence'", script, StringComparison.Ordinal);
        Assert.Contains(
            "Construction rules are managed in Genre Intelligence > Style Construction.",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain("No Style Construction preview is available", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed to load Style Construction preview", script, StringComparison.Ordinal);
        // The read-only endpoint is untouched by the wording change.
        Assert.Contains("'/construction-preview'", script, StringComparison.Ordinal);

        var domScript = """
            const fs = require('fs'), vm = require('vm'), assert = require('assert');
            let loaded;
            const summary = {textContent: 'Style Construction preview'};
            const container = {textContent: '', innerHTML: '', children: [],
                appendChild(node) {this.children.push(node);}, addEventListener() {}};
            const details = {children: [summary, container],
                getElementsByTagName(tag) {return tag === 'summary' ? [summary] : [];},
                insertBefore(node, ref) {
                    const index = this.children.indexOf(ref);
                    if (index < 0) this.children.push(node); else this.children.splice(index, 0, node);
                    return node;
                }};
            container.parentElement = details;
            let note = null;
            global.document = {
                querySelector: () => ({dataset: {trackId: '42'}}),
                getElementById: id => id === 'pgTrackConstruction' ? container
                    : id === 'pgConstructionRulesNote' ? note : null,
                createElement: tag => ({tagName: tag.toUpperCase(), textContent: '', id: '', className: ''}),
                addEventListener: (event, cb) => {if (event === 'DOMContentLoaded') loaded = cb;}
            };
            global.loadTrackAnalysisPage = async () => {};
            vm.runInThisContext(fs.readFileSync(process.argv[1], 'utf8'));

            loaded();
            assert.equal(summary.textContent, 'Style Construction evidence');
            note = details.children.find(node => node.id === 'pgConstructionRulesNote');
            assert(note, 'the construction rules note was not inserted');
            assert.equal(note.className, 'pg-muted');
            assert.equal(note.textContent,
                'Construction rules are managed in Genre Intelligence > Style Construction.');
            assert.strictEqual(details.children.indexOf(note), 1);
            loaded();
            assert.equal(details.children.filter(node => node.id === 'pgConstructionRulesNote').length, 1);
            """;
        var start = new ProcessStartInfo("node") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(domScript);
        start.ArgumentList.Add(Path.Combine(
            ResolveRoot(), "DeezSpoTag.Web/wwwroot/js/library-track-analysis-page.js"));
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd(); process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async Task FileSnapshotsAndResolutionsSurviveStoreRecreation()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + path
            }).Build();
            var store = new PersonalGenreStore(configuration);
            var snapshot = new GenreSemanticSnapshot(
            [
                new GenreTagObservation("My Personal Genre", PersonalGenreTaxonKind.Genre, 0),
                new GenreTagObservation("Bongo Flava", PersonalGenreTaxonKind.Genre, 1),
                new GenreTagObservation("Southern Hip-Hop", PersonalGenreTaxonKind.Style, 2)
            ],
                DateTimeOffset.UtcNow);
            await store.SaveSnapshotAsync("job-1", "/music/track.flac", GenreSnapshotStage.PreAutoTag, snapshot, null);

            var recreated = new PersonalGenreStore(configuration);
            var loaded = await recreated.GetSnapshotAsync("job-1", "/music/track.flac", GenreSnapshotStage.PreAutoTag);
            Assert.Equal(snapshot.Observations, loaded!.Observations);
            Assert.Null(await recreated.GetSnapshotAsync("job-2", "/music/track.flac", GenreSnapshotStage.PreAutoTag));
            // Stage is part of the key: the pre- and post-AutoTag states are distinct.
            Assert.Null(await recreated.GetSnapshotAsync("job-1", "/music/track.flac", GenreSnapshotStage.PostAutoTag));

            var resolution = PersonalGenreResolver.Resolve(snapshot.Observations);
            await store.SaveAutoTagResultAsync("job-1", "/music/track.flac", null, resolution, "pending");
            Assert.Null(await recreated.GetLatestAutoTagResultAsync(42, "/music/track.flac"));
            await store.SaveAutoTagResultAsync("job-1", "/music/track.flac", null, resolution, "written:Genre");
            var stored = await recreated.GetLatestAutoTagResultAsync(42, "/music/track.flac");
            Assert.Equal(42, stored!.TrackId);
            Assert.Equal("Bongo Flava", stored.Resolution.PrimaryGenre);
            Assert.Equal(snapshot.Observations, stored.Resolution.Observations);

            await store.RememberAutoTagTrackIdAsync("job-1", "/music/track.flac", 42);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    /// <summary>
    /// An installation that already has a provider-era database must upgrade in
    /// place. The obsolete columns stay, nothing new writes them, and the user's
    /// existing settings and personal taxonomy survive.
    /// </summary>
    [Fact]
    public async Task ProviderEraDatabaseMigratesInPlaceWithoutLosingPersonalConfiguration()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + path
            }).Build();
            var store = new PersonalGenreStore(configuration);
            await store.SaveSettingsAsync(new PersonalGenreSettings(true, 5, false, true));
            await store.UpsertCustomTaxonAsync(
                new PersonalGenreTaxon("my-afro-mix", "My Afro Mix", PersonalGenreTaxonKind.Style));
            await store.UpsertRuleAsync(
                new PersonalGenreRule(0, "Sunday Chill", "my-afro-mix", Priority: 10));

            // Wipe the file to the old shape and re-run schema creation, as an
            // existing installation would present it.
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(configuration.GetConnectionString("Library")))
            {
                await connection.OpenAsync();
                await using (var drop = connection.CreateCommand())
                {
                    // Decisions and their marker are part of the current shape
                    // too: an installation from before that migration has neither,
                    // so both must be removed to emulate it faithfully.
                    drop.CommandText = "DROP TABLE personal_genre_snapshot; DROP TABLE personal_genre_mapping; DROP TABLE personal_genre_rule; DROP TABLE personal_genre_settings; DROP TABLE personal_genre_decision; DELETE FROM personal_genre_migration WHERE name = 'style-construction-decisions-v1';";
                    await drop.ExecuteNonQueryAsync();
                }

                await using (var legacy = connection.CreateCommand())
                {
                    legacy.CommandText = """
                        CREATE TABLE personal_genre_settings (
                            id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                            enabled INTEGER NOT NULL DEFAULT 1,
                            max_genres INTEGER NOT NULL DEFAULT 3,
                            preserve_provider_fallback INTEGER NOT NULL DEFAULT 1,
                            include_parent_genres INTEGER NOT NULL DEFAULT 0,
                            updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
                        CREATE TABLE personal_genre_mapping (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            match_value TEXT NOT NULL,
                            target_taxon_id TEXT NOT NULL,
                            source TEXT,
                            priority INTEGER NOT NULL DEFAULT 100,
                            enabled INTEGER NOT NULL DEFAULT 1,
                            action TEXT NOT NULL DEFAULT 'map',
                            created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                            updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
                        CREATE TABLE personal_genre_rule (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            match_value TEXT NOT NULL,
                            target_taxon_id TEXT NOT NULL,
                            source TEXT,
                            priority INTEGER NOT NULL DEFAULT 1000,
                            enabled INTEGER NOT NULL DEFAULT 1,
                            created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                            updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
                        INSERT INTO personal_genre_settings (id, enabled, max_genres, preserve_provider_fallback, include_parent_genres)
                            VALUES (1, 1, 5, 0, 1);
                        INSERT INTO personal_genre_mapping (match_value, target_taxon_id, source, priority, enabled, action)
                            VALUES ('Afrosounds', 'bongo-flava', 'audiomack', 500, 1, 'map');
                        INSERT INTO personal_genre_rule (match_value, target_taxon_id, source, priority, enabled)
                            VALUES ('Latin Urban', 'reggaeton', 'spotify', 900, 1);
                        """;
                    await legacy.ExecuteNonQueryAsync();
                }
            }

            var migrated = new PersonalGenreStore(configuration);

            // Settings carried across, including the preservation intent.
            var settings = await migrated.GetSettingsAsync();
            Assert.Equal(5, settings.MaxGenres);
            Assert.True(settings.IncludeParentGenres);
            Assert.False(settings.PreserveUnmappedTags);

            // A provider-era source is not a file field, so it is dropped rather
            // than silently never matching.
            var mapping = Assert.Single(await migrated.GetMappingsAsync());
            Assert.Equal("Afrosounds", mapping.MatchValue);
            Assert.Null(mapping.InputField);

            var rule = Assert.Single(await migrated.GetRulesAsync());
            Assert.Equal("Latin Urban", rule.MatchValue);
            Assert.Null(rule.InputField);

            // The user's own taxonomy is untouched by the migration.
            Assert.Equal("My Afro Mix", Assert.Single(await migrated.GetCustomTaxaAsync()).Name);

            // The old tables are still there, and the new columns exist.
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(configuration.GetConnectionString("Library")))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT source FROM personal_genre_mapping WHERE id = 1;";
                Assert.Equal("audiomack", (string)(await command.ExecuteScalarAsync())!);
                await using var probe = connection.CreateCommand();
                probe.CommandText = "PRAGMA table_info(personal_genre_settings);";
                await using var reader = await probe.ExecuteReaderAsync();
                var columns = new List<string>();
                while (await reader.ReadAsync())
                {
                    columns.Add(reader.GetString(1));
                }

                Assert.Contains("preserve_provider_fallback", columns);
                Assert.Contains("preserve_unmapped_tags", columns);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void TerminalWriteReplacesSelectedSemanticsAndPreservesIdentity(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "." + extension);
        try
        {
            CreateSilentAudio(path);
            using (var file = TagLib.File.Create(path))
            {
                file.Tag.Title = "Original Title"; file.Tag.Album = "Original Album";
                file.Tag.Performers = ["Original Artist"];
                file.Tag.Genres = ["My Personal Genre", "Afrosounds", "Pop"];
                file.Save();
            }

            var type = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!;
            var config = JsonSerializer.Deserialize("{\"Tags\":[\"genre\",\"style\",\"language\"],\"StylesOptions\":\"customTag\",\"StylesCustomTag\":{\"Id3\":\"PERSONAL_STYLE\",\"Vorbis\":\"PERSONAL_STYLE\",\"Mp4\":\"PERSONAL_STYLE\"},\"GenreIntelligence\":{\"Enabled\":true,\"WriteSubstyle\":true,\"WriteContext\":true,\"WriteScene\":true}}", type)!;

            // The file's actual tags, including the personal value the taxonomy
            // has never heard of.
            var resolution = PersonalGenreResolver.Resolve(
            [
                new GenreTagObservation("Bongo Flava", PersonalGenreTaxonKind.Genre, 0),
                new GenreTagObservation("Afrosounds", PersonalGenreTaxonKind.Genre, 1),
                new GenreTagObservation("My Personal Genre", PersonalGenreTaxonKind.Genre, 2)
            ]);
            resolution = resolution with
            {
                Styles = ["Bongo Flava Rap"],
                Substyles = ["Alternative"],
                Scenes = ["Zilizopendwa"],
                Languages = ["Swahili"]
            };
            var write = typeof(LocalAutoTagRunner).GetMethod("WriteGenreIntelligenceTags", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(write);
            // The writer takes the prebuilt plan, exactly as the terminal stage
            // does, so the payload under test is the one that was validated.
            Write(write, path, config, resolution);

            using var result = TagLib.File.Create(path);
            Assert.Equal(new[] { "Bongo Flava", "My Personal Genre" }, ReadGenres(result, extension));
            Assert.Equal("Original Title", result.Tag.Title);
            Assert.Equal("Original Album", result.Tag.Album);
            Assert.Equal(new[] { "Original Artist" }, result.Tag.Performers);

            var read = typeof(LocalAutoTagRunner).GetMethod("ReadRawTagValues", BindingFlags.NonPublic | BindingFlags.Static)!;
            var contexts = (List<string>)read.Invoke(null, [result, "." + extension, "CONTEXT"])!;
            Assert.Contains("Afrosounds", contexts);
            var personalStyle = (List<string>)read.Invoke(null, [result, "." + extension, "PERSONAL_STYLE"])!;
            Assert.Contains("Bongo Flava Rap", personalStyle);
            Assert.Contains("Alternative", personalStyle);
            var substyle = (List<string>)read.Invoke(null, [result, "." + extension, "SUBSTYLE"])!;
            Assert.Empty(substyle);
            foreach (var (name, expected) in new[]
                     {
                         ("SCENE", "Zilizopendwa"), ("LANGUAGE", "Swahili")
                     })
            {
                var values = (List<string>)read.Invoke(null, [result, "." + extension, name])!;
                Assert.Contains(expected, values);
            }

            // An empty enabled resolution clears the fields Genre Intelligence owns.
            Write(write, path, config, PersonalGenreResolver.Resolve(Array.Empty<GenreTagObservation>()));
            using var cleared = TagLib.File.Create(path);
            Assert.Empty(ReadGenres(cleared, extension));

            // A lock still decides the final genre, and the personal value is
            // still preserved alongside it.
            var locked = PersonalGenreResolver.Resolve(resolution.Observations, locks:
            [
                new PersonalGenreLock(1, "pop", ScopeType: "artist"),
                new PersonalGenreLock(1, "bongo-flava", ScopeType: "album"),
                new PersonalGenreLock(1, "reggae", ScopeType: "track")
            ]);
            Assert.Equal("Reggae", locked.PrimaryGenre);

            // Opting out of the write leaves the file alone.
            type.GetProperty("Tags")!.SetValue(config, new List<string>());
            Write(write, path, config, locked);
            using (var disabled = TagLib.File.Create(path))
            {
                Assert.Empty(ReadGenres(disabled, extension));
            }

            type.GetProperty("Tags")!.SetValue(config, new List<string> { "genre" });
            Write(write, path, config, locked);
            using var final = TagLib.File.Create(path);
            Assert.Equal(new[] { "Reggae", "My Personal Genre" }, ReadGenres(final, extension));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalPlatformIsOptInAndCannotBeReordered(bool enabled)
    {
        var type = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!;
        var config = JsonSerializer.Deserialize("{\"Platforms\":[\"genre-intelligence\",\"spotify\",\"lastfm\",\"genre-intelligence\"],\"GenreIntelligence\":{\"Enabled\":" + enabled.ToString().ToLowerInvariant() + "}}", type)!;
        var method = typeof(LocalAutoTagRunner).GetMethod("BuildEffectivePlatforms", BindingFlags.NonPublic | BindingFlags.Static)!;
        config = typeof(LocalAutoTagRunner).GetMethod("NormalizeConfig", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [config])!;
        var actual = (System.Collections.Generic.List<string>)method.Invoke(null, new object?[] { config, null })!;
        Assert.Equal(enabled ? new[] { "spotify", "lastfm", "genre-intelligence" } : new[] { "spotify", "lastfm" }, actual);
    }

    [Fact]
    public void OldProfilesDefaultToDisabled()
    {
        var type = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!;
        var config = JsonSerializer.Deserialize("{\"Platforms\":[\"spotify\"]}", type)!;
        var settings = type.GetProperty("GenreIntelligence")!.GetValue(config)!;
        Assert.False((bool)settings.GetType().GetProperty("Enabled")!.GetValue(settings)!);
        // Unrecognised file values are preserved by default, so enabling the stage
        // can never delete a tag the user wrote themselves.
        Assert.True((bool)settings.GetType().GetProperty("PreserveUnmappedTags")!.GetValue(settings)!);
    }

    /// <summary>
    /// Invokes the terminal writer with the plan it would build in a real run.
    /// </summary>
    private static void Write(MethodInfo writer, string path, object config, PersonalGenreResolution resolution)
    {
        var plan = GenreSemanticTagIo.PlanFields(resolution);
        writer.Invoke(null, [path, config, resolution, plan]);
    }

    /// <summary>
    /// Reads the genre values back the way the resolver reads them.
    ///
    /// An MP3 stores TCON as one separator-joined string, so TagLib returns
    /// "Bongo Flava, My Personal Genre" as a single value while FLAC and MP4
    /// return two. Splitting on the separator is what the AutoTag reader already
    /// does, so this keeps the assertion about the values rather than the
    /// container's storage quirk.
    /// </summary>
    private static IReadOnlyList<string> ReadGenres(TagLib.File file, string extension)
    {
        var values = new List<string>();
        foreach (var value in file.Tag.Genres)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (extension.TrimStart('.').Equals("mp3", StringComparison.OrdinalIgnoreCase))
            {
                values.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim()));
            }
            else
            {
                values.Add(value.Trim());
            }
        }

        return values;
    }

    private static void CreateSilentAudio(string path)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "0.1", path
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private static string LoadGenreMarkup()
    {
        var markup = File.ReadAllText(Path.Combine(ResolveRoot(), "DeezSpoTag.Web/Views/Shared/_GenreIntelligence.cshtml"));
        // Razor's own attributes are rewritten so the file parses as plain XML.
        return Regex.Replace(markup, @"\s(required|checked)(?=\s|/?>)", match => $" {match.Groups[1].Value}=\"{match.Groups[1].Value}\"");
    }

    private static string ResolveRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DeezSpoTag.Web/DeezSpoTag.Web.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
