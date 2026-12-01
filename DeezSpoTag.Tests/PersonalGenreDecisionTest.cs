using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the unified Style Construction decision model: the one-time move of
/// mappings and rules into it, CRUD, precedence, and the fixed UI API shape.
/// The existing mapping/rule behaviour is the baseline, so these tests pin the
/// old outcomes as well as the new storage shape.
/// </summary>
public sealed class PersonalGenreDecisionTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-decisions-" + Guid.NewGuid());

    public PersonalGenreDecisionTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }

        GC.SuppressFinalize(this);
    }

    private PersonalGenreStore CreateStore(string name = "library.db")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();
        return new PersonalGenreStore(configuration);
    }

    private PersonalGenreService CreateService(PersonalGenreStore store, string name = "library.db")
        => CreateService(store, name, null);

    private PersonalGenreService CreateService(PersonalGenreStore store, string name, Action? beforeCommitFailure,
        DeezSpoTag.Services.Genre.GenreNormalizationProvider? provider = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();
        var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        return new PersonalGenreService(
            store, repository, NullLogger<PersonalGenreService>.Instance,
            normalizationProvider: provider,
            beforeCommitFailure: beforeCommitFailure);
    }

    /// <summary>
    /// A database from before decisions existed, with a provider-era source
    /// column that is not a file field and must not become an input filter.
    /// </summary>
    private async Task CreateLegacyDatabaseAsync(string name)
    {
        await using var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, name));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE personal_genre_mapping (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                match_value TEXT NOT NULL,
                target_taxon_id TEXT NOT NULL,
                source TEXT,
                priority INTEGER NOT NULL DEFAULT 100,
                enabled INTEGER NOT NULL DEFAULT 1,
                action TEXT NOT NULL DEFAULT 'map');
            CREATE TABLE personal_genre_rule (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                match_value TEXT NOT NULL,
                target_taxon_id TEXT NOT NULL,
                source TEXT,
                priority INTEGER NOT NULL DEFAULT 1000,
                enabled INTEGER NOT NULL DEFAULT 1);
            INSERT INTO personal_genre_mapping (match_value, target_taxon_id, source, priority, enabled, action)
                VALUES ('Afrosounds', 'bongo-flava', 'audiomack', 500, 1, 'contextonly');
            INSERT INTO personal_genre_rule (match_value, target_taxon_id, source, priority, enabled)
                VALUES ('Latin Urban', 'reggaeton', 'spotify', 900, 0);
            """;
        await command.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------- migration

    [Fact]
    public async Task Migration_MovesMappingsAndRulesIntoDecisionsOnce()
    {
        await CreateLegacyDatabaseAsync("migrate.db");
        var store = CreateStore("migrate.db");

        var decisions = await store.GetDecisionsAsync();
        Assert.Equal(2, decisions.Count);

        var mapping = Assert.Single(decisions, item => item.Origin == "mapping");
        Assert.Equal(1, mapping.Id);
        Assert.Equal("Afrosounds", mapping.SourceValue);
        Assert.Equal("bongo-flava", mapping.TargetTaxonId);
        Assert.Null(mapping.InputField);
        Assert.Equal(500, mapping.Priority);
        Assert.True(mapping.Enabled);
        Assert.Equal(PersonalGenreMappingAction.ContextOnly, mapping.Action);

        var rule = Assert.Single(decisions, item => item.Origin == "rule");
        // Mapping ids are preserved; rule ids are offset past them so the two
        // former id spaces cannot collide in one table.
        Assert.Equal(2, rule.Id);
        Assert.Equal("Latin Urban", rule.SourceValue);
        Assert.Equal("reggaeton", rule.TargetTaxonId);
        Assert.Equal(900, rule.Priority);
        Assert.False(rule.Enabled);
        Assert.Equal(PersonalGenreMappingAction.Map, rule.Action);

        Assert.True(await store.HasMigrationAsync(PersonalGenreStore.DecisionMigrationName));

        // The compatibility views still show exactly what they showed before.
        Assert.Equal("Afrosounds", Assert.Single(await store.GetMappingsAsync()).MatchValue);
        Assert.Equal("Latin Urban", Assert.Single(await store.GetRulesAsync()).MatchValue);

        // A second instance does not re-import the legacy rows.
        var again = CreateStore("migrate.db");
        Assert.Equal(2, (await again.GetDecisionsAsync()).Count);

        // And the legacy data itself is left in place as the migration record.
        await using var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "migrate.db"));
        await connection.OpenAsync();
        await using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT source FROM personal_genre_mapping WHERE id = 1;";
        Assert.Equal("audiomack", (string)(await probe.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Migration_IsAMarkerNotARepeatedImportAfterTheUserEditsDecisions()
    {
        await CreateLegacyDatabaseAsync("marker.db");
        var store = CreateStore("marker.db");
        var decisions = await store.GetDecisionsAsync();
        await store.DeleteDecisionAsync(decisions[0].Id);

        var recreated = CreateStore("marker.db");
        Assert.Single(await recreated.GetDecisionsAsync());
    }

    // ------------------------------------------------------------------ CRUD

    [Fact]
    public async Task UnknownReview_AddMapIgnoreAndBlock_CommitAndSurviveReopen()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string unknownSignature = "unknown:novelty term";

        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            unknownSignature, "Novelty Term", [], Kind: "unknown"));
        Assert.True(await service.AddUnknownAsTaxonAsync(
            unknownSignature, DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre));
        Assert.Single(await CreateStore().GetCustomTaxaAsync());
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));

        const string mapSignature = "unknown:other novelty";
        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            mapSignature, "Other Novelty", [], Kind: "unknown"));
        var target = (await store.GetCustomTaxaAsync()).Single();
        Assert.True(await service.MapUnknownToTaxonAsync(mapSignature, target.Id));
        Assert.Contains((await CreateStore().GetSettingsAsync()).Consolidations!,
            item => item.SourceValue == "Other Novelty" && item.TargetTaxonId == target.Id);

        const string ignoreSignature = "unknown:ignored novelty";
        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            ignoreSignature, "Ignored Novelty", [], Kind: "unknown"));
        Assert.True(await service.IgnoreCompositeProposalAsync(ignoreSignature));
        Assert.Single(await store.GetCompositeProposalsAsync("ignored"));
        Assert.False((await CreateStore().GetSettingsAsync()).GenreTagBlockList?.Contains("Ignored Novelty") ?? false);

        const string blockSignature = "unknown:blocked novelty";
        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            blockSignature, "Blocked Novelty", [], Kind: "unknown"));
        Assert.True(await service.BlockProposalAsync(blockSignature));
        Assert.Contains("Blocked Novelty", (await CreateStore().GetSettingsAsync()).GenreTagBlockList!);
        Assert.Single(await store.GetCompositeProposalsAsync("blocked"));
    }

    [Fact]
    public async Task MapThroughController_RejectsStaleRevisionWithoutChangingProposalOrSettings()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new DeezSpoTag.Web.Controllers.Api.PersonalGenreApiController(service);
        const string signature = "unknown:controller map term";
        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            signature, "Controller Map Term", [], Kind: "unknown"));
        var target = new DeezSpoTag.Services.Genre.PersonalGenreTaxon(
            "custom-controller-target", "Controller Target", DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre);
        await store.UpsertCustomTaxonAsync(target);

        var newerSettings = (await store.GetSettingsAsync()) with { MaxGenres = 7 };
        await store.SaveSettingsAsync(newerSettings);
        var request = new DeezSpoTag.Web.Controllers.Api.PersonalGenreCompositeProposalDecision
        {
            Signature = signature, TargetTaxonId = target.Id, ExpectedRevision = "stale"
        };

        var result = await controller.MapUnknown(request, CancellationToken.None);
        Assert.IsType<ConflictObjectResult>(result);

        Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal(7, (await CreateStore().GetSettingsAsync()).MaxGenres);
        Assert.Empty((await CreateStore().GetSettingsAsync()).Consolidations ?? []);
    }

    [Fact]
    public async Task AddThroughController_ReportsValidationAndStaleProposalFailures()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new DeezSpoTag.Web.Controllers.Api.PersonalGenreApiController(service);
        const string signature = "unknown:controller add term";
        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            signature, "Controller Add Term", [], Kind: "unknown"));

        var duplicate = new DeezSpoTag.Web.Controllers.Api.PersonalGenreCompositeProposalDecision
        {
            Signature = signature
        };
        await store.UpsertCustomTaxonAsync(new DeezSpoTag.Services.Genre.PersonalGenreTaxon(
            "custom-existing", "Controller Add Term", DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre));
        Assert.IsType<BadRequestObjectResult>(
            await controller.AddUnknownAsGenre(duplicate, CancellationToken.None));
        Assert.Single(await store.GetCompositeProposalsAsync("pending"));

        var stale = new DeezSpoTag.Web.Controllers.Api.PersonalGenreCompositeProposalDecision
        {
            Signature = "unknown:missing", ExpectedRevision = await store.GetSettingsRevisionAsync()
        };
        Assert.IsType<NotFoundResult>(await controller.AddUnknownAsStyle(stale, CancellationToken.None));
    }

    [Fact]
    public async Task InjectedCommitFailure_RollsBackAddMapAndBlockWithoutChangingTheCache()
    {
        var store = CreateStore();
        var provider = new DeezSpoTag.Services.Genre.GenreNormalizationProvider(
            store, NullLogger<DeezSpoTag.Services.Genre.GenreNormalizationProvider>.Instance);
        var cached = await provider.RefreshAsync();
        var failed = CreateService(store, "", () => throw new InvalidOperationException("inject"), provider);
        var target = new DeezSpoTag.Services.Genre.PersonalGenreTaxon(
            "custom-rollback-target", "Rollback Target", DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre);
        await store.UpsertCustomTaxonAsync(target);

        const string blockSignature = "unknown:rollback block";
        const string addSignature = "unknown:rollback add";
        const string mapSignature = "unknown:rollback map";
        foreach (var signature in new[] { blockSignature, addSignature, mapSignature })
        {
            await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
                signature, "Rollback " + signature.Split(' ').Last(), [], Kind: "unknown"));
        }

        var before = await store.GetSettingsAsync();
        var customBefore = (await store.GetCustomTaxaAsync()).Count;
        var revision = await store.GetSettingsRevisionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.BlockProposalAsync(blockSignature, revision));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.AddUnknownAsTaxonAsync(
            addSignature, DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre, revision));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.MapUnknownToTaxonAsync(
            mapSignature, target.Id, revision));

        var after = await CreateStore().GetSettingsAsync();
        Assert.Equal(before.GenreTagBlockList?.Count ?? 0, after.GenreTagBlockList?.Count ?? 0);
        Assert.Equal(before.Consolidations?.Count ?? 0, after.Consolidations?.Count ?? 0);
        Assert.Equal(customBefore, (await CreateStore().GetCustomTaxaAsync()).Count);
        Assert.Equal(3, (await store.GetCompositeProposalsAsync("pending")).Count);
        Assert.Empty(await store.GetCompositeProposalsAsync("blocked"));
        Assert.Empty(await store.GetCompositeProposalsAsync("accepted"));
        Assert.Same(cached, provider.Current);
    }

    [Fact]
    public async Task RealJsBlockAction_BindsToControllerRequestAndCommitsTheDecision()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new DeezSpoTag.Web.Controllers.Api.PersonalGenreApiController(service);
        const string signature = "unknown:js block term";
        await store.UpsertCompositeProposalAsync(new DeezSpoTag.Services.Genre.PersonalGenreCompositeProposal(
            signature, "JS Block Term", [], Kind: "unknown"));
        var revision = await store.GetSettingsRevisionAsync();

        var script = """
            const fs=require('fs'),vm=require('vm');
            const source=fs.readFileSync('DeezSpoTag.Web/wwwroot/js/personal-genre.js','utf8');
            const start=source.indexOf('    function bindMaintenance()');
            const end=source.indexOf('\n    function ',start+10);
            const listeners={};
            const table={addEventListener:(name,handler)=>{listeners[name]=handler;}};
            const context={
              apiBase:'/api/personal-genre',
              byId:(id)=>id==='pgTaxonomyTable'?table:null,
              bindTokenAutocomplete:()=>{},syncParentFieldVisibility:()=>{},
              state:{settings:{revision:'REVISION'}},
              requestJson:async(url,options)=>{if(url.endsWith('/settings'))return {revision:'REVISION'};
                if(url.includes('/composite-proposals/')){context.captured={url,body:JSON.parse(options.body)};return {};}
                return [];},
              renderSettings:()=>{},reloadTaxonomy:async()=>{},loadCompositeProposals:async()=>{},
              setStatus:(m,e)=>{context.status={message:m,error:e};}
            };
            context.globalThis=context;vm.createContext(context);vm.runInContext(source.slice(start,end),context);
            context.bindMaintenance();
            const button={dataset:{pgProposalAction:'block',pgProposalSignature:'SIGNATURE',pgProposalKind:'unknown'},
              closest(selector){return selector==='[data-pg-proposal-action]'?this:null;},parentElement:null};
            (async()=>{await listeners.click({target:button,preventDefault(){}});
              process.stdout.write(JSON.stringify(context.captured));})();
            """.Replace("REVISION", revision).Replace("SIGNATURE", signature);
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new("node")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = RepoRootForTests(), UseShellExecute = false
            }
        };
        Assert.True(process.Start());
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await error + output);

        using var captured = JsonDocument.Parse(output);
        var request = captured.RootElement.GetProperty("body")
            .Deserialize<DeezSpoTag.Web.Controllers.Api.PersonalGenreCompositeProposalDecision>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(signature, request.Signature);
        Assert.Equal(revision, request.ExpectedRevision);
        Assert.IsType<OkResult>(await controller.BlockProposal(request, CancellationToken.None));
        Assert.Single(await store.GetCompositeProposalsAsync("blocked"));
        Assert.Contains("JS Block Term", (await CreateStore().GetSettingsAsync()).GenreTagBlockList!);
    }

    private static string RepoRootForTests() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", ".."));

    [Fact]
    public async Task Decisions_CreateUpdateAndDeleteThroughOneTable()
    {
        var store = CreateStore();
        var created = await store.UpsertDecisionAsync(new PersonalGenreDecision(
            0, " My Mix ", "hip-hop", PersonalGenreTaxonKind.Style, 250, true,
            PersonalGenreMappingAction.Map));
        Assert.True(created.Id > 0);
        Assert.Equal("My Mix", created.SourceValue);

        var updated = await store.UpsertDecisionAsync(created with
        {
            TargetTaxonId = null,
            InputField = null,
            Action = PersonalGenreMappingAction.Ignore,
            Priority = 300,
            Enabled = false
        });
        Assert.Equal(created.Id, updated.Id);

        var stored = Assert.Single(await store.GetDecisionsAsync());
        Assert.Equal(updated, stored);
        Assert.Equal(PersonalGenreMappingAction.Ignore, stored.Action);
        Assert.Null(stored.TargetTaxonId);
        Assert.Equal(300, stored.Priority);
        Assert.False(stored.Enabled);

        // The compatibility view follows the same row.
        Assert.Equal(updated.Id, Assert.Single(await store.GetMappingsAsync()).Id);

        await store.DeleteDecisionAsync(created.Id);
        Assert.Empty(await store.GetDecisionsAsync());
        Assert.Empty(await store.GetMappingsAsync());
    }

    [Fact]
    public async Task Decisions_KeepEveryExistingActionNumber()
    {
        var store = CreateStore();
        foreach (var action in Enum.GetValues<PersonalGenreMappingAction>())
        {
            await store.UpsertDecisionAsync(new PersonalGenreDecision(
                0, "value-" + action, "hip-hop", Action: action));
        }

        Assert.Equal(new[] { 0, 1, 2, 3 }, Enum.GetValues<PersonalGenreMappingAction>().Select(action => (int)action).ToArray());
        Assert.Equal(4, (await store.GetDecisionsAsync()).Count);
        Assert.Equal(PersonalGenreMappingAction.ContextOnly,
            (await store.GetDecisionsAsync()).Single(item => item.SourceValue == "value-ContextOnly").Action);
    }

    [Fact]
    public async Task Decisions_ValidateTheSameWaysMappingsAndRulesDid()
    {
        var store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertDecisionAsync(
            new PersonalGenreDecision(0, "   ", "hip-hop")));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertDecisionAsync(
            new PersonalGenreDecision(0, "Rap", "not-a-real-term")));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertDecisionAsync(
            new PersonalGenreDecision(0, "Rap", null, Action: PersonalGenreMappingAction.ContextOnly)));

        // Ignore and Ambiguous are about the value itself and need no target.
        var ignored = await store.UpsertDecisionAsync(
            new PersonalGenreDecision(0, "Rap", null, Action: PersonalGenreMappingAction.Ignore));
        Assert.Null(ignored.TargetTaxonId);
    }

    // ------------------------------------------------------------- precedence

    [Fact]
    public void HigherPriorityWinsWithinAClass()
    {
        var decisions = new[]
        {
            new PersonalGenreDecision(1, "Trap", "pop", Priority: 100),
            new PersonalGenreDecision(2, "Trap", "hip-hop", Priority: 500)
        };

        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Trap", PersonalGenreTaxonKind.Genre)],
            decisions: decisions);

        Assert.Equal("Hip-Hop", resolution.PrimaryGenre);
        Assert.Equal("mapping_applied", Assert.Single(resolution.Decisions).Outcome);
    }

    [Fact]
    public void ARuleStillOutranksAMappingAtAnyPriority()
    {
        var decisions = new[]
        {
            new PersonalGenreDecision(1, "Trap", "hip-hop", Priority: 5000),
            new PersonalGenreDecision(2, "Trap", "pop", Priority: 10, Origin: "rule")
        };

        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Trap", PersonalGenreTaxonKind.Genre)],
            decisions: decisions);

        Assert.Equal("Pop", resolution.PrimaryGenre);
        Assert.Equal("rule_applied", Assert.Single(resolution.Decisions).Outcome);
        Assert.Equal(new[] { "2" }, resolution.AppliedRuleIds.ToArray());
    }

    [Fact]
    public void IgnoreAndContextOnlyDecisionsKeepTheirMeaning()
    {
        var ignored = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Worldwide", PersonalGenreTaxonKind.Genre)],
            decisions: [new PersonalGenreDecision(1, "Worldwide", null, Action: PersonalGenreMappingAction.Ignore)]);
        Assert.Empty(ignored.Genres);
        Assert.Empty(ignored.Preserved);

        var ambiguous = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Worldwide", PersonalGenreTaxonKind.Genre)],
            settings: new PersonalGenreSettings(PreserveUnmappedTags: false),
            decisions: [new PersonalGenreDecision(2, "Worldwide", null, Action: PersonalGenreMappingAction.Ambiguous)]);
        Assert.Equal("ambiguous", Assert.Single(ambiguous.Decisions).Outcome);

        var context = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Local Thing", PersonalGenreTaxonKind.Genre)],
            customTaxa: [new PersonalGenreTaxon("local-thing", "Local Thing", PersonalGenreTaxonKind.Genre)],
            decisions: [new PersonalGenreDecision(3, "Local Thing", "local-thing", Action: PersonalGenreMappingAction.ContextOnly)]);
        Assert.Contains("Local Thing", context.Contexts);
        Assert.DoesNotContain("Local Thing", context.Genres);
    }

    [Fact]
    public void AFieldScopedDecisionStillDoesNotApplyInAnotherField()
    {
        var decisions = new[]
        {
            new PersonalGenreDecision(1, "Trap", "pop", PersonalGenreTaxonKind.Genre, Priority: 5000)
        };

        var fromStyle = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Trap", PersonalGenreTaxonKind.Style)],
            decisions: decisions);

        Assert.Contains("Trap", fromStyle.Styles);
        Assert.DoesNotContain("Pop", fromStyle.Genres);
    }

    [Fact]
    public void LocksRemainAbsoluteOverDecisionsAtTrackOverAlbumOverArtist()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Bongo Flava", PersonalGenreTaxonKind.Genre)],
            decisions: [new PersonalGenreDecision(1, "Bongo Flava", "afropop", Priority: 5000)],
            locks:
            [
                new PersonalGenreLock(42, "hip-hop", ScopeType: "artist", ScopeId: 1),
                new PersonalGenreLock(42, "reggae", ScopeType: "album", ScopeId: 2),
                new PersonalGenreLock(42, "house", ScopeType: "track", ScopeId: 42),
                new PersonalGenreLock(42, "amapiano", ScopeType: "track", ScopeId: 42)
            ]);

        Assert.Equal(new[] { "House" }, resolution.Genres.ToArray());
        Assert.Equal(new[] { "Amapiano" }, resolution.Styles.ToArray());
        Assert.DoesNotContain("Afropop", resolution.Styles);
        Assert.All(resolution.Classifications, item =>
        {
            Assert.True(item.UserLocked);
            Assert.Equal("locked", item.Status);
        });
    }

    // ----------------------------------------------------------- behaviour parity

    [Fact]
    public async Task Migration_DoesNotChangeResolutionComparedWithTheOldInputs()
    {
        await CreateLegacyDatabaseAsync("parity.db");
        var store = CreateStore("parity.db");
        var decisions = await store.GetDecisionsAsync();

        var observations = new[]
        {
            new GenreTagObservation("Afrosounds", PersonalGenreTaxonKind.Genre),
            new GenreTagObservation("Latin Urban", PersonalGenreTaxonKind.Genre)
        };

        var legacy = PersonalGenreResolver.Resolve(
            observations,
            mappings: [new PersonalGenreMapping(1, "Afrosounds", "bongo-flava", Action: PersonalGenreMappingAction.ContextOnly, Priority: 500)],
            rules: [new PersonalGenreRule(1, "Latin Urban", "reggaeton", Priority: 900, Enabled: false)]);
        var migrated = PersonalGenreResolver.Resolve(observations, decisions: decisions);

        Assert.Equal(legacy.Genres, migrated.Genres);
        Assert.Equal(legacy.Styles, migrated.Styles);
        Assert.Equal(legacy.Contexts, migrated.Contexts);
        // Classification records hold array-valued OriginFields, so compare the
        // semantic fields rather than record reference equality of the arrays.
        Assert.Equal(
            legacy.Classifications.Select(item => (item.TaxonId, item.Name, item.Kind, item.Status, item.UserLocked)),
            migrated.Classifications.Select(item => (item.TaxonId, item.Name, item.Kind, item.Status, item.UserLocked)));
        Assert.Equal(legacy.AppliedRuleIds, migrated.AppliedRuleIds);
        Assert.Equal(
            legacy.Decisions.Select(item => (item.RawValue, item.Outcome, item.TaxonId, item.Reason)),
            migrated.Decisions.Select(item => (item.RawValue, item.Outcome, item.TaxonId, item.Reason)));
    }

    // ---------------------------------------------------------- export / import

    [Fact]
    public async Task Decisions_RoundTripThroughConfigurationImport()
    {
        var store = CreateStore("source.db");
        var service = CreateService(store, "source.db");
        await store.UpsertDecisionAsync(new PersonalGenreDecision(
            0, "My Mix", "hip-hop", PersonalGenreTaxonKind.Style, 250));
        await store.UpsertRuleAsync(new PersonalGenreRule(0, "My Rule", "pop", Priority: 10));
        await store.UpsertDecisionAsync(new PersonalGenreDecision(
            0, "Gone", null, Action: PersonalGenreMappingAction.Ignore));

        var exported = await service.ExportConfigurationAsync();
        Assert.NotNull(exported.Decisions);
        Assert.Equal(3, exported.Decisions.Count);
        Assert.All(exported.Decisions, item => Assert.Equal(0, item.Id));

        var second = CreateStore("target.db");
        var secondService = CreateService(second, "target.db");
        var result = await secondService.ImportConfigurationAsync(exported);

        Assert.Equal(3, result.DecisionsImported);
        Assert.Equal(2, result.MappingsImported);
        Assert.Equal(1, result.RulesImported);
        Assert.Equal(
            exported.Decisions.Select(item => (item.SourceValue, item.TargetTaxonId, item.InputField, item.Priority, item.Enabled, item.Action, item.Origin)),
            (await second.GetDecisionsAsync()).Select(item => (item.SourceValue, item.TargetTaxonId, item.InputField, item.Priority, item.Enabled, item.Action, item.Origin)));
        Assert.Single(await second.GetRulesAsync());
        Assert.Equal(2, (await second.GetMappingsAsync()).Count);
    }

    [Fact]
    public async Task PreferenceTables_RoundTripThroughConfigurationExport()
    {
        var store = CreateStore("source-prefs.db");
        var service = CreateService(store, "source-prefs.db");
        await store.GetSettingsAsync(); // primes the schema in this in-process fixture
        foreach (var dbName in new[] { "source-prefs.db", "target-prefs.db" })
        {
            await using var connection = new SqliteConnection(
                $"Data Source={Path.Combine(_directory, dbName)}");
            await connection.OpenAsync();
            await using var command = new SqliteCommand(
                "CREATE TABLE IF NOT EXISTS track (id INTEGER PRIMARY KEY);", connection);
            await command.ExecuteNonQueryAsync();
            await using var insertTrack = new SqliteCommand(
                "CREATE TABLE IF NOT EXISTS artist (id INTEGER PRIMARY KEY); INSERT OR IGNORE INTO track (id) VALUES (42); INSERT OR IGNORE INTO artist (id) VALUES (7);", connection);
            await insertTrack.ExecuteNonQueryAsync();
        }
        await store.SaveLockAsync(new PersonalGenreLock(TrackId: 42, TaxonId: "hip-hop"));
        await store.SaveScopedLockAsync(new PersonalGenreScopedLock("artist", 7, "rnb"));
        await store.UpsertLearnedVariantAsync(new PersonalGenreLearnedVariant(
            "My RnB variant", "rnb", Status: "accepted"));
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "soul-funk", "Soul/Funk", ["Soul", "Funk"], SourceValues: ["Soul/Funk"]));

        var exported = await service.ExportConfigurationAsync();
        Assert.Single(exported.Locks!);
        Assert.Single(exported.ScopedLocks!);
        Assert.Single(exported.LearnedVariants!);
        Assert.Single(exported.CompositeProposals!);

        var second = CreateStore("target-prefs.db");
        var secondService = CreateService(second, "target-prefs.db");
        var result = await secondService.ImportConfigurationAsync(exported);

        Assert.Equal(2, result.PreferenceRowsImported);
        Assert.Equal(2, result.LockRowsSkipped);
        Assert.Empty(await second.GetAllLocksAsync());
        Assert.Empty(await second.GetAllScopedLocksAsync());
        Assert.Single(await second.GetLearnedVariantsAsync());
        Assert.Single(await second.GetCompositeProposalsAsync());

        await store.DeleteLockAsync(42, "hip-hop");
        await store.DeleteScopedLockAsync("artist", 7, "rnb");
        var restored = await service.ImportConfigurationAsync(exported);
        Assert.Equal(0, restored.LockRowsSkipped);
        Assert.Single(await store.GetAllLocksAsync());
        Assert.Single(await store.GetAllScopedLocksAsync());

        var legacy = await service.ImportConfigurationAsync(exported with { SchemaVersion = 4, LockLibraryId = null });
        Assert.Equal(2, legacy.LockRowsSkipped);
    }

    [Fact]
    public async Task FailedImportRollsBackSettingsAndDecisions()
    {
        var store = CreateStore("rollback.db");
        var service = CreateService(store, "rollback.db");
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagBlockList: ["original-block"]));
        var before = await store.GetSettingsAsync();

        var badConfiguration = new PersonalGenreConfiguration(
            4,
            PersonalGenreTaxonomy.Version,
            DateTimeOffset.UtcNow,
            new PersonalGenreSettings(GenreTagBlockList: ["replacement-block"]),
            [],
            [],
            [],
            [new PersonalGenreDecision(0, "bad", "does-not-exist", PersonalGenreTaxonKind.Genre, 250)]);

        await Assert.ThrowsAnyAsync<Exception>(() => service.ImportConfigurationAsync(badConfiguration));

        var after = await store.GetSettingsAsync();
        Assert.Equal(before.GenreTagBlockList, after.GenreTagBlockList);
        Assert.Empty(await store.GetDecisionsAsync());
    }

    // -------------------------------------------------------------- API shape

    [Fact]
    public async Task DecisionsApi_ProjectsTheFixedContract()
    {
        var store = CreateStore();
        var controller = new PersonalGenreApiController(CreateService(store));

        var created = await controller.UpsertDecision(new PersonalGenreDecisionRequest
        {
            SourceValue = "Rap",
            TargetTaxonId = "hip-hop",
            InputField = "genre",
            Action = 0,
            Origin = "rule",
            Priority = 250,
            Enabled = true
        }, CancellationToken.None);
        var createdId = Assert.IsType<OkObjectResult>(created).Value;

        var list = Assert.IsType<OkObjectResult>(await controller.GetDecisions(CancellationToken.None));
        var json = JsonSerializer.Serialize(list.Value);
        using var document = JsonDocument.Parse(json);
        var row = Assert.Single(document.RootElement.EnumerateArray());
        Assert.True(row.GetProperty("id").GetInt64() > 0);
        Assert.Equal("Rap", row.GetProperty("sourceValue").GetString());
        Assert.Equal("genre", row.GetProperty("inputField").GetString());
        Assert.Equal("hip-hop", row.GetProperty("targetTaxonId").GetString());
        Assert.Equal(0, row.GetProperty("action").GetInt32());
        Assert.Equal(250, row.GetProperty("priority").GetInt32());
        Assert.True(row.GetProperty("enabled").GetBoolean());
        Assert.Equal("rule", row.GetProperty("origin").GetString());
        Assert.NotNull(createdId);

        Assert.IsType<NoContentResult>(await controller.DeleteDecision(
            row.GetProperty("id").GetInt64(), CancellationToken.None));
        Assert.Empty(await store.GetDecisionsAsync());
    }

    [Fact]
    public async Task DecisionsApi_RejectsUnknownActionsFieldsAndTargets()
    {
        var controller = new PersonalGenreApiController(CreateService(CreateStore()));

        Assert.IsType<BadRequestObjectResult>(await controller.UpsertDecision(
            new PersonalGenreDecisionRequest { SourceValue = "Rap", Action = 4 }, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await controller.UpsertDecision(
            new PersonalGenreDecisionRequest { SourceValue = "Rap", InputField = "not-a-field", Action = 0 }, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await controller.UpsertDecision(
            new PersonalGenreDecisionRequest { SourceValue = "Rap", TargetTaxonId = "not-a-real-term", Action = 0 }, CancellationToken.None));
    }
}
