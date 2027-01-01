"""Prepares and publishes SIGNALIS's PS Vita data (`Data/` + `typetrees/`) for Vita3K and real PS Vita consoles.

Adapted from xob0t/rubinite-radical and xob0t/superhot-radical `scripts/vita/stage_data.py` (MIT, (c) 2026 xob0t)
for SIGNALIS's single-bundle `SIGNALIS_Data/data.unity3d` layout (keeping the Steam install 100% read-only):

1. Verifies build identity against `recovered/game-pack.json` before reading game files.
2. Incrementally unpacks `SIGNALIS_Data/data.unity3d` into `work/unpacked-data/` (cached by SHA-256) so
   `tools/build_vita_textures.py` and `radical/tools/shader_catalog.py` can build the pre-swizzled DXT/ETC1
   texture substitution pack (`work/textures/pack`, ~39.6 MiB for all 1,685 textures) and `radical-shaders.bin`.
3. Collects the staged `Data/` tree:
   - Default compact bundle mode: ships `data.unity3d` (581.8 MiB) + `Resources/unity default resources`
     + `radical-textures/` (39.6 MiB) + `radical-textures.required` + `radical-shaders.bin` + `StreamingAssets/*.bank`
     + `radical-first-use.txt` + `StreamingAssets/events.json` (~921 MiB total,
       over 2x smaller than loose unpacked files and faster to load & FTP to `ux0:`).
   - Loose mode (`--loose`): ships unpacked files omitting skippable `.resS` streams.
4. Generates `2020.3.36f1.bin` + `2020.3.34f1.bin` type-tree schemas and either:
   - writes locally to `work/vita-stage/` (default),
   - publishes versioned folders + `stage.request` to the configured Vita host (`--publish-host`, under flock), or
   - publishes directly to a real PS Vita console (`--console <HOST>`, strictly under Radical's per-console lock).

    python -I scripts/vita/stage_data.py [--publish-host | --console <HOST> [--probe]] [--loose] [--full] [--dry-run] [--force]
"""

import argparse
import hashlib
import importlib.util
import json
import os
import secrets
import shutil
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "scripts"))
sys.path.insert(0, str(REPO / "tools"))
import build_vita_textures  # noqa: E402
import locate  # noqa: E402
import port  # noqa: E402
import vita_first_use  # noqa: E402

UNITY_VERSION = port.UNITY_VERSION
UNPACKED_DEFAULT = port.WORK / "unpacked-data"
TEXTURE_PACK_DEFAULT = port.WORK / "textures" / "pack"
STAGE_DEFAULT = port.WORK / "vita-stage"
UNPACK_STAMP = ".source-sha256"

LOCK_NAME = "stage-signalis"
PORT_SUBDIR = "signalis"
CONSOLE_PORT_DEST = "ux0:radical-data/signalis"
CONSOLE_OWNER = "signalis-radical scripts/vita/stage_data.py"
CONSOLE_PARTS = ("data", "schemas")
KEEP = 2

