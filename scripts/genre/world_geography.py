"""Build the Associations geography fields from the pinned UN M49 table."""

import csv
import json
***REMOVED***
import unicodedata
from pathlib import Path

SOURCE = "https://unstats.un.org/unsd/methodology/m49/overview/"
SNAPSHOT = Path(__file__).with_name("un-m49-2026-11-28.tsv")

# Keep IDs already used by the taxonomy, place links and saved edits.
COUNTRY_IDS = dict(zip(
    "BO CV BQ CI CD FK MD NL CG RU MF SX SJ TZ TR GB US VI VE".split(),
    ("bolivia cape-verde caribbean-netherlands cote-d-ivoire drc falkland-islands "
     "moldova netherlands republic-of-the-congo russia saint-martin sint-maarten "
     "svalbard-and-jan-mayen tanzania turkey united-kingdom united-states "
     "us-virgin-islands venezuela").split(),
    strict=True,
))
COUNTRY_NAMES = {
    "BN": "Brunei", "CV": "Cabo Verde", "HK": "Hong Kong", "IR": "Iran",
    "KP": "North Korea", "KR": "South Korea", "LA": "Laos", "MO": "Macao",
    "PS": "Palestine", "SY": "Syria", "TR": "Türkiye", "VN": "Vietnam",
}
COUNTRY_ALIASES = {"CV": {"Cape Verde"}, "TR": {"Turkey"}, "CI": {"Ivory Coast"}}
# The U.S. South is a subnational region, not a country group. Its qualifier is
# geographic only; no musical term gains it as an alias.
SOUTHERN_US_REGION = "southern-united-states"
SOUTHERN_US_ALIASES = {
    "southern": SOUTHERN_US_REGION, "us-south": SOUTHERN_US_REGION,
    "american-south": SOUTHERN_US_REGION, "southern-usa": SOUTHERN_US_REGION,
}
SOUTHERN_US_SOURCE = "https://www.census.gov/programs-surveys/popest/about/glossary/geo-terms.html"
SOUTHERN_US_STYLE_IDS = frozenset({
    "southern-rock", "southern-soul", "southern-gospel", "southern-hip-hop", "southern-rap",
})
REGION_NAMES = {
    "Northern Africa": "North Africa", "Eastern Africa": "East Africa",
    "Middle Africa": "Central Africa", "Western Africa": "West Africa",
    "Eastern Asia": "East Asia", "South-eastern Asia": "Southeast Asia",
    "Southern Asia": "South Asia", "Western Asia": "West Asia",
    "Latin America and the Caribbean": "Latin America and Caribbean",
}
REGION_ALIASES = dict(zip(
    ("african asian central-african central-american east-african east-asian eastern-european "
     "european latin-american north-african north-american northern-american northern-european "
     "south-american southern-african southern-european west-african western-asian western-european").split(),
    ("africa asia central-africa central-america east-africa east-asia eastern-europe "
     "europe latin-america-and-caribbean north-africa north-america northern-america northern-europe "
     "south-america southern-africa southern-europe west-africa west-asia western-europe").split(),
    strict=True,
))
# Explicit operational definitions for overlapping groupings. These do not
# replace any country's M49 assignment.
OVERLAYS = {
    "Maghreb": ("https://www.britannica.com/place/Maghrib", "DZ LY MR MA TN"),
    "Horn of Africa": ("https://www.britannica.com/place/Horn-of-Africa", "DJ ER ET SO"),
    "Sahel": ("https://www.un.org/africarenewal/sahel", "BF CM TD GM GN ML MR NE NG SN"),
    "Indian Ocean Islands": ("https://www.commissionoceanindien.org/", "KM MG MU RE SC"),
    "North America": ("https://www.britannica.com/place/North-America", None),
}
# Geography for compatibility entries is assigned directly by their location,
# not by treating a legacy country value as an alias for a different country.
LEGACY_REGIONS = {
    "england": ["europe", "northern-europe"],
    "scotland": ["europe", "northern-europe"],
    "wales": ["europe", "northern-europe"],
    "kosovo": ["europe", "southern-europe"],
    "somaliland": ["africa", "sub-saharan-africa", "east-africa", "horn-of-africa"],
}
LEGACY_NAMES = {
    "england": "England", "scotland": "Scotland", "wales": "Wales",
    "kosovo": "Kosovo", "somaliland": "Somaliland",
}


def slug(name):
    folded = unicodedata.normalize("NFKD", name.casefold()).encode("ascii", "ignore").decode()
    return re.sub(r"[^a-z0-9]+", "-", folded).strip("-")


