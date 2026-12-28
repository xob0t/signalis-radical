"""Offline coverage of the static UI diagnostic."""

from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from unity_oracle import static_ui


class StaticUiTests(unittest.TestCase):
    def setUp(self):
        static_ui.WORK.mkdir(exist_ok=True)
        temp = tempfile.TemporaryDirectory(dir=static_ui.WORK)
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.out = self.root / "report"

    def frame(self, name, red=100, size=static_ui.SIZE, fill=(100, 100, 100)):
        path = self.root / name
        image = Image.new("RGB", size, fill)
        image.putpixel((0, 0), (red, 100, 100))
        image.save(path)
        return path

    def test_cli_keeps_transients_and_compares_native_temporal_medians(self):
        refs = [self.frame(f"ref{i}.png", r) for i, r in enumerate([0, 100, 100])]
        targets = [self.frame(f"pc{i}.png", r) for i, r in enumerate([124, 125])]
        with redirect_stdout(io.StringIO()):
            static_ui.main(["--unity", *map(str, refs), "--target", *map(str, targets),
                            "--out", str(self.out)])
        report = json.loads((self.out / "metrics.json").read_text(encoding="utf-8"))
        self.assertEqual(report["unity_vs_unity_median"][0]["max"], 100)
        self.assertEqual([row["pixels_over_24"] for row in report["target_vs_unity_median"]], [0, 1])
        median = report["median_vs_median"]
        self.assertEqual(median["max"], 24.5)
        self.assertEqual(median["pixels_over_24"], 1)
        self.assertAlmostEqual(median["mae"], 24.5 / (960 * 544 * 3))
        with Image.open(self.out / "diff.png") as diff:
            self.assertEqual(diff.size, (960, 544))
            self.assertEqual(diff.getpixel((0, 0)), (25, 0, 0))

    def test_invalid_sample_rejects_entire_sequence_before_output(self):
        good = self.frame("valid.png")
        corrupt = self.root / "broken.png"
        corrupt.write_bytes(good.read_bytes()[:100])
        for bad in (corrupt, self.frame("wrong.png", size=(960, 540)),
                    self.frame("dark.png", fill=(0, 0, 0))):
            with self.subTest(bad=bad), self.assertRaisesRegex(ValueError, bad.name):
                static_ui.compare([good, bad, good], [good], self.out)
            self.assertFalse(self.out.exists())

    def test_output_confined_to_work(self):
        with self.assertRaisesRegex(ValueError, "below work"):
            static_ui.compare([], [], static_ui.WORK / ".." / "other")