def _load_module(path: Path, mod_name: str):
    spec = importlib.util.spec_from_file_location(mod_name, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def ensure_schemas(radical: Path, schemas_dir: Path) -> list[Path]:
    """Generates Unity 2020.3.36f1 + 2020.3.34f1 (unity default resources) type-tree schemas when missing."""
    schemas_dir = Path(schemas_dir).resolve()
    out = []
    for ver in (UNITY_VERSION, "2020.3.34f1"):
        target = schemas_dir / f"{ver}.bin"
        if not target.is_file():
            cmd = [
                sys.executable,
                "-I",
                str(radical / "tools" / "typetrees" / "gen_schema.py"),
                ver,
                "--out",
                str(schemas_dir),
            ]
            subprocess.run(cmd, check=True)
            if not target.is_file():
                sys.exit(f"failed to generate schema {target}")
        out.append(target)
    return out


def _safe_bundle_rel(raw_path: str) -> str:
    rel = raw_path.replace("\\", "/").lstrip("/")
    if not rel or ":" in rel or ".." in rel.split("/"):
        raise ValueError(f"unsafe UnityFS entry path: {raw_path!r}")
    return rel


def unpack_data_bundle(bundle_path: Path, unpacked_dir: Path, radical: Path, *, force: bool = False) -> Path:
    """Unpacks `SIGNALIS_Data/data.unity3d` into `unpacked_dir` using Radical's `unityfs.py`, cached by SHA-256."""
    bundle_path = bundle_path.resolve(strict=True)
    unpacked_dir = unpacked_dir.resolve()
    t0 = time.time()
    bundle_sha = file_sha256(bundle_path)
    stamp_file = unpacked_dir / UNPACK_STAMP

    if not force and stamp_file.is_file() and (unpacked_dir / "globalgamemanagers").is_file():
        cached = stamp_file.read_text(encoding="ascii", errors="replace").strip()
        if cached == bundle_sha:
            print(f"unpack: using cached {unpacked_dir} (data.unity3d sha256 {bundle_sha[:16]})", flush=True)
            return unpacked_dir

    unityfs_py = radical / "tools" / "recovered" / "unityfs.py"
    if not unityfs_py.is_file():
        sys.exit(f"missing {unityfs_py}: update Radical checkout for UnityFS support")
    unityfs = _load_module(unityfs_py, "radical_unityfs")

    unpacked_dir.parent.mkdir(parents=True, exist_ok=True)
    tmp_dir = unpacked_dir.parent / f".{unpacked_dir.name}.tmp-{secrets.token_hex(6)}"
    backup = None
    total_bytes = 0
    count = 0
    try:
        tmp_dir.mkdir(parents=False, exist_ok=False)
        with unityfs.UnityFS(bundle_path) as ufs:
            for entry in ufs.entries:
                rel = _safe_bundle_rel(entry.path)
                dst = tmp_dir / rel
                dst.parent.mkdir(parents=True, exist_ok=True)
                with dst.open("wb") as out:
                    for offset in range(0, entry.size, 1 << 20):
                        chunk = ufs.read_slice(entry, offset, 1 << 20)
                        out.write(chunk)
                        total_bytes += len(chunk)
                count += 1
        (tmp_dir / UNPACK_STAMP).write_text(bundle_sha + "\n", encoding="ascii", newline="\n")
        if unpacked_dir.exists():
            backup = unpacked_dir.parent / f".{unpacked_dir.name}.old-{secrets.token_hex(6)}"
            os.replace(unpacked_dir, backup)
        os.replace(tmp_dir, unpacked_dir)
        tmp_dir = None
    except BaseException:
        if backup is not None and backup.exists() and not unpacked_dir.exists():
            try:
                os.replace(backup, unpacked_dir)
            except OSError:
                pass
        if tmp_dir is not None and tmp_dir.exists():
            shutil.rmtree(tmp_dir, ignore_errors=True)
        raise
    else:
        if backup is not None and backup.exists():
            shutil.rmtree(backup, ignore_errors=True)

    print(
        f"unpack: extracted {count} files ({total_bytes / 2**20:.1f} MiB) from data.unity3d "
        f"into {unpacked_dir} in {time.time() - t0:.1f} s",
        flush=True,
    )
    return unpacked_dir


def _sync_loose_resources(data_dir: Path, unpacked_dir: Path) -> None:
    """Copies loose files under `<game>_Data/Resources/` (e.g. `unity default resources`) not packed in data.unity3d."""
    src_res = data_dir / "Resources"
    if not src_res.is_dir():
        return
    dst_res = unpacked_dir / "Resources"
    dst_res.mkdir(parents=True, exist_ok=True)
    for item in src_res.iterdir():
        if item.is_file():
            dst = dst_res / item.name
            if not dst.exists() or dst.stat().st_size != item.stat().st_size:
                shutil.copy2(item, dst)


def _pack_matches_unpacked(
    pack_dir: Path,
    unpacked_dir: Path,
    build_name: str,
    subst_mod,
    *,
    policy_version: int = build_vita_textures.TEXTURE_POLICY_VERSION,
    max_world: int | None = None,
    max_ui: int | None = None,
    lightmap_cap: int | None = None,
    alpha8_cap: int | None = None,
    lz4: bool | None = None,
    preswizzle_dxt: bool | None = None,
) -> dict | None:
    try:
        staging = json.loads((pack_dir / "staging.json").read_text(encoding="utf-8"))
        manifest, digests = subst_mod.verify_pack(pack_dir / "manifest.bin")
        required = (pack_dir / subst_mod.REQUIRED_NAME).read_text(encoding="ascii").strip()
    except (OSError, ValueError, subst_mod.SubstError):
        return None
    if manifest.build != build_name or staging.get("build") != build_name:
        return None
    if staging.get("texture_policy_version") != policy_version:
        return None
    for key, expected in (
        ("max_world", max_world),
        ("max_ui", max_ui),
        ("lightmap_cap", lightmap_cap),
        ("alpha8_cap", alpha8_cap),
        ("lz4", lz4),
        ("preswizzle_dxt", preswizzle_dxt),
    ):
        if expected is not None and staging.get(key) != expected:
            return None
    if staging.get("manifest_sha256") != digests["manifest.bin"] or required != digests["manifest.bin"]:
        return None
    recorded = staging.get("files") or {}
    top = {p.name.lower(): p for p in unpacked_dir.iterdir() if p.is_file() and not p.name.startswith(".")}
    if set(top) != set(recorded):
        return None
    for k, p in top.items():
        if p.stat().st_size != recorded[k]["size"]:
            return None
    with ThreadPoolExecutor(max_workers=6) as pool:
        digests_now = dict(zip(top, pool.map(file_sha256, top.values())))
    if any(digests_now[k] != recorded[k]["sha256"] for k in top):
        return None
    return {"staging": staging, "manifest": manifest, "digests": digests}


def ensure_texture_pack(
    unpacked_dir: Path,
    pack_dir: Path,
    build_name: str,
    radical: Path,
    *,
    max_world: int,
    max_ui: int,
    lightmap_cap: int,
    alpha8_cap: int,
    jobs: int,
    lz4: bool,
    preswizzle_dxt: bool,
    force: bool = False,
):
    subst_dir = str(radical / "tools" / "texture-subst")
    if subst_dir not in sys.path:
        sys.path.insert(0, subst_dir)
    import subst  # noqa: E402

    pack_opts = {
        "policy_version": build_vita_textures.TEXTURE_POLICY_VERSION,
        "max_world": max_world,
        "max_ui": max_ui,
        "lightmap_cap": lightmap_cap,
        "alpha8_cap": alpha8_cap,
        "lz4": lz4,
        "preswizzle_dxt": preswizzle_dxt,
    }

    if not force:
        existing = _pack_matches_unpacked(pack_dir, unpacked_dir, build_name, subst, **pack_opts)
        if existing is not None:
            m = existing["manifest"]
            sha = existing["digests"]["manifest.bin"]
            print(f"textures: reusing verified pack in {pack_dir} ({len(m.textures)} textures, sha256 {sha[:16]})")
            return existing

    res = build_vita_textures.build_pack(
        unpacked_dir,
        pack_dir,
        build_name,
        radical=radical,
        max_world=max_world,
        max_ui=max_ui,
        lightmap_cap=lightmap_cap,
        alpha8_cap=alpha8_cap,
        jobs=jobs,
        lz4=lz4,
        preswizzle_dxt=preswizzle_dxt,
    )
    if res["errors"]:
        sys.exit(f"texture pack build failed with {res['errors']} decode error(s)")
    verified = _pack_matches_unpacked(pack_dir, unpacked_dir, build_name, subst, **pack_opts)
    if verified is None:
        sys.exit(f"newly built texture pack in {pack_dir} failed verification")
    return verified


def maybe_build_shader_catalog(unpacked_dir: Path, schemas_dir: Path, radical: Path, out_file: Path,
                               dump_exe: Path | None = None) -> Path | None:
    catalog_py = radical / "tools" / "shader_catalog.py"
    if not catalog_py.is_file():
        return None
    if dump_exe is None:
        cand = radical / "build" / ("radical-dump.exe" if os.name == "nt" else "radical-dump")
        dump_exe = cand if cand.is_file() else None
    if dump_exe is None or not dump_exe.is_file():
        print("shaders: skipping radical-shaders.bin (radical-dump binary not found in Radical build/)", flush=True)
        return None
    out_file.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        sys.executable,
        "-I",
        str(catalog_py),
        str(unpacked_dir),
        "--schemas",
        str(schemas_dir),
        "--dump",
        str(dump_exe),
        "-o",
        str(out_file),
    ]
    subprocess.run(cmd, check=True)
    return out_file


