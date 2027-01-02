"""Unit tests for tools/build_vita_textures.py and scripts/vita/stage_data.py texture pack policy."""

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

REPO = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "tools"))
sys.path.insert(0, str(REPO / "scripts"))
sys.path.insert(0, str(REPO / "scripts" / "vita"))
import build_vita_textures as bvt  # noqa: E402
import stage_data  # noqa: E402


def _find_subst_dir():
    try:
        import locate  # noqa: E402
        return locate.radical(needs=("texture_subst",), exe=False) / "tools" / "texture-subst"
    except Exception:
        return None


def _make_rgba(w, h, n_colors):
    arr = np.zeros((h, w, 4), dtype=np.uint8)
    arr[..., 3] = 255
    for i in range(min(n_colors, w * h)):
        y, x = divmod(i, w)
        arr[y, x, 0] = i & 0xFF
        arr[y, x, 1] = (i >> 8) & 0xFF
        arr[y, x, 2] = (i * 53) & 0xFF
        arr[y, x, 3] = 255
    return arr


class BundleTests(unittest.TestCase):
    def test_unpack_uses_bounded_unityfs_slices(self):
        from types import SimpleNamespace
        from unittest.mock import patch

        work = REPO / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as temp:
            folder = Path(temp)
            source = folder / "data.unity3d"
            data = b"A" * (1 << 20) + b"B"
            source.write_bytes(data)
            engine = stage_data.locate.radical(exe=False)
            unityfs = stage_data._load_module(engine / "tools/recovered/unityfs.py", "test_unityfs")
            with patch.object(unityfs, "UnityFS", autospec=True) as reader, \
                    patch.object(stage_data, "_load_module", return_value=unityfs):
                handle = reader.return_value.__enter__.return_value
                entry = SimpleNamespace(path="globalgamemanagers", size=len(data))
                handle.entries = [entry]
                handle.read_slice.side_effect = lambda _, off, size: data[off:off + size]
                out = stage_data.unpack_data_bundle(source, folder / "out", engine)
                self.assertEqual((out / entry.path).read_bytes(), data)
                self.assertEqual(handle.read_slice.call_count, 2)


class VitaStagingOptions(unittest.TestCase):
    def test_staging_uses_verified_events_and_unpacked_bundle_digest(self):
        with tempfile.TemporaryDirectory() as tmp:
            game = Path(tmp).resolve()
            data = game / "SIGNALIS_Data"
            data.mkdir()
            (data / "data.unity3d").touch()
            unpacked = game / "unpacked"
            unpacked.mkdir()
            digest = hashlib.sha256(b"").hexdigest()
            (unpacked / stage_data.UNPACK_STAMP).write_text(digest + "\n")
            events = unpacked / "events.json"
            events.write_text("{}")
            modules = {name: mock.Mock() for name in ("vita_staging", "build", "pack", "subst")}
            with (mock.patch.dict(sys.modules, modules),
                  mock.patch.object(stage_data.locate, "radical", return_value=game),
                  mock.patch.object(stage_data, "ensure_schemas", return_value=[]),
                  mock.patch.object(stage_data, "unpack_data_bundle", return_value=unpacked),
                  mock.patch.object(stage_data, "maybe_build_shader_catalog", return_value=None),
                  mock.patch.object(stage_data.port, "ensure_fmod_events", return_value=events) as ensure,
                  mock.patch.object(stage_data.port, "WORK", game),
                  mock.patch.object(stage_data.vita_first_use, "scan", return_value=(
                      [(*key, i) for i, key in enumerate(stage_data.vita_first_use.TARGETS, 1)],
                      [(key, i, size) for i, (key, size) in
                       enumerate(stage_data.vita_first_use.GATE_ASSETS.items(), 100)],
                  )) as scan,
                  mock.patch.object(stage_data, "write_stage_dir") as write):
                stage_data.main(["--game", str(game), "--full", "--dry-run"])
            ensure.assert_called_once_with(game, game, bundle_sha=digest)
            self.assertIn((events, "StreamingAssets/events.json"), write.call_args.args[2])
            scan.assert_called_once_with(unpacked)
            first_use = game / "radical-first-use.txt"
            self.assertIn((first_use, first_use.name), write.call_args.args[2])
            self.assertIn("PEN_Wreck\tvar\t", first_use.read_text())
            self.assertIn("PEN_Hole\ttex\t", first_use.read_text())
            self.assertIn("PEN_Hole\tobj\t", first_use.read_text())

    def test_probe_requires_console_dry_run(self):
        for args in (["--probe"], ["--probe", "--dry-run"], ["--console", "test", "--probe"]):
            with self.subTest(args=args), self.assertRaisesRegex(SystemExit, "--probe is for"):
                stage_data.main(args)

    def test_invalid_keep_stops_before_preparing_assets(self):
        with self.assertRaisesRegex(SystemExit, "--keep"):
            stage_data.main(["--keep", "0"])


