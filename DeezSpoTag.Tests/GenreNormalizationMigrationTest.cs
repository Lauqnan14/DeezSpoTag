using System.Text.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the move of genre normalization out of the general application settings
/// and into Genre Intelligence.
///
/// The values themselves did not change meaning. What changed is where they live
/// and who reads them, so the tests are mostly about a user's existing
/// preferences surviving that move untouched.
/// </summary>
public sealed class GenreNormalizationMigrationTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-normalization-" + Guid.NewGuid());

    public GenreNormalizationMigrationTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }

        GC.SuppressFinalize(this);
    }

    private PersonalGenreStore CreateStore()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
        }).Build();
        return new PersonalGenreStore(configuration);
    }

    private static GenreNormalizationProvider CreateProvider(PersonalGenreStore store)
        => new(store, NullLogger<GenreNormalizationProvider>.Instance);

    [Fact]
    public async Task FreshInstallDoesNotTurnCompatibilityDefaultsIntoPersonalNames()
    {
        var store = CreateStore();
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        await provider.MigrateAndPrimeAsync(null);

        var settings = await store.GetSettingsAsync();
        Assert.False(settings.NormalizeGenreTags);
        Assert.Empty(settings.TermEdits ?? []);
        var catalog = new PersonalGenreCatalog(await store.GetCustomTaxaAsync(), settings.TermEdits);
        Assert.True(catalog.TryGetById("hip-hop", out var hipHop));
        Assert.Equal("Hip-Hop", hipHop.Name);
        Assert.Equal(["Hip-Hop"], GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Hip Hop"], provider.Current.AliasMap, splitComposite: false));
    }

    [Fact]
    public async Task SavingOnlyBlockListDoesNotTurnDefaultsIntoPersonalNames()
    {
        var store = CreateStore();
        var existing = await store.GetSettingsAsync();
        await store.SaveSettingsAsync(existing with { GenreTagBlockList = ["Blocked by this user"] });
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        var settings = await store.GetSettingsAsync();
        Assert.Empty(settings.TermEdits ?? []);
        Assert.Empty(settings.SpellingConventions ?? []);
        Assert.Equal(["Blocked by this user"], settings.EffectiveBlockList);
    }

    [Fact]
    public async Task EditingOneAliasDoesNotPromoteUnchangedCompatibilityDefaults()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: []));
        var existing = await store.GetSettingsAsync();
        await store.SaveSettingsAsync(existing with
        {
            GenreTagAliasRules = (existing.GenreTagAliasRules ?? []).Append(new PersonalGenreAliasRule("My Jazz Name", "Jazz")).ToArray()
        });
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        var settings = await store.GetSettingsAsync();
        Assert.Empty(settings.SpellingConventions ?? []);
        Assert.Empty(settings.TermEdits ?? []);
        Assert.Contains(settings.GenreTagAliasRules!, rule => rule.Alias == "My Jazz Name");
    }

    [Fact]
    public async Task MalformedAliasValuesDoNotCrashPreferenceCaptureOrMigration()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Broken", null!), new PersonalGenreAliasRule("", "Ignored")]));
        // Also cover an older database that predates validation of individual rules.
        await using (var connection = new SqliteConnection("Data Source=" + Path.Combine(_directory, "library.db")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_genre_settings SET genre_tag_alias_rules_json = '[{\"Alias\":\"Broken\",\"Canonical\":null}]' WHERE id = 1;";
            await command.ExecuteNonQueryAsync();
        }
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        Assert.DoesNotContain((await store.GetSettingsAsync()).GenreTagAliasRules!, rule => rule.Alias == "Broken");
    }

    [Fact]
    public async Task StreamingAliasesReachAnExistingPersonalNameWithoutDeletingExplicitSplits()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop", Aliases: ["Hip Hop", "Hip-Hop"])],
            SplitRules: [new PersonalGenreSplitRule("Rap/Hip-Hop", ["Rap", "HipHop"])]));
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        var settings = await store.GetSettingsAsync();
        var catalog = new PersonalGenreCatalog(await store.GetCustomTaxaAsync(), settings.TermEdits);
        Assert.True(catalog.TryMatch("Hip-Hop/Rap", out var matched));
        Assert.Equal("hip-hop", matched.Id);
        Assert.Equal("HipHop", matched.Name);
        Assert.Single(settings.SplitRules!);
        Assert.Equal(["Rap", "HipHop"], GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Rap/Hip-Hop"], provider.Current.AliasMap, splitComposite: false));
        Assert.Equal(["HipHop"], GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Hip-Hop/Rap"], provider.Current.AliasMap, splitComposite: true));
        await provider.MigrateAndPrimeAsync(null);
        Assert.Equal(settings.TermEdits!.Count, (await store.GetSettingsAsync()).TermEdits!.Count);
    }

    [Fact]
    public async Task ExplicitLegacyListToSingleGenreRemainsAPersonalConsolidation()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Rap, HipHop", "HipHop")]));
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        var settings = await store.GetSettingsAsync();
        Assert.Contains(settings.Consolidations!, rule => rule.SourceValue == "Rap, HipHop" && rule.TargetTaxonId == "hip-hop");
        Assert.Equal("HipHop", Assert.Single(GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Rap, HipHop"], provider.Current.AliasMap, splitComposite: true)));
    }

    [Fact]
    public async Task IndependentInstallationsKeepDifferentNamesAndSplitDecisions()
    {
        var first = CreateStore();
        var secondConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "other-library.db")
        }).Build();
        var second = new PersonalGenreStore(secondConfig);
        await first.SaveSettingsAsync(new PersonalGenreSettings(NormalizeGenreTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop")],
            SplitRules: [new PersonalGenreSplitRule("Rap/Hip-Hop", ["Rap", "HipHop"])]));
        await second.SaveSettingsAsync(new PersonalGenreSettings(NormalizeGenreTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "My Hip Hop")],
            SplitRules: [new PersonalGenreSplitRule("Rap/Hip-Hop", ["Rap", "My Hip Hop"])]));
        using var firstProvider = CreateProvider(first);
        using var secondProvider = CreateProvider(second);
        await firstProvider.MigrateAndPrimeAsync(null);
        await secondProvider.MigrateAndPrimeAsync(null);
        // The first user explicitly replaces their old split with the shared
        // identity. This is a local choice, never a global migration of splits.
        await first.SaveSettingsAsync((await first.GetSettingsAsync()) with { SplitRules = [] });
        await firstProvider.RefreshAsync();
        Assert.Equal("HipHop", Assert.Single(GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Hip-Hop/Rap", "Rap/Hip-Hop"], firstProvider.Current.AliasMap, splitComposite: true).Distinct()));
        Assert.Equal(["My Hip Hop"], GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Hip-Hop/Rap"], secondProvider.Current.AliasMap, splitComposite: true));
        Assert.Equal(["Rap", "My Hip Hop"], GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Rap/Hip-Hop"], secondProvider.Current.AliasMap, splitComposite: false));
        await firstProvider.MigrateAndPrimeAsync(null);
        Assert.Single((await second.GetSettingsAsync()).SplitRules!);
    }

    private static DeezSpoTagSettings LegacySettings(
        bool enabled = true,
        IEnumerable<GenreTagAliasRule>? aliases = null,
        IEnumerable<string>? blocked = null)
    {
        // Exercise the actual legacy JSON shape, rather than a removed runtime settings API.
        return JsonSerializer.Deserialize<DeezSpoTagSettings>(JsonSerializer.Serialize(new
        {
            normalizeGenreTags = enabled,
            genreTagAliasRules = (aliases ?? new[] { new GenreTagAliasRule { Alias = "Afro-Pop", Canonical = "Afropop" } }).ToList(),
            genreTagBlockList = (blocked ?? new[] { "other", "others", "Worldwide" }).ToList()
        }))!;
    }

    [Fact]
    public void LegacyPreferencesRoundTripThroughTheCompatibilityPayload()
    {
        var settings = LegacySettings(enabled: true,
            aliases: [new GenreTagAliasRule { Alias = "Custom", Canonical = "Canonical" }],
            blocked: ["blocked"]);
        var json = JsonSerializer.Serialize(settings);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("normalizeGenreTags").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("LegacyGenreNormalization", out _));
        var roundTrip = JsonSerializer.Deserialize<DeezSpoTagSettings>(json)!;
        Assert.True(roundTrip.LegacyGenreNormalization.NormalizeGenreTags);
        Assert.Equal("Canonical", Assert.Single(roundTrip.LegacyGenreNormalization.GenreTagAliasRules).Canonical);
        Assert.Equal(new[] { "blocked" }, roundTrip.LegacyGenreNormalization.GenreTagBlockList);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExistingEnabledStateMigratesUnchanged(bool enabled)
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, MaxGenres: 3));
        var provider = CreateProvider(store);

        await provider.MigrateLegacySettingsAsync(LegacySettings(enabled: enabled));

        var migrated = await store.GetSettingsAsync();
        Assert.Equal(enabled, migrated.NormalizeGenreTags);
    }

    [Fact]
    public async Task CustomAliasRulesMigrateUnchanged()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var legacy = LegacySettings(aliases:
        [
            new GenreTagAliasRule { Alias = "Drill", Canonical = "Trap" },
            new GenreTagAliasRule { Alias = "Grime", Canonical = "Electronic" }
        ]);

        await provider.MigrateLegacySettingsAsync(legacy);

        var migrated = await store.GetSettingsAsync();
        var aliases = migrated.GenreTagAliasRules!.ToDictionary(rule => rule.Alias, rule => rule.Canonical);
        Assert.Equal("Trap", aliases["Drill"]);
        Assert.Equal("Electronic", aliases["Grime"]);
        // The shipped defaults are folded back in, as they were before the move.
        Assert.Equal("Afropop", aliases["Afro-Pop"]);
        Assert.Equal("HipHop", aliases["Hip-Hop"]);
    }

    [Fact]
    public async Task VocabularyMigration_PreservesDefaultsAndMovesUserRulesWithoutLoss()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            GenreTagAliasRules:
            [
                new PersonalGenreAliasRule("Rnb", "RnB"),
                new PersonalGenreAliasRule("Legacy RnB", "RnB"),
                new PersonalGenreAliasRule("Rap", "HipHop"),
                new PersonalGenreAliasRule("Rap/hip Hop", "Rap, HipHop")
            ]));
        var provider = CreateProvider(store);

        await provider.MigrateAndPrimeAsync(null);

        var migrated = await store.GetSettingsAsync();
        var aliases = migrated.GenreTagAliasRules!
            .ToDictionary(rule => GenreTagAliasNormalizer.ToLookupKey(rule.Alias), rule => rule.Canonical);
        Assert.Equal("Afropop", aliases[GenreTagAliasNormalizer.ToLookupKey("Afro-Pop")]);
        Assert.Equal("HipHop", aliases[GenreTagAliasNormalizer.ToLookupKey("Hip-Hop")]);
        // An explicit preferred spelling now wins over the shipped term name.
        Assert.Equal("HipHop", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Hip-Hop")]);
        Assert.Equal("HipHop", Assert.Single(migrated.TermEdits!, item => item.TaxonId == "hip-hop").OriginalName);
        Assert.Equal("RnB", Assert.Single(migrated.TermEdits!, item => item.TaxonId == "rnb").OriginalName);
        var migratedCatalog = new PersonalGenreCatalog(await store.GetCustomTaxaAsync(), migrated.TermEdits);
        Assert.True(migratedCatalog.TryGetById("rnb", out var rnb));
        Assert.Contains("R&B", rnb.Aliases!);
        var consolidation = Assert.Single(migrated.Consolidations!,
            item => item.SourceValue == "Rap" && item.TargetTaxonId == "hip-hop");
        // The user's own spelling survives a cross-identity migration.
        Assert.Equal("HipHop", consolidation.WrittenSpelling);
        // The user's exact preference is a split into two tags, not a single alias.
        var split = Assert.Single(migrated.SplitRules!, item => item.SourceValue == "Rap/hip Hop");
        Assert.Equal(["Rap", "HipHop"], split.Parts);
        Assert.Equal(["Rap", "HipHop"], GenreTagAliasNormalizer.NormalizeAndExpandValues(
            ["Rap/Hip-Hop"], provider.Current.AliasMap, splitComposite: false));
        Assert.Contains(migrated.TermEdits!, item =>
            (item.Aliases ?? []).Any(alias => GenreTagAliasNormalizer.ToLookupKey(alias) == "raphiphop"));
        Assert.Equal("RnB", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Rhythm and Blues")]);
        Assert.Equal("RnB", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Legacy RnB")]);
    }

    [Fact]
    public async Task MalformedStoredPreferenceJsonDoesNotLoseTheRestOfTheSettings()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(NormalizeGenreTags: true));

        var path = Path.Combine(_directory, "library.db");
        await using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            await using var command = new SqliteCommand("""
                UPDATE personal_genre_settings
                SET genre_tag_block_list_json = '{broken',
                    vocabulary_edits_json = '{broken',
                    controlled_vocabulary_json = '{broken'
                WHERE id = 1;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var settings = await store.GetSettingsAsync();
        Assert.True(settings.NormalizeGenreTags,
            "a bad value in one preference column must not reset the others");
    }

    [Fact]
    public async Task PreferredSpellingRuleReplacesTheShippedNameEverywhere()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagAliasRules: [new PersonalGenreAliasRule("Hip-Hop", "HipHop")]));
        var provider = CreateProvider(store);

        await provider.MigrateAndPrimeAsync(null);

        var settings = await store.GetSettingsAsync();
        var edit = Assert.Single(settings.TermEdits!, item => item.TaxonId == "hip-hop");
        Assert.Equal("HipHop", edit.OriginalName);
        Assert.Contains("Hip-Hop", edit.Aliases!);

        var swedish = Assert.Single(settings.TermEdits!, item => item.TaxonId == "swedish-hip-hop");
        Assert.Equal("Swedish HipHop", swedish.OriginalName);
        Assert.Contains("Swedish Hip-Hop", swedish.Aliases!);

        Assert.Equal("HipHop", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Hip-Hop")]);
        Assert.Equal("HipHop", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Hip Hop")]);
        Assert.Equal("Swedish HipHop", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Swedish Hip-Hop")]);
    }

    [Fact]
    public async Task StreamingAliasesDoNotEraseAHistoricExplicitSplitPreference()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("Rap/hip Hop", ["Rap", "HipHop"])],
            TermEdits:
            [
                new PersonalGenreTermEdit("hip-hop", Aliases:
                    ["Hip-Hop/Rap", "Rap/Hip-Hop", "Rap/hip Hop"])
            ]));
        var provider = CreateProvider(store);

        await provider.MigrateAndPrimeAsync(null);

        var settings = await store.GetSettingsAsync();
        var edit = Assert.Single(settings.TermEdits!, item => item.TaxonId == "hip-hop");
        Assert.Contains(edit.Aliases!, alias => GenreTagAliasNormalizer.ToLookupKey(alias) == "raphiphop");
        Assert.Contains(edit.Aliases!, alias => GenreTagAliasNormalizer.ToLookupKey(alias) == "hiphoprap");
        var split = Assert.Single(settings.SplitRules!, rule => rule.SourceValue == "Rap/hip Hop");
        Assert.Equal(["Rap", "HipHop"], split.Parts);
        Assert.Equal(["Rap", "HipHop"], GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["Rap/Hip-Hop"], provider.Current.AliasMap, splitComposite: false));
    }

    [Fact]
    public async Task FreshAndRestartedDatabasesDoNotGetAnInventedSplit()
    {
        var store = CreateStore();
        await CreateProvider(store).MigrateAndPrimeAsync(null);
        await CreateProvider(store).MigrateAndPrimeAsync(null);
        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
    }

    [Fact]
    public async Task ARealLegacyFileCanArriveLateAndIsImportedOnce()
    {
        var store = CreateStore();
        await CreateProvider(store).MigrateAndPrimeAsync(null);
        var restored = LegacySettings(aliases: [new() { Alias = "Rap", Canonical = "RnB" }], blocked: ["custom"]);
        var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(restored);
        var migrated = await store.GetSettingsAsync();
        Assert.Contains(migrated.Consolidations!, rule =>
            GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue) == GenreTagAliasNormalizer.ToLookupKey("Rap")
            && rule.WrittenSpelling == "RnB");
        Assert.Equal(["custom"], migrated.EffectiveBlockList);
        await store.SaveSettingsAsync(migrated with { NormalizeGenreTags = false, GenreTagBlockList = [] });
        await CreateProvider(store).MigrateAndPrimeAsync(restored);
        var afterRestart = await store.GetSettingsAsync();
        Assert.Empty(afterRestart.EffectiveBlockList);
        Assert.False(afterRestart.NormalizeGenreTags);
    }

    [Fact]
    public async Task UpgradePreservesDisabledNormalizationExplicitEmptyBlocksAndCustomOriginalName()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            TermEdits: [new PersonalGenreTermEdit("swedish-hip-hop", OriginalName: "Swedish Personal Hip Hop")]));
        var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(LegacySettings(
            enabled: false, aliases: [new() { Alias = "My Name", Canonical = "RnB" }], blocked: []));
        var settings = await store.GetSettingsAsync();
        Assert.False(provider.Current.Enabled);
        Assert.False(provider.Current.AliasMap.ContainsKey(GenreTagAliasNormalizer.ToLookupKey("My Name")));
        Assert.Empty(settings.EffectiveBlockList);
        Assert.Equal("Swedish Personal Hip Hop",
            Assert.Single(settings.TermEdits!, item => item.TaxonId == "swedish-hip-hop").OriginalName);
    }

    [Fact]
    public async Task ASecondHostRefreshesTheSharedBlockListWithoutRestarting()
    {
        var writerStore = CreateStore();
        var web = CreateProvider(writerStore);
        var worker = CreateProvider(CreateStore());
        await web.MigrateAndPrimeAsync(null);
        await worker.MigrateAndPrimeAsync(null);
        await writerStore.SaveSettingsAsync((await writerStore.GetSettingsAsync()) with
        {
            GenreTagBlockList = ["Worker Block"]
        });

        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!worker.Current.BlockList.Contains("Worker Block"))
            {
                await Task.Delay(50, timeout.Token);
            }
            Assert.Equal(["Worker Block"], worker.Current.BlockList);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task VocabularyMigration_DoesNotOverwriteLaterOriginalNameChanges()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagAliasRules: [new PersonalGenreAliasRule("Rnb", "RnB")]));
        var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);

        var current = await store.GetSettingsAsync();
        await store.SaveSettingsAsync(current with
        {
            TermEdits = [new PersonalGenreTermEdit("rnb", OriginalName: "R and B")]
        });
        await provider.MigrateAndPrimeAsync(null);

        var after = await store.GetSettingsAsync();
        Assert.Equal("R and B", Assert.Single(after.TermEdits!).OriginalName);
    }

    [Fact]
    public async Task CustomBlockListMigratesUnchanged()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var legacy = LegacySettings(blocked: ["other", "others", "Worldwide", "Misc", "Various"]);

        await provider.MigrateLegacySettingsAsync(legacy);

        var migrated = await store.GetSettingsAsync();
        var blocked = migrated.GenreTagBlockList!.ToList();
        Assert.Contains("Misc", blocked);
        Assert.Contains("Various", blocked);
        Assert.Contains("other", blocked);
        Assert.Contains("Worldwide", blocked);
    }

    /// <summary>
    /// The shipped default rules are re-added when a user's list is missing them.
    ///
    /// This is the behaviour the settings normalizer had before the move, and this
    /// task is a change of ownership, not of meaning. Preserving it matters: if the
    /// migration instead dropped the defaults, a user who never edited the list
    /// would silently lose normalization for values they rely on.
    /// </summary>
    [Fact]
    public async Task ShippedDefaultAliasesAreRestoredTheWayTheyWereBefore()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var legacy = LegacySettings(aliases: [new GenreTagAliasRule { Alias = "Drill", Canonical = "Trap" }]);

        await provider.MigrateLegacySettingsAsync(legacy);

        var migrated = await store.GetSettingsAsync();
        // Keyed the way the normalizer keys them: "Hip-Hop" and "Hip Hop" are the
        // same rule, so the stored list keeps the first and the lookup collapses
        // the rest. A dictionary keyed by the raw alias would be wrong here.
        var aliases = migrated.GenreTagAliasRules!
            .GroupBy(rule => GenreTagAliasNormalizer.ToLookupKey(rule.Alias), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Canonical);

        Assert.Equal("Trap", aliases[GenreTagAliasNormalizer.ToLookupKey("Drill")]);
        Assert.Equal("Afropop", aliases[GenreTagAliasNormalizer.ToLookupKey("Afro-Pop")]);
        Assert.Equal("HipHop", aliases[GenreTagAliasNormalizer.ToLookupKey("Hip-Hop")]);
        // "Hip-Hop" and "Hip Hop" are the same lookup key, so they collapse to one
        // stored rule: the shipped four become three.
        Assert.Equal(3, migrated.GenreTagAliasRules!.Count);
    }

    /// <summary>
    /// A custom alias that shadows a shipped default keeps the user's value, so
    /// the default cannot overwrite a deliberate choice.
    /// </summary>
    [Fact]
    public async Task ACustomAliasOverridesAShippedDefaultOfTheSameName()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var legacy = LegacySettings(aliases: [new GenreTagAliasRule { Alias = "Afro-Pop", Canonical = "Afrobeat" }]);

        await provider.MigrateLegacySettingsAsync(legacy);

        var migrated = await store.GetSettingsAsync();
        var aliases = migrated.GenreTagAliasRules!.ToDictionary(rule => rule.Alias, rule => rule.Canonical);
        Assert.Equal("Afrobeat", aliases["Afro-Pop"]);
    }

    [Fact]
    public async Task RunningTheMigrationTwiceDoesNotOverwriteLaterChanges()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        await provider.MigrateLegacySettingsAsync(LegacySettings(
            enabled: true,
            aliases: [new GenreTagAliasRule { Alias = "FirstRunOnly", Canonical = "Imported" }],
            blocked: ["other"]));

        // The user then changes the values in Genre Intelligence.
        var current = await store.GetSettingsAsync();
        await store.SaveSettingsAsync(current with
        {
            NormalizeGenreTags = false,
            GenreTagBlockList = ["OnlyThis"],
            GenreTagAliasRules = [new PersonalGenreAliasRule("Mine", "Yours")]
        });

        // A second startup must not re-import the legacy values.
        await provider.MigrateLegacySettingsAsync(LegacySettings(
            enabled: true,
            aliases: [new GenreTagAliasRule { Alias = "FirstRunOnly", Canonical = "Imported" }],
            blocked: ["other"]));

        var after = await store.GetSettingsAsync();
        Assert.False(after.NormalizeGenreTags);
        Assert.Equal(new[] { "OnlyThis" }, after.GenreTagBlockList);
        var aliases = after.GenreTagAliasRules!.ToDictionary(rule => rule.Alias, rule => rule.Canonical);
        Assert.Equal("Yours", aliases["Mine"]);
        // The value the first import brought in is gone, which is only possible if
        // the second startup ignored the legacy file rather than re-reading it.
        Assert.False(aliases.ContainsKey("FirstRunOnly"));
    }

    [Fact]
    public async Task MigrationIsSkippedWhenThereAreNoLegacySettings()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, MaxGenres: 3));
        var provider = CreateProvider(store);

        await provider.MigrateLegacySettingsAsync(null);

        // Nothing to import, but the marker is written so a later startup does not
        // pick up a stale configuration file.
        Assert.True(await store.HasMigrationAsync(GenreNormalizationProvider.LegacySettingsMigrationName));
        var after = await store.GetSettingsAsync();
        Assert.Equal(3, after.MaxGenres);
    }

    [Fact]
    public async Task OtherSettingsAreNotDisturbedByTheMigration()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, MaxGenres: 7, IncludeParentGenres: true));
        var provider = CreateProvider(store);

        await provider.MigrateLegacySettingsAsync(LegacySettings());

        var migrated = await store.GetSettingsAsync();
        Assert.True(migrated.Enabled);
        Assert.Equal(7, migrated.MaxGenres);
        Assert.True(migrated.IncludeParentGenres);
    }

    /// <summary>
    /// A save persists what the user configured, with the shipped defaults folded
    /// in alongside it.
    ///
    /// The fold is pre-existing behaviour, not something this move introduced:
    /// the settings normalizer re-added the defaults on every save. The custom
    /// rules survive and the defaults come back, which is what a user who added
    /// one rule to the stock list has always ended up with.
    /// </summary>
    [Fact]
    public async Task SavedNormalizationRoundTripsThroughTheStore()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Enabled: true,
            MaxGenres: 4,
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("A", "B"), new PersonalGenreAliasRule("C", "D")],
            GenreTagBlockList: ["x", "y"]));

        var reloaded = await store.GetSettingsAsync();
        Assert.True(reloaded.NormalizeGenreTags);
        Assert.Equal(4, reloaded.MaxGenres);
        var aliases = reloaded.GenreTagAliasRules!
            .ToDictionary(rule => rule.Alias, rule => rule.Canonical);
        Assert.Equal("B", aliases["A"]);
        Assert.Equal("D", aliases["C"]);
        Assert.Equal("Afropop", aliases["Afro-Pop"]);
        // The block list has no such fold: it has always been purely the user's.
        Assert.Equal(new[] { "x", "y" }, reloaded.GenreTagBlockList);
    }

    [Fact]
    public async Task DefaultBlockedGenresAreSeededOnceAndCanThenBeRemoved()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(LegacySettings());

        var settings = await store.GetSettingsAsync();
        foreach (var value in GenreTagAliasNormalizer.DefaultBlockedGenres)
        {
            Assert.Contains(settings.GenreTagBlockList!, item =>
                GenreTagAliasNormalizer.ToLookupKey(item) == GenreTagAliasNormalizer.ToLookupKey(value));
        }

        // The seeded list is an explicit user list from here on: removing a
        // default sticks, because a configured list is never force-merged.
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagBlockList: settings.GenreTagBlockList!
                .Where(item => !string.Equals(item, "World", StringComparison.OrdinalIgnoreCase))
                .ToArray()));
        await CreateProvider(store).MigrateAndPrimeAsync(LegacySettings());
        var afterRemoval = await store.GetSettingsAsync();
        Assert.DoesNotContain(afterRemoval.EffectiveBlockList, item =>
            string.Equals(item, "World", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(afterRemoval.EffectiveBlockList, item =>
            string.Equals(item, "Worldwide", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UpgradeDoesNotReintroduceDefaultsIntoAnExistingCustomList()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: ["Misc", "other"]));
        await CreateProvider(store).MigrateAndPrimeAsync(null);
        await CreateProvider(store).MigrateAndPrimeAsync(LegacySettings());
        Assert.Equal(["Misc", "other"], (await store.GetSettingsAsync()).EffectiveBlockList);
    }

    [Fact]
    public async Task MigrationFailureRollsBackSettingsAndMarkersAndCanBeRetried()
    {
        var store = CreateStore();
        await store.GetSettingsAsync();
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "library.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER fail_genre_migration BEFORE INSERT ON personal_genre_migration
            WHEN NEW.name = '{GenreNormalizationProvider.DefaultBlockedGenresMigrationName}'
            BEGIN SELECT RAISE(ABORT, 'migration test failure'); END;
            """;
        await command.ExecuteNonQueryAsync();
        var legacy = LegacySettings(blocked: ["custom only"]);

        await Assert.ThrowsAsync<SqliteException>(() => CreateProvider(store).MigrateAndPrimeAsync(legacy));
        Assert.False(await store.HasMigrationAsync(GenreNormalizationProvider.LegacySettingsMigrationName));
        Assert.Null((await store.GetSettingsAsync()).GenreTagBlockList);

        command.CommandText = "DROP TRIGGER fail_genre_migration;";
        await command.ExecuteNonQueryAsync();
        var restarted = CreateProvider(store);
        await restarted.MigrateAndPrimeAsync(legacy);
        Assert.True(await store.HasMigrationAsync(GenreNormalizationProvider.LegacySettingsMigrationName));
        Assert.Equal(["custom only"], restarted.Current.BlockList);
    }

    [Fact]
    public async Task AnUnsetBlockListFallsBackToTheDefault()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true));

        var reloaded = await store.GetSettingsAsync();
        Assert.Null(reloaded.GenreTagBlockList);
        Assert.Equal(GenreTagAliasNormalizer.DefaultBlockedGenres, reloaded.EffectiveBlockList);
    }

    [Fact]
    public async Task AnExplicitlyEmptyBlockListStaysEmpty()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, GenreTagBlockList: []));

        var reloaded = await store.GetSettingsAsync();
        Assert.Empty(reloaded.GenreTagBlockList!);
        Assert.Empty(reloaded.EffectiveBlockList);
    }

    /// <summary>
    /// A save that does not mention the normalization fields leaves them alone.
    ///
    /// This drives the real controller action rather than restating its merge, so
    /// a change to that merge cannot leave the test green against a copy. The
    /// failure it guards against is quiet: the settings API takes one object for
    /// two unrelated features, so a client that only means to change the genre
    /// count sends no normalization fields, and binding those onto a fully
    /// populated record would read their defaults as instructions — switching the
    /// toggle off and resetting the rules through an unrelated edit.
    /// </summary>
    [Fact]
    public async Task APartialSaveDoesNotDiscardTheNormalizationValues()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Enabled: true,
            MaxGenres: 3,
            NormalizeGenreTags: true,
            GenreTagAliasRules: [new PersonalGenreAliasRule("Drill", "Trap")],
            GenreTagBlockList: ["Misc"]));

        var controller = CreateController(store);
        // A client that sends only the resolver fields.
        var result = await controller.UpdateSettings(
            new PersonalGenreSettingsRequest { Enabled = true, MaxGenres = 6 }, CancellationToken.None);

        var returned = ReadResponse(result);
        Assert.Equal(6, returned.MaxGenres);
        Assert.True(returned.NormalizeGenreTags);
        var aliases = returned.GenreTagAliasRules!
            .ToDictionary(rule => rule.Alias, rule => rule.Canonical);
        Assert.Equal("Trap", aliases["Drill"]);
        Assert.Equal(new[] { "Misc" }, returned.GenreTagBlockList);

        // And the same is true of what was persisted, not just what was returned.
        var stored = await store.GetSettingsAsync();
        Assert.True(stored.NormalizeGenreTags);
        Assert.Equal(new[] { "Misc" }, stored.GenreTagBlockList);
    }

    /// <summary>
    /// A full save still writes every value, so the merge does not freeze the
    /// normalization fields against the user's own edits.
    /// </summary>
    [Fact]
    public async Task AFullSaveWritesEveryNormalizationValue()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, MaxGenres: 3));
        var controller = CreateController(store);

        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            Enabled = true,
            MaxGenres = 3,
            NormalizeGenreTags = true,
            GenreTagAliasRules = [new PersonalGenreAliasRule("Drill", "Trap")],
            GenreTagBlockList = ["Misc"]
        }, CancellationToken.None);

        var returned = ReadResponse(result);
        Assert.True(returned.NormalizeGenreTags);
        Assert.Equal(new[] { "Misc" }, returned.GenreTagBlockList);
        var stored = await store.GetSettingsAsync();
        Assert.True(stored.NormalizeGenreTags);
        Assert.Equal(new[] { "Misc" }, stored.GenreTagBlockList);
        var aliases = stored.GenreTagAliasRules!
            .ToDictionary(rule => rule.Alias, rule => rule.Canonical);
        Assert.Equal("Trap", aliases["Drill"]);
    }

    private PersonalGenreApiController CreateController(PersonalGenreStore store)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
        }).Build();
        var repository = new DeezSpoTag.Services.Library.LibraryRepository(
            configuration, NullLogger<DeezSpoTag.Services.Library.LibraryRepository>.Instance);
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(
            store, repository, NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance,
            CreateProvider(store));
        return new PersonalGenreApiController(service);
    }

    /// <summary>
    /// Reads the settings the action returned through the wire shape rather than
    /// the record, so this also covers what a client actually receives.
    /// </summary>
    private static SettingsResponse ReadResponse(Microsoft.AspNetCore.Mvc.IActionResult result)
    {
        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        return System.Text.Json.JsonSerializer.Deserialize<SettingsResponse>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private sealed class SettingsResponse
    {
        public bool Enabled { get; set; }
        public int MaxGenres { get; set; }
        public bool PreserveUnmappedTags { get; set; }
        public bool IncludeParentGenres { get; set; }
        public bool NormalizeGenreTags { get; set; }
        public List<PersonalGenreAliasRule>? GenreTagAliasRules { get; set; }
        public List<string>? GenreTagBlockList { get; set; }
    }

    /// <summary>
    /// The request type must be able to express "not supplied" for every field,
    /// including the toggle. A non-nullable binding would read the absent
    /// boolean as an instruction to switch normalization off.
    /// </summary>
    [Fact]
    public void AnEmptyRequestChangesNothing()
    {
        var request = new PersonalGenreSettingsRequest();
        Assert.Null(request.Enabled);
        Assert.Null(request.MaxGenres);
        Assert.Null(request.PreserveUnmappedTags);
        Assert.Null(request.IncludeParentGenres);
        Assert.Null(request.NormalizeGenreTags);
        Assert.Null(request.GenreTagAliasRules);
        Assert.Null(request.GenreTagBlockList);
    }

    /// <summary>
    /// An explicitly emptied list is an instruction, not an omission, so it is
    /// honoured rather than filled back in from the stored value.
    /// </summary>
    [Fact]
    public async Task APartialSaveStillHonoursAnExplicitlyEmptyList()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Enabled: true, GenreTagBlockList: ["Misc"]));

        await store.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, GenreTagBlockList: []));

        var after = await store.GetSettingsAsync();
        Assert.Empty(after.GenreTagBlockList!);
    }

    /// <summary>
    /// An emptied list survives a restart.
    ///
    /// This is the case an in-process test cannot catch. The schema migration runs
    /// on every startup, and an earlier version normalised an empty stored list
    /// back to NULL on each one, which handed the user the default block list again
    /// every time they launched the app. Emptiness is a durable user decision, so
    /// the assertion has to reopen the database, not re-read the same handle.
    /// </summary>
    [Fact]
    public async Task AnEmptiedBlockListSurvivesAReopen()
    {
        var path = Path.Combine(_directory, "restart.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + path
        }).Build();

        var first = new PersonalGenreStore(configuration);
        await first.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, GenreTagBlockList: []));

        // Reopen: a fresh handle, and the schema migration runs again, exactly as
        // it does on the next application start.
        var second = new PersonalGenreStore(configuration);
        await second.GetSettingsAsync();

        var after = await second.GetSettingsAsync();
        Assert.NotNull(after.GenreTagBlockList);
        Assert.Empty(after.GenreTagBlockList!);
        Assert.Empty(after.EffectiveBlockList);
    }

    /// <summary>
    /// A configured block list also survives a reopen, unchanged.
    /// </summary>
    [Fact]
    public async Task AConfiguredBlockListSurvivesAReopen()
    {
        var path = Path.Combine(_directory, "restart-configured.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + path
        }).Build();

        var first = new PersonalGenreStore(configuration);
        await first.SaveSettingsAsync(new PersonalGenreSettings(Enabled: true, GenreTagBlockList: ["Misc", "Various"]));

        var second = new PersonalGenreStore(configuration);
        await second.GetSettingsAsync();

        var after = await second.GetSettingsAsync();
        Assert.Equal(new[] { "Misc", "Various" }, after.GenreTagBlockList);
    }

    /// <summary>
    /// A host with no Genre Intelligence store still honours the configuration file.
    ///
    /// The worker and API hosts have no library database, so they never get the
    /// provider and never get migrated. Falling back to the shipped defaults there
    /// would quietly switch normalization off for a user who had it on, in exactly
    /// the hosts that write tags.
    /// </summary>
    [Fact]
    public void AHostWithoutTheStoreFallsBackToTheConfigurationFile()
    {
        var root = Path.Combine(_directory, "no-store");
        var configFolder = Path.Combine(root, "deezspotag");
        Directory.CreateDirectory(configFolder);
        File.WriteAllText(Path.Combine(configFolder, "config.json"), """
        {
          "NormalizeGenreTags": true,
          "GenreTagAliasRules": [ { "Alias": "Hip Hop", "Canonical": "HipHop" } ],
          "GenreTagBlockList": [ "other", "Misc" ]
        }
        """);

        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", root);
            // Constructed with no provider, which is how those hosts get it.
            var service = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);

            var settings = service.LoadSettings();

            Assert.True(settings.GenreNormalization.Enabled);
            Assert.Equal(
                "HipHop",
                settings.GenreNormalization.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Hip Hop")]);
            Assert.Equal(new[] { "other", "Misc" }, settings.GenreNormalization.BlockList);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previous);
        }
    }

    [Fact]
    public void TheSnapshotPreparesTheAliasLookupFromGenreIntelligenceValues()
    {
        var snapshot = GenreNormalizationSnapshot.Create(
            enabled: true,
            rules: [new PersonalGenreAliasRule("Hip Hop", "HipHop")],
            blockList: ["other"]);

        Assert.True(snapshot.Enabled);
        Assert.Equal("HipHop", snapshot.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Hip Hop")]);
        Assert.Equal(new[] { "other" }, snapshot.BlockList);
    }

    [Fact]
    public void TheSnapshotIsInertWhenNormalizationIsOff()
    {
        var snapshot = GenreNormalizationSnapshot.Create(
            enabled: false,
            rules: [new PersonalGenreAliasRule("Hip Hop", "HipHop")],
            blockList: ["other"]);

        // The alias map is empty so nothing is rewritten, but the block list still
        // applies: a blocked value was never written, toggle or not.
        Assert.False(snapshot.Enabled);
        Assert.Empty(snapshot.AliasMap);
        Assert.Equal(new[] { "other" }, snapshot.BlockList);
    }

    [Fact]
    public async Task OriginalNamesReachTheSettingsCarrierUsedByDownloads()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: false,
            TermEdits: [new PersonalGenreTermEdit("rnb", OriginalName: "RnB")]));
        var provider = CreateProvider(store);
        await provider.RefreshAsync();
        var settingsService = new DeezSpoTagSettingsService(
            NullLogger<DeezSpoTagSettingsService>.Instance, provider);

        var settings = settingsService.LoadSettings();

        Assert.False(settings.GenreNormalization.Enabled);
        Assert.Equal("RnB", settings.GenreNormalization.AliasMap[
            GenreTagAliasNormalizer.ToLookupKey("Rhythm and Blues")]);
    }

    [Fact]
    public async Task ImportingOriginalNamesRefreshesTheWriterProvider()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(
            store, null!, NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance, provider);

        await service.ImportConfigurationAsync(new PersonalGenreConfiguration(
            1,
            PersonalGenreTaxonomy.Version,
            DateTimeOffset.UtcNow,
            new PersonalGenreSettings(TermEdits: [new PersonalGenreTermEdit("rnb", OriginalName: "RnB")]),
            [],
            [],
            []));

        Assert.True(provider.IsLoaded);
        Assert.Equal("RnB", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("R&B")]);
    }

    [Fact]
    public async Task CustomTaxonChangesRefreshTheWriterProvider()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(
            store, null!, NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance, provider);

        await service.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            "my-term", "My Term", PersonalGenreTaxonKind.Genre, Aliases: ["MT"]));
        Assert.Equal("My Term", provider.Current.AliasMap[GenreTagAliasNormalizer.ToLookupKey("MT")]);

        await service.DeleteCustomTaxonAsync("my-term");
        Assert.False(provider.Current.AliasMap.ContainsKey(GenreTagAliasNormalizer.ToLookupKey("MT")));
    }

    [Fact]
    public async Task SavingThroughGenreIntelligenceRefreshesTheProviderCache()
    {
        var store = CreateStore();
        var provider = CreateProvider(store);
        var repository = new DeezSpoTag.Services.Library.LibraryRepository(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            }).Build(),
            NullLogger<DeezSpoTag.Services.Library.LibraryRepository>.Instance);
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(
            store, repository, NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance, provider);

        // Nothing has read the store yet, so the cache still holds the shipped
        // defaults, which have normalization off.
        Assert.False(provider.IsLoaded);
        Assert.False(provider.Current.Enabled);

        await service.SaveSettingsAsync(new PersonalGenreSettings(
            Enabled: true, NormalizeGenreTags: true, GenreTagBlockList: ["blocked"]));

        // A hot-path consumer must see the new value without a restart.
        Assert.True(provider.IsLoaded);
        Assert.True(provider.Current.Enabled);
        Assert.Equal(new[] { "blocked" }, provider.Current.BlockList);
    }

    /// <summary>
    /// Reading the cache never waits on the database, and before the first load it
    /// reports the shipped defaults rather than blocking the caller.
    ///
    /// This matters because the readers are synchronous download and tag-write
    /// paths. A blocking read there would be a stall in the middle of tagging a
    /// file, and the guardrail suite rejects that shape outright.
    /// </summary>
    [Fact]
    public void ReadingTheCacheBeforeItIsLoadedReturnsTheDefaultsWithoutBlocking()
    {
        var provider = CreateProvider(CreateStore());

        Assert.False(provider.IsLoaded);
        Assert.False(provider.Current.Enabled);
        Assert.Equal(GenreTagAliasNormalizer.DefaultBlockedGenres, provider.Current.BlockList);
        // Reading again must not have quietly marked it loaded either.
        Assert.False(provider.IsLoaded);
    }

    [Fact]
    public async Task CommaListRepairRunsAfterNormalizationMigrations_AndRepairsBothLists()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]));
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            PersonalGenreCompositeProposal.UnknownKind + ":"
                + GenreTagAliasNormalizer.ToLookupKey("House, Mystery"),
            "House, Mystery",
            [],
            Kind: PersonalGenreCompositeProposal.UnknownKind));
        using var provider = CreateProvider(store);
        await provider.MigrateAndPrimeAsync(null);
        var service = new DeezSpoTag.Web.Services.PersonalGenreService(
            store,
            new DeezSpoTag.Services.Library.LibraryRepository(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
                }).Build(),
                NullLogger<DeezSpoTag.Services.Library.LibraryRepository>.Instance),
            NullLogger<DeezSpoTag.Web.Services.PersonalGenreService>.Instance,
            provider);

        await service.RepairCommaJoinedListsAsync();

        Assert.True(await store.HasMigrationAsync(
            DeezSpoTag.Web.Services.PersonalGenreService.CommaListRepairMigrationName));
        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
        var pending = Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal("Mystery", pending.RawValue);
    }

    /// <summary>
    /// The repair must be awaited in startup after the normalization migrations
    /// and before the host starts its workers, or a worker could learn from a
    /// half-repaired database.
    /// </summary>
    [Fact]
    public void CommaListRepairIsWiredAfterNormalizationAndBeforeWorkersStart()
    {
        var program = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Program.cs"));

        // Top-level statements run before the method declarations appear in
        // the file, so check the call order and then the body of the method
        // that startup awaits.
        var initializeCall = program.IndexOf("await InitializeApplicationAsync(app);", StringComparison.Ordinal);
        var hostRun = program.IndexOf("await app.RunAsync();", StringComparison.Ordinal);
        Assert.True(initializeCall >= 0, "startup initialization call missing");
        Assert.True(hostRun > initializeCall, "startup initialization must complete before workers start");

        var bodyStart = program.IndexOf("static async Task InitializeApplicationAsync", StringComparison.Ordinal);
        var bodyEnd = program.IndexOf("static async Task RunStartupMigrationsAsync", StringComparison.Ordinal);
        Assert.True(bodyStart >= 0 && bodyEnd > bodyStart, "startup initialization body missing");
        var body = program[bodyStart..bodyEnd];
        var normalization = body.IndexOf("MigrateAndPrimeAsync", StringComparison.Ordinal);
        var repair = body.IndexOf("RepairCommaJoinedListsAsync", StringComparison.Ordinal);

        Assert.True(normalization >= 0, "normalization migration call missing from startup");
        Assert.True(repair > normalization, "comma-list repair must run after normalization migrations");
    }
}
