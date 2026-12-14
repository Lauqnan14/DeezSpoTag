#!/usr/bin/env python3
"""Apply the 2026-12-11 flagged-tag research batch (v170 updated workbook) to
the shipped researched catalog.

This is a delta import, not a regeneration: the regional merger
(merge_regional_taxonomy.py) rewrites the whole vocabulary and geo catalog
from a full regional workbook, so running it on this small delta workbook
would downgrade the catalog version and drop geo places the delta does not
mention. This script follows the same conventions instead (alias map
rebuild, counts, import diff, source manifest) while touching only the
researched identities named in the workbook:

* african          -> African Music, Style -> Genre (ID, regions and member
                      countries preserved; African/Africa/Afrique/Musique
                      Africaine recognised as aliases)
* latin            -> Latin Music (ID and Genre preserved; Latin kept as an
                      alias. Latino is deliberately NOT enabled as an
                      unrestricted alias until contextual recognition is
                      validated, per the research notes)
* christian-music  -> alias Christian, status Verified
* trap-dancehall   -> aliases Dancehall Trap, Trap-Dancehall
* urbano           -> parent latin; aliases Musica Urbana spellings
* slow-jam         -> new Style (parents rnb, soul; alias Slow Jams)
* african-dancehall-> new Style (parents dancehall, african; alias
                      African Dancehall Music)
* afro-dancehall   -> new Style (parents dancehall, african; aliases Afro
                      Dancehall, Afrodancehall), distinct from African
                      Dancehall; never constructed from co-occurring tags
* inspirational    -> renamed Inspirational Music (ID and Style under
                      contemporary-christian preserved) with NO unconditional
                      bare Inspirational alias: the bare label is also a mood
                      meaning, resolved by evidence context at runtime

Construction Research rows are candidates only and are never imported.
Faded/Party are mood vocabulary, not musical terms, and are handled by the
centralized mood vocabulary rather than this catalog.

Usage:
    python3 scripts/genre/apply_flagged_tag_research.py [workbook.xlsx]
"""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CATALOG = ROOT / "DeezSpoTag.Services/Genre/Data/genre-intelligence-taxonomy.json"
DEFAULT_WORKBOOK = ROOT / "DeezSpoTag_Flagged_Tag_Research_v170_2026-12-11_Updated_02.xlsx"
PREVIOUS_WORKBOOK_NAME = "DeezSpoTag_Flagged_Tag_Research_v170_2026-12-11_Updated.xlsx"
NEW_VERSION = "researched-master-2026-12-11-v19"

# Cleaned, source-free findings in the shipped catalog's style. The workbook
# evidence carries the sources; findings in the runtime catalog never do.
FINDINGS = {
    "christian-music": (
        "Christian Music is a faith-based Style distinct from Gospel and from "
        "Christian Pop, Rap and Rock; the broad tag is not synonymous with Gospel or CCM."
    ),
    "trap-dancehall": (
        "Jamaican fusion of dancehall vocal and riddim traditions with hip-hop "
        "trap production."
    ),
    "urbano": (
        "Latin American música urbana encompassing reggaeton, Latin rap/trap, "
        "dembow and related scenes, distinct from Anglophone urban music."
    ),
    "slow-jam": (
        "A relaxed, intimate R&B/soul song form, distinct from the Quiet Storm "
        "radio format."
    ),
    "african-dancehall": (
        "Dancehall localized within African scenes; a regional Style rather "
        "than a separate foundational Genre."
    ),
    "afro-dancehall": (
        "A narrower fusion of Jamaican dancehall with African musical idioms "
        "and languages, distinct from the broader African Dancehall Style."
    ),
    "inspirational": (
        "Christian-repertoire Style under Contemporary Christian. The bare "
        "label is also a mood meaning elsewhere and is resolved by evidence "
        "context, never by an unconditional alias."
    ),
}

