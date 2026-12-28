"""Regression tests for independently timed draw-event diagnostics."""

import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
from unity_oracle import visibility


class VisibilityTests(unittest.TestCase):
    def setUp(self):
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        temp = tempfile.TemporaryDirectory(dir=work)
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.pc = self.root / "pc"
        (self.pc / "run").mkdir(parents=True)
        self.index = self.root / "index.json"
        self.log = self.pc / "run/draw-log.tsv"
        self.log.write_text("scene\tobject\tfirst\tlast\tframes\tranges\n"
                            "Level\tHint\t2\t4\t2\t2,4\n")
        self.review = {"object": "Hint", "visible_by_sha256": {}}
        samples = []
        for f in (1, 3, 5):
            path = self.root / f"shot-{f}.png"
            Image.new("RGB", (960, 544), (f, 70, 70)).save(path)
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            samples.append(dict(scene="Level", frame=f, file=path.name, sha256=digest))
            self.review["visible_by_sha256"][digest] = f == 3
        self.index.write_text(json.dumps(dict(route=["Level", "Area", "-"], samples=samples)))
        for f in range(6):
            red = 255 if f == 1 else 3 if f == 3 else f + 1
            Image.new("RGB", (960, 544), (red, 70, 70)).save(self.pc / f"shot-{f}-backbuffer.png")

    def compare(self, offset=1):
        return visibility.compare(self.index, self.pc, self.review, offset)["samples"]

    def test_preserves_exact_frames_and_breaks_ties_by_time_not_error(self):
        rows = self.compare()
        self.assertEqual([row["same_number"]["shot"] for row in rows], [1, 3, 5])
        self.assertEqual([row["same_player_frame"]["shot"] for row in rows], [0, 2, 4])
        self.assertEqual(rows[1]["same_player_frame"]["mae"], 0)
        self.assertTrue(rows[1]["same_number"]["drawn"])
        self.assertFalse(rows[1]["same_player_frame"]["drawn"])
        match = rows[1]["nearest_draw_match"]
        self.assertEqual((match["shot"], match["offset"], match["pct_over_24"]), (1, -1, 100))
        self.assertIsNone(rows[0]["nearest_draw_match"])
        self.assertIsNone(self.compare(0)[1]["nearest_draw_match"])

    def test_no_guessing_on_missing_or_ambiguous_evidence(self):
        original = self.log.read_text()
        self.log.write_text(original + original.splitlines(True)[1])
        with self.assertRaisesRegex(ValueError, "one draw row"):
            self.compare()
        self.log.write_text(original)
        (self.root / "shot-3.png").write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "changed Unity"):
            self.compare()
        self.review["visible_by_sha256"].clear()
        with self.assertRaisesRegex(ValueError, "label every"):
            self.compare()
