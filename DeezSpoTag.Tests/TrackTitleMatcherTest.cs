using DeezSpoTag.Core.Utils;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class TrackTitleMatcherTest
{
    [Theory]
    [InlineData("Aye [Explicit]", "Aye (feat. Travis Scott)", "aye")]
    [InlineData("I'm Coming Out - Maurice's Club Mix", "I'm Coming Out (Maurice's Club Mix)", "i m coming out")]
    [InlineData("Mama Said Knock You Out", "Mama Said Knock You Out (Live)", "mama said knock you out")]
    public void CoreWorkTitle_IgnoresCreditsAndVariantWording(string source, string candidate, string expected)
    {
        Assert.Equal(expected, TrackTitleMatcher.CoreWorkTitle(source));
        Assert.Equal(expected, TrackTitleMatcher.CoreWorkTitle(candidate));
    }

    [Theory]
    [InlineData("An Entirely Different Song", "Song", false)]
    [InlineData("Watch Out", "Watch Out (Bonus Track)", true)]
    [InlineData("Song (Bonus Track)", "Another Song", false)]
    [InlineData("Song (Bonus Track)", "Song (Live)", false)]
    [InlineData("Song (feat. Guest)", "Song", true)]
    [InlineData("Song", "Song (feat. Guest)", true)]
    [InlineData("Creepin' (with The Weeknd & 21 Savage)", "Creepin'", true)]
    [InlineData("Creepin'", "Creepin' (with The Weeknd & 21 Savage)", true)]
    [InlineData("Creepin' (with The Weeknd & 21 Savage)", "Creepin' (Remix)", false)]
    [InlineData("P.I.M.P.", "PIMP", true)]
    [InlineData("Song", "Song (Live)", false)]
    public void RecordingTitles_RejectUnrelatedContainmentButPreserveCreditsAndPunctuation(string source, string candidate, bool expected)
    {
        var method = typeof(TrackTitleMatcher).GetMethod("RecordingTitlesMatch");
        Assert.NotNull(method);
        Assert.Equal(expected, (bool)method.Invoke(null, new object[] { source, candidate })!);
    }

    [Theory]
    [InlineData("i am > i was", "i am > i was (Dolby Atmos Version)")]
    [InlineData("LOVE? (Deluxe Edition)", "LOVE? (Deluxe Edition) (Atmos Version)")]
    public void TitlesMatch_IgnoresAtmosEditionMarker(string expected, string actual)
        => Assert.True(TrackTitleMatcher.TitlesMatch(expected, actual));

    [Fact]
    public void RemoveAtmosVersionMarker_RemovesOnlyTrailingAtmosEdition()
        => Assert.Equal(
            "i am > i was",
            TrackTitleMatcher.RemoveAtmosVersionMarker("i am > i was (Dolby Atmos Version)"));

    [Theory]
    [InlineData("Je ?", "Je?")]
    [InlineData("Je ?", "Je _")]
    [InlineData("Purple Pills", "Purple_Pills")]
    [InlineData("P.I.M.P.", "PIMP")]
    public void TitlesMatch_TreatsPunctuationAndFilenameSafeVariantsAsSameTitle(
        string expected,
        string actual)
    {
        Assert.True(TrackTitleMatcher.TitlesMatch(expected, actual));
        Assert.True(TrackTitleMatcher.TitlesMatch(actual, expected));
    }

    [Theory]
    [InlineData("Purple Pills", "Purple Hills")]
    [InlineData("Je ?", "Jenny")]
    public void TitlesMatch_DoesNotMatchDifferentTitlesAfterPunctuationNormalization(
        string expected,
        string actual)
        => Assert.False(TrackTitleMatcher.TitlesMatch(expected, actual));

    [Theory]
    [InlineData("Hold Me Close", "Hold Me Closer")]
    [InlineData("Close", "Closer")]
    [InlineData("The One", "The Ones")]
    [InlineData("Love", "Loved")]
    public void TitlesMatch_DoesNotTreatNearMissAlternativeTitlesAsTheSameWork(
        string expected,
        string actual)
    {
        Assert.False(TrackTitleMatcher.TitlesMatch(expected, actual));
        Assert.False(TrackTitleMatcher.TitlesMatch(actual, expected));
        Assert.False(TrackTitleMatcher.HasCompatibleTitleIdentity(expected, actual));
        Assert.False(TrackTitleMatcher.HasCompatibleTitleIdentity(actual, expected));
    }

    [Theory]
    [InlineData("All Eyes On Me", "All Eyes On Me (feat. Burna Boy)")]
    [InlineData("Hold Me Close", "Hold Me Close (feat. Tems)")]
    [InlineData("Save Your Tears", "Save Your Tears (Official Audio)")]
    public void TitlesMatch_StillAllowsFeaturedArtistAndCosmeticContainment(
        string expected,
        string actual)
    {
        Assert.True(TrackTitleMatcher.TitlesMatch(expected, actual));
        Assert.True(TrackTitleMatcher.HasCompatibleTitleIdentity(expected, actual));
    }

    [Fact]
    public void HasCompatibleTitleIdentity_AllowsWeakSourceTitlesToBeFilledIn()
    {
        Assert.True(TrackTitleMatcher.HasCompatibleTitleIdentity("Unknown", "Hold Me Closer"));
        Assert.True(TrackTitleMatcher.HasCompatibleTitleIdentity("Track", "Hold Me Closer"));
        Assert.False(TrackTitleMatcher.HasCompatibleTitleIdentity("Hold Me Close", "Hold Me Closer"));
    }

    [Theory]
    [InlineData("JAŸ-Z", "Jay Z")]
    [InlineData("Mike WiLL Made-It", "Mike Will Made It")]
    public void StrictArtistsMatch_TreatsCrossServicePunctuationAndDiacriticsAsSameArtist(
        string expected,
        string actual)
    {
        Assert.True(TrackTitleMatcher.StrictArtistsMatch(expected, actual));
        Assert.True(TrackTitleMatcher.ArtistsMatch(expected, actual));
    }

    [Fact]
    public void StrictArtistsMatch_DoesNotMatchUnrelatedArtists()
        => Assert.False(TrackTitleMatcher.StrictArtistsMatch("Jay Z", "Sonny Rollins"));

    [Theory]
    [InlineData("Save Your Tears", "Save Your Tears (Remix) (feat. Ariana Grande)")]
    [InlineData("Save Your Tears", "Save Your Tears (Instrumental)")]
    [InlineData("Save Your Tears", "Save Your Tears - Remix")]
    [InlineData("Blinding Lights", "Blinding Lights (Live)")]
    [InlineData("Save Your Tears (Remix)", "Save Your Tears")]
    [InlineData("Save Your Tears (Instrumental)", "Save Your Tears")]
    public void HasVersionDrift_RejectsRemixAndInstrumentalSwaps(string expected, string actual)
    {
        Assert.True(TrackTitleMatcher.HasVersionDrift(expected, actual));
        Assert.False(TrackTitleMatcher.TitlesMatch(expected, actual));
    }

    [Theory]
    [InlineData("Save Your Tears", "Save Your Tears")]
    [InlineData("Save Your Tears (Remix)", "Save Your Tears (Remix) (feat. Ariana Grande)")]
    [InlineData("Save Your Tears (Instrumental)", "Save Your Tears [Instrumental]")]
    [InlineData("Save Your Tears", "Save Your Tears (Radio Edit)")]
    [InlineData("Save Your Tears", "Save Your Tears (Official Audio)")]
    public void HasVersionDrift_AllowsSameVersionAndCosmeticTitleChanges(string expected, string actual)
    {
        Assert.False(TrackTitleMatcher.HasVersionDrift(expected, actual));
        Assert.True(TrackTitleMatcher.TitlesMatch(expected, actual));
    }

    [Fact]
    public void RmxAbbreviationIsTheSameRemixVersion()
    {
        // A release titled "Mutt Rmx" IS the remix; catalogues name it "MUTT (REMIX)".
        // The abbreviation must expand so the explicit-remix candidate is not rejected as a
        // different version, and the strict recording equality holds.
        Assert.False(TrackTitleMatcher.HasVersionDrift("Mutt Rmx", "MUTT (REMIX)"));
        Assert.True(TrackTitleMatcher.RecordingTitlesMatch("Mutt Rmx", "MUTT (REMIX)"));
        // The original must still not match a remix candidate.
        Assert.True(TrackTitleMatcher.HasVersionDrift("Mutt", "MUTT (REMIX)"));
        Assert.False(TrackTitleMatcher.RecordingTitlesMatch("Mutt", "MUTT (REMIX)"));
    }
}
