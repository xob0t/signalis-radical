"""Keep Vita preloads scoped to the pod opening and Gate approach with local shader IDs."""
import sys
import unittest
from collections import Counter
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import vita_first_use as preload  # noqa: E402


class FirstUseTests(unittest.TestCase):
    shaders = [(*preload.STANDARD, 11), (*preload.TOON, 22), (*preload.MIRROR, 33),
               (*preload.DEPTH_MASK, 44), (*preload.CUTOUT, 55)]
    assets = [(key, i, size) for i, (key, size) in enumerate(preload.GATE_ASSETS.items(), 100)]

    def variants(self, target):
        blob = preload.manifest(self.shaders, self.assets)
        shuffled = [("other.assets", "Standard", 99), *reversed(self.shaders)]
        self.assertEqual(blob, preload.manifest(shuffled, reversed(self.assets)))
        self.assertTrue(blob.startswith(b"# radical first-use v1\n"))
        variants = set()
        for row in blob.decode("ascii").splitlines()[1:]:
            scene, kind, file, path_id, flags, cls, index, program = row.split("\t")
            self.assertIn(scene, ("PEN_Wreck", "PEN_Hole"))
            if scene != target or kind != "var":
                continue
            self.assertEqual((kind, flags, cls), ("var", "L", "48"))
            stage, *keywords = program.split()
            self.assertIn(stage, ("vs", "ps"))
            self.assertIn(index, ("0", "1"))
            key = (file, int(path_id), index, stage, frozenset(keywords))
            self.assertNotIn(key, variants)
            variants.add(key)
        return variants

    def test_only_expected_forward_variants(self):
        variants = self.variants("PEN_Wreck")
        self.assertEqual(Counter((file, pid) for file, pid, *_ in variants), {
            ("resources.assets", 11): 42, ("resources.assets", 22): 5, ("sharedassets8.assets", 33): 5,
        })
        self.assertNotIn(("resources.assets", 11, "1", "vs", frozenset(["DIRECTIONAL"])), variants)
        emission = {"DIRECTIONAL", "LIGHTPROBE_SH", "_ALPHATEST_ON", "_EMISSION",
                    "_SPECULARHIGHLIGHTS_OFF", "_GLOSSYREFLECTIONS_OFF"}
        self.assertIn(("resources.assets", 11, "0", "ps", frozenset(emission)), variants)
        self.assertIn(("resources.assets", 22, "1", "ps", frozenset(["POINT"])), variants)
        self.assertIn(("sharedassets8.assets", 33, "1", "ps", frozenset(["SPOT"])), variants)

    def test_gate_terrain_variants(self):
        variants = {row for row in self.variants("PEN_Hole") if "FOG_EXP2" in row[-1]}
        self.assertEqual(Counter((file, pid) for file, pid, *_ in variants), {
            ("resources.assets", 11): 17, ("sharedassets5.assets", 44): 2, ("sharedassets0.assets", 55): 2,
        })
        for file, pid in (("sharedassets5.assets", 44), ("sharedassets0.assets", 55)):
            for stage in ("vs", "ps"):
                self.assertIn((file, pid, "0", stage, frozenset(["FOG_EXP2"])), variants)
        for _, pid, index, stage, keywords in variants:
            if pid == 11:
                self.assertIn("DIRECTIONAL" if index == "0" else "SPOT", keywords)
                self.assertEqual("_SPECULARHIGHLIGHTS_OFF" in keywords, stage == "ps")
                self.assertEqual("_GLOSSYREFLECTIONS_OFF" in keywords, stage == "ps" and index == "0")
        self.assertEqual(sum("_PARALLAXMAP" in row[-1] for row in variants), 7)
        self.assertEqual(sum("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A" in row[-1] for row in variants), 3)

    def test_gate_camera_switch_variants(self):
        exit_rows = {row for row in self.variants("PEN_Hole") if "FOG_EXP2" not in row[-1]}
        base = {"DIRECTIONAL", "LIGHTPROBE_SH"}
        frag = base | {"_SPECULARHIGHLIGHTS_OFF", "_GLOSSYREFLECTIONS_OFF"}
        self.assertEqual(exit_rows, {
            ("resources.assets", 11, "0", "vs", frozenset(base)),
            ("resources.assets", 11, "0", "vs", frozenset(base | {"VERTEXLIGHT_ON"})),
            ("resources.assets", 11, "0", "ps", frozenset(frag)),
            ("resources.assets", 11, "0", "ps", frozenset(frag | {"_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A"})),
            ("resources.assets", 11, "1", "vs", frozenset(["POINT"])),
            ("resources.assets", 11, "1", "ps", frozenset(["POINT", "_SPECULARHIGHLIGHTS_OFF"])),
        })

    def test_reject_missing_or_ambiguous_shader(self):
        with self.assertRaisesRegex(ValueError, "Missing shader"):
            preload.manifest(self.shaders[:-1], self.assets)
        with self.assertRaisesRegex(ValueError, "Ambiguous shader"):
            preload.manifest([*self.shaders, (*preload.TOON, 44)], self.assets)

    def test_gate_uploads_textures_and_only_reads_mesh_bytes(self):
        rows = preload.manifest(self.shaders, self.assets).decode("ascii").splitlines()[1:]
        self.assertEqual(len(rows), 88)
        extras = [r.split("\t") for r in rows if "\tvar\t" not in r]
        self.assertEqual(Counter(row[1] for row in extras), {"tex": 6, "obj": 3})
        for row, ((file, cls, name), path_id, size) in zip(extras, self.assets, strict=True):
            kind, flag = {28: ("tex", "L"), 43: ("obj", "S")}[cls]
            self.assertEqual(row, ["PEN_Hole", kind, file, str(path_id), flag, str(cls), str(size), name])

    def test_gate_scan_matches_file_class_and_name(self):
        def obj(cls, name):
            return SimpleNamespace(type=SimpleNamespace(value=cls), peek_name=lambda: name,
                                   path_id=9001, byte_size=148)

        objects = [obj(43, "snowblind"), obj(28, "snowblind"), obj(28, "unrelated")]
        self.assertEqual(list(preload.gate_assets("resources.assets", objects)), [])
        self.assertEqual(list(preload.gate_assets("sharedassets9.assets", objects)), [
            (("sharedassets9.assets", 28, "snowblind"), 9001, 148),
        ])

    def test_reject_drift_in_gate_assets(self):
        key, path_id, size = self.assets[0]
        with self.assertRaisesRegex(ValueError, "Missing Gate asset"):
            preload.manifest(self.shaders, self.assets[1:])
        with self.assertRaisesRegex(ValueError, "Ambiguous Gate asset"):
            preload.manifest(self.shaders, [*self.assets, (key, 9001, size)])
        with self.assertRaisesRegex(ValueError, "Unexpected serialized size"):
            preload.manifest(self.shaders, [(key, path_id, size + 1), *self.assets[1:]])
