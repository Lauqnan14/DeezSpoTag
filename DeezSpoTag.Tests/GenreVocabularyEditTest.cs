using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class GenreVocabularyEditTest
{
    [Fact]
    public void ExplicitListConsolidationStillOverridesDefaultSeparatorProtection()
    {
        var settings = new PersonalGenreSettings(NormalizeGenreTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop")],
            Consolidations: [new PersonalGenreConsolidation("Rap, HipHop", "hip-hop", "HipHop"),
                new PersonalGenreConsolidation(null!, "hip-hop", "HipHop")]);
        var catalog = new PersonalGenreCatalog(null, settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        var result = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(["Rap, HipHop"], normalization.AliasMap,
            splitComposite: true, normalization.BlockList,
            value => GenreTermRecognizer.IsWholeValueRecognized(value, catalog, normalization));
        Assert.Equal("HipHop", Assert.Single(result));
    }

    [Theory]
    [InlineData("Rap, HipHop")]
    [InlineData("HipHop; Rap")]
    public void StreamingSlashAliasesDoNotBorrowCommaOrSemicolonLists(string input)
    {
        var settings = new PersonalGenreSettings(NormalizeGenreTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop")]);
        var catalog = new PersonalGenreCatalog(null, settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        Assert.False(catalog.TryMatch(input, out _));
        Assert.Equal(PersonalGenreCatalog.LabelLookupStatus.None, catalog.LookupLabel(input).Status);
        Assert.False(GenreTermRecognizer.IsWholeValueRecognized(input, catalog, normalization));
        var carrier = new DeezSpoTag.Core.Models.Settings.GenreNormalizationOptions
        {
            AliasMap = normalization.AliasMap, AtomicKeys = normalization.AtomicKeys
        };
        Assert.False(carrier.IsAtomic(input));
        var result = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues([input], normalization.AliasMap,
            splitComposite: true, normalization.BlockList,
            value => GenreTermRecognizer.IsWholeValueRecognized(value, catalog, normalization));
        Assert.Contains("Rap", result);
        Assert.Contains("HipHop", result);
        Assert.Equal(2, result.Count);
        var providerResult = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues([input], normalization.AliasMap,
            splitComposite: true, normalization.BlockList, carrier.IsAtomic);
        Assert.Equal(result, providerResult);
    }

    [Theory]
    [InlineData(".flac", false, false)]
    [InlineData(".mp3", false, false)]
    [InlineData(".m4a", false, false)]
    [InlineData(".flac", true, false)]
    [InlineData(".mp3", true, false)]
    [InlineData(".m4a", true, false)]
    [InlineData(".flac", true, true)]
    [InlineData(".mp3", true, true)]
    [InlineData(".m4a", true, true)]
    public async Task StreamingAliasesAndSeparateListsWriteTheCorrectNumberOfGenres(string extension, bool separateList, bool consolidate)
    {
        using var fixture = await ProviderIdentityTestAudioFactory.CreateAsync(extension);
        Assert.True(fixture.Available, $"ffmpeg could not encode {extension}.");
        var settings = new PersonalGenreSettings(NormalizeGenreTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop")],
            Consolidations: consolidate ? [new PersonalGenreConsolidation("Rap, HipHop", "hip-hop", "HipHop")] : null);
        var catalog = new PersonalGenreCatalog(null, settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        using (var file = TagLib.File.Create(fixture.Path))
        {
            file.Tag.Genres = separateList ? ["Rap, HipHop"] : ["Hip-Hop/Rap", "Rap/Hip-Hop", "Hip Hop"];
            file.Save();
        }
        GenreSemanticSnapshot snapshot;
        using (var file = TagLib.File.Create(fixture.Path))
            snapshot = GenreSemanticTagIo.ReadSnapshot(file, extension, "STYLE", catalog, normalization);
        var normalized = GenreNormalizationPreprocessor.Apply(snapshot, normalization, catalog);
        var resolution = PersonalGenreResolver.Resolve(normalized.Observations, settings: settings);
        var plan = GenreSemanticTagIo.PlanFields(resolution, normalization: normalization, catalog: catalog);
        var expectedCount = separateList && !consolidate ? 2 : 1;
        Assert.Equal(expectedCount, plan[PersonalGenreTaxonKind.Genre].Count);
        Assert.Contains("HipHop", plan[PersonalGenreTaxonKind.Genre]);
        Assert.Equal(separateList && !consolidate, plan[PersonalGenreTaxonKind.Genre].Contains("Rap"));
        var config = new LocalAutoTagRunner.AutoTagRunnerConfig { Tags = ["genre", "style"] };
        var write = typeof(LocalAutoTagRunner).GetMethod("WriteGenreIntelligenceTags",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        write.Invoke(null, [fixture.Path, config, resolution, plan]);
        using var written = TagLib.File.Create(fixture.Path);
        Assert.Equal(expectedCount, written.Tag.Genres.Length);
        Assert.Contains("HipHop", written.Tag.Genres);
        Assert.Equal(separateList && !consolidate, written.Tag.Genres.Contains("Rap"));
    }

    [Fact]
    public void ShippedOriginalNamesAreAuthoritativeWhileDefaultRulesRemainStored()
    {
        var settings = new PersonalGenreSettings();
        var normalization = GenreNormalizationSnapshot.Create(settings, PersonalGenreCatalog.Default);

        Assert.Contains(settings.EffectiveAliasRules, rule => rule.Alias == "Hip-Hop" && rule.Canonical == "HipHop");
        Assert.Equal("Hip-Hop", GenreTagAliasNormalizer.NormalizeValue("Hip Hop", normalization.AliasMap));
        Assert.Equal("Hip-Hop", GenreTagAliasNormalizer.NormalizeValue("HipHop", normalization.AliasMap));
    }

    [Fact]
    public void OriginalNameAppliesToTheTermIdNameAndEveryAlias()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("rnb", OriginalName: "RnB")
        ]);
        var normalization = GenreNormalizationSnapshot.Create(
            new PersonalGenreSettings(NormalizeGenreTags: false), catalog);

        foreach (var value in new[] { "rnb", "R&B", "Rnb", "R and B", "Rhythm and Blues", "RnB" })
        {
            Assert.True(catalog.TryMatch(value, out var term));
            Assert.Equal("rnb", term.Id);
            Assert.Equal("RnB", GenreTagAliasNormalizer.NormalizeValue(value, normalization.AliasMap));
        }
    }

    [Fact]
    public void RnBSwingShippedNameIsCanonicalizedForDisplayAndFileWrites()
    {
        var catalog = PersonalGenreCatalog.Default;
        var normalization = GenreNormalizationSnapshot.Create(
            new PersonalGenreSettings(NormalizeGenreTags: false), catalog);

        Assert.True(catalog.TryGetById("rnb-swing", out var term));
        Assert.Equal("R&B/Swing", term.Name);
        Assert.Contains("RnB/Swing", term.Aliases!);

        foreach (var value in new[] { "RnB/Swing", "R&B/Swing" })
        {
            Assert.True(catalog.TryMatch(value, out var matched));
            Assert.Equal("rnb-swing", matched.Id);
            Assert.Equal("R&B/Swing", GenreTagAliasNormalizer.NormalizeValue(value, normalization.AliasMap));
        }

        // The provider-stage writer applies the same correction before capitalization.
        var providerWrite = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["RnB/Swing", "Alternative RnB"],
            normalization.AliasMap,
            splitComposite: false);
        Assert.Equal(["R&B/Swing", "Alternative R&B"], providerWrite);

        // The final writer corrects the spelling in whichever tag the file carries.
        var fromGenre = GenreSemanticTagIo.PlanFields(
            Resolution(genres: ["RnB/Swing"]),
            normalization: normalization,
            catalog: catalog);
        Assert.Equal(["R&B/Swing"], fromGenre[PersonalGenreTaxonKind.Genre]);

        var fromStyle = GenreSemanticTagIo.PlanFields(
            Resolution(styles: ["RnB/Swing"]),
            normalization: normalization,
            catalog: catalog);
        Assert.Equal(["R&B/Swing"], fromStyle[PersonalGenreTaxonKind.Style]);
    }

    [Fact]
    public void AliasesAreUniqueByLookupKey()
    {
        var taxon = PersonalGenreCatalog.Default.Taxa.Single(item => item.Id == "hip-hop");
        var aliases = taxon.Aliases ?? [];
        var keys = aliases.Select(GenreTagAliasNormalizer.ToLookupKey).ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Contains(aliases, alias =>
            GenreTagAliasNormalizer.ToLookupKey(alias) == GenreTagAliasNormalizer.ToLookupKey("Rap/Hip-Hop"));
        Assert.Contains(aliases, alias =>
            GenreTagAliasNormalizer.ToLookupKey(alias) == GenreTagAliasNormalizer.ToLookupKey("Hip-Hop/Rap"));
    }

    [Fact]
    public void APreferredStyleSpellingIsUsedForDetectionAndBothFileWriters()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("alt-rnb", OriginalName: "Alternative RnB")
        ]);
        var normalization = GenreNormalizationSnapshot.Create(
            new PersonalGenreSettings(NormalizeGenreTags: false), catalog);

        foreach (var value in new[] { "Alternative R&B", "Alternative RnB", "Alt R&B" })
        {
            Assert.True(catalog.TryMatch(value, out var term));
            Assert.Equal("alt-rnb", term.Id);
            Assert.Equal("Alternative RnB", GenreTagAliasNormalizer.NormalizeValue(value, normalization.AliasMap));
        }

        var providerWrite = GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["Alternative R&B", "Alt R&B"],
            normalization.AliasMap,
            splitComposite: false);
        Assert.Equal(["Alternative RnB"], providerWrite);

        var finalWrite = GenreSemanticTagIo.PlanFields(
            Resolution(styles: ["Alternative R&B"]),
            normalization: normalization,
            catalog: catalog);
        Assert.Equal(["Alternative RnB"], finalWrite[PersonalGenreTaxonKind.Style]);
    }

    [Fact]
    public void OriginalNameIsAppliedByTheFinalWriter()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("rnb", OriginalName: "RnB")
        ]);
        var normalization = GenreNormalizationSnapshot.Create(
            new PersonalGenreSettings(NormalizeGenreTags: false), catalog);

        var plan = GenreSemanticTagIo.PlanFields(
            Resolution(genres: ["R&B"]),
            normalization: normalization,
            catalog: catalog,
            spellingConventions: [new PersonalGenreSpellingConvention("rnb", "R and B")]);

        Assert.Equal(["RnB"], plan[PersonalGenreTaxonKind.Genre]);
    }

    [Fact]
    public void RenamingPreservesThePreviousNameAsAnAliasAndPartialEditsKeepIt()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("rnb", OriginalName: "RnB"),
            new PersonalGenreTermEdit("rnb", Kind: PersonalGenreTaxonKind.Style)
        ]);

        Assert.True(catalog.TryGetById("rnb", out var term));
        Assert.Equal("RnB", term.Name);
        Assert.Equal(PersonalGenreTaxonKind.Style, term.Kind);
        Assert.Contains("R&B", term.Aliases!);
        Assert.True(catalog.TryMatch("R&B", out var matched));
        Assert.Equal("rnb", matched.Id);
    }

    [Fact]
    public void ConsolidationWritesTheTargetsCurrentOriginalName()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop")
        ]);
        var normalization = GenreNormalizationSnapshot.Create(
            new PersonalGenreSettings(
                Consolidations: [new PersonalGenreConsolidation("Rap", "hip-hop", "Hip-Hop")]),
            catalog);

        Assert.Equal("HipHop", GenreTagAliasNormalizer.NormalizeValue("Rap", normalization.AliasMap));
    }

    [Fact]
    public void ASharedSpellingRewritesTheWordWithoutMergingTheTerms()
    {
        var conventions = new[] { new PersonalGenreSpellingConvention("hiphop", "HipHop") };

        Assert.Equal("HipHop", DeezSpoTag.Services.Genre.GenreSpellingConventions.Apply("Hip-Hop", conventions));
        Assert.Equal("Kenyan HipHop", DeezSpoTag.Services.Genre.GenreSpellingConventions.Apply("Kenyan hip hop", conventions));
        Assert.Equal("Kapuka", DeezSpoTag.Services.Genre.GenreSpellingConventions.Apply("Kapuka", conventions));
    }

    [Fact]
    public void TheWritePlanAppliesASharedSpellingToWhatWouldBeWritten()
    {
        var plan = GenreSemanticTagIo.PlanFields(
            Resolution(genres: ["Hip-Hop"]),
            spellingConventions: [new PersonalGenreSpellingConvention("hiphop", "HipHop")]);

        Assert.Equal(["HipHop"], plan[PersonalGenreTaxonKind.Genre]);
    }

    [Fact]
    public void TheCleanupPreviewAppliesTheSameSpellingConventionsAsTheWriter()
    {
        var resolution = Resolution(genres: ["Hip-Hop"]);
        var preview = GenreCleanupPreviewBuilder.Build(new GenreCleanupPreviewBuilder.GenreCleanupPreviewOptions
        {
            Resolution = resolution,
            BeforeObservations = [],
            RemovedByNormalization = [],
            SpellingConventions = [new PersonalGenreSpellingConvention("hiphop", "HipHop")]
        });

        Assert.Equal(["HipHop"], preview.AfterGenres);
    }

    [Fact]
    public void MakingAnAliasTheOriginalNameKeepsTheIdAndTheOtherAliases()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("kapuka", OriginalName: "Boomba", Aliases: ["Kapuka", "Kapuka rap"])
        ]);

        Assert.True(catalog.TryGetById("kapuka", out var term));
        Assert.Equal("Boomba", term.Name);
        Assert.Contains("Kapuka rap", term.Aliases!);
        Assert.DoesNotContain("Boomba", term.Aliases!);
    }

    [Fact]
    public void OriginalNameCanBeChangedToANewPreferredSpelling()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("hip-hop", OriginalName: "Hip Hop Style")
        ]);

        Assert.True(catalog.TryGetById("hip-hop", out var term));
        Assert.Equal("Hip Hop Style", term.Name);
        Assert.Contains("Hip-Hop", term.Aliases!);
        Assert.True(catalog.TryMatch("Hip Hop Style", out var matched));
        Assert.Equal("hip-hop", matched.Id);
    }

    [Fact]
    public void RenamingWithAnExplicitAliasListStillKeepsThePreviousOriginalName()
    {
        var catalog = new PersonalGenreCatalog(edits:
        [
            new PersonalGenreTermEdit("rnb", OriginalName: "RnB", Aliases: ["R and B"])
        ]);

        Assert.True(catalog.TryGetById("rnb", out var term));
        Assert.Equal("RnB", term.Name);
        Assert.Contains("R&B", term.Aliases!);
        Assert.Contains("R and B", term.Aliases!);
    }

    [Fact]
    public void APromotedAliasOwnedByAnotherTermIsRefusedAndStaysAnAlias()
    {
        var custom = new List<PersonalGenreTaxon>
        {
            new("test-alpha", "Alpha", PersonalGenreTaxonKind.Genre, Aliases: ["Beta"]),
            new("test-beta", "Beta", PersonalGenreTaxonKind.Genre)
        };
        var catalog = new PersonalGenreCatalog(
            customTaxa: custom,
            edits: [new PersonalGenreTermEdit("test-alpha", OriginalName: "Beta")]);

        Assert.True(catalog.TryGetById("test-alpha", out var refused));
        Assert.Equal("Alpha", refused.Name);
        Assert.Contains("Beta", refused.Aliases!);
        Assert.True(catalog.TryMatch("beta", out var matched));
        Assert.Equal("test-beta", matched.Id);
    }

    [Fact]
    public async Task SavedVocabularyEditsAndSpellingConventionsSurviveAStoreReload()
    {
        var directory = Directory.CreateTempSubdirectory("pg-vocab-edit-");
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(directory.FullName, "library.db")
            }).Build();
            var store = new PersonalGenreStore(configuration);
            await store.SaveSettingsAsync(new PersonalGenreSettings(
                TermEdits:
                [
                    new PersonalGenreTermEdit(
                        "kapuka",
                        OriginalName: "Boomba",
                        Aliases: ["Kapuka", "Kapuka rap"]),
                    new PersonalGenreTermEdit("rnb", OriginalName: "RnB")
                ],
                SpellingConventions: [new PersonalGenreSpellingConvention("hiphop", "HipHop")]));

            var stored = await new PersonalGenreStore(configuration).GetSettingsAsync();
            var edit = Assert.Single(stored.TermEdits!, item => item.TaxonId == "kapuka");
            Assert.Equal("Boomba", edit.OriginalName);
            Assert.Equal(["Kapuka", "Kapuka rap"], edit.Aliases);
            Assert.Equal("RnB", Assert.Single(stored.TermEdits!, item => item.TaxonId == "rnb").OriginalName);
            var convention = Assert.Single(stored.SpellingConventions!);
            Assert.Equal("hiphop", convention.Key);
            Assert.Equal("HipHop", convention.Spelling);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheRegionalImportLeavesAnUnresearchedEuropeTermInPlace()
    {
        Assert.True(ResearchedGenreCatalog.Current.TryGetById("georgian", out var georgian));
        Assert.Contains("europe", georgian.Regions);
        Assert.Null(georgian.Research);
    }

    private static PersonalGenreResolution Resolution(
        IReadOnlyList<string>? genres = null,
        IReadOnlyList<string>? styles = null,
        IReadOnlyList<string>? substyles = null,
        IReadOnlyList<string>? contexts = null,
        IReadOnlyList<string>? scenes = null,
        IReadOnlyList<string>? languages = null,
        IReadOnlyList<PreservedTagValue>? preserved = null)
        => new(
            genres?.FirstOrDefault(),
            genres ?? [],
            styles ?? [],
            substyles ?? [],
            contexts ?? [],
            scenes ?? [],
            languages ?? [],
            preserved ?? [],
            [],
            [],
            [],
            [],
            PersonalGenreResolver.Version);
}
