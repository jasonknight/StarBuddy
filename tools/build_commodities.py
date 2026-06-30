#!/usr/bin/env python3
"""Extract the canonical cargo-commodity name list StarBuddy embeds.

The source is ``scunpacked-data/items.json`` — a large dump (~21k entries) of every
in-game item. The tradeable commodities are the entries with:

    * ``type``      == "Cargo"            (the cargo/hauling item class), AND
    * ``className`` contains "Commodity"  (excludes carryable furniture, crates and
                                           other non-tradeable Cargo-typed props such
                                           as "Cupboard", "Door", "Ammo Box").

A commodity ships in several SCU sizes, all sharing one ``name`` ("Quartz"), so we
keep the **distinct** names. Placeholder rows ("<= PLACEHOLDER =>") are dropped.

The result is written as a plain JSON array of strings to
``StarBuddy/Resources/commodities.json``, an ``<EmbeddedResource>`` so shipped
releases carry the data inside the assembly — no loose files. ``Services/Commodities``
loads it and canonicalises OCR'd commodity text against it (fixing reads like
"Ouartz" -> "Quartz"), the same way ``Starmap`` canonicalises locations.

Re-run after a game-data update:  python tools/build_commodities.py
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "scunpacked-data" / "items.json"
OUT = ROOT / "StarBuddy" / "Resources" / "commodities.json"

# Placeholder / uninitialised editor markers, e.g. "<= PLACEHOLDER =>".
JUNK_NAME = re.compile(r"<=.*=>")


def load_json(path: Path):
    if not path.exists():
        sys.exit(f"ERROR: missing source file: {path}")
    return json.loads(path.read_text(encoding="utf-8"))


def main() -> int:
    items = load_json(SRC)

    names: set[str] = set()
    for it in items:
        if not isinstance(it, dict):
            continue
        if it.get("type") != "Cargo":
            continue
        if "Commodity" not in (it.get("className") or ""):
            continue
        name = (it.get("name") or "").strip()
        if not name or JUNK_NAME.search(name):
            continue
        names.add(name)

    out = sorted(names, key=str.lower)

    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(
        json.dumps(out, ensure_ascii=False, separators=(",", ":")) + "\n",
        encoding="utf-8",
    )

    size_kb = OUT.stat().st_size / 1024
    print(f"Wrote {len(out)} commodities -> {OUT.relative_to(ROOT)} ({size_kb:.1f} KB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
