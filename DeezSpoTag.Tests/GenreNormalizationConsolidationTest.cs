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
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers advanced composite normalization and explicit consolidation: atomic
/// terms such as R&amp;B stay whole, safe combined values are proposed for a
/// user-approved split, and approved preferences reach every write path.
/// </summary>
public sealed class GenreNormalizationConsolidationTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-consolidation-" + Guid.NewGuid());

    public GenreNormalizationConsolidationTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private IConfiguration Configuration()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            })
            .Build();

    private PersonalGenreStore NewStore() => new(Configuration());

    private static GenreSemanticSnapshot SnapshotOf(params string[] values)
        => new(values.Select((value, index) =>
                new GenreTagObservation(value, PersonalGenreTaxonKind.Genre, index)).ToList(),
            DateTimeOffset.UnixEpoch);

    private static List<string> Apply(
        GenreSemanticSnapshot snapshot,
        bool enabled,
        IReadOnlyList<PersonalGenreConsolidation>? consolidations = null,
        IReadOnlyList<PersonalGenreAliasRule>? rules = null,
        IReadOnlyList<PersonalGenreSplitRule>? splitRules = null)
        => GenreNormalizationPreprocessor.Apply(
                snapshot,
                GenreNormalizationSnapshot.Create(enabled, rules, null, consolidations, splitRules))
            .Observations
            .Where(item => item.InputField == PersonalGenreTaxonKind.Genre)
            .Select(item => item.RawValue)
            .ToList();

    // ---------------------------------------------------------------- consolidation

    [Fact]
    public void Consolidation_RewritesAcrossTaxonomyIdentities()
    {
        var consolidations = new[]
        {
            new PersonalGenreConsolidation("Rap", "hip-hop", "HipHop"),
            new PersonalGenreConsolidation("Rhythm & Blues", "rnb", "R&B")
        };

        var rap = Apply(SnapshotOf("Rap"), enabled: false, consolidations);
        var rnb = Apply(SnapshotOf("Rhythm & Blues"), enabled: false, consolidations);

        Assert.Equal(["Hip-Hop"], rap);
        Assert.Equal(["R&B"], rnb);
    }

    [Fact]
    public void CrossIdentityAliasRule_IsStillDiscardedWithoutAConsolidation()
    {
        var result = Apply(
            SnapshotOf("Rap"),
            enabled: true,
            rules: [new PersonalGenreAliasRule("Rap", "HipHop")]);

        Assert.Equal(["Rap"], result);
    }

    [Fact]
    public void SharedAliasMap_IncludesConsolidationsForOtherConsumers()
    {
        var snapshot = GenreNormalizationSnapshot.Create(
            enabled: false,
            rules: null,
            blockList: null,
            consolidations: [new PersonalGenreConsolidation("Rap", "hip-hop", "HipHop")]);

        Assert.Equal("HipHop", snapshot.AliasMap[GenreTagAliasNormalizer.ToLookupKey("Rap")]);
    }

    [Fact]
    public void FinalTagWriter_AppliesTheConsolidatedSpelling()
    {
        var resolution = new PersonalGenreResolution(
            "Rap", ["Rap"], [], [], [], [], [], [],
            [], [], [], [], PersonalGenreResolver.Version);
        var normalization = GenreNormalizationSnapshot.Create(
            enabled: false,
            rules: null,
            blockList: null,
            consolidations: [new PersonalGenreConsolidation("Rap", "hip-hop", "HipHop")]);

        var plan = GenreSemanticTagIo.PlanFields(resolution, normalization: normalization);

        Assert.Contains("Hip-Hop", plan[PersonalGenreTaxonKind.Genre]);
        Assert.DoesNotContain("Rap", plan[PersonalGenreTaxonKind.Genre]);
    }

    // ---------------------------------------------------------------- atomic splitting

    [Fact]
    public void UnrecognizedComposites_StayWholeForUserDecision()
    {
        var result = Apply(
            SnapshotOf("R&B", "Soul & Funk", "Soul and Funk", "Soul/Funk", "Rhythm and Blues"),
            enabled: true);

        Assert.Contains("R&B", result);
        Assert.Contains("Soul & Funk", result);
        Assert.Contains("Rhythm and Blues", result);
        Assert.DoesNotContain("Soul", result); // not silently split; variants collapse to one composite observation
        Assert.DoesNotContain("R", result);
        Assert.DoesNotContain("B", result);
    }

    [Theory]
    [InlineData("R&B/Soul", new[] { "R&B/Soul" })]
    [InlineData("Hip-Hop & R&B", new[] { "Hip-Hop & R&B" })]
    [InlineData("Rhythm and Blues, Soul", new[] { "Rhythm and Blues", "Soul" })]
    public void MixedComposites_ArePreservedUnlessTheUserApprovesASplit(string raw, string[] expected)
    {
        var result = Apply(SnapshotOf(raw), enabled: true);

        Assert.Equal(expected, result);
        Assert.DoesNotContain("R", result);
        Assert.DoesNotContain("B", result);
    }

    [Fact]
    public void Tokenizer_KeepsCompositeWholeForProposal()
    {
        var checkedValues = new List<string>();
        var tokens = GenreValueTokenizer.Tokenize(
            "Hip-Hop & R&B", null, true, value =>
            {
                checkedValues.Add(value);
                return value is "Hip-Hop" or "R&B";
            });

        Assert.Equal(["Hip-Hop & R&B"], checkedValues);
        Assert.Equal(["Hip-Hop & R&B"], tokens);
    }

    [Fact]
    public void ApprovedSplitRule_ExpandsToSeparateValuesEvenWhenLegacyToggleIsOff()
    {
        var rules = new[]
        {
            new PersonalGenreSplitRule("Soul & Funk", ["Soul", "Funk"]),
            new PersonalGenreSplitRule("Soul and Funk", ["Soul", "Funk"]),
            new PersonalGenreSplitRule("Soul/Funk", ["Soul", "Funk"])
        };

        var result = Apply(SnapshotOf("Soul & Funk", "Soul and Funk", "Soul/Funk"),
            enabled: false, splitRules: rules);

        Assert.Equal(["Soul", "Funk"], result);
    }

    [Fact]
    public void AliasTargetContainingAnd_StaysWholeForUserDecision()
    {
        var result = Apply(
            SnapshotOf("SF"),
            enabled: true,
            rules: [new PersonalGenreAliasRule("SF", "Soul and Funk")]);

        Assert.Equal(["Soul and Funk"], result);
    }

    // ---------------------------------------------------------------- detection and proposals

    [Theory]
    [InlineData("R&B", false)]
    [InlineData("Rhythm and Blues", false)]
    [InlineData("Soul & Funk", true)]
    [InlineData("Soul and Funk", true)]
    [InlineData("Soul/Funk", true)]
    [InlineData("R&B/Soul", true)]
    [InlineData("Simon & Garfunkel", false)]
    public void Detector_OnlyFlagsSafeCombinedValues(string raw, bool expected)
    {
        var detected = GenreCompositeDetector.TryDetect(
            raw, PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split);

        Assert.Equal(expected, detected);
        if (expected)
        {
            Assert.True(split.Parts.Count >= 2);
        }
    }

    [Theory]
    [InlineData("R&B & Soul")]
    [InlineData("Soul & R&B")]
    [InlineData("Contemporary R&B & Soul")]
    public void EmbeddedRnb_RemainsAtomicThroughNormalizationAndCompositeProposal(string raw)
    {
        Assert.Equal([raw], Apply(SnapshotOf(raw), enabled: true));
        Assert.Equal([raw], GenreValueTokenizer.Tokenize(raw, ".mp3", true));
        Assert.True(GenreCompositeDetector.TryDetect(
            raw, PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var proposal));
        Assert.Equal(2, proposal.Parts.Count);
        Assert.DoesNotContain("R", proposal.Parts);
        Assert.DoesNotContain("B", proposal.Parts);
        Assert.Contains(proposal.Parts, part => part.Contains("R&B", StringComparison.OrdinalIgnoreCase));

        var approved = Apply(SnapshotOf(raw), enabled: true,
            splitRules: [new PersonalGenreSplitRule(raw, proposal.Parts)]);
        Assert.Equal(proposal.Parts, approved);
    }

    [Fact]
    public void Detector_ReportsSeparatorTaxonomyAndParentTriggers()
    {
        Assert.True(GenreCompositeDetector.TryDetect(
            "Soul & Funk", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split));

        Assert.Contains("separator", split.TriggerReasons);
        Assert.Contains("taxonomy", split.TriggerReasons);
        Assert.Contains("parents", split.TriggerReasons);
        Assert.False(GenreCompositeDetector.TryDetect(
            "Soul, Funk", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out _));
    }

    [Fact]
    public async Task CompositePreferences_RoundTripThroughTheStore()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            AdvancedCompositeNormalization: true,
            SplitRules: [new PersonalGenreSplitRule("Soul & Funk", ["Soul", "Funk"])],
            Consolidations: [new PersonalGenreConsolidation("Rap", "hip-hop", "HipHop")]));

        var stored = await NewStore().GetSettingsAsync();

        Assert.True(stored.AdvancedCompositeNormalization);
        Assert.Contains(stored.SplitRules!, item => item.SourceValue == "Soul & Funk");
        Assert.Contains(stored.Consolidations!, item => item.SourceValue == "Rap");
    }

    [Fact]
    public async Task UnknownPlainTerms_AreProposedEvenWithCompositeDetectionDisabled()
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var settings = new PersonalGenreSettings(AdvancedCompositeNormalization: false);

        await service.RecordCompositeProposalsAsync(
            settings, SnapshotOf("Quantum Jazz", "R&B", "Hip-Hop/Rap", "Soul & Funk"), CancellationToken.None);

        var pending = await store.GetCompositeProposalsAsync("pending");
        var unknown = Assert.Single(pending, item => item.Kind == "unknown");
        Assert.Equal("Quantum Jazz", unknown.RawValue);
        Assert.Equal("unknown:quantumjazz", unknown.Signature);
        Assert.Empty(unknown.Parts);
        Assert.DoesNotContain(pending, item => item.RawValue is "R&B" or "Hip-Hop/Rap" or "Soul & Funk");
    }

    [Fact]
    public async Task BlockingACombinedTerm_KeepsItsComponentsUsable()
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        Assert.True(GenreCompositeDetector.TryDetect(
            "Dancehall/Ragga", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split));
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            split.Signature, "Dancehall/Ragga", split.Parts,
            SourceValues: ["Dancehall/Ragga", "Ragga/Dancehall"]));
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            GenreTagBlockList: ["Existing Blocked"]));

        var revision = await store.GetSettingsRevisionAsync();
        Assert.True(await service.BlockProposalAsync(split.Signature, revision));

        var settings = await NewStore().GetSettingsAsync();
        Assert.Contains("Existing Blocked", settings.GenreTagBlockList!);
        Assert.Contains("Dancehall/Ragga", settings.GenreTagBlockList!);
        Assert.Contains("Ragga/Dancehall", settings.GenreTagBlockList!);
        Assert.DoesNotContain("Dancehall", settings.GenreTagBlockList!);
        Assert.DoesNotContain("Ragga", settings.GenreTagBlockList!);
        Assert.Single(await store.GetCompositeProposalsAsync("blocked"));
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));
        var normalized = GenreNormalizationSnapshot.Create(settings);
        Assert.True(normalized.AtomicKeys.Contains(GenreTagAliasNormalizer.ToLookupKey("Dancehall/Ragga")));
        Assert.False(normalized.AtomicKeys.Contains(GenreTagAliasNormalizer.ToLookupKey("Dancehall")));
    }

    [Fact]
    public async Task BlockRejectsStaleRevisionWithoutChangingAnything()
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var signature = "unknown:unknown term";
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            signature, "Unknown Term", [], Kind: "unknown"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BlockProposalAsync(signature, "stale-revision"));

        Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.False((await NewStore().GetSettingsAsync()).GenreTagBlockList?.Contains("Unknown Term") ?? false);
    }

    [Fact]
    public async Task BlockingPreservesDefaultEntriesAndExplicitEmptyList()
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var before = (await store.GetSettingsAsync()).EffectiveBlockList;
        Assert.Contains("World", before);
        Assert.Contains("others", before);

        const string first = "unknown:audit unknown";
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            first, "Audit Unknown", [], Kind: "unknown"));
        Assert.True(await service.BlockProposalAsync(first));

        var after = (await NewStore().GetSettingsAsync()).GenreTagBlockList!;
        Assert.Contains("Audit Unknown", after);
        foreach (var entry in before) Assert.Contains(entry, after);

        await store.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: []));
        const string second = "unknown:explicit empty term";
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            second, "Explicit Empty Term", [], Kind: "unknown"));
        Assert.True(await service.BlockProposalAsync(second));

        var explicitAfter = (await NewStore().GetSettingsAsync()).GenreTagBlockList!;
        Assert.Equal(new[] { "Explicit Empty Term" }, explicitAfter.ToArray());
        Assert.DoesNotContain("World", explicitAfter);
        var normalized = GenreNormalizationSnapshot.Create(await NewStore().GetSettingsAsync());
        Assert.True(normalized.AtomicKeys.Contains(GenreTagAliasNormalizer.ToLookupKey("Explicit Empty Term")));
        Assert.False(normalized.AtomicKeys.Contains(GenreTagAliasNormalizer.ToLookupKey("World")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryRawVariantInBothSnapshotsSurvivesWithConsistentOccurrenceCount(bool reversed)
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var settings = new PersonalGenreSettings();
        var first = new[]
        {
            new GenreTagObservation("Audit New", PersonalGenreTaxonKind.Genre, 0),
            new GenreTagObservation("audit new", PersonalGenreTaxonKind.Style, 1)
        };
        var second = new[]
        {
            new GenreTagObservation("AUDIT NEW", PersonalGenreTaxonKind.Style, 0),
            new GenreTagObservation("audit-new", PersonalGenreTaxonKind.Genre, 1)
        };
        if (reversed)
        {
            first = first.Reverse().ToArray();
            second = second.Reverse().ToArray();
        }

        await service.RecordCompositeProposalsAsync(settings, new GenreSemanticSnapshot(first, DateTimeOffset.UnixEpoch), CancellationToken.None);
        await service.RecordCompositeProposalsAsync(settings, new GenreSemanticSnapshot(second, DateTimeOffset.UnixEpoch), CancellationToken.None);

        var reopened = await new PersonalGenreStore(Configuration()).GetCompositeProposalsAsync("pending");
        var proposal = Assert.Single(reopened);
        Assert.Equal("unknown:auditnew", proposal.Signature);
        Assert.Equal(4, proposal.Occurrences);
        foreach (var variant in new[] { "Audit New", "audit new", "AUDIT NEW", "audit-new" })
        {
            Assert.Contains(variant, proposal.SourceValues!);
        }

        Assert.Equal(new[] { "Genre", "Style" }, proposal.Fields!.OrderBy(field => field).ToArray());
    }

    [Fact]
    public async Task ObservationFieldsAndVariantsMergeAcrossSnapshotsAndReopen()
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var settings = new PersonalGenreSettings();
        var genre = new GenreSemanticSnapshot([
            new GenreTagObservation("Unknown Term", PersonalGenreTaxonKind.Genre, 0),
            new GenreTagObservation("Unknown Term", PersonalGenreTaxonKind.Style, 1)
        ], DateTimeOffset.UnixEpoch);
        var styleVariant = new GenreSemanticSnapshot([
            new GenreTagObservation("UNKNOWN TERM", PersonalGenreTaxonKind.Style, 0)
        ], DateTimeOffset.UnixEpoch);

        await service.RecordCompositeProposalsAsync(settings, genre, CancellationToken.None);
        await service.RecordCompositeProposalsAsync(settings, styleVariant, CancellationToken.None);

        var reopened = await new PersonalGenreStore(Configuration()).GetCompositeProposalsAsync("pending");
        var proposal = Assert.Single(reopened);
        Assert.Equal(new[] { "Genre", "Style" }, proposal.Fields!.OrderBy(field => field).ToArray());
        Assert.Contains("Unknown Term", proposal.SourceValues!);
        Assert.Contains("UNKNOWN TERM", proposal.SourceValues!);
        Assert.Equal(2, proposal.Occurrences);
    }

    [Fact]
    public async Task RemovingABlockLetsTheTermBeObservedAgain()
    {
        var store = NewStore();
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var signature = "unknown:reopenedterm";
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            signature, "Reopened Term", [], Kind: "unknown"));
        await service.BlockProposalAsync(signature);
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));

        await store.SaveSettingsAsync(new PersonalGenreSettings(GenreTagBlockList: []));
        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(GenreTagBlockList: []),
            SnapshotOf("Reopened Term"), CancellationToken.None);

        Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Empty(await store.GetCompositeProposalsAsync("blocked"));
    }

    [Fact]
    public async Task SeparatorVariants_CollapseToOneProposalWithAllSourceSpellings()
    {
        var store = NewStore();
        foreach (var raw in new[] { "Soul & Funk", "Soul and Funk", "Soul/Funk" })
        {
            Assert.True(GenreCompositeDetector.TryDetect(
                raw, PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split));
            await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
                split.Signature, raw, split.Parts, SourceValues: split.SourceValues));
        }

        var pending = await store.GetCompositeProposalsAsync("pending");
        var proposal = Assert.Single(pending);
        Assert.Equal(3, proposal.Occurrences);
        Assert.Equal(3, proposal.SourceValues!.Count);
    }

    [Fact]
    public async Task KeepAndIgnore_SuppressFutureProposals()
    {
        var store = NewStore();
        Assert.True(GenreCompositeDetector.TryDetect(
            "Soul & Funk", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split));
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            split.Signature, "Soul & Funk", split.Parts));

        Assert.True(await store.SetCompositeProposalStatusAsync(split.Signature, "kept"));
        Assert.True(await store.IsCompositeProposalSuppressedAsync(split.Signature));
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task KeepingACombinedProposalWritesEveryVariantLiterally()
    {
        var store = NewStore();
        Assert.False(GenreCompositeDetector.TryDetect(
            "Rap/Hip-hop", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out _));
        // A proposal saved by an older build remains a user decision even now
        // that these streaming spellings are recognized aliases, not new splits.
        const string signature = "hip-hop|rap";
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            signature,
            "Rap/Hip-hop",
            ["Rap", "Hip-Hop"],
            SourceValues: ["Rap/Hip-hop", "Hip-Hop/Rap"]));
        var service = new PersonalGenreService(
            store, null!, NullLogger<PersonalGenreService>.Instance);

        Assert.True(await service.KeepCompositeProposalCombinedAsync(signature));

        var settings = await NewStore().GetSettingsAsync();
        Assert.Null(settings.TermEdits);
        Assert.Equal(2, settings.SplitRules!.Count);
        Assert.All(settings.SplitRules!, rule => Assert.True(rule.KeepCombined));
        var normalization = GenreNormalizationSnapshot.Create(settings);
        var raw = new[] { "Rap/Hip-hop", "Hip-Hop/Rap" };
        Assert.Equal(raw, GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            raw, normalization.AliasMap, splitComposite: true));
        var normalized = GenreNormalizationPreprocessor.Apply(SnapshotOf(raw), normalization);
        var resolution = PersonalGenreResolver.Resolve(normalized.Observations,
            settings: settings with { PreserveUnmappedTags = false });
        Assert.Equal(raw, resolution.Preserved.Select(item => item.Value));
        Assert.Single(await store.GetCompositeProposalsAsync("kept"));
    }

    [Fact]
    public async Task KeepingSoulAndFunkProtectsItWhenAutomaticSplittingIsEnabled()
    {
        var store = NewStore();
        Assert.True(GenreCompositeDetector.TryDetect(
            "Soul & Funk", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split));
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            split.Signature,
            "Soul & Funk",
            split.Parts,
            SourceValues: ["Soul & Funk", "Soul and Funk", "Soul/Funk"]));
        var service = new PersonalGenreService(
            store, null!, NullLogger<PersonalGenreService>.Instance);

        Assert.True(await service.KeepCompositeProposalCombinedAsync(split.Signature));

        var settings = await NewStore().GetSettingsAsync();
        Assert.Null(settings.TermEdits);
        var normalization = GenreNormalizationSnapshot.Create(settings with { NormalizeGenreTags = true });
        var kept = GenreNormalizationPreprocessor.Apply(SnapshotOf("Soul/Funk", "Soul and Funk"), normalization);
        Assert.Equal(["Soul/Funk", "Soul and Funk"], kept.Observations.Select(item => item.RawValue));
    }

    [Fact]
    public async Task AcceptingAProposal_CreatesSplitRulesForEverySeparatorVariant()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            Consolidations: [new PersonalGenreConsolidation("Soul & Funk", "soul", "Soul")]));
        Assert.True(GenreCompositeDetector.TryDetect(
            "Soul & Funk", PersonalGenreCatalog.Default, GenreNormalizationSnapshot.Default, out var split));
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            split.Signature,
            "Soul & Funk",
            split.Parts,
            SourceValues: ["Soul & Funk", "Soul and Funk", "Soul/Funk"]));
        var provider = new GenreNormalizationProvider(
            store, NullLogger<GenreNormalizationProvider>.Instance);
        var service = new PersonalGenreService(
            store, null!, NullLogger<PersonalGenreService>.Instance, provider);

        Assert.True(await service.AcceptCompositeProposalAsync(split.Signature));

        var settings = await NewStore().GetSettingsAsync();
        Assert.Equal(3, settings.SplitRules!.Count);
        Assert.DoesNotContain(settings.Consolidations!, item => item.SourceValue == "Soul & Funk");
        Assert.Single(await store.GetCompositeProposalsAsync("accepted"));
        Assert.Equal(["Soul", "Funk"], GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            ["Soul and Funk"], provider.Current.AliasMap, provider.Current.Enabled));
    }

    [Fact]
    public async Task AcceptingANonexistentProposal_DoesNotMutateSettings()
    {
        var store = NewStore();
        var service = new PersonalGenreService(
            store, null!, NullLogger<PersonalGenreService>.Instance);

        Assert.False(await service.AcceptCompositeProposalAsync("soul|funk"));
        var settings = await store.GetSettingsAsync();
        Assert.Null(settings.SplitRules);
    }

    [Fact]
    public async Task CompositeDetection_UsesStoredPreferencesDuringAutoTagResolution()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(AdvancedCompositeNormalization: true));
        var repository = new LibraryRepository(
            Configuration(), NullLogger<LibraryRepository>.Instance);
        var service = new PersonalGenreService(
            store, repository, NullLogger<PersonalGenreService>.Instance);

        await service.ResolveFileAsync(
            trackId: null,
            filePath: "virtual.flac",
            new GenreSemanticSnapshot(
                [new GenreTagObservation("Soul & Funk", PersonalGenreTaxonKind.Genre)],
                DateTimeOffset.UnixEpoch),
            preSnapshot: null,
            new AutoTagGenreIntelligenceSettings(),
            default);

        var pending = await store.GetCompositeProposalsAsync("pending");
        Assert.Contains(pending, item => item.RawValue == "Soul & Funk");
    }

    [Fact]
    public async Task AutoTagResolution_UsesStoredKindOverrides()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            TermEdits: [new PersonalGenreTermEdit("rap", Kind: PersonalGenreTaxonKind.Style)]));
        var repository = new LibraryRepository(
            Configuration(), NullLogger<LibraryRepository>.Instance);
        var service = new PersonalGenreService(
            store, repository, NullLogger<PersonalGenreService>.Instance);

        var resolved = await service.ResolveFileAsync(
            trackId: null,
            filePath: "virtual.flac",
            SnapshotOf("Rap"),
            preSnapshot: null,
            new AutoTagGenreIntelligenceSettings(),
            default);

        Assert.Contains("Rap", resolved.Result.Resolution.Styles);
        Assert.DoesNotContain("Rap", resolved.Result.Resolution.Genres);
    }

    // ---------------------------------------------------------------- API and UI

    [Fact]
    public async Task SettingsSave_RejectsUnknownSplitAndConsolidationTargets()
    {
        var controller = new PersonalGenreApiController(
            new PersonalGenreService(
                NewStore(), null!, NullLogger<PersonalGenreService>.Instance));

        var split = await controller.UpdateSettings(
            new PersonalGenreSettingsRequest
            {
                SplitRules = [new PersonalGenreSplitRule("X & Y", ["X", "Y"])]
            }, default);
        var consolidation = await controller.UpdateSettings(
            new PersonalGenreSettingsRequest
            {
                Consolidations = [new PersonalGenreConsolidation("X", "not-a-genre", "X")]
            }, default);

        Assert.IsType<BadRequestObjectResult>(split);
        Assert.IsType<BadRequestObjectResult>(consolidation);
    }

    [Fact]
    public void UnifiedNormalizationLivesInsideTheSharedVocabularyTable()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var css = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        foreach (var id in new[]
                 {
                     "pgAdvancedCompositeNormalization", "pgTaxonomyTable",
                     "pgCompositeReviewBody", "pgTaxonomyBody",
                     "pgNormalizeGenreTags", "pgGenreBlockList"
                 })
        {
            Assert.Contains("id=\"" + id + "\"", markup, StringComparison.Ordinal);
        }

        foreach (var retired in new[]
                 {
                     "pgIdentitySection", "pgConsolidationsBody",
                     "pgLegacyRulesBody", "pgSpellingAdd"
                 })
        {
            Assert.DoesNotContain("id=\"" + retired + "\"", markup, StringComparison.Ordinal);
        }

        Assert.Contains("<th>Original name</th>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<th>Written as</th>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Existing built-in parent genres", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Observed variants", script, StringComparison.Ordinal);
        Assert.Contains("<th class=\"genre-intelligence-edit-only\">Actions</th>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("pgLearnSpellingVariants", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("pgLearningGenre", markup, StringComparison.Ordinal);
        foreach (var fragment in new[]
                 {
                     "function renderCompositeReview(", "function loadCompositeProposals(",
                     "Needs your decision", "data-pg-original-name", "data-pg-make-original",
                     "Make original",
                     "'Custom'", "'/composite-proposals/'", "advancedCompositeNormalization",
                     "genreTagBlockList: collectBlockList()"
                 })
        {
            Assert.Contains(fragment, script, StringComparison.Ordinal);
        }
        Assert.Contains(".gi-review-block", css, StringComparison.Ordinal);
        Assert.Contains("var(--warning-color)", css, StringComparison.Ordinal);
    }
}