def collect_staged_files(
    unpacked_dir: Path,
    game_data_dir: Path,
    pack_dir: Path | None,
    pack_info: dict | None,
    shader_catalog: Path | None,
    fmod_events: Path,
    subst_mod,
    *,
    use_bundle: bool = True,
):
    """Collects (source_path, stage_relative_path) pairs for `Data/`."""
    out = []
    skipped_bytes = 0

    if use_bundle:
        bundle_path = (game_data_dir / "data.unity3d").resolve(strict=True)
        out.append((bundle_path, "data.unity3d"))
        src_res = game_data_dir / "Resources"
        if src_res.is_dir():
            for item in sorted(src_res.iterdir()):
                if item.is_file():
                    out.append((item.resolve(strict=True), f"Resources/{item.name}"))
    else:
        skippable = set()
        if pack_info is not None:
            skippable = {s.lower() for s in pack_info["staging"].get("streams", ())}
        for dirpath, dirnames, filenames in os.walk(unpacked_dir):
            d = Path(dirpath)
            dirnames.sort()
            for name in sorted(filenames):
                if d == unpacked_dir and name.startswith("."):
                    continue
                src = d / name
                rel = src.relative_to(unpacked_dir).as_posix()
                if "/" not in rel and rel.lower() in skippable:
                    skipped_bytes += src.stat().st_size
                    continue
                out.append((src.resolve(strict=True), rel))

    if pack_info is not None and pack_dir is not None:
        m = pack_info["manifest"]
        folder = subst_mod.DEFAULT_FOLDER
        for cname, _ in m.containers:
            out.append(((pack_dir / cname).resolve(strict=True), f"{folder}/{cname}"))
        out.append(((pack_dir / "manifest.bin").resolve(strict=True), f"{folder}/manifest.bin"))
        out.append(((pack_dir / subst_mod.REQUIRED_NAME).resolve(strict=True), subst_mod.REQUIRED_NAME))

    if shader_catalog is not None and shader_catalog.is_file():
        out.append((shader_catalog.resolve(strict=True), "radical-shaders.bin"))

    streaming = game_data_dir / "StreamingAssets"
    if streaming.is_dir():
        for bank in sorted(streaming.rglob("*.bank")):
            if bank.is_file():
                rel = "StreamingAssets/" + bank.relative_to(streaming).as_posix()
                out.append((bank.resolve(strict=True), rel))

    out.append((fmod_events.resolve(strict=True), "StreamingAssets/events.json"))

    return out, skipped_bytes


