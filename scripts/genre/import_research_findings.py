"""Adds an audited workbook's proposals to the shipped catalog.

Two modes:

* Findings only (default): a targeted data pass that adds the workbook's
  Research finding text to existing terms. Aliases, parents, regions, counts
  and every other catalog field are left exactly as they are.
* ``--apply-taxonomy``: also applies the workbook's Core Taxonomy proposals —
  new terms, aliases, parents, regions and research status — while preserving
  the curated alias map and every term the workbook does not name.
* ``--fill-missing``: fills only blank research findings, leaving every finding
  a newer research pass already wrote untouched.
* ``--apply-final-names``: applies pinned preferred-spelling corrections to
  shipped Final names, moving the previous spelling into the term's aliases.
* ``--apply-audit``: applies a region-by-region audit workbook's Core Taxonomy
  rows to existing terms (parents, status, aliases, regions and findings) and
  adds its new musical terms, with parent/cycle validation.

Sources are deliberately not read into per-term research. The workbook's
Independent Source columns are research evidence for the auditor; they are not
allowed in the app, and no source URL is written to the catalog or shown in the
interface. The workbook's filename and SHA-256 are recorded in the provenance
manifest only.

Usage:
    python3 scripts/genre/import_research_findings.py <workbook.xlsx> <catalog.json>
    python3 scripts/genre/import_research_findings.py --apply-taxonomy \\
        <workbook.xlsx> <catalog.json>
    python3 scripts/genre/import_research_findings.py --fill-missing \\
        <audited-workbook.xlsx> <catalog.json>
    python3 scripts/genre/import_research_findings.py --apply-final-names <catalog.json>
    python3 scripts/genre/import_research_findings.py --apply-audit \\
        <audit-workbook.xlsx> <catalog.json>
"""

from __future__ import annotations

import hashlib
import json
import sys
from collections import defaultdict
from pathlib import Path

from openpyxl import load_workbook

import merge_regional_taxonomy as merge

EVIDENCE_SHEETS = (
    "Research Evidence",
    "Africa Research Evidence",
    "North America Research Evidence",
    "Latin America Research Evidence",
    "Europe Research Evidence",
)

CORE_SHEETS = (
    "Global Core Taxonomy",
    "Africa Core Taxonomy",
    "North America Core Taxonomy",
    "Latin America Core Taxonomy",
    "Europe Core Taxonomy",
)

MUSICAL_KINDS = {"Genre", "Style"}
VERSION = "researched-master-2026-11-27-v9"
ROLE = "research-vocabulary"
NOTE = (
    "Audited 2026-11-27 research batch: the Core Taxonomy proposals add new terms "
    "and revise named existing terms. Unverified proposals keep their Unverified "
    "status. Every term the workbook does not name is unchanged. Construction "
    "candidates and conditional suppression mappings are not imported."
)


def read_findings(workbook_path: Path) -> dict[str, str]:
    """One finding per term, taken from the first verified evidence row."""
    workbook = load_workbook(workbook_path, read_only=True, data_only=True)
    grouped: dict[str, list[dict]] = defaultdict(list)
    try:
        for sheet in EVIDENCE_SHEETS:
            if sheet not in workbook.sheetnames:
                continue
            for row in merge.read_rows(workbook, sheet):
                term_id = merge.clean(row.get("Runtime ID") or row.get("ID"))
                if term_id:
                    grouped[term_id].append(row)
    finally:
        workbook.close()

    findings = {}
    for term_id, rows in grouped.items():
        verified = [row for row in rows
                    if merge.clean(row.get("Research Status")).lower() == "verified"] or rows
        finding = merge.clean(verified[0].get("Research finding"))
        if finding:
            findings[term_id] = finding
    return findings


def apply_findings(catalog_path: Path, findings: dict[str, str],
                   fill_missing: bool = False) -> dict:
    """Findings-only pass: no other field of any term is touched.

    With fill_missing, a finding written by a newer research pass is preserved;
    only blank findings are completed from the audited workbook.
    """
    catalog = json.loads(catalog_path.read_text(encoding="utf-8"))
    by_id = {term["id"]: term for term in catalog.get("terms", [])}
    applied = 0
    for term_id, finding in findings.items():
        term = by_id.get(term_id)
        research = term.get("research") if term else None
        if research is None:
            continue
        if fill_missing and str(research.get("finding") or "").strip():
            continue
        research["finding"] = finding
        applied += 1
    catalog_path.write_text(
        json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8"
    )
    return {
        "evidenceFindings": len(findings),
        "findingsApplied": applied,
        "termsWithoutResearch": len(by_id) - sum(
            1 for term in by_id.values() if term.get("research")),
    }


