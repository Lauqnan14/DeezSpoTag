using System;
using System.Collections.Generic;
using System.Linq;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.Audiomack;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The 2026-12-11 flagged-tag research batch (v18): African Music and Latin
/// Music corrections, the researched aliases, the two new Styles, and the
/// Faded/Party mood transfer. Each test maps to a numbered mandatory check.
/// </summary>
public sealed class GenreTaxonomyFlaggedResearchTest
{
    private static PersonalGenreCatalog Catalog => PersonalGenreCatalog.Default;
    private static ResearchedGenreCatalog Researched => ResearchedGenreCatalog.Current;

    private static PersonalGenreResolution Resolve(params (string Value, PersonalGenreTaxonKind Field)[] values)
        => PersonalGenreResolver.Resolve(
            values.Select(item => new GenreTagObservation(item.Value, item.Field)).ToArray());

    private static AudiomackSongCandidate CandidateWithTags(params string[] tagDisplay)
        => new(
            Id: "1", Title: "Song", Artist: "Artist", Album: null, Genre: "afrobeats",
            Mood: null, Isrc: null, Label: null, DurationSeconds: null, ArtworkUrl: null,
            ReleasedDate: null, Url: null, UrlSlug: null, ArtistSlug: null,
            UploaderName: null, AlbumId: null)
        {
            TagDisplay = tagDisplay
        };

    // 1 + 3: African / African Music are one Genre identity.
    [Fact]
    public void AfricanAndAfricanMusic_ResolveToTheSameGenre()
    {
        Assert.True(Catalog.TryMatch("African", out var fromAlias));
        Assert.True(Catalog.TryMatch("African Music", out var fromName));
        Assert.Equal("african", fromAlias.Id);
        Assert.Equal("african", fromName.Id);
        Assert.Equal(PersonalGenreTaxonKind.Genre, fromName.Kind);
        Assert.Equal("African Music", fromName.Name);

        foreach (var alias in new[] { "Africa", "Afrique", "Musique Africaine" })
        {
            Assert.True(Catalog.TryMatch(alias, out var matched), alias);
            Assert.Equal("african", matched.Id);
        }

        var resolution = Resolve(("African", PersonalGenreTaxonKind.Style));
        Assert.Equal(new[] { "African Music" }, resolution.Genres);
        Assert.Empty(resolution.Styles);
    }

    [Fact]
    public void AfricanMusic_PreservesRegionsMemberCountriesAndHasNoParent()
    {
        Assert.True(Researched.TryGetById("african", out var term));
        Assert.Equal("Genre", term.Kind);
        Assert.Contains("africa", term.Regions);
        Assert.Contains("kenya", term.Research!.MemberCountries!);
        Assert.Contains("ghana", term.Research.MemberCountries!);
        Assert.Empty(term.ParentIds);
    }

    // 2: Latin / Latin Music are one Genre identity.
    [Fact]
    public void LatinAndLatinMusic_ResolveToTheSameGenre()
    {
        Assert.True(Catalog.TryMatch("Latin", out var fromAlias));
        Assert.True(Catalog.TryMatch("Latin Music", out var fromName));
        Assert.Equal("latin", fromAlias.Id);
        Assert.Equal("latin", fromName.Id);
        Assert.Equal(PersonalGenreTaxonKind.Genre, fromName.Kind);
        Assert.Equal(new[] { "latin-america-caribbean" }, fromName.Regions);

        // Latino is deliberately not an unrestricted alias yet: contextual
        // recognition must be validated before it is enabled (research note).
        Assert.Empty(Catalog.LookupLabel("Latino").Candidates);

        var resolution = Resolve(("Latin", PersonalGenreTaxonKind.Genre));
        Assert.Equal(new[] { "Latin Music" }, resolution.Genres);
    }

    // 4: Christian -> Christian Music, never Gospel.
    [Fact]
    public void Christian_ResolvesToChristianMusicNotGospel()
    {
        Assert.True(Catalog.TryMatch("Christian", out var matched));
        Assert.Equal("christian-music", matched.Id);
        Assert.Equal(PersonalGenreTaxonKind.Style, matched.Kind);
        Assert.Equal(new[] { "religious" }, matched.ParentIds);

        var resolution = Resolve(("Christian", PersonalGenreTaxonKind.Genre));
        Assert.Equal(new[] { "Christian Music" }, resolution.Styles);
        Assert.DoesNotContain(resolution.Genres, genre => genre == "Gospel");
        Assert.DoesNotContain(resolution.Classifications, item => item.TaxonId == "gospel");
    }

