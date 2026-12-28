"""The browser checker should advertise exactly the builds supported by the port."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]


class SiteTests(unittest.TestCase):
    def test_check_only(self):
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            site = Path(td) / "site"
            subprocess.run([sys.executable, "-I", ROOT / "port.py", "web", "--out", site],
                           cwd=ROOT, check=True)
            cfg = json.loads((site / "web/config.json").read_text(encoding="utf-8"))
            pack = json.loads((ROOT / "recovered/game-pack.json").read_text(encoding="utf-8"))
            self.assertEqual(cfg["game"]["builds"], pack["game"]["builds"])
            self.assertNotIn("install", cfg["game"])
            self.assertNotIn("packageName", cfg)
            self.assertFalse((site / "web/base").exists())
            self.assertTrue((site / "web/verify.js").is_file())
