#!/usr/bin/env python3
"""Translate the scunpacked starmap dump into the trimmed location list StarBuddy embeds.

The source data is split across two files (both under ``scunpacked-data/``):

* ``starmap.json``           — 2041 entries of rich metadata (NavIcon, Type, Amenities,
                               Description, ...) but **no coordinates**.
* ``starmap_positions.json`` — ``entities[]`` carrying ``x/y/z`` (metres, relative to
                               each system's star at the origin), ``system``,
                               ``parent_uuid`` and ``qt_valid``.

They join by UUID. This script joins them, keeps only real *navigable* locations
(those that actually have a position; placeholders dropped), and writes a compact
array to ``StarBuddy/Resources/starmap.json``. That file is an ``<EmbeddedResource>``
so shipped releases carry the data inside the assembly — no loose files.

Each emitted record:

    { "name", "parent", "system", "x", "y", "z", "qt", "nav", "cls", "dock" }

  * parent — the parent body's name (e.g. Port Tressler -> "microTech"); this is the
             real "hub" relationship that replaces the hand-authored SystemMap.
  * qt     — Type.ValidQuantumTravelDestination (the key "can QT here" flag).
  * x/y/z  — metres from the system star; the star itself sits at (0, 0, 0).
  * dock   — has the "Commodity Trading - Loading Dock" amenity (a place you can
             actually dock a cargo ship and load/unload at, vs. only a freight
             elevator). Used by the route finder's "loading docks only" filter.

Run from anywhere:  python tools/build_starmap.py
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC_META = ROOT / "scunpacked-data" / "starmap.json"
SRC_POS = ROOT / "scunpacked-data" / "starmap_positions.json"
OUT = ROOT / "StarBuddy" / "Resources" / "starmap.json"

# Only the systems the game currently ships as travel destinations.
SYSTEMS = {"stanton", "pyro", "nyx"}

# Placeholder / uninitialised editor markers, e.g. "<= UNINITIALIZED =>".
JUNK_NAME = re.compile(r"<=.*=>")

# The amenity that marks a real cargo loading dock (where you can dock a freighter
# and load/unload), as opposed to a freight elevator only.
LOADING_DOCK = "Commodity Trading - Loading Dock"


def load_json(path: Path):
    if not path.exists():
        sys.exit(f"ERROR: missing source file: {path}")
    return json.loads(path.read_text(encoding="utf-8"))


def main() -> int:
    meta = load_json(SRC_META)
    pos = load_json(SRC_POS)

    meta_by_uuid = {e["UUID"]: e for e in meta}

    # Name lookup for resolving parents. Positions names win; fall back to metadata.
    name_of: dict[str, str] = {}
    for e in meta:
        name_of[e["UUID"]] = (e.get("Name") or "").strip()
    for e in pos["entities"]:
        if e.get("name"):
            name_of[e["uuid"]] = e["name"].strip()

    out = []
    dropped_system = dropped_junk = 0

    # We iterate the *positions* entities because those are exactly the locations
    # that have real coordinates — the navigable ones we can lay out and route to.
    for ent in pos["entities"]:
        system = ent.get("system")
        if system not in SYSTEMS:
            dropped_system += 1
            continue

        name = (ent.get("name") or "").strip()
        if not name or JUNK_NAME.search(name):
            dropped_junk += 1
            continue

        m = meta_by_uuid.get(ent["uuid"])
        m_type = (m or {}).get("Type") or {}
        amenities = (m or {}).get("Amenities") or []
        dock = any(a.get("Name") == LOADING_DOCK for a in amenities)

        if m_type:
            qt = bool(m_type.get("ValidQuantumTravelDestination"))
            nav = m.get("NavIcon")
            cls = m_type.get("Classification")
        else:
            # Position-only entity (no rich metadata) — fall back to its own fields.
            qt = bool(ent.get("qt_valid"))
            nav = None
            cls = ent.get("type")

        parent_uuid = ent.get("parent_uuid")
        parent = name_of.get(parent_uuid) if parent_uuid else None

        out.append(
            {
                "name": name,
                "parent": parent or None,
                "system": system,
                "x": round(ent["x"]),
                "y": round(ent["y"]),
                "z": round(ent["z"]),
                "qt": qt,
                "nav": nav,
                "cls": cls,
                "dock": dock,
            }
        )

    # Deterministic order: by system, then by distance from the star (inner -> outer).
    out.sort(key=lambda r: (r["system"], r["x"] ** 2 + r["y"] ** 2 + r["z"] ** 2))

    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(
        json.dumps(out, ensure_ascii=False, separators=(",", ":")) + "\n",
        encoding="utf-8",
    )

    # ── Report ────────────────────────────────────────────────────────────────
    per_system = {s: sum(1 for r in out if r["system"] == s) for s in sorted(SYSTEMS)}
    qt_count = sum(1 for r in out if r["qt"])
    dock_count = sum(1 for r in out if r["dock"])
    size_kb = OUT.stat().st_size / 1024
    print(f"Wrote {len(out)} locations -> {OUT.relative_to(ROOT)} ({size_kb:.1f} KB)")
    print(f"  per system: {per_system}")
    print(f"  QT-valid: {qt_count}   non-QT: {len(out) - qt_count}")
    print(f"  loading docks: {dock_count}")
    print(f"  dropped: {dropped_system} (other systems), {dropped_junk} (junk/placeholder)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
