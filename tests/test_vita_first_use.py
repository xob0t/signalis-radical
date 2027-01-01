"""The Vita preload must stay scoped to the pod opening and use local shader IDs."""
import sys
import unittest
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import vita_first_use as preload  # noqa: E402


class FirstUseTests(unittest.TestCase):
    shaders = [(*preload.STANDARD, 11), (*preload.TOON, 22), (*preload.MIRROR, 33)]

    def test_only_expected_forward_variants(self):
        blob = preload.manifest(self.shaders)
        self.assertEqual(blob, preload.manifest([("other.assets", "Standard", 99), *reversed(self.shaders)]))
        variants = set()
        for row in blob.decode("ascii").splitlines()[1:]:
            scene, kind, file, path_id, flags, cls, index, program = row.split("\t")
            self.assertEqual((scene, kind, flags, cls), ("PEN_Wreck", "var", "L", "48"))
            stage, *keywords = program.split()
            self.assertIn(stage, ("vs", "ps"))
            self.assertIn(index, ("0", "1"))
            key = (file, int(path_id), index, stage, frozenset(keywords))
            self.assertNotIn(key, variants)
            variants.add(key)
        self.assertEqual(Counter((file, pid) for file, pid, *_ in variants), {
            ("resources.assets", 11): 42, ("resources.assets", 22): 5, ("sharedassets8.assets", 33): 5,
        })
        self.assertNotIn(("resources.assets", 11, "1", "vs", frozenset(["DIRECTIONAL"])), variants)
        emission = {"DIRECTIONAL", "LIGHTPROBE_SH", "_ALPHATEST_ON", "_EMISSION",
                    "_SPECULARHIGHLIGHTS_OFF", "_GLOSSYREFLECTIONS_OFF"}
        self.assertIn(("resources.assets", 11, "0", "ps", frozenset(emission)), variants)
        self.assertIn(("resources.assets", 22, "1", "ps", frozenset(["POINT"])), variants)
        self.assertIn(("sharedassets8.assets", 33, "1", "ps", frozenset(["SPOT"])), variants)

    def test_reject_missing_or_ambiguous_shader(self):
        with self.assertRaisesRegex(ValueError, "Missing shader"):
            preload.manifest(self.shaders[:-1])
        with self.assertRaisesRegex(ValueError, "Ambiguous shader"):
            preload.manifest([*self.shaders, (*preload.TOON, 44)])