# Region assignment for terms this batch creates.
NEW_TERM_GEO = {
    "slow-jam": ([], []),
    "african-dancehall": (["africa"], ["african", "west-african", "east-african"]),
    "afro-dancehall": (["africa"], ["african", "west-african"]),
}

# Expected final state per identity: (name, kind, parents, aliases to ensure).
EXPECTATIONS = {
    "african": ("African Music", "Genre", [], ["African", "Africa", "Afrique", "Musique Africaine"]),
    "latin": ("Latin Music", "Genre", [], ["Latin"]),
    "christian-music": ("Christian Music", "Style", ["religious"], ["Christian"]),
    "trap-dancehall": ("Trap Dancehall", "Style", ["dancehall", "hip-hop"], ["Dancehall Trap", "Trap-Dancehall"]),
    "urbano": ("Urbano", "Style", ["latin"], ["Música Urbana", "Musica Urbana", "Urbano Latino", "Latin Urban"]),
    "slow-jam": ("Slow Jam", "Style", ["rnb", "soul"], ["Slow Jams"]),
    "african-dancehall": ("African Dancehall", "Style", ["dancehall", "african"], ["African Dancehall Music"]),
    "afro-dancehall": ("Afro-Dancehall", "Style", ["dancehall", "african"], ["Afro Dancehall", "Afrodancehall"]),
    "inspirational": ("Inspirational Music", "Style", ["contemporary-christian"], []),
}


def normalize(value: str) -> str:
    return "".join(ch.lower() for ch in str(value or "") if ch.isalnum())


def workbook_rows(path: Path) -> dict[str, dict]:
    import openpyxl

    workbook = openpyxl.load_workbook(path, read_only=True, data_only=True)
    rows: dict[str, dict] = {}
    for sheet in ("Global Core Taxonomy", "Africa Core Taxonomy", "Latin America Core Taxonomy"):
        worksheet = workbook[sheet]
        all_rows = worksheet.iter_rows(values_only=True)
        header = [str(cell or "").strip() for cell in next(all_rows)]
        for raw in all_rows:
            if raw is None or all(cell is None for cell in raw):
                continue
            row = {header[i]: raw[i] if i < len(raw) else None for i in range(len(header))}
            term_id = str(row.get("ID") or "").strip()
            if term_id in EXPECTATIONS:
                rows[term_id] = row
    workbook.close()
    return rows


def verify_workbook(rows: dict[str, dict]) -> None:
    missing = set(EXPECTATIONS) - set(rows)
    if missing:
        raise SystemExit(f"Workbook is missing expected identities: {sorted(missing)}")
    for term_id, (name, kind, parents, aliases) in EXPECTATIONS.items():
        row = rows[term_id]
        if normalize(row.get("Name")) != normalize(name):
            raise SystemExit(f"{term_id}: workbook name {row.get('Name')!r} != expected {name!r}")
        if str(row.get("Runtime Kind") or "").strip() != kind:
            raise SystemExit(f"{term_id}: workbook kind {row.get('Runtime Kind')!r} != expected {kind!r}")
        workbook_parents = [
            str(row.get(f"Parent ID {i}") or "").strip()
            for i in range(1, 6)
            if str(row.get(f"Parent ID {i}") or "").strip()
        ]
        if workbook_parents != parents:
            raise SystemExit(f"{term_id}: workbook parents {workbook_parents} != expected {parents}")
        workbook_aliases = [
            str(row.get(f"Alias {i}") or "").strip()
            for i in range(1, 5)
            if str(row.get(f"Alias {i}") or "").strip()
        ]
        for alias in aliases:
            if alias not in workbook_aliases:
                raise SystemExit(f"{term_id}: expected alias {alias!r} not in workbook {workbook_aliases}")
        if term_id == "inspirational" and any(
            normalize(alias) == "inspirational" for alias in workbook_aliases
        ):
            raise SystemExit("inspirational: workbook must not carry a bare Inspirational alias")


