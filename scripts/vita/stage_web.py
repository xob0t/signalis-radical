"""Stage the static SIGNALIS browser builder without a local game install."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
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
import web_site
import export_builtin_cg


PUBLIC = port.WORK / "web-builder"
PORT_PY = {
    "builder.py": "web/builder.py",
    "build_vita_textures.py": "tools/build_vita_textures.py",
    "build_vita_glyphs.py": "tools/build_vita_glyphs.py",
    "export_fmod.py": "tools/export_fmod.py",
}
RADICAL_PY = {
    "texture_fallback.py": "tools/texture-subst/texture_fallback.py",
    "subst.py": "tools/texture-subst/subst.py",
    "cg_jobs.py": "tools/web-builder/cg_jobs.py",
    "shader_catalog.py": "tools/shader_catalog.py",
    "tools/fmod/fmod_rules.py": "tools/fmod/fmod_rules.py",
    "tools/fmod/fmod_bank.py": "tools/fmod/fmod_bank.py",
    **{name + ".py": "tools/recovered/" + name + ".py"
       for name in ("unityfs", "engine_classes", "persistent_calls")},
}


def package_files(pack, schemas, version):
    """Only public metadata, original Cg programs, schemas and store artwork."""
    native = port.load_module("signalis_vita_build", ROOT / "scripts/vita/build.py")
    files = livearea.collect_livearea_dir(native.export_livearea(ENGINE))
    files["sce_sys/trophy/SGNL00001_00/TROPHY.TRP"] = native.export_trophies(ENGINE).read_bytes()
    files["radical-game.txt"] = export_base.make_packaged_game_txt(pack)
    files["sce_sys/param.sfo"] = export_base.make_param_sfo(
        pack.vita.title, pack.vita.title_id, short_title=pack.vita.short_title,
        app_ver=export_base.app_version(version))
    files["cg/cg-programs.txt"] = pack.vita.cg_programs.read_bytes()
    for name, path in pack.vita.cg_files:
        files["cg/" + name] = path.read_bytes()
    for name in ("2020.3.36f1.bin", "2020.3.34f1.bin"):
        files["typetrees/" + name] = (schemas / name).read_bytes()
    return files


def stage_site(toolchain, wasm, signatures, schemas, dest=PUBLIC, *, pins=ROOT / "web/aot-toolchain.json"):
    specs = json.loads(pins.read_bytes())["artifacts"]
    pack = export_base.pack_mod.load(port.PACK, env=dict(os.environ, RADICAL_ROOT=str(ENGINE)))
    version = export_base.port_version(ROOT)
    game = json.loads((port.PACK / "game-pack.json").read_bytes())["game"]

    def populate(site):
        web = web_site.stage_assets(
            site, port=ROOT, files=("index.html", "app.js", "package.js", "compile.js", "assets.js"),
            port_py=PORT_PY, radical_py=RADICAL_PY, py_runtime=True, dxt=True, aot_module="signalis.mjs")
        shutil.copyfile(BUILDER / "starter/verify.js", web / "verify.js")
        files = []

        def add(name, data):
            path = web / "base" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open("xb") as output:
                output.write(data)
            files.append(dict(path=name, size=len(data), sha256=hashlib.sha256(data).hexdigest()))

        for name, spec in specs.items():
            data = (toolchain / spec["asset"]).read_bytes()
            if len(data) != spec["size"] or hashlib.sha256(data).hexdigest() != spec["sha256"]:
                raise ValueError(f"Wrong compiler artifact: {name}")
            add("aot/" + name, data)

        framework = wasm / "wwwroot/_framework"
        if not (framework / "dotnet.js").is_file() or not any(framework.glob("*.wasm")):
            raise ValueError("Publish SignalisWasm before staging the site.")
        for path in sorted(framework.iterdir()):
            if path.suffix in (".js", ".wasm"):
                add("aot/_framework/" + path.name, path.read_bytes())
        add("aot/unity-2020.3.49f1-windows-x64.sig", signatures.read_bytes())
        for asm in pack.assemblies:
            if asm.replacement:
                for src in asm.replacement.sources:
                    add(f"aot/compat/{asm.name}/{src.name}", src.read_bytes())
        add("aot/steps.json", json.dumps(export_base.il2cpp_steps(pack)).encode())
        add("builtin-cg.json", export_builtin_cg.export_builtin_cg_bytes(ENGINE))
        for name, data in package_files(pack, schemas, version).items():
            add("vpk/" + name, data)
        llvm = specs["llvm.wasm.gz"]
        config = dict(format=3, aot_mode="browser", version=version, title_id=pack.vita.title_id,
                      game={key: game[key] for key in ("binary", "metadata", "builds")}, files=files,
                      aot_toolchain=dict(llvm_uncompressed=dict(
                          size=llvm["uncompressed_size"], sha256=llvm["uncompressed_sha256"])))
        (web / "base/base-manifest.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")

    export_base.stage_into_temp_and_swap(dest, populate)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--toolchain", type=Path, required=True)
    parser.add_argument("--wasm", type=Path, required=True)
    parser.add_argument("--signatures", type=Path, required=True)
    parser.add_argument("--schemas", type=Path, default=ENGINE / "work/typetrees")
    args = parser.parse_args()
    stage_site(args.toolchain, args.wasm, args.signatures, args.schemas)
    print(PUBLIC)