class VitaTextureDecideTest(unittest.TestCase):
    def test_title_640x360_point_clamp_lossless_p4(self):
        rgba = _make_rgba(640, 360, 3)
        fmt, w, h, mips, why = bvt.decide(
            "Title", 640, 360, bvt.TF_RGB24, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("P4_ABGR", 640, 360, 1, "npot-point-p4"))

    def test_640x360_point_clamp_lossless_p8(self):
        rgba = _make_rgba(640, 360, 120)
        fmt, w, h, mips, why = bvt.decide(
            "DET_RedNote", 640, 360, bvt.TF_RGB24, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("P8_ABGR", 640, 360, 1, "npot-point-p8"))

    def test_640x360_point_clamp_quantized_p8(self):
        rgba = _make_rgba(640, 360, 1000)
        fmt, w, h, mips, why = bvt.decide(
            "RES_Dossier_STAR", 640, 360, bvt.TF_RGB24, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("P8_ABGR", 640, 360, 1, "npot-point-p8q"))

    def test_partial_alpha_gt256_uses_lossless_rgba8(self):
        rgba = _make_rgba(640, 360, 1000)
        # Introduce smooth partial alpha around the 0.5 cutoff (127/128).
        rgba[10:20, 10:20, 3] = 127
        rgba[20:30, 10:20, 3] = 128
        rgba[30:40, 10:20, 3] = 64
        fmt, w, h, mips, why = bvt.decide(
            "Red_Damage_Vignette", 640, 360, bvt.TF_RGBA32, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("RGBA8", 640, 360, 1, "npot-point-rgba8"))

    def test_repeat_wrapped_npot_stays_pot_dxt(self):
        rgba = _make_rgba(32, 320, 8)
        fmt, w, h, mips, _ = bvt.decide(
            "EV_scrollingBack", 32, 320, bvt.TF_RGB24, 1, bvt.POINT, rgba,
            wrap_u=bvt.REPEAT, wrap_v=bvt.REPEAT,
        )
        self.assertEqual((fmt, w, h, mips), ("DXT1", 32, 256, 1))

    def test_mixed_axis_wrapping_stays_pot_dxt(self):
        rgba = _make_rgba(640, 360, 8)
        for wrap_u, wrap_v in ((bvt.CLAMP, bvt.REPEAT), (bvt.REPEAT, bvt.CLAMP)):
            fmt, w, h, mips, _ = bvt.decide(
                "MixedWrapPanel", 640, 360, bvt.TF_RGB24, 1, bvt.POINT, rgba,
                wrap_u=wrap_u, wrap_v=wrap_v,
            )
            self.assertEqual((fmt, w, h, mips), ("DXT1", 512, 256, 1))

    def test_excluded_formats_never_paletted(self):
        rgba = _make_rgba(640, 360, 8)
        fmt_a8, w, h, mips, _ = bvt.decide(
            "FontAtlasA8", 640, 360, bvt.TF_ALPHA8, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt_a8, w, h, mips), ("A8", 640, 360, 1))

        fmt_r8, w, h, mips, _ = bvt.decide(
            "FontAtlasR8", 640, 360, bvt.TF_R8, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt_r8, w, h, mips), ("R8", 640, 360, 1))

        fmt_bc6h, w, h, mips, why = bvt.decide(
            "HdrEnv", 640, 360, bvt.TF_BC6H, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt_bc6h, w, h, mips, why), ("DXT1", 512, 256, 1, "bc6h-vita"))

    def test_bilinear_npot_never_paletted(self):
        rgba = _make_rgba(460, 34, 8)
        fmt, w, h, mips, _ = bvt.decide(
            "_Signalis_titlecard", 460, 34, bvt.TF_RGB24, 1, 1, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips), ("DXT1", 512, 32, 1))

    def test_normal_map_npot_stays_pot_dxt5(self):
        rgba = _make_rgba(640, 640, 8)
        fmt, w, h, mips, _ = bvt.decide(
            "MED_Elemental_Nrm", 640, 640, bvt.TF_RGBA32, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips), ("DXT5", 512, 512, 1))

    def test_mipmapped_npot_stays_pot_dxt(self):
        rgba = _make_rgba(640, 360, 8)
        fmt, w, h, mips, _ = bvt.decide(
            "MipProp", 640, 360, bvt.TF_RGB24, 8, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h), ("DXT1", 512, 256))
        self.assertGreater(mips, 1)

    def test_oversized_npot_capped_pot_dxt(self):
        rgba = _make_rgba(2048, 960, 8)
        fmt, w, h, mips, _ = bvt.decide(
            "ROT_Mural", 2048, 960, bvt.TF_RGBA32, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips), ("DXT1", 512, 256, 1))

    def test_small_point_stays_rgba8(self):
        rgba = _make_rgba(48, 16, 4)
        fmt, w, h, mips, why = bvt.decide(
            "Interaction_inspect", 48, 16, bvt.TF_RGBA32, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("RGBA8", 48, 16, 1, "small-point"))

    def test_fully_transparent_and_single_color_p4(self):
        # Fully transparent with varying hidden RGB collapses to 1 unique color -> P4_ABGR.
        trans = np.zeros((100, 100, 4), dtype=np.uint8)
        trans[:, :, 0] = np.arange(100, dtype=np.uint8)[None, :]
        trans[:, :, 1] = np.arange(100, dtype=np.uint8)[:, None]
        fmt, w, h, mips, why = bvt.decide(
            "EmptyOverlay", 100, 100, bvt.TF_RGBA32, 1, bvt.POINT, trans,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("P4_ABGR", 100, 100, 1, "npot-point-p4"))

        solid = np.full((100, 100, 4), [180, 32, 16, 255], dtype=np.uint8)
        fmt, w, h, mips, why = bvt.decide(
            "SolidSwatch", 100, 100, bvt.TF_RGB24, 1, bvt.POINT, solid,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("P4_ABGR", 100, 100, 1, "npot-point-p4"))

    def _require_subst(self):
        subst_dir = _find_subst_dir()
        if subst_dir is None or not subst_dir.is_dir():
            self.skipTest("radical subst.py not present")
        if str(subst_dir) not in sys.path:
            sys.path.insert(0, str(subst_dir))
        import subst

        return subst

    def test_paletted_encode_roundtrip_and_determinism(self):
        subst = self._require_subst()

        # P4 lossless + determinism
        a4 = _make_rgba(64, 36, 5)
        b4 = bvt.encode_mip_chain(subst, a4, subst.P4_ABGR, 1, quantize_palette=False)
        b4_again = bvt.encode_mip_chain(subst, a4, subst.P4_ABGR, 1, quantize_palette=False)
        self.assertEqual(b4, b4_again)
        self.assertTrue(np.array_equal(subst.decode_paletted(b4, 64, 36, subst.P4_ABGR), a4))

        # P8 lossless + determinism
        a8 = _make_rgba(64, 36, 120)
        b8 = bvt.encode_mip_chain(subst, a8, subst.P8_ABGR, 1, quantize_palette=False)
        b8_again = bvt.encode_mip_chain(subst, a8, subst.P8_ABGR, 1, quantize_palette=False)
        self.assertEqual(b8, b8_again)
        self.assertTrue(np.array_equal(subst.decode_paletted(b8, 64, 36, subst.P8_ABGR), a8))

        # P8 quantized (> 256 colors, binary alpha) + determinism + exact binary alpha preservation
        aq = _make_rgba(64, 36, 500)
        aq[0:10, 0:20, 3] = 0
        bq = bvt.encode_mip_chain(subst, aq, subst.P8_ABGR, 1, quantize_palette=True)
        bq_again = bvt.encode_mip_chain(subst, aq, subst.P8_ABGR, 1, quantize_palette=True)
        self.assertEqual(bq, bq_again)
        dec = subst.decode_paletted(bq, 64, 36, subst.P8_ABGR)
        self.assertEqual(dec.shape, aq.shape)
        self.assertTrue(np.array_equal(dec[..., 3], aq[..., 3]))

    def test_odd_width_p4_and_transparent_roundtrip(self):
        subst = self._require_subst()

        odd = _make_rgba(65, 35, 11)
        odd[0, 64] = [200, 10, 50, 255]
        encoded = bvt.encode_mip_chain(subst, odd, subst.P4_ABGR, 1, quantize_palette=False)
        row_bytes = (65 + 1) // 2
        self.assertEqual(len(encoded), 16 * 4 + row_bytes * 35)
        # Trailing high nibble on odd-width rows must be zero.
        indices = np.frombuffer(encoded[16 * 4:], dtype=np.uint8).reshape(35, row_bytes)
        self.assertTrue(np.all((indices[:, -1] & 0xF0) == 0))
        self.assertTrue(np.array_equal(subst.decode_paletted(encoded, 65, 35, subst.P4_ABGR), odd))

        # Fully transparent + single color roundtrip.
        trans = np.zeros((100, 100, 4), dtype=np.uint8)
        trans[:, :, 0] = 99
        b_trans = bvt.encode_mip_chain(subst, trans, subst.P4_ABGR, 1, quantize_palette=False)
        dec_trans = subst.decode_paletted(b_trans, 100, 100, subst.P4_ABGR)
        self.assertTrue(np.all(dec_trans == 0))

        solid = np.full((100, 100, 4), [180, 32, 16, 255], dtype=np.uint8)
        b_solid = bvt.encode_mip_chain(subst, solid, subst.P4_ABGR, 1, quantize_palette=False)
        self.assertTrue(np.array_equal(subst.decode_paletted(b_solid, 100, 100, subst.P4_ABGR), solid))

    def test_partial_alpha_rgba8_encode_preserves_alpha_cutoff(self):
        subst = self._require_subst()

        rgba = _make_rgba(100, 60, 600)
        rgba[5:15, 5:15, 3] = 127
        rgba[15:25, 5:15, 3] = 128
        rgba[25:35, 5:15, 3] = 0
        fmt, w, h, mips, why = bvt.decide(
            "9B", 100, 60, bvt.TF_RGBA32, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("RGBA8", 100, 60, 1, "npot-point-rgba8"))
        encoded = bvt.encode_mip_chain(subst, rgba, subst.RGBA8, 1)
        decoded = np.frombuffer(encoded, dtype=np.uint8).reshape(60, 100, 4)
        self.assertTrue(np.array_equal(decoded, rgba))

    def test_pen_code_room_radio_textures(self):
        # PEN_CodeRoom_Radio_ScreenOff (338x152, Point, Clamp, 68 colors, non-black alpha==0)
        # must stay lossless native P8_ABGR with hidden alpha==0 RGB zeroed.
        rgba = _make_rgba(338, 152, 68)
        rgba[10:40, 10:80] = [26, 26, 26, 0]
        fmt, w, h, mips, why = bvt.decide(
            "PEN_CodeRoom_Radio_ScreenOff", 338, 152, bvt.TF_RGBA32, 1, bvt.POINT, rgba,
            wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
        )
        self.assertEqual((fmt, w, h, mips, why), ("P8_ABGR", 338, 152, 1, "npot-point-p8"))
        subst = self._require_subst()
        encoded = bvt.encode_mip_chain(subst, rgba, subst.P8_ABGR, 1, quantize_palette=False)
        decoded = subst.decode_paletted(encoded, 338, 152, subst.P8_ABGR)
        self.assertTrue(np.all(decoded[10:40, 10:80] == 0))

        # PEN_Code_Room and PEN_Code_Room_emit (2048x2048) stay at 1024x1024 DXT1 so the lit
        # Radio front panel remains legible instead of collapsing into 512x512 DXT1 blocks.
        room = _make_rgba(2048, 2048, 400)
        for name in ("PEN_Code_Room", "PEN_Code_Room_emit"):
            fmt, w, h, mips, _ = bvt.decide(
                name, 2048, 2048, bvt.TF_RGB24, 1, bvt.POINT, room,
                wrap_u=bvt.CLAMP, wrap_v=bvt.CLAMP,
            )
            self.assertEqual((fmt, w, h, mips), ("DXT1", 1024, 1024, 1), name)

    def test_stage_data_rejects_stale_policy_version_and_mismatched_opts(self):
        subst = self._require_subst()

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            unpacked = root / "unpacked"
            pack_dir = root / "pack"
            unpacked.mkdir()
            dummy = unpacked / "sharedassets0.assets"
            dummy_bytes = b"signalis-test-asset"
            dummy.write_bytes(dummy_bytes)
            dummy_sha = hashlib.sha256(dummy_bytes).hexdigest()

            rgba = _make_rgba(64, 36, 4)
            texels = bvt.encode_mip_chain(subst, rgba, subst.P4_ABGR, 1, quantize_palette=False)
            asset = subst.AssetInfo(
                name="Title",
                width=64,
                height=36,
                texture_format=bvt.TF_RGB24,
                mip_count=1,
                complete_image_size=64 * 36 * 3,
                data_kind=subst.INLINE,
                stream_path=None,
                data_offset=0,
                data_size=64 * 36 * 3,
                source_sha256=b"\x11" * 32,
                readable=False,
            )
            writer = subst.Writer("test-build", lz4=True, preswizzle_dxt=True)
            writer.add("sharedassets0.assets", 42, asset, subst.P4_ABGR, 64, 36, 1, texels)
            manifest = writer.write(pack_dir)
            _, digests = subst.verify_pack(manifest)
            (pack_dir / subst.REQUIRED_NAME).write_text(digests["manifest.bin"] + "\n", encoding="ascii")

            base_staging = {
                "build": "test-build",
                "texture_policy_version": bvt.TEXTURE_POLICY_VERSION,
                "manifest_sha256": digests["manifest.bin"],
                "preswizzle_dxt": True,
                "lz4": True,
                "max_world": bvt.VITA_MAX_WORLD,
                "max_ui": bvt.VITA_MAX_UI,
                "lightmap_cap": bvt.VITA_MAX_LIGHTMAP,
                "alpha8_cap": bvt.VITA_MAX_ALPHA8,
                "streams": [],
                "files": {
                    "sharedassets0.assets": {
                        "name": "sharedassets0.assets",
                        "size": len(dummy_bytes),
                        "sha256": dummy_sha,
                    }
                },
            }
            opts = {
                "policy_version": bvt.TEXTURE_POLICY_VERSION,
                "max_world": bvt.VITA_MAX_WORLD,
                "max_ui": bvt.VITA_MAX_UI,
                "lightmap_cap": bvt.VITA_MAX_LIGHTMAP,
                "alpha8_cap": bvt.VITA_MAX_ALPHA8,
                "lz4": True,
                "preswizzle_dxt": True,
            }

            # Current policy version and matching options -> accepted.
            (pack_dir / "staging.json").write_text(json.dumps(base_staging), encoding="utf-8")
            matched = stage_data._pack_matches_unpacked(pack_dir, unpacked, "test-build", subst, **opts)
            self.assertIsNotNone(matched)

            # Missing texture_policy_version (legacy v1 pack like 9d11de92) -> rejected.
            legacy = dict(base_staging)
            legacy.pop("texture_policy_version")
            (pack_dir / "staging.json").write_text(json.dumps(legacy), encoding="utf-8")
            self.assertIsNone(stage_data._pack_matches_unpacked(pack_dir, unpacked, "test-build", subst, **opts))

            # Older texture_policy_version -> rejected.
            older = dict(base_staging, texture_policy_version=bvt.TEXTURE_POLICY_VERSION - 1)
            (pack_dir / "staging.json").write_text(json.dumps(older), encoding="utf-8")
            self.assertIsNone(stage_data._pack_matches_unpacked(pack_dir, unpacked, "test-build", subst, **opts))

            # Mismatched pack option (e.g. max_ui or lz4) -> rejected.
            (pack_dir / "staging.json").write_text(json.dumps(base_staging), encoding="utf-8")
            self.assertIsNone(
                stage_data._pack_matches_unpacked(
                    pack_dir, unpacked, "test-build", subst, **dict(opts, max_ui=512)
                )
            )
            self.assertIsNone(
                stage_data._pack_matches_unpacked(
                    pack_dir, unpacked, "test-build", subst, **dict(opts, lz4=False)
                )
            )


if __name__ == "__main__":
    unittest.main()