def write_stage_dir(staging, stage_root: Path, data_entries, schema_files: list[Path], *, dry_run: bool = False):
    stage_root = stage_root.resolve()
    work_root = port.WORK.resolve()
    try:
        stage_root.relative_to(work_root)
    except ValueError:
        sys.exit(f"refusing to write stage outside {work_root}: {stage_root}")

    total_data = sum(src.stat().st_size for src, _ in data_entries)
    print(
        f"stage: {len(data_entries)} Data files ({total_data / 2**20:.1f} MiB) + "
        f"{', '.join(p.name for p in schema_files)} -> {stage_root}",
        flush=True,
    )
    if dry_run:
        return

    data_manifest = staging.manifest(data_entries)
    schema_entries = [(p, p.name) for p in schema_files]
    schema_manifest = staging.manifest(schema_entries)

    stage_root.parent.mkdir(parents=True, exist_ok=True)
    tmp = stage_root.parent / f".{stage_root.name}.tmp-{secrets.token_hex(6)}"
    backup = None
    try:
        tmp.mkdir(parents=False, exist_ok=False)
        data_dst = tmp / "Data"
        for src, rel in data_entries:
            dst = data_dst / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(src, dst)
        (data_dst / staging.MANIFEST).write_text(json.dumps(data_manifest, indent=1) + "\n", encoding="utf-8")
        (data_dst / staging.RECORD).write_text(data_manifest["digest"] + "\n", encoding="ascii", newline="\n")

        tt_dst = tmp / "typetrees"
        tt_dst.mkdir(parents=True, exist_ok=True)
        for sf in schema_files:
            shutil.copyfile(sf, tt_dst / sf.name)
        (tt_dst / staging.MANIFEST).write_text(json.dumps(schema_manifest, indent=1) + "\n", encoding="utf-8")
        (tt_dst / staging.RECORD).write_text(schema_manifest["digest"] + "\n", encoding="ascii", newline="\n")

        if stage_root.exists():
            backup = stage_root.parent / f".{stage_root.name}.old-{secrets.token_hex(6)}"
            os.replace(stage_root, backup)
        os.replace(tmp, stage_root)
        tmp = None
    except BaseException:
        if backup is not None and backup.exists() and not stage_root.exists():
            try:
                os.replace(backup, stage_root)
            except OSError:
                pass
        if tmp is not None and tmp.exists():
            shutil.rmtree(tmp, ignore_errors=True)
        raise
    else:
        if backup is not None and backup.exists():
            shutil.rmtree(backup, ignore_errors=True)

    print(
        f"staged {stage_root}: Data sha256 {data_manifest['digest'][:16]}, "
        f"typetrees sha256 {schema_manifest['digest'][:16]}",
        flush=True,
    )


