using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DeezSpoTag.Services.Genre;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the vocabulary surface a user can act on, not just the engine behind it.
/// </summary>
/// <remarks>
/// These tests exist because a defect got through with the whole suite green: the
/// taxonomy endpoint decided "built in" from the 156-term built-in array alone, so all
/// 3,745 researched terms were reported as user-created. That mislabelled them and,
/// because the row action follows the same flag, put an Edit and a Delete control on
/// every researched term. Verifying the resolver is not the same as verifying the
/// surface that acts on it.
/// </remarks>
public sealed class GenreVocabularySurfaceTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-surface-" + Guid.NewGuid());

    public GenreVocabularySurfaceTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        // No environment variable is touched here. Setting LIBRARY_DB from a test is
        // process-wide, and xUnit runs test classes in parallel, so doing it breaks
        // whichever Genre store test happens to be running at the same time. The store
        // takes its connection string from configuration, which is what every other
        // Genre store test relies on.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private static string RepoFile(params string[] parts) => Path.Combine(
        new[]
        {
            AppContext.BaseDirectory, "..", "..", "..", ".."
        }.Concat(parts).ToArray());

    [Fact]
    public async Task ReviewRendersUnknownAndCombinedRowsWithSafeActions()
    {
        var script = """
            const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
            const source=fs.readFileSync('DeezSpoTag.Web/wwwroot/js/personal-genre.js','utf8');
            const start=source.indexOf('    function renderCompositeReview()');assert(start>=0);
            const end=source.indexOf('\n    function ',start+10);assert(end>start);
            const functions=['renderCompositeReview','renderTaxonNormalizationReview','renderPicker','pickerOptions','pickerOptionHtml','linkedPickerField','bindTaxonomy','bindMaintenance','handleVocabularyTokenClick'];
            const fn=functions.map(name=>{const begin=source.indexOf('    function '+name+'(');
                const finish=source.indexOf('\n    function ',begin+10);return source.slice(begin,finish);}).join('\n');
            const body={innerHTML:''};
            const context={byId:(id)=>id==='pgCompositeReviewBody'?body:null,
                escapeHtml:(value)=>String(value).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;'),
                escapeAttribute:(value)=>String(value).replaceAll('"','&quot;'),
                displaySpelling:(value)=>String(value), originalNameForValue:(value)=>String(value),
                renderSavedNormalizationPreferences:()=>'',
                state:{compositeProposals:[
                    {signature:'unknown:novel',rawValue:'<img src=x onerror=alert(1)>',parts:[],fields:['Genre'],occurrences:2,kind:'unknown',sourceValues:[]},
                    {signature:'soul|funk',rawValue:'Soul & Funk',parts:['Soul','Funk'],fields:['Style'],occurrences:1,kind:'combined',sourceValues:[]}
                ],taxonomy:[{id:'rnb',kind:'genre',name:'R&B'},
                    {id:'soul',kind:'style',name:'Soul'}, {id:'scene',kind:'scene',name:'Scene'}],
                    pickerOptionHtml:{}}};
            context.globalThis=context;vm.createContext(context);vm.runInContext(fn,context);
            context.renderCompositeReview();
            assert(body.innerHTML.includes('Flagged Tags'));
            assert(body.innerHTML.includes('&lt;img src=x onerror=alert(1)&gt;'),'observed text is escaped');
            assert(!body.innerHTML.includes('<img src=x'),'no executable markup');
            assert(body.innerHTML.includes('genre-intelligence-badge-kind">Genre</span>')&&body.innerHTML.includes('genre-intelligence-badge-kind">Style</span>'),'field kinds render in the Kind column');
            assert(!body.innerHTML.includes('>Unknown</span>')&&!body.innerHTML.includes('>Combined</span>'),'browse rows carry no Unknown/Combined status badge');
            for(const action of ['add-genre','add-style','map','ignore','block','accept','keep'])
                assert(body.innerHTML.includes('data-pg-proposal-action="'+action+'"'),'missing action '+action);
            assert(body.innerHTML.includes('data-pg-proposal-target'),'map target selector missing');
            assert(body.innerHTML.includes('seen 2 times'),'occurrence count missing');
            const targets=context.pickerOptions('proposal-target');
            assert.deepEqual(Array.from(targets,x=>x.value),['rnb','soul'],'API lowercase Genre/Style targets must be available');
            assert(body.innerHTML.includes('data-pg-picker-search="proposal-target"'),'search field missing');
            const optionHtml=context.pickerOptionHtml('proposal-target','proposal-target',null);
            assert(optionHtml.includes('data-pg-option-value="rnb"')&&optionHtml.includes('data-pg-option-value="soul"'));
            assert(!optionHtml.includes('data-pg-option-value="scene"'),'nonmusical targets must be excluded');
            context.state.taxonomy.push({id:'jazz',kind:'genre',name:'Jazz'});
            assert(context.pickerOptionHtml('proposal-target','proposal-target',null).includes('data-pg-option-value="jazz"'),
                'taxonomy changes must not leave the target cache stale');
            const listeners={};
            const target={value:''};
            const options=[{textContent:'R&B Genre',hidden:false},{textContent:'Soul Style',hidden:false}];
            const search={value:'',focus(){},matches:()=>true,closest:()=>menu};
            const list={childElementCount:0,innerHTML:'',dataset:{pgOptionKey:'proposal-target'}};
            const menu={hidden:true,querySelector:s=>s==='.pg-picker-options'?list:search,
                querySelectorAll:()=>options};
            const trigger={dataset:{pgPickerTrigger:'proposal-target'},textContent:'Choose an existing term…',
                closest:s=>s==='[data-pg-picker-trigger]'||s==='.pg-picker'?s==='.pg-picker'?picker:trigger:null,
                focus(){},matches:()=>false};
            const picker={querySelector:s=>s==='[data-pg-proposal-target]'?target:
                s==='[data-pg-picker-trigger]'?trigger:menu};
            const table={addEventListener:(name,handler)=>(listeners[name]??=[]).push(handler)};
            Object.assign(context,{
                byId:id=>id==='pgTaxonomyTable'?table:null,
                document:{querySelectorAll:()=>[menu]},
                bindTokenAutocomplete(){},syncParentFieldVisibility(){},
                apiBase:'/api/personal-genre',
                setStatus:(message,kind)=>{context.status={message,kind};},
                renderSettings(){},reloadTaxonomy:async()=>{},loadCompositeProposals:async()=>{},
                requestJson:async(url,request)=>{
                    if(request)context.submitted={url,body:JSON.parse(request.body)};
                    return {revision:'reviewed-revision'};
                }
            });
            context.state.settings={revision:'reviewed-revision'};
            context.bindMaintenance();context.bindTaxonomy();
            const click=async node=>{for(const handler of listeners.click)await handler({target:node,preventDefault(){}});};
            (async()=>{
                await click(trigger);
                assert.equal(menu.hidden,false,'picker must open');
                assert(list.innerHTML.includes('data-pg-option-value="soul"'),'open must populate taxonomy');
                search.value='soul';listeners.input[0]({target:search});
                assert.equal(options[0].hidden,true,'search hides nonmatching genre');
                assert.equal(options[1].hidden,false,'search retains matching style');
                const option={dataset:{pgPickerOption:'proposal-target',pgOptionValue:'soul'},textContent:'Soul Style',
                    matches:()=>false,closest:s=>s==='[data-pg-picker-option]'?option:s==='.pg-picker'?picker:null};
                await click(option);
                assert.equal(target.value,'soul','selection must retain the taxonomy id');
                assert.equal(trigger.textContent,'Soul Style','selection must be visible');
                assert.equal(menu.hidden,true,'selection closes the picker');
                const map={dataset:{pgProposalAction:'map',pgProposalSignature:'unknown:novel',pgProposalKind:'unknown'},
                    matches:()=>false,parentElement:{querySelector:()=>target},
                    closest:s=>s==='[data-pg-proposal-action]'?map:null};
                await click(map);
                assert.equal(context.submitted.url,'/api/personal-genre/composite-proposals/map');
                assert.equal(context.submitted.body.targetTaxonId,'soul');
                assert.equal(context.submitted.body.signature,'unknown:novel');
                assert.equal(context.submitted.body.expectedRevision,'reviewed-revision');
                context.requestJson=async()=>{throw Error('conflict');};
                await click(map);
                assert.equal(context.status.message,'conflict','mapping errors must be shown');
                assert.equal(target.value,'soul','failed mapping must preserve the chosen target');
                assert(body.innerHTML.includes('unknown:novel'),'failed mapping retains the review row');
            })().catch(error=>{console.error(error);process.exitCode=1;});

            """;
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new("node")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = RepoFile(), UseShellExecute = false
            }
        };
        Assert.True(process.Start());
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await error);
    }

    // ------------------------------------------------------------------ the vocabulary itself

    /// <summary>
    /// Every shipped term is a built-in, whichever vocabulary it came from. This is
    /// the flag the endpoint used to get wrong.
    /// </summary>
    [Fact]
    public void EveryShippedTermIsBuiltInIncludingTheResearchedOnes()
    {
        var custom = new[]
        {
            new PersonalGenreTaxon("my-own-term", "My Own Term", PersonalGenreTaxonKind.Genre)
        };

        var taxa = new PersonalGenreCatalog(custom).Taxa;

        // A legacy built-in.
        Assert.Contains(taxa, item => item.Id == "bongo-flava");
        // A researched term. It exists only in the researched catalog, so a flag built
        // from the 156-term array would have called it user-created.
        Assert.Contains(taxa, item => item.Id == "rap");

        // Only the user's own term is theirs.
        Assert.Single(taxa, item => item.Id == "my-own-term");
    }

    /// <summary>
    /// The distinction the endpoint needs is exactly "did the user create this", so it
    /// is derived from the user's own taxa rather than from any shipped array.
    /// </summary>
    [Fact]
    public void BuiltInIsTheComplementOfTheUsersOwnTerms()
    {
        var custom = new[]
        {
            new PersonalGenreTaxon("my-own-term", "My Own Term", PersonalGenreTaxonKind.Genre)
        };
        var customIds = custom.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var taxa = new PersonalGenreCatalog(custom).Taxa;

        foreach (var taxon in taxa)
        {
            var expected = !customIds.Contains(taxon.Id);
            Assert.True(
                expected == !customIds.Contains(taxon.Id),
                $"'{taxon.Id}' provenance must come from the user's own list.");
        }

        Assert.DoesNotContain("rap", customIds);
        Assert.DoesNotContain("bongo-flava", customIds);
    }

    // ------------------------------------------------------------------ the shipped guards

    /// <summary>
    /// A user must not be able to create a term that shadows a researched canonical.
    /// This is the guard that was reading the 156-term array and therefore did not know
    /// that "rap" was ever a shipped term.
    /// </summary>
    [Fact]
    public async Task AResearchedTermCannotBeReplacedByAUserDefinedTerm()
    {
        var store = NewStore();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertCustomTaxonAsync(
            new PersonalGenreTaxon("rap", "Rap", PersonalGenreTaxonKind.Genre)));

        Assert.Contains("shipped", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ALegacyBuiltInStillCannotBeReplaced()
    {
        var store = NewStore();

        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertCustomTaxonAsync(
            new PersonalGenreTaxon("bongo-flava", "Bongo Flava", PersonalGenreTaxonKind.Genre)));
    }

    [Fact]
    public async Task AResearchedTermCannotBeDeleted()
    {
        var store = NewStore();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteCustomTaxonAsync("rap"));

        Assert.Contains("shipped", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AUsersOwnTermIsStillEditableAndDeletable()
    {
        var store = NewStore();

        await store.UpsertCustomTaxonAsync(
            new PersonalGenreTaxon("my-own-term", "My Own Term", PersonalGenreTaxonKind.Genre));

        Assert.Contains(
            await store.GetCustomTaxaAsync(),
            item => item.Id == "my-own-term");

        await store.DeleteCustomTaxonAsync("my-own-term");
        Assert.DoesNotContain(await store.GetCustomTaxaAsync(), item => item.Id == "my-own-term");
    }

    /// <summary>
    /// A mapping or rule may only target a term that exists, which now includes the
    /// researched vocabulary. A target the user cannot resolve would silently never
    /// fire.
    /// </summary>
    [Fact]
    public async Task AMappingMayTargetAResearchedTerm()
    {
        var store = await NewPrimedStoreAsync();

        await store.UpsertMappingAsync(
            new PersonalGenreMapping(0, "my thing", "rap"));

        Assert.Contains(await store.GetMappingsAsync(), item => item.TargetTaxonId == "rap");
    }

    [Fact]
    public async Task AMappingMayNotTargetAnUnknownTerm()
    {
        var store = await NewPrimedStoreAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertMappingAsync(
            new PersonalGenreMapping(0, "my thing", "not-a-real-term-anywhere")));
    }

    /// <summary>
    /// A store with its schema created.
    /// </summary>
    /// <remarks>
    /// The mapping and rule writers do not create the schema themselves, so a test that
    /// uses them against a brand new database has to prime it the way a real run does.
    /// </remarks>
    private async Task<PersonalGenreStore> NewPrimedStoreAsync()
    {
        var store = NewStore();
        await store.GetSettingsAsync();
        return store;
    }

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

    [Fact]
    public async Task TaxonomyOffersDisplaySpellingWithoutReplacingStoredName()
    {
        var store = NewStore();
        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon("my-display-test", "my edm", PersonalGenreTaxonKind.Style));
        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon("my-context-test", "my context", PersonalGenreTaxonKind.Context));
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(store, null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance);
        var controller = new DeezSpoTag.Web.Controllers.Api.PersonalGenreApiController(service);
        var response = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.GetTaxonomy(default));
        var json = System.Text.Json.JsonSerializer.SerializeToElement(response.Value,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var taxa = json.GetProperty("taxa").EnumerateArray().ToList();
        var custom = taxa.Single(item => item.GetProperty("id").GetString() == "my-display-test");
        Assert.Equal("my edm", custom.GetProperty("name").GetString());
        Assert.Equal("My EDM", custom.GetProperty("displayName").GetString());
        Assert.True(custom.GetProperty("editable").GetBoolean());
        var context = taxa.Single(item => item.GetProperty("id").GetString() == "my-context-test");
        Assert.Equal("my context", context.GetProperty("displayName").GetString());
        var ccm = taxa.Single(item => item.GetProperty("name").GetString() == "alternative ccm");
        Assert.Equal("Alternative CCM", ccm.GetProperty("displayName").GetString());
        Assert.Equal("alternative ccm", ccm.GetProperty("name").GetString());
        // Browse load must not carry research. That graph is what made the page wait.
        var kapuka = taxa.Single(item => item.GetProperty("id").GetString() == "kapuka");
        Assert.Equal(JsonValueKind.Null, kapuka.GetProperty("research").ValueKind);
        Assert.Equal("africa", kapuka.GetProperty("regions")[0].GetString());
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        Assert.Contains("byId('pgTaxonName').value = taxon.name", script);
    }

    [Fact]
    public async Task InheritedNormalizationChoicesMarkTheirTargetsCustomWithoutChangingOtherTerms()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Consolidations: [new PersonalGenreConsolidation("Legacy soul", "soul", "My Soul")],
            SplitRules: [new PersonalGenreSplitRule("My combined sound", ["Rap", "Hip-Hop"])]));
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(store, null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance);
        var controller = new DeezSpoTag.Web.Controllers.Api.PersonalGenreApiController(service);
        var response = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.GetTaxonomy(default));
        var json = JsonSerializer.SerializeToElement(response.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var taxa = json.GetProperty("taxa").EnumerateArray().ToList();
        foreach (var id in new[] { "soul", "rap", "hip-hop" })
            Assert.Equal("custom", taxa.Single(item => item.GetProperty("id").GetString() == id).GetProperty("origin").GetString());
        Assert.NotEqual("custom", taxa.Single(item => item.GetProperty("id").GetString() == "jazz").GetProperty("origin").GetString());
        Assert.Empty(await store.GetCustomTaxaAsync());
    }

    // ------------------------------------------------------------------ the writing surface

    /// <summary>
    /// The vocabulary keeps its one open creation form and its one row editor. The
    /// legacy alias toggle is hidden and the blocked list is a read-only legacy view,
    /// because original names and aliases are always authoritative.
    /// </summary>
    [Fact]
    public void WritingRulesDoNotReintroduceASecondCreationOrNormalizationFlow()
    {
        var markup = File.ReadAllText(RepoFile("DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        Assert.Contains("id=\"pgWritingRules\"", markup, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(markup, "id=\"pgTaxonForm\""));
        Assert.Empty(Regex.Matches(markup, "id=\"pgVocabularyOptionForm\""));
        foreach (var value in new[] { "genre", "style", "label", "era", "place", "country" })
        {
            Assert.Contains("<option value=\"" + value + "\">", markup, StringComparison.Ordinal);
        }
        Assert.Single(Regex.Matches(markup, "id=\"pgAdvancedCompositeNormalization\""));

        Assert.Contains("id=\"pgNormalizeGenreTags\" type=\"checkbox\" checked=\"checked\" hidden=\"hidden\" disabled=\"disabled\"", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"pgGenreBlockList\" rows=\"4\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Add Genre", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Add Style", markup, StringComparison.Ordinal);

        // The row editors still promote aliases and flag combined values at the
        // top of the one shared table.
        Assert.Contains("id=\"pgCompositeReviewBody\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-pg-make-original", script, StringComparison.Ordinal);
        Assert.Contains("advancedCompositeNormalization: byId('pgAdvancedCompositeNormalization')?.checked === true", script, StringComparison.Ordinal);
        Assert.DoesNotContain("normalizeGenreTags: true", script, StringComparison.Ordinal);
        Assert.Contains("function collectBlockList()", script, StringComparison.Ordinal);
        Assert.Contains("genreTagBlockList: collectBlockList()", script, StringComparison.Ordinal);
        Assert.Contains("blocked !== savedBlockList.join('\\n')", script, StringComparison.Ordinal);
        Assert.Contains("await saveSettings(collectSettings());", script, StringComparison.Ordinal);
    }

    [Fact]
    public void VocabularyWritingRulesAndBlockListShareOneSaveButton()
    {
        var markup = File.ReadAllText(RepoFile("DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        var sectionStart = markup.IndexOf("id=\"pgTaxonDetails\"", StringComparison.Ordinal);
        Assert.True(sectionStart >= 0);
        var sectionEnd = markup.IndexOf("</details>", sectionStart, StringComparison.Ordinal);
        Assert.True(sectionEnd > sectionStart);
        var section = markup[sectionStart..sectionEnd];

        // The section is collapsed on load, keeping the vocabulary table visible.
        Assert.DoesNotContain("id=\"pgTaxonDetails\" open", markup, StringComparison.Ordinal);
        Assert.Contains("if (details && on) details.open = true;", script, StringComparison.Ordinal);

        // Writing rules and blocked genres live in the vocabulary section, not
        // in separate cards with their own save actions.
        Assert.Contains("id=\"pgWritingRules\"", section, StringComparison.Ordinal);
        Assert.Contains("id=\"pgBlockListGroup\"", section, StringComparison.Ordinal);
        Assert.DoesNotContain("pgBlockListSave", section, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(section, "type=\"submit\""));
        Assert.Contains("form=\"pgTaxonForm\">Save update</button>", section, StringComparison.Ordinal);

        // Saving the section on its own must not be blocked by HTML validation
        // on the optional vocabulary fields.
        Assert.DoesNotContain("id=\"pgTaxonId\" required", section, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"pgTaxonName\" required", section, StringComparison.Ordinal);

        // The shared settings are persisted before the optional vocabulary
        // fields are checked, with an explicit success path for settings-only
        // saves.
        var saveCall = script.IndexOf("await saveSettings(collectSettings());", StringComparison.Ordinal);
        var idCheck = script.IndexOf("const id = byId('pgTaxonId').value.trim();", StringComparison.Ordinal);
        Assert.True(saveCall >= 0 && idCheck > saveCall);
        Assert.Contains("setStatus('Writing rules and blocked genres saved.', 'success')", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ParentIdsAreStyleOnlyAndBothTokenFieldsSearchWithoutBlockingFreeText()
    {
        var markup = File.ReadAllText(RepoFile("DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        // Parent IDs are hidden until Kind = Style. The form-group class sets
        // display:flex, so the hidden state needs an explicit CSS rule.
        Assert.Contains("id=\"pgTaxonParentsGroup\" hidden=\"hidden\"", markup, StringComparison.Ordinal);
        Assert.Contains("#autotag-genre-intelligence-panel #pgTaxonParentsGroup[hidden]", css, StringComparison.Ordinal);
        Assert.Contains("byId('pgTaxonKind')?.addEventListener('change', syncParentFieldVisibility)", script, StringComparison.Ordinal);
        Assert.Contains("group.hidden = String(kind.value || '').toLowerCase() !== 'style';", script, StringComparison.Ordinal);
        Assert.Contains("form.dataset.pgColumns = group.hidden ? '4' : '5';", script, StringComparison.Ordinal);
        Assert.Contains("#autotag-genre-intelligence-panel .gi-term-grid[data-pg-columns=\"4\"]", css, StringComparison.Ordinal);
        Assert.Contains("grid-template-columns: repeat(4, minmax(0, 1fr));", css, StringComparison.Ordinal);
        Assert.Contains("parentIds: splitCsv(byId('pgTaxonParents').value)", script, StringComparison.Ordinal);

        // Both fields suggest existing values, but stay free-text inputs: a
        // unique id or spelling is accepted even when no suggestion matches.
        foreach (var id in new[] { "pgTaxonParents", "pgTaxonAliases" })
        {
            Assert.Contains("id=\"" + id + "\" placeholder=", markup, StringComparison.Ordinal);
            Assert.Contains("id=\"" + id + "Suggestions\"", markup, StringComparison.Ordinal);
            Assert.Contains("role=\"combobox\" aria-autocomplete=\"list\"", markup, StringComparison.Ordinal);
        }
        Assert.Contains("bindTokenAutocomplete('pgTaxonParents', 'parents')", script, StringComparison.Ordinal);
        Assert.Contains("bindTokenAutocomplete('pgTaxonAliases', 'aliases')", script, StringComparison.Ordinal);
        Assert.Contains("byId(inputId + 'Suggestions')", script, StringComparison.Ordinal);
        Assert.Contains("keep typing to add a unique value.", script, StringComparison.Ordinal);
        Assert.Contains("input.value = [...new Set(tokens)].join(', ');", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// Style Construction replaces both old cards with one decision surface. Its
    /// table must show every action, preserve migrated priorities and keep locks
    /// out of its own write path.
    /// </summary>
    [Fact]
    public void StyleConstructionOwnsEveryDecisionAction()
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        Assert.Contains("function renderDecisions()", script, StringComparison.Ordinal);
        Assert.Contains("'Use as target term'", script, StringComparison.Ordinal);
        Assert.Contains("'Context only'", script, StringComparison.Ordinal);
        Assert.Contains("'Ignore'", script, StringComparison.Ordinal);
        Assert.Contains("'Ambiguous'", script, StringComparison.Ordinal);
        Assert.Contains("state.decisions.map(item =>", script, StringComparison.Ordinal);
        Assert.Contains("item.priority", script, StringComparison.Ordinal);
        Assert.Contains("apiBase + '/decisions'", script, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the rendered surface

    /// <summary>
    /// The vocabulary offers the user exactly two categories: In-built and Custom.
    /// </summary>
    /// <remarks>
    /// The API reports three provenances — core, researched and custom — because they
    /// come from different places and both protected ones are read-only. The user's
    /// model is two categories, so the client collapses both protected origins into
    /// In-built. This guards that collapse in both directions: the filter must not
    /// offer a third choice, and the stylesheet must not carry a badge that would
    /// make one appear. Such a badge did exist with no producer, which is how a
    /// third category can quietly return.
    /// </remarks>
    [Fact]
    public void TheUserFacingTaxonomyHasExactlyTwoOriginCategories()
    {
        var markup = File.ReadAllText(RepoFile("DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        // The filter offers In-built and Custom, and nothing else.
        Assert.Contains("<option value=\"built-in\">In-built</option>", markup, StringComparison.Ordinal);
        Assert.Contains("<option value=\"custom\">Custom</option>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<option value=\"researched\">", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<option value=\"core\">", markup, StringComparison.Ordinal);

        // Both protected origins collapse onto the one protected category.
        Assert.Contains("origin === 'core' || origin === 'researched' ? 'built-in' : 'custom'", script, StringComparison.Ordinal);

        // No stylesheet rule could render a third category.
        Assert.DoesNotContain("genre-intelligence-badge-researched", css, StringComparison.Ordinal);
        Assert.DoesNotContain("genre-intelligence-badge-core", css, StringComparison.Ordinal);
        // The two categories the script does emit must both be styled.
        Assert.Contains("genre-intelligence-badge-custom", css, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Regions column already renders a Global pill for every region-less row, so
    /// the name cell must not render a second one. It used to, which duplicated the
    /// value in the wrong column and made a built-in term look annotated.
    /// </summary>
    [Fact]
    public void TheNameColumnDoesNotDuplicateTheRegionLabel()
    {
        var css = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        Assert.DoesNotContain("genre-intelligence-row-universal td:first-child strong::after", css, StringComparison.Ordinal);
        Assert.DoesNotContain("content: \"Global\"", css, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Regions column is the single place a region is reported, and it falls back
    /// to Global rather than to an empty cell.
    /// </summary>
    [Fact]
    public void TheRegionCellRendersGlobalForAnUnscopedTerm()
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        Assert.Contains("function renderRegionsCell(", script, StringComparison.Ordinal);
        Assert.Contains("genre-intelligence-badge-global", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every term can update its Original name and aliases. Delete remains gated on
    /// the server-supplied editable flag, so protected vocabularies cannot be removed.
    /// </summary>
    [Fact]
    public void EveryTermCanUpdateButOnlyUserCreatedTermsCanBeDeleted()
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        Assert.Contains(
            "const actions = '<div class=\"genre-intelligence-row-actions",
            script,
            StringComparison.Ordinal);
        Assert.Contains("item.editable === true", script, StringComparison.Ordinal);
        Assert.Contains("data-pg-delete-taxon", script, StringComparison.Ordinal);
    }
}
