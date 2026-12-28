"""Generates crisp PS Vita pixel-art button glyph overrides from SIGNALIS's installed assets.

Reads the original PlayStation glyph textures from `work/unpacked-data/` (never modifying the
game install and never committing game art), redraws L1/R1/L2/R2 to Vita L/R and rear-touch
RL/RR in SIGNALIS's exact monochrome pixel-art palette, and writes either:
  - preview PNGs into `work/vita-glyphs/` (default), and/or
  - a verified Radical `texture_subst` partial pack (`--pack work/vita-glyphs/pack`) ready to
    merge via `subst.py merge` or consume during Vita texture staging.

Patched textures & sprite rects (Unity bottom-left origin -> PIL top-left origin):
  1. `resources.assets` pid 335 (`Controller_buttons_pc_ps`, 96x96 RGBA32, Point)
  2. `resources.assets` pid 216 (`Controller_buttons_ps`, 96x96 RGBA32, Point)
     - `L1` unity=(0, 64, 16, 16)  pil=(0, 16, 16, 32)  -> Vita `L` shoulder badge
     - `R1` unity=(16, 64, 16, 16) pil=(16, 16, 32, 32) -> Vita `R` shoulder badge
     - `L2` unity=(32, 64, 16, 16) pil=(32, 16, 48, 32) -> Vita rear-touch `RL` badge
     - `R2` unity=(48, 64, 16, 16) pil=(48, 16, 64, 32) -> Vita rear-touch `RR` badge
  3. `sharedassets0.assets` pid 202 (`Controller_Helper_PS`, 256x256 RGBA32, Point)
     - Left `L2`  pil=(51, 66, 62, 80)   -> `RL` rear-touch left badge
     - Left `L1`  pil=(48, 89, 62, 97)   -> `L` shoulder badge
     - Right `R2` pil=(194, 66, 205, 80) -> `RR` rear-touch right badge
     - Right `R1` pil=(194, 89, 208, 97) -> `R` shoulder badge

Usage:
    python -I tools/build_vita_glyphs.py [--data work/unpacked-data] [--out work/vita-glyphs]
        [--pack work/vita-glyphs/pack] [--game <SIGNALIS folder>]
"""

import argparse
import hashlib
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "scripts"))
import locate  # noqa: E402
import port  # noqa: E402

WHITE = (255, 255, 255, 255)
BLACK = (0, 0, 0, 255)
CLEAR = (0, 0, 0, 0)

# Exact 16x16 tiles for Controller_buttons_pc_ps (pid 335) and Controller_buttons_ps (pid 216).
# Palette: '.' = transparent (0,0,0,0), '#' = white (255,255,255,255), 'B' = black (0,0,0,255).
# Uses SIGNALIS's exact 5px tall pixel-art glyphs from the original sheet.
VITA_TILES_16X16 = {
    # L1 (pil x=0..16, y=16..32) -> Vita L shoulder button
    "L1": (
        0,
        16,
        [
            "................",
            "................",
            "................",
            "................",
            "....###########.",
            "...############.",
            "..####B########.",
            ".#####B########.",
            ".#####B########.",
            ".#####B########.",
            ".#####BBBBB####.",
            ".##############.",
            ".##############.",
            "................",
            "................",
            "................",
        ],
    ),
    # R1 (pil x=16..32, y=16..32) -> Vita R shoulder button
    "R1": (
        16,
        16,
        [
            "................",
            "................",
            "................",
            "................",
            ".###########....",
            ".############...",
            ".####BBBBB####..",
            ".####B###B#####.",
            ".####BBBBB#####.",
            ".####B##B######.",
            ".####B###B#####.",
            ".##############.",
            ".##############.",
            "................",
            "................",
            "................",
        ],
    ),
    # L2 (pil x=32..48, y=16..32) -> Vita Rear-Touch Left (RL)
    "L2": (
        32,
        16,
        [
            "................",
            "................",
            ".##############.",
            ".#B#B#B#B#B#B##.",
            ".##############.",
            ".##############.",
            ".#BBBBB##B#####.",
            ".#B###B##B#####.",
            ".#BBBBB##B#####.",
            ".#B##B###B#####.",
            ".#B###B##BBBBB#.",
            ".##############.",
            ".##############.",
            "................",
            "................",
            "................",
        ],
    ),
    # R2 (pil x=48..64, y=16..32) -> Vita Rear-Touch Right (RR)
    "R2": (
        48,
        16,
        [
            "................",
            "................",
            ".##############.",
            ".#B#B#B#B#B#B##.",
            ".##############.",
            ".##############.",
            ".#BBBBB##BBBBB#.",
            ".#B###B##B###B#.",
            ".#BBBBB##BBBBB#.",
            ".#B##B###B##B##.",
            ".#B###B##B###B#.",
            ".##############.",
            ".##############.",
            "................",
            "................",
            "................",
        ],
    ),
}