    // 5: Dancehall Trap -> Trap Dancehall.
    [Fact]
    public void DancehallTrap_ResolvesToTrapDancehall()
    {
        Assert.True(Researched.TryGetById("trap-dancehall", out var term));
        Assert.Equal("Style", term.Kind);
        Assert.Equal(new[] { "dancehall", "hip-hop" }, term.ParentIds);
        Assert.Contains("Dancehall Trap", term.Aliases);

        foreach (var spelling in new[] { "Dancehall Trap", "Trap Dancehall", "Trap-Dancehall" })
        {
            Assert.True(Catalog.TryMatch(spelling, out var matched), spelling);
            Assert.Equal("trap-dancehall", matched.Id);
        }
    }

    // 6: Musica Urbana spellings -> Urbano, never Urban Contemporary.
    [Fact]
    public void MusicaUrbanaSpellings_ResolveToUrbanoNotUrban()
    {
        Assert.True(Researched.TryGetById("urbano", out var term));
        Assert.Equal("Style", term.Kind);
        Assert.Equal(new[] { "latin" }, term.ParentIds);

        foreach (var spelling in new[] { "Musica Urbana", "Música Urbana", "Urbano Latino", "Latin Urban", "Urbano" })
        {
            Assert.True(Catalog.TryMatch(spelling, out var matched), spelling);
            Assert.Equal("urbano", matched.Id);
            Assert.NotEqual("urban", matched.Id);
        }

        // Anglophone Urban remains its own identity.
        Assert.True(Catalog.TryMatch("Urban", out var urban));
        Assert.Equal("urban", urban.Id);
    }

    // 7: Slow Jam is its own Style, distinct from Quiet Storm.
    [Fact]
    public void SlowJam_IsDistinctFromQuietStorm()
    {
        Assert.True(Researched.TryGetById("slow-jam", out var term));
        Assert.Equal("Slow Jam", term.Name);
        Assert.Equal("Style", term.Kind);
        Assert.Equal(new[] { "rnb", "soul" }, term.ParentIds);
        Assert.Contains("Slow Jams", term.Aliases);

        Assert.True(Catalog.TryMatch("Slow Jams", out var matched));
        Assert.Equal("slow-jam", matched.Id);

        var resolution = Resolve(("Slow Jam", PersonalGenreTaxonKind.Style));
        Assert.Equal(new[] { "Slow Jam" }, resolution.Styles);
        Assert.DoesNotContain(resolution.Classifications, item => item.TaxonId == "quiet-storm");
        Assert.True(Researched.TryGetById("quiet-storm", out _));
    }

    [Fact]
    public void AfricanDancehall_IsAStyle_AndAfroDancehallIsNotAliasedToIt()
    {
        Assert.True(Researched.TryGetById("african-dancehall", out var term));
        Assert.Equal("Style", term.Kind);
        // Updated-02 adds the African Music parent alongside Dancehall.
        Assert.Equal(new[] { "dancehall", "african" }, term.ParentIds);
        Assert.Contains("africa", term.Regions);

        Assert.DoesNotContain(
            Catalog.LookupLabel("Afro-Dancehall").Candidates,
            item => item.Id == "african-dancehall");
    }

    // 8: Faded and Party transfer to MOOD; Party Rap untouched.
    [Fact]
    public void FadedAndParty_InMusicalFields_ResolveToMood()
    {
        foreach (var value in new[] { "Faded", "Party" })
        {
            Assert.True(Catalog.TryMatch(value, out var matched), value);
            Assert.Equal(PersonalGenreTaxonKind.Mood, matched.Kind);

            var resolution = Resolve((value, PersonalGenreTaxonKind.Style));
            Assert.Contains(value, resolution.Moods);
            Assert.DoesNotContain(value, resolution.Styles.Concat(resolution.Genres));

            var plan = GenreSemanticTagIo.PlanFields(resolution);
            Assert.Contains(value, plan[PersonalGenreTaxonKind.Mood]);
            Assert.False(plan.TryGetValue(PersonalGenreTaxonKind.Style, out var styles)
                && styles.Contains(value));
        }
    }

    [Fact]
    public void PartyRap_StaysMusical_ExactMatchingOnly()
    {
        var resolution = Resolve(("Party Rap", PersonalGenreTaxonKind.Style));

        Assert.Contains(resolution.Classifications, item => item.TaxonId == "party-rap");
        Assert.Empty(resolution.Moods);

        var song = CandidateWithTags("Party Rap");
        Assert.Contains("Party Rap", AudiomackTaxonomy.CollectStyles(song, titleCase: true));
        Assert.Empty(AudiomackTaxonomy.CollectMoods(song, titleCase: true));
    }

