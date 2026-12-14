using System;
using System.Collections.Generic;
using System.Linq;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.Audiomack;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The updated-02 additions to the v170 flagged-tag batch: Afro-Dancehall as a
/// distinct Style, African Dancehall's African Music parent, and Inspirational
/// Music with contextual (musical vs mood) resolution of the bare label.
/// </summary>
public sealed class GenreTaxonomyFlaggedResearch02Test
{
    private static PersonalGenreCatalog Catalog => PersonalGenreCatalog.Default;
    private static ResearchedGenreCatalog Researched => ResearchedGenreCatalog.Current;

    private static PersonalGenreResolution Resolve(params (string Value, PersonalGenreTaxonKind Field)[] values)
        => PersonalGenreResolver.Resolve(
            values.Select(item => new GenreTagObservation(item.Value, item.Field)).ToArray());

    private static AudiomackSongCandidate Candidate(
        string[]? tagDisplay = null,
        IReadOnlyList<(string Name, string? Type)>? typedTags = null)
        => new(
            Id: "1", Title: "Song", Artist: "Artist", Album: null, Genre: "gospel",
            Mood: null, Isrc: null, Label: null, DurationSeconds: null, ArtworkUrl: null,
            ReleasedDate: null, Url: null, UrlSlug: null, ArtistSlug: null,
            UploaderName: null, AlbumId: null)
        {
            TagDisplay = tagDisplay ?? [],
            TypedTags = typedTags
        };

    // ------------------------------------------------------------ Afro-Dancehall

    [Fact]
    public void AfroDancehall_IsADistinctStyleWithBothGenreParents()
    {
        Assert.True(Researched.TryGetById("afro-dancehall", out var term));
        Assert.Equal("Afro-Dancehall", term.Name);
        Assert.Equal("Style", term.Kind);
        Assert.Equal(new[] { "dancehall", "african" }, term.ParentIds);
        Assert.Contains("Afro Dancehall", term.Aliases);
        // Afrodancehall is the same lookup key, so the loader keeps one
        // spelling as the listed alias; both spellings resolve below.
        Assert.Contains("africa", term.Regions);

        foreach (var spelling in new[] { "Afro-Dancehall", "Afro Dancehall", "Afrodancehall" })
        {
            Assert.True(Catalog.TryMatch(spelling, out var matched), spelling);
            Assert.Equal("afro-dancehall", matched.Id);
        }
    }

    [Fact]
    public void AfricanDancehall_RetainedSeparatelyWithAfricanMusicParent()
    {
        Assert.True(Researched.TryGetById("african-dancehall", out var term));
        Assert.Equal("Style", term.Kind);
        Assert.Equal(new[] { "dancehall", "african" }, term.ParentIds);
        Assert.Contains("African Dancehall Music", term.Aliases);

        Assert.True(Catalog.TryMatch("African Dancehall", out var matched));
        Assert.Equal("african-dancehall", matched.Id);
        Assert.True(Catalog.TryMatch("African Dancehall Music", out var viaAlias));
        Assert.Equal("african-dancehall", viaAlias.Id);

        var resolution = Resolve(("African Dancehall", PersonalGenreTaxonKind.Genre));
        Assert.Equal(new[] { "African Dancehall" }, resolution.Styles);
        Assert.DoesNotContain(resolution.Classifications, item => item.TaxonId == "afro-dancehall");
    }

    [Fact]
    public void AfroDancehall_IsNeverConstructedFromCoOccurrenceOrGeography()
    {
        var resolution = PersonalGenreResolver.Resolve(
            [
                new GenreTagObservation("Afrobeats", PersonalGenreTaxonKind.Style),
                new GenreTagObservation("Dancehall", PersonalGenreTaxonKind.Genre)
            ],
            artistLocations: [new GenreArtistLocationContext("Nigeria", null, null)]);

        Assert.DoesNotContain(resolution.Classifications, item => item.TaxonId == "afro-dancehall");
        Assert.DoesNotContain(resolution.Classifications, item => item.TaxonId == "african-dancehall");
    }

    // ------------------------------------------------------------ Inspirational

    [Fact]
    public void InspirationalMusic_PreservesIdStyleAndParent_WithoutBareAlias()
    {
        Assert.True(Researched.TryGetById("inspirational", out var term));
        Assert.Equal("Inspirational Music", term.Name);
        Assert.Equal("Style", term.Kind);
        Assert.Equal(new[] { "contemporary-christian" }, term.ParentIds);
        Assert.DoesNotContain("Inspirational", term.Aliases ?? []);

        // The bare label reaches both identities by ID/name keys, never by an
        // unconditional alias entry on the musical term.
        var lookup = Catalog.LookupLabel("Inspirational");
        Assert.Equal(PersonalGenreCatalog.LabelLookupStatus.Ambiguous, lookup.Status);
        Assert.Contains(lookup.Candidates, item => item.Id == "inspirational");
        Assert.Contains(lookup.Candidates, item => item.Id == "mood-inspirational");
        Assert.DoesNotContain(Researched.Aliases,
            alias => alias.TargetId == "inspirational" && alias.Value == "Inspirational");
    }

