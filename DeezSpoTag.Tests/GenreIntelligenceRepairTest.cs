using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Regressions for the Genre Intelligence audit findings. Each test reproduces a
/// counterexample that the previously green affected suites did not cover.
/// </summary>
public sealed class GenreIntelligenceRepairTest : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("genre-repair-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

    [Fact]
    public void Merge_KeepsSourceSpellingAndReparentsChildren()
    {
        var catalog = new PersonalGenreCatalog(
            [
                new PersonalGenreTaxon("audit-source", "Audit Source", PersonalGenreTaxonKind.Genre,
                    Aliases: ["Audit Source Alias"]),
                new PersonalGenreTaxon("audit-destination", "Audit Destination", PersonalGenreTaxonKind.Genre),
                new PersonalGenreTaxon("audit-child", "Audit Child", PersonalGenreTaxonKind.Style,
                    ParentIds: ["audit-source"])
            ],
            [new PersonalGenreTermEdit("audit-source", MergedInto: "audit-destination")]);

        Assert.True(catalog.TryMatch("Audit Source Alias", out var byAlias));
        Assert.Equal("audit-destination", byAlias.Id);
        Assert.True(catalog.TryMatch("audit-source", out var byOldId));
        Assert.Equal("audit-destination", byOldId.Id);
        Assert.True(catalog.TryGetById("audit-child", out var child));
        Assert.Equal(["audit-destination"], child.ParentIds);
        // The source id stays usable by saved locks, decisions and mappings.
        Assert.True(catalog.TryGetById("audit-source", out var redirected));
        Assert.Equal("audit-destination", redirected.Id);
    }

    [Fact]
    public void AEditedParentCycleIsRejectedByTheEffectiveCatalog()
    {
        PersonalGenreTaxon[] custom =
        [
            new("audit-cycle-a", "Audit Cycle A", PersonalGenreTaxonKind.Genre),
            new("audit-cycle-b", "Audit Cycle B", PersonalGenreTaxonKind.Genre)
        ];
        PersonalGenreTermEdit[] edits =
        [
            new("audit-cycle-a", ParentIds: ["audit-cycle-b"]),
            new("audit-cycle-b", ParentIds: ["audit-cycle-a"])
        ];

        var error = Assert.Throws<InvalidOperationException>(() => new PersonalGenreCatalog(custom, edits));
        Assert.Contains("cycle", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Import_AcceptsAValidResearchedParent()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var configuration = new PersonalGenreConfiguration(
            3,
            PersonalGenreResolver.Version,
            DateTimeOffset.UtcNow,
            new PersonalGenreSettings(),
            [new PersonalGenreTaxon("audit-import-child", "Audit Imported Child",
                PersonalGenreTaxonKind.Style, ParentIds: ["aak"])],
            [],
            []);

        await service.ImportConfigurationAsync(configuration, CancellationToken.None);

        Assert.Contains(await store.GetCustomTaxaAsync(), item => item.Id == "audit-import-child");
    }

    [Fact]
    public async Task ScopedImport_RejectsTwoCustomTermsWithTheSameLabel()
    {
        var store = CreateStore();
        await using var scope = await store.BeginWriteScopeAsync();

        await store.UpsertCustomTaxonAsync(
            new("audit-first", "Audit same label", PersonalGenreTaxonKind.Genre), default, scope);
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertCustomTaxonAsync(
            new("audit-second", "Audit same label", PersonalGenreTaxonKind.Genre), default, scope));

        await scope.CommitAsync();
        Assert.Single(await store.GetCustomTaxaAsync());
    }

    [Fact]
    public async Task Deletion_RefusesATaxonReferencedByASavedConsolidation()
    {
        var store = CreateStore();
        await store.UpsertCustomTaxonAsync(
            new("audit-target", "Audit Target", PersonalGenreTaxonKind.Genre));
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Consolidations: [new PersonalGenreConsolidation("Audit source", "audit-target", "Audit Target")]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteCustomTaxonAsync("audit-target"));
        Assert.Contains(await store.GetCustomTaxaAsync(), item => item.Id == "audit-target");

        await store.UpsertCustomTaxonAsync(new("audit-free", "Audit Free", PersonalGenreTaxonKind.Genre));
        await store.DeleteCustomTaxonAsync("audit-free");
        Assert.DoesNotContain(await store.GetCustomTaxaAsync(), item => item.Id == "audit-free");
    }

    [Fact]
    public async Task ChangingALegacySpellingUpdatesTheSavedConvention()
    {
        var store = CreateStore();
        var first = await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Hip-Hop", "HipHop")]));
        Assert.Contains(first.SpellingConventions ?? [], item => item.Key == "hiphop" && item.Spelling == "HipHop");

        var second = await store.SaveSettingsAsync(first with
        {
            GenreTagAliasRules = [new PersonalGenreAliasRule("Hip-Hop", "hip-hop")]
        });

        Assert.Contains(second.SpellingConventions ?? [], item => item.Key == "hiphop" && item.Spelling == "hip-hop");
        var snapshot = GenreNormalizationSnapshot.Create(second, PersonalGenreCatalog.Default);
        var written = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["Hip-Hop"], snapshot.AliasMap, snapshot.Enabled, snapshot.BlockList,
            value => PersonalGenreCatalog.Default.TryMatch(value, out _), snapshot.SpellingConventions);
        Assert.DoesNotContain("HipHop", written);
        Assert.Contains("hip-hop", written);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABlockedSynonymIsExcludedOnTheDirectWriterPath(bool normalizationEnabled)
    {
        var catalog = PersonalGenreCatalog.Default;
        var snapshot = GenreNormalizationSnapshot.Create(
            normalizationEnabled, [], ["Rhythm and Blues"], catalog: catalog);

        Assert.Contains(snapshot.BlockList, value => string.Equals(value, "R&B", StringComparison.OrdinalIgnoreCase));
        var settings = new DeezSpoTagSettings
        {
            GenreNormalization = new GenreNormalizationOptions
            {
                Enabled = snapshot.Enabled,
                AliasMap = snapshot.AliasMap,
                AtomicKeys = snapshot.AtomicKeys,
                BlockList = snapshot.BlockList,
                SpellingConventions = snapshot.SpellingConventions
            }
        };
        var track = new Track
        {
            Title = "Blocked synonym",
            MainArtist = new Artist("Artist"),
            Album = new Album("Album") { Genre = ["R&B"] },
            Styles = ["R&B"]
        };

        track.ApplySettings(settings);

        Assert.Empty(track.Album.Genre);
        Assert.Empty(track.Styles);

        var semantic = new GenreSemanticSnapshot(
            [new GenreTagObservation("R&B", PersonalGenreTaxonKind.Genre, 0)],
            DateTimeOffset.UtcNow);
        var preprocessed = GenreNormalizationPreprocessor.Apply(semantic, snapshot, catalog);
        var resolved = PersonalGenreResolver.Resolve(preprocessed.Observations, blockedIdentities: snapshot.BlockList);
        Assert.Empty(resolved.Genres);
    }

    [Fact]
    public void AnExplicitlyEmptyBlockListStaysEmptyAfterIdentityPreparation()
    {
        var snapshot = GenreNormalizationSnapshot.Create(
            true, [], [], catalog: PersonalGenreCatalog.Default);
        Assert.Empty(snapshot.BlockList);
    }

    [Fact]
    public async Task AStaleRevisionCannotOverwriteSettingsSavedElsewhere()
    {
        var store = CreateStore();
        var first = await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true));
        var revision = await store.GetSettingsRevisionAsync();
        Assert.False(string.IsNullOrWhiteSpace(revision));

        await store.SaveSettingsAsync(first with { Enabled = false });

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveSettingsAsync(
            first with { MaxGenres = 7 }, CancellationToken.None, null, revision));
        Assert.False((await store.GetSettingsAsync()).Enabled);
    }

    [Fact]
    public async Task MalformedPreferenceJsonIsReportedAndLastGoodValuesSurvive()
    {
        var store = CreateStore();
        var provider = new GenreNormalizationProvider(store, NullLogger<GenreNormalizationProvider>.Instance);
        var good = await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true, GenreTagBlockList: ["My Block"]));
        var before = await provider.RefreshAsync();

        var path = Path.Combine(_directory, "library.db");
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand("""
                UPDATE personal_genre_settings
                SET genre_tag_block_list_json = '{broken', vocabulary_edits_json = '{broken'
                WHERE id = 1;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var loaded = await store.GetSettingsAsync();
        Assert.Contains(loaded.DataIssues, issue => issue == "block list");
        Assert.Contains(loaded.DataIssues, issue => issue == "vocabulary edits");
        Assert.Equal(good.GenreTagBlockList, loaded.GenreTagBlockList);
        Assert.True(loaded.NormalizeGenreTags);

        var after = await provider.RefreshAsync();
        Assert.Same(before, after);
    }

    [Fact]
    public void DefaultBlockListPreparationKeepsTheShippedValuesOnly()
    {
        var snapshot = GenreNormalizationSnapshot.Create(
            false, null, null, catalog: PersonalGenreCatalog.Default);
        Assert.Equal(
            GenreTagAliasNormalizer.DefaultBlockedGenres.OrderBy(value => value, StringComparer.Ordinal),
            snapshot.BlockList.OrderBy(value => value, StringComparer.Ordinal));
    }

    [Fact]
    public void LongJoinedLists_TokenizeEveryValue()
    {
        var many = string.Join(",", Enumerable.Range(1, 12).Select(index => "Term" + index));

        var tokens = GenreValueTokenizer.Tokenize(many, ".mp3", true);

        Assert.Equal(12, tokens.Count);
        Assert.Equal("Term1", tokens[0]);
        Assert.Equal("Term12", tokens[^1]);

        var withBlockedTail = many[..many.LastIndexOf(',')] + ",Worldwide";
        var tail = GenreValueTokenizer.Tokenize(withBlockedTail, ".mp3", true,
            value => string.Equals(value, "Worldwide", StringComparison.Ordinal));
        Assert.Equal(12, tail.Count);
        Assert.Equal("Worldwide", tail[^1]);
    }
}
