#!/usr/bin/env python3
"""Build a single-file, no-install StarBuddy.exe to hand to testers.

Produces one self-contained executable: testers don't need .NET installed, there's
nothing to install, they just double-click it. Everything (the .NET 8 runtime, WPF's
native libraries, the embedded starmap/help resources) is bundled into the one file.

Under the hood this is ``dotnet publish`` with:

* ``-c Release``                              — optimised build.
* ``--self-contained true``                   — bundle the runtime; no machine prereqs.
* ``PublishSingleFile=true``                  — one .exe instead of a folder of DLLs.
* ``IncludeNativeLibrariesForSelfExtract``    — required for WPF; its native libs are
                                                self-extracted to a temp dir at launch.
* ``EnableCompressionInSingleFile=true``      — shrink the exe (~halves it).
* ``PublishReadyToRun`` (``--r2r``)           — optional AOT precompile for faster cold
                                                start, at the cost of a bigger file.

NOTE: WPF does not support IL trimming, so the exe is large (~150 MB; ~70 MB compressed).
That's the price of "no install required" — the whole runtime rides along.

The csproj is already pinned to ``win-x64`` / ``x64``, so no RID is passed here.

The finished exe is copied to ``dist/StarBuddy-<version>.exe`` (version read from the
csproj, falling back to a date stamp) ready to upload or send.

Usage:
    python tools/publish.py            # standard compressed single-file build
    python tools/publish.py --r2r      # also ReadyToRun (bigger, faster startup)
    python tools/publish.py --open     # reveal the dist folder when done
"""

from __future__ import annotations

import argparse
import datetime as _dt
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "StarBuddy" / "StarBuddy.csproj"
TFM = "net8.0-windows10.0.22621.0"
RID = "win-x64"
PUBLISH_DIR = ROOT / "StarBuddy" / "bin" / "Release" / TFM / RID / "publish"
DIST = ROOT / "dist"


def read_version() -> str:
    """Pull <Version>/<AssemblyVersion> from the csproj; else a yyyy.mm.dd stamp."""
    text = PROJECT.read_text(encoding="utf-8")
    for tag in ("Version", "AssemblyVersion", "FileVersion"):
        m = re.search(rf"<{tag}>([^<]+)</{tag}>", text)
        if m:
            return m.group(1).strip()
    return _dt.date.today().strftime("%Y.%m.%d")


def main() -> int:
    ap = argparse.ArgumentParser(description="Publish StarBuddy as a single-file exe.")
    ap.add_argument("--r2r", action="store_true",
                    help="enable ReadyToRun (bigger exe, faster startup)")
    ap.add_argument("--open", action="store_true",
                    help="open the dist folder when finished")
    args = ap.parse_args()

    if not PROJECT.exists():
        print(f"error: project not found at {PROJECT}", file=sys.stderr)
        return 1

    dotnet = shutil.which("dotnet")
    if not dotnet:
        print("error: 'dotnet' SDK not found on PATH.", file=sys.stderr)
        return 1

    cmd = [
        dotnet, "publish", str(PROJECT),
        "-c", "Release",
        "--self-contained", "true",
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true",
        f"-p:PublishReadyToRun={'true' if args.r2r else 'false'}",
    ]

    print("Publishing StarBuddy (single-file, self-contained)...")
    print("  " + " ".join(cmd[1:]))
    result = subprocess.run(cmd, cwd=ROOT)
    if result.returncode != 0:
        print("error: dotnet publish failed.", file=sys.stderr)
        return result.returncode

    exe = PUBLISH_DIR / "StarBuddy.exe"
    if not exe.exists():
        print(f"error: expected exe not found at {exe}", file=sys.stderr)
        return 1

    DIST.mkdir(exist_ok=True)
    version = read_version()
    dest = DIST / f"StarBuddy-{version}.exe"
    shutil.copy2(exe, dest)

    size_mb = dest.stat().st_size / (1024 * 1024)
    print()
    print(f"Done -> {dest}  ({size_mb:.0f} MB)")
    print("Send that single file to testers; they just run it (no install).")

    if args.open:
        os.startfile(DIST)  # type: ignore[attr-defined]  # Windows-only

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