def build_world_geography(existing_countries):
    countries = {**LEGACY_NAMES, **existing_countries}
    country_details = {}
    regions = {}
    alpha2 = {}
    aliases = {**REGION_ALIASES, **SOUTHERN_US_ALIASES}
    with SNAPSHOT.open(encoding="utf-8", newline="") as source:
        for row in csv.DictReader(source, delimiter="\t"):
            code = row["alpha2"]
            official = row["country"]
            key = COUNTRY_IDS.get(code, slug(official))
            name = COUNTRY_NAMES.get(code, countries.get(key, official))
            previous = countries.get(key, name)
            countries[key] = name
            alpha2[code] = key
            country_details[key] = {
                "m49": row["m49"], "alpha2": code, "alpha3": row["alpha3"],
                "aliases": sorted(({official, previous} | COUNTRY_ALIASES.get(code, set())) - {name}),
            }
            parent = None
            for official_region in filter(None, (row["region"], row["subregion"], row["intermediate"])):
                display = REGION_NAMES.get(official_region, official_region)
                region = slug(display)
                if region != slug(official_region):
                    aliases[slug(official_region)] = region
                record = regions.setdefault(region, {"name": display, "countries": []})
                if parent:
                    record["parent"] = parent
                record["countries"].append(key)
                parent = region

    # M49 lists Antarctica as an area, without a regional hierarchy.
    regions["antarctica"] = {"name": "Antarctica", "countries": []}
    for name, (source, codes) in OVERLAYS.items():
        members = ([alpha2[code] for code in codes.split()] if codes else [
            country for region in ("northern-america", "central-america", "caribbean")
            for country in regions[region]["countries"]
        ])
        regions[slug(name)] = {"name": name, "countries": members, "source": source}

    # A within-country region: it names part of the United States, so selecting
    # the country alone must never imply it.
    regions[SOUTHERN_US_REGION] = {
        "name": "Southern United States", "countries": [alpha2["US"]],
        "parent": "northern-america", "subnational": True, "source": SOUTHERN_US_SOURCE,
    }

    # Also retain geographic evidence outside the membership of the IOC itself.
    regions["indian-ocean-islands"]["countries"].append(alpha2["YT"])
    regions["indian-ocean-islands"]["additionalSource"] = "https://www.mayotte.gouv.fr/"

    # The M49 FAQ permits code 158 for statistical use although the area is
    # absent from the overview table. Metadata may refer to it directly.
    countries["taiwan"] = "Taiwan"
    country_details["taiwan"] = {
        "m49": "158", "alpha2": "TW", "alpha3": "TWN", "supplemental": True,
        "source": "https://unstats.un.org/unsd/methodology/m49/#qa",
    }
    for region in ("asia", "east-asia"):
        regions[region]["countries"].append("taiwan")

    for key, memberships in LEGACY_REGIONS.items():
        country_details[key] = {"legacy": True}
        for region in memberships:
            regions[region]["countries"].append(key)
    for key in countries.keys() - country_details.keys():
        country_details[key] = {"legacy": True}
    for record in regions.values():
        record["countries"] = sorted(set(record["countries"]))

    return {
        "geographySource": {"url": SOURCE, "asOf": "2026-11-28"},
        "countries": dict(sorted(countries.items())),
        "countryDetails": dict(sorted(country_details.items())),
        "regions": dict(sorted(regions.items())),
        "regionAliases": dict(sorted(aliases.items())),
    }


# Sourced country-level corrections for existing region-only terms.
# Broad and cross-border entries remain region-only.
COUNTRY_CORRECTIONS = {
    "alternative-idol": ["japan"],
    "cape-town-indie": ["south-africa"],
    "kenyan-alternative": ["kenya"],
    "kenyan-pop": ["kenya"],
    "kasi-rap": ["south-africa"],
    "kwela": ["south-africa"],
    "langarm": ["south-africa"],
    "nigerian-pop": ["nigeria"],
    "spaza": ["south-africa"],
    "tanzanian-pop": ["tanzania"],
    "township-bubblegum": ["south-africa"],
}


def normalize_term_geography(terms, geography):
    for term in terms:
        research = term.get("research")
        if not research:
            continue
        if "regionTokens" in research:
            research["regionTokens"] = list(dict.fromkeys(
                geography["regionAliases"].get(slug(value), slug(value))
                for value in research["regionTokens"]
            ))
            unknown = set(research["regionTokens"]) - geography["regions"].keys()
            if unknown:
                raise ValueError(f"{term['id']} cites unknown regions: {sorted(unknown)}")
            if term["id"] in SOUTHERN_US_STYLE_IDS:
                research["regionTokens"] = list(dict.fromkeys(
                    [*research["regionTokens"], SOUTHERN_US_REGION]))
        if not research.get("memberCountries") and term["id"] in COUNTRY_CORRECTIONS:
            research["memberCountries"] = COUNTRY_CORRECTIONS[term["id"]]
        # Fiji was shipped as a Place because the old country list omitted it.
        # Transfer only the confirmed country reference, retaining other places.
        if "fiji" in research.get("places", []):
            research["places"] = [value for value in research["places"] if value != "fiji"]
            research["memberCountries"] = list(dict.fromkeys([*research.get("memberCountries", []), "fiji"]))


if __name__ == "__main__":
    data = Path(__file__).resolve().parents[2] / "DeezSpoTag.Services/Genre/Data"
    geo_path = data / "genre-research-geo.json"
    taxonomy_path = data / "genre-intelligence-taxonomy.json"
    geo = json.loads(geo_path.read_text(encoding="utf-8"))
    taxonomy = json.loads(taxonomy_path.read_text(encoding="utf-8"))
    geo.update(build_world_geography(geo["countries"]))
    geo["places"].pop("fiji", None)
    normalize_term_geography(taxonomy["terms"], geo)
    geo["version"] = taxonomy["version"] = "researched-master-2026-11-28-v17"
    for path, document in ((geo_path, geo), (taxonomy_path, taxonomy)):
        path.write_text(json.dumps(document, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
