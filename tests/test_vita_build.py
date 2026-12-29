"""Check the Vita wrapper against Radical's build parser without running a build."""

import sys
from types import SimpleNamespace
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from scripts.vita import build as vita_build  # noqa: E402


class VitaBuildWrapperTests(unittest.TestCase):
    def test_older_pipeline_supports_standalone_exports_only(self):
        with (
            patch.object(vita_build, "_pipeline", return_value=SimpleNamespace(STAGES=["recover"])),
            patch.object(vita_build, "export_livearea", return_value=Path("art")) as art,
            patch.object(vita_build, "export_trophies", return_value=Path("TROPHY.TRP")) as trophies,
            patch.object(vita_build, "subprocess") as process,
        ):
            self.assertEqual(vita_build.main(["--export-livearea", "art", "--export-trophies"]), 0)
            self.assertEqual(art.call_args.kwargs["out_dir"], Path("art").resolve())
            trophies.assert_called_once()
            for args in (["--api-version"], ["--export-trophies", "recover"], []):
                with self.assertRaisesRegex(SystemExit, "Update Radical or set RADICAL_ROOT"):
                    vita_build.main(args)
            trophies.assert_called_once()
            process.run.assert_not_called()

    def test_stage_selection_and_forwarding(self):
        with (
            patch.object(vita_build.port, "installed_game", return_value=Path("game")),
            patch.object(vita_build.port, "rewind_env", return_value={}),
            patch.object(vita_build, "ensure_schemas") as schemas,
            patch.object(vita_build, "export_livearea") as art,
            patch.object(vita_build, "export_trophies") as trophies,
            patch.object(vita_build, "verify_release_vpk") as verify,
            patch.object(vita_build, "subprocess") as process,
        ):
            run = process.run
            run.return_value.returncode = 0
            for args in (["--", "recover"], ["--dn2cpp-opt", "vpk", "recover"],
                         ["--preserve-list", "package", "recover"], ["--help"], ["--api-version"]):
                with self.subTest(args=args):
                    self.assertEqual(vita_build.main(["--release", *args]), 0)
                    cmd = run.call_args.args[0]
                    self.assertEqual(cmd[-len(args):], args)
                    self.assertNotIn("--release", cmd)
                    self.assertNotIn("--first-launch-shaders", cmd)
                    schemas.assert_not_called()
                    art.assert_not_called()
                    trophies.assert_not_called()
                    verify.assert_not_called()

            self.assertEqual(vita_build.main(["--release", "--", "package"]), 0)
            schemas.assert_called_once()
            art.assert_not_called()
            trophies.assert_not_called()
            verify.assert_not_called()

            self.assertEqual(vita_build.main(["--dn2cpp-opt", "recover"]), 0)
            art.assert_called_once()
            trophies.assert_called_once()
            cmd = run.call_args.args[0]
            self.assertIn("--first-launch-shaders", cmd)
            self.assertIn("--vita-livearea", cmd)
            self.assertIn("--vita-trophy", cmd)
            self.assertEqual(vita_build.main([]), 0)
            self.assertEqual(art.call_count, 2)
            self.assertEqual(trophies.call_count, 2)

    def test_explicit_overrides_and_reserved_options(self):
        args = ["--schemas=custom", "--vita-livearea", "art", "--vita-trophy=custom", "--", "vpk"]
        cmd = vita_build.build_command(Path("engine"), Path("game"), args, livearea="auto", trophy="auto")
        self.assertEqual(cmd[-len(args):], args)
        self.assertNotIn("--schemas", cmd)
        self.assertNotIn("--vita-trophy", cmd)
        self.assertEqual(cmd.count("--vita-livearea"), 1)
        with patch.object(vita_build, "export_livearea") as art:
            with self.assertRaisesRegex(SystemExit, "owned"):
                vita_build.main(["--export-livearea", "--arch=x64"])
            art.assert_not_called()
