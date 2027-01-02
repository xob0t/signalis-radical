"""Builds SIGNALIS's PS Vita texture substitution pack (Radical texture_subst API 3, GXM pre-swizzled DXT + LZ4).

Adapted from xob0t/superhot-radical/tools/build_vita_textures.py (MIT, (c) 2026 xob0t) and tuned for
SIGNALIS's uncompressed RGB24/RGBA32 asset profile on PowerVR SGX543MP4+ (74 MiB CDRAM):
- Colour-grading LUT strips (256x16, 1024x32, 4096x64) stay lossless RGBA8 at native size.
- Small pixel-art / point-filtered textures (<= 64x64) and tiny textures (< 4 px) stay lossless RGBA8.
- Larger non-POT Point-filtered Clamp single-mip UI/pixel-art textures (<= --max-ui, including all
  286 640x360 full-screen artworks like Title, dossiers, notes, and cutscenes) stay at exact native
  non-POT resolution: lossless P4_ABGR (<= 16 colors), lossless P8_ABGR (<= 256 colors), lossless
  RGBA8 (> 256 colors with partial alpha, preserving smooth gradients and alpha-cutoff fidelity), or
  weighted median-cut quantized P8_ABGR (> 256 colors with opaque/binary alpha) instead of
  nearest-downscaling to 512x256 DXT (which drops 20% of columns and 29% of rows). Repeat-wrapped,
  mipmapped, bilinear, and normal-map textures remain POT DXT so SGX543 wrap/filter/mip hardware
  constraints are preserved.
- Alpha8 / R8 font atlases (including 2048x2048 CJK SDF and Point-filtered bitmap atlases) cap at
  --alpha8-cap (default 1024) in native A8/R8 using BOX filtering for Point-filtered bitmap fonts.
- Normal maps (*_NRM / *normal* / *bump*) encode to DXT5 capped at --max-world (default 512) with
  straight-alpha resizing and mip generation (never premultiplied) to preserve DXT5nm channels.
- Baked lightmaps (Lightmap-*_comp_light / _comp_dir) encode to DXT5 capped at --lightmap-cap (512).
- Key UI / closeup / title / cutscene / atlas textures cap at --max-ui (default 1024) POT.
- All other world textures transcode uncompressed RGB24 -> DXT1 and RGBA32/ARGB32 -> DXT1/DXT1A/DXT5,
  capped at --max-world (default 512) POT, pre-swizzled for Vita GXM (--preswizzle-dxt, on by default).

    python -I tools/build_vita_textures.py [--data work/unpacked-data] [--game <SIGNALIS folder>]
        [--out work/textures/pack] [--max-world 512] [--max-ui 1024] [--lightmap-cap 512]
        [--alpha8-cap 1024] [--jobs 6] [--only REGEX] [--preswizzle-dxt | --no-preswizzle-dxt] [--no-lz4]
"""

import argparse
import hashlib
import json
import math
import re
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "scripts"))

VITA_MAX_WORLD = 512
VITA_MAX_UI = 1024
VITA_MAX_LIGHTMAP = 512
VITA_MAX_ALPHA8 = 1024
LOSSLESS_SMALL_POINT_PIXELS = 64 * 64
BINARY_PARTIAL = 0.001
# Bump whenever conversion rules change so scripts/vita/stage_data.py invalidates older packs.
TEXTURE_POLICY_VERSION = 3

TF_ALPHA8, TF_RGB24, TF_RGBA32, TF_ARGB32, TF_BC6H, TF_R8 = 1, 3, 4, 5, 24, 63
LUT_SIDES = (16, 32, 64)
POINT = 0
REPEAT = 0
CLAMP = 1

LIGHTMAP_RE = re.compile(r"^Lightmap-\d+_comp_(?:light|dir)$", re.IGNORECASE)
NORMAL_RE = re.compile(r"(?:_nrm$|_normal|normal|bump)", re.IGNORECASE)
UI_CLOSEUP_RE = re.compile(
    r"(?:^_|closeup|eyecloseup|splash|disclaimer|menu|title|hud|ui_|_ui|logo|portrait|photo|"
    r"note|doc|letter|keypad|cryppad|screen|monitor|terminal|radio|inventory|cursor|icon|"
    r"button|atlas|spritesheet|background|cutscene|ending|intro|credit|map|polaroid|card|"
    r"^PEN_Code_Room(?:_emit)?$)",
    re.IGNORECASE,
)