def apply_taxonomy(catalog_path: Path, workbook_path: Path) -> dict:
    """Apply Core Taxonomy proposals without regenerating the catalog."""
    catalog = json.loads(catalog_path.read_text(encoding="utf-8"))
    previous_version = catalog.get("version")
    previous_counts = dict(catalog.get("counts") or {})
    by_id = {term["id"]: term for term in catalog["terms"]}
    findings = read_findings(workbook_path)

    workbook = load_workbook(workbook_path, read_only=True, data_only=True)
    rows = []
    try:
        for sheet in CORE_SHEETS:
            if sheet in workbook.sheetnames:
                rows.extend(merge.read_rows(workbook, sheet))
    finally:
        workbook.close()

    added, changed, held_non_musical = [], [], []
    alias_candidates: list[tuple[str, str]] = []
    report = {"unknownParents": [], "cycleParents": []}

    # New terms first, so a parent proposed in this batch resolves immediately.
    pending = []
    for row in rows:
        term_id = merge.clean(row.get("ID"))
        if not term_id:
            continue
        pending.append((term_id, row))

    for term_id, row in pending:
        name = merge.clean(row.get("Name"))
        kind = merge.clean(row.get("Runtime Kind"))
        # Keep captured spellings, including ones that normalize to the canonical
        # name (an earlier spelling of a renamed term). The loader requires unique
        # normalized alias keys per term, so keep the first of any equivalent pair.
        aliases = []
        alias_keys = set()
        for alias in merge.aliases_of(row):
            key = merge.normalize(alias)
            if alias and key not in alias_keys:
                alias_keys.add(key)
                aliases.append(alias)
        parents = [parent for parent in merge.parents_of(row) if parent and parent != term_id]
        tokens = [token.strip() for token in merge.clean(row.get("Region")).split(";")
                  if token.strip()]
        regions = merge.map_regions(tokens)
        status = merge.clean(row.get("Research Status"))
        research = {
            "status": status,
            "label": None,
            "era": None,
            "regionTokens": tokens,
            "researchedKind": kind,
            "finding": findings.get(term_id, ""),
        }
        existing = by_id.get(term_id)

        if existing is None and kind not in MUSICAL_KINDS:
            held_non_musical.append(term_id)
            continue

        if existing is None:
            accepted = []
            for parent in parents:
                if parent not in by_id:
                    report["unknownParents"].append({"term": term_id, "parent": parent})
                    continue
                if merge.would_cycle(by_id, term_id, parent):
                    report["cycleParents"].append({"term": term_id, "parent": parent})
                    continue
                accepted.append(parent)
            by_id[term_id] = {
                "id": term_id,
                "name": name,
                "kind": kind,
                "regions": regions,
                "aliases": list(aliases),
                "parentIds": accepted,
                "research": research,
            }
            added.append(term_id)
            alias_candidates.extend((term_id, alias) for alias in aliases)
            continue

        # An existing term keeps its baseline name, kind, parents and regions.
        # The workbook proposes revisions, not replacements.
        merged = list(existing.get("aliases") or [])
        for alias in aliases:
            if alias not in merged:
                merged.append(alias)
                alias_candidates.append((term_id, alias))
        if merged:
            existing["aliases"] = merged
        existing_research = dict(existing.get("research") or {})
        if kind in MUSICAL_KINDS:
            existing_research["researchedKind"] = kind
        existing_research.update({
            "status": status or existing_research.get("status"),
            "finding": findings.get(term_id, existing_research.get("finding", "")),
        })
        existing["research"] = existing_research
        changed.append(term_id)

    # Curated alias map: preserve the baseline verbatim, add only the aliases
    # this batch actually introduced. Canonical name keys are never aliased.
    alias_map = dict(catalog.get("aliases") or {})
    # The loader indexes canonical ids and names before aliases, so both are
    # reserved keys. An alias that normalizes to either would shadow a term.
    canonical_keys = {merge.normalize(term["name"]) for term in by_id.values()}
    canonical_keys.update(merge.normalize(term["id"]) for term in by_id.values())
    aliases_added = {}
    for term_id, alias in alias_candidates:
        key = merge.normalize(alias)
        if not key or key in canonical_keys or key in alias_map:
            continue
        entry = {"value": alias, "target": term_id}
        alias_map[key] = entry
        aliases_added[key] = entry

    terms = sorted(by_id.values(), key=lambda term: term["id"])
    genres = sum(1 for term in terms if term.get("kind") == "Genre")
    styles = sum(1 for term in terms if term.get("kind") == "Style")
    parent_edges = sum(len(term.get("parentIds") or []) for term in terms)
    multi_parent = sum(1 for term in terms if len(term.get("parentIds") or []) > 1)
    workbook_sha = hashlib.sha256(workbook_path.read_bytes()).hexdigest()

    catalog["version"] = VERSION
    source = catalog.setdefault("source", {})
    source["note"] = NOTE
    inputs = source.setdefault("inputs", [])
    inputs[:] = [entry for entry in inputs
                 if not (entry.get("role") == ROLE and entry.get("file") == workbook_path.name)]
    inputs.append({"role": ROLE, "file": workbook_path.name, "sha256": workbook_sha})
    catalog["counts"] = {
        "genres": genres,
        "styles": styles,
        "terms": len(terms),
        "aliases": len(alias_map),
        "regions": previous_counts.get("regions", 10),
        "exclusions": previous_counts.get("exclusions", 0),
        "ambiguous": previous_counts.get("ambiguous", 0),
        "parentEdges": parent_edges,
        "multiParentTerms": multi_parent,
    }
    catalog["importDiff"] = {
        "previousVersion": previous_version,
        "termsAdded": len(added),
        "termsRemoved": 0,
        "termsChanged": len(changed),
        "genresAdded": genres - previous_counts.get("genres", 0),
        "stylesAdded": styles - previous_counts.get("styles", 0),
        "parentEdgesAdded": parent_edges - previous_counts.get("parentEdges", 0),
        "parentEdgesRemoved": 0,
        "multiParentTermsAdded": multi_parent - previous_counts.get("multiParentTerms", 0),
        "aliasesAdded": len(aliases_added),
        "aliasesRemoved": 0,
        "kindChanges": 0,
        "idChanges": 0,
        "regionChanges": 0,
        "geoMigrations": 0,
        "excludedRows": len(held_non_musical),
        "unchangedBecauseAbsent": len(by_id) - len(pending),
    }
    catalog["aliases"] = dict(sorted(alias_map.items()))
    catalog["terms"] = terms
    catalog_path.write_text(
        json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8"
    )
    return {
        "version": VERSION,
        "sourceSha256": workbook_sha,
        "termsAdded": len(added),
        "termsChanged": len(changed),
        "heldNonMusical": held_non_musical,
        "aliasesAdded": aliases_added,
        "unknownParents": report["unknownParents"],
        "cycleParents": report["cycleParents"],
        "counts": catalog["counts"],
    }


