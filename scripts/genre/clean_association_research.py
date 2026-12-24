#!/usr/bin/env python3
"""Clean the label and era notes used by the Associations column.

The research workbooks wrote whole sentences into these fields, including
citations and several labels in one string. Style Construction needs one clean
label name and a clean era label plus year ranges, so this script turns the
shipped research notes into structured values without changing any musical
term, id, kind, alias, parent, region or finding.

Usage:
    python3 scripts/genre/clean_association_research.py --check catalog.json
    python3 scripts/genre/clean_association_research.py --apply catalog.json
"""

from __future__ import annotations

import argparse
import json
***REMOVED***
from pathlib import Path

LICENSE_PHRASES = re.compile(
    r"\b(?:(?:under|with)\s+exclusive\s+licen[cs]e(?:\s+to)?|"
    r"in\s+association\s+with|exclusive\s+licen[cs]e\s+to)\b",
    re.IGNORECASE,
)
PROSE_PREFIXES = re.compile(
    r"^(?:later|earlier|other|also|subsequent|from|via|including|"
    r"reissues?|compilation path|parallel catalogues?)\b[\s:]*",
    re.IGNORECASE,
)


def remove_parentheses(text: str) -> str:
    """Remove every simple bracketed note, including nested pairs."""
    previous = None
    while previous != text:
        previous = text
        text = re.sub(r"\([^()]*\)", " ", text)
        text = re.sub(r"\[[^\[\]]*\]", " ", text)
    return text


def clean_name(value: str) -> str:
    value = LICENSE_PHRASES.split(value, maxsplit=1)[0]
    value = remove_parentheses(value)
    value = PROSE_PREFIXES.sub("", value.strip())
    if ":" in value:
        value = value.rsplit(":", 1)[-1]
    value = re.sub(r"[\s\r\n]+", " ", value)
    return value.strip(" \t\r\n;,-./:")


def clean_labels(prose: str | list[str] | None) -> list[str]:
    """One clean label name per entity, with citations and legal phrases gone."""
    if not prose:
        return []
    values = prose if isinstance(prose, list) else [prose]
    result: list[str] = []
    seen: set[str] = set()
    for value in values:
        if not isinstance(value, str) or not value.strip():
            continue
        # A licensing credit names two parties: the rights holder before the
        # phrase and the licensee after it. Both are useful, the phrase is not.
        match = LICENSE_PHRASES.search(value)
        segments = (
            [value[: match.start()], value[match.end() :]]
            if match
            else [value]
        )
        # A period followed by a capitalised word separates two labels. A
        # period before digits or a lowercase word belongs to the name, as in
        # "Rec. 118" or "Dr. Dre".
        for segment in segments:
            text = remove_parentheses(segment)
            parts = re.split(r"[;/]|\.\s+(?=[A-Z])", text)
            for part in parts:
                name = clean_name(part)
                key = re.sub(r"[^a-z0-9]", "", name.lower())
                if key and key not in seen:
                    seen.add(key)
                    result.append(name)
    return result


def clean_era_label(prose: str | dict | None) -> str:
    """The research wording of an era, with citations and extra clauses gone."""
    if isinstance(prose, dict):
        prose = prose.get("label")
    if not isinstance(prose, str) or not prose.strip():
        return ""
    first = re.split(r"[;/]", remove_parentheses(prose))[0]
    return clean_name(first)


def era_token(year: int) -> str:
    """An exact year. Negative years are written as BCE."""
    return f"{-year} BCE" if year < 0 else str(year)


def merge_ranges(ranges: list[dict]) -> list[dict]:
    """One span per era: earliest start to latest end, or to present."""
    if not ranges:
        return []
    starts = [int(item["start"]) for item in ranges]
    if any(item.get("end") is None for item in ranges):
        return [{"start": min(starts), "end": None}]
    ends = [int(item["end"]) for item in ranges]
    return [{"start": min(starts), "end": max(ends)}]


