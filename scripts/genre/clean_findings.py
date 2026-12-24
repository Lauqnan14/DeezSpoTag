"""Turns raw research notes into clean, source-free Findings.

The audited workbooks store evidence trails: publisher names, quoted page
titles, source-status notes and workflow chatter. Those notes are useful to the
auditor but not to someone deciding what a genre/style means in a file. This
pass derives a short, source-free statement from the factual parts of each
note, falling back to the term's researched metadata, and applies curated
statements for the styles whose distinguishing evidence was audited in detail.

Usage:
    python3 scripts/genre/clean_findings.py <catalog.json> [--dry-run]
"""

from __future__ import annotations

import json
***REMOVED***
import sys
from pathlib import Path

# Curated findings for terms whose distinguishing evidence is specific and must
# survive verbatim. These are statements about the music, not citations.
CURATED = {
    "kapuka": "Kenyan hip-hop style from the Boomba era. Its production and studio sound separate it from Genge; the two otherwise share the same rap foundation.",
    "genge": "Nairobi hip-hop style influenced by dancehall, associated with the Calif Records sound of the early 2000s. The studio sound separates it from Kapuka.",
    "gengetone": "Kenyan hip-hop style that grew out of Genge in the late 2010s. Era and the newer production sound separate it from Genge.",
    "nairobi-rap": "Rap and hip-hop repertoire associated with Nairobi's local scene and studios.",
    "kenyan-rap": "Rap and hip-hop repertoire associated with Kenya's local scene; not a single uniform sound.",
    "tanzanian-pop": "Regional Pop category covering Tanzanian popular music. Bongo Flava is a prominent part of it, but the tag does not denote one homogeneous sound.",
    "kenyan-pop": "Regional Pop category for Kenyan popular music. The scene draws on diverse local traditions, so the tag does not denote one homogeneous sound.",
    "nigerian-pop": "Regional Pop category for Nigerian popular music, recognised separately from Afrobeats and Afrobeat. It contains several lineages and does not replace them.",
    "afro-rnb": "R&B combined with substantiated African musical influences. African nationality alone is not sufficient, and Afrobeats is not required.",
    "alternative": "Broad commercial genre spanning stylistically diverse music. Use as a general classification, not as a synonym for everything outside the mainstream.",
    "indie": "Independent/underground repertoire that became a broad musical category. Use as a genre classification, not only as an industry description.",
    "rnb-swing": "Rhythm-and-blues style with a swing feel; part of the R&B family.",
    "trap-queen": "Discovery cluster around predominantly female rappers with contemporary hip-hop and trap associations. This is a screening signal, not a sufficient construction rule.",
    "reggae-fusion": "Reggae or dancehall combined substantially with another musical tradition. Co-occurring tags alone are not enough to establish it.",
    "2-tone": "Late-1970s UK ska revival associated with the 2 Tone label and ska.",
    "16-bit": "Chiptune-associated style using 16-bit era FM synthesis.",
}

SOURCE_MARKERS = (
    "wikipedia", "allmusic", "discogs", "spotify", "last.fm", "rym", "rateyourmusic",
    "musicbrainz", "boiler room", "okayafrica", "afropop", "the guardian", "the fader",
    "pitchfork", "vice", "insomniac", "mixmag", "the native", "the standard", "tnx",
    "journal", "magazine", "university", "catalogue", "source tag:", "not counted",
    "corroboration", "corroborates", "403", "404", "500", "checked this run",
    "propose ", "retain existing", "boundary review", "review scope", "source url",
    "https://", "http://", "independent ", "evidence", "same publisher",
)

BANNED = ("wikipedia", "allmusic", "https://", "http://", "source tag:", "propose ",
          "retain existing", "corroborat", "not counted", "source url", "audited workbook")

QUOTED = re.compile(r"[\"“”']([^\"“”']{12,220})[\"“”']")
PAREN = re.compile(r"\(([^()]{8,160})\)")
CLAUSE = re.compile(r"[^;]+")


