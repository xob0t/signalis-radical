"""Check the playtest runner's artifact paths without starting a game."""

import dataclasses
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import playtest_suite as suite


class PlaytestRunner(unittest.TestCase):
    @patch.dict("os.environ", RADICAL_AUDIO="device")
    def test_relative_pc_paths_survive_route_working_directory(self):
        with tempfile.TemporaryDirectory(dir=".") as tmp, patch.object(suite.subprocess, "call") as call:
            out = Path(tmp).resolve().relative_to(Path.cwd().resolve())
            args = ["--out", str(out), "--routes", "cryo_turn_release",
                    "--radical-exe", "build/radical.exe", "--game", "game",
                    "--game-assembly", "offline/GameAssembly.dll", "--schemas", "schemas",
                    "--fmod-events", "audio/events.json"]
            call.return_value = 0
            with patch.object(suite, "ROUTES", {"cryo_turn_release": self.route()}):
                self.assertEqual(suite.main(args), 0)
            cmd = call.call_args.args[0]
            env = call.call_args.kwargs["env"]
            self.assertEqual(env["RADICAL_AUDIO"], "null")
            route_dir = out.resolve() / "cryo_turn_release"
            self.assertEqual(Path(call.call_args.kwargs["cwd"]), route_dir)
            self.assertEqual(Path(env["RADICAL_INPUT_SCRIPT"]), route_dir / "input.txt")
            self.assertEqual(Path(env["SIGNALIS_FMOD_EVENTS"]), Path("audio/events.json").resolve())
            for flag in ("--game", "--game-assembly", "--work", "--schemas"):
                self.assertTrue(Path(cmd[cmd.index(flag) + 1]).is_absolute())

    def route(self):
        return dataclasses.replace(suite.ROUTES["cryo_turn_release"], verify=self.verify)

    def verify(self, directory, log, state, rc, check_cg):
        if check_cg:
            self.assertEqual(directory.name, "new-console")
            self.assertIn("new game log", log)
            self.assertIn("new runner output", log)
            self.assertNotIn("stale", log)
        return suite.OracleResult(route="cryo_turn_release", passed=True)

    def test_vita_requires_one_fresh_capture(self):
        args = suite.parse_args(["--target", "vita", "--host", "192.0.2.1",
                                 "--vita-run-py", "run.py", "--vpk", "game.vpk"])
        for count in (0, 1, 2):
            with self.subTest(count=count), tempfile.TemporaryDirectory() as tmp:
                route = self.route()
                root = Path(tmp) / route.name
                old = root / "old-console"
                old.mkdir(parents=True)
                (old / "radical.log").write_text("stale")

                def run(cmd, **kwargs):
                    kwargs["stdout"].write(b"new runner output")
                    for name in ("new-console", "other-console")[:count]:
                        (root / name).mkdir()
                        (root / name / "radical.log").write_text("new game log")
                    return 0

                with patch.object(suite.subprocess, "call", side_effect=run):
                    result = suite.run_route(route, args, Path(tmp))
                self.assertEqual(result.passed, count == 1)