def is_normal_map(name: str) -> bool:
    """Return True if `name` is a normal/bump map (must use straight-alpha resize & mips)."""
    return bool(NORMAL_RE.search(name))


def is_ui_or_closeup(name: str, width: int, height: int) -> bool:
    """Return True if texture should use the higher --max-ui cap instead of --max-world."""
    if UI_CLOSEUP_RE.search(name):
        return True
    # SIGNALIS uses 640x360 and 1280x720 screens for UI/cutscene artwork.
    if (width, height) in ((640, 360), (1280, 720), (1280, 512)):
        return True
    return False


def nearest_pot(n, limit):
    """Nearest power of two on a log scale, capped at limit."""
    return min(limit, 1 << max(0, round(math.log2(max(1, n)))))


def fit(width, height, size):
    """Scale to at most `size` on the longer side while preserving aspect ratio."""
    scale = min(1.0, size / max(width, height))
    return max(1, round(width * scale)), max(1, round(height * scale))


def pot(width, height, limit):
    cap = 1 << int(math.log2(max(1, limit)))
    return nearest_pot(width, cap), nearest_pot(height, cap)


def _mips(w, h, wanted):
    if not wanted or (w & (w - 1)) or (h & (h - 1)):
        return 1
    return max(w, h).bit_length()


def alpha_kind(rgba):
    """'opaque', 'binary' (<= 0.1% partial alpha texels), or 'partial'."""
    a = rgba[..., 3]
    if (a == 255).all():
        return "opaque"
    visible = int((a > 0).sum())
    if visible and int(((a > 0) & (a < 255)).sum()) <= BINARY_PARTIAL * visible:
        return "binary"
    return "partial"


def resample(rgba, width, height, point=False, *, texture_format=None, premultiply_alpha=True):
    """Resample (h, w, 4) uint8 bottom-first RGBA to width x height."""
    import numpy as np
    from PIL import Image

    if rgba.shape[1] == width and rgba.shape[0] == height:
        return rgba
    image = Image.fromarray(np.ascontiguousarray(rgba), "RGBA")
    if point and texture_format in (TF_ALPHA8, TF_R8):
        image = image.resize((width, height), Image.Resampling.BOX)
    elif point:
        image = image.resize((width, height), Image.Resampling.NEAREST)
    elif not premultiply_alpha:
        channels = [
            np.asarray(image.getchannel(c).resize((width, height), Image.Resampling.LANCZOS), dtype=np.uint8)
            for c in range(4)
        ]
        return np.ascontiguousarray(np.stack(channels, axis=-1))
    else:
        image = image.convert("RGBa").resize((width, height), Image.Resampling.LANCZOS).convert("RGBA")
    return np.ascontiguousarray(np.asarray(image))


