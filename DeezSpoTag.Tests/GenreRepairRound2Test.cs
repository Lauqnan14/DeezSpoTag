using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models;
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

/// <summary>
/// Regressions for the independent review: durability, API contracts, typed JSON
/// validation, identity redirects and write-time graph protection.
/// </summary>
public sealed class GenreRepairRound2Test : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("genre-repair2-").FullName;
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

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

    private PersonalGenreService CreateService(PersonalGenreStore store)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
        }).Build();
        var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        return new PersonalGenreService(store, repository, NullLogger<PersonalGenreService>.Instance);
    }

    private static (string? Revision, JsonElement Settings) ReadGet(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.SerializeToElement(ok.Value, WebJson);
        var revision = json.TryGetProperty("revision", out var token) && token.ValueKind == JsonValueKind.String
            ? token.GetString()
            : null;
        return (revision, json);
    }

    [Fact]
    public async Task RevisionAwareSaveIsDurableAndStaleWriteIsRejected()
    {
        var store = CreateStore();
        var controller = new PersonalGenreApiController(CreateService(store));
        var (revision, _) = ReadGet(await controller.GetSettings(default));
        Assert.False(string.IsNullOrWhiteSpace(revision));

        var ok = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            MaxGenres = 7,
            GenreTagBlockList = ["My blocked term"],
            ExpectedRevision = revision
        }, default);
        Assert.IsType<OkObjectResult>(ok);

        {
            var reopened = CreateStore();
            var (persisted, newRevision) = await reopened.GetSettingsWithRevisionAsync();
            Assert.Equal(7, persisted.MaxGenres);
            Assert.Equal(["My blocked term"], persisted.GenreTagBlockList);
            Assert.NotEqual(revision, newRevision);
        }

        var stale = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            MaxGenres = 2,
            ExpectedRevision = revision
        }, default);
        Assert.IsType<ConflictObjectResult>(stale);

        var final = CreateStore();
        Assert.Equal(7, (await final.GetSettingsAsync()).MaxGenres);
    }

    [Fact]
    public async Task RollbackLeavesSettingsAndCachedPreferencesUnchanged()
    {
        var store = CreateStore();
        var original = await store.SaveSettingsAsync(new PersonalGenreSettings(
            MaxGenres: 4, GenreTagBlockList: ["Original"]));

        await using (var scope = await store.BeginWriteScopeAsync())
        {
            await store.SaveSettingsAsync(original with { MaxGenres = 9 }, default, scope);
            await scope.RollbackAsync();
        }

        var cached = await store.GetSettingsAsync();
        Assert.Equal(4, cached.MaxGenres);
        Assert.Equal(["Original"], cached.GenreTagBlockList);

        var reopened = CreateStore();
        Assert.Equal(4, (await reopened.GetSettingsAsync()).MaxGenres);
    }

    [Fact]
    public async Task SettingsAndRevisionAreReadFromTheSameRow()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(MaxGenres: 6));
        var (settings, revision) = await store.GetSettingsWithRevisionAsync();

        await using var connection = new SqliteConnection(
            (string?)new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            }).Build().GetConnectionString("Library")!);
        await connection.OpenAsync();
        await using var command = new SqliteCommand(
            "SELECT max_genres, updated_at_utc FROM personal_genre_settings WHERE id = 1;", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(reader.GetInt32(0), settings.MaxGenres);
        Assert.Equal(reader.GetString(1), revision);
    }

    [Fact]
    public async Task WrongShapedJsonIsReportedAndLastGoodPreferencesSurvive()
    {
        var store = CreateStore();
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true, GenreTagBlockList: ["Keep me"]));
        var snapshot = await provider.RefreshAsync();

        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand("""
                UPDATE personal_genre_settings
                SET genre_tag_block_list_json = '{}'
                WHERE id = 1;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var loaded = await store.GetSettingsAsync();
        Assert.Contains("block list", loaded.DataIssues);
        Assert.Equal(["Keep me"], loaded.GenreTagBlockList);
        Assert.Same(snapshot, await provider.RefreshAsync());
    }

    [Theory]
    [InlineData("{}", "block list")]
    [InlineData("[\"ok\",5]", "block list")]
    [InlineData("[{}]", "alias rules")]
    [InlineData("[]", "vocabulary edits")]
    public async Task InvalidStoredShapesAreReported(string json, string column)
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: ["Good"]));
        var field = column switch
        {
            "block list" => "genre_tag_block_list_json",
            "alias rules" => "genre_tag_alias_rules_json",
            _ => "vocabulary_edits_json"
        };
        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand(
                $"UPDATE personal_genre_settings SET {field} = @json WHERE id = 1;", connection);
            command.Parameters.AddWithValue("json", json);
            await command.ExecuteNonQueryAsync();
        }

        var loaded = await store.GetSettingsAsync();
        Assert.Contains(column, loaded.DataIssues);
        Assert.Equal(["Good"], loaded.GenreTagBlockList);
    }

    [Fact]
    public async Task WarmPartialSavePreservesLastGoodPreferencesInsteadOfEmptyValues()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true, GenreTagBlockList: ["Warm value"]));
        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand("""
                UPDATE personal_genre_settings SET genre_tag_block_list_json = '{}' WHERE id = 1;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        await store.SaveSettingsAsync(new PersonalGenreSettings(MaxGenres: 8));
        var reopened = CreateStore();
        var settings = await reopened.GetSettingsAsync();
        Assert.Equal(["Warm value"], settings.GenreTagBlockList);
        Assert.Equal(8, settings.MaxGenres);
    }

    [Fact]
    public async Task CyclicImportIsRejectedAndRollsBack()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var configuration = new PersonalGenreConfiguration(
            3,
            PersonalGenreResolver.Version,
            DateTimeOffset.UtcNow,
            new PersonalGenreSettings(),
            [
                new PersonalGenreTaxon("import-a", "Import A", PersonalGenreTaxonKind.Genre, ParentIds: ["import-b"]),
                new PersonalGenreTaxon("import-b", "Import B", PersonalGenreTaxonKind.Genre, ParentIds: ["import-a"])
            ],
            [],
            []);

        await Assert.ThrowsAnyAsync<Exception>(() => service.ImportConfigurationAsync(configuration, default));
        var reopened = CreateStore();
        Assert.Empty(await reopened.GetCustomTaxaAsync());
    }

    [Theory]
    [InlineData("genre_tag_alias_rules_json", "[{\"alias\":\"A\",\"canonical\":\"B\",\"enabled\":null}]", "alias rules")]
    [InlineData("vocabulary_edits_json", "{\"advancedCompositeNormalization\":null}", "vocabulary edits")]
    [InlineData("vocabulary_edits_json", "{\"termEdits\":[{\"taxonId\":5}]}", "vocabulary edits")]
    public async Task WrongNestedTypesAreReportedInsteadOfSilentlyEmptying(string field, string json, string issue)
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagAliasRules: [new PersonalGenreAliasRule("Mine", "Yours")],
            AdvancedCompositeNormalization: true));

        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand(
                $"UPDATE personal_genre_settings SET {field} = @json WHERE id = 1;", connection);
            command.Parameters.AddWithValue("json", json);
            await command.ExecuteNonQueryAsync();
        }

        var loaded = await store.GetSettingsAsync();
        Assert.Contains(issue, loaded.DataIssues);
        Assert.True(loaded.AdvancedCompositeNormalization);
        Assert.Contains(loaded.GenreTagAliasRules ?? [], rule => rule.Alias == "Mine" && rule.Canonical == "Yours");
    }

    [Fact]
    public async Task TogglingOnlyEnabledDoesNotPromoteADefaultSpelling()
    {
        var store = CreateStore();
        var controller = new PersonalGenreApiController(CreateService(store));
        var (revision, _) = ReadGet(await controller.GetSettings(default));
        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "HipHop", Enabled: false)],
            ExpectedRevision = revision
        }, default);
        Assert.IsType<OkObjectResult>(result);

        var reopened = CreateStore();
        var settings = await reopened.GetSettingsAsync();
        Assert.DoesNotContain(settings.SpellingConventions ?? [], item => item.Key == "hiphop");
        Assert.Contains(settings.GenreTagAliasRules ?? [], rule =>
            rule.Alias == "Hip-Hop" && !rule.Enabled);
    }

    [Fact]
    public async Task ScopedReadDoesNotPublishUncommittedSettingsToTheCache()
    {
        var store = CreateStore();
        var original = await store.SaveSettingsAsync(new PersonalGenreSettings(MaxGenres: 4));
        await using var scope = await store.BeginWriteScopeAsync();
        await store.SaveSettingsAsync(original with { MaxGenres = 9 }, default, scope);

        var field = typeof(PersonalGenreStore).GetField(
            "_lastGoodSettings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cached = Assert.IsType<PersonalGenreSettings>(field.GetValue(store));
        Assert.Equal(4, cached.MaxGenres);
        await scope.RollbackAsync();
    }

    [Fact]
    public async Task CorruptColdStartUsesDefaultsAsDefaultsAndRefusesPartialSave()
    {
        var bootstrap = CreateStore();
        await bootstrap.GetSettingsAsync(); // creates the schema without caching bad data
        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand("""
                UPDATE personal_genre_settings
                SET genre_tag_alias_rules_json = '[]', genre_tag_block_list_json = '{}',
                    vocabulary_edits_json = '{}', controlled_vocabulary_json = '{}'
                WHERE id = 1;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        // A different store instance has never read a good document: no warm cache.
        var store = CreateStore();
        var loaded = await store.GetSettingsAsync();
        Assert.Contains("block list", loaded.DataIssues);
        // Null is "not configured", not an empty list: the effective list is the
        // shipped default rather than a user decision to unblock everything.
        Assert.Null(loaded.GenreTagBlockList);
        Assert.Equal(GenreTagAliasNormalizer.DefaultBlockedGenres, loaded.EffectiveBlockList);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveSettingsAsync(
            new PersonalGenreSettings(MaxGenres: 9)));
        var reopened = CreateStore();
        Assert.Equal(3, (await reopened.GetSettingsAsync()).MaxGenres);
    }

    [Fact]
    public async Task MergedIdentityReferencesResolveAfterReopen()
    {
        var store = CreateStore();
        PersonalGenreTaxon[] custom =
        [
            new("review-source", "Review Source", PersonalGenreTaxonKind.Genre),
            new("review-destination", "Review Destination", PersonalGenreTaxonKind.Genre)
        ];
        foreach (var taxon in custom) await store.UpsertCustomTaxonAsync(taxon);
        await store.SaveSettingsAsync(new PersonalGenreSettings(TermEdits:
        [
            new PersonalGenreTermEdit("review-source", MergedInto: "review-destination")
        ]));
        await store.UpsertDecisionAsync(new PersonalGenreDecision(
            2, "Mapped source", "review-source", Priority: 10, Enabled: true, Action: PersonalGenreMappingAction.Map));

        var reopened = CreateStore();
        var taxa = await reopened.GetCustomTaxaAsync();
        var settings = await reopened.GetSettingsAsync();
        var catalog = new PersonalGenreCatalog(taxa, settings.TermEdits);
        var decisions = await reopened.GetDecisionsAsync();
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Review Source", PersonalGenreTaxonKind.Genre, 0)],
            locks:
            [
                new PersonalGenreLock(1, "review-source"),
                new PersonalGenreLock(1, "review-source", ScopeType: "artist", ScopeId: 1),
                new PersonalGenreLock(1, "review-source", ScopeType: "album", ScopeId: 1)
            ],
            customTaxa: taxa,
            settings: settings,
            termEdits: settings.TermEdits,
            decisions: decisions);

        Assert.Contains(resolution.Genres, genre => string.Equals(genre, "Review Destination", StringComparison.OrdinalIgnoreCase));
        Assert.True(catalog.TryGetById("review-source", out var redirected));
        Assert.Equal("review-destination", redirected.Id);
    }

    [Fact]
    public async Task ChainedMergesRedirectBothOldIds()
    {
        var catalog = new PersonalGenreCatalog(
            [
                new PersonalGenreTaxon("review-a", "Review A", PersonalGenreTaxonKind.Genre),
                new PersonalGenreTaxon("review-b", "Review B", PersonalGenreTaxonKind.Genre),
                new PersonalGenreTaxon("review-c", "Review C", PersonalGenreTaxonKind.Genre)
            ],
            [
                new PersonalGenreTermEdit("review-a", MergedInto: "review-b"),
                new PersonalGenreTermEdit("review-b", MergedInto: "review-c")
            ]);

        Assert.True(catalog.TryGetById("review-a", out var a));
        Assert.True(catalog.TryGetById("review-b", out var b));
        Assert.Equal("review-c", a.Id);
        Assert.Equal("review-c", b.Id);
    }

    [Fact]
    public async Task CustomCycleThroughApiIsRejectedAndPreviousGraphSurvives()
    {
        var store = CreateStore();
        var controller = new PersonalGenreApiController(CreateService(store));
        Assert.IsType<OkObjectResult>(await controller.UpsertCustomTaxon(
            new PersonalGenreTaxon("review-a", "Review A", PersonalGenreTaxonKind.Genre), default));
        Assert.IsType<OkObjectResult>(await controller.UpsertCustomTaxon(
            new PersonalGenreTaxon("review-b", "Review B", PersonalGenreTaxonKind.Genre), default));

        Assert.IsType<OkObjectResult>(await controller.UpsertCustomTaxon(
            new PersonalGenreTaxon("review-a", "Review A", PersonalGenreTaxonKind.Genre,
                ParentIds: ["review-b"]), default));
        var bad = await controller.UpsertCustomTaxon(
            new PersonalGenreTaxon("review-b", "Review B", PersonalGenreTaxonKind.Genre,
                ParentIds: ["review-a"]), default);
        Assert.IsType<BadRequestObjectResult>(bad);

        var edit = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits =
            [
                new PersonalGenreTermEdit("review-a", ParentIds: ["review-b"]),
                new PersonalGenreTermEdit("review-b", ParentIds: ["review-a"])
            ]
        }, default);
        Assert.IsType<BadRequestObjectResult>(edit);

        var reopened = CreateStore();
        var taxa = await reopened.GetCustomTaxaAsync();
        var settings = await reopened.GetSettingsAsync();
        _ = new PersonalGenreCatalog(taxa, settings.TermEdits);
        // The valid first edge survived; the rejected closing edge did not.
        Assert.Contains(taxa, item => item.Id == "review-a" && (item.ParentIds ?? []).Contains("review-b"));
        Assert.DoesNotContain(taxa, item => item.Id == "review-b" && (item.ParentIds ?? []).Contains("review-a"));
    }

    [Fact]
    public async Task DeletingATaxonNamedByAnApprovedSplitIsRejectedUntilRemoved()
    {
        var store = CreateStore();
        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            "review-split", "Split Source", PersonalGenreTaxonKind.Genre, Aliases: ["Split Alias"]));
        await store.SaveSettingsAsync(new PersonalGenreSettings(SplitRules:
        [
            new PersonalGenreSplitRule("Combined", ["Split Alias", "Jazz"])
        ]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteCustomTaxonAsync("review-split"));
        var afterRejection = CreateStore();
        Assert.Contains(await afterRejection.GetCustomTaxaAsync(), item => item.Id == "review-split");

        await store.SaveSettingsAsync(new PersonalGenreSettings(SplitRules: []));
        await store.DeleteCustomTaxonAsync("review-split");
        var afterRemoval = CreateStore();
        Assert.DoesNotContain(await afterRemoval.GetCustomTaxaAsync(), item => item.Id == "review-split");

        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            "review-free", "Unrelated", PersonalGenreTaxonKind.Genre));
        await store.DeleteCustomTaxonAsync("review-free");
    }

    [Fact]
    public async Task RevisionAwareSpellingChangeSurvivesReopenAndChangesOutput()
    {
        var store = CreateStore();
        var controller = new PersonalGenreApiController(CreateService(store));
        var (firstRevision, _) = ReadGet(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Review Genre", "ReviewGenre")],
            ExpectedRevision = firstRevision
        }, default));

        Assert.Equal("ReviewGenre", await ReadSpelling(store, "Review Genre"));
        Assert.Contains("ReviewGenre", await Normalize(store, "Review Genre"));

        var (secondRevision, _) = ReadGet(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Review Genre", "review-genre")],
            ExpectedRevision = secondRevision
        }, default));

        var reopened = CreateStore();
        var settings = await reopened.GetSettingsAsync();
        Assert.Contains(settings.SpellingConventions ?? [], item => item.Key == "reviewgenre" && item.Spelling == "review-genre");
        Assert.Contains("review-genre", await Normalize(reopened, "Review Genre"));
        Assert.DoesNotContain("ReviewGenre", await Normalize(reopened, "Review Genre"));
    }

    [Fact]
    public async Task SuppliedSpellingChoiceWinsAndUnrelatedSavesDoNotPromoteDefaults()
    {
        var store = CreateStore();
        var controller = new PersonalGenreApiController(CreateService(store));
        var (revision, _) = ReadGet(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Review Genre", "ReviewGenre")],
            SpellingConventions = [new PersonalGenreSpellingConvention("reviewgenre", "My Choice")],
            ExpectedRevision = revision
        }, default));
        Assert.Equal("My Choice", await ReadSpelling(store, "Review Genre"));

        var (nextRevision, _) = ReadGet(await controller.GetSettings(default));
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            MaxGenres = 5,
            ExpectedRevision = nextRevision
        }, default));
        Assert.Equal("My Choice", await ReadSpelling(store, "Review Genre"));
    }

    private static async Task<string?> ReadSpelling(PersonalGenreStore store, string alias)
    {
        var settings = await store.GetSettingsAsync();
        var key = GenreTagAliasNormalizer.ToLookupKey(alias);
        return settings.SpellingConventions?.FirstOrDefault(item => item.Key == key)?.Spelling;
    }

    private static async Task<IReadOnlyList<string>> Normalize(PersonalGenreStore store, string value)
    {
        var settings = await store.GetSettingsAsync();
        var snapshot = GenreNormalizationSnapshot.Create(settings, PersonalGenreCatalog.Default);
        return GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            [value], snapshot.AliasMap, snapshot.Enabled, snapshot.BlockList,
            candidate => PersonalGenreCatalog.Default.TryMatch(candidate, out _),
            snapshot.SpellingConventions);
    }

    [Fact]
    public void MergeCycleIsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => new PersonalGenreCatalog(
            [
                new PersonalGenreTaxon("review-a", "Review A", PersonalGenreTaxonKind.Genre),
                new PersonalGenreTaxon("review-b", "Review B", PersonalGenreTaxonKind.Genre)
            ],
            [
                new PersonalGenreTermEdit("review-a", MergedInto: "review-b"),
                new PersonalGenreTermEdit("review-b", MergedInto: "review-a")
            ]));
    }
}
