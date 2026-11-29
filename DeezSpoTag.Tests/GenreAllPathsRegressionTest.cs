using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Regression coverage for the upgrade gaps found in Genre Intelligence: original
/// values must survive normalization, writers must honour the same spelling and
/// blocking rules, and blocked defaults must remain user-editable.
/// </summary>
public sealed class GenreAllPathsRegressionTest : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "genre-all-paths-" + Guid.NewGuid());

    public GenreAllPathsRegressionTest() => Directory.CreateDirectory(_directory);
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private IConfiguration Configuration(string name = "library.db") => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();

    private static GenreSemanticSnapshot Snapshot(params string[] values)
        => new(values.Select((value, index) =>
            new GenreTagObservation(value, PersonalGenreTaxonKind.Genre, index)).ToList(), DateTimeOffset.UtcNow);

    [Fact]
    public void AWronglyRemovedSpellingIsNotAlsoReportedAsRemoved()
    {
        var normalization = GenreNormalizationSnapshot.Create(
            true, null, null, spellingConventions: [new GenreSpellingConventionOption("hiphop", "HipHop")]);
        var result = GenreNormalizationPreprocessor.Apply(Snapshot("French Hip-Hop"), normalization);

        Assert.Equal("French HipHop", Assert.Single(result.Observations).RawValue);
        Assert.Empty(result.Removed);
    }

    [Fact]
    public void AKnownTermIsNotRenamedIntoAnotherIdentityByAnAliasRule()
    {
        var normalization = GenreNormalizationSnapshot.Create(true,
            [new PersonalGenreAliasRule("Rap", "HipHop")], null);
        var result = GenreNormalizationPreprocessor.Apply(Snapshot("Rap"), normalization);

        Assert.Equal("Rap", Assert.Single(result.Observations).RawValue);
    }

    [Fact]
    public void AnExplicitIgnoreDecisionStillMatchesTheOriginalValueAfterNormalization()
    {
        var normalization = GenreNormalizationSnapshot.Create(true,
            [new PersonalGenreAliasRule("Legacy RnB", "RnB")], null);
        var normalized = GenreNormalizationPreprocessor.Apply(Snapshot("Legacy RnB"), normalization);
        var decision = new PersonalGenreDecision(1, "Legacy RnB", null, PersonalGenreTaxonKind.Genre,
            100, true, PersonalGenreMappingAction.Ignore, "rule");

        var resolved = PersonalGenreResolver.Resolve(normalized.Observations, decisions: [decision]);

        Assert.Contains(resolved.Decisions, item => item.Outcome == "ignored");
    }

    [Theory]
    [InlineData("Rap/Hip-Hop")]
    [InlineData("Worldwide")]
    public void ABlockedOriginalCannotBeResurrectedAsAnotherValue(string blocked)
    {
        var settings = new PersonalGenreSettings(NormalizeGenreTags: true,
            GenreTagBlockList: [blocked],
            SplitRules: [new PersonalGenreSplitRule("Rap/Hip-Hop", ["Rap", "HipHop"])]);
        var normalization = GenreNormalizationSnapshot.Create(settings);
        var output = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            [blocked], normalization.AliasMap, normalization.Enabled, normalization.BlockList);
        Assert.Empty(output);

        var normalized = GenreNormalizationPreprocessor.Apply(Snapshot(blocked), normalization);
        var resolved = PersonalGenreResolver.Resolve(normalized.Observations,
            blockedIdentities: normalization.BlockList);
        Assert.DoesNotContain(blocked, resolved.Genres);
        Assert.DoesNotContain("Rap", resolved.Genres);
        Assert.DoesNotContain("HipHop", resolved.Genres);
    }

    [Fact]
    public void AnApprovedSplitAndAKeptCombinedValueSurviveTheToggleAndTheWriter()
    {
        var settings = new PersonalGenreSettings(NormalizeGenreTags: false,
            SplitRules:
            [
                new PersonalGenreSplitRule("Soul/Funk", ["Soul", "Funk"]),
                new PersonalGenreSplitRule("Rhythm and Blues", [], KeepCombined: true)
            ]);
        var normalization = GenreNormalizationSnapshot.Create(settings);
        Assert.Equal(["Soul", "Funk"], GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["Soul/Funk"], normalization.AliasMap, normalization.Enabled));
        Assert.Equal(["Rhythm and Blues"], GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["Rhythm and Blues"], normalization.AliasMap, splitComposite: true));

        var normalized = GenreNormalizationPreprocessor.Apply(
            Snapshot("Soul/Funk", "Rhythm and Blues"), normalization);
        var resolved = PersonalGenreResolver.Resolve(normalized.Observations,
            settings: settings with { PreserveUnmappedTags = false });
        Assert.Contains("Soul", resolved.Genres.Concat(resolved.Styles));
        Assert.Contains("Funk", resolved.Genres.Concat(resolved.Styles));
        Assert.Contains("Rhythm and Blues", resolved.Preserved.Select(item => item.Value));
    }

    [Theory]
    [InlineData(true, "Alternative CCM", "Album Rock")]
    [InlineData(false, "alternative ccm", "album rock")]
    public void CapitalizationIsHonouredInTheFinalPlannedTags(bool capitalize, string expectedStyle, string expectedGenre)
    {
        var resolution = new PersonalGenreResolution(
            "album rock", ["album rock"], ["alternative ccm"], [], [], [], [],
            [], [], [], [], [], PersonalGenreResolver.Version);
        var plan = GenreSemanticTagIo.PlanFields(resolution, capitalizeGenres: capitalize, canonicalStyleField: "STYLE");

        Assert.Equal(expectedGenre, Assert.Single(plan[PersonalGenreTaxonKind.Genre]));
        Assert.Equal(expectedStyle, Assert.Single(plan[PersonalGenreTaxonKind.Style]));
    }

    [Fact]
    public void AnExplicitOriginalNameOverridesCapitalization()
    {
        var catalog = new PersonalGenreCatalog(null,
            [new PersonalGenreTermEdit("alternative-ccm", OriginalName: "Alternative CCM")]);
        var normalization = GenreNormalizationSnapshot.Create(false, null, null, catalog: catalog);
        var resolution = new PersonalGenreResolution(
            "Alternative CCM", ["Alternative CCM"], [], [], [], [], [],
            [], [], [], [], [], PersonalGenreResolver.Version);
        var plan = GenreSemanticTagIo.PlanFields(resolution, capitalizeGenres: false,
            normalization: normalization, catalog: catalog);

        Assert.Equal("Alternative CCM", Assert.Single(plan[PersonalGenreTaxonKind.Genre]));
    }

    [Fact]
    public async Task AChangedBlockListIsVisibleToAnotherHostWithoutRestarting()
    {
        var configuration = Configuration();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        var writer = new GenreNormalizationProvider(new PersonalGenreStore(configuration),
            NullLogger<GenreNormalizationProvider>.Instance);
        var reader = new GenreNormalizationProvider(new PersonalGenreStore(configuration),
            NullLogger<GenreNormalizationProvider>.Instance);
        await writer.MigrateAndPrimeAsync(null);
        await reader.MigrateAndPrimeAsync(null);
        var store = new PersonalGenreStore(configuration);
        await store.SaveSettingsAsync((await store.GetSettingsAsync()) with
        {
            GenreTagBlockList = ["Shared Block"]
        });

        await reader.RefreshIfChangedAsync();

        Assert.Equal(["Shared Block"], reader.Current.BlockList);
    }

    [Fact]
    public async Task AnUnmodifiedVocabularySaveDoesNotChangeNormalizationOrBlockList()
    {
        var configuration = Configuration();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        var store = new PersonalGenreStore(configuration);
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: false, GenreTagBlockList: ["OnlyThis"]));

        await service.SaveSettingsAsync(new PersonalGenreSettings(AdvancedCompositeNormalization: true));

        var saved = await store.GetSettingsAsync();
        Assert.False(saved.NormalizeGenreTags);
        Assert.Equal(["OnlyThis"], saved.GenreTagBlockList);
    }
}