def _downsample_straight(rgba):
    """Half the size (at least 1), box filtered per channel on straight alpha."""
    import numpy as np

    h, w = rgba.shape[:2]
    nh, nw = max(1, h // 2), max(1, w // 2)
    a = rgba.astype(np.float32)
    a = a[: nh * (h // nh), : nw * (w // nw)].reshape(nh, h // nh, nw, w // nw, 4).mean(axis=(1, 3))
    return np.clip(a + 0.5, 0, 255).astype(np.uint8)


def _is_pot(n: int) -> bool:
    return n > 0 and (n & (n - 1)) == 0


def _count_unique_colors(rgba) -> int:
    """Unique RGBA8 colors after normalizing alpha == 0 pixels to (0, 0, 0, 0) (matches subst.count_unique_colors)."""
    import numpy as np

    a = np.ascontiguousarray(rgba, dtype=np.uint8)
    if (a[..., 3] == 0).any():
        a = a.copy()
        a[a[..., 3] == 0] = 0
    return int(np.unique(a.view("<u4")[..., 0]).size)


def encode_mip_chain(subst_mod, rgba, fmt, mips, *, premultiply_alpha=True, quantize_palette=False):
    """Encode `mips` levels using `subst_mod`, preserving straight alpha when `premultiply_alpha=False`."""
    if fmt == subst_mod.P4_ABGR:
        return subst_mod.encode_paletted(rgba, bits=4, quantize=quantize_palette)
    if fmt == subst_mod.P8_ABGR:
        return subst_mod.encode_paletted(rgba, bits=8, quantize=quantize_palette)
    if premultiply_alpha:
        return subst_mod.mip_chain(rgba, fmt, mips)
    import inspect

    if "premultiply_alpha" in inspect.signature(subst_mod.mip_chain).parameters:
        return subst_mod.mip_chain(rgba, fmt, mips, premultiply_alpha=False)
    out, level = [], rgba
    for m in range(mips):
        if m:
            level = _downsample_straight(level)
        out.append(subst_mod.encode(level, fmt))
    return b"".join(out)


def decide(
    name,
    width,
    height,
    texture_format,
    mip_count,
    filter_mode,
    source=None,
    *,
    wrap_u=REPEAT,
    wrap_v=REPEAT,
    max_world=VITA_MAX_WORLD,
    max_ui=VITA_MAX_UI,
    lightmap_cap=VITA_MAX_LIGHTMAP,
    alpha8_cap=VITA_MAX_ALPHA8,
):
    """Returns (format_name, stored_w, stored_h, mip_count, reason) for one Texture2D."""
    mips_wanted = mip_count > 1

    # Colour-grading LUT strips stay exact lossless RGBA8.
    if height in LUT_SIDES and width == height * height and texture_format not in (TF_ALPHA8, TF_R8):
        return "RGBA8", width, height, 1, "lut"

    # Alpha8 / R8 font atlases (SDF & bitmap).
    if texture_format in (TF_ALPHA8, TF_R8):
        w, h = fit(width, height, alpha8_cap)
        fmt = "A8" if texture_format == TF_ALPHA8 else "R8"
        why = "alpha8-cap" if (w, h) != (width, height) else None
        return fmt, w, h, _mips(w, h, mips_wanted), why

    # Baked lightmaps: cap to lightmap_cap and preserve DXT5 for RGBM/directional alpha.
    if LIGHTMAP_RE.match(name):
        w, h = fit(width, height, lightmap_cap)
        pw, ph = pot(w, h, lightmap_cap)
        if min(pw, ph) < 4:
            return "RGBA8", w, h, _mips(w, h, mips_wanted), "small"
        why = "lightmap-cap" if (pw, ph) != (width, height) else "lightmap"
        return "DXT5", pw, ph, _mips(pw, ph, mips_wanted), why

    if min(width, height) < 4:
        return "RGBA8", width, height, _mips(width, height, mips_wanted), "small"

    if filter_mode == POINT and width * height <= LOSSLESS_SMALL_POINT_PIXELS:
        return "RGBA8", width, height, _mips(width, height, mips_wanted), "small-point"

    normal = is_normal_map(name)

    # Preserve non-POT Point-filtered Clamp single-mip pixel-art/UI textures (e.g. 640x360 Title,
    # dossiers, notes, cutscenes, inventory sprites) at exact native dimensions in GXM paletted
    # format instead of nearest-downscaling to nearest POT DXT. SGX543 forces Clamp on linear-strided
    # NPOT and Point on paletted textures, so Repeat-wrapped, Bilinear, mipmapped, BC6H, normal-map,
    # and > max_ui textures remain on the POT DXT path below.
    if (
        not normal
        and not mips_wanted
        and filter_mode == POINT
        and wrap_u == CLAMP
        and wrap_v == CLAMP
        and texture_format != TF_BC6H
        and (not _is_pot(width) or not _is_pot(height))
        and max(width, height) <= max_ui
        and source is not None
    ):
        ucol = _count_unique_colors(source)
        if ucol <= 16:
            return "P4_ABGR", width, height, 1, "npot-point-p4"
        if ucol <= 256:
            return "P8_ABGR", width, height, 1, "npot-point-p8"
        a = source[..., 3]
        if bool(((a > 0) & (a < 255)).any()):
            return "RGBA8", width, height, 1, "npot-point-rgba8"
        return "P8_ABGR", width, height, 1, "npot-point-p8q"
    cap = max_world if normal else (max_ui if is_ui_or_closeup(name, width, height) else max_world)
    w, h = fit(width, height, cap)
    pw, ph = pot(w, h, cap)
    if min(pw, ph) < 4:
        return "RGBA8", w, h, _mips(w, h, mips_wanted), "small"

    if texture_format == TF_BC6H:
        why = "bc6h-vita"
    elif texture_format in (TF_RGB24, TF_RGBA32, TF_ARGB32):
        why = "uncompressed-to-dxt" if (pw, ph) == (width, height) else "cap-dxt"
    elif (pw, ph) != (width, height):
        why = "ui-cap" if cap == max_ui and max(width, height) > max_ui else (
            "world-cap" if max(width, height) > cap else "pot"
        )
    else:
        why = None

    if normal:
        return "DXT5", pw, ph, _mips(pw, ph, mips_wanted), why or "normal"
    if texture_format == TF_RGB24:
        kind = "opaque"
    else:
        kind = alpha_kind(source) if source is not None else "partial"
    fmt = {"opaque": "DXT1", "binary": "DXT1A", "partial": "DXT5"}[kind]
    return fmt, pw, ph, _mips(pw, ph, mips_wanted), why


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def read_stream(data_dir: Path, tex) -> bytes:
    sd = tex.m_StreamData
    rel = sd.path
    if rel.startswith("archive:/"):
        # Unpacked UnityFS streams live by basename inside data_dir.
        rel = rel.rsplit("/", 1)[-1]
    with open(Path(data_dir) / rel, "rb") as f:
        f.seek(sd.offset)
        data = f.read(sd.size)
    if len(data) != sd.size:
        raise ValueError(f"{sd.path}: {len(data)} bytes at {sd.offset}, not {sd.size}")
    return data


def texture_bytes(data_dir: Path, tex) -> bytes:
    sd = tex.m_StreamData
    if sd is not None and sd.size:
        return read_stream(data_dir, tex)
    return bytes(tex.image_data or b"")


def decode_rgba(tex, raw: bytes):
    import numpy as np
    from UnityPy.enums import BuildTarget
    from UnityPy.export.Texture2DConverter import parse_image_data

    reader = tex.object_reader
    image = parse_image_data(
        raw,
        tex.m_Width,
        tex.m_Height,
        tex.m_TextureFormat,
        getattr(reader, "version", (0, 0, 0, 0)),
        getattr(reader, "platform", BuildTarget.UnknownPlatform),
        getattr(tex, "m_PlatformBlob", None),
        True,
    )
    a = np.asarray(image.convert("RGBA"), dtype=np.uint8)
    return np.ascontiguousarray(a[::-1])


def build_file(job):
    """Worker: decode, resample, and encode a chunk of Texture2Ds from one serialized file."""
    data_dir, name, only, path_ids, radical_root, max_world, max_ui, lightmap_cap, alpha8_cap = job
    sys.path.insert(0, str(Path(radical_root) / "tools" / "texture-subst"))
    sys.path.insert(0, str(HERE))
    import build_vita_glyphs  # noqa: E402
    import subst as w_subst  # noqa: E402
    import UnityPy  # noqa: E402

    fmt_map = {
        "DXT1": w_subst.DXT1,
        "DXT1A": w_subst.DXT1A,
        "DXT5": w_subst.DXT5,
        "RGBA4444": w_subst.RGBA4444,
        "RGBA8": w_subst.RGBA8,
        "A8": w_subst.A8,
        "R8": w_subst.R8,
        "P4_ABGR": w_subst.P4_ABGR,
        "P8_ABGR": w_subst.P8_ABGR,
    }
    env = UnityPy.load(str(Path(data_dir) / name))
    out = []
    for obj in env.objects:
        if obj.assets_file.name != name or obj.type.name != "Texture2D":
            continue
        if path_ids is not None and obj.path_id not in path_ids:
            continue
        tex = obj.read()
        if only and not re.search(only, tex.m_Name):
            continue
        if tex.m_Width <= 0 or tex.m_Height <= 0 or tex.m_IsReadable:
            continue
        t0 = time.time()
        try:
            raw = texture_bytes(Path(data_dir), tex)
            rgba = decode_rgba(tex, raw)
        except Exception as e:  # noqa: BLE001
            out.append(((name, obj.path_id), None, None, 0, 0, 0, None, {"name": tex.m_Name, "error": str(e)}))
            continue
        overridden = build_vita_glyphs.apply_vita_glyph_override(name, obj.path_id, rgba)
        is_glyph_override = overridden is not rgba
        rgba = overridden
        sha = hashlib.sha256(raw).digest()
        info = w_subst.asset_info(tex, sha)
        if info.stream_path and info.stream_path.startswith("archive:/"):
            info.stream_path = info.stream_path.rsplit("/", 1)[-1]
        ts = tex.m_TextureSettings
        wrap_u = int(getattr(ts, "m_WrapU", getattr(ts, "m_WrapMode", REPEAT)))
        wrap_v = int(getattr(ts, "m_WrapV", getattr(ts, "m_WrapMode", REPEAT)))
        if is_glyph_override:
            fmt, w, h, mips, why = "RGBA8", tex.m_Width, tex.m_Height, 1, "vita_glyph_override"
        else:
            fmt, w, h, mips, why = decide(
                tex.m_Name,
                tex.m_Width,
                tex.m_Height,
                int(tex.m_TextureFormat),
                tex.m_MipCount,
                ts.m_FilterMode,
                rgba,
                wrap_u=wrap_u,
                wrap_v=wrap_v,
                max_world=max_world,
                max_ui=max_ui,
                lightmap_cap=lightmap_cap,
                alpha8_cap=alpha8_cap,
            )
        premult = not is_normal_map(tex.m_Name)
        level = resample(
            rgba,
            w,
            h,
            point=ts.m_FilterMode == POINT,
            texture_format=int(tex.m_TextureFormat),
            premultiply_alpha=premult,
        )
        texels = encode_mip_chain(
            w_subst,
            level,
            fmt_map[fmt],
            mips,
            premultiply_alpha=premult,
            quantize_palette=(why == "npot-point-p8q"),
        )
        decision = {
            "name": tex.m_Name,
            "logical": [tex.m_Width, tex.m_Height],
            "source_format": int(tex.m_TextureFormat),
            "filter": ts.m_FilterMode,
            "wrap": [wrap_u, wrap_v],
            "source_bytes": info.data_size,
            "stored": [w, h],
            "format": fmt,
            "mips": mips,
            "why": why,
            "premultiply_alpha": premult,
            "texel_bytes": len(texels),
            "seconds": round(time.time() - t0, 3),
        }
        out.append(((name, obj.path_id), info.__dict__, fmt, w, h, mips, texels, decision))
        del rgba, level, raw
    return out


def plan_jobs(
    textures,
    data_dir: Path,
    only,
    radical_root: Path,
    max_world,
    max_ui,
    lightmap_cap,
    alpha8_cap,
    chunk_bytes=64 << 20,
):
    files = sorted({t["file"] for t in textures if not t["info"]["readable"]})
    weight = {f: 0 for f in files}
    sizes = {}
    for t in textures:
        if t["info"]["readable"]:
            continue
        weight[t["file"]] += t["info"]["data_size"]
        sizes[(t["file"], t["path_id"])] = t["info"]["data_size"]
    jobs = []
    for f in sorted(files, key=lambda x: -weight[x]):
        ids = sorted(t["path_id"] for t in textures if t["file"] == f and not t["info"]["readable"])
        chunk, size = [], 0
        for pid in ids:
            chunk.append(pid)
            size += sizes[(f, pid)]
            if size > chunk_bytes:
                jobs.append((
                    str(data_dir), f, only, set(chunk), str(radical_root),
                    max_world, max_ui, lightmap_cap, alpha8_cap,
                ))
                chunk, size = [], 0
        if chunk:
            jobs.append((
                str(data_dir), f, only, set(chunk), str(radical_root),
                max_world, max_ui, lightmap_cap, alpha8_cap,
            ))
    return jobs


def data_files(data_dir: Path):
    from concurrent.futures import ThreadPoolExecutor

    file_list = sorted(p for p in data_dir.iterdir() if p.is_file() and not p.name.startswith("."))
    with ThreadPoolExecutor(max_workers=6) as pool:
        digests = list(pool.map(file_sha256, file_list))
    return {p.name.lower(): {"name": p.name, "size": p.stat().st_size, "sha256": d} for p, d in zip(file_list, digests)}


def build_pack(
    data_dir: Path,
    out_dir: Path,
    build_name: str,
    *,
    radical: Path,
    max_world: int = VITA_MAX_WORLD,
    max_ui: int = VITA_MAX_UI,
    lightmap_cap: int = VITA_MAX_LIGHTMAP,
    alpha8_cap: int = VITA_MAX_ALPHA8,
    jobs: int = 6,
    only: str | None = None,
    lz4: bool = True,
    preswizzle_dxt: bool = True,
):
    """Builds the texture substitution pack from an unpacked Unity data directory."""
    from concurrent.futures import ProcessPoolExecutor

    subst_dir = str(radical / "tools" / "texture-subst")
    if subst_dir not in sys.path:
        sys.path.insert(0, subst_dir)
    import subst  # noqa: E402

    formats = {
        "DXT1": subst.DXT1,
        "DXT1A": subst.DXT1A,
        "DXT5": subst.DXT5,
        "RGBA4444": subst.RGBA4444,
        "RGBA8": subst.RGBA8,
        "A8": subst.A8,
        "R8": subst.R8,
        "P4_ABGR": subst.P4_ABGR,
        "P8_ABGR": subst.P8_ABGR,
    }

    t0 = time.time()
    inv = subst.inventory(data_dir)
    print(
        f"inventory: {len(inv['textures'])} textures, {len(inv['streams'])} streamed ranges ({time.time() - t0:.0f} s)",
        flush=True,
    )
    planned = plan_jobs(inv["textures"], data_dir, only, radical, max_world, max_ui, lightmap_cap, alpha8_cap)

    writer = subst.Writer(build_name, lz4=lz4, preswizzle_dxt=preswizzle_dxt)
    report, errors = [], []
    done = 0
    with ProcessPoolExecutor(max_workers=max(1, jobs)) as pool:
        for results in pool.map(build_file, planned):
            for key, info, fmt, w, h, mips, texels, decision in results:
                decision.update({"file": key[0], "path_id": key[1]})
                if info is None:
                    errors.append(decision)
                    continue
                asset = subst.AssetInfo(**info)
                writer.add(key[0], key[1], asset, formats[fmt], w, h, mips, texels, approved_readable=False)
                report.append(decision)
            done += 1
            if done % 5 == 0 or done == len(planned):
                print(f"  {done}/{len(planned)} jobs, {len(report)} textures ({time.time() - t0:.0f} s)", flush=True)
    if errors:
        for e in errors[:20]:
            print(f"  not decoded: {e['file']} {e['path_id']} {e['name']}: {e['error']}", file=sys.stderr)

    manifest = writer.write(out_dir)
    m, digests = subst.verify_pack(manifest)
    skippable = subst.skippable_streams(m, inv)
    files = data_files(data_dir)
    (out_dir / subst.REQUIRED_NAME).write_text(digests[manifest.name] + "\n", encoding="ascii", newline="\n")
    stored = sum(s for _, s in m.containers)
    (out_dir / "report.json").write_text(
        json.dumps(
            {
                "build": build_name,
                "texture_policy_version": TEXTURE_POLICY_VERSION,
                "textures": report,
                "errors": errors,
            },
            indent=0,
        ),
        encoding="utf-8",
    )
    staging = {
        "build": build_name,
        "texture_policy_version": TEXTURE_POLICY_VERSION,
        "manifest_sha256": digests[manifest.name],
        "preswizzle_dxt": preswizzle_dxt,
        "lz4": lz4,
        "max_world": max_world,
        "max_ui": max_ui,
        "lightmap_cap": lightmap_cap,
        "alpha8_cap": alpha8_cap,
        "streams": skippable,
        "files": files,
    }
    (out_dir / "staging.json").write_text(json.dumps(staging, indent=1) + "\n", encoding="utf-8")

    by = {}
    for r in report:
        by[r["format"]] = by.get(r["format"], 0) + r["texel_bytes"]
    print(
        f"pack: {len(m.textures)} textures, {stored / 2**20:.1f} MiB stored "
        f"({'preswizzled DXT' if preswizzle_dxt else 'linear'}, {'LZ4' if lz4 else 'raw'}), "
        f"{sum(r['texel_bytes'] for r in report) / 2**20:.1f} MiB texels "
        f"({', '.join(f'{k} {v / 2**20:.1f}' for k, v in sorted(by.items()))}); "
        f"{len(errors)} errors; {len(skippable)} skippable stream files; {time.time() - t0:.0f} s"
    )
    print(f"manifest SHA-256 {digests[manifest.name]}")
    return {
        "manifest": manifest,
        "manifest_sha256": digests[manifest.name],
        "textures": len(m.textures),
        "stored_bytes": stored,
        "skippable_streams": skippable,
        "errors": len(errors),
    }


def main(argv=None):
    import locate
    import port

    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--data", type=Path, default=REPO / "work" / "unpacked-data",
                    help="unpacked SIGNALIS data directory (default: work/unpacked-data)")
    ap.add_argument("--game", type=Path, help="folder containing SIGNALIS_Data (for build identity check)")
    ap.add_argument("--out", type=Path, default=REPO / "work" / "textures" / "pack")
    ap.add_argument("--max-world", type=int, default=VITA_MAX_WORLD)
    ap.add_argument("--max-ui", type=int, default=VITA_MAX_UI)
    ap.add_argument("--lightmap-cap", type=int, default=VITA_MAX_LIGHTMAP)
    ap.add_argument("--alpha8-cap", type=int, default=VITA_MAX_ALPHA8)
    ap.add_argument("--jobs", type=int, default=6)
    ap.add_argument("--only", help="regex filter on texture name (for tests)")
    ap.add_argument("--preswizzle-dxt", dest="preswizzle_dxt", action="store_true", default=True,
                    help="pre-swizzle DXT1/DXT1A/DXT5 blocks for PS Vita GXM (default)")
    ap.add_argument("--no-preswizzle-dxt", dest="preswizzle_dxt", action="store_false",
                    help="keep linear DXT block order")
    ap.add_argument("--no-lz4", action="store_true")
    a = ap.parse_args(argv)

    radical = locate.radical(needs=("pipeline", "texture_subst"), exe=False)
    sys.path.insert(0, str(radical / "tools" / "recovered"))
    import build as rec_build  # noqa: E402
    import pack as packs  # noqa: E402

    game = (a.game or port.installed_game()).resolve()
    pack_obj = packs.load(port.PACK)
    try:
        checked = rec_build.check_game(game, pack_obj)
    except rec_build.Refused as e:
        sys.exit(str(e))
    build_name = checked.build

    data_dir = a.data.resolve()
    if not (data_dir / "globalgamemanagers").is_file():
        sys.exit(
            f"{data_dir} does not contain unpacked SIGNALIS data (missing globalgamemanagers): "
            "run scripts/vita/stage_data.py first to unpack SIGNALIS_Data/data.unity3d"
        )
    print(f"build: {build_name}; unpacked data: {data_dir}", flush=True)
    res = build_pack(
        data_dir,
        a.out.resolve(),
        build_name,
        radical=radical,
        max_world=a.max_world,
        max_ui=a.max_ui,
        lightmap_cap=a.lightmap_cap,
        alpha8_cap=a.alpha8_cap,
        jobs=a.jobs,
        only=a.only,
        lz4=not a.no_lz4,
        preswizzle_dxt=a.preswizzle_dxt,
    )
    return 1 if res["errors"] else 0


if __name__ == "__main__":
    raise SystemExit(main())
