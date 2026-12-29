"""Build SIGNALIS browser inputs locally, or stage only public browser tools for Pages."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT))
import port
import locate

ENGINE = locate.radical(needs=("pipeline", "vita_target", "vita_staging", "web_builder", "web_site"), exe=False)
BUILDER = ENGINE / "tools/web-builder"
sys.path.insert(0, str(BUILDER))
sys.path.insert(0, str(ENGINE / "tools/vita"))
sys.path.insert(0, str(ENGINE / "tools/recovered"))
import export_base
import livearea
import vita_staging
import web_site

WORK = port.WORK
PACKAGE = WORK / "recovered-build/armv7-dn2cpp"
PRIVATE = WORK / "web-input"
PUBLIC = WORK / "web-builder"
REQUIRED = (
    "cpp/generated.h", "cpp/generated.cpp", "vpk/cg/cg-programs.txt", "vpk/cg-jobs.bin",
    "vpk/radical-game.txt", "vpk/sce_sys/param.sfo", "vpk/sce_sys/icon0.png",
    "vpk/sce_sys/livearea/contents/template.xml", "vpk/sce_sys/trophy/SGNL00001_00/TROPHY.TRP",
    "vpk/data/data.unity3d", "vpk/data/Resources/unity default resources",
    "vpk/data/radical-shaders.bin", "vpk/data/radical-textures.required",
    "vpk/data/radical-textures/manifest.bin", "vpk/data/radical-textures/textures.bin", "vpk/data/StreamingAssets/events.json",
    "vpk/typetrees/2020.3.36f1.bin", "vpk/typetrees/2020.3.34f1.bin",
)


def game_config():
    game = json.loads((port.PACK / "game-pack.json").read_bytes())["game"]
    return {key: game[key] for key in ("binary", "metadata", "builds")}


def stage_site(toolchain, dest=PUBLIC, *, pins=ROOT / "web/aot-toolchain.json"):
    """Allowlist public files. Never walk work/, the install, or the prepared input directory."""
    specs = json.loads(pins.read_bytes())["artifacts"]

    def populate(site):
        web = web_site.stage_assets(site, port=ROOT, files=("index.html", "app.js", "package.js", "compile.js"),
                                    py_runtime=True, packages=())
        shutil.copyfile(BUILDER / "starter/verify.js", web / "verify.js")
        (web / "base/aot").mkdir(parents=True)
        files = []
        for name, spec in specs.items():
            data = (toolchain / spec["asset"]).read_bytes()
            if len(data) != spec["size"] or hashlib.sha256(data).hexdigest() != spec["sha256"]:
                raise ValueError(f"Wrong compiler artifact: {name}")
            (web / "base/aot" / name).write_bytes(data)
            files.append(dict(path="aot/" + name, size=len(data), sha256=spec["sha256"]))
        llvm = specs["llvm.wasm.gz"]
        config = dict(format=3, aot_mode="browser", game=game_config(), title_id="SGNL00001",
                      required=REQUIRED, files=files, aot_toolchain=dict(llvm_uncompressed=dict(
                          size=llvm["uncompressed_size"], sha256=llvm["uncompressed_sha256"])))
        (web / "base/base-manifest.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")

    export_base.stage_into_temp_and_swap(dest, populate)


def local_inputs(stage, livearea_dir, trophy, dest=PRIVATE):
    """Convert the verified ARM package and the compact native stage to one private folder."""
    pack = export_base.pack_mod.load(port.PACK, env=dict(os.environ, RADICAL_ROOT=str(ENGINE)))
    files, _ = export_base.vita_mod.package_files(PACKAGE, backend="dn2cpp")
    info = json.loads((PACKAGE / "build-info.json").read_bytes())
    if (info["pack_digest"] != pack.digest or info["arch"] != "armv7"
            or info["game_build"] not in [b["name"] for b in game_config()["builds"]]):
        raise ValueError("Run port.py web --prepare to rebuild the current SIGNALIS package.")
    version = export_base.port_version(ROOT)

    def populate(folder):
        def add(name, data):
            path = folder / name
            path.parent.mkdir(parents=True, exist_ok=True)
            if isinstance(data, Path):
                shutil.copyfile(data, path)
            else:
                path.write_bytes(data)

        for src, rel in files:
            if rel == "cpp/generated.h" or (rel.startswith("cpp/") and rel.endswith(".cpp")):
                add(rel, src)
            elif rel.startswith("cg/") or rel == "cg-jobs.bin":
                add("vpk/" + rel, src)
        for part in ("Data", "typetrees"):
            root = stage / part
            record = json.loads((root / vita_staging.MANIFEST).read_bytes())
            for item in record["files"]:
                name = item["name"]
                source = (root / name).resolve(strict=True)
                if (not source.is_relative_to(root.resolve()) or "\\" in name or ":" in name
                        or any(p in ("", ".", "..") for p in name.split("/"))):
                    raise ValueError(f"Invalid staged file: {name}")
                if vita_staging.file_sha256(source) != item["sha256"]:
                    raise ValueError(f"Staged file changed: {name}")
                add(f"vpk/{part.lower()}/{name}", source)
        for name, data in livearea.collect_livearea_dir(livearea_dir).items():
            add("vpk/" + name, data)
        add("vpk/sce_sys/trophy/SGNL00001_00/TROPHY.TRP", trophy)
        add("vpk/radical-game.txt", export_base.make_packaged_game_txt(pack))
        add("vpk/sce_sys/param.sfo", export_base.make_param_sfo(
            pack.vita.title, pack.vita.title_id, short_title=pack.vita.short_title,
            app_ver=export_base.app_version(version)))
        banks = list((folder / "vpk/data/StreamingAssets").glob("*.bank"))
        if len(banks) != 15:
            raise ValueError("Expected 15 SIGNALIS banks including Master.strings.bank.")
        for name in REQUIRED:
            if not (folder / name).is_file() or not (folder / name).stat().st_size:
                raise ValueError(f"Missing {name}. Build Radical with radical-dump and rerun port.py web --prepare.")
        listing = vita_staging.manifest([(p, p.relative_to(folder).as_posix())
                                         for p in sorted(folder.rglob("*")) if p.is_file()])
        manifest = dict(format=1, titleId=pack.vita.title_id, build=info["game_build"], version=version,
                        files=listing["files"])
        (folder / "signalis.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8")

    export_base.stage_into_temp_and_swap(dest, populate)


def prepare(game):
    native = port.load_module("signalis_vita_build", ROOT / "scripts/vita/build.py")
    args = ["--release", "--game", str(game), *port.DEFAULT_STAGES]
    if native.main(args):
        sys.exit("ARM source preparation failed.")
    port.ensure_fmod_events(ENGINE, game)
    subprocess.run([sys.executable, "-I", ROOT / "scripts/vita/stage_data.py", "--game", game], check=True)
    local_inputs(WORK / "vita-stage", native.export_livearea(ENGINE), native.export_trophies(ENGINE))
    print(f"Select {PRIVATE} in the SIGNALIS web builder. Keep this folder private.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--toolchain", type=Path, required=True, help="directory of Radical browser compiler assets")
    stage_site(parser.parse_args().toolchain)
    print(PUBLIC)
