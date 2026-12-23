"""Southern United States is a subnational region, not a country group."""

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))

import world_geography as wg

CENSUS_SOURCE = "https://www.census.gov/programs-surveys/popest/about/glossary/geo-terms.html"
SOUTHERN_STYLE_IDS = (
    "southern-rock", "southern-soul", "southern-gospel", "southern-hip-hop", "southern-rap",
)


class SouthernUnitedStatesTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.geography = wg.build_world_geography({})

    def test_generated_region_is_subnational_with_census_source(self):
        region = self.geography["regions"]["southern-united-states"]
        self.assertEqual("Southern United States", region["name"])
        self.assertEqual(["united-states"], region["countries"])
        self.assertEqual("northern-america", region["parent"])
        self.assertIs(True, region["subnational"])
        self.assertEqual(CENSUS_SOURCE, region["source"])

    def test_southern_qualifier_aliases_resolve_to_the_region(self):
        for alias in ("southern", "us-south", "american-south", "southern-usa"):
            self.assertEqual(
                "southern-united-states",
                self.geography["regionAliases"][alias],
                alias,
            )

    def test_only_researched_us_southern_styles_gain_the_region(self):
        tokens = ["northern-america", "north-america"]
        terms = [
            {"id": style_id, "research": {"regionTokens": list(tokens)}}
            for style_id in SOUTHERN_STYLE_IDS
        ] + [
            {"id": "southern-african", "research": {"regionTokens": ["africa"]}},
            {"id": "southern-brazilian-music",
             "research": {"regionTokens": ["south-america"]}},
            {"id": "southern-metal", "research": {}},
            {"id": "probe", "research": {"regionTokens": ["Southern"]}},
        ]

        wg.normalize_term_geography(terms, self.geography)
        wg.normalize_term_geography(terms, self.geography)  # idempotent

        by_id = {term["id"]: term for term in terms}
        for style_id in SOUTHERN_STYLE_IDS:
            self.assertEqual(
                [*tokens, "southern-united-states"],
                by_id[style_id]["research"]["regionTokens"],
                style_id,
            )
        self.assertEqual(["africa"], by_id["southern-african"]["research"]["regionTokens"])
        self.assertEqual(
            ["south-america"], by_id["southern-brazilian-music"]["research"]["regionTokens"])
        self.assertNotIn("regionTokens", by_id["southern-metal"]["research"])
        self.assertEqual(
            ["southern-united-states"], by_id["probe"]["research"]["regionTokens"])


if __name__ == "__main__":
    unittest.main()
