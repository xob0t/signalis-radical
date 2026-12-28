"""Prepares and publishes SIGNALIS's PS Vita data (`Data/` + `typetrees/`) for Vita3K and real PS Vita consoles.

Adapted from xob0t/rubinite-radical and xob0t/superhot-radical `scripts/vita/stage_data.py` (MIT, (c) 2026 xob0t)
for SIGNALIS's single-bundle `SIGNALIS_Data/data.unity3d` layout (keeping the Steam install 100% read-only):

1. Verifies build identity against `recovered/game-pack.json` before reading game files.
2. Incrementally unpacks `SIGNALIS_Data/data.unity3d` into `work/unpacked-data/` (cached by SHA-256) so
   `tools/build_vita_textures.py` and `radical/tools/shader_catalog.py` can build the pre-swizzled DXT/ETC1
   texture substitution pack (`work/textures/pack`, ~39.6 MiB for all 1,685 textures) and `radical-shaders.bin`.
3. Collects the staged `Data/` tree:
   - Default compact bundle mode (`--bundle`): ships `data.unity3d` (581.8 MiB) + `Resources/unity default resources`
     + `radical-textures/` (39.6 MiB) + `radical-textures.required` + `radical-shaders.bin` + `StreamingAssets/*.bank`
     + `StreamingAssets/events.json` (~921 MiB total, 22 files — over 2x smaller than loose unpacked files and faster
     to load & FTP to `ux0:`).
   - Loose mode (`--loose`): ships unpacked files omitting skippable `.resS` streams.
4. Generates `2020.3.36f1.bin` + `2020.3.34f1.bin` type-tree schemas and either:
   - writes locally to `work/vita-stage/` (default),
   - publishes versioned folders + `stage.request` to the configured Vita host (`--publish-host`, under flock), or
   - publishes directly to a real PS Vita console (`--console <HOST>`, strictly under Radical's per-console lock).

    python -I scripts/vita/stage_data.py [--publish-host | --console <HOST>] [--loose] [--full] [--dry-run] [--force]
"""

import argparse
import ftplib
import functools
import hashlib
import importlib.util
import io
import json
import os
import posixpath
import secrets
import shlex
import shutil
import subprocess
import sys
import tarfile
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

RECORD = ".radical-stage"
MANIFEST = ".radical-stage.json"
UNITY_VERSION = port.UNITY_VERSION
UNPACKED_DEFAULT = port.WORK / "unpacked-data"
TEXTURE_PACK_DEFAULT = port.WORK / "textures" / "pack"
STAGE_DEFAULT = port.WORK / "vita-stage"
FMOD_EVENTS = port.WORK / "fmod" / "events.json"
UNPACK_STAMP = ".source-sha256"

LOCK_NAME = "stage-signalis"
PORT_SUBDIR = "signalis"
CONSOLE_PORT_DEST = "ux0:radical-data/signalis"
CONSOLE_OWNER = "signalis-radical scripts/vita/stage_data.py"
CONSOLE_MARGIN = 256 << 20
CONSOLE_CLUSTER = 128 << 10
CONSOLE_PARTS = ("data", "schemas")
LOCK_RECEIPTS = ("RADICAL_LOCKS", "RUB_LOCKS")
KEEP = 2

VERIFY_FN = r"""
import hashlib, json, os, sys
def verify(d):
    try:
        m = json.load(open(os.path.join(d, ".radical-stage.json")))
    except (OSError, ValueError):
        return "no readable manifest"
    files = m.get("files") if isinstance(m, dict) else None
    if (not isinstance(files, list) or not isinstance(m.get("digest"), str) or not m["digest"] or
            not all(isinstance(f, dict) and isinstance(f.get("name"), str) and type(f.get("size")) is int and
                    isinstance(f.get("sha256"), str) for f in files)):
        return "a malformed manifest"
    want = {f["name"]: f for f in files}
    have = set()
    for root, dirs, fnames in os.walk(d):
        for n in fnames:
            rel = os.path.relpath(os.path.join(root, n), d).replace(os.sep, "/")
            if rel not in (".radical-stage.json", ".radical-stage"):
                have.add(rel)
    bad = sorted(have ^ set(want))
    for name, f in want.items():
        p = os.path.join(d, name)
        if name in have and (os.path.islink(p) or os.path.getsize(p) != f["size"]):
            bad.append(name)
        elif name in have:
            h = hashlib.sha256()
            with open(p, "rb") as fh:
                for chunk in iter(lambda: fh.read(1 << 20), b""):
                    h.update(chunk)
            if h.hexdigest() != f["sha256"]:
                bad.append(name)
    if bad:
        return "staged copy differs from its manifest: " + ", ".join(bad[:10])
    with open(os.path.join(d, ".radical-stage"), "w") as fh:
        fh.write(m["digest"] + "\n")
    return None
"""