def main() -> int:
    workbook_path = Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_WORKBOOK
    workbook_hash = hashlib.sha256(workbook_path.read_bytes()).hexdigest()
    rows = workbook_rows(workbook_path)
    verify_workbook(rows)

    catalog = json.loads(CATALOG.read_text(encoding="utf-8"))
    previous_version = catalog.get("version")
    previous_counts = dict(catalog.get("counts") or {})
    by_id = {term["id"]: term for term in catalog["terms"]}

    added = 0
    kind_changes = 0
    changed: list[str] = []
    for term_id, (name, kind, parents, aliases) in EXPECTATIONS.items():
        existing = by_id.get(term_id)
        if existing is None:
            regions, region_tokens = NEW_TERM_GEO.get(term_id, ([], []))
            research = {
                "status": "Verified",
                "era": None,
                "regionTokens": list(region_tokens),
                "researchedKind": kind,
                "finding": FINDINGS[term_id],
                "labels": [],
                "places": [],
            }
            deduped_aliases: list[str] = []
            seen_alias_keys: set[str] = set()
            for alias in aliases:
                if normalize(alias) not in seen_alias_keys:
                    seen_alias_keys.add(normalize(alias))
                    deduped_aliases.append(alias)
            term = {
                "id": term_id,
                "name": name,
                "kind": kind,
                "regions": regions,
                "aliases": deduped_aliases,
                "parentIds": list(parents),
                "research": research,
            }
            catalog["terms"].append(term)
            by_id[term_id] = term
            added += 1
            changed.append(term_id)
            continue

        before = json.dumps(existing, ensure_ascii=False, sort_keys=True)
        if existing.get("kind") != kind:
            kind_changes += 1
        existing["name"] = name
        existing["kind"] = kind
        existing["parentIds"] = list(parents)
        merged_aliases: list[str] = []
        seen_alias_keys: set[str] = set()
        for alias in list(existing.get("aliases") or []) + list(aliases):
            if normalize(alias) == normalize(name):
                continue
            # The loader rejects two aliases sharing a lookup key (e.g. Afro
            # Dancehall and Afrodancehall); the first spelling wins and the
            # shared key still resolves to this term.
            if normalize(alias) in seen_alias_keys:
                continue
            seen_alias_keys.add(normalize(alias))
            if alias not in merged_aliases:
                merged_aliases.append(alias)
        existing["aliases"] = merged_aliases
        if term_id in FINDINGS:
            research = existing.setdefault("research", {})
            research["finding"] = FINDINGS[term_id]
        if term_id == "christian-music":
            existing.setdefault("research", {})["status"] = "Verified"
        if term_id == "urbano" and "research" not in existing:
            existing["research"] = {
                "status": "Verified",
                "era": None,
                "regionTokens": ["latin-america-and-caribbean"],
                "researchedKind": "Style",
                "finding": FINDINGS[term_id],
                "labels": [],
                "places": [],
            }
        if json.dumps(existing, ensure_ascii=False, sort_keys=True) != before:
            changed.append(term_id)

    terms = sorted(catalog["terms"], key=lambda term: term["id"])
    names: dict[str, set[str]] = {}
    for term in terms:
        names.setdefault(normalize(term["name"]), set()).add(term["id"])

    # Delta-only alias map update: the shipped map was built by the full
    # generation process with additional shadow rules, so entries for terms
    # this batch does not touch are preserved exactly. Entries for changed
    # terms are rebuilt from their new alias lists.
    alias_map = dict(catalog.get("aliases") or {})
    changed_ids = {term_id for term_id in changed}
    alias_map = {
        key: entry for key, entry in alias_map.items()
        if entry.get("target") not in changed_ids
    }
    canonical_keys = set(names) | {normalize(term["id"]) for term in terms}
    for term in terms:
        if term["id"] not in changed_ids:
            continue
        for alias in term.get("aliases") or []:
            key = normalize(alias)
            if not key or key in canonical_keys:
                continue
            owner = alias_map.get(key)
            if owner is not None and owner["target"] != term["id"]:
                raise SystemExit(f"Alias {alias!r} would point at two terms: {owner['target']} and {term['id']}")
            alias_map[key] = {"value": alias, "target": term["id"]}
    alias_map = dict(sorted(alias_map.items()))

    genres = sum(1 for term in terms if term.get("kind") == "Genre")
    styles = sum(1 for term in terms if term.get("kind") == "Style")
    parent_edges = sum(len(term.get("parentIds") or []) for term in terms)
    multi_parent = sum(1 for term in terms if len(term.get("parentIds") or []) > 1)

    catalog["version"] = NEW_VERSION
    inputs = catalog["source"].setdefault("inputs", [])
    inputs[:] = [
        entry for entry in inputs
        if entry.get("file") not in (workbook_path.name, PREVIOUS_WORKBOOK_NAME)
    ]
    inputs.append({
        "role": "research-vocabulary",
        "file": workbook_path.name,
        "sha256": workbook_hash,
    })
    note = catalog["source"].get("note", "")
    if "2026-12-11 flagged-tag research batch" not in note:
        note += (
        " 2026-12-11 flagged-tag research batch: African renamed African Music and "
        "reclassified Style to Genre (ID, regions and member countries preserved); "
        "Latin renamed Latin Music; Christian alias for Christian Music; Dancehall "
        "Trap/Trap-Dancehall aliases; Urbano parented to Latin with Musica Urbana "
        "aliases; Slow Jam and African Dancehall added as Styles. Latino is not an "
        "enabled alias pending contextual validation. Construction Research is not imported."
    )
    if "Afro-Dancehall added" not in note:
        note += (
            " Updated-02 additions: Afro-Dancehall added as a distinct Style "
            "under Dancehall and African Music; African Dancehall gained the "
            "African Music parent and the African Dancehall Music alias; "
            "Inspirational renamed Inspirational Music under Contemporary "
            "Christian with no unconditional bare alias (mood meaning resolved "
            "contextually)."
        )
    catalog["source"]["note"] = note
    catalog["counts"] = {
        "genres": genres,
        "styles": styles,
        "terms": len(terms),
        "aliases": len(alias_map),
        "regions": previous_counts.get("regions", 10),
        # The shipped counts.exclusions is the post-resolution published count
        # (the loader validates against it), not the raw dictionary length.
        # This batch does not touch exclusions, so preserve it exactly.
        "exclusions": previous_counts.get("exclusions", len(catalog.get("exclusions") or {})),
        "ambiguous": len(catalog.get("ambiguous") or {}),
        "parentEdges": parent_edges,
        "multiParentTerms": multi_parent,
    }
    terms_changed = len(changed) - added
    catalog["importDiff"] = {
        "previousVersion": previous_version,
        "termsAdded": added,
        "termsRemoved": 0,
        "termsChanged": terms_changed,
        "genresAdded": genres - previous_counts.get("genres", 0),
        "stylesAdded": styles - previous_counts.get("styles", 0),
        "parentEdgesAdded": parent_edges - previous_counts.get("parentEdges", 0),
        "parentEdgesRemoved": 0,
        "multiParentTermsAdded": multi_parent - previous_counts.get("multiParentTerms", 0),
        "aliasesAdded": len(alias_map) - previous_counts.get("aliases", 0),
        "aliasesRemoved": 0,
        "kindChanges": kind_changes,
        "idChanges": 0,
        "regionChanges": 0,
        "geoMigrations": 0,
        "excludedRows": 0,
        "unchangedBecauseAbsent": len(terms) - added - terms_changed,
    }
    catalog["aliases"] = alias_map
    catalog["terms"] = terms
    CATALOG.write_text(json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")

    print(json.dumps({
        "version": NEW_VERSION,
        "previousVersion": previous_version,
        "changedOrAdded": changed,
        "counts": catalog["counts"],
        "importDiff": catalog["importDiff"],
        "workbookSha256": workbook_hash,
    }, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
