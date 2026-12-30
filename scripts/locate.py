"""Where this repo's tools find Radical and Rewind, and whether Radical matches our API.

Delegates checkout discovery and API verification to Radical's tools/port_locate.py
(docs/game-pack.md, "Port helpers").
"""

import importlib.util
import os
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
WORK = REPO / "work"
DEFAULT_STEAM_INSTALL = (
    Path(os.environ.get("ProgramFiles(x86)", os.environ.get("ProgramFiles", r"C:\Program Files (x86)")))
    / "Steam/steamapps/common/SIGNALIS"
)

API = {
    "pipeline": 4,
    "run_harness": 3,
    "vita_target": 10,
    "vita_staging": 1,
    "port_helpers": 1,
    "texture_subst": 3,
    "web_builder": 6,
    "web_site": 1,
}


def _radical_root():
    given = os.environ.get("RADICAL_ROOT") or os.environ.get("RADICAL")
    if given:
        return Path(given).resolve()
    for parent in REPO.parents:
        for cand in (parent / "radical", parent / "projects" / "radical"):
            if (cand / "tools" / "recovered" / "build.py").is_file():
                return cand.resolve()
    sys.exit(
        f"can't find radical: set RADICAL_ROOT to its checkout (looked next to {REPO} and in each parent's projects/)"
    )


_file = _radical_root() / "tools" / "port_locate.py"
if not _file.is_file():
    sys.exit(
        f"{_file.parents[1]} has no tools/port_locate.py: it is older than the Radical this repo needs "
        f"(port_helpers {API['port_helpers']}); update it"
    )
_spec = importlib.util.spec_from_file_location("port_locate", _file)
port_locate = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(port_locate)

REWIND = port_locate.Checkout(
    "rewind-fork",
    env="REWIND_ROOT",
    marker="src/Rewind.Cli/bin/Release/net10.0/rewind.exe",
    aliases=("Rewind-IL2CPP-Decompiler", "rewind"),
    required=False,
)
LOCATOR = port_locate.Locator(REPO, API, checkouts=[REWIND])
LocateError = port_locate.LocateError
radical, radical_tools = LOCATOR.radical, LOCATOR.radical_tools
git_revision, exe_status = port_locate.git_revision, port_locate.exe_status


def rewind_checkout(required=False):
    """Optional checkout of Rewind (fork or upstream) holding rewind.exe and Unity signature files."""
    return LOCATOR.checkout("rewind-fork", required=required)


def default_game():
    """SIGNALIS install folder: SIGNALIS_GAME, else the Steam default."""
    return LOCATOR.game("SIGNALIS_GAME", DEFAULT_STEAM_INSTALL)


def sources():
    """Git revisions and Radical API versions used by a build or run."""
    return LOCATOR.sources("signalis-radical")