def clean_finding(finding: str, term: dict) -> str:
    """Derive a clean statement from a raw research note."""
    text = (finding or "").strip()
    if not text:
        return ""

    if text.lower().startswith("source tag:"):
        parts = [part.strip() for part in text.split("|")]
        text = parts[-1] if len(parts) > 1 else ""

    fragments: list[str] = []
    for match in QUOTED.findall(text):
        quoted = match.strip()
        if _has_source_marker(quoted):
            continue
        words = quoted.split()
        if len(words) < 3:
            continue
        # Quoted article titles usually start with a capital and contain no
        # descriptive verb; quoted findings are statements about the music.
        if re.match(r"^(How|A Primer|The Rise|An? Introduction)", quoted, re.IGNORECASE):
            continue
        first_is_lower = quoted[:1].islower()
        has_verb = re.search(
            r"\b(is|are|was|were|originat\w*|describ\w*|defin\w*|refers?|means?|"
            r"consist\w*|mix\w*|influenc\w*|associat\w*|known|used|grew|became|"
            r"combines?|document\w*|recognis\w*|recogniz\w*)\b",
            quoted,
            re.IGNORECASE,
        )
        if first_is_lower or has_verb:
            fragments.append(quoted)
    for match in PAREN.findall(text):
        inner = match.strip()
        if _has_source_marker(inner) or not inner:
            continue
        if re.search(r"\b(counted|articles|pages|hits|catalog|catalogue|source|refs?)\b",
                     inner, re.IGNORECASE):
            continue
        if len(inner.split()) >= 2:
            fragments.append(inner)

    if not fragments:
        for clause in CLAUSE.findall(text):
            clause = clause.strip()
            if not clause or _has_source_marker(clause):
                continue
            clause = PAREN.sub("", clause).strip(" -.,")
            if len(clause.split()) < 3 or _has_source_marker(clause):
                continue
            # Drop leading attribution such as "Spotify for Artists (2018)
            # explicitly presents" and keep the factual tail, when present.
            tail = re.sub(
                r"^.*?\b(presents?|describes?|defines?|states?|reports?|documents?)\s+",
                "", clause, count=1, flags=re.IGNORECASE)
            if tail and not _has_source_marker(tail) and len(tail.split()) >= 3:
                clause = tail
            if re.search(r"\b(is|are|was|were|include\w*|cover\w*|contain\w*|"
                         r"originat\w*|use\w*|known|associated|separate\w*|"
                         r"different\w*|support\w*|recognis\w*|recogniz\w*)\b",
                         clause, re.IGNORECASE):
                fragments.append(clause)

    if fragments:
        statement = "; ".join(dict.fromkeys(fragments[:3]))
        statement = statement.strip().rstrip(".") + "."
    else:
        statement = _from_metadata(term)

    statement = re.sub(r"\s+", " ", statement).strip()
    return statement[:1].upper() + statement[1:]


def _has_source_marker(text: str) -> bool:
    lowered = text.lower()
    return any(marker in lowered for marker in SOURCE_MARKERS)


def _from_metadata(term: dict) -> str:
    kind = term.get("kind") or "term"
    parents = term.get("parentIds") or []
    label = (term.get("research") or {}).get("label")
    era = (term.get("research") or {}).get("era")
    parts = [f"{term['name']} is a researched {kind}" +
             (f" associated with {', '.join(parents)}" if parents else "")]
    if label and not _has_source_marker(label):
        label = re.sub(r"\([^()]*\)", "", label).strip(" -;,")
    if label and not _has_source_marker(label):
        parts.append(f"linked to {label}")
    if era:
        parts.append("with a documented era")
    return "; ".join(parts) + "."


def main() -> int:
    dry_run = "--dry-run" in sys.argv
    args = [arg for arg in sys.argv[1:] if arg != "--dry-run"]
    if len(args) != 1:
        print("usage: python3 scripts/genre/clean_findings.py <catalog.json> [--dry-run]",
              file=sys.stderr)
        return 1

    path = Path(args[0])
    catalog = json.loads(path.read_text(encoding="utf-8"))
    cleaned = curated = empty = remaining_banned = 0
    for term in catalog.get("terms", []):
        research = term.get("research")
        if not research:
            continue
        raw = research.get("finding") or ""
        if not raw.strip():
            continue
        if term["id"] in CURATED:
            statement = CURATED[term["id"]]
            curated += 1
        else:
            statement = clean_finding(raw, term)
            cleaned += 1
        if not statement:
            empty += 1
        if any(banned in statement.lower() for banned in BANNED):
            remaining_banned += 1
            statement = _from_metadata(term)
        research["finding"] = statement

    if not dry_run:
        path.write_text(
            json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8"
        )
    print(json.dumps({
        "findingsCleaned": cleaned,
        "curatedOverrides": curated,
        "emptyFindings": empty,
        "fallbacksForResidualSources": remaining_banned,
        "dryRun": dry_run,
    }, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