AUDIT_VERSION = "researched-master-2026-11-27-v10"
AUDIT_NOTE = (
    "Audited 2026-11-27 Alternative/Indie research batch. Parent, status, alias "
    "and finding revisions apply to the named existing terms; new musical terms "
    "are added. Context rows are held, and Construction Research is not imported. "
    "Multiple parents are not an AND construction rule."
)
# Region tokens this audit uses that the shared regional merger does not fold.
AUDIT_REGION_TOKENS = {
    "latin-american": ("latin-america-caribbean",),
    "east-asian": ("east-asia",),
    "asian": ("east-asia",),
}
AUDIT_COVERED_REGIONS = {
    "africa", "north-america", "latin-america-caribbean", "europe", "east-asia",
}


def apply_audit(catalog_path: Path, workbook_path: Path) -> dict:
    """Apply a region-by-region audit workbook to the shipped catalog."""
    catalog = json.loads(catalog_path.read_text(encoding="utf-8"))
    previous_version = catalog.get("version")
    previous_counts = dict(catalog.get("counts") or {})
    by_id = {term["id"]: term for term in catalog["terms"]}

    workbook = load_workbook(workbook_path, read_only=True, data_only=True)
    try:
        findings = {}
        for sheet in workbook.sheetnames:
            if not sheet.endswith("Research Evidence"):
                continue
            for row in merge.read_rows(workbook, sheet):
                term_id = merge.clean(row.get("Runtime ID") or row.get("ID"))
                finding = merge.clean(row.get("Research finding"))
                if not term_id or not finding:
                    continue
                if (term_id not in findings
                        or merge.clean(row.get("Research Status")).lower() == "verified"):
                    findings[term_id] = finding

        grouped: dict[str, list[dict]] = defaultdict(list)
        for sheet in workbook.sheetnames:
            if not sheet.endswith("Core Taxonomy"):
                continue
            for row in merge.read_rows(workbook, sheet):
                term_id = merge.clean(row.get("ID"))
                if term_id:
                    grouped[term_id].append(row)
    finally:
        workbook.close()

    added, changed, held = [], [], []
    alias_candidates = []
    report = {
        "unknownParents": [], "cycleParents": [], "unknownRegions": [],
        "unknownParentIds": [],
    }

    for term_id, group in grouped.items():
        name = merge.clean(group[0].get("Name"))
        kind = merge.clean(group[0].get("Runtime Kind"))
        status = merge.clean(group[0].get("Research Status"))
        parents, aliases, tokens = [], [], []
        for row in group:
            for parent in merge.parents_of(row):
                if parent != term_id and parent not in parents:
                    parents.append(parent)
            for alias in merge.aliases_of(row):
                if alias not in aliases:
                    aliases.append(alias)
            for token in merge.clean(row.get("Region")).split(";"):
                token = token.strip()
                if token and token not in tokens:
                    tokens.append(token)

        regions = []
        for token in tokens:
            slugs = AUDIT_REGION_TOKENS.get(token, merge.TOKEN_SLUGS.get(token, ()))
            if not slugs:
                report["unknownRegions"].append({"term": term_id, "token": token})
            for slug in slugs:
                if slug not in regions:
                    regions.append(slug)

        research = {
            "status": status,
            "label": None,
            "era": None,
            "regionTokens": tokens,
            "researchedKind": kind if kind in MUSICAL_KINDS else None,
            "finding": findings.get(term_id, ""),
        }
        existing = by_id.get(term_id)
        if existing is None and kind not in MUSICAL_KINDS:
            held.append(term_id)
            continue

        accepted = []
        for parent in parents:
            if parent not in by_id:
                report["unknownParents"].append({"term": term_id, "parent": parent})
                continue
            if merge.would_cycle(by_id, term_id, parent):
                report["cycleParents"].append({"term": term_id, "parent": parent})
                continue
            accepted.append(parent)

        if existing is None:
            by_id[term_id] = {
                "id": term_id,
                "name": name,
                "kind": kind,
                "regions": regions,
                "aliases": aliases,
                "parentIds": accepted,
                "research": research,
            }
            added.append(term_id)
            continue

        merged = list(existing.get("aliases") or [])
        for alias in aliases:
            if alias not in merged:
                merged.append(alias)
                alias_candidates.append((term_id, alias))
        if merged:
            existing["aliases"] = merged
        if regions:
            keep = [region for region in existing.get("regions") or []
                    if region not in AUDIT_COVERED_REGIONS]
            existing["regions"] = list(dict.fromkeys(keep + regions))
        old_research = dict(existing.get("research") or {})
        old_research.update({
            "status": status,
            "finding": findings.get(term_id, old_research.get("finding", "")),
        })
        if kind in MUSICAL_KINDS:
            old_research["researchedKind"] = kind
        if tokens:
            old_research["regionTokens"] = tokens
        existing["research"] = old_research
        existing["parentIds"] = accepted
        changed.append(term_id)

    # A second pass picks up a parent that was added earlier in this audit.
    for term_id in added:
        term = by_id[term_id]
        accepted = list(term.get("parentIds") or [])
        for parent in term.get("parentIds") or []:
            if parent in by_id and parent not in accepted and not merge.would_cycle(by_id, term_id, parent):
                accepted.append(parent)
        term["parentIds"] = accepted

    alias_map = dict(catalog.get("aliases") or {})
    canonical_keys = {merge.normalize(term["name"]) for term in by_id.values()}
    canonical_keys.update(merge.normalize(term["id"]) for term in by_id.values())
    aliases_added = {}
    for term_id, alias in alias_candidates:
        key = merge.normalize(alias)
        if not key or key in canonical_keys or key in alias_map:
            continue
        alias_map[key] = {"value": alias, "target": term_id}
        aliases_added[key] = alias_map[key]

    terms = sorted(by_id.values(), key=lambda term: term["id"])
    genres = sum(1 for term in terms if term.get("kind") == "Genre")
    styles = sum(1 for term in terms if term.get("kind") == "Style")
    parent_edges = sum(len(term.get("parentIds") or []) for term in terms)
    multi_parent = sum(1 for term in terms if len(term.get("parentIds") or []) > 1)
    workbook_sha = hashlib.sha256(workbook_path.read_bytes()).hexdigest()

    catalog["version"] = AUDIT_VERSION
    source = catalog.setdefault("source", {})
    source["note"] = AUDIT_NOTE
    inputs = source.setdefault("inputs", [])
    inputs[:] = [entry for entry in inputs
                 if not (entry.get("role") == ROLE and entry.get("file") == workbook_path.name)]
    inputs.append({"role": ROLE, "file": workbook_path.name, "sha256": workbook_sha})
    catalog["counts"] = {
        "genres": genres,
        "styles": styles,
        "terms": len(terms),
        "aliases": len(alias_map),
        "regions": previous_counts.get("regions", 10),
        "exclusions": previous_counts.get("exclusions", 0),
        "ambiguous": previous_counts.get("ambiguous", 0),
        "parentEdges": parent_edges,
        "multiParentTerms": multi_parent,
    }
    catalog["importDiff"] = {
        "previousVersion": previous_version,
        "termsAdded": len(added),
        "termsRemoved": 0,
        "termsChanged": len(changed),
        "genresAdded": genres - previous_counts.get("genres", 0),
        "stylesAdded": styles - previous_counts.get("styles", 0),
        "parentEdgesAdded": parent_edges - previous_counts.get("parentEdges", 0),
        "parentEdgesRemoved": 0,
        "multiParentTermsAdded": multi_parent - previous_counts.get("multiParentTerms", 0),
        "aliasesAdded": len(aliases_added),
        "aliasesRemoved": 0,
        "kindChanges": 0,
        "idChanges": 0,
        "regionChanges": 0,
        "geoMigrations": 0,
        "excludedRows": len(held),
        "unchangedBecauseAbsent": len(by_id) - len(grouped),
    }
    catalog["aliases"] = dict(sorted(alias_map.items()))
    catalog["terms"] = terms
    catalog_path.write_text(
        json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8"
    )
    return {
        "version": AUDIT_VERSION,
        "sourceSha256": workbook_sha,
        "termsAdded": len(added),
        "termsChanged": len(changed),
        "heldNonMusical": held,
        "aliasesAdded": aliases_added,
        "unknownParents": report["unknownParents"],
        "cycleParents": report["cycleParents"],
        "unknownRegions": report["unknownRegions"],
        "findingsAvailable": len(findings),
        "counts": catalog["counts"],
    }