VERIFY = VERIFY_FN + r"""
why = verify(sys.argv[1])
if why:
    print(why)
    sys.exit(1)
"""

PUBLISH = VERIFY_FN + r"""
import fcntl, re, secrets, shutil, signal
signal.signal(signal.SIGHUP, signal.SIG_IGN)
signal.signal(signal.SIGPIPE, signal.SIG_IGN)
a = json.loads(sys.argv[1])
out = []
def say(line):
    out.append(line)
def record(d):
    try:
        return open(os.path.join(d, ".radical-stage")).read().strip()
    except OSError:
        return ""
def remove_free(path):
    fd = os.open(path + ".hold", os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o644)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            say("kept " + os.path.basename(path) + ": a run holds it")
            return
        shutil.rmtree(path)
        os.unlink(path + ".hold")
        say("removed " + os.path.basename(path))
    finally:
        os.close(fd)
def finish(code):
    try:
        print("\n".join(out), flush=True)
    except OSError:
        pass
    sys.exit(code)

chosen = {}
for e in a["entries"]:
    dest, digest, tmp, key = e["dest"], e["digest"], e["tmp"], e["key"]
    parent, base = os.path.dirname(dest), os.path.basename(dest)
    os.makedirs(parent, exist_ok=True)
    pat = re.compile(re.escape(base) + r"\.v-" + digest[:16] + r"(\.r[0-9a-f]{12})?$")
    cands = sorted(n for n in os.listdir(parent) if pat.match(n) and os.path.isdir(os.path.join(parent, n))
                   and not os.path.islink(os.path.join(parent, n)))
    if tmp:
        for c in cands:
            why = verify(os.path.join(parent, c))
            if why is None:
                chosen[key] = c
                break
            say(c + " on Vita host failed verify (" + why + ")")
            try:
                os.unlink(os.path.join(parent, c, ".radical-stage"))
            except OSError:
                pass
        if key in chosen:
            shutil.rmtree(tmp)
            say("verified existing " + chosen[key])
        else:
            name = base + ".v-" + digest[:16]
            if os.path.lexists(os.path.join(parent, name)):
                name += ".r" + secrets.token_hex(6)
            os.rename(tmp, os.path.join(parent, name))
            chosen[key] = name
            say("installed " + name)
    else:
        for c in cands:
            if record(os.path.join(parent, c)) == digest:
                chosen[key] = c
                break
        if key not in chosen:
            say("no verified " + base + ".v-" + digest[:16] + " on Vita host; pass --force")
            finish(3)

req = a["request"]
os.makedirs(os.path.dirname(req), exist_ok=True)
tmp_req = req + ".tmp-" + str(os.getpid())
with open(tmp_req, "w") as fh:
    fh.write("# scripts/vita/stage_data.py (signalis-radical): staged versions\n")
    for e in a["entries"]:
        rel = os.path.relpath(os.path.join(os.path.dirname(e["dest"]), chosen[e["key"]]), a["root"])
        fh.write(e["key"] + " " + a["ux0"] + rel + "\n")
    fh.flush()
    os.fsync(fh.fileno())
os.rename(tmp_req, req)
say("requested " + ", ".join(e["key"] + " " + chosen[e["key"]] for e in a["entries"]))

for e in a["entries"]:
    dest = e["dest"]
    new = dest + ".link-new"
    if os.path.lexists(new):
        os.unlink(new)
    os.symlink(chosen[e["key"]], new)
    if os.path.isdir(dest) and not os.path.islink(dest):
        os.rename(dest, dest + ".v-old-" + str(os.getpid()))
    os.rename(new, dest)

for e in a["entries"]:
    dest, key = e["dest"], e["key"]
    parent, base = os.path.dirname(dest), os.path.basename(dest)
    vers = [n for n in os.listdir(parent) if n.startswith(base + ".v-") and not n.endswith(".hold")
            and ".tmp-" not in n and os.path.isdir(os.path.join(parent, n)) and not os.path.islink(os.path.join(parent, n))]
    vers.sort(key=lambda n: os.path.getmtime(os.path.join(parent, n)), reverse=True)
    others = [n for n in vers if n != chosen[key]]
    unverified = [n for n in others if not record(os.path.join(parent, n))]
    verified = [n for n in others if n not in unverified]
    for n in unverified + verified[a["keep"] - 1:]:
        remove_free(os.path.join(parent, n))
finish(0)
"""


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
                with ufs.open_entry(entry) as src, open(dst, "wb") as out:
                    while True:
                        chunk = src.read(1 << 20)
                        if not chunk:
                            break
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
    fmod_events: Path | None,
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

    if fmod_events is not None and fmod_events.is_file():
        out.append((fmod_events.resolve(strict=True), "StreamingAssets/events.json"))

    return out, skipped_bytes


