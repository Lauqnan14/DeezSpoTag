using System;
using System.Collections.Generic;
using System.Linq;
using DeezSpoTag.Services.Genre;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The split review asks a weaker question than the whole-term detector: one
/// resolved component is enough, but atomic names stay whole and no separator is
/// a trigger until the user configured it.
/// </summary>
public sealed class GenreSplitReviewDetectionTest
{
    private static readonly char[] Shipped = ['/', '\\', '&'];
    private static readonly char[] WithColon = ['/', '\\', '&', ':'];

    private static bool Review(string value, char[] separators,
        out IReadOnlyList<PersonalGenreReviewComponent> components)
        => GenreCompositeDetector.TrySplitForReview(
            value, PersonalGenreCatalog.Default,
            GenreNormalizationSnapshot.Create(
                new PersonalGenreSettings(CompositeSeparators: separators.Select(c => c.ToString()).ToArray()),
                PersonalGenreCatalog.Default),
            separators, out components);

    private static bool TaxonomyReview(string value, char[] separators,
        out IReadOnlyList<PersonalGenreReviewComponent> components)
        => GenreCompositeDetector.TrySplitTaxonomyValueForReview(
            value, PersonalGenreCatalog.Default,
            GenreNormalizationSnapshot.Create(
                new PersonalGenreSettings(CompositeSeparators: separators.Select(c => c.ToString()).ToArray()),
                PersonalGenreCatalog.Default),
            separators, out components);

    [Fact]
    public void PartialSplit_ShowsEveryComponentAndItsIdentity()
    {
        Assert.True(Review("World/African/Bongo-Flava", Shipped, out var components));

        Assert.Equal(new[] {"World", "African", "Bongo-Flava"}, components.Select(item => item.Raw));
        Assert.False(components[0].Resolved);
        Assert.Null(components[0].TaxonId);
        Assert.Equal("african", components[1].TaxonId);
        // African Music is a Genre in the researched taxonomy (2026-12-11 batch).
        Assert.Equal("Genre", components[1].Kind);
        Assert.Equal("bongo-flava", components[2].TaxonId);
        Assert.Equal("canonical name", components[1].MatchedBy);
        Assert.Equal("canonical name", components[2].MatchedBy);
    }

    [Fact]
    public void WholeTermDetector_StillRequiresEveryPart()
    {
        // The review is offered, but the existing whole-term proposal contract is
        // unchanged: an unresolved part still suppresses an automatic proposal.
        Assert.True(Review("World/African/Bongo-Flava", Shipped, out _));
        Assert.False(GenreCompositeDetector.TryDetect(
            "World/African/Bongo-Flava", PersonalGenreCatalog.Default, null, out _));

        Assert.True(GenreCompositeDetector.TryDetect(
            "R&B/Soul", PersonalGenreCatalog.Default, null, out var whole));
        Assert.Equal(new[] {"rnb", "soul"}, whole.TaxonIds.OrderBy(id => id).ToArray());
    }

    [Fact]
    public void RecognizedAtomicNames_KeepTheirSeparator()
    {
        Assert.False(Review("R&B", Shipped, out _));

        Assert.True(Review("R&B/Soul", Shipped, out var components));
        Assert.Equal(new[] {"R&B", "Soul"}, components.Select(item => item.Raw));
        Assert.True(components[0].Atomic);
        Assert.Equal("rnb", components[0].TaxonId);
        Assert.False(components[1].Atomic);
    }

    [Fact]
    public void Colon_IsOnlyAReviewTriggerWhenConfigured()
    {
        Assert.False(Review("World Music: Afro Beat", Shipped, out _));

        Assert.True(Review("World Music: Afro Beat", WithColon, out var components));
        Assert.Equal(new[] {"World Music", "Afro Beat"}, components.Select(item => item.Raw));
        Assert.False(components[0].Resolved);
        Assert.Equal("afrobeat", components[1].TaxonId);
    }

    [Fact]
    public void NoConfiguredSeparatorOrIdentity_NoReview()
    {
        Assert.False(Review("World Music Afro Beat", WithColon, out _));
        Assert.False(Review("Frobnicator/Glorb", Shipped, out _));
    }

