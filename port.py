"""Build and exercise the offline PC port using a verified local copy of SIGNALIS."""

import argparse
from functools import cache
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from urllib.request import urlopen
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parent
WORK = ROOT / "work"
PACK = ROOT / "recovered"
PACKAGE = WORK / "recovered-build" / "x64-dn2cpp"
SCHEMAS = WORK / "typetrees"
FMOD_EVENTS = WORK / "fmod" / "events.json"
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


@cache
def run_harness(engine):
    path = engine / "tools/coverage/common.py"
    module = load_module("radical_coverage", path) if path.is_file() else None
    if not hasattr(module, "dn2cpp_command") or not hasattr(module, "verified_dn2cpp_assembly"):
        sys.exit("Update Radical to a version with verified dn2cpp launch helpers in tools/coverage/common.py.")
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


def rewind_env(engine=None):
    env = dict(os.environ, MONO_CECIL=str(cecil()))
    if engine is not None:
        env["RADICAL_ROOT"] = str(engine)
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


def ensure_fmod_events(engine, game, *, bundle_sha=None, launching=False):
    # Converter updates can add effects to a bank without changing the game build.
    exporter = ROOT / "tools" / "export_fmod.py"
    tools = engine / "tools" / "fmod"
    digest = hashlib.sha256()
    for source in (exporter, tools / "fmod_bank.py", tools / "fmod_rules.py"):
        digest.update(hashlib.sha256(source.read_bytes()).digest())

    data = Path(game).resolve() / "SIGNALIS_Data"
    bundle = data / "data.unity3d"
    assets = bundle if bundle.is_file() else data / "resources.assets"
    inputs = [assets, *sorted((data / "StreamingAssets").glob("*.bank"))]
    digest.update(json.dumps([os.environ.get("RADICAL_FMOD_STREAM_MIN"), *map(str, inputs)]).encode())
    # Launches (including each room in a suite) can reuse a build's content
    # check while the install, converter and file identities are unchanged.
    stats = [(s.st_size, s.st_mtime_ns, s.st_ino) for s in map(Path.stat, inputs)]
    quick = digest.copy()
    quick.update(json.dumps(stats).encode())
    stamp = FMOD_EVENTS.with_suffix(".exporter.sha256")
    previous = stamp.read_text(encoding="ascii", errors="replace").splitlines() if stamp.is_file() else []
    # Direct exports can replace the small JSON without changing the inputs or stamp.
    cached = (len(previous) == 3 and FMOD_EVENTS.is_file()
              and previous[2] == hashlib.sha256(FMOD_EVENTS.read_bytes()).hexdigest())
    if launching and cached and previous[0] == quick.hexdigest():
        return FMOD_EVENTS

    # Build and staging check content even after a timestamp-preserving copy.
    # Staging has already hashed the bundle while validating its unpack cache.
    for path in inputs:
        if path == bundle and bundle_sha is not None:
            digest.update(bytes.fromhex(bundle_sha))
        else:
            with path.open("rb") as stream:
                digest.update(hashlib.file_digest(stream, "sha256").digest())

    fingerprints = [quick.hexdigest(), digest.hexdigest()]
    if cached and previous[:2] == fingerprints:
        return FMOD_EVENTS
    if cached and previous[1] == fingerprints[1]:
        output_sha = previous[2]
    else:
        FMOD_EVENTS.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=FMOD_EVENTS.parent) as tmp:
            output = Path(tmp) / FMOD_EVENTS.name
            subprocess.run(
                [sys.executable, "-I", exporter, "--game", game, "--out", output],
                env=dict(os.environ, RADICAL_ROOT=str(engine)),
                check=True,
            )
            output_sha = hashlib.sha256(output.read_bytes()).hexdigest()
            stamp.unlink(missing_ok=True)
            output.replace(FMOD_EVENTS)
    stamp.write_text("\n".join([*fingerprints, output_sha]), encoding="ascii")
    return FMOD_EVENTS


def build(engine, game, stages):
    tools = engine / "tools"
    subprocess.run(
        [sys.executable, "-I", tools / "typetrees/gen_schema.py", UNITY_VERSION, "--out", SCHEMAS],
        check=True,
    )
    ensure_fmod_events(engine, game)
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
        env=rewind_env(engine),
        check=True,
    )


