using System;
using System.Linq;
using DeezSpoTag.Services.Genre;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Pins the 2026-11-27 research batch that was applied to the shipped catalog.
/// The workbook is a proposal, not a replacement taxonomy, so these regressions
/// cover exactly what was imported and, just as importantly, what was preserved.
/// </summary>
public sealed class GenreTaxonomyResearchV170ImportTest
{
    private static ResearchedGenreCatalog Catalog => ResearchedGenreCatalog.Current;

    [Fact]
    public void NewTermsCarryTheirResearchedKindParentsRegionsAndStatus()
    {
        var expected = new[]
        {
            // The later Alternative/Indie audit upgraded this to Verified.
            ("alternative", "Alternative", "Genre", "", "", "Verified"),
            // Upgraded to Verified by the 2026-12-11 flagged-tag research batch.
            ("christian-music", "Christian Music", "Style", "religious", "", "Verified"),
            ("modern-dancehall", "Modern Dancehall", "Style", "dancehall", "", "Unverified"),
            ("reggae-fusion", "Reggae Fusion", "Style", "reggae", "", "Verified"),
            ("indie", "Indie", "Genre", "", "", "Verified"),
            ("melodic-rap", "Melodic Rap", "Style", "rap|hip-hop", "", "Verified"),
            ("trap-queen", "Trap Queen", "Style", "hip-hop|rap", "", "Unverified"),
            ("nigerian-pop", "Nigerian Pop", "Style", "pop", "africa", "Verified"),
            ("tanzanian-pop", "Tanzanian Pop", "Style", "pop", "africa", "Unverified"),
            ("kenyan-pop", "Kenyan Pop", "Style", "pop", "africa", "Unverified"),
            ("afro-rnb", "Afro R&B", "Style", "rnb", "africa", "Verified"),
        };

        Assert.All(expected, item => Assert.True(Catalog.TryGetById(item.Item1, out _), item.Item1));

        foreach (var (id, name, kind, parents, regions, status) in expected)
        {
            Assert.True(Catalog.TryGetById(id, out var term), id);
            Assert.Equal(name, term.Name);
            Assert.Equal(kind, term.Kind);
            Assert.Equal(Split(parents), term.ParentIds);
            Assert.Equal(Split(regions), term.Regions);
            Assert.Equal(status, term.Research?.Status);
            Assert.False(string.IsNullOrWhiteSpace(term.Research?.Finding), id + " should carry its research finding");
        }
    }

    [Fact]
    public void RevisedTermsKeepTheirBaselineNameKindParentsAndRegions()
    {
        var expected = new[]
        {
            ("gangsta-rap", "gangsta rap", "Style", "hip-hop|rap", "", "Gangsta"),
            ("film-score", "film score", "Style", "stage-screen|orchestral", "", "Film Scores"),
            ("soundtracks", "soundtracks", "Style", "stage-screen", "", "Soundtrack"),
            // Renamed and reclassified Genre by the 2026-12-11 batch; the old
            // name stays reachable as an alias of the same identity.
            ("african", "African Music", "Genre", "", "africa", "African|Afrique|Africa|Musique Africaine"),
        };

        foreach (var (id, name, kind, parents, regions, newAliases) in expected)
        {
            Assert.True(Catalog.TryGetById(id, out var term), id);
            Assert.Equal(name, term.Name);
            Assert.Equal(kind, term.Kind);
            Assert.Equal(Split(parents), term.ParentIds);
            Assert.Equal(Split(regions), term.Regions);
            foreach (var alias in Split(newAliases))
            {
                Assert.Contains(alias, term.Aliases);
                Assert.True(Catalog.TryMatch(alias, out var matched, out _), alias);
                Assert.Equal(id, matched.Id);
            }
        }

        // The observed old spelling stays as a captured alias after the canonical
        // rename, and neither old variant becomes an alias-map key because both
        // normalize to the new canonical name. Afro-R&B is the same key as Afro R&b,
        // so the loader permits only one of those two forms.
        Assert.True(Catalog.TryGetById("afro-rnb", out var afro));
        Assert.Contains("Afro R&b", afro.Aliases);
        Assert.Contains("Afro RnB", afro.Aliases);
        Assert.DoesNotContain(afro.Aliases, alias => alias == "Afro-R&B");
        Assert.DoesNotContain(Catalog.Aliases, alias => alias.Value == "Afro R&b");
        Assert.True(PersonalGenreCatalog.Default.TryMatch("Afro RnB", out var resolved));
        Assert.Equal("afro-rnb", resolved.Id);
    }

    [Fact]
    public void AliasMapAddsOnlyTheSixNewKeysAndResolvesBothSpellings()
    {
        var expected = new[]
        {
            ("Gangsta", "gangsta-rap"),
            ("Film Scores", "film-score"),
            ("Soundtrack", "soundtracks"),
            ("Afrique", "african"),
            ("Africa", "african"),
        };

        foreach (var (value, target) in expected)
        {
            Assert.Contains(Catalog.Aliases, alias =>
                alias.Value == value && alias.TargetId == target);
            Assert.True(Catalog.TryMatch(value, out var matched, out _), value);
            Assert.Equal(target, matched.Id);
        }

        // Afro RnB normalizes to the afro-rnb term id, so it is a per-term alias
        // only; promoting it to the map would shadow that canonical term.
        Assert.DoesNotContain(Catalog.Aliases, alias => alias.Value == "Afro RnB");
        // 1345 = 1337 at v17 +8 net across the 2026-12-11 batches (new
        // alias-map entries for christian-music/trap-dancehall/urbano/
        // slow-jam/african-dancehall, the african rename's gains and losses,
        // minus entries that would shadow canonical name or ID keys, e.g.
        // the African and Latin aliases).
        Assert.Equal(1345, Catalog.Aliases.Count);
    }

    private static string[] Split(string value)
        => value.Length == 0 ? Array.Empty<string>() : value.Split('|');
}
