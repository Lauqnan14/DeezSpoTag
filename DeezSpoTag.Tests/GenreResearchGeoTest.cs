using System;
using System.IO;
using System.Linq;
using DeezSpoTag.Services.Genre;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The city/country distinction is data, not display. A slug is one or the other,
/// and a term that cites an unknown slug is a corrupt catalog.
/// </summary>
public sealed class GenreResearchGeoTest
{
    private static GenreResearchGeoCatalog Geo => GenreResearchGeoCatalog.Current;

    [Fact]
    public void BrowseContinents_UseTheSharedGeographyAndKeepOverlappingGroups()
    {
        Assert.Equal(new[] { "north-america", "africa", "europe", "asia", "oceania" },
            Geo.BrowseContinents.Select(continent => continent.Slug));
        var asia = Assert.Single(Geo.BrowseContinents, continent => continent.Slug == "asia");
        Assert.Equal(new[] { "central-asia", "east-asia", "south-asia", "southeast-asia", "west-asia" },
            asia.Regions.Select(region => region.Slug));
        var africa = Assert.Single(Geo.BrowseContinents, continent => continent.Slug == "africa");
        var eastAfrica = Assert.Single(africa.Regions, region => region.Slug == "east-africa");
        Assert.Contains("kenya", eastAfrica.CountryIds);
        Assert.DoesNotContain("south-africa", eastAfrica.CountryIds);
        Assert.DoesNotContain(africa.Regions, region => region.Slug == "mena");
        Assert.All(Geo.BrowseContinents, continent =>
            Assert.DoesNotContain(continent.Regions, region => region.Slug == "latin-america-and-caribbean"));
    }

    [Theory]
    [InlineData("brazil", "latin-america-and-caribbean")]
    [InlineData("argentina", "latin-america-and-caribbean")]
    [InlineData("mexico", "north-america")]
    [InlineData("kenya", "africa")]
    public void CountrySelectionTargetsItsVisibleBrowseTab(string country, string tab)
    {
        Assert.Equal(tab, Geo.BrowseTabForCountry(country));
        Assert.Contains(Geo.BrowseTabs, item => item.Slug == tab);
    }

    [Fact]
    public void BrowseScopes_PreserveLegacyAssignmentsAndDoNotGuessSpecificRegions()
    {
        var southeastAsia = Geo.BrowseScopesFor(["southeast-asia"], [], []);
        Assert.Contains("asia", southeastAsia);
        Assert.Contains("southeast-asia", southeastAsia);
        Assert.DoesNotContain("east-asia", southeastAsia);

        var kenya = Geo.BrowseScopesFor(["africa"], [], ["kenya"]);
        Assert.Contains("africa", kenya);
        Assert.Contains("east-africa", kenya);
        Assert.DoesNotContain("southern-africa", kenya);

        var latinAmerica = Geo.BrowseScopesFor(["latin-america-caribbean"], [], []);
        Assert.Contains("latin-america-and-caribbean", latinAmerica);
        Assert.DoesNotContain("north-america", latinAmerica);
        Assert.DoesNotContain("south-america", latinAmerica);
        Assert.DoesNotContain("caribbean", latinAmerica);
        var brazil = Geo.BrowseScopesFor(["latin-america-caribbean"], [], ["brazil"]);
        Assert.Contains("south-america", brazil);
        Assert.DoesNotContain("north-america", brazil);

        var mena = Geo.BrowseScopesFor(["mena"], [], []);
        Assert.Equal("mena", Assert.Single(mena));
        Assert.Empty(Geo.BrowseScopesFor([], [], []));
    }

