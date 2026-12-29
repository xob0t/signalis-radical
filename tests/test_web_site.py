"""The browser checker should advertise exactly the builds supported by the port."""
import hashlib
import json
import shutil
import zipfile
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]


sys.path.insert(0, str(ROOT / "scripts/vita"))
import stage_web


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

    def test_builder_stages_only_pinned_tools_and_offline_packager(self):
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            root = Path(td)
            site = root / "public"
            pins = root / "pins.json"
            tools = json.loads((ROOT / "web/aot-toolchain.json").read_bytes())
            for name, spec in tools["artifacts"].items():
                content = name.encode()
                (root / spec["asset"]).write_bytes(content)
                spec.update(size=len(content), sha256=hashlib.sha256(content).hexdigest())
            pins.write_text(json.dumps(tools))
            (root / "generated.cpp").write_text("private")
            (root / "eboot.bin").write_bytes(b"private")
            stage_web.stage_site(root, site, pins=pins)
            web = site / "web"
            manifest = json.loads((web / "base/base-manifest.json").read_bytes())
            self.assertEqual(manifest["title_id"], "SGNL00001")
            self.assertNotIn("install", manifest["game"])
            self.assertEqual({f["path"] for f in manifest["files"]},
                             {"aot/" + n for n in tools["artifacts"]})
            self.assertFalse(list(site.rglob("generated.cpp")))
            self.assertFalse(list(site.rglob("eboot.bin")))
            for f in ("browser_build.js", "browser_compile.js", "aot_worker.js", "verify.js"):
                self.assertTrue((web / f).is_file())
            (root / "sdk-3d.tar.gz").write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "Wrong compiler"):
                stage_web.stage_site(root, site, pins=pins)
            self.assertEqual((web / "base/aot/sdk.tar.gz").read_bytes(), b"sdk.tar.gz")
            if shutil.which("node"):
                subprocess.run(["node", ROOT / "tests/web_package.mjs", web, root / "test.vpk"], check=True)
                with zipfile.ZipFile(root / "test.vpk") as package:
                    self.assertIsNone(package.testzip())
                    self.assertIn("data/data.unity3d", package.namelist())
                    self.assertFalse(any(n.startswith("cpp/") for n in package.namelist()))
