# StarBuddy

A transparent, always-on-top WPF overlay for **Star Citizen**. It captures the screen,
runs OCR on contract panels, parses the contracts into a heads-up display, and clusters
explored contracts into efficient cargo-delivery routes. Global hotkeys work while the
game is focused.

> Windows-only. The app uses WPF + Windows Forms and the built-in `Windows.Media.Ocr`
> engine, so it does not run on Linux or macOS.

---

## Requirements

| Requirement | Version | Why | Get it |
|-------------|---------|-----|--------|
| **Windows** | 10 (build 22621 / 22H2) or 11, **x64** | App targets `net8.0-windows10.0.22621.0`; uses the Windows OCR API | — |
| **.NET 8 SDK** | 8.0.x | Builds and runs the app | <https://dotnet.microsoft.com/download/dotnet/8.0> |
| **Git** | any recent | Clone the repo | <https://git-scm.com/downloads> |
| **Python** | 3.8+ | Runs the `tools/` scripts that (re)generate embedded data | <https://www.python.org/downloads/> |

**No NuGet packages** — the app depends only on the .NET 8 BCL + Windows SDK (both
included with the .NET SDK above). **No pip packages** — the Python tools use the
standard library only, so there is nothing to `pip install`.

### Optional

- **Visual Studio 2022** (17.8+) with the *.NET desktop development* workload, or
  **JetBrains Rider** / **VS Code** with the C# Dev Kit — any works, but the SDK alone
  is enough to build from the command line.
  - VS download: <https://visualstudio.microsoft.com/downloads/>
  - The Windows 10 SDK (10.0.22621) ships with VS's desktop workload; with the
    standalone .NET SDK it is resolved automatically — you don't need to install it
    separately.

Verify your toolchain:

```bash
dotnet --version    # should print 8.0.x
python --version    # should print 3.8+   (use `py --version` on Windows if `python` isn't found)
git --version
```

---

## The game-data dump (`scunpacked-data/`)

The app's embedded starmap and commodity list are **generated** from a large dump of
unpacked Star Citizen game data that lives in `scunpacked-data/`. That folder is
**git-ignored** (it's ~120 MB+, mostly `items.json`), so a fresh clone does **not**
contain it. Only three files are actually consumed, at author time:

```
scunpacked-data/starmap.json
scunpacked-data/starmap_positions.json
scunpacked-data/items.json
```

You only need these if you want to **regenerate** the embedded resources. The repo
already ships the generated outputs (`StarBuddy/Resources/starmap.json`,
`commodities.json`), so **you can build and run the app without the dump.**

Source for the dump: the [scunpacked project](https://github.com/StarCitizenWiki/scunpacked).
If you have a copy already, `dev_setup.py` can drop the three files into place for you.

---

## Setup

### Quick start (build & run only)

```bash
git clone <repo-url> StarBuddy
cd StarBuddy
dotnet build                       # x64, Debug
dotnet run --project StarBuddy     # build + launch the overlay
```

### With the helper script

`dev_setup.py` clones the repo (or verifies an existing checkout) and restores the
git-ignored data files. Run it from anywhere:

```bash
# Clone fresh and copy data files from a dump you already have:
python dev_setup.py ./StarBuddy --repo-url <repo-url> --data-src /path/to/scunpacked-data

# Already inside a checkout — just verify layout and restore data files:
python dev_setup.py --skip-clone --data-src ../somewhere/scunpacked-data
```

It checks the project layout, ensures the three required data files are present (and
tells you exactly where they go if they aren't), and reports whether `dotnet`/`git`
are on your PATH. See `python dev_setup.py --help` for all options.

---

## Build & run

```bash
dotnet build                          # build the project (x64, Debug)
dotnet run --project StarBuddy        # build + launch the overlay
python tools/build_starmap.py         # regenerate the embedded starmap  (needs scunpacked-data/)
python tools/build_commodities.py     # regenerate the embedded commodity list (needs scunpacked-data/)
```

There are no tests, no linter, and no CI. The solution (`StarBuddy.sln`) has one
project (`StarBuddy`).

### Hotkeys (global, while the game is focused)

| Hotkey | Action |
|--------|--------|
| **Ctrl + Shift + G** | Grab the screen → OCR → parse contracts |
| **Ctrl + Shift + O** | Toggle overlay visibility |

---

## Project layout

```
StarBuddy/                 ← repo root (solution folder)
├─ StarBuddy.sln
├─ README.md
├─ dev_setup.py            ← this bootstrap helper
├─ CLAUDE.md               ← in-depth architecture notes
├─ StarBuddy/              ← the WPF app project
│  ├─ StarBuddy.csproj
│  ├─ Models/  Services/  Controls/  Helpers/
│  └─ Resources/           ← generated, embedded (starmap.json, commodities.json, help.md)
├─ tools/                  ← Python build scripts (regenerate embedded resources)
└─ scunpacked-data/        ← git-ignored game-data dump (see above)
```

Runtime data — logs, captured screenshots, stored contracts, routes — is written to
`%LocalAppData%\StarBuddy\`. The log at `%LocalAppData%\StarBuddy\starbuddy.log` is the
first place to look when debugging.

For architecture details (the screenshot→OCR→parse pipeline, contract store/dedup, the
route finder, the starmap resolver), see **[CLAUDE.md](CLAUDE.md)**.
