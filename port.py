"""Build and exercise the offline PC port using a verified local copy of SIGNALIS."""

import argparse
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
from urllib.request import urlopen
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parent
WORK = ROOT / "work"
PACK = ROOT / "recovered"
PACKAGE = WORK / "recovered-build" / "x64-dn2cpp"
SCHEMAS = WORK / "typetrees"
UNITY_VERSION = "2020.3.36f1"
DEFAULT_STAGES = ["recover", "repair", "link", "il2cpp", "package"]
CECIL_URL = "https://api.nuget.org/v3-flatcontainer/mono.cecil/0.10.0-beta6/mono.cecil.0.10.0-beta6.nupkg"
CECIL_SHA = "61a263ba2fcb56cea081d8efce125ab55c42e08b169567d08bce5e58ecb1072d"

sys.path.insert(0, str(ROOT / "scripts"))
import locate  # noqa: E402


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def cecil():
    path = WORK / "Mono.Cecil.dll"
    if not path.exists():
        with urlopen(CECIL_URL, timeout=60) as response, ZipFile(io.BytesIO(response.read())) as archive:
            data = archive.read("lib/net40/Mono.Cecil.dll")
        if hashlib.sha256(data).hexdigest() != CECIL_SHA:
            sys.exit("Unexpected Mono.Cecil download")
        path.write_bytes(data)
    if hashlib.sha256(path.read_bytes()).hexdigest() != CECIL_SHA:
        sys.exit(f"Unexpected Mono.Cecil version in {path}")
    return path


def rewind_env():
    env = dict(os.environ, MONO_CECIL=str(cecil()))
    checkout = locate.rewind_checkout(required=False)
    if not env.get("REWIND_EXE"):
        if checkout is None:
            sys.exit("Set REWIND_EXE (or REWIND_ROOT / sibling rewind-fork) to locate rewind.exe.")
        env["REWIND_EXE"] = str(checkout / "src/Rewind.Cli/bin/Release/net10.0/rewind.exe")
    if not env.get("REWIND_SIGNATURES"):
        if checkout is None:
            sys.exit("Set REWIND_SIGNATURES (or REWIND_ROOT / sibling rewind-fork) to locate Unity 2020.3 .sig.")
        env["REWIND_SIGNATURES"] = str(checkout / "signatures/unity-2020.3.49f1-windows-x64.sig")
    return env


def build(engine, game, stages):
    tools = engine / "tools"
    subprocess.run(
        [sys.executable, "-I", tools / "typetrees/gen_schema.py", UNITY_VERSION, "--out", SCHEMAS],
        check=True,
    )
    record = WORK / "recovered" / "sources.json"
    record.parent.mkdir(parents=True, exist_ok=True)
    record.write_text(json.dumps(locate.sources(), indent=2) + "\n", encoding="utf-8")
    subprocess.run(
        [
            sys.executable,
            "-I",
            tools / "recovered/build.py",
            "--pack",
            PACK,
            "--work",
            WORK,
            "--backend",
            "dn2cpp",
            "--game",
            game,
            *stages,
        ],
        env=rewind_env(),
        check=True,
    )


def verified_assembly(engine, game):
    pipeline = load_module("recovered_build", engine / "tools/recovered/build.py")
    pack = pipeline.packs.load(PACK, env=rewind_env())
    try:
        checked = pipeline.check_game(game, pack)
    except pipeline.Refused as err:
        sys.exit(str(err))
    dll = PACKAGE / "GameAssembly.dll"
    info_path = PACKAGE / "build-info.json"
    if not info_path.is_file() or not dll.is_file():
        sys.exit("Run port.py build first")
    info = json.loads(info_path.read_text(encoding="utf-8"))
    if (
        info["pack_digest"] != pack.digest
        or info["game_build"] != checked.build
        or info["backend"] != "dn2cpp"
        or info[dll.name] != pipeline.sha256(dll)
    ):
        sys.exit("Game, offline pass or GameAssembly changed. Run port.py build again.")
    return dll


def launch(engine, game, frames, work, env):
    dll = verified_assembly(engine, game)
    work.mkdir(parents=True, exist_ok=True)
    return subprocess.call(
        [
            engine / "build/radical.exe",
            "--game",
            game,
            "--game-assembly",
            dll,
            "--work",
            work,
            "--schemas",
            SCHEMAS,
            "--frames",
            str(frames),
        ],
        env=env,
        cwd=work,
    )


def run(engine, game, frames, *, work=WORK, env=None):
    if frames < 1:
        raise ValueError("a hidden run needs a positive frame count")
    env = dict(
        os.environ if env is None else env,
        RADICAL_WINDOW="hidden",
        RADICAL_AUDIO="null",
        RADICAL_FIXED_DT="1",
    )
    return launch(engine, game, frames, work, env)


def play(engine, game, frames):
    # A manual session must never inherit a scripted route or a test data overlay.
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("RADICAL_")}
    env.update(RADICAL_WINDOW="normal", RADICAL_AUDIO="device")
    return launch(engine, game, frames, WORK / "desktop", env)


def installed_game():
    steam = Path(os.environ.get("ProgramFiles(x86)", os.environ.get("ProgramFiles", "."))) / "Steam/steamapps/common"
    return locate.LOCATOR.game("SIGNALIS_GAME", steam / "SIGNALIS")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument(
        "action",
        choices=("build", "run", "play"),
        help="build the package, run a hidden test, or play in a normal PC window",
    )
    parser.add_argument(
        "stages",
        nargs="*",
        help="optional pipeline stages for build (default: recover repair link il2cpp package)",
    )
    parser.add_argument("--game", type=Path, help="folder containing SIGNALIS_Data (or set SIGNALIS_GAME)")
    parser.add_argument("--frames", type=int, help="frame limit (run defaults to 120, play runs until closed)")
    args = parser.parse_args()
    if args.frames is not None and not 1 <= args.frames <= 2147483647:
        parser.error("--frames must be between 1 and 2147483647")
    if args.action != "build" and args.stages:
        parser.error("stages are only valid with the build action")
    engine = locate.radical(needs=("pipeline",), exe=args.action != "build")
    game = (args.game or installed_game()).resolve()
    WORK.mkdir(exist_ok=True)
    if args.action == "run":
        return run(engine, game, args.frames or 120)
    if args.action == "play":
        return play(engine, game, args.frames or 0)
    build(engine, game, args.stages or DEFAULT_STAGES)
    return 0


if __name__ == "__main__":
    sys.exit(main())