# ---- Vita host (Vita3K) publishing ----

def publish_to_host(staging, radical, a, data, schemas):
    lc = _load_module(radical / "tools" / "local_config.py", "radical_local_config")
    root = lc.vita_root()
    port_dir = f"{root}/data/Vita3K/ux0/radical-data/{PORT_SUBDIR}"
    host = staging.Host(lc.vita_ssh(), port_dir, f"{root}/radical/locks/{LOCK_NAME}.lock")
    host.stage((data, f"{port_dir}/Data"), (schemas, f"{port_dir}/typetrees"),
               dry_run=a.dry_run, force=a.force, keep=a.keep)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0], allow_abbrev=False)
    ap.add_argument("--game", type=Path, help="SIGNALIS install folder (defaults to SIGNALIS_GAME / Steam)")
    ap.add_argument("--out", type=Path, default=STAGE_DEFAULT, help="local output staging folder under work/")
    ap.add_argument("--unpacked", type=Path, default=UNPACKED_DEFAULT, help="cached unpacked data.unity3d directory")
    ap.add_argument("--texture-pack", type=Path, default=TEXTURE_PACK_DEFAULT, help="texture-subst pack folder")
    ap.add_argument("--schemas", type=Path, default=port.SCHEMAS, help="type-tree schemas folder")
    ap.add_argument("--dump", type=Path, help="path to radical-dump executable for radical-shaders.bin")
    ap.add_argument("--max-world", type=int, default=build_vita_textures.VITA_MAX_WORLD)
    ap.add_argument("--max-ui", type=int, default=build_vita_textures.VITA_MAX_UI)
    ap.add_argument("--lightmap-cap", type=int, default=build_vita_textures.VITA_MAX_LIGHTMAP)
    ap.add_argument("--alpha8-cap", type=int, default=build_vita_textures.VITA_MAX_ALPHA8)
    ap.add_argument("--jobs", type=int, default=6)
    ap.add_argument("--loose", action="store_true", help="stage loose unpacked files instead of compact data.unity3d")
    ap.add_argument("--full", action="store_true", help="omit texture-subst pack")
    ap.add_argument("--no-preswizzle-dxt", action="store_true", help="disable GXM DXT pre-swizzling")
    ap.add_argument("--no-lz4", action="store_true", help="disable LZ4 compression in texture pack")
    ap.add_argument("--publish-host", action="store_true", help="publish staged data to the configured Vita host (Vita3K)")
    ap.add_argument("--console", metavar="HOST", help="publish staged data directly to a PS Vita console under lock")
    ap.add_argument("--probe", action="store_true", help="with --console --dry-run, check staged files over FTP")
    ap.add_argument("--only", choices=CONSOLE_PARTS, help=argparse.SUPPRESS)
    ap.add_argument("--keep", type=int, default=KEEP, help="number of published versions to keep")
    ap.add_argument("--force", action="store_true", help="force re-unpack, texture rebuild, and upload")
    ap.add_argument("--dry-run", action="store_true", help="prepare assets locally and report the plan without publishing")
    a = ap.parse_args(argv)

    if a.probe and not (a.console and a.dry_run):
        sys.exit("--probe is for --console --dry-run")
    if a.only and not a.console:
        sys.exit("--only is for --console")
    if a.keep < 1:
        sys.exit("--keep must be at least 1")
    if a.publish_host and a.console:
        sys.exit("--publish-host and --console cannot be combined")

    radical = locate.radical(needs=("pipeline", "vita_target", "vita_staging", "texture_subst"), exe=False)
    sys.path.insert(0, str(radical / "tools" / "recovered"))
    sys.path.insert(0, str(radical / "tools" / "texture-subst"))
    sys.path.insert(0, str(radical / "tools" / "vita"))
    import vita_staging as staging
    import build as rec_build  # noqa: E402
    import pack as packs  # noqa: E402
    import subst  # noqa: E402

    game = (a.game or port.installed_game()).resolve()
    pack_obj = packs.load(port.PACK, env=dict(os.environ, RADICAL_ROOT=str(radical)))
    try:
        checked = rec_build.check_game(game, pack_obj)
    except rec_build.Refused as e:
        sys.exit(str(e))
    build_name = checked.build
    print(f"build identity: {build_name} ({game})", flush=True)

    game_data = game / "SIGNALIS_Data"
    bundle_path = game_data / "data.unity3d"
    if not bundle_path.is_file():
        sys.exit(f"missing {bundle_path}")

    schema_files = ensure_schemas(radical, a.schemas)
    data_entries = []
    if a.only != "schemas":
        unpacked_dir = unpack_data_bundle(bundle_path, a.unpacked, radical, force=a.force)
        _sync_loose_resources(game_data, unpacked_dir)

        pack_info = None
        if not a.full:
            pack_info = ensure_texture_pack(
                unpacked_dir,
                a.texture_pack.resolve(),
                build_name,
                radical,
                max_world=a.max_world,
                max_ui=a.max_ui,
                lightmap_cap=a.lightmap_cap,
                alpha8_cap=a.alpha8_cap,
                jobs=a.jobs,
                lz4=not a.no_lz4,
                preswizzle_dxt=not a.no_preswizzle_dxt,
                force=a.force,
            )

        catalog_path = maybe_build_shader_catalog(
            unpacked_dir,
            a.schemas.resolve(),
            radical,
            port.WORK / "radical-shaders.bin",
            dump_exe=a.dump,
        )

        bundle_sha = (unpacked_dir / UNPACK_STAMP).read_text(encoding="ascii").strip()
        fmod_events = port.ensure_fmod_events(radical, game, bundle_sha=bundle_sha)
        data_entries, skipped_bytes = collect_staged_files(
            unpacked_dir,
            game_data,
            a.texture_pack.resolve() if not a.full else None,
            pack_info,
            catalog_path,
            fmod_events,
            subst,
            use_bundle=not a.loose,
        )
        first_use = port.WORK / "radical-first-use.txt"
        first_use.write_bytes(vita_first_use.manifest(*vita_first_use.scan(unpacked_dir)))
        data_entries.append((first_use, first_use.name))
        if skipped_bytes:
            print(f"slim: omitted {skipped_bytes / 2**20:.1f} MiB of skippable .resS streams", flush=True)

    if a.console or a.publish_host:
        schemas = [(p.resolve(strict=True), p.name) for p in schema_files]
        if a.publish_host:
            publish_to_host(staging, radical, a, data_entries, schemas)
            return 0
        selected = [a.only] if a.only else CONSOLE_PARTS
        if not staging.inside_lock() and (not a.dry_run or a.probe):
            staging.locked_parts(a.console, __file__, sys.argv[1:] if argv is None else argv, selected, CONSOLE_OWNER)
            return 0
        parts = {"data": (data_entries, f"{CONSOLE_PORT_DEST}/Data"),
                 "schemas": (schemas, f"{CONSOLE_PORT_DEST}/typetrees")}
        staging.console_stage(a.console, [parts[k] for k in selected], owner=CONSOLE_OWNER,
                              dry_run=a.dry_run, probe=a.probe, force=a.force, keep=a.keep)
        return 0

    write_stage_dir(staging, a.out, data_entries, schema_files, dry_run=a.dry_run)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
