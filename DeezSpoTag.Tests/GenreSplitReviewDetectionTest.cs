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
}
