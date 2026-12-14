using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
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
}