def verified_assembly(engine, game):
    return run_harness(engine).verified_dn2cpp_assembly(game, PACK, PACKAGE, pack_env=rewind_env(engine))


def launch(engine, game, frames, work, env):
    cmd = run_harness(engine).dn2cpp_command(
        engine / "build/radical.exe", game, work, SCHEMAS, frames,
        pack=PACK, package=PACKAGE, pack_env=rewind_env(engine),
    )
    override = env.get("SIGNALIS_FMOD_EVENTS")
    # The suite passes resolved paths. Relative overrides run from the child's work directory.
    if not override or FMOD_EVENTS.resolve() in (Path(override).resolve(), (work / override).resolve()):
        env["SIGNALIS_FMOD_EVENTS"] = str(ensure_fmod_events(engine, game, launching=True))
    work.mkdir(parents=True, exist_ok=True)
    return subprocess.call(cmd, env=env, cwd=work)


def hidden_audio(spec):
    if spec.startswith("wav:"):
        path = Path(spec[4:])
        if path.is_absolute():
            path = path.resolve()
            if path.suffix.lower() == ".wav" and path.is_relative_to(WORK.resolve()) and not path.is_dir():
                return f"wav:{path}"
    return "null"


def run(engine, game, frames, *, work=WORK, env=None, capture_hz=None):
    if type(frames) is not int or frames < 1:
        raise ValueError("a hidden run needs a positive frame count")
    if capture_hz is not None and (type(capture_hz) is not int or capture_hz <= 1):
        raise ValueError("capture_hz must be an integer greater than 1")
    # Windows treats mixed-case aliases as the same environment variable.
    src = os.environ if env is None else env
    controlled = ("RADICAL_WINDOW", "RADICAL_AUDIO", "RADICAL_FIXED_DT")
    env = {k.upper() if k.upper() in controlled else k: v for k, v in src.items()}
    env["RADICAL_WINDOW"] = "hidden"
    env["RADICAL_AUDIO"] = hidden_audio(env.get("RADICAL_AUDIO", ""))
    # 1 selects the project's fixed timestep. Higher values match Unity's captureFramerate.
    env["RADICAL_FIXED_DT"] = "1" if capture_hz is None else str(capture_hz)
    return launch(engine, game, frames, work, env)


def play(engine, game, frames):
    # A manual session must never inherit a scripted route or a test data overlay.
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("RADICAL_")}
    env.update(RADICAL_WINDOW="normal", RADICAL_AUDIO="device")
    env.pop("SIGNALIS_FMOD_EVENTS", None)
    return launch(engine, game, frames, WORK / "desktop", env)


def installed_game():
    return locate.default_game()


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument(
        "action",
        choices=("build", "run", "play", "web"),
        help="build, run a hidden test, play, or stage the browser install checker",
    )
    parser.add_argument(
        "stages",
        nargs="*",
        help="optional pipeline stages for build (default: recover repair link il2cpp package)",
    )
    parser.add_argument("--game", type=Path, help="folder containing SIGNALIS_Data (or set SIGNALIS_GAME)")
    parser.add_argument("--frames", type=int, help="frame limit (run defaults to 120, play runs until closed)")
    parser.add_argument("--out", type=Path, help="new directory for the browser checker under work/")
    args = parser.parse_args()
    if args.out and args.action != "web":
        parser.error("--out is only valid for web")
    if args.frames is not None and not 1 <= args.frames <= 2147483647:
        parser.error("--frames must be between 1 and 2147483647")
    if args.action != "build" and args.stages:
        parser.error("stages are only valid with the build action")
    if args.action == "web":
        engine = locate.radical(needs=("pipeline", "web_site"), exe=False)
        out = (args.out or WORK / "web-site").resolve()
        if not out.is_relative_to(WORK.resolve()):
            parser.error("--out must be under work/")
        return subprocess.call([
            sys.executable, "-I", engine / "tools/web-builder/stage_port.py",
            "--port", ROOT, "--out", out,
        ])
    needs = ("pipeline",) if args.action == "build" else ("pipeline", "run_harness")
    engine = locate.radical(needs=needs, exe=args.action != "build")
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
