using System;
using System.Linq;
using DeezSpoTag.Services.Genre;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Pins the 2026-11-27 Alternative/Indie audit: the new terms, the parent graph
/// corrections, the approved status changes and the alias additions. The audit
/// is a data pass only, so nothing here asserts construction or writeback.
/// </summary>
public sealed class GenreTaxonomyAltIndieAuditTest
{
    private static ResearchedGenreCatalog Catalog => ResearchedGenreCatalog.Current;

    [Fact]
    public void AuditAddsOnlyTheThreeNewMusicalTerms()
    {
        var expected = new[]
        {
            ("alternative-reggaeton", "Alternative reggaeton", "reggaeton", "Reguetón alternativo", "Verified"),
            ("cape-town-indie", "cape town indie", "indie", "Cape Town indie rock", "Unverified"),
            ("kenyan-alternative", "Kenyan alternative", "alternative", "Nairobi rock", "Unverified"),
        };

        foreach (var (id, name, parent, alias, status) in expected)
        {
            Assert.True(Catalog.TryGetById(id, out var term), id);
            Assert.Equal(name, term.Name);
            Assert.Equal("Style", term.Kind);
            Assert.Equal(new[] { parent }, term.ParentIds);
            Assert.Contains(alias, term.Aliases);
            Assert.Equal(status, term.Research?.Status);
        }

        // A Context row cannot be represented by the Genre/Style catalog.
        Assert.False(Catalog.TryGetById("latin-alternative", out _));
    }

    [Fact]
    public void AuditReplacesTheSeventeenAuditedParentLists()
    {
        var expected = new[]
        {
            ("adult-alternative-pop-rock", "alternative-rock"),
            ("alternative-country-rock", "country-rock"),
            ("alternative-dance", "alternative-rock|dance"),
            ("alternative-folk", "contemporary-folk"),
            ("alternative-pop-rock", "rock"),
            ("alternative-rock", "rock|alternative"),
            ("alternative-indie-rock", "rock"),
            ("indie-electronic", "electronic|indie"),
            ("indie-folk", "contemporary-folk|indie"),
            ("indie-pop", "pop|indie"),
            ("indie-rock", "rock|indie"),
            ("indie-surf", "indie-rock|surf"),
            ("indietronica", "electronic|indie"),
            ("progressive-alternative", "rock"),
            ("alternative-latin", ""),
            ("alternative-corridos", "corrido"),
            ("c86", "indie-pop"),
        };

        foreach (var (id, parents) in expected)
        {
            Assert.True(Catalog.TryGetById(id, out var term), id);
            Assert.Equal(Split(parents), term.ParentIds);
        }
    }

    [Fact]
    public void AuditAppliesTheApprovedStatusChanges()
    {
        foreach (var id in new[]
        {
            "alternative-folk", "alternative-pop-rock", "alternative-punk",
            "alternative-latin", "chanson-alternative"
        })
        {
            Assert.True(Catalog.TryGetById(id, out var term), id);
            Assert.Equal("Unverified", term.Research?.Status);
            Assert.False(string.IsNullOrWhiteSpace(term.Research?.Finding), id);
        }

        Assert.True(Catalog.TryGetById("alternative", out var alternative));
        Assert.Equal("Verified", alternative.Research?.Status);
    }

    [Fact]
    public void AuditAddsThreeAliasKeysWithoutShadowingCanonicalTerms()
    {
        var expected = new[]
        {
            ("Corridos Alternativos", "alternative-corridos"),
            ("Alt-idol", "alternative-idol"),
            ("Anti-idol (related term)", "alternative-idol"),
        };

        foreach (var (value, target) in expected)
        {
            Assert.Contains(Catalog.Aliases, alias =>
                alias.Value == value && alias.TargetId == target);
            Assert.True(Catalog.TryMatch(value, out var matched, out _), value);
            Assert.Equal(target, matched.Id);
        }

        Assert.Equal(1337, Catalog.Aliases.Count);
        Assert.Equal("R&B/Swing", Assert.Single(Catalog.Terms, t => t.Id == "rnb-swing").Name);
        // The user's HipHop preference is a per-user final-name edit, not a
        // shipped catalog name; the shipped spelling stays as captured.
        Assert.Equal("Hip-Hop", Assert.Single(Catalog.Terms, t => t.Id == "hip-hop").Name);
    }

    private static string[] Split(string value)
        => value.Length == 0 ? Array.Empty<string>() : value.Split('|');
}