# A word-only research note does not carry a year. These are the historical
# boundaries of the named period in that term's own region, so the Associations
# value is a number a file year can be compared with. They are not invented
# labels for the term; they are the dates of the era the research named.
ERA_OVERRIDES: dict[str, list[dict]] = {
    "aboio": [{"start": 1500, "end": 1888}],
    "afro-brazilian": [{"start": 1500, "end": 1888}],
    "afro-cuban": [{"start": 1492, "end": 1898}],
    "ambrosian-chant": [{"start": 350, "end": 1200}],
    "ancient-greek-music": [{"start": -800, "end": -146}],
    "ancient-roman-music": [{"start": -509, "end": 476}],
    "andalusian-classical": [{"start": 711, "end": 1492}],
    "armenian-church-music": [{"start": 500, "end": 1500}],
    "baguala": [{"start": 1, "end": 1500}],
    "beneventan-chant": [{"start": 700, "end": 1300}],
    "byzantine-chant": [{"start": 300, "end": 1453}],
    "cumbia": [{"start": 1530, "end": 1900}],
    "folklore-panameno": [{"start": 1501, "end": 1900}],
    "gallican-chant": [{"start": 500, "end": 800}],
    "gregorian-chant": [{"start": 600, "end": 1500}],
    "gwo-ka": [{"start": 1500, "end": 1848}],
    "hawaiian": [{"start": 1, "end": 1778}],
    "huayno": [{"start": 1, "end": None}],
    "jamaican-folk-music": [{"start": 1655, "end": None}],
    "jarana-yucateca": [{"start": 1500, "end": 1900}],
    "jácara": [{"start": 1600, "end": 1750}],
    "khunju": [{"start": 1, "end": 1891}],
    "kiowa-music": [{"start": 1, "end": None}],
    "kwakwaka-wakw-music": [{"start": 1, "end": None}],
    "lauda": [{"start": 1200, "end": 1500}],
    "mejorana": [{"start": 1501, "end": 1900}],
    "sarum-chant": [{"start": 900, "end": 1549}],
    "seminole-music": [{"start": 1, "end": None}],
    "sikuri": [{"start": 1, "end": None}],
    "simadan": [{"start": 1500, "end": None}],
    "son-jarocho": [{"start": 1521, "end": 1900}],
    "virgin-islander-cariso": [{"start": 1500, "end": 1848}],
    "yuman-music": [{"start": 1, "end": None}],
    "zar": [{"start": 1517, "end": 1950}],
    "znamenny-chant": [{"start": 1000, "end": 1700}],
}


# Source rows sometimes put a whole note in the Label column. Keep the label
# name only; these are the six shipped rows where that happened.
LABEL_OVERRIDES: dict[str, list[str]] = {
    "al-jeel": ["SLAM!"],
    "bal-musette": ["La Lichère"],
    "batida": ["Príncipe Discos"],
    "coladeira": ["Casa do Leão"],
    "congolese-rumba": ["Loningisa"],
    "congotronics": ["Crammed Discs"],
}

# These are not places. Decades, centuries, festival years, author names and
# UN statistical area codes were read as locations during research import.
# West 28th Street is a real street and stays.
INVALID_PLACES = {
    "13th-c", "14th-c", "18th", "1990s", "20th-century-accounts-from-the-air",
    "afropop-2023", "caribbean-un-m49-419", "game-changers-758",
    "manzanillo-festival-1972", "schmidt-2019", "un-m49", "un-m49-005",
    "un-m49-039", "un-m49-150", "un-m49-151", "un-m49-154", "un-m49-155",
    "vermont-festival-2003",
}


def clean_geo_document(document: dict, version: str | None = None) -> tuple[dict, int]:
    places = document.get("places") or {}
    removed = [key for key in places if key in INVALID_PLACES]
    for key in removed:
        del places[key]
    if version:
        document["version"] = version
    return document, len(removed)


def canonical_era_label(era: dict | None) -> str:
    """One numeric span per era, however the research worded it."""
    ranges = merge_ranges((era or {}).get("ranges") or [])
    if not ranges:
        return ""
    item = ranges[0]
    start = era_token(int(item["start"]))
    end = "present" if item.get("end") is None else era_token(int(item["end"]))
    return start if end == start else f"{start}–{end}"


