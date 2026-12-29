"""Trace potential failures from serialized event targets after a dn2cpp build."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--recovered", type=Path, default=WORK / "recovered")
    ap.add_argument("--events", type=Path, help="persistent-calls.tsv when multiple targets exist")
    ap.add_argument("--check-vita", action="store_true",
                    help="fail on unreviewed findings or changed target counts in the pinned Vita build")
    args = ap.parse_args()
    recovered = args.recovered.resolve()
    targets = ([args.events.resolve()] if args.events else
               list(recovered.glob("*-dn2cpp/persistent-calls.tsv")))
    if len(targets) != 1 or not targets[0].is_file():
        ap.error("choose one dn2cpp build with --events PATH/TO/persistent-calls.tsv")
    cecil = recovered / "bin/RecoveredRepairs/Mono.Cecil.dll"
    csc = os.environ.get("RADICAL_CSC") or shutil.which("csc") or shutil.which("mcs")
    if not csc and os.name == "nt":
        csc = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    if not csc or not cecil.is_file():
        ap.error("requires the repair compiler and a completed repair stage")
    WORK.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=WORK) as folder:
        exe = Path(folder) / "Events.exe"
        shutil.copy2(cecil, folder)
        subprocess.run([csc, "-nologo", "-langversion:5", "-r:Mono.Cecil.dll", "-out:Events.exe",
                        ROOT / "recovered/passes/GameplayAudit.cs", ROOT / "tools/GameplayEvents.cs"],
                       cwd=folder, check=True)
        run = [exe] if os.name == "nt" else ["mono", exe]
        run.extend([recovered / "il", targets[0], recovered / "rewind/assemblies"])
        if args.check_vita:
            run.append("--check-vita")
        return subprocess.run(run, cwd=folder).returncode


if __name__ == "__main__":
    raise SystemExit(main())
