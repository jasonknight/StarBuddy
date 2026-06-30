#!/usr/bin/env python3
"""Bootstrap a StarBuddy development checkout.

This clones the StarBuddy repository (or verifies an existing checkout) and then
makes sure the *git-ignored* game-data files are in the place the build tools and
the app expect them.

Why a script at all? ``scunpacked-data/`` is a large reference dump (``items.json``
alone is ~120 MB) so it is intentionally **not** committed (see ``.gitignore``). A
fresh ``git clone`` therefore lands without it, and ``dotnet build`` /
``tools/build_*.py`` cannot regenerate the embedded resources until those files are
restored. This script puts them back: point it at a copy you already have with
``--data-src``, or it will tell you exactly which files are missing and where they go.

Expected layout after a successful run::

    <dest>/
    ├─ StarBuddy.sln
    ├─ StarBuddy/StarBuddy.csproj
    ├─ tools/build_starmap.py
    └─ scunpacked-data/
       ├─ starmap.json
       ├─ starmap_positions.json
       └─ items.json

Examples
--------
    # Clone fresh and copy the data files from an existing dump you have on disk:
    python dev_setup.py ./StarBuddy --repo-url <url> --data-src D:/dumps/scunpacked-data

    # Already inside a checkout — just verify layout and restore data files:
    python dev_setup.py --skip-clone --data-src ../old-checkout/scunpacked-data
"""
from __future__ import annotations

from pathlib import Path
import argparse
import shutil
import subprocess
import sys

# Fill this in once the repo has a remote (or always pass --repo-url). Left blank on
# purpose: there is no canonical remote configured yet.
REPO_URL = ""

# The three files the build tools actually consume out of the scunpacked dump. Keep
# in sync with tools/build_starmap.py (starmap*.json) and tools/build_commodities.py
# (items.json).
REQUIRED_DATA_FILES = ("starmap.json", "starmap_positions.json", "items.json")

# Files/dirs that prove we are looking at a real StarBuddy checkout.
LAYOUT_MARKERS = ("StarBuddy.sln", "StarBuddy/StarBuddy.csproj", "tools/build_starmap.py")

OK = "[ OK ]"
MISS = "[MISS]"
WARN = "[WARN]"


def run(cmd: list[str], **kw) -> subprocess.CompletedProcess:
    print(f"  $ {' '.join(cmd)}")
    return subprocess.run(cmd, check=True, **kw)


def have(tool: str) -> str | None:
    """Return the resolved path of an executable on PATH, or None."""
    return shutil.which(tool)


def clone(repo_url: str, dest: Path, branch: str | None) -> None:
    if not repo_url:
        sys.exit(
            "ERROR: no repository URL. Set REPO_URL at the top of this script or pass\n"
            "       --repo-url <url>. (No git remote is configured yet.)"
        )
    if dest.exists() and any(dest.iterdir()):
        sys.exit(f"ERROR: destination {dest} already exists and is not empty.\n"
                 f"       Use --skip-clone to verify/repair it instead.")
    cmd = ["git", "clone"]
    if branch:
        cmd += ["--branch", branch]
    cmd += [repo_url, str(dest)]
    run(cmd)


def verify_layout(root: Path) -> bool:
    print("\nVerifying project layout:")
    ok = True
    for marker in LAYOUT_MARKERS:
        present = (root / marker).exists()
        ok &= present
        print(f"  {OK if present else MISS} {marker}")
    return ok


def ensure_data(root: Path, data_src: Path | None) -> bool:
    print("\nEnsuring scunpacked-data files (git-ignored, not in the clone):")
    data_dir = root / "scunpacked-data"
    data_dir.mkdir(exist_ok=True)
    all_ok = True
    for name in REQUIRED_DATA_FILES:
        dst = data_dir / name
        if dst.exists():
            print(f"  {OK} {name}  (already present)")
            continue
        if data_src is not None:
            src = (data_src / name) if data_src.name != name else data_src
            # Allow --data-src to point at either the dump dir or a parent of it.
            if not src.exists() and (data_src / "scunpacked-data" / name).exists():
                src = data_src / "scunpacked-data" / name
            if src.exists():
                print(f"  copying {src} -> {dst}")
                shutil.copy2(src, dst)
                print(f"  {OK} {name}")
                continue
        all_ok = False
        print(f"  {MISS} {name}  -> expected at {dst}")
    if not all_ok:
        print(
            f"\n  {WARN} Some data files are missing. Obtain them from a scunpacked dump\n"
            f"         (the scunpacked project: https://github.com/StarCitizenWiki/scunpacked)\n"
            f"         or copy from a teammate, then drop them into:\n"
            f"             {data_dir}\n"
            f"         or re-run this script with --data-src <path-to-existing-dump>."
        )
    return all_ok


def report_toolchain() -> None:
    print("\nToolchain check:")
    for tool, hint in (
        ("dotnet", "install the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0"),
        ("git", "install Git: https://git-scm.com/downloads"),
    ):
        path = have(tool)
        print(f"  {OK} {tool}: {path}" if path else f"  {MISS} {tool} — {hint}")
    # Python is obviously present (it's running this), just report the version.
    v = sys.version_info
    print(f"  {OK} python: {v.major}.{v.minor}.{v.micro} ({sys.executable})")


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__,
                                formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("dest", nargs="?", default="StarBuddy",
                   help="directory to clone into / verify (default: ./StarBuddy)")
    p.add_argument("--repo-url", default=REPO_URL, help="git remote to clone from")
    p.add_argument("--branch", default=None, help="branch to clone")
    p.add_argument("--data-src", type=Path, default=None,
                   help="path to an existing scunpacked-data dump to copy required files from")
    p.add_argument("--skip-clone", action="store_true",
                   help="don't clone; treat <dest> (or cwd) as an existing checkout")
    args = p.parse_args()

    dest = Path(args.dest).resolve()

    if args.skip_clone:
        # Prefer an explicit dest if it looks like a checkout, else fall back to cwd.
        if not (dest / "StarBuddy.sln").exists() and (Path.cwd() / "StarBuddy.sln").exists():
            dest = Path.cwd()
        print(f"Skipping clone; using existing checkout at {dest}")
    else:
        print(f"Cloning into {dest}")
        clone(args.repo_url, dest, args.branch)

    layout_ok = verify_layout(dest)
    data_ok = ensure_data(dest, args.data_src.resolve() if args.data_src else None)
    report_toolchain()

    print("\n" + "=" * 60)
    if layout_ok and data_ok:
        print("Setup complete. Next steps:")
        print(f"  cd {dest}")
        print("  python tools/build_starmap.py      # regenerate embedded starmap")
        print("  python tools/build_commodities.py  # regenerate embedded commodities")
        print("  dotnet build                       # build (x64, Debug)")
        print("  dotnet run --project StarBuddy     # launch the overlay")
        return 0
    print("Setup finished with warnings — resolve the items marked above, then re-run.")
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
