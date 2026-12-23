namespace DeezSpoTag.Services.Genre;

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The region, country and place vocabularies the researched catalog cites.
/// </summary>
/// <remarks>
/// A value is a country or a place, never both. The catalogs are generated with
/// the taxonomy and embedded so a later Location rule can reuse the same slugs
/// without parsing prose again.
/// </remarks>
public sealed class GenreResearchGeoCatalog
{
    private const string ResourceName = "DeezSpoTag.Services.Genre.Data.genre-research-geo.json";
    private const string LatinAmericaScope = "latin-america-and-caribbean";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<GenreResearchGeoCatalog> Instance = new(Load, isThreadSafe: true);
    private readonly IReadOnlyDictionary<string, string> _regionIds;
    private readonly IReadOnlyDictionary<string, string> _countryIds;
    private readonly ILookup<string, string> _regionsByCountry;
    private readonly Lazy<IReadOnlyList<GenreBrowseContinent>> _browseContinents;

    // A null region list denotes a shared tab rather than a continent.
    private static readonly (string Id, string[]? Regions)[] BrowseLayout =
    [
        ("north-america", ["northern-america", "central-america", "caribbean"]),
        (LatinAmericaScope, null),
        ("africa", ["north-africa", "west-africa", "central-africa", "east-africa", "southern-africa",
            "sub-saharan-africa", "horn-of-africa", "maghreb", "sahel", "indian-ocean-islands"]),
        (PersonalGenreRegions.Mena, null),
        ("europe", ["northern-europe", "eastern-europe", "southern-europe", "western-europe"]),
        ("asia", ["central-asia", "east-asia", "south-asia", "southeast-asia", "west-asia"]),
        ("oceania", ["australia-and-new-zealand", "melanesia", "micronesia", "polynesia"])
    ];