def build_manifest(files):
    entries = [{"name": rel, "size": src.stat().st_size, "sha256": file_sha256(src)} for src, rel in files]
    h = hashlib.sha256()
    for e in entries:
        h.update(f"{e['name']}\0{e['size']}\0{e['sha256']}\n".encode("utf-8"))
    return {"digest": h.hexdigest(), "files": entries}


def write_stage_dir(stage_root: Path, data_entries, schema_files: list[Path], *, dry_run: bool = False):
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

    data_manifest = build_manifest(data_entries)
    schema_entries = [(p, p.name) for p in schema_files]
    schema_manifest = build_manifest(schema_entries)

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
        (data_dst / MANIFEST).write_text(json.dumps(data_manifest, indent=1) + "\n", encoding="utf-8")
        (data_dst / RECORD).write_text(data_manifest["digest"] + "\n", encoding="ascii", newline="\n")

        tt_dst = tmp / "typetrees"
        tt_dst.mkdir(parents=True, exist_ok=True)
        for sf in schema_files:
            shutil.copyfile(sf, tt_dst / sf.name)
        (tt_dst / MANIFEST).write_text(json.dumps(schema_manifest, indent=1) + "\n", encoding="utf-8")
        (tt_dst / RECORD).write_text(schema_manifest["digest"] + "\n", encoding="ascii", newline="\n")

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

def _host_cfg(radical: Path):
    lc = _load_module(radical / "tools" / "local_config.py", "radical_local_config")
    ssh_host = lc.vita_ssh()
    root = lc.vita_root()
    ux0 = f"{root}/data/Vita3K/ux0"
    port_dir = f"{ux0}/radical-data/{PORT_SUBDIR}"
    return ssh_host, root, ux0, port_dir, f"{port_dir}/stage.request"


def _ssh(host: str, cmd: str, check: bool = True):
    r = subprocess.run(["ssh", host, cmd], capture_output=True)
    if check and r.returncode != 0:
        sys.exit(f"ssh {host}: exit {r.returncode}: {r.stderr.decode('utf-8', 'replace').strip()}")
    return r


def _on_host(host: str, remote: str, digest: str) -> bool:
    check_py = (
        f"import os,re,sys; p,b=os.path.dirname({remote!r}),os.path.basename({remote!r}); "
        f"pat=re.compile(re.escape(b)+r'\\.v-'+{digest[:16]!r}+r'(\\.r[0-9a-f]{{12}})?$'); "
        f"ok=os.path.isdir(p) and any(pat.match(n) and os.path.isfile(os.path.join(p,n,'.radical-stage')) and "
        f"open(os.path.join(p,n,'.radical-stage')).read().strip()=={digest!r} for n in os.listdir(p)); "
        f"sys.exit(0 if ok else 1)"
    )
    return _ssh(host, f"python3 -c {shlex.quote(check_py)}", check=False).returncode == 0