    [Fact]
    public void Inspirational_InMoodField_IsMoodEvidence_NotRejected()
    {
        var resolution = Resolve(("Inspirational", PersonalGenreTaxonKind.Mood));

        Assert.Equal(new[] { "Inspirational" }, resolution.Moods);
        Assert.Empty(resolution.Styles);
        Assert.Contains(resolution.Classifications,
            item => item.TaxonId == "mood-inspirational" && item.Kind == PersonalGenreTaxonKind.Mood);

        var plan = GenreSemanticTagIo.PlanFields(resolution);
        Assert.Contains("Inspirational", plan[PersonalGenreTaxonKind.Mood]);
    }

    [Fact]
    public void Inspirational_InMusicalFields_IsTheChristianStyle()
    {
        var fromStyle = Resolve(("Inspirational", PersonalGenreTaxonKind.Style));
        Assert.Equal(new[] { "Inspirational Music" }, fromStyle.Styles);
        Assert.Empty(fromStyle.Moods);

        // Legacy Christian/Gospel genre-field evidence resolves to the Style.
        var fromGenre = Resolve(("Inspirational", PersonalGenreTaxonKind.Genre));
        Assert.Equal(new[] { "Inspirational Music" }, fromGenre.Styles);
        Assert.Empty(fromGenre.Moods);
    }

    [Fact]
    public void Inspirational_InContextField_StaysFlaggedForReview()
    {
        var resolution = Resolve(("Inspirational", PersonalGenreTaxonKind.Context));

        Assert.Empty(resolution.Moods);
        Assert.Empty(resolution.Styles);
        Assert.Contains(resolution.Preserved,
            item => item.Value == "Inspirational" && item.InputField == PersonalGenreTaxonKind.Context);
    }

    [Fact]
    public void LegitimateChristianClassifications_SurviveAlongsideInspirational()
    {
        var resolution = Resolve(
            ("Gospel", PersonalGenreTaxonKind.Genre),
            ("Christian", PersonalGenreTaxonKind.Genre),
            ("Inspirational", PersonalGenreTaxonKind.Style));

        Assert.Equal(new[] { "Gospel" }, resolution.Genres);
        Assert.Contains("Christian Music", resolution.Styles);
        Assert.Contains("Inspirational Music", resolution.Styles);
        Assert.Empty(resolution.Moods);
    }

    [Fact]
    public void Normalization_DoesNotRenameBareInspirationalToInspirationalMusic()
    {
        var catalog = PersonalGenreCatalog.Default;
        var settings = new PersonalGenreSettings(NormalizeGenreTags: true);
        var normalization = GenreNormalizationSnapshot.Create(settings, catalog);
        var snapshot = new GenreSemanticSnapshot(
            [new GenreTagObservation("Inspirational", PersonalGenreTaxonKind.Style)],
            DateTimeOffset.UnixEpoch);

        var result = GenreNormalizationPreprocessor.Apply(snapshot, normalization, catalog);

        var observation = Assert.Single(result.Observations);
        Assert.Equal("Inspirational", observation.RawValue);
    }

    // ------------------------------------------------------- Audiomack and Vibe

    [Fact]
    public void Audiomack_TypedMoodInspirational_IsMoodNotStyle()
    {
        var song = Candidate(typedTags: [("Inspirational", "mood")]);

        Assert.Contains("Inspirational", AudiomackTaxonomy.CollectMoods(song, titleCase: true));
        Assert.DoesNotContain(AudiomackTaxonomy.CollectStyles(song, titleCase: true),
            style => string.Equals(style, "Inspirational", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Audiomack_TypedSubgenreInspirational_IsStyleNotMood()
    {
        var song = Candidate(typedTags: [("Inspirational", "subgenre")]);

        Assert.Contains("Inspirational", AudiomackTaxonomy.CollectStyles(song, titleCase: true));
        Assert.DoesNotContain(AudiomackTaxonomy.CollectMoods(song, titleCase: true),
            mood => string.Equals(mood, "Inspirational", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Audiomack_UntypedInspirational_StaysUnresolvedRawEvidence()
    {
        var song = Candidate(tagDisplay: ["Inspirational", "Motivation"]);

        var styles = AudiomackTaxonomy.CollectStyles(song, titleCase: true);
        var moods = AudiomackTaxonomy.CollectMoods(song, titleCase: true);

        Assert.DoesNotContain(styles, style => string.Equals(style, "Inspirational", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(moods, mood => string.Equals(mood, "Inspirational", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Motivation", moods);
        Assert.Contains("Inspirational", AudiomackTaxonomy.CollectUntypedTags(song, titleCase: true));
    }

    [Fact]
    public void Vibe_TypedMoodInspirational_IsMoodEvidenceNotSubgenre()
    {
        var typed = AudiomackVibeMetadataService.MapCandidate(
            Candidate(tagDisplay: ["Inspirational"], typedTags: [("Inspirational", "mood")]), 0.9);
        Assert.Contains("Inspirational", typed.Moods);
        Assert.DoesNotContain(typed.Subgenres,
            style => string.Equals(style, "Inspirational", StringComparison.OrdinalIgnoreCase));

        var untyped = AudiomackVibeMetadataService.MapCandidate(
            Candidate(tagDisplay: ["Inspirational"]), 0.9);
        Assert.DoesNotContain(untyped.Moods,
            mood => string.Equals(mood, "Inspirational", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(untyped.Subgenres,
            style => string.Equals(style, "Inspirational", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(untyped.RawTags,
            tag => string.Equals(tag, "Inspirational", StringComparison.OrdinalIgnoreCase));
    }
}
