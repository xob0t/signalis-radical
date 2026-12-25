"""Basic validation tests for the SIGNALIS Radical game pack and locator."""

import subprocess
import sys
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
import locate  # noqa: E402


class PackTests(unittest.TestCase):
    def test_pack_validates(self):
        radical = locate.radical(needs=("pipeline", "vita_target"), exe=False)
        proc = subprocess.run(
            [sys.executable, "-I", str(radical / "tools/recovered/pack.py"), str(ROOT / "recovered")],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, msg=proc.stdout + proc.stderr)
        self.assertIn("signalis:", proc.stdout)
        self.assertIn("Steam build 20243420", proc.stdout)
        self.assertIn("SGNL00001", proc.stdout)


if __name__ == "__main__":
    unittest.main()
