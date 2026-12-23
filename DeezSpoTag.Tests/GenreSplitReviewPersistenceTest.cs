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
/// An approved split is one atomic write: every component decision, the split
/// rule, the resulting vocabulary and the proposal outcome commit together or
/// none of them do. The row must still be pending, and a stale tab must lose.
/// </summary>
public sealed class GenreSplitReviewPersistenceTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-split-review-" + Guid.NewGuid());

    public GenreSplitReviewPersistenceTest() => Directory.CreateDirectory(_directory);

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

    private PersonalGenreService CreateService(
        PersonalGenreStore store,
        string name = "library.db",
        Action? beforeCommitFailure = null,
        GenreNormalizationProvider? provider = null)
        => new(store, new LibraryRepository(Configuration(name), NullLogger<LibraryRepository>.Instance),
            NullLogger<PersonalGenreService>.Instance,
            normalizationProvider: provider,
            beforeCommitFailure: beforeCommitFailure);

    private static Task SeedAsync(PersonalGenreStore store, string raw)
        => store.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'), raw, [],
            Kind: PersonalGenreCompositeProposal.UnknownKind));

    private static PersonalGenreComponentDecision[] MixedDecisions(string raw = "World/African/Bongo-Flava")
        => [
            new(raw.Split('/')[0], PersonalGenreComponentDecision.Add,
                "custom-world", "World Music", "genre", [], ["World Music"], ["africa"]),
            new(raw.Split('/')[1], PersonalGenreComponentDecision.UseIdentity),
            new(raw.Split('/')[2], PersonalGenreComponentDecision.Block)
        ];

    private static PersonalGenreComponentDecision[] IdentityDecisions(params string[] raws)
        => raws.Select(raw => new PersonalGenreComponentDecision(
            raw, PersonalGenreComponentDecision.UseIdentity)).ToArray();

    private static List<PersonalGenreComponentDecisionRequest> DecisionRequests(
        IReadOnlyList<PersonalGenreComponentDecision> decisions)
        => decisions.Select(decision => new PersonalGenreComponentDecisionRequest
        {
            Raw = decision.Raw,
            Action = decision.Action,
            TargetTaxonId = decision.TargetTaxonId,
            Name = decision.Name,
            Kind = decision.Kind
        }).ToList();

    private static PersonalGenreTaxon MoodTaxon()
        => PersonalGenreCatalog.Default.Taxa.First(item => item.Kind == PersonalGenreTaxonKind.Mood);

    private static async Task<PersonalGenreTaxonNormalizationReview> PreviewAsync(
        PersonalGenreService service, string taxonId)
        => Assert.IsType<PersonalGenreTaxonNormalizationReview>(
            await service.GetTaxonNormalizationReviewAsync(taxonId));

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static string JsonText(object? value) => JsonSerializer.Serialize(value, WebJson);

    [Fact]
    public async Task MixedDecisions_PersistEveryComponentAndSurviveReopen()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string raw = "World/African/Bongo-Flava";
        await SeedAsync(store, raw);

        Assert.True(await service.ApplySplitDecisionsAsync(
            "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'), MixedDecisions(raw)));

        var reopened = CreateStore();
        var proposal = Assert.Single(await reopened.GetCompositeProposalsAsync("accepted"));
        Assert.Equal(new[] {"add", "identity", "block"},
            proposal.ComponentDecisions!.Select(item => item.Action).ToArray());
        Assert.Equal(new[] {"World", "African", "Bongo-Flava"},
            proposal.ComponentDecisions!.Select(item => item.Raw).ToArray());

        var settings = await reopened.GetSettingsAsync();
        var rule = Assert.Single(settings.SplitRules!.Where(item =>
            string.Equals(item.SourceValue, raw, StringComparison.Ordinal)));
        Assert.Equal(new[] {"World Music", "African Music"}, rule.Parts);
        Assert.Contains("Bongo-Flava", settings.EffectiveBlockList);
        Assert.DoesNotContain("World Music", settings.EffectiveBlockList);

        var added = Assert.Single((await reopened.GetCustomTaxaAsync())
            .Where(item => item.Id == "custom-world"));
        Assert.Equal("World Music", added.Name);
        Assert.Equal(PersonalGenreTaxonKind.Genre, added.Kind);
        Assert.Equal(new[] {"World Music"}, added.Aliases!.ToArray());
        Assert.Equal(new[] {"africa"}, added.Regions!.ToArray());

        // A second observation cannot rewrite the recorded outcome.
        await reopened.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            proposal.Signature, raw, [], Occurrences: 2, Kind: "unknown"));
        Assert.Equal(3, Assert.Single(await reopened.GetCompositeProposalsAsync("accepted"))
            .ComponentDecisions!.Count);
    }

    [Fact]
    public async Task MappedComponent_WritesAConsolidationForThatComponentOnly()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string raw = "Soul/Novelty Term";
        await SeedAsync(store, raw);
        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            "custom-map-target", "Mapped Target", PersonalGenreTaxonKind.Genre));

        Assert.True(await service.ApplySplitDecisionsAsync(
            "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'),
            [
                new("Soul", PersonalGenreComponentDecision.UseIdentity),
                new("Novelty Term", PersonalGenreComponentDecision.Map, "custom-map-target")
            ]));

        var settings = await CreateStore().GetSettingsAsync();
        var consolidation = Assert.Single(settings.Consolidations!.Where(item =>
            item.SourceValue == "Novelty Term"));
        Assert.Equal("custom-map-target", consolidation.TargetTaxonId);
        var rule = Assert.Single(settings.SplitRules!.Where(item => item.SourceValue == raw));
        Assert.Equal(new[] {"Soul", "Mapped Target"}, rule.Parts);
    }

    [Fact]
    public async Task StaleRevision_RejectsApplyWithoutChangingAnything()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string raw = "World/African/Bongo-Flava";
        await SeedAsync(store, raw);
        var stale = await store.GetSettingsRevisionAsync();
        await store.SaveSettingsAsync((await store.GetSettingsAsync()) with { MaxGenres = 7 });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplySplitDecisionsAsync(
            "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'), MixedDecisions(raw), stale));

        Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Empty(await store.GetCompositeProposalsAsync("accepted"));
        Assert.Empty(await store.GetCustomTaxaAsync());
        var settings = await CreateStore().GetSettingsAsync();
        Assert.Equal(7, settings.MaxGenres);
        Assert.Empty(settings.SplitRules ?? []);
        Assert.DoesNotContain("Bongo-Flava", settings.EffectiveBlockList);
    }

    [Fact]
    public async Task InjectedCommitFailure_RollsBackEveryWriteAndTheCache()
    {
        var store = CreateStore();
        var provider = new GenreNormalizationProvider(
            store, NullLogger<GenreNormalizationProvider>.Instance);
        var cached = await provider.RefreshAsync();
        var failed = CreateService(store, "library.db", () => throw new InvalidOperationException("inject"), provider);
        const string raw = "World/African/Bongo-Flava";
        await SeedAsync(store, raw);
        var revision = await store.GetSettingsRevisionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.ApplySplitDecisionsAsync(
            "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'), MixedDecisions(raw), revision));

        var reopened = CreateStore();
        Assert.Single(await reopened.GetCompositeProposalsAsync("pending"));
        Assert.Empty(await reopened.GetCompositeProposalsAsync("accepted"));
        Assert.Empty(await reopened.GetCustomTaxaAsync());
        var settings = await reopened.GetSettingsAsync();
        Assert.Empty(settings.SplitRules ?? []);
        Assert.DoesNotContain("Bongo-Flava", settings.EffectiveBlockList);
        Assert.Same(cached, provider.Current);
    }

    [Fact]
    public async Task MissingComponent_IsRejectedInsteadOfBeingSilentlyDropped()
    {
        var store = CreateStore();
        var service = CreateService(store);
        const string raw = "World/African/Bongo-Flava";
        await SeedAsync(store, raw);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplySplitDecisionsAsync(
            "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'),
            [new("World", PersonalGenreComponentDecision.Add, "custom-world", "World Music", "genre")]));

        Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Empty(await store.GetCustomTaxaAsync());
        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
    }

    [Fact]
    public async Task PreviouslyStoredUnknownProposal_IsReviewableAfterReopen()
    {
        await SeedAsync(CreateStore(), "World/African/Bongo-Flava");

        var reopened = CreateStore();
        var service = CreateService(reopened);
        var proposals = await reopened.GetCompositeProposalsAsync("pending");
        var review = Assert.Single(await service.GetSplitReviewsAsync(proposals));
        Assert.True(review.SplitSuggested);
        Assert.Equal(new[] {"World", "African", "Bongo-Flava"},
            review.Components.Select(item => item.Raw).ToArray());
        Assert.False(review.Components[0].Resolved);
        Assert.True(review.Components[1].Resolved);

        Assert.True(await service.ApplySplitDecisionsAsync(
            review.Signature, MixedDecisions(review.RawValue)));
        Assert.Single(await CreateStore().GetCompositeProposalsAsync("accepted"));
    }

    // ------------------------------------------------- taxonomy normalization

    [Fact]
    public async Task TaxonNormalizePreview_DoesNotPersistAnything()
    {
        var store = CreateStore();
        var service = CreateService(store);
        await store.UpsertCustomTaxonAsync(new PersonalGenreTaxon(
            "custom-preview", "Preview Only", PersonalGenreTaxonKind.Genre));
        await SeedAsync(store, "World/African/Bongo-Flava");

        var revisionBefore = await store.GetSettingsRevisionAsync();
        var settingsBefore = JsonText(await store.GetSettingsAsync());
        var customBefore = JsonText(await store.GetCustomTaxaAsync());
        var proposalsBefore = JsonText(await store.GetCompositeProposalsAsync());

        var preview = await PreviewAsync(service, "funk-soul");

        Assert.Equal("funk-soul", preview.SourceTaxonId);
        Assert.Equal("funk-soul", preview.Review.Signature);
        Assert.Equal("Funk / Soul", preview.Review.RawValue);
        Assert.True(preview.Review.SplitSuggested);
        Assert.Equal(new[] {"Funk", "Soul"},
            preview.Review.Components.Select(item => item.Raw).ToArray());
        Assert.False(string.IsNullOrWhiteSpace(preview.Revision));

        Assert.Equal(revisionBefore, await store.GetSettingsRevisionAsync());
        Assert.Equal(settingsBefore, JsonText(await store.GetSettingsAsync()));
        Assert.Equal(customBefore, JsonText(await store.GetCustomTaxaAsync()));
        Assert.Equal(proposalsBefore, JsonText(await store.GetCompositeProposalsAsync()));
    }

    [Fact]
    public async Task TaxonNormalizeApply_ReusesRulesAndPreservesSource()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var source = new PersonalGenreTaxon(
            "custom-funk-jazz", "Funk/Jazz", PersonalGenreTaxonKind.Style,
            ParentIds: ["funk"],
            Aliases: ["Funk Jazz Custom"],
            Regions: [PersonalGenreRegions.Europe]);
        await store.UpsertCustomTaxonAsync(source);
        var preview = await PreviewAsync(service, source.Id);

        Assert.True(await service.ApplyTaxonNormalizationAsync(
            source.Id, IdentityDecisions("Funk", "Jazz"), preview.Revision));

        var reopened = CreateStore();
        var settings = await reopened.GetSettingsAsync();
        var rule = Assert.Single((settings.SplitRules ?? [])
            .Where(item => item.SourceValue == "Funk/Jazz"));
        Assert.True(rule.Enabled);
        Assert.False(rule.KeepCombined);
        Assert.Equal(new[] {"Funk", "Jazz"}, rule.Parts.ToArray());

        var stored = Assert.Single(await reopened.GetCustomTaxaAsync());
        Assert.Equal(source.Id, stored.Id);
        Assert.Equal(source.Name, stored.Name);
        Assert.Equal(source.Kind, stored.Kind);
        Assert.Equal(source.ParentIds!.ToArray(), stored.ParentIds!.ToArray());
        Assert.Equal(source.Aliases!.ToArray(), stored.Aliases!.ToArray());
        Assert.Equal(source.Regions!.ToArray(), stored.Regions!.ToArray());
    }

    [Fact]
    public async Task TaxonNormalizeApply_AddCreatesTheTermExactlyOnce()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var source = new PersonalGenreTaxon(
            "custom-funk-zzz", "Funk/Zzz Unknown", PersonalGenreTaxonKind.Genre);
        await store.UpsertCustomTaxonAsync(source);
        var preview = await PreviewAsync(service, source.Id);
        Assert.Equal(new[] { "Funk", "Zzz Unknown" },
            preview.Review.Components.Select(item => item.Raw).ToArray());

        // One approval owns creation: the add decision carries the proposed
        // term and the service upserts it exactly once with the split rule.
        Assert.True(await service.ApplyTaxonNormalizationAsync(
            source.Id,
            [
                new("Funk", PersonalGenreComponentDecision.UseIdentity),
                new("Zzz Unknown", PersonalGenreComponentDecision.Add,
                    "custom-zzz-unknown", "Zzz Unknown", "genre",
                    ["funk"], ["Zzz Alias"], [PersonalGenreRegions.Europe])
            ],
            preview.Revision));

        var reopened = CreateStore();
        var created = Assert.Single((await reopened.GetCustomTaxaAsync())
            .Where(item => item.Id == "custom-zzz-unknown"));
        Assert.Equal("Zzz Unknown", created.Name);
        Assert.Equal(PersonalGenreTaxonKind.Genre, created.Kind);
        Assert.Equal(new[] { "funk" }, created.ParentIds!.ToArray());
        Assert.Equal(new[] { "Zzz Alias" }, created.Aliases!.ToArray());
        Assert.Equal(new[] { PersonalGenreRegions.Europe }, created.Regions!.ToArray());

        var rule = Assert.Single((await reopened.GetSettingsAsync()).SplitRules ?? []);
        Assert.Equal("Funk/Zzz Unknown", rule.SourceValue);
        Assert.Equal(new[] { "Funk", "Zzz Unknown" }, rule.Parts.ToArray());
    }

    [Fact]
    public async Task TaxonNormalizeApply_StaleRevisionRollsBack()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var preview = await PreviewAsync(service, "funk-soul");
        var blockedBefore = (await store.GetSettingsAsync()).EffectiveBlockList.ToArray();
        await store.SaveSettingsAsync((await store.GetSettingsAsync()) with { MaxGenres = 7 });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul", IdentityDecisions("Funk", "Soul"), preview.Revision));

        var reopened = CreateStore();
        var settings = await reopened.GetSettingsAsync();
        Assert.Equal(7, settings.MaxGenres);
        Assert.Empty(settings.SplitRules ?? []);
        Assert.Equal(blockedBefore, settings.EffectiveBlockList.ToArray());
        Assert.Empty(await reopened.GetCustomTaxaAsync());
    }

    [Fact]
    public async Task TaxonNormalizeApply_SeparatorChangedRejects()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var preview = await PreviewAsync(service, "funk-soul");
        await store.SaveSettingsAsync((await store.GetSettingsAsync())
            with { CompositeSeparators = ["&"] });

        // The preview revision is stale after the separator change.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul", IdentityDecisions("Funk", "Soul"), preview.Revision));

        // Even at the current revision, approval recomputes with the saved
        // separators: "/" no longer splits, so the old review is not valid.
        var currentRevision = await store.GetSettingsRevisionAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul", IdentityDecisions("Funk", "Soul"), currentRevision!));

        var reopened = CreateStore();
        Assert.Empty((await reopened.GetSettingsAsync()).SplitRules ?? []);
        Assert.Empty(await reopened.GetCustomTaxaAsync());
    }

    [Fact]
    public async Task TaxonNormalizeApply_MissingOrInvalidDecisionRollsBack()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var mood = MoodTaxon();
        var revision = (await PreviewAsync(service, "funk-soul")).Revision;
        var blockedBefore = (await store.GetSettingsAsync()).EffectiveBlockList.ToArray();

        // Missing one component.
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul",
            [new("Funk", PersonalGenreComponentDecision.UseIdentity)], revision));
        // Duplicate instead of the second component.
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul",
            [
                new("Funk", PersonalGenreComponentDecision.UseIdentity),
                new("Funk", PersonalGenreComponentDecision.UseIdentity)
            ], revision));
        // Reordered decisions.
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul",
            [
                new("Soul", PersonalGenreComponentDecision.UseIdentity),
                new("Funk", PersonalGenreComponentDecision.UseIdentity)
            ], revision));
        // An add followed by an invalid map: neither may leave a partial write.
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul",
            [
                new("Funk", PersonalGenreComponentDecision.Add,
                    "custom-invalid-add", "Invalid Add", "genre"),
                new("Soul", PersonalGenreComponentDecision.Map, "missing-target")
            ], revision));
        // A block followed by an invalid map must not leave the block behind.
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul",
            [
                new("Funk", PersonalGenreComponentDecision.Block),
                new("Soul", PersonalGenreComponentDecision.Map, "missing-target")
            ], revision));
        // A source that is not a Genre or Style row.
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyTaxonNormalizationAsync(
            mood.Id,
            [new(mood.Name, PersonalGenreComponentDecision.UseIdentity)], revision));

        var reopened = CreateStore();
        var settings = await reopened.GetSettingsAsync();
        Assert.Empty(settings.SplitRules ?? []);
        Assert.Equal(blockedBefore, settings.EffectiveBlockList.ToArray());
        Assert.Empty(await reopened.GetCustomTaxaAsync());
        Assert.Equal(revision, await reopened.GetSettingsRevisionAsync());
    }

    [Fact]
    public async Task TaxonNormalizeApply_FailureBeforeCommitRollsBack()
    {
        var store = CreateStore();
        var provider = new GenreNormalizationProvider(
            store, NullLogger<GenreNormalizationProvider>.Instance);
        var cached = await provider.RefreshAsync();
        var service = CreateService(store, "library.db",
            beforeCommitFailure: () => throw new InvalidOperationException("inject"),
            provider: provider);
        var preview = await PreviewAsync(service, "funk-soul");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyTaxonNormalizationAsync(
            "funk-soul", IdentityDecisions("Funk", "Soul"), preview.Revision));

        var reopened = CreateStore();
        Assert.Empty((await reopened.GetSettingsAsync()).SplitRules ?? []);
        Assert.Empty(await reopened.GetCustomTaxaAsync());
        Assert.Same(cached, provider.Current);
    }

    [Fact]
    public async Task TaxonNormalizeRule_ReopenAppliesToGenreAndStyle()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var preview = await PreviewAsync(service, "funk-soul");
        Assert.True(await service.ApplyTaxonNormalizationAsync(
            "funk-soul", IdentityDecisions("Funk", "Soul"), preview.Revision));

        // Reopen the store and provider: the saved rule, not a cache, must work.
        var reopened = CreateStore();
        var provider = new GenreNormalizationProvider(
            reopened, NullLogger<GenreNormalizationProvider>.Instance);
        var normalization = await provider.RefreshAsync();
        var settings = await reopened.GetSettingsAsync();
        Assert.False(settings.NormalizeGenreTags);
        var catalog = new PersonalGenreCatalog(
            await reopened.GetCustomTaxaAsync(), settings.TermEdits);
        var semantic = new GenreSemanticSnapshot(
            [
                new GenreTagObservation("Funk / Soul", PersonalGenreTaxonKind.Genre, 0)
                    { PhysicalTag = "GENRE" },
                new GenreTagObservation("Funk / Soul", PersonalGenreTaxonKind.Style, 0)
                    { PhysicalTag = "STYLE" }
            ],
            DateTimeOffset.UtcNow);

        var result = GenreNormalizationPreprocessor.Apply(semantic, normalization, catalog);

        Assert.Empty(result.Removed);
        Assert.Equal(new[] {"Funk", "Soul"}, result.Observations
            .Where(item => item.InputField == PersonalGenreTaxonKind.Genre)
            .Select(item => item.RawValue).ToArray());
        Assert.Equal(new[] {"Funk", "Soul"}, result.Observations
            .Where(item => item.InputField == PersonalGenreTaxonKind.Style)
            .Select(item => item.RawValue).ToArray());
    }

    [Fact]
    public async Task TaxonNormalizeApi_PreviewAndApplyDiscriminators()
    {
        var store = CreateStore();
        var service = CreateService(store);
        var controller = new PersonalGenreApiController(service);
        var mood = MoodTaxon();

        var previewResult = Assert.IsType<OkObjectResult>(
            await controller.GetTaxonNormalizationReview("funk-soul", default));
        var previewJson = JsonSerializer.SerializeToElement(previewResult.Value, WebJson);
        Assert.Equal("funk-soul", previewJson.GetProperty("sourceTaxonId").GetString());
        Assert.Equal("Funk / Soul",
            previewJson.GetProperty("review").GetProperty("rawValue").GetString());
        Assert.True(previewJson.GetProperty("review").GetProperty("splitSuggested").GetBoolean());
        Assert.Equal(2,
            previewJson.GetProperty("review").GetProperty("components").GetArrayLength());
        var revision = previewJson.GetProperty("revision").GetString();
        Assert.False(string.IsNullOrWhiteSpace(revision));

        Assert.IsType<NotFoundResult>(
            await controller.GetTaxonNormalizationReview("not-a-taxon", default));
        var invalidSource = Assert.IsType<BadRequestObjectResult>(
            await controller.GetTaxonNormalizationReview(mood.Id, default));
        Assert.Contains("Genre and Style",
            JsonSerializer.SerializeToElement(invalidSource.Value, WebJson)
                .GetProperty("error").GetString(),
            StringComparison.Ordinal);

        var decisions = IdentityDecisions("Funk", "Soul");
        var missingRevision = Assert.IsType<BadRequestObjectResult>(await controller.ApplySplit(
            new PersonalGenreSplitApplyRequest
            {
                SourceTaxonId = "funk-soul",
                Components = DecisionRequests(decisions)
            }, default));
        Assert.Contains("revision",
            JsonSerializer.SerializeToElement(missingRevision.Value, WebJson)
                .GetProperty("error").GetString(),
            StringComparison.OrdinalIgnoreCase);

        var dualDiscriminator = Assert.IsType<BadRequestObjectResult>(await controller.ApplySplit(
            new PersonalGenreSplitApplyRequest
            {
                Signature = "unknown:any",
                SourceTaxonId = "funk-soul",
                ExpectedRevision = revision,
                Components = DecisionRequests(decisions)
            }, default));
        Assert.Contains("exactly one source",
            JsonSerializer.SerializeToElement(dualDiscriminator.Value, WebJson)
                .GetProperty("error").GetString(),
            StringComparison.Ordinal);

        // The existing signature-based proposal route is unchanged.
        const string raw = "World/African/Bongo-Flava";
        await SeedAsync(store, raw);
        Assert.IsType<OkResult>(await controller.ApplySplit(
            new PersonalGenreSplitApplyRequest
            {
                Signature = "unknown:" + raw.ToLowerInvariant().Replace(' ', '-'),
                Components = DecisionRequests(MixedDecisions(raw))
            }, default));
        Assert.Single(await CreateStore().GetCompositeProposalsAsync("accepted"));
    }
}