    private GenreResearchGeoCatalog(
        string version,
        IReadOnlyDictionary<string, string> countries,
        IReadOnlyDictionary<string, ResearchPlace> places,
        IReadOnlyDictionary<string, ResearchRegion> regions,
        IReadOnlyDictionary<string, ResearchCountry> countryDetails,
        IReadOnlyDictionary<string, string> regionAliases)
    {
        Version = version;
        Countries = countries;
        Places = places;
        Regions = regions;
        CountryDetails = countryDetails;
        _regionIds = new Dictionary<string, string>(regionAliases, StringComparer.OrdinalIgnoreCase);
        var countryIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in countries)
        {
            countryIds.Add(id, id);
            countryIds.TryAdd(name, id);
        }
        foreach (var (id, details) in countryDetails)
        {
            foreach (var alias in details.Aliases ?? [])
            {
                countryIds.TryAdd(alias, id);
            }
        }
        _countryIds = countryIds;
        // A country identifies its supranational groups, not every area within it.
        // Subnational regions require an explicit association.
        _regionsByCountry = regions.Where(region => !region.Value.Subnational)
            .SelectMany(region => region.Value.Countries
                .Select(country => (Country: country, Region: region.Key)))
            .ToLookup(pair => pair.Country, pair => pair.Region, StringComparer.OrdinalIgnoreCase);
        _browseContinents = new Lazy<IReadOnlyList<GenreBrowseContinent>>(BuildBrowseContinents);
    }

    public static GenreResearchGeoCatalog Current => Instance.Value;

    public string Version { get; }

    public IReadOnlyDictionary<string, string> Countries { get; }

    public IReadOnlyDictionary<string, ResearchPlace> Places { get; }

    public IReadOnlyDictionary<string, ResearchRegion> Regions { get; }

    public IReadOnlyDictionary<string, ResearchCountry> CountryDetails { get; }

    public IReadOnlyList<GenreBrowseContinent> BrowseContinents => _browseContinents.Value;

    public IEnumerable<(string Slug, string Name)> BrowseTabs => BrowseLayout.Select(tab => (tab.Id, tab.Id switch
    {
        LatinAmericaScope => PersonalGenreRegions.Find(PersonalGenreRegions.LatinAmericaCaribbean)!.Name,
        PersonalGenreRegions.Mena => PersonalGenreRegions.Find(PersonalGenreRegions.Mena)!.Name,
        _ => Regions[tab.Id].Name
    }));

    public string? BrowseTabForCountry(string countryId)
        => BrowseContinents.FirstOrDefault(continent => continent.CountryIds.Contains(countryId))?.Slug
            ?? (CountriesForRegion(LatinAmericaScope).Contains(countryId) ? LatinAmericaScope : null);

    private IReadOnlyList<GenreBrowseContinent> BuildBrowseContinents()
        => BrowseLayout.Where(entry => entry.Regions is not null).Select(continent =>
        {
            var region = Regions[continent.Id];
            var children = continent.Regions!.Select(id =>
                new GenreBrowseRegion(id, Regions[id].Name, Regions[id].Countries)).ToArray();
            return new GenreBrowseContinent(continent.Id, region.Name, region.Countries, children);
        }).ToArray();

    public IReadOnlyList<string> BrowseScopesFor(
        IReadOnlyList<string>? navigationRegions,
        IReadOnlyList<string>? associationRegions,
        IReadOnlyList<string> countryIds)
    {
        var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var navigation in navigationRegions ?? [])
        {
            scopes.Add(navigation switch
            {
                PersonalGenreRegions.LatinAmericaCaribbean => LatinAmericaScope,
                PersonalGenreRegions.OceaniaPacific => "oceania",
                _ => ResolveRegion(navigation)
            });
        }
        foreach (var id in associationRegions ?? [])
        {
            scopes.Add(ResolveRegion(id));
        }
        foreach (var country in countryIds)
        {
            scopes.UnionWith(_regionsByCountry[country]);
            if (country == "antarctica")
            {
                scopes.Add("antarctica");
            }
        }
        foreach (var id in scopes.ToArray())
        {
            var current = id;
            while (Regions.TryGetValue(current, out var region) && region.Parent is { } parent)
            {
                scopes.Add(parent);
                current = parent;
            }
        }
        foreach (var continent in BrowseLayout)
        {
            if (continent.Regions?.Any(scopes.Contains) == true)
            {
                scopes.Add(continent.Id);
            }
        }
        return scopes.Count == 0 ? [] : scopes.Where(id => id == PersonalGenreRegions.Mena || Regions.ContainsKey(id)).ToArray();
    }

    public string ResolveRegion(string value)
        => _regionIds.TryGetValue(value.Trim().Replace(' ', '-'), out var id) ? id : value;

    public string ResolveCountry(string value)
        => _countryIds.TryGetValue(value.Trim(), out var id) ? id : value;

    public IReadOnlyList<string> CountriesForRegion(string value)
        => Regions.TryGetValue(ResolveRegion(value), out var region) ? region.Countries : [];

    public IReadOnlyList<string> RegionsForCountry(string value)
        => _regionsByCountry[ResolveCountry(value)].ToArray();

    public bool IsCountry(string? slug) => slug is not null && Countries.ContainsKey(slug);

    public bool IsPlace(string? slug) => slug is not null && Places.ContainsKey(slug);

    public string CountryName(string slug)
        => Countries.TryGetValue(slug, out var name) ? name : slug;

    public string PlaceName(string slug)
        => Places.TryGetValue(slug, out var place) ? place.Name : slug;

    /// <summary>
    /// Validates a candidate geo document with the same checks as the embedded one.
    /// </summary>
    public static GenreResearchGeoCatalog BuildFromJson(string json)
    {
        var document = JsonSerializer.Deserialize<GeoDocument>(json, Options)
                       ?? throw new InvalidOperationException("The research geo document is empty.");
        return Build(document);
    }

    private static GenreResearchGeoCatalog Load()
    {
        using var stream = typeof(GenreResearchGeoCatalog).GetTypeInfo().Assembly
            .GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"The research geo resource '{ResourceName}' is missing from the assembly. "
                + "The build must embed DeezSpoTag.Services/Genre/Data/genre-research-geo.json.");
        }

        using var reader = new StreamReader(stream);
        var document = JsonSerializer.Deserialize<GeoDocument>(reader.ReadToEnd(), Options)
                       ?? throw new InvalidOperationException("The research geo resource is empty.");
        return Build(document);
    }

    private static GenreResearchGeoCatalog Build(GeoDocument document)
    {
        if (document.Countries is not { Count: > 0 })
        {
            throw new InvalidOperationException("Research geo is corrupt: it has no countries.");
        }

        var countries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (slug, name) in document.Countries)
        {
            RequireSlug(slug, "country");
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException($"Research geo is corrupt: country '{slug}' has no display name.");
            }

            countries[slug] = name.Trim();
        }

        var places = new Dictionary<string, ResearchPlace>(StringComparer.Ordinal);
        foreach (var (slug, place) in document.Places ?? new Dictionary<string, GeoPlace>())
        {
            RequireSlug(slug, "place");
            if (countries.ContainsKey(slug))
            {
                throw new InvalidOperationException(
                    $"Research geo is corrupt: '{slug}' is both a place and a country.");
            }

            if (place is null || string.IsNullOrWhiteSpace(place.Name))
            {
                throw new InvalidOperationException($"Research geo is corrupt: place '{slug}' has no display name.");
            }

            var owning = new List<string>();
            foreach (var country in place.Countries ?? [])
            {
                var countrySlug = country?.Trim() ?? string.Empty;
                if (countrySlug.Length == 0)
                {
                    continue;
                }

                if (!countries.ContainsKey(countrySlug))
                {
                    throw new InvalidOperationException(
                        $"Research geo is corrupt: place '{slug}' cites unknown country '{countrySlug}'.");
                }

                if (!owning.Contains(countrySlug))
                {
                    owning.Add(countrySlug);
                }
            }

            places[slug] = new ResearchPlace(place.Name.Trim(), owning);
        }

        var regions = document.Regions ?? [];
        var details = document.CountryDetails ?? [];
        var regionIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, region) in regions)
        {
            RequireSlug(id, "region");
            if (string.IsNullOrWhiteSpace(region.Name)
                || region.Countries.Distinct().Count() != region.Countries.Count
                || region.Countries.Any(country => !countries.ContainsKey(country))
                || region.Subnational && region.Countries.Count != 1)
            {
                throw new InvalidOperationException($"Research geo is corrupt: invalid region '{id}'.");
            }
            var ancestors = new HashSet<string>(StringComparer.Ordinal) { id };
            var child = region;
            while (child.Parent is { } parent)
            {
                if (!ancestors.Add(parent) || !regions.TryGetValue(parent, out var parentRegion)
                    || child.Countries.Except(parentRegion.Countries).Any())
                {
                    throw new InvalidOperationException($"Research geo is corrupt: invalid parent '{parent}' for '{id}'.");
                }
                child = parentRegion;
            }
            regionIds[id] = id;
            regionIds[region.Name.Replace(' ', '-')] = id;
        }
        foreach (var (alias, id) in document.RegionAliases ?? [])
        {
            if (!regions.ContainsKey(id) || regionIds.TryGetValue(alias, out var otherId) && otherId != id)
            {
                throw new InvalidOperationException($"Research geo is corrupt: invalid region alias '{alias}'.");
            }
            regionIds[alias] = id;
        }
        if (details.Keys.Except(countries.Keys).Any()
            || details.Values.Where(detail => !detail.Legacy).GroupBy(detail => detail.M49)
                .Any(group => group.Key is null || group.Count() != 1))
        {
            throw new InvalidOperationException("Research geo is corrupt: invalid country details.");
        }
        return new GenreResearchGeoCatalog(document.Version ?? string.Empty, countries, places,
            regions, details, regionIds);
    }

    private static void RequireSlug(string? slug, string kind)
    {
        if (string.IsNullOrWhiteSpace(slug)
            || slug != slug.Trim()
            || slug.Split('-').Any(part => part.Length == 0 || part.Any(ch => !char.IsAsciiLetterOrDigit(ch) || !char.IsLower(ch) && !char.IsDigit(ch))))
        {
            throw new InvalidOperationException($"Research geo is corrupt: {kind} slug '{slug}' is not a lowercase slug.");
        }
    }

    private sealed class GeoDocument
    {
        public string? Version { get; set; }

        public Dictionary<string, string>? Countries { get; set; }

        public Dictionary<string, GeoPlace>? Places { get; set; }

        public Dictionary<string, ResearchRegion>? Regions { get; set; }

        public Dictionary<string, ResearchCountry>? CountryDetails { get; set; }

        public Dictionary<string, string>? RegionAliases { get; set; }
    }

    private sealed class GeoPlace
    {
        public string? Name { get; set; }

        public List<string>? Countries { get; set; }
    }
}

/// <summary>A researched place and the countries the research links it to.</summary>
public sealed record ResearchPlace(string Name, IReadOnlyList<string> Countries);

public sealed record ResearchRegion(
    string Name, IReadOnlyList<string> Countries, string? Parent = null, bool Subnational = false);

public sealed record ResearchCountry(string? M49, string? Alpha2, string? Alpha3,
    IReadOnlyList<string>? Aliases, bool Legacy = false, bool Supplemental = false);

public sealed record GenreBrowseRegion(string Slug, string Name, IReadOnlyList<string> CountryIds);

public sealed record GenreBrowseContinent(
    string Slug, string Name, IReadOnlyList<string> CountryIds, IReadOnlyList<GenreBrowseRegion> Regions);
