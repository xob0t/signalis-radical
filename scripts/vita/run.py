"""Runs SIGNALIS's Vita VPK on Vita3K on the configured Vita host via Radical's tools/recovered/vita_emu.sh.

Adapted from xob0t/rubinite-radical/scripts/vita/run.py (MIT, (c) 2026 xob0t). Holds the staged Data and
typetrees versions named by `ux0:radical-data/signalis/stage.request` under the `stage-signalis` lock.

    python -I scripts/vita/run.py [--vpk <vpk>] [--out work/vita/emu] [vita_emu.sh options ...]
"""

import argparse
import os
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(REPO / "scripts"))
import locate  # noqa: E402

DEFAULT_VPK = REPO / "work" / "recovered-build" / "armv7-dn2cpp" / "vpk" / "radical_vita_game.vpk"
DEFAULT_OUT = REPO / "work" / "vita" / "emu"
STAGE_REQUEST = "ux0:radical-data/signalis/stage.request"
LOCK_NAME = "stage-signalis"


def find_bash():
    if os.name == "nt":
        git = shutil.which("git")
        if git:
            git_dir = Path(git).resolve().parent
            for rel in (Path("../bin/bash.exe"), Path("../usr/bin/bash.exe")):
                cand = (git_dir / rel).resolve()
                if cand.is_file():
                    return str(cand)
        for p in (Path(os.environ.get("ProgramFiles", "")) / "Git/bin/bash.exe",):
            if p.is_file():
                return str(p)
    return "bash"


def own_envs(rest):
    names = set()
    for i, arg in enumerate(rest):
        if arg == "--env" and i + 1 < len(rest):
            names.add(rest[i + 1].split("=", 1)[0])
        elif arg.startswith("--env="):
            names.add(arg[len("--env="):].split("=", 1)[0])
    return names


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--vpk", default=str(DEFAULT_VPK))
    ap.add_argument("--out", default=str(DEFAULT_OUT))
    a, rest = ap.parse_known_args(argv)
    radical = locate.radical(needs=("pipeline", "vita_target"), exe=False)
    cmd = [
        find_bash(),
        str(radical / "tools" / "recovered" / "vita_emu.sh"),
        "--vpk",
        str(Path(a.vpk).resolve()),
        "--out",
        str(Path(a.out).resolve()),
    ]
    if not (own_envs(rest) & {"RADICAL_DATA", "RADICAL_SCHEMAS"}):
        cmd += ["--stage-request", STAGE_REQUEST, "--stage-lock", LOCK_NAME]
    cmd += list(rest)
    sys.stdout.flush()
    return subprocess.run(cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