    [Fact]
    public void TaxonomyReview_RecognizedComposite_OffersKnownComponents()
    {
        // "Funk / Soul" is one researched taxonomy term, so ordinary detection
        // keeps it whole. An explicit review of that selected row may split it.
        Assert.False(Review("Funk / Soul", Shipped, out _));

        Assert.True(TaxonomyReview("Funk / Soul", Shipped, out var components));
        Assert.Equal(new[] {"Funk", "Soul"}, components.Select(item => item.Raw));
        Assert.All(components, item => Assert.True(item.Resolved));
        Assert.Equal(new[] {"funk", "soul"}, components.Select(item => item.TaxonId).ToArray());
    }

    [Fact]
    public void TaxonomyReview_PreservesRecognizedNestedComponent()
    {
        Assert.True(TaxonomyReview("R&B / Soul", Shipped, out var components));

        Assert.Equal(new[] {"R&B", "Soul"}, components.Select(item => item.Raw));
        Assert.Equal("rnb", components[0].TaxonId);
        Assert.True(components[0].Atomic);
        Assert.Equal("soul", components[1].TaxonId);
    }

    [Fact]
    public void TaxonomyReview_UsesConfiguredSeparators()
    {
        Assert.True(TaxonomyReview("Funk/Soul", Shipped, out var slash));
        Assert.Equal(new[] {"Funk", "Soul"}, slash.Select(item => item.Raw));

        Assert.True(TaxonomyReview(@"Funk\Soul", Shipped, out var backslash));
        Assert.Equal(new[] {"Funk", "Soul"}, backslash.Select(item => item.Raw));

        Assert.True(TaxonomyReview("Funk & Soul", Shipped, out var ampersand));
        Assert.Equal(new[] {"Funk", "Soul"}, ampersand.Select(item => item.Raw));

        // Slash and backslash stay one group: either ends a piece.
        Assert.True(TaxonomyReview(@"Funk/Soul\Gospel", Shipped, out var mixed));
        Assert.Equal(new[] {"Funk", "Soul", "Gospel"}, mixed.Select(item => item.Raw));

        // Colon is opt-in, never a hidden shipped trigger.
        Assert.False(TaxonomyReview("Funk: Soul", Shipped, out _));
        Assert.True(TaxonomyReview("Funk: Soul", WithColon, out var colon));
        Assert.Equal(new[] {"Funk", "Soul"}, colon.Select(item => item.Raw));
    }

    [Fact]
    public void TaxonomyReview_NoUsableSplit_HasNoComponents()
    {
        Assert.False(TaxonomyReview("", Shipped, out var empty));
        Assert.Empty(empty);

        Assert.False(TaxonomyReview("Soul", Shipped, out _));

        // R&B is one selected source, so the explicit root bypass still lets the
        // splitter try it. "R" and "B" are not recognized terms on their own, so
        // the attempt yields no actionable review instead of a bogus one.
        Assert.False(TaxonomyReview("R&B", Shipped, out var rnb));
        Assert.Empty(rnb);
    }

    [Fact]
    public void TaxonomyReview_MultiSegmentSource_KeepsAtomicName()
    {
        // The explicit root bypass is for the selected source, not for every
        // comma segment the tokenizer produces. R&B is one known term inside the
        // list and must survive as a component instead of becoming "R" and "B".
        Assert.True(TaxonomyReview("R&B, Soul", Shipped, out var components));

        Assert.Equal(new[] {"R&B", "Soul"}, components.Select(item => item.Raw));
        Assert.Equal("rnb", components[0].TaxonId);
        Assert.True(components[0].Atomic);
        Assert.Equal("soul", components[1].TaxonId);
    }

    [Fact]
    public void TaxonomyReview_UnknownAndBlockedComponents_PreserveExistingVerdicts()
    {
        Assert.True(TaxonomyReview("World/African/Bongo-Flava", Shipped, out var components));

        Assert.Equal(new[] {"World", "African", "Bongo-Flava"}, components.Select(item => item.Raw));
        Assert.False(components[0].Resolved);
        Assert.Null(components[0].TaxonId);
        Assert.True(components[0].Blocked);
        Assert.Equal("african", components[1].TaxonId);
        Assert.Equal("bongo-flava", components[2].TaxonId);
    }
}