def _send_host(host: str, files, remote: str, key: str, dry_run: bool, force: bool):
    total = sum(f.stat().st_size for f, _ in files)
    print(f"hashing {len(files)} files ({total / 2**20:.1f} MiB) for {key}...", flush=True)
    m = build_manifest(files)
    want = m["digest"]
    entry = {"key": key, "dest": remote, "digest": want, "tmp": ""}
    if not force and _on_host(host, remote, want):
        print(f"host: {key} already verified ({want[:16]})", flush=True)
        return None if dry_run else entry
    print(f"host: sending {len(files)} files ({total / 2**20:.1f} MiB) -> {remote} ({want[:16]})", flush=True)
    if dry_run:
        return None
    tmp = f"{remote}.v-{want[:16]}.tmp-{secrets.token_hex(6)}"
    proc = subprocess.Popen(
        ["ssh", host, f"mkdir -p {shlex.quote(tmp)} && tar xzf - -C {shlex.quote(tmp)}"],
        stdin=subprocess.PIPE,
    )
    with tarfile.open(fileobj=proc.stdin, mode="w|gz", compresslevel=1) as tar:
        for f, name in files:
            tar.add(str(f), arcname=name, recursive=False)
        data = json.dumps(m).encode("utf-8")
        info = tarfile.TarInfo(MANIFEST)
        info.size = len(data)
        tar.addfile(info, io.BytesIO(data))
    proc.stdin.close()
    if proc.wait() != 0:
        _ssh(host, f"rm -rf {shlex.quote(tmp)}", check=False)
        sys.exit(f"ssh upload failed (exit {proc.returncode})")
    vr = subprocess.run(["ssh", host, f"python3 -c {shlex.quote(VERIFY)} {shlex.quote(tmp)}"])
    if vr.returncode != 0:
        _ssh(host, f"rm -rf {shlex.quote(tmp)}", check=False)
        sys.exit("host verification failed; nothing replaced")
    entry["tmp"] = tmp
    return entry


def publish_to_host(radical: Path, data_entries, schema_files: list[Path], *, dry_run: bool, force: bool, keep: int):
    host, root, ux0, port_dir, req = _host_cfg(radical)
    schema_entries = [(p.resolve(strict=True), p.name) for p in schema_files]
    e_schemas = _send_host(host, schema_entries, f"{port_dir}/typetrees", "schemas", dry_run, force)
    e_data = _send_host(host, data_entries, f"{port_dir}/Data", "data", dry_run, force)
    if dry_run:
        return
    lock = f"{root}/radical/locks/{LOCK_NAME}.lock"
    payload = json.dumps({
        "entries": [e_data, e_schemas],
        "request": req,
        "root": ux0,
        "ux0": "ux0:",
        "keep": keep,
    })
    cmd = (
        f"mkdir -p {shlex.quote(os.path.dirname(lock))} && "
        f"flock {shlex.quote(lock)} python3 -c {shlex.quote(PUBLISH)} {shlex.quote(payload)}"
    )
    r = _ssh(host, cmd, check=True)
    out = (r.stdout + r.stderr).decode("utf-8", "replace").strip()
    if out:
        print(out, flush=True)


# ---- Real PS Vita console publishing (--console HOST) ----

@functools.lru_cache(maxsize=None)
def _console_device(radical: Path):
    return _load_module(radical / "tools" / "vita-console" / "device.py", "radical_vita_console_device")


def _inside_lock() -> bool:
    return any("vita-device" in (os.environ.get(v) or "").split(",") for v in LOCK_RECEIPTS)


