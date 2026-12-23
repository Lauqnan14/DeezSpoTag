using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
/// Auto-Split Known Tags: an opt-in, default-off learning preference. When on,
/// known pieces of a composite are separated using the taxonomy, blocked pieces
/// are omitted using the expanded blocklist, and unknown pieces are preserved
/// exactly as found (when Preserve Unrecognizable Tags is on) while remaining
/// flagged. Existing user preferences are never overwritten.
/// </summary>
public sealed class GenreAutoSplitKnownTagsTest : IDisposable
{
    private static readonly char[] Shipped = ['/', '\\', '&'];

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-auto-split-" + Guid.NewGuid());

    public GenreAutoSplitKnownTagsTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        GC.SuppressFinalize(this);
    }

    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private IConfiguration Configuration(string name = "library.db")
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();

    private PersonalGenreStore CreateStore(string name = "library.db") => new(Configuration(name));

    private PersonalGenreService CreateService(PersonalGenreStore store, string name = "library.db")
        => new(store, new LibraryRepository(Configuration(name), NullLogger<LibraryRepository>.Instance),
            NullLogger<PersonalGenreService>.Instance);

    private static bool AutoSplit(string value, out IReadOnlyList<PersonalGenreReviewComponent> pieces)
        => GenreCompositeDetector.TryAutoSplitKnownTags(
            value, PersonalGenreCatalog.Default,
            GenreNormalizationSnapshot.Create(new PersonalGenreSettings(), PersonalGenreCatalog.Default),
            Shipped, out pieces);

    private static GenreSemanticSnapshot Snapshot(string raw, PersonalGenreTaxonKind field = PersonalGenreTaxonKind.Genre)
        => new([new GenreTagObservation(raw, field)], DateTimeOffset.UnixEpoch);

    /// <summary>
    /// One container value that held several tags: every observation carries
    /// its own token as RawValue and the joined string only as OriginalValue,
    /// exactly as the semantic reader records an ID3/MP4 list.
    /// </summary>
    private static GenreSemanticSnapshot ListSnapshot(
        string original,
        params string[] values)
        => new(values.Select((value, index) =>
            new GenreTagObservation(value, PersonalGenreTaxonKind.Genre, index)
            {
                OriginalValue = original,
                PhysicalTag = "TCON"
            }).ToArray(), DateTimeOffset.UnixEpoch);

    // ---------------------------------------------------------------- detector

    [Fact]
    public void PartiallyKnownComposite_KeepsUnknownPieceWholeAndMarksWorldBlocked()
    {
        Assert.True(AutoSplit("World/African/African Dancehall", out var pieces));

        Assert.Equal(new[] { "World", "African", "African Dancehall" },
            pieces.Select(item => item.Raw).ToArray());
        Assert.False(pieces[0].Resolved);
        Assert.True(pieces[0].Blocked);
        Assert.Equal("african", pieces[1].TaxonId);
        // African Music is a Genre in the researched taxonomy (2026-12-11 batch).
        Assert.Equal("Genre", pieces[1].Kind);
        Assert.False(pieces[1].Blocked);
        Assert.True(pieces[2].Resolved);
        Assert.Equal("african-dancehall", pieces[2].TaxonId);
        Assert.Equal("Style", pieces[2].Kind);
        Assert.False(pieces[2].Blocked);
    }

    [Fact]
    public void SeparatorPiecesAreJudgedWhole_NeverCarvedWordByWord()
    {
        Assert.True(AutoSplit("International Rap/Hip-Hop", out var pieces));

        // The splitter is the separator: "International Rap" is one piece and
        // one user decision, exactly like "African Dancehall".
        Assert.Equal(new[] { "International Rap", "Hip-Hop" },
            pieces.Select(item => item.Raw).ToArray());
        Assert.False(pieces[0].Resolved);
        Assert.False(pieces[0].Blocked);
        Assert.Equal("hip-hop", pieces[1].TaxonId);
        Assert.Equal("Genre", pieces[1].Kind);

        // A space-separated phrase on its own is never decomposed either.
        Assert.False(AutoSplit("International Rap", out _));
        Assert.False(AutoSplit("Soul Funk", out _));
    }

    [Fact]
    public void CommaListSegments_AreSplitFirstAndBlockedPieceIsMarked()
    {
        Assert.True(AutoSplit("Country, Folk, World, & Country, Folk", out var pieces));

        Assert.Equal(new[] { "Country", "Folk", "World", "Country", "Folk" },
            pieces.Select(item => item.Raw).ToArray());
        Assert.True(pieces[0].Resolved);
        Assert.False(pieces[2].Resolved);
        Assert.True(pieces[2].Blocked);
        Assert.True(GenreCompositeDetector.TrySplitForReview(
            "Country, Folk, World, & Country, Folk", PersonalGenreCatalog.Default,
            GenreNormalizationSnapshot.Create(new PersonalGenreSettings(), PersonalGenreCatalog.Default),
            Shipped, out var reviewPieces));
        Assert.True(reviewPieces.Single(item => item.Raw == "World").Blocked);
    }

    [Fact]
    public void AtomicNames_AreNeverTornApart()
    {
        Assert.True(AutoSplit("R&B/Soul", out var pieces));

        Assert.Equal(new[] { "R&B", "Soul" }, pieces.Select(item => item.Raw).ToArray());
        Assert.True(pieces[0].Atomic);
        Assert.Equal("rnb", pieces[0].TaxonId);
    }

    [Fact]
    public void UnknownOrSingleValues_AreNotAutoSplit()
    {
        Assert.False(AutoSplit("Heartbreak", out _));
        Assert.False(AutoSplit("Frobnicator/Glorb", out _));
        Assert.False(AutoSplit("Soul", out _));
    }

    [Fact]
    public void SplitReview_MarksBlockedIdentitiesEvenWhenResolved()
    {
        Assert.True(GenreCompositeDetector.TrySplitForReview(
            "International/Soul", PersonalGenreCatalog.Default,
            GenreNormalizationSnapshot.Create(new PersonalGenreSettings(), PersonalGenreCatalog.Default),
            Shipped, out var components));

        Assert.True(components[0].Resolved);
        Assert.True(components[0].Blocked);
        Assert.False(components[1].Blocked);
    }

    // ------------------------------------------------------- runtime pipeline

    private static PersonalGenreResolution ResolveWithAutoSplit(
        string raw, PersonalGenreTaxonKind field, PersonalGenreSettings settings)
    {
        var catalog = PersonalGenreCatalog.Default;
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        var snapshot = Snapshot(raw, field);
        IReadOnlyList<RemovedGenreTagValue> expanderRemoved = [];
        if (settings.AutoSplitKnownTags)
        {
            var expansion = GenreAutoSplitExpander.Expand(snapshot, catalog, normalization, Shipped);
            snapshot = expansion.Snapshot;
            expanderRemoved = expansion.Removed;
        }

        var preprocessed = GenreNormalizationPreprocessor.Apply(snapshot, normalization, catalog);
        return PersonalGenreResolver.Resolve(
            preprocessed.Observations,
            settings: settings,
            removedByNormalization: expanderRemoved.Concat(preprocessed.Removed).ToArray());
    }

    [Fact]
    public void Runtime_FirstEncounter_SplitsInItsOwnRun()
    {
        var result = ResolveWithAutoSplit(
            "World/African/African Dancehall", PersonalGenreTaxonKind.Genre,
            new PersonalGenreSettings(AutoSplitKnownTags: true));

        Assert.Equal(new[] { "African Music" }, result.Genres);
        Assert.Equal(new[] { "African Dancehall" }, result.Styles);
        Assert.Empty(result.Preserved);
        Assert.Contains(result.Decisions,
            decision => decision.Outcome == "blocked" && decision.RawValue == "World");
    }

    [Fact]
    public void Runtime_CommaListSeparatorsAndBlockedPieceNeverReachPreservedTags()
    {
        var result = ResolveWithAutoSplit(
            "Country, Folk, World, & Country, Folk", PersonalGenreTaxonKind.Genre,
            new PersonalGenreSettings(AutoSplitKnownTags: true));

        Assert.Contains("Country", result.Genres);
        Assert.Contains("Folk", result.Genres);
        Assert.Empty(result.Preserved);
        Assert.Contains(result.Decisions,
            decision => decision.Outcome == "blocked" && decision.RawValue == "World");
    }

    [Fact]
    public void Runtime_LegacyNormalization_CommaListDoesNotInventCountryFolkStyle()
    {
        var result = ResolveWithAutoSplit(
            "Country, Folk, World, & Country, Folk", PersonalGenreTaxonKind.Genre,
            new PersonalGenreSettings(NormalizeGenreTags: true));

        Assert.Equal(new[] { "Country", "Folk" }, result.Genres);
        Assert.Empty(result.Styles);
        Assert.Empty(result.Preserved);
    }

    [Fact]
    public void Runtime_SemicolonList_BlockedPieceDroppedEvenWithNormalizationOff()
    {
        var result = ResolveWithAutoSplit(
            "Country; World; Folk", PersonalGenreTaxonKind.Genre,
            new PersonalGenreSettings());

        Assert.Equal(new[] { "Country", "Folk" }, result.Genres);
        Assert.Empty(result.Preserved);
    }

    [Fact]
    public void Runtime_AutoSplitOff_PreservesWholeComposite()
    {
        var result = ResolveWithAutoSplit(
            "World/African/African Dancehall", PersonalGenreTaxonKind.Genre,
            new PersonalGenreSettings());

        Assert.Empty(result.Genres);
        Assert.Empty(result.Styles);
        Assert.Equal(new[] { "World/African/African Dancehall" },
            result.Preserved.Select(item => item.Value));
    }

    [Fact]
    public void Runtime_StyleField_SplitsBySeparatorAndPreservesUnknownPiece()
    {
        var result = ResolveWithAutoSplit(
            "International Rap/Hip-Hop", PersonalGenreTaxonKind.Style,
            new PersonalGenreSettings(AutoSplitKnownTags: true));

        Assert.Equal(new[] { "Hip-Hop" }, result.Genres);
        Assert.Empty(result.Styles);
        var preserved = Assert.Single(result.Preserved);
        Assert.Equal("International Rap", preserved.Value);
        Assert.Equal(PersonalGenreTaxonKind.Style, preserved.InputField);
    }

    [Fact]
    public void Runtime_ExistingSavedRuleTakesPrecedenceOverAutoDetection()
    {
        var result = ResolveWithAutoSplit(
            "World/African/African Dancehall", PersonalGenreTaxonKind.Genre,
            new PersonalGenreSettings(
                AutoSplitKnownTags: true,
                SplitRules: [new PersonalGenreSplitRule(
                    "World/African/African Dancehall", ["African", "African Dancehall"])]));

        Assert.Equal(new[] { "African Music" }, result.Genres);
        Assert.Equal(new[] { "African Dancehall" }, result.Styles);
        Assert.Empty(result.Preserved);
    }

    // ---------------------------------------------------------------- service

    [Fact]
    public async Task DefaultOff_CreatesNoRuleAndOnlyFlagsTheValue()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(), Snapshot("World/African/African Dancehall"), default);

        var settings = await CreateStore().GetSettingsAsync();
        Assert.False(settings.AutoSplitKnownTags);
        Assert.Empty(settings.SplitRules ?? []);
        Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task On_PartialKnown_CreatesRuleAndRemainsAsUnknownPieceOnly()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var settings = new PersonalGenreSettings(AutoSplitKnownTags: true);

        await service.RecordCompositeProposalsAsync(
            settings, Snapshot("World/African/African Dancehall"), default);

        var reopened = CreateStore();
        var stored = await reopened.GetSettingsAsync();
        var rule = Assert.Single(stored.SplitRules!.Where(item =>
            item.SourceValue == "World/African/African Dancehall"));
        Assert.Equal(new[] { "African Music", "African Dancehall" }, rule.Parts);

        // The blocked piece is omitted, not persisted as a new blocklist entry:
        // the stored list stays null (never configured) with shipped defaults.
        Assert.Null(stored.GenreTagBlockList);
        Assert.Equal(
            GenreTagAliasNormalizer.DefaultBlockedGenres.OrderBy(value => value, StringComparer.Ordinal),
            stored.EffectiveBlockList.OrderBy(value => value, StringComparer.Ordinal));

        // Both remaining pieces are researched terms now, so nothing remains
        // flagged and the whole composite is closed with every piece recorded.
        Assert.Empty(await reopened.GetCompositeProposalsAsync("pending"));
        var accepted = Assert.Single(await reopened.GetCompositeProposalsAsync("accepted"));
        Assert.Equal("World/African/African Dancehall", accepted.RawValue);
        Assert.Equal(new[] { "block", "identity", "identity" },
            accepted.ComponentDecisions!.Select(decision => decision.Action).ToArray());
    }

    [Fact]
    public async Task On_PreserveOff_SinglePartOutcomeCreatesNoRuleAndStaysWholeFlagged()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var settings = new PersonalGenreSettings(
            PreserveUnmappedTags: false, AutoSplitKnownTags: true);

        await service.RecordCompositeProposalsAsync(
            settings, Snapshot("World/African/Brandnewpiece"), default);

        // Omitting the unknown piece would leave a one-part rule, which the
        // settings API rejects ("at least two parts"), so nothing is applied
        // automatically and the whole value remains flagged for a manual call.
        var stored = await CreateStore().GetSettingsAsync();
        Assert.DoesNotContain(stored.SplitRules ?? [],
            item => item.SourceValue == "World/African/Brandnewpiece");
        var pending = Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
        Assert.Equal("World/African/Brandnewpiece", pending.RawValue);
    }

    [Fact]
    public async Task On_CommaList_CreatesRuleForGenuineCompositeOnlyAndOmitsBlockedPiece()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string original = "World/African/African Dancehall, Soul";

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(AutoSplitKnownTags: true),
            ListSnapshot(original, "World/African/African Dancehall", "Soul"), default);

        var reopened = CreateStore();
        var stored = await reopened.GetSettingsAsync();
        // The rule belongs to the genuine composite token, never to the list
        // it arrived in. World is blocked, so it is omitted and not persisted
        // as a new blocklist entry.
        var rule = Assert.Single(stored.SplitRules!);
        Assert.Equal("World/African/African Dancehall", rule.SourceValue);
        Assert.Equal(new[] { "African Music", "African Dancehall" }, rule.Parts);
        Assert.DoesNotContain("World", rule.Parts);
        Assert.Null(stored.GenreTagBlockList);
        Assert.Empty(await reopened.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task On_CommaListKnownOnly_JudgedPerTag_CreatesNoWholeListRuleOrFlag()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(AutoSplitKnownTags: true),
            ListSnapshot("House, Soul", "House", "Soul"), default);

        var reopened = CreateStore();
        Assert.Empty((await reopened.GetSettingsAsync()).SplitRules ?? []);
        Assert.Empty(await reopened.GetCompositeProposalsAsync("pending"));
    }

    [Fact]
    public async Task On_CommaListKnownPlusUnknown_FlagsOnlyTheUnknownTag()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(),
            ListSnapshot("Country, Brandnewpiece", "Country", "Brandnewpiece"), default);

        var pending = Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
        Assert.Equal("Brandnewpiece", pending.RawValue);
        Assert.DoesNotContain(pending.SourceValues ?? [], value => value.Contains(','));
    }

    [Fact]
    public async Task On_CommaListWithGenuineComposite_AutoSplitOff_KeepsCompositeForReview()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(),
            ListSnapshot(
                "World/African/African Dancehall, Soul",
                "World/African/African Dancehall",
                "Soul"), default);

        var pending = Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
        Assert.Equal("World/African/African Dancehall", pending.RawValue);
    }

    [Fact]
    public async Task On_CommaList_KeptCombinedChildIsNotReflaggedWhileUnknownStays()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var settings = new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("Brandnewpiece", [], KeepCombined: true)]);
        await store.SaveSettingsAsync(settings);

        await service.RecordCompositeProposalsAsync(
            settings, ListSnapshot("Brandnewpiece, Mystery", "Brandnewpiece", "Mystery"), default);

        var pending = Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
        Assert.Equal("Mystery", pending.RawValue);
    }

    [Fact]
    public async Task On_CommaList_IgnoredChildIsNotReflaggedWhileUnknownStays()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:" + GenreTagAliasNormalizer.ToLookupKey("Brandnewpiece"),
            "Brandnewpiece", [], Status: "ignored", Kind: PersonalGenreCompositeProposal.UnknownKind));

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(),
            ListSnapshot("Brandnewpiece, Mystery", "Brandnewpiece", "Mystery"), default);

        var pending = Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
        Assert.Equal("Mystery", pending.RawValue);
    }

    [Fact]
    public async Task On_CommaList_FieldIdentityIsKeptPerIndividualTag()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string original = "Country, Brandnewpiece";
        var snapshot = new GenreSemanticSnapshot(
        [
            new GenreTagObservation("Brandnewpiece", PersonalGenreTaxonKind.Genre, 0) { OriginalValue = original },
            new GenreTagObservation("Brandnewpiece", PersonalGenreTaxonKind.Style, 1) { OriginalValue = original }
        ], DateTimeOffset.UnixEpoch);

        await service.RecordCompositeProposalsAsync(new PersonalGenreSettings(), snapshot, default);

        var pending = Assert.Single(await CreateStore().GetCompositeProposalsAsync("pending"));
        Assert.Equal("Brandnewpiece", pending.RawValue);
        Assert.Equal(new[] { "Genre", "Style" }, pending.Fields!.OrderBy(field => field).ToArray());
    }

    [Fact]
    public async Task ApplyToProposal_PartialKnown_ClosesWholeAndFlagsOnlyUnknownPiece()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(), Snapshot("World/African/African Dancehall"), default);
        await store.SaveSettingsAsync(new PersonalGenreSettings(AutoSplitKnownTags: true));

        var outcome = await service.ApplyAutoSplitProposalAsync(
            "unknown:" + GenreTagAliasNormalizer.ToLookupKey("World/African/African Dancehall"));

        Assert.True(outcome.Applied);
        Assert.False(outcome.HasUnknownPieces);
        Assert.Empty(outcome.UnknownPieces);
        Assert.Equal(new[] { "African Music", "African Dancehall" }, outcome.Parts);
        var reopened = CreateStore();
        Assert.Empty(await reopened.GetCompositeProposalsAsync("pending"));
        Assert.Single(await reopened.GetCompositeProposalsAsync("accepted"));
    }

    [Fact]
    public async Task ApplyToProposal_KnownPieceAppliedUnknownPieceRemainsFlagged()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(), Snapshot("International Rap/Hip-Hop"), default);
        await store.SaveSettingsAsync(new PersonalGenreSettings(AutoSplitKnownTags: true));

        var outcome = await service.ApplyAutoSplitProposalAsync(
            "unknown:" + GenreTagAliasNormalizer.ToLookupKey("International Rap/Hip-Hop"));

        Assert.True(outcome.Applied);
        Assert.True(outcome.HasUnknownPieces);
        Assert.Equal(new[] { "International Rap" }, outcome.UnknownPieces);
        Assert.Equal(new[] { "International Rap", "Hip-Hop" }, outcome.Parts);
        var reopened = CreateStore();
        var pending = Assert.Single(await reopened.GetCompositeProposalsAsync("pending"));
        Assert.Equal("International Rap", pending.RawValue);
        Assert.Single(await reopened.GetCompositeProposalsAsync("accepted"));
    }

    [Fact]
    public async Task ApplyToProposal_WhenExistingRuleExists_LeavesProposalPending()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(), Snapshot("World/African/African Dancehall"), default);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            AutoSplitKnownTags: true,
            SplitRules: [new PersonalGenreSplitRule("World/African/African Dancehall", ["Custom Choice"])]));

        var outcome = await service.ApplyAutoSplitProposalAsync(
            "unknown:" + GenreTagAliasNormalizer.ToLookupKey("World/African/African Dancehall"));

        Assert.False(outcome.Applied);
        var reopened = CreateStore();
        Assert.Single(await reopened.GetCompositeProposalsAsync("pending"));
        var rule = Assert.Single((await reopened.GetSettingsAsync()).SplitRules!
            .Where(item => item.SourceValue == "World/African/African Dancehall"));
        Assert.Equal(new[] { "Custom Choice" }, rule.Parts);
    }

    [Fact]
    public async Task On_BlockedKnownPiece_LeavingSinglePart_CreatesNoRuleAndStaysFlagged()
    {
        var store = CreateStore();
        var service = CreateService(store);

        await service.RecordCompositeProposalsAsync(
            new PersonalGenreSettings(AutoSplitKnownTags: true), Snapshot("International/Soul"), default);

        // International is blocked, leaving only Soul: a one-part rule would
        // violate the saved-rule invariant, so the value stays flagged whole.
        var reopened = CreateStore();
        var stored = await reopened.GetSettingsAsync();
        Assert.DoesNotContain(stored.SplitRules ?? [],
            item => item.SourceValue == "International/Soul");
        var pending = Assert.Single(await reopened.GetCompositeProposalsAsync("pending"));
        Assert.Equal("International/Soul", pending.RawValue);
    }

    [Fact]
    public async Task On_ExistingUserRule_IsNeverOverwritten()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            AutoSplitKnownTags: true,
            SplitRules: [new PersonalGenreSplitRule("World/African/African Dancehall", ["Custom Choice"])]));
        var before = await CreateStore().GetSettingsAsync();

        await service.RecordCompositeProposalsAsync(
            before, Snapshot("World/African/African Dancehall"), default);

        var after = await CreateStore().GetSettingsAsync();
        var rule = Assert.Single(after.SplitRules!.Where(item =>
            item.SourceValue == "World/African/African Dancehall"));
        Assert.Equal(new[] { "Custom Choice" }, rule.Parts);
    }

    [Fact]
    public async Task On_RepeatedObservation_IsIdempotent()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var settings = new PersonalGenreSettings(AutoSplitKnownTags: true);
        var snapshot = Snapshot("World/African/African Dancehall");

        await service.RecordCompositeProposalsAsync(settings, snapshot, default);
        await service.RecordCompositeProposalsAsync(settings, snapshot, default);

        var stored = await CreateStore().GetSettingsAsync();
        Assert.Single(stored.SplitRules!.Where(item =>
            item.SourceValue == "World/African/African Dancehall"));
    }

    [Fact]
    public async Task Settings_RoundTripAutoSplitDefaultOff()
    {
        var store = CreateStore();
        Assert.False((await store.GetSettingsAsync()).AutoSplitKnownTags);

        await store.SaveSettingsAsync(new PersonalGenreSettings(AutoSplitKnownTags: true));

        Assert.True((await CreateStore().GetSettingsAsync()).AutoSplitKnownTags);
    }

    [Fact]
    public async Task SettingsApi_RoundTripsAutoSplitKnownTags()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new PersonalGenreApiController(service);

        var update = await controller.UpdateSettings(
            new PersonalGenreSettingsRequest { AutoSplitKnownTags = true }, default);
        Assert.IsType<OkObjectResult>(update);

        var get = Assert.IsType<OkObjectResult>(await controller.GetSettings(default));
        var json = System.Text.Json.JsonSerializer.Serialize(get.Value);
        Assert.Contains("\"autoSplitKnownTags\":true", json);
        Assert.True((await CreateStore().GetSettingsAsync()).AutoSplitKnownTags);
    }

    [Fact]
    public async Task SettingsApi_ExistingSinglePartAndPreservedPartRulesRemainManageable()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new PersonalGenreApiController(service);
        // Stored exactly as internal/manual paths can create them: a one-part
        // rule and a rule with a preserved unknown part.
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules:
            [
                new PersonalGenreSplitRule("World Music: Afro Beat", ["Afrobeat"]),
                new PersonalGenreSplitRule("World/African/African Dancehall", ["African", "African Dancehall"])
            ]));

        // Toggling one rule re-sends the whole collection (the saved-rule
        // management payload shape); it must not be rejected wholesale.
        var update = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            SplitRules = new List<PersonalGenreSplitRule>
            {
                new("World Music: Afro Beat", ["Afrobeat"], Enabled: false),
                new("World/African/African Dancehall", ["African", "African Dancehall"])
            }
        }, default);

        Assert.IsType<OkObjectResult>(update);
        var stored = await CreateStore().GetSettingsAsync();
        Assert.False(stored.SplitRules!.Single(item => item.SourceValue == "World Music: Afro Beat").Enabled);
        Assert.Equal(new[] { "African", "African Dancehall" },
            stored.SplitRules.Single(item => item.SourceValue == "World/African/African Dancehall").Parts);
    }

    [Fact]
    public async Task SettingsApi_NewRuleWithUnknownPartIsStillRejected()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new PersonalGenreApiController(service);

        var update = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            SplitRules = new List<PersonalGenreSplitRule>
            {
                new("Brand New Value", ["Soul", "Brandnewpiece"])
            }
        }, default);

        Assert.IsType<BadRequestObjectResult>(update);
    }

    // ---------------------------------------------------------------- surface

    [Fact]
    public void ProfileRow_ContainsAutoSplitWiredLikeFlagNewTags()
    {
        var markup = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Views", "Shared", "_GenreIntelligence.cshtml"));
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var controller = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "Controllers", "Api", "PersonalGenreApiController.cs"));

        Assert.Contains("id=\"pgAutoSplitKnownTags\"", markup, StringComparison.Ordinal);
        Assert.Contains(">Auto-Split Known Tags</label>", markup, StringComparison.Ordinal);
        Assert.Contains("genre-intelligence-profile-grid", markup, StringComparison.Ordinal);
        Assert.Contains("settings.autoSplitKnownTags === true", script, StringComparison.Ordinal);
        // Staged-only checkbox: the top Save Preferences button persists it.
        Assert.Contains("byId('autotag-save')?.addEventListener('click'", script, StringComparison.Ordinal);
        Assert.Contains("await saveSettings({ autoSplitKnownTags: enabled })", script, StringComparison.Ordinal);
        Assert.Contains("state.settings = await requestJson(apiBase + '/settings')", script, StringComparison.Ordinal);
        Assert.DoesNotContain("autoSplitKnownTags: byId('pgAutoSplitKnownTags')?.checked === true", script, StringComparison.Ordinal);
        Assert.Contains("autoSplitKnownTags = settings.AutoSplitKnownTags", controller, StringComparison.Ordinal);
        Assert.Contains("request.AutoSplitKnownTags ?? current.AutoSplitKnownTags", controller, StringComparison.Ordinal);
    }
}