# Exact patches for Controller_Helper_PS (sharedassets0.assets pid 202, 256x256).
# Palette: '.' = black background (0,0,0,255), '#' = white (255,255,255,255).
VITA_HELPER_PATCHES = {
    # Left L2 (x=50..62, y=66..80) -> Rear-Touch Left (RL)
    "L2": (
        50,
        66,
        [
            "............",
            ".###########",
            ".#.#.#.#.#.#",
            ".###########",
            ".###########",
            ".###########",
            ".###########",
            ".###########",
            ".#....#.####",
            ".#.##.#.####",
            ".#...##.####",
            ".#.##.#.####",
            ".#.##.#....#",
            ".###########",
        ],
    ),
    # Left L1 (x=48..62, y=89..97) -> Vita L shoulder
    "L1": (
        48,
        89,
        [
            "..############",
            ".#############",
            "######.#######",
            "######.#######",
            "######.#######",
            "######.#######",
            "######....####",
            "##############",
        ],
    ),
    # Right R2 (x=194..206, y=66..80) -> Rear-Touch Right (RR)
    "R2": (
        194,
        66,
        [
            "............",
            "###########.",
            "#.#.#.#.#.#.",
            "###########.",
            "###########.",
            "###########.",
            "###########.",
            "###########.",
            "#....#....#.",
            "#.##.#.##.#.",
            "#...##...##.",
            "#.##.#.##.#.",
            "#.##.#.##.#.",
            "###########.",
        ],
    ),
    # Right R1 (x=194..208, y=89..97) -> Vita R shoulder
    "R1": (
        194,
        89,
        [
            "############..",
            "#############.",
            "####....######",
            "####.##.######",
            "####...#######",
            "####.##.######",
            "####.##.######",
            "##############",
        ],
    ),
}

# Target asset keys: (serialized_file, path_id, expected_name, kind)
GLYPH_TARGETS = (
    ("resources.assets", 335, "Controller_buttons_pc_ps", "button_sheet"),
    ("resources.assets", 216, "Controller_buttons_ps", "button_sheet"),
    ("sharedassets0.assets", 202, "Controller_Helper_PS", "controller_helper"),
)


def apply_vita_button_sheet(image):
    """Returns a copy of a 96x96 PlayStation button sheet with Vita L/R/RL/RR glyphs."""
    out = image.convert("RGBA").copy()
    if out.size != (96, 96):
        raise ValueError(f"expected 96x96 button sheet, got {out.size}")
    px = out.load()
    cmap = {".": CLEAR, "#": WHITE, "B": BLACK}
    for name, (x0, y0, rows) in VITA_TILES_16X16.items():
        if len(rows) != 16 or any(len(r) != 16 for r in rows):
            raise ValueError(f"tile {name} must be 16x16")
        for dy, row in enumerate(rows):
            for dx, ch in enumerate(row):
                px[x0 + dx, y0 + dy] = cmap[ch]
    return out


def apply_vita_controller_helper(image):
    """Returns a copy of the 256x256 Controller_Helper_PS texture with Vita L/R/RL/RR badges."""
    out = image.convert("RGBA").copy()
    if out.size != (256, 256):
        raise ValueError(f"expected 256x256 controller helper, got {out.size}")
    px = out.load()
    cmap = {".": BLACK, "#": WHITE}
    for name, (x0, y0, rows) in VITA_HELPER_PATCHES.items():
        for dy, row in enumerate(rows):
            for dx, ch in enumerate(row):
                px[x0 + dx, y0 + dy] = cmap[ch]
    return out


def apply_vita_glyph_override(asset_file: str, path_id: int, rgba_bottom_first):
    """Hook for texture pack builders: transforms bottom-first RGBA numpy array if it is a Vita glyph target."""
    import numpy as np
    from PIL import Image

    key = (asset_file.lower(), int(path_id))
    for fname, pid, _, kind in GLYPH_TARGETS:
        if (fname.lower(), pid) == key:
            top_first = Image.fromarray(np.ascontiguousarray(rgba_bottom_first[::-1]), "RGBA")
            edited = apply_vita_button_sheet(top_first) if kind == "button_sheet" else apply_vita_controller_helper(top_first)
            return np.ascontiguousarray(np.asarray(edited, dtype=np.uint8)[::-1])
    return rgba_bottom_first