def _console_tree(c, device, folder: str, rel: str = "") -> dict[str, int]:
    out = {}
    for name, is_dir, size in c.listing(f"{folder}/{rel}" if rel else folder) or []:
        if not device.plain_name(name):
            sys.exit(f"{folder}/{rel}: non-plain entry {name!r}")
        sub = f"{rel}/{name}" if rel else name
        if is_dir:
            out.update(_console_tree(c, device, folder, sub))
        else:
            out[sub] = size
    return out


def _console_upload(c, files, folder: str, sizes: dict[str, int]):
    made, sent, total, t0, shown = set(), 0, sum(sizes[n] for _, n in files), time.time(), 0
    for f, name in files:
        parent = posixpath.dirname(name)
        if parent not in made:
            c.mkdirs(f"{folder}/{parent}" if parent else folder)
            made.add(parent)
        for attempt in (1, 2):
            try:
                c.put(f, f"{folder}/{name}", blocksize=1 << 20)
                break
            except (OSError, EOFError, ftplib.Error) as e:
                if attempt == 2:
                    sys.exit(f"sending {name} to console failed twice: {e}")
                c.close()
        sent += sizes[name]
        if sent - shown >= 64 << 20 or sent == total:
            shown = sent
            dt = max(time.time() - t0, 0.001)
            print(f"  {sent / 2**20:.0f} / {total / 2**20:.0f} MiB ({sent / 2**20 / dt:.2f} MiB/s)", flush=True)


def _console_check(m, device, tree_hashes, manifest_bytes):
    want = {e["name"]: e for e in m["files"]}
    have = dict(tree_hashes)
    meta = have.pop(MANIFEST, None)
    for own in (RECORD, device.OWNER_FILE):
        have.pop(own, None)
    bad = sorted(set(have) ^ set(want))
    for name, e in want.items():
        if name in have and have[name] != (e["size"], e["sha256"]):
            bad.append(name)
    if meta != (len(manifest_bytes), hashlib.sha256(manifest_bytes).hexdigest()):
        bad.append(MANIFEST)
    return bad


def _console_send(c, device, files, dest: str, dry_run: bool, force: bool, keep: int):
    total = sum(f.stat().st_size for f, _ in files)
    print(f"hashing {len(files)} files ({total / 2**20:.1f} MiB) for {dest}...", flush=True)
    m = build_manifest(files)
    want = m["digest"]
    if c is None:
        print(f"dry-run: {len(files)} files ({total / 2**20:.1f} MiB) -> {dest} ({want[:16]})")
        return
    have = (c.get_or_none(f"{dest}/{RECORD}") or b"").decode("utf-8", "replace").strip()
    if have == want and not force:
        want_sizes = {e["name"]: e["size"] for e in m["files"]}
        tree = _console_tree(c, device, dest)
        for own in (RECORD, MANIFEST, device.OWNER_FILE):
            tree.pop(own, None)
        if tree == want_sizes:
            print(f"console: {dest} already staged ({want[:16]})", flush=True)
            return
    tmp = f"{dest}.v-{want[:16]}.tmp-console"
    sizes = {e["name"]: e["size"] for e in m["files"]}
    there = _console_tree(c, device, tmp)
    todo = [(f, n) for f, n in files if there.get(n) != sizes[n]]
    need = sum(sizes[n] for _, n in todo) + CONSOLE_CLUSTER * len(todo) + CONSOLE_MARGIN
    if dry_run:
        print(f"dry-run: {len(todo)}/{len(files)} files to send, needs {need / 2**20:.0f} MiB on ux0:")
        return
    mx, free, how = c.df("ux0:")
    print(
        f"console: {len(todo)}/{len(files)} files ({total / 2**20:.1f} MiB) -> {dest}; "
        f"ux0: free {free / 2**20:.0f} MiB / {mx / 2**30:.1f} GiB ({how}), need {need / 2**20:.0f} MiB",
        flush=True,
    )
    if free < need:
        sys.exit(f"not enough room on ux0: {free / 2**20:.0f} MiB free, {need / 2**20:.0f} MiB needed")
    c.mkdirs(tmp)
    c.put_bytes(device.owner_marker(CONSOLE_OWNER, want), f"{tmp}/{device.OWNER_FILE}")
    _console_upload(c, todo, tmp, sizes)
    meta = json.dumps(m).encode("utf-8")
    c.put_bytes(meta, f"{tmp}/{MANIFEST}")
    seconds = int(total / (2 << 20)) + 600
    for attempt in (1, 2):
        hashes, _, secs = c.hash(tmp, seconds=seconds)
        bad = _console_check(m, device, hashes, meta)
        print(f"  hashed on console: {len(hashes)} files in {secs:.1f} s; {len(bad)} differ", flush=True)
        if not bad:
            break
        if attempt == 2:
            device.remove_tree(c, tmp)
            sys.exit(f"console verify failed twice ({', '.join(bad[:10])})")
        by_name = {n: f for f, n in files}
        _console_upload(c, [(by_name[n], n) for n in bad if n in by_name], tmp, sizes)
        if MANIFEST in bad:
            c.put_bytes(meta, f"{tmp}/{MANIFEST}")
    c.put_bytes((want + "\n").encode(), f"{tmp}/{RECORD}")
    device.publish(c, dest, tmp, want, RECORD, CONSOLE_OWNER, keep)


