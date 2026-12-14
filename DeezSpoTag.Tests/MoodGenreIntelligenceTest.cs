using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.Audiomack;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Mood as a Genre Intelligence dimension: the shared mood vocabulary, the
/// Style/Mood overlap preference (Review vs Both), Audiomack's untyped-tag
/// handling, and the Flagged Tags decisions that teach the system.
/// </summary>
public sealed class MoodGenreIntelligenceTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "mood-genre-intelligence-" + Guid.NewGuid());

    public MoodGenreIntelligenceTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        GC.SuppressFinalize(this);
    }

    private IConfiguration Configuration(string name = "library.db")
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();

    private PersonalGenreStore CreateStore(string name = "library.db") => new(Configuration(name));

    private PersonalGenreService CreateService(PersonalGenreStore store, string name = "library.db")
        => new(store, new LibraryRepository(Configuration(name), NullLogger<LibraryRepository>.Instance),
            NullLogger<PersonalGenreService>.Instance);

    private static GenreSemanticSnapshot Snapshot(string raw, PersonalGenreTaxonKind field)
        => new([new GenreTagObservation(raw, field)], DateTimeOffset.UnixEpoch);

    private static AudiomackSongCandidate Candidate(params string[] tagDisplay)
        => new(
            Id: "1", Title: "Song", Artist: "Artist", Album: null, Genre: "afrobeats",
            Mood: null, Isrc: null, Label: null, DurationSeconds: null, ArtworkUrl: null,
            ReleasedDate: null, Url: null, UrlSlug: null, ArtistSlug: null,
            UploaderName: null, AlbumId: null)
        {
            TagDisplay = tagDisplay
        };

    // ------------------------------------------------------------- vocabulary

    [Fact]
    public void MoodVocabulary_KeepsCategoriesDistinct()
    {
        Assert.Contains(MusicMoodCategory.Mood, MusicMoodVocabulary.CategoriesFor("Cozy"));
        Assert.Contains(MusicMoodCategory.Atmosphere, MusicMoodVocabulary.CategoriesFor("Faded"));
        Assert.Contains(MusicMoodCategory.Activity, MusicMoodVocabulary.CategoriesFor("Workout"));
        Assert.True(MusicMoodVocabulary.IsMoodEvidence("Cozy"));
        Assert.True(MusicMoodVocabulary.IsMoodEvidence("Faded"));
        Assert.False(MusicMoodVocabulary.IsMoodEvidence("Workout"));
        Assert.False(MusicMoodVocabulary.IsMoodEvidence("Bongo Flava"));
    }

    [Fact]
    public void Catalog_RecognizesMoodTermsAndKeepsOverlapsAmbiguous()
    {
        var catalog = PersonalGenreCatalog.Default;

        Assert.True(catalog.TryMatch("Cozy", out var cozy));
        Assert.Equal(PersonalGenreTaxonKind.Mood, cozy.Kind);

        // Romantic is both a Style in the researched master and a Mood term:
        // both identities survive and the plain lookup refuses to pick one.
        var lookup = catalog.LookupLabel("Romantic");
        Assert.Equal(PersonalGenreCatalog.LabelLookupStatus.Ambiguous, lookup.Status);
        Assert.Contains(lookup.Candidates, item => item.Kind == PersonalGenreTaxonKind.Style);
        Assert.Contains(lookup.Candidates, item => item.Kind == PersonalGenreTaxonKind.Mood);
        Assert.False(catalog.TryMatch("Romantic", out _));
    }

    // --------------------------------------------------------------- resolver

    [Fact]
    public void MoodWordInStyleField_ResolvesToMoodNotStyle()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Cozy", PersonalGenreTaxonKind.Style)]);

        Assert.Contains("Cozy", resolution.Moods);
        Assert.DoesNotContain("Cozy", resolution.Styles);
        Assert.Contains(resolution.Classifications,
            item => item.Kind == PersonalGenreTaxonKind.Mood && item.Name == "Cozy");
    }

    [Fact]
    public void HeartbreakInStyleField_ResolvesToMood()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Heartbreak", PersonalGenreTaxonKind.Style)]);

        Assert.Contains("Heartbreak", resolution.Moods);
        Assert.Empty(resolution.Styles);
    }

    [Fact]
    public void OverlapInReviewMode_StaysPreservedForADecision()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Romantic", PersonalGenreTaxonKind.Style)]);

        Assert.DoesNotContain("Romantic", resolution.Styles);
        Assert.DoesNotContain("Romantic", resolution.Moods);
        Assert.Contains(resolution.Preserved,
            item => item.Value == "Romantic" && item.InputField == PersonalGenreTaxonKind.Style);
    }

    [Fact]
    public void OverlapInBothMode_WritesToStyleAndMood()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Romantic", PersonalGenreTaxonKind.Style)],
            settings: new PersonalGenreSettings(MoodStyleOverlapBehavior: "both"));

        Assert.Contains("Romantic", resolution.Styles);
        Assert.Contains("Romantic", resolution.Moods);
    }

    [Fact]
    public void SavedBothDecision_WinsOverReviewPreference()
    {
        var lookup = PersonalGenreCatalog.Default.LookupLabel("Romantic");
        var styleId = lookup.Candidates.Single(item => item.Kind == PersonalGenreTaxonKind.Style).Id;
        var moodId = lookup.Candidates.Single(item => item.Kind == PersonalGenreTaxonKind.Mood).Id;

        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Romantic", PersonalGenreTaxonKind.Style)],
            decisions:
            [
                new PersonalGenreDecision(1, "Romantic", styleId, Priority: 1000, Origin: "rule"),
                new PersonalGenreDecision(2, "Romantic", moodId, Priority: 1000, Origin: "rule")
            ]);

        Assert.Contains("Romantic", resolution.Styles);
        Assert.Contains("Romantic", resolution.Moods);
    }

    [Fact]
    public void JoinedMoodValue_IsPreservedEvenWhenUnmappedPreservationIsOff()
    {
        // Providers write several moods as one joined MOOD entry. Every piece
        // is a known mood, so the value is mood evidence already in the right
        // field and must survive regardless of PreserveUnmappedTags; dropping
        // it would let the terminal writer clear a legitimate mood.
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Happy, Sad", PersonalGenreTaxonKind.Mood)],
            settings: new PersonalGenreSettings(PreserveUnmappedTags: false));

        Assert.Contains(resolution.Preserved,
            item => item.Value == "Happy, Sad" && item.InputField == PersonalGenreTaxonKind.Mood);
    }

    [Fact]
    public void JoinedMoodValueWithUnknownPiece_IsNotPreservedWhenPreservationIsOff()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Happy, Brandnewmood", PersonalGenreTaxonKind.Mood)],
            settings: new PersonalGenreSettings(PreserveUnmappedTags: false));

        Assert.DoesNotContain(resolution.Preserved, item => item.Value == "Happy, Brandnewmood");
    }

    [Fact]
    public void BlockListAppliesToMoodField()
    {
        var settings = new PersonalGenreSettings(
            NormalizeGenreTags: true, GenreTagBlockList: ["Cozy"]);
        var catalog = PersonalGenreCatalog.Default;
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);

        var result = GenreNormalizationPreprocessor.Apply(
            Snapshot("Cozy", PersonalGenreTaxonKind.Mood), normalization, catalog);

        Assert.Empty(result.Observations);
        Assert.Contains(result.Removed, item => item.Value == "Cozy");
    }

    [Fact]
    public void PlanFields_CarryMoodDimension()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Cozy", PersonalGenreTaxonKind.Style)]);

        var plan = GenreSemanticTagIo.PlanFields(resolution);

        Assert.Contains("Cozy", plan[PersonalGenreTaxonKind.Mood]);
        Assert.False(plan.TryGetValue(PersonalGenreTaxonKind.Style, out var styles)
            && styles.Contains("Cozy"));
    }

    // -------------------------------------------------------------- Audiomack

    [Fact]
    public void Audiomack_UntypedMoodWordsNeverBecomeStyles()
    {
        var song = Candidate("Bongo Flava", "Faded", "Cozy");

        var styles = AudiomackTaxonomy.CollectStyles(song, titleCase: true);
        var moods = AudiomackTaxonomy.CollectMoods(song, titleCase: true);

        Assert.Contains("Bongo Flava", styles);
        Assert.DoesNotContain(styles, style => string.Equals(style, "Cozy", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(styles, style => string.Equals(style, "Faded", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Cozy", moods);
        Assert.Contains("Faded", moods);
    }

    [Fact]
    public void Audiomack_UntypedMusicalTagsStayMusical()
    {
        var song = Candidate("Afropop", "Highlife", "Love", "Happy");

        var styles = AudiomackTaxonomy.CollectStyles(song, titleCase: true);
        var moods = AudiomackTaxonomy.CollectMoods(song, titleCase: true);

        Assert.Contains("Afropop", styles);
        Assert.Contains("Highlife", styles);
        Assert.DoesNotContain(styles, style => string.Equals(style, "Love", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(styles, style => string.Equals(style, "Happy", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Love", moods);
        Assert.Contains("Happy", moods);
    }

    [Fact]
    public void Audiomack_MoodLikeStyleNamesStayMusical()
    {
        var song = Candidate("Love Songs", "Happy Hardcore");

        var styles = AudiomackTaxonomy.CollectStyles(song, titleCase: true);
        var moods = AudiomackTaxonomy.CollectMoods(song, titleCase: true);

        Assert.Contains("Love Songs", styles);
        Assert.Contains("Happy Hardcore", styles);
        Assert.Empty(moods);
    }

    [Fact]
    public void Audiomack_ActivityLabelsAreNotMoodOrStyleByDefault()
    {
        var song = Candidate("Workout");

        Assert.Empty(AudiomackTaxonomy.CollectStyles(song, titleCase: true));
        Assert.Empty(AudiomackTaxonomy.CollectMoods(song, titleCase: true));
        Assert.Contains("Workout", AudiomackTaxonomy.CollectUntypedTags(song, titleCase: true));
        Assert.Contains("Workout",
            AudiomackTaxonomy.CollectMoods(song, titleCase: true, includeContextMoods: true));
    }

    [Fact]
    public void Audiomack_PageCamelCaseTagFieldsAreParsed()
    {
        using var document = JsonDocument.Parse(
            """{"id":9,"title":"Physical","genre":"pop","displayTags":"K-Pop,Motivation","userTags":"kpop,motivation"}""");
        var candidate = AudiomackSongCandidate.FromJson(document.RootElement);

        Assert.NotNull(candidate);
        Assert.Equal(new[] { "K-Pop", "Motivation" }, candidate!.TagDisplay);
        Assert.Equal(new[] { "kpop", "motivation" }, candidate.UserTags);
    }

    // ------------------------------------------------- proposals and decisions

    [Fact]
    public async Task OverlapInReviewMode_IsFlagged()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(),
            Snapshot("Romantic", PersonalGenreTaxonKind.Style), default);

        var pending = await store.GetCompositeProposalsAsync("pending");
        Assert.Contains(pending, item => item.RawValue == "Romantic");
    }

    [Fact]
    public async Task OverlapInBothMode_IsNotFlagged()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(MoodStyleOverlapBehavior: "both"),
            Snapshot("Romantic", PersonalGenreTaxonKind.Style), default);

        var pending = await store.GetCompositeProposalsAsync("pending");
        Assert.DoesNotContain(pending, item => item.RawValue == "Romantic");
    }

    [Fact]
    public async Task SavedBothDecision_StopsReflagging()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var settings = new PersonalGenreSettings();

        await service.RecordCompositeProposalsAsync(
            settings, Snapshot("Romantic", PersonalGenreTaxonKind.Style), default);
        var pending = await store.GetCompositeProposalsAsync("pending");
        var proposal = Assert.Single(pending, item => item.RawValue == "Romantic");

        Assert.True(await service.AddUnknownAsBothAsync(proposal.Signature));
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));

        await service.RecordCompositeProposalsAsync(
            settings, Snapshot("Romantic", PersonalGenreTaxonKind.Style), default);
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task UnknownMoodWord_CanBeAddedAsMood()
    {
        var store = CreateStore();
        var service = CreateService(store);

        // Faded itself is a seeded Mood term since the 2026-12-11 batch, so
        // use a still-unknown mood word for the Add-as-Mood path.
        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(),
            Snapshot("Brandnewmoodword", PersonalGenreTaxonKind.Style), default);
        var pending = await store.GetCompositeProposalsAsync("pending");
        var proposal = Assert.Single(pending, item => item.RawValue == "Brandnewmoodword");

        Assert.True(await service.AddUnknownAsTaxonAsync(
            proposal.Signature, PersonalGenreTaxonKind.Mood));

        var custom = await store.GetCustomTaxaAsync();
        Assert.Contains(custom, item => item.Name == "Brandnewmoodword" && item.Kind == PersonalGenreTaxonKind.Mood);
    }

    // ------------------------------------------- one shared mood file

    [Fact]
    public void MelodayAssociations_LiveInTheSharedMoodFile()
    {
        var associations = MusicMoodVocabulary.LoadMelodayAssociations();

        Assert.Contains("Savage", associations["Acerbic"]);
        Assert.Contains("Chill", associations["Agreeable"]);

        // The former standalone Meloday file is gone: one mood file serves both.
        var formerPath = Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Resources", "meloday", "assets", "moodmap.json");
        Assert.False(File.Exists(formerPath));
    }

    // ------------------------------------------- flagged-list reconciliation

    private static string UnknownSignature(string raw)
        => PersonalGenreCompositeProposal.UnknownKind + ":" + GenreTagAliasNormalizer.ToLookupKey(raw);

    private static async Task UpsertPending(PersonalGenreStore store, string raw, string field = "Style")
        => await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            UnknownSignature(raw), raw, [], 1, [field],
            Kind: PersonalGenreCompositeProposal.UnknownKind));

    [Fact]
    public async Task SeededMoodTerm_ClearsStaleFlaggedEntry()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await UpsertPending(store, "Cozy");

        var pending = await service.GetCompositeProposalsAsync("pending");

        Assert.DoesNotContain(pending, item => item.RawValue == "Cozy");
        Assert.Contains(await store.GetCompositeProposalsAsync("accepted"),
            item => item.RawValue == "Cozy");
    }

    [Fact]
    public async Task StillUnknownTerm_StaysFlagged()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await UpsertPending(store, "Brandnewmoodword");

        var pending = await service.GetCompositeProposalsAsync("pending");

        Assert.Contains(pending, item => item.RawValue == "Brandnewmoodword");
    }

    [Fact]
    public async Task VocabularyUpdate_ClearsFlaggedEntryImmediately()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await UpsertPending(store, "Brandnewmood");

        await service.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            "custom-brandnewmood", "Brandnewmood", PersonalGenreTaxonKind.Mood));

        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task SwitchingOverlapToBoth_ClearsFlaggedOverlap()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await UpsertPending(store, "Romantic");

        Assert.Contains(await service.GetCompositeProposalsAsync("pending"),
            item => item.RawValue == "Romantic");

        await store.SaveSettingsAsync(new PersonalGenreSettings(MoodStyleOverlapBehavior: "both"));

        Assert.Empty(await service.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task JoinedMoodValue_IsJudgedAsSeparateMoodsNotOneUnknownTerm()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var snapshot = new GenreSemanticSnapshot(
        [
            new GenreTagObservation("Love", PersonalGenreTaxonKind.Mood, 0) { OriginalValue = "Love, Mellow", PhysicalTag = "MOOD" },
            new GenreTagObservation("Mellow", PersonalGenreTaxonKind.Mood, 1) { OriginalValue = "Love, Mellow", PhysicalTag = "MOOD" }
        ], DateTimeOffset.UnixEpoch);

        await service.RecordCompositeProposalsAsync(new PersonalGenreSettings(), snapshot, default);

        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task JoinedMoodProposal_ReconcilesWhenEveryPieceIsKnown()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await UpsertPending(store, "Love, Mellow", "Mood");

        Assert.Empty(await service.GetCompositeProposalsAsync("pending"));
        Assert.Contains(await store.GetCompositeProposalsAsync("accepted"),
            item => item.RawValue == "Love, Mellow");
    }

    [Fact]
    public async Task OverlapPreference_RoundTripsThroughSettingsStore()
    {
        var store = CreateStore();

        await store.SaveSettingsAsync(new PersonalGenreSettings(MoodStyleOverlapBehavior: "both"));

        var loaded = await store.GetSettingsAsync();
        Assert.Equal("both", loaded.EffectiveMoodStyleOverlapBehavior);
    }
}