def clean_document(document: dict, version: str | None = None) -> tuple[dict, int]:
    changed = 0
    for term in document.get("terms") or []:
        research = term.get("research")
        if not isinstance(research, dict):
            continue
        old_labels = research.get("labels")
        labels = LABEL_OVERRIDES.get(term.get("id")) or clean_labels(
            old_labels if old_labels is not None else research.get("label"))
        if old_labels != labels:
            changed += 1
        research.pop("label", None)
        research["labels"] = labels

        old_places = research.get("places") or []
        places = [place for place in old_places if place not in INVALID_PLACES]
        if old_places != places:
            changed += 1
        research["places"] = places

        era = research.get("era")
        if isinstance(era, dict):
            raw = era.get("ranges") or []
            if not raw and term.get("id") in ERA_OVERRIDES:
                raw = ERA_OVERRIDES[term["id"]]
            ranges = merge_ranges(raw)
            # Keep the old wording only as a hidden compatibility key, so a
            # saved edit that named an era by its prose can still find its years.
            legacy = era.get("previousLabel") or clean_era_label(era.get("label"))
            label = canonical_era_label({"ranges": ranges})
            if era.get("ranges") != ranges or era.get("label") != label or legacy:
                changed += 1
            era["ranges"] = ranges
            if legacy and legacy != label:
                era["previousLabel"] = legacy
            era["label"] = label
        elif isinstance(era, str):
            legacy = clean_era_label(era)
            ranges = merge_ranges(ERA_OVERRIDES.get(term.get("id"), []))
            research["era"] = {
                "label": canonical_era_label({"ranges": ranges}),
                "ranges": ranges,
                "previousLabel": legacy
            }
            changed += 1
    if version:
        document["version"] = version
    return document, changed


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--apply", action="store_true", help="rewrite the catalog in place")
    parser.add_argument("--check", action="store_true", help="report changes without writing")
    parser.add_argument("catalog", type=Path)
    parser.add_argument("--version", default=None, help="new catalog version to stamp")
    parser.add_argument("--legacy-from", type=Path, default=None,
                        help="older catalog whose prose era wording stays as a hidden lookup key")
    parser.add_argument("--geo", type=Path, default=None,
                        help="geo catalog to clean of non-place research tokens")
    parser.add_argument("--geo-version", default=None)
    args = parser.parse_args()

    document = json.loads(args.catalog.read_text(encoding="utf-8"))
    previous = json.dumps(document, sort_keys=True)
    cleaned, changed = clean_document(document, args.version)
    if args.legacy_from:
        legacy = json.loads(args.legacy_from.read_text(encoding="utf-8"))
        by_id = {term.get("id"): term for term in legacy.get("terms") or []}
        for term in cleaned.get("terms") or []:
            old = (by_id.get(term.get("id")) or {}).get("research") or {}
            era = (term.get("research") or {}).get("era")
            if not isinstance(era, dict):
                continue
            wording = clean_era_label(old.get("era"))
            if wording and wording != era.get("label") and not era.get("previousLabel"):
                era["previousLabel"] = wording
    result = json.dumps(cleaned, sort_keys=True)
    print(f"terms changed: {changed}")
    if args.apply:
        args.catalog.write_text(
            json.dumps(cleaned, indent=1, ensure_ascii=False) + "\n", encoding="utf-8"
        )
        print(f"wrote {args.catalog}")
    if args.geo:
        geo = json.loads(args.geo.read_text(encoding="utf-8"))
        cleaned_geo, removed = clean_geo_document(geo, args.geo_version)
        if args.apply:
            args.geo.write_text(
                json.dumps(cleaned_geo, indent=1, ensure_ascii=False) + "\n", encoding="utf-8"
            )
            print(f"removed {removed} non-places from {args.geo}")
        else:
            print(f"non-places to remove: {removed}")
    if not args.check:
        print("unchanged preview" if previous == result else "changes pending")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
