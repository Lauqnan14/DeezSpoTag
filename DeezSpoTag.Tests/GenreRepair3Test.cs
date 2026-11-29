using System;
using System.Collections.Generic;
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
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[CollectionDefinition("Genre repair 3", DisableParallelization = true)]
public sealed class GenreRepair3Collection;

/// <summary>
/// Exact counterexamples from the second residual review, converted to tracked
/// behavioral regressions before the implementation repairs.
/// </summary>
[Collection("Genre repair 3")]
public sealed class GenreRepair3Test : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("genre-repair3-").FullName;
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        GC.SuppressFinalize(this);
    }

    private PersonalGenreStore Store(string name = "library.db")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();
        return new PersonalGenreStore(configuration);
    }

    private PersonalGenreApiController Controller(PersonalGenreStore store)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
        }).Build();
        var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        var service = new PersonalGenreService(store, repository, NullLogger<PersonalGenreService>.Instance);
        return new PersonalGenreApiController(service);
    }

    private static string? Revision(IActionResult result)
    {
        var json = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(result).Value, WebJson);
        return json.GetProperty("revision").GetString();
    }

    private static IReadOnlyList<string> Normalize(PersonalGenreSettings settings, string raw)
    {
        var snapshot = GenreNormalizationSnapshot.Create(settings, PersonalGenreCatalog.Default);
        return GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            [raw], snapshot.AliasMap, snapshot.Enabled, snapshot.BlockList,
            value => GenreTermRecognizer.IsWholeValueRecognized(value, PersonalGenreCatalog.Default, snapshot),
            snapshot.SpellingConventions);
    }

    [Fact]
    public async Task GeneratedConventionFollowsDisableReenableAndDelete()
    {
        var store = Store();
        var first = await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true, GenreTagAliasRules: [new PersonalGenreAliasRule("Audit Genre", "AuditGenre")]));
        Assert.Equal(new[] { "AuditGenre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        var disabled = await store.SaveSettingsAsync(first with
        {
            GenreTagAliasRules = first.GenreTagAliasRules!
                .Select(rule => rule.Alias == "Audit Genre" ? rule with { Enabled = false } : rule)
                .ToArray()
        });
        Assert.Equal(new[] { "Audit Genre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        await store.SaveSettingsAsync(disabled with
        {
            GenreTagAliasRules = disabled.GenreTagAliasRules!
                .Select(rule => rule.Alias == "Audit Genre" ? rule with { Enabled = true } : rule)
                .ToArray()
        });
        Assert.Equal(new[] { "AuditGenre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        await store.SaveSettingsAsync(disabled with
        {
            GenreTagAliasRules = disabled.GenreTagAliasRules!
                .Where(rule => rule.Alias != "Audit Genre").ToArray()
        });
        Assert.Equal(new[] { "Audit Genre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));
    }

    private static string EffectiveTermName(PersonalGenreSettings settings, string id)
    {
        var catalog = new PersonalGenreCatalog(edits: settings.TermEdits);
        return catalog.TryGetById(id, out var taxon) ? taxon.Name : string.Empty;
    }

    private static IReadOnlyList<string> NormalizeWithTermEdits(PersonalGenreSettings settings, string raw)
    {
        var catalog = new PersonalGenreCatalog(edits: settings.TermEdits);
        var snapshot = GenreNormalizationSnapshot.Create(settings, catalog);
        return GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            [raw], snapshot.AliasMap, snapshot.Enabled, snapshot.BlockList,
            value => GenreTermRecognizer.IsWholeValueRecognized(value, catalog, snapshot),
            snapshot.SpellingConventions);
    }

    [Fact]
    public async Task IndependentConventionSurvivesAliasEditDisableAndDeleteThroughApi()
    {
        var store = Store();
        var controller = Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Audit Genre", "AuditGenre")],
            SpellingConventions = [new PersonalGenreSpellingConvention("auditgenre", "My Choice")]
        }, default);
        Assert.Contains((await Store().GetSettingsAsync()).SpellingConventions ?? [], item =>
            item.Key == "auditgenre" && item.Spelling == "My Choice" && item.GeneratedFromRule is null);

        var revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Audit Genre", "audit-genre")],
            ExpectedRevision = revision
        }, default));
        Assert.Contains((await Store().GetSettingsAsync()).SpellingConventions ?? [], item =>
            item.Key == "auditgenre" && item.Spelling == "My Choice" && item.GeneratedFromRule is null);

        revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Audit Genre", "audit-genre", Enabled: false)],
            ExpectedRevision = revision
        }, default));
        Assert.Contains((await Store().GetSettingsAsync()).SpellingConventions ?? [], item =>
            item.Key == "auditgenre" && item.Spelling == "My Choice" && item.GeneratedFromRule is null);

        revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [],
            ExpectedRevision = revision
        }, default));
        var final = await Store().GetSettingsAsync();
        Assert.Contains(final.SpellingConventions ?? [], item =>
            item.Key == "auditgenre" && item.Spelling == "My Choice" && item.GeneratedFromRule is null);
        Assert.Equal(new[] { "My Choice" }, Normalize(final, "Audit Genre"));
    }

    [Theory]
    // Hip-Hop -> HipHop is a shipped default, so deleting the personal rule
    // restores that default; Bongo Flava is user-owned and reverts to shipped.
    [InlineData("hip-hop", "Hip-Hop", "HipHop", "HipHop")]
    [InlineData("bongo-flava", "Bongo Flava", "BongoFlava", "Bongo Flava")]
    public async Task MigrationGeneratedNameFollowsRuleLifecycle(
        string taxonId, string shippedName, string ruleSpelling, string afterDelete)
    {
        var name = taxonId + "-name-lifecycle.db";
        var store = Store(name);
        var controller = Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, ruleSpelling)]
        }, default);
        using (var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance))
        {
            await provider.MigrateAndPrimeAsync(null);
        }

        var migrated = await Store(name).GetSettingsAsync();
        Assert.Equal(ruleSpelling, migrated.TermEdits?.FirstOrDefault(item => item.TaxonId == taxonId)?.OriginalName);

        var revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, ruleSpelling, Enabled: false)],
            ExpectedRevision = revision
        }, default));
        var disabled = await Store(name).GetSettingsAsync();
        Assert.Equal(new[] { shippedName }, NormalizeWithTermEdits(disabled, shippedName));

        revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, ruleSpelling)],
            ExpectedRevision = revision
        }, default));
        Assert.Equal(new[] { ruleSpelling }, NormalizeWithTermEdits(await Store(name).GetSettingsAsync(), shippedName));

        revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [],
            ExpectedRevision = revision
        }, default));
        Assert.Equal(new[] { afterDelete }, NormalizeWithTermEdits(await Store(name).GetSettingsAsync(), shippedName));
    }

    [Theory]
    // The second identity prevents a Hip-Hop-specific implementation.
    [InlineData("hip-hop", "Hip-Hop", "HipHop", "hip-hop",
        "swedish-hip-hop", "Swedish Hip-Hop", "Swedish hip-hop")]
    [InlineData("bongo-flava", "Bongo Flava", "BongoFlava", "bongo-flava",
        "bongo-flava-pop", "Bongo Flava Pop", "bongo-flava Pop")]
    public async Task EditedRuleRefreshesGeneratedNameAndEffectiveOutput(
        string taxonId, string shippedName, string initialSpelling, string editedSpelling,
        string compoundId, string compoundShipped, string editedCompoundName)
    {
        var db = taxonId + "-stale-name.db";
        var store = Store(db);
        var controller = Controller(store);
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, initialSpelling)]
        }, default));
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);
        var migrated = await Store(db).GetSettingsAsync();
        Assert.Equal(editedCompoundName.Replace("hip-hop", "HipHop", StringComparison.OrdinalIgnoreCase)
                .Replace("bongo-flava", "BongoFlava", StringComparison.OrdinalIgnoreCase),
            migrated.TermEdits?.First(item => item.TaxonId == compoundId).OriginalName);

        var revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, editedSpelling)],
            ExpectedRevision = revision
        }, default));

        var reloaded = await Store(db).GetSettingsAsync();
        var compound = reloaded.TermEdits?.First(item => item.TaxonId == compoundId);
        Assert.Equal(editedCompoundName, compound?.OriginalName);
        Assert.Equal(editedCompoundName, compound?.GeneratedName);
        Assert.Equal(shippedName, compound?.GeneratedFromRule);
        Assert.Contains(reloaded.SpellingConventions ?? [], item =>
            item.Key == GenreTagAliasNormalizer.ToLookupKey(shippedName)
            && item.Spelling == editedSpelling);
        Assert.Equal(editedCompoundName, EffectiveTermName(reloaded, compoundId));
        Assert.Contains(editedCompoundName, NormalizeWithTermEdits(reloaded, compoundShipped));

        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, editedSpelling, Enabled: false)],
            ExpectedRevision = revision
        }, default);
        var disabled = await Store(db).GetSettingsAsync();
        Assert.Equal(compoundShipped, EffectiveTermName(disabled, compoundId));

        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, editedSpelling)],
            ExpectedRevision = revision
        }, default);
        Assert.Equal(
            editedCompoundName,
            EffectiveTermName(await Store(db).GetSettingsAsync(), compoundId));
    }

    [Theory]
    [InlineData("hip-hop", "Hip-Hop", "HipHop", "swedish-hip-hop", "Swedish Hip-Hop")]
    [InlineData("bongo-flava", "Bongo Flava", "BongoFlava", "bongo-flava-pop", "Bongo Flava Pop")]
    public async Task ReturnToShippedSpellingPreservesFullGeneratedName(
        string taxonId, string shippedName, string initialSpelling, string compoundId, string compoundShipped)
    {
        var db = taxonId + "-return-to-default.db";
        var store = Store(db);
        var controller = Controller(store);
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, initialSpelling)]
        }, default));
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);
        var migrated = await Store(db).GetSettingsAsync();
        var initialGenerated = migrated.TermEdits?.First(item => item.TaxonId == compoundId).GeneratedName;
        Assert.NotEqual(compoundShipped, initialGenerated);

        var revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, shippedName)],
            ExpectedRevision = revision
        }, default));
        var edited = await Store(db).GetSettingsAsync();
        var edit = edited.TermEdits?.First(item => item.TaxonId == compoundId);
        Assert.Equal(compoundShipped, edit?.OriginalName);
        Assert.Equal(compoundShipped, edit?.GeneratedName);
        Assert.Equal(shippedName, edit?.GeneratedFromRule);
        Assert.Equal(compoundShipped, EffectiveTermName(edited, compoundId));
        Assert.Contains(compoundShipped, NormalizeWithTermEdits(edited, compoundShipped));

        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, shippedName, Enabled: false)],
            ExpectedRevision = revision
        }, default);
        var disabled = await Store(db).GetSettingsAsync();
        Assert.Null(disabled.TermEdits?.First(item => item.TaxonId == compoundId).OriginalName);
        Assert.Equal(compoundShipped, disabled.TermEdits?.First(item => item.TaxonId == compoundId).GeneratedName);
        Assert.Equal(compoundShipped, EffectiveTermName(disabled, compoundId));

        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule(shippedName, shippedName)],
            ExpectedRevision = revision
        }, default);
        var reenabled = await Store(db).GetSettingsAsync();
        Assert.Equal(compoundShipped, reenabled.TermEdits?.First(item => item.TaxonId == compoundId).OriginalName);
        Assert.Equal(compoundShipped, reenabled.TermEdits?.First(item => item.TaxonId == compoundId).GeneratedName);
        Assert.Equal(compoundShipped, EffectiveTermName(reenabled, compoundId));
    }

    [Fact]
    public async Task SuccessiveRuleEditsUseCurrentPreferenceWithoutDrift()
    {
        var db = "successive-edits.db";
        var store = Store(db);
        var controller = Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "HipHop")]
        }, default);
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);

        foreach (var spelling in new[] { "hip-hop", "HIP-HOP" })
        {
            var revision = Revision(await controller.GetSettings(default));
            await controller.UpdateSettings(new PersonalGenreSettingsRequest
            {
                GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", spelling)],
                ExpectedRevision = revision
            }, default);
        }
        var revisionForUnchanged = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            MaxGenres = 5, ExpectedRevision = revisionForUnchanged
        }, default);

        var reloaded = await Store(db).GetSettingsAsync();
        var compound = reloaded.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop");
        Assert.Equal("Swedish HIP-HOP", compound?.OriginalName);
        Assert.Equal("Swedish HIP-HOP", compound?.GeneratedName);
        Assert.Equal("Swedish HIP-HOP", EffectiveTermName(reloaded, "swedish-hip-hop"));
    }

    [Fact]
    public async Task ExplicitRenameAfterMigrationSurvivesRuleEditAndDisable()
    {
        var db = "explicit-after-migration.db";
        var store = Store(db);
        var controller = Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "HipHop")]
        }, default);
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);

        var settings = await Store(db).GetSettingsAsync();
        var revision = Revision(await controller.GetSettings(default));
        var explicitEdits = (settings.TermEdits ?? [])
            .Select(edit => edit.TaxonId == "swedish-hip-hop"
                ? edit with { OriginalName = "My Swedish Name" }
                : edit)
            .ToList();
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = explicitEdits, ExpectedRevision = revision
        }, default);

        var explicitSettings = await Store(db).GetSettingsAsync();
        Assert.Null(explicitSettings.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop").GeneratedFromRule);

        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "hip-hop")],
            ExpectedRevision = revision
        }, default);
        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "hip-hop", Enabled: false)],
            ExpectedRevision = revision
        }, default);

        var final = await Store(db).GetSettingsAsync();
        Assert.Equal("My Swedish Name", final.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop").OriginalName);
        Assert.Equal("My Swedish Name", EffectiveTermName(final, "swedish-hip-hop"));
    }

    [Fact]
    public async Task StaleRevisionCannotChangeGeneratedName()
    {
        var db = "stale-generated-name.db";
        var store = Store(db);
        var controller = Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "HipHop")]
        }, default);
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);
        var staleRevision = Revision(await controller.GetSettings(default));

        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "hip-hop")],
            ExpectedRevision = staleRevision
        }, default);
        var freshRevision = Revision(await controller.GetSettings(default));

        var conflict = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "other")],
            ExpectedRevision = staleRevision
        }, default);
        Assert.IsType<ConflictObjectResult>(conflict);
        Assert.Equal(freshRevision, Revision(await controller.GetSettings(default)));
        var reloaded = await Store(db).GetSettingsAsync();
        Assert.Equal("Swedish hip-hop", reloaded.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop").OriginalName);
        Assert.Equal("Swedish hip-hop", EffectiveTermName(reloaded, "swedish-hip-hop"));
    }

    private async Task WriteLegacyV6Fixture(string db)
    {
        // The old implementation stored no provenance fields at all. Reproduce
        // exactly that persisted shape, including a v6 marker with only a count.
        var bootstrap = Store(db);
        await bootstrap.GetSettingsAsync();
        var termEdits = JsonSerializer.Serialize(new
        {
            termEdits = new[]
            {
                new { taxonId = "hip-hop", originalName = "HipHop" },
                new { taxonId = "swedish-hip-hop", originalName = "Swedish HipHop" },
                new { taxonId = "rap", originalName = "HipHop" }
            }
        });
        var aliasRules = JsonSerializer.Serialize(new[]
        {
            new { alias = "Hip-Hop", canonical = "HipHop", enabled = true }
        });
        await using var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, db));
        await connection.OpenAsync();
        await using (var command = new SqliteCommand("""
            UPDATE personal_genre_settings
            SET genre_tag_alias_rules_json = @rules,
                vocabulary_edits_json = @edits,
                genre_tag_block_list_json = '[]'
            WHERE id = 1;
            """, connection))
        {
            command.Parameters.AddWithValue("rules", aliasRules);
            command.Parameters.AddWithValue("edits", termEdits);
            await command.ExecuteNonQueryAsync();
        }
        await using (var command = new SqliteCommand("""
            INSERT INTO personal_genre_migration (name, applied_at_utc, detail)
            VALUES ('final-name-preferences-v6', '2026-01-01T00:00:00.0000000+00:00', 'renamed=3');
            """, connection))
        {
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task LegacyV6NamesWithoutProvenanceArePreservedNotAssigned()
    {
        var db = "legacy-v6.db";
        await WriteLegacyV6Fixture(db);
        var store = Store(db);
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);

        var settings = await Store(db).GetSettingsAsync();
        Assert.Equal("HipHop", settings.TermEdits?.First(item => item.TaxonId == "hip-hop").OriginalName);
        Assert.Equal("Swedish HipHop", settings.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop").OriginalName);
        Assert.Equal("HipHop", settings.TermEdits?.First(item => item.TaxonId == "rap").OriginalName);
        Assert.All(settings.TermEdits ?? [], item => Assert.Null(item.GeneratedFromRule));
        Assert.Equal("Swedish HipHop", EffectiveTermName(settings, "swedish-hip-hop"));

        // A rule operation must not touch an ambiguous legacy name.
        await store.SaveSettingsAsync(settings with
        {
            GenreTagAliasRules = (settings.GenreTagAliasRules ?? [])
                .Select(rule => rule with { Enabled = false }).ToArray()
        });
        var afterDisable = await Store(db).GetSettingsAsync();
        Assert.Equal("HipHop", afterDisable.TermEdits?.First(item => item.TaxonId == "hip-hop").OriginalName);
        Assert.Equal("Swedish HipHop", afterDisable.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop").OriginalName);
        Assert.Equal("HipHop", afterDisable.TermEdits?.First(item => item.TaxonId == "rap").OriginalName);
    }

    [Fact]
    public async Task LegacyV6MigrationIsIdempotentAndRollbackSafe()
    {
        var db = "legacy-v6-repeat.db";
        await WriteLegacyV6Fixture(db);
        var store = Store(db);
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);
        var first = await Store(db).GetSettingsAsync();

        await provider.MigrateAndPrimeAsync(null);
        var second = await Store(db).GetSettingsAsync();
        Assert.Equal(
            JsonSerializer.Serialize(first.TermEdits),
            JsonSerializer.Serialize(second.TermEdits));

        await using (var scope = await store.BeginWriteScopeAsync())
        {
            await store.SaveSettingsAsync(second with { MaxGenres = 9 }, default, scope);
            await scope.RollbackAsync();
        }
        var reopened = await Store(db).GetSettingsAsync();
        Assert.Equal(second.MaxGenres, reopened.MaxGenres);
        Assert.Equal(
            JsonSerializer.Serialize(second.TermEdits),
            JsonSerializer.Serialize(reopened.TermEdits));
    }

    [Fact]
    public async Task ExplicitResolutionOfLegacyNameSurvivesRuleOperations()
    {
        var db = "legacy-v6-resolved.db";
        await WriteLegacyV6Fixture(db);
        var store = Store(db);
        var controller = Controller(store);
        var settings = await Store(db).GetSettingsAsync();
        var revision = Revision(await controller.GetSettings(default));
        var resolved = (settings.TermEdits ?? [])
            .Select(edit => edit.TaxonId switch
            {
                "hip-hop" => edit with { OriginalName = "My Resolved HipHop" },
                "rap" => edit with { OriginalName = "My Resolved Rap" },
                _ => edit
            })
            .ToList();
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = resolved, ExpectedRevision = revision
        }, default));
        Assert.All((await Store(db).GetSettingsAsync()).TermEdits ?? [],
            item => Assert.Null(item.GeneratedFromRule));

        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "hip-hop")],
            ExpectedRevision = revision
        }, default);
        revision = Revision(await controller.GetSettings(default));
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "hip-hop", Enabled: false)],
            ExpectedRevision = revision
        }, default);

        var final = await Store(db).GetSettingsAsync();
        Assert.Equal(
            "My Resolved HipHop",
            final.TermEdits?.First(item => item.TaxonId == "hip-hop").OriginalName);
        Assert.Equal("My Resolved HipHop", EffectiveTermName(final, "hip-hop"));
    }

    [Fact]
    public async Task CompoundNameGeneratedBySharedConventionFollowsRuleLifecycle()
    {
        var name = "compound-name-lifecycle.db";
        var store = Store(name);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true, GenreTagAliasRules: [new PersonalGenreAliasRule("Hip-Hop", "HipHop")]));
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);

        var migrated = await Store(name).GetSettingsAsync();
        var compound = migrated.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop");
        Assert.Equal("Swedish HipHop", compound?.OriginalName);
        Assert.Equal("Hip-Hop", compound?.GeneratedFromRule);
        Assert.Equal("Swedish HipHop", EffectiveTermName(migrated, "swedish-hip-hop"));

        await store.SaveSettingsAsync(migrated with
        {
            GenreTagAliasRules = migrated.GenreTagAliasRules!
                .Select(rule => rule with { Enabled = false }).ToArray()
        });
        var disabled = await Store(name).GetSettingsAsync();
        Assert.Equal("Swedish Hip-Hop", EffectiveTermName(disabled, "swedish-hip-hop"));

        await store.SaveSettingsAsync(disabled with
        {
            GenreTagAliasRules = disabled.GenreTagAliasRules!
                .Select(rule => rule with { Enabled = true }).ToArray()
        });
        Assert.Equal(
            "Swedish HipHop",
            EffectiveTermName(await Store(name).GetSettingsAsync(), "swedish-hip-hop"));
    }

    [Fact]
    public async Task NameGeneratedOntoPreExistingEditCarriesProvenance()
    {
        var name = "preexisting-edit-name.db";
        var store = Store(name);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Hip-Hop", "HipHop")],
            TermEdits: [new PersonalGenreTermEdit("swedish-hip-hop", Aliases: ["My Swedish alias"])]));
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await provider.MigrateAndPrimeAsync(null);

        var migrated = await Store(name).GetSettingsAsync();
        var edit = migrated.TermEdits?.First(item => item.TaxonId == "swedish-hip-hop");
        Assert.Equal("Swedish HipHop", edit?.OriginalName);
        Assert.Equal("Hip-Hop", edit?.GeneratedFromRule);
        Assert.Contains("My Swedish alias", edit?.Aliases ?? []);

        await store.SaveSettingsAsync(migrated with
        {
            GenreTagAliasRules = migrated.GenreTagAliasRules!
                .Select(rule => rule with { Enabled = false }).ToArray()
        });
        var disabled = await Store(name).GetSettingsAsync();
        Assert.Equal("Swedish Hip-Hop", EffectiveTermName(disabled, "swedish-hip-hop"));
    }

    [Fact]
    public async Task ExplicitTaxonomyNameSurvivesMigrationAndRuleDisable()
    {
        var name = "explicit-name-control.db";
        var store = Store(name);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Hip-Hop", "HipHop")],
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "My HipHop")]));
        using (var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance))
        {
            await provider.MigrateAndPrimeAsync(null);
        }

        var migrated = await Store(name).GetSettingsAsync();
        await store.SaveSettingsAsync(migrated with
        {
            GenreTagAliasRules = migrated.GenreTagAliasRules!
                .Select(rule => rule with { Enabled = false }).ToArray()
        });
        var reopened = await Store(name).GetSettingsAsync();
        Assert.Equal("My HipHop", reopened.TermEdits?.First(item => item.TaxonId == "hip-hop").OriginalName);
        Assert.Equal(new[] { "My HipHop" }, NormalizeWithTermEdits(reopened, "Hip-Hop"));
    }

    [Fact]
    public async Task IndependentConventionSurvivesRuleDisableAndDelete()
    {
        var store = Store();
        var first = await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Audit Genre", "AuditGenre")],
            SpellingConventions: [new PersonalGenreSpellingConvention("auditgenre", "Independent Choice")]));
        Assert.Equal(new[] { "Independent Choice" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        await store.SaveSettingsAsync(first with
        {
            GenreTagAliasRules = first.GenreTagAliasRules!
                .Select(rule => rule with { Enabled = false }).ToArray()
        });
        Assert.Equal(new[] { "Independent Choice" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        var reopened = await Store().GetSettingsAsync();
        Assert.Contains(reopened.SpellingConventions ?? [], item =>
            item.Key == "auditgenre" && item.Spelling == "Independent Choice");
    }

    [Fact]
    public async Task RuleLifecycleWorksThroughRevisionAwareApi()
    {
        var store = Store();
        var controller = Controller(store);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Audit Genre", "AuditGenre")]
        }, default);
        Assert.Equal(new[] { "AuditGenre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        var revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Audit Genre", "AuditGenre", Enabled: false)],
            ExpectedRevision = revision
        }, default));
        Assert.Equal(new[] { "Audit Genre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));

        revision = Revision(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [],
            ExpectedRevision = revision
        }, default));
        Assert.Equal(new[] { "Audit Genre" }, Normalize(await Store().GetSettingsAsync(), "Audit Genre"));
    }

    [Fact]
    public async Task DisabledAliasMigrationRemainsInert()
    {
        var store = Store("disabled-migration.db");
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Audit Combined", "Rock, Jazz", false)]));
        using (var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance))
        {
            await provider.MigrateAndPrimeAsync(null);
        }

        var migrated = await Store("disabled-migration.db").GetSettingsAsync();
        Assert.DoesNotContain(migrated.SplitRules ?? [], rule =>
            rule.SourceValue == "Audit Combined" && rule.Enabled);
        var output = Normalize(migrated, "Audit Combined");
        Assert.DoesNotContain("Rock", output);
        Assert.DoesNotContain("Jazz", output);
        Assert.Contains(migrated.GenreTagAliasRules ?? [], rule =>
            rule.Alias == "Audit Combined" && !rule.Enabled);

        using (var again = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance))
        {
            await again.MigrateAndPrimeAsync(null);
        }
        var repeated = await Store("disabled-migration.db").GetSettingsAsync();
        Assert.DoesNotContain(repeated.SplitRules ?? [], rule =>
            rule.SourceValue == "Audit Combined" && rule.Enabled);
    }

    [Theory]
    [InlineData("aliasnull", "genre_tag_alias_rules_json", "[null]", "alias rules")]
    [InlineData("editnull", "vocabulary_edits_json", "{\"termEdits\":[null]}", "vocabulary edits")]
    [InlineData("splitnull", "vocabulary_edits_json", "{\"splitRules\":[null]}", "vocabulary edits")]
    public async Task NullCollectionEntriesAreReportedOnWarmLoad(
        string name, string column, string json, string issue)
    {
        var store = Store(name + ".db");
        await store.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: ["Keep this"]));
        await WriteRaw(name + ".db", column, json);

        var loaded = await store.GetSettingsAsync();
        Assert.Contains(issue, loaded.DataIssues);
        Assert.Equal(["Keep this"], loaded.GenreTagBlockList);
    }

    [Theory]
    [InlineData("coldalias", "genre_tag_alias_rules_json", "[null]", "alias rules")]
    [InlineData("coldedit", "vocabulary_edits_json", "{\"termEdits\":[null]}", "vocabulary edits")]
    [InlineData("coldsplit", "vocabulary_edits_json", "{\"splitRules\":[null]}", "vocabulary edits")]
    public async Task NullCollectionEntriesOnColdStartAreDefaultsNotRecovered(
        string name, string column, string json, string issue)
    {
        var bootstrap = Store(name + ".db");
        await bootstrap.GetSettingsAsync();
        await WriteRaw(name + ".db", column, json);

        var loaded = await Store(name + ".db").GetSettingsAsync();
        Assert.Contains(issue, loaded.DataIssues);
        Assert.Null(loaded.GenreTagBlockList);
        Assert.Equal(GenreTagAliasNormalizer.DefaultBlockedGenres, loaded.EffectiveBlockList);
    }

    private async Task WriteRaw(string name, string column, string json)
    {
        await using var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, name));
        await connection.OpenAsync();
        await using var command = new SqliteCommand(
            $"UPDATE personal_genre_settings SET {column} = @json WHERE id = 1;", connection);
        command.Parameters.AddWithValue("json", json);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task NullSplitPartsAreReportedAndKeepLastGood()
    {
        var store = Store("null-parts.db");
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagBlockList: ["Keep this"],
            SplitRules: [new PersonalGenreSplitRule("X", ["A", "B"])]));
        await WriteRaw("null-parts.db", "vocabulary_edits_json",
            "{\"splitRules\":[{\"sourceValue\":\"X\"}]}");

        var loaded = await store.GetSettingsAsync();
        Assert.Contains("vocabulary edits", loaded.DataIssues);
        Assert.Contains(loaded.SplitRules ?? [], rule =>
            rule.SourceValue == "X" && (rule.Parts ?? []).Count == 2);
        _ = GenreNormalizationSnapshot.Create(loaded, PersonalGenreCatalog.Default);
    }

    [Fact]
    public async Task ImportCanMergeIntoACustomTaxonDeclaredInTheSameFile()
    {
        var store = Store("import-custom-merge.db");
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var configuration = new PersonalGenreConfiguration(
            3,
            PersonalGenreResolver.Version,
            DateTimeOffset.UtcNow,
            new PersonalGenreSettings(TermEdits: [new PersonalGenreTermEdit("rock", MergedInto: "import-target")]),
            [new PersonalGenreTaxon("import-target", "Import Target", PersonalGenreTaxonKind.Genre)],
            [],
            []);

        var result = await service.ImportConfigurationAsync(configuration, default);
        Assert.Equal(1, result.CustomTaxaImported);

        var reopenedStore = Store("import-custom-merge.db");
        var taxa = await reopenedStore.GetCustomTaxaAsync();
        var settings = await reopenedStore.GetSettingsAsync();
        var catalog = new PersonalGenreCatalog(taxa, settings.TermEdits);
        Assert.True(catalog.TryGetById("rock", out var redirected));
        Assert.Equal("import-target", redirected.Id);
    }

    [Fact]
    public async Task MergeIntoMissingDestinationIsRejected()
    {
        var store = Store("missing-merge.db");
        var original = await store.SaveSettingsAsync(new PersonalGenreSettings(MaxGenres: 6));
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveSettingsAsync(original with
        {
            TermEdits = [new PersonalGenreTermEdit("rock", MergedInto: "no-such-target")]
        }));
        var reopened = await Store("missing-merge.db").GetSettingsAsync();
        Assert.Empty(reopened.TermEdits ?? []);
        Assert.True(new PersonalGenreCatalog(edits: reopened.TermEdits).TryGetById("rock", out _));
    }

    [Fact]
    public async Task MergeIntoMissingDestinationIsRejectedByApiAndImport()
    {
        var store = Store();
        var controller = Controller(store);
        var bad = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = [new PersonalGenreTermEdit("rock", MergedInto: "no-such-target")]
        }, default);
        Assert.IsType<BadRequestObjectResult>(bad);

        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var configuration = new PersonalGenreConfiguration(
            3, PersonalGenreResolver.Version, DateTimeOffset.UtcNow,
            new PersonalGenreSettings(TermEdits: [new PersonalGenreTermEdit("rock", MergedInto: "no-such-target")]),
            [], [], []);
        await Assert.ThrowsAnyAsync<Exception>(() => service.ImportConfigurationAsync(configuration, default));
        Assert.Empty((await Store().GetSettingsAsync()).TermEdits ?? []);
    }

    [Fact]
    public async Task ChainedMergeWithMissingFinalDestinationIsRejected()
    {
        var store = Store();
        var original = await store.SaveSettingsAsync(new PersonalGenreSettings());
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveSettingsAsync(original with
        {
            TermEdits =
            [
                new PersonalGenreTermEdit("rock", MergedInto: "jazz"),
                new PersonalGenreTermEdit("jazz", MergedInto: "no-such-target")
            ]
        }));
    }

    [Fact]
    public async Task RecoveryPartialSaveKeepsAnotherHostsReadableBlockList()
    {
        var warm = Store("crosshost.db");
        await warm.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: ["Old value"]));
        var writer = Store("crosshost.db");
        await writer.SaveSettingsAsync((await writer.GetSettingsAsync()) with
        {
            GenreTagBlockList = ["New valid value"]
        });
        await WriteRaw("crosshost.db", "genre_tag_alias_rules_json", "{broken");

        await warm.SaveSettingsAsync(new PersonalGenreSettings(MaxGenres: 8));
        Assert.Equal(
            ["New valid value"],
            (await Store("crosshost.db").GetSettingsAsync()).GenreTagBlockList);
    }

    [Fact]
    public async Task RecoveryPartialSaveThroughApiKeepsAnotherHostsBlockList()
    {
        var warm = Store();
        var controller = Controller(warm);
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagBlockList = ["Old value"]
        }, default);
        var writer = Store();
        await writer.SaveSettingsAsync((await writer.GetSettingsAsync()) with
        {
            GenreTagBlockList = ["New valid value"]
        });
        await WriteRaw("library.db", "genre_tag_alias_rules_json", "{broken");

        var revision = Revision(await controller.GetSettings(default));
        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            MaxGenres = 8, ExpectedRevision = revision
        }, default);
        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(["New valid value"], (await Store().GetSettingsAsync()).GenreTagBlockList);
    }
}