    [Fact]
    public void Audiomack_UntypedFadedAndParty_GoToMoodNotStyle()
    {
        var song = CandidateWithTags("Faded", "Party", "Bongo Flava");

        var styles = AudiomackTaxonomy.CollectStyles(song, titleCase: true);
        var moods = AudiomackTaxonomy.CollectMoods(song, titleCase: true);

        Assert.Contains("Bongo Flava", styles);
        Assert.DoesNotContain(styles, style => string.Equals(style, "Faded", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(styles, style => string.Equals(style, "Party", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Faded", moods);
        Assert.Contains("Party", moods);
    }

    [Fact]
    public void MoodWriteGate_FollowsWriteMoodOrSelectedMoodTag()
    {
        var selected = new HashSet<string> { "genre", "style" };
        Assert.False(GenreSemanticTagIo.IsWriteEnabled(
            PersonalGenreTaxonKind.Mood,
            new AutoTagGenreIntelligenceSettings { WriteMood = false }, selected));
        Assert.True(GenreSemanticTagIo.IsWriteEnabled(
            PersonalGenreTaxonKind.Mood,
            new AutoTagGenreIntelligenceSettings { WriteMood = false },
            new HashSet<string> { "genre", "style", "mood" }));
        Assert.True(GenreSemanticTagIo.IsWriteEnabled(
            PersonalGenreTaxonKind.Mood,
            new AutoTagGenreIntelligenceSettings(), selected));
    }

    // 9: existing specific classifications remain intact.
    [Fact]
    public void ExistingSpecificClassifications_RemainIntact()
    {
        var resolution = Resolve(
            ("Bongo Flava", PersonalGenreTaxonKind.Genre),
            ("Gospel", PersonalGenreTaxonKind.Genre),
            ("Quiet Storm", PersonalGenreTaxonKind.Style));

        Assert.Contains("Bongo Flava", resolution.Genres);
        Assert.Contains("Gospel", resolution.Genres);
        Assert.Contains(resolution.Styles, style => string.Equals(style, "quiet storm", StringComparison.OrdinalIgnoreCase));
        Assert.True(Catalog.TryGetById("kapuka", out _));
        Assert.True(Catalog.TryGetById("urban", out _));
    }

    // 10: repeated normalization/resolution is stable and duplicate-free.
    [Fact]
    public void RepeatedResolutionAndPlanning_AreIdenticalAndDuplicateFree()
    {
        var observations = new[]
        {
            new GenreTagObservation("African", PersonalGenreTaxonKind.Style),
            new GenreTagObservation("African Music", PersonalGenreTaxonKind.Genre),
            new GenreTagObservation("Faded", PersonalGenreTaxonKind.Style),
            new GenreTagObservation("Slow Jams", PersonalGenreTaxonKind.Style)
        };

        var first = PersonalGenreResolver.Resolve(observations);
        var second = PersonalGenreResolver.Resolve(observations);

        Assert.Equal(first.Genres, second.Genres);
        Assert.Equal(first.Styles, second.Styles);
        Assert.Equal(first.Moods, second.Moods);
        Assert.Equal(new[] { "African Music" }, first.Genres);
        Assert.Equal(first.Genres.Distinct(StringComparer.OrdinalIgnoreCase).Count(), first.Genres.Count);
        Assert.Contains("Faded", first.Moods);
        Assert.Contains(first.Styles, style => string.Equals(style, "Slow Jam", StringComparison.OrdinalIgnoreCase));

        var plan1 = GenreSemanticTagIo.PlanFields(first);
        var plan2 = GenreSemanticTagIo.PlanFields(second);
        Assert.Equal(plan1[PersonalGenreTaxonKind.Genre], plan2[PersonalGenreTaxonKind.Genre]);
        Assert.Equal(plan1[PersonalGenreTaxonKind.Mood], plan2[PersonalGenreTaxonKind.Mood]);
    }

    // 11: nothing unrelated removed (counts are pinned in the catalog test;
    // here the neighboring identities the batch must not disturb survive).
    [Fact]
    public void NeighboringIdentities_SurviveTheBatch()
    {
        foreach (var id in new[] { "gospel", "quiet-storm", "urban", "latin-america", "zimdancehall", "kapuka" })
        {
            Assert.True(
                Catalog.TryGetById(id, out _) || Researched.TryGetById(id, out _),
                id);
        }

        Assert.Equal(4176, Researched.Terms.Count);
    }

    // 12: saved references to the stable IDs keep working.
    [Fact]
    public void SavedReferencesToAfricanAndLatin_RemainFunctional()
    {
        Assert.True(Catalog.TryGetById("african", out var african));
        Assert.Equal(PersonalGenreTaxonKind.Genre, african.Kind);
        Assert.True(Catalog.TryGetById("latin", out var latin));
        Assert.Equal(PersonalGenreTaxonKind.Genre, latin.Kind);

        var locked = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Pop", PersonalGenreTaxonKind.Genre)],
            locks: [new PersonalGenreLock(1, "african")]);
        Assert.Contains(locked.Classifications, item => item.TaxonId == "african");

        var decided = PersonalGenreResolver.Resolve(
            [new GenreTagObservation("Latin", PersonalGenreTaxonKind.Genre)],
            decisions: [new PersonalGenreDecision(1, "Latin", "latin", Origin: "rule")]);
        Assert.Equal(new[] { "Latin Music" }, decided.Genres);
    }
}