    [Fact]
    public void CountriesAndPlacesAreDisjointClosedVocabularies()
    {
        Assert.Equal(254, Geo.Countries.Count);
        Assert.Equal(1220, Geo.Places.Count);
        Assert.DoesNotContain("1990s", Geo.Places.Keys);
        Assert.DoesNotContain("13th-c", Geo.Places.Keys);
        Assert.DoesNotContain("un-m49", Geo.Places.Keys);
        Assert.True(Geo.IsCountry("fiji"));
        Assert.False(Geo.IsPlace("fiji"));
        Assert.Equal("Brazil", Geo.CountryName("brazil"));
        Assert.Equal("United Kingdom", Geo.CountryName("united-kingdom"));
        Assert.Equal("DR Congo", Geo.CountryName("drc"));
        Assert.Equal("Côte d'Ivoire", Geo.CountryName("cote-d-ivoire"));
        Assert.Equal("Lagos", Geo.PlaceName("lagos"));
        Assert.Contains("nigeria", Geo.Places["lagos"].Countries);
        Assert.DoesNotContain("ghana", Geo.Places["lagos"].Countries);
        Assert.Empty(Geo.Countries.Keys.Intersect(Geo.Places.Keys));
        Assert.All(Geo.Countries.Keys, slug => Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", slug));
        Assert.All(Geo.Places.Keys, slug => Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", slug));
    }

    [Fact]
    public void OfficialCountriesAndAreasMatchThePinnedSourceAndItsRegionAssignments()
    {
        var snapshot = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "scripts", "genre", "un-m49-2026-11-28.tsv");
        var rows = File.ReadLines(snapshot).Skip(1).Select(line => line.Split('\t')).ToArray();
        var official = Geo.CountryDetails.Where(item => !item.Value.Legacy && !item.Value.Supplemental)
            .ToDictionary(item => item.Value.M49!, item => item.Key);
        Assert.Equal(248, rows.Length);
        Assert.Equal(rows.Select(row => row[4]).Order(), official.Keys.Order());
        foreach (var row in rows)
        {
            var country = official[row[4]];
            foreach (var region in row.Take(3).Where(region => region.Length > 0))
            {
                Assert.Contains(country, Geo.CountriesForRegion(region));
            }
        }
        Assert.True(Geo.CountryDetails["england"].Legacy);
        Assert.True(Geo.CountryDetails["kosovo"].Legacy);
        Assert.True(Geo.CountryDetails["taiwan"].Supplemental);
        Assert.Contains("taiwan", Geo.CountriesForRegion("East Asia"));
        Assert.Contains("mayotte", Geo.CountriesForRegion("Indian Ocean Islands"));
        Assert.Empty(Geo.CountriesForRegion("antarctica"));
    }

    [Fact]
    public void RegionAndCountryLookupPreservesOverlapAndLegacyNames()
    {
        Assert.Equal("east-africa", Geo.ResolveRegion("east-african"));
        Assert.Equal("East Africa", Geo.Regions["east-africa"].Name);
        Assert.Equal("sub-saharan-africa", Geo.Regions["east-africa"].Parent);
        Assert.Contains("africa", Geo.RegionsForCountry("Kenya"));
        Assert.Contains("east-africa", Geo.RegionsForCountry("Kenya"));
        Assert.Contains("tanzania", Geo.CountriesForRegion("East Africa"));
        Assert.Contains("uganda", Geo.CountriesForRegion("East Africa"));
        Assert.Contains("maghreb", Geo.RegionsForCountry("Algeria"));
        Assert.Contains("north-africa", Geo.RegionsForCountry("Algeria"));
        Assert.Contains("south-africa", Geo.CountriesForRegion("Southern Africa"));
        Assert.DoesNotContain("south-africa", Geo.CountriesForRegion("East Africa"));
        Assert.Contains("mexico", Geo.CountriesForRegion("north-american"));
        Assert.DoesNotContain("mexico", Geo.CountriesForRegion("northern-american"));
        Assert.Equal("cape-verde", Geo.ResolveCountry("Cape Verde"));
        Assert.Equal("cape-verde", Geo.ResolveCountry("Cabo Verde"));
    }

    [Fact]
    public void ShippedTermsKeepCitiesOutOfTheCountryList()
    {
        var catalog = ResearchedGenreCatalog.Current;
        Assert.True(catalog.TryGetById("aboio", out var aboio));
        Assert.Equal(new[] { "brazil" }, aboio.Research?.MemberCountries);
        Assert.DoesNotContain("brazil", aboio.Research?.Places!);

        Assert.True(catalog.TryGetById("afrobeat", out var afrobeat));
        Assert.Contains("lagos", afrobeat.Research?.Places!);
        Assert.Equal(new[] { "nigeria" }, afrobeat.Research?.MemberCountries);
        Assert.DoesNotContain("lagos", afrobeat.Research?.MemberCountries!);
        Assert.DoesNotContain("nigeria", afrobeat.Research?.Places!);

        Assert.True(catalog.TryGetById("kenyan-pop", out var kenyanPop));
        Assert.Equal(new[] { "kenya" }, kenyanPop.Research?.MemberCountries);
        Assert.True(catalog.TryGetById("afropop", out var afropop));
        Assert.Empty(afropop.Research!.MemberCountries);
        Assert.True(catalog.TryGetById("vude", out var vude));
        Assert.Contains("fiji", vude.Research!.MemberCountries);
        Assert.DoesNotContain("fiji", vude.Research.Places);

        Assert.All(catalog.Terms.SelectMany(term => term.Research?.RegionTokens ?? []),
            id => Assert.Contains(id, Geo.Regions.Keys));
    }

    [Fact]
    public void ARegionCannotLinkToAnUnknownCountryOrFormAParentCycle()
    {
        const string document = """
            {
              "countries": { "kenya": "Kenya" },
              "regions": {
                "africa": { "name": "Africa", "countries": ["kenya"], "parent": "east-africa" },
                "east-africa": { "name": "East Africa", "countries": ["kenya"], "parent": "africa" }
              }
            }
            """;
        Assert.Contains("invalid parent", Assert.Throws<InvalidOperationException>(
            () => GenreResearchGeoCatalog.BuildFromJson(document)).Message);
        var unknown = document.Replace("[\"kenya\"]", "[\"unknown-country\"]")
            .Replace(", \"parent\": \"africa\"", "").Replace(", \"parent\": \"east-africa\"", "");
        Assert.Contains("invalid region", Assert.Throws<InvalidOperationException>(
            () => GenreResearchGeoCatalog.BuildFromJson(unknown)).Message);
    }

    [Fact]
    public void AnUnknownPlaceOrCountrySlugFailsCatalogLoad()
    {
        const string document = """
            {
              "version": "candidate",
              "source": { "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
              "counts": { "genres": 1, "styles": 0, "terms": 1, "aliases": 0, "regions": 10, "exclusions": 0, "ambiguous": 0, "parentEdges": 0, "multiParentTerms": 0 },
              "terms": [
                {
                  "id": "made-up",
                  "name": "Made Up",
                  "kind": "Genre",
                  "regions": [],
                  "aliases": [],
                  "parentIds": [],
                  "research": {
                    "status": "Verified",
                    "places": ["not-a-city"],
                    "memberCountries": ["brazil"]
                  }
                }
              ]
            }
            """;

        var error = Assert.Throws<InvalidOperationException>(() => ResearchedGenreCatalog.BuildFromJson(document));
        Assert.Contains("not-a-city", error.Message);
    }

    [Fact]
    public void APlaceThatIsAlsoACountryFailsGeoLoad()
    {
        const string document = """
            {
              "version": "candidate",
              "countries": { "brazil": "Brazil" },
              "places": { "brazil": { "name": "Brazil", "countries": [] } }
            }
            """;

        var error = Assert.Throws<InvalidOperationException>(() => GenreResearchGeoCatalog.BuildFromJson(document));
        Assert.Contains("both a place and a country", error.Message);
    }
}