def _read_texture_bytes(data_dir: Path, tex) -> bytes:
    sd = tex.m_StreamData
    if sd is not None and sd.size:
        rel = sd.path.rsplit("/", 1)[-1] if sd.path.startswith("archive:/") else sd.path
        with open(data_dir / rel, "rb") as f:
            f.seek(sd.offset)
            raw = f.read(sd.size)
        if len(raw) != sd.size:
            raise ValueError(f"{rel}: expected {sd.size} bytes at {sd.offset}, got {len(raw)}")
        return raw
    return bytes(tex.image_data or b"")


def build_glyphs(data_dir: Path, out_dir: Path, *, pack_dir: Path | None = None, build_name: str | None = None):
    """Extracts the 3 PlayStation glyph sheets from `data_dir`, redraws Vita glyphs, and optionally writes a subst pack."""
    import numpy as np
    import UnityPy

    data_dir = Path(data_dir).resolve()
    out_dir = Path(out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    subst = None
    writer = None
    if pack_dir is not None:
        radical = locate.radical(needs=("texture_subst",), exe=False)
        subst_dir = str(radical / "tools" / "texture-subst")
        if subst_dir not in sys.path:
            sys.path.insert(0, subst_dir)
        import subst as _subst  # noqa: E402

        subst = _subst
        writer = subst.Writer(build_name or "signalis-vita-glyphs", lz4=True, preswizzle_dxt=False)

    envs = {}
    written = []
    for fname, pid, expected_name, kind in GLYPH_TARGETS:
        if fname not in envs:
            asset_path = data_dir / fname
            if not asset_path.is_file():
                raise FileNotFoundError(f"missing unpacked asset {asset_path}")
            envs[fname] = UnityPy.load(str(asset_path))
        env = envs[fname]
        tex = None
        for obj in env.objects:
            if obj.assets_file.name == fname and obj.type.name == "Texture2D" and obj.path_id == pid:
                tex = obj.read()
                break
        if tex is None:
            raise LookupError(f"{fname} pid {pid} ({expected_name}) not found")
        if tex.m_Name != expected_name:
            raise ValueError(f"{fname} pid {pid}: expected {expected_name!r}, got {tex.m_Name!r}")

        orig_img = tex.image.convert("RGBA")
        edited = apply_vita_button_sheet(orig_img) if kind == "button_sheet" else apply_vita_controller_helper(orig_img)

        png_path = out_dir / f"{expected_name}_vita.png"
        edited.save(png_path)
        written.append(png_path)
        print(f"wrote {png_path} ({edited.size[0]}x{edited.size[1]})")

        if writer is not None and subst is not None:
            raw = _read_texture_bytes(data_dir, tex)
            sha = hashlib.sha256(raw).digest()
            info = subst.asset_info(tex, sha)
            if info.stream_path and info.stream_path.startswith("archive:/"):
                info.stream_path = info.stream_path.rsplit("/", 1)[-1]
            rgba_bottom = np.ascontiguousarray(np.asarray(edited, dtype=np.uint8)[::-1])
            texels = subst.encode(rgba_bottom, subst.RGBA8)
            writer.add(fname, pid, info, subst.RGBA8, edited.size[0], edited.size[1], 1, texels, approved_readable=False)

    manifest_path = None
    if writer is not None and subst is not None and pack_dir is not None:
        pack_dir = Path(pack_dir).resolve()
        manifest_path = writer.write(pack_dir)
        m, digests = subst.verify_pack(manifest_path)
        print(f"verified glyph subst pack: {manifest_path} ({len(m.textures)} textures, sha256 {digests[manifest_path.name][:16]})")

    return {"pngs": written, "manifest": manifest_path}


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--data", type=Path, default=REPO / "work" / "unpacked-data",
                    help="unpacked SIGNALIS data directory (default: work/unpacked-data)")
    ap.add_argument("--out", type=Path, default=REPO / "work" / "vita-glyphs",
                    help="directory for generated Vita glyph PNGs (default: work/vita-glyphs)")
    ap.add_argument("--pack", type=Path,
                    help="optional output directory for a verified Radical texture_subst partial pack")
    ap.add_argument("--build-name", default="Steam build 20243420",
                    help="build identity string for the texture_subst manifest")
    a = ap.parse_args(argv)

    build_glyphs(a.data, a.out, pack_dir=a.pack, build_name=a.build_name)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