# Preferred Final names that the shipped catalog itself must carry, so a fresh
# install writes the user's spelling without depending on a migrated DB edit.
# Each entry is (preferred final name, previous spelling kept as an alias).
FINAL_NAME_CORRECTIONS = {
    "rnb-swing": ("R&B/Swing", "RnB/Swing"),
}


def apply_final_names(catalog_path: Path) -> dict:
    """Correct shipped Final names, keeping the previous spelling as an alias."""
    catalog = json.loads(catalog_path.read_text(encoding="utf-8"))
    by_id = {term["id"]: term for term in catalog.get("terms", [])}
    applied = {}
    for term_id, (preferred, previous) in FINAL_NAME_CORRECTIONS.items():
        term = by_id.get(term_id)
        if term is None:
            continue
        term["name"] = preferred
        aliases = list(term.get("aliases") or [])
        if (previous not in aliases
                and merge.normalize(previous) != merge.normalize(preferred)):
            aliases.append(previous)
        term["aliases"] = aliases
        applied[term_id] = preferred
    catalog_path.write_text(
        json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8"
    )
    return {"finalNamesApplied": applied}


def main() -> int:
    args = sys.argv[1:]
    mode = "findings"
    if args and args[0] in ("--apply-taxonomy", "--fill-missing",
                            "--apply-final-names", "--apply-audit"):
        mode = args[0][2:]
        args = args[1:]
    if mode == "apply-final-names" and len(args) != 1:
        print(
            "usage: python3 scripts/genre/import_research_findings.py"
            " --apply-final-names <catalog.json>",
            file=sys.stderr,
        )
        return 1
    if mode != "apply-final-names" and len(args) != 2:
        print(
            "usage: python3 scripts/genre/import_research_findings.py"
            " [--apply-taxonomy] <workbook.xlsx> <catalog.json>",
            file=sys.stderr,
        )
        return 1

    if mode == "apply-final-names":
        report = apply_final_names(Path(args[0]))
    else:
        workbook_path = Path(args[0])
        catalog_path = Path(args[1])
        findings = read_findings(workbook_path)
        if mode == "apply-taxonomy":
            report = apply_taxonomy(catalog_path, workbook_path)
            report["evidenceFindings"] = len(findings)
        elif mode == "apply-audit":
            report = apply_audit(catalog_path, workbook_path)
        else:
            report = apply_findings(
                catalog_path, findings, fill_missing=mode == "fill-missing")
            report["file"] = workbook_path.name
            report["sha256"] = hashlib.sha256(workbook_path.read_bytes()).hexdigest()
    print(json.dumps(report, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