def publish_to_console(radical: Path, host: str, a, data_entries, schema_files: list[Path]):
    device = _console_device(radical)
    if not _inside_lock() and not a.dry_run:
        lock_py = radical / "tools" / "vita-console" / "lock.py"
        env = device.wrapper_env(host)
        for part in [a.only] if a.only else CONSOLE_PARTS:
            cmd = [
                sys.executable, "-I", str(lock_py), "run", "vita-device",
                f"signalis-radical stage_data: {part}", "--wait", "3600", "--",
                sys.executable, "-I", str(Path(__file__).resolve()),
                "--console", host, "--only", part, "--keep", str(a.keep),
            ]
            if a.game:
                cmd += ["--game", str(a.game.resolve())]
            if a.loose:
                cmd.append("--loose")
            if a.full:
                cmd.append("--full")
            if a.force:
                cmd.append("--force")
            rc = subprocess.run(cmd, env=env).returncode
            if rc != 0:
                sys.exit(f"console staging {part} failed (exit {rc})")
        return

    parts = {
        "data": (data_entries, f"{CONSOLE_PORT_DEST}/Data"),
        "schemas": ([(p.resolve(strict=True), p.name) for p in schema_files], f"{CONSOLE_PORT_DEST}/typetrees"),
    }
    selected = [parts[k] for k in CONSOLE_PARTS if not a.only or k == a.only]
    c = None if a.dry_run else device.Console(host)
    try:
        if c is not None:
            device.reconcile(c)
        for files, dest in selected:
            _console_send(c, device, files, dest, a.dry_run, a.force, a.keep)
    finally:
        if c is not None:
            c.close()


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
    ap.add_argument("--only", choices=CONSOLE_PARTS, help=argparse.SUPPRESS)
    ap.add_argument("--keep", type=int, default=KEEP, help="number of published versions to keep")
    ap.add_argument("--force", action="store_true", help="force re-unpack, texture rebuild, and upload")
    ap.add_argument("--dry-run", action="store_true", help="compute plan without writing or uploading")
    a = ap.parse_args(argv)

    if a.publish_host and a.console:
        sys.exit("--publish-host and --console cannot be combined")

    radical = locate.radical(needs=("pipeline", "vita_target", "texture_subst"), exe=False)
    sys.path.insert(0, str(radical / "tools" / "recovered"))
    sys.path.insert(0, str(radical / "tools" / "texture-subst"))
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

        fmod_events = FMOD_EVENTS if FMOD_EVENTS.is_file() else None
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
        if skipped_bytes:
            print(f"slim: omitted {skipped_bytes / 2**20:.1f} MiB of skippable .resS streams", flush=True)

    if a.publish_host:
        publish_to_host(radical, data_entries, schema_files, dry_run=a.dry_run, force=a.force, keep=a.keep)
        return 0

    if a.console:
        publish_to_console(radical, a.console, a, data_entries, schema_files)
        return 0

    write_stage_dir(a.out, data_entries, schema_files, dry_run=a.dry_run)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
