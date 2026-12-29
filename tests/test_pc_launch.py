"""Exercise the real run harness and pack with a synthetic offline DLL and no game."""

import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import port  # noqa: E402


class PcLaunchTests(unittest.TestCase):
    def setUp(self):
        self.engine = port.locate.radical(needs=("pipeline", "run_harness"), exe=False)
        port.WORK.mkdir(exist_ok=True)
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(dir=port.WORK)))
        self.game = self.root / "game"
        self.dll = self.root / "custom package/GameAssembly.dll"
        self.dll.parent.mkdir()
        self.dll.write_bytes(b"offline")
        self.enterContext(patch.multiple(port, WORK=self.root, PACKAGE=self.dll.parent,
                                         SCHEMAS=self.root / "schemas"))
        pack_env = {"RADICAL_ROOT": str(self.engine)}
        self.rewind = self.enterContext(patch.object(port, "rewind_env", return_value=pack_env))
        pipeline = port.run_harness(self.engine)._pipeline()
        pack = pipeline.packs.load(port.PACK, env=pack_env)
        # Only the pack environment points at the engine's FMOD sources.
        self.enterContext(patch.dict(os.environ, RADICAL_ROOT=str(self.root)))
        check = self.enterContext(patch.object(pipeline, "check_game"))
        check.return_value.build = "test"
        self.info = self.dll.with_name("build-info.json")
        self.info.write_text(json.dumps({
            "pack_digest": pack.digest, "game_build": "test", "backend": "dn2cpp",
            "replaced": sorted(a.name for a in pack.assemblies if a.replacement),
            self.dll.name: hashlib.sha256(self.dll.read_bytes()).hexdigest(),
        }))
        self.export = self.enterContext(patch.object(port, "ensure_fmod_events", return_value=port.FMOD_EVENTS))
        self.call = self.enterContext(patch.object(port.subprocess, "call", return_value=17))

    def command(self, work):
        return [self.engine / "build/radical.exe", "--game", self.game, "--game-assembly", self.dll,
                "--work", work, "--schemas", port.SCHEMAS]

    def test_room_preflight_and_hidden_route(self):
        self.assertEqual(port.verified_assembly(self.engine, self.game), self.dll)
        self.rewind.assert_called_once_with(self.engine)
        self.export.assert_not_called()
        self.call.assert_not_called()
        work = self.root / "custom room"
        env = dict(RADICAL_AUDIO="null", Radical_Audio="device", radical_window="normal",
                   RADICAL_WINDOW="normal", RADICAL_INPUT_SCRIPT="route.txt", SIGNALIS_FMOD_EVENTS="custom.json")
        self.assertEqual(port.run(self.engine, self.game, 12, work=work, env=env, capture_hz=60), 17)
        self.call.assert_called_once_with([*self.command(work), "--frames", "12"], cwd=work, env=dict(
            RADICAL_WINDOW="hidden", RADICAL_AUDIO="null", RADICAL_FIXED_DT="60",
            RADICAL_INPUT_SCRIPT="route.txt", SIGNALIS_FMOD_EVENTS="custom.json"))
        self.assertEqual(env["RADICAL_WINDOW"], "normal")
        self.export.assert_not_called()

    def test_only_wav_files_under_work_can_capture_audio(self):
        directory = self.root / "directory.wav"
        directory.mkdir()
        wav = self.root / "mix.wav"
        for target in (directory, self.root.parent / "other.wav", wav):
            with self.subTest(target=target):
                port.run(self.engine, self.game, 5, work=self.root, env={"Radical_Audio": f"wav:{target}"})
                env = self.call.call_args.kwargs["env"]
                self.assertEqual(env["RADICAL_AUDIO"], f"wav:{wav}" if target == wav else "null")
                self.assertNotIn("Radical_Audio", env)

    def test_play_omits_unlimited_frame_flag_and_clears_route(self):
        work = self.root / "desktop"
        with (patch.dict(os.environ, RADICAL_INPUT_SCRIPT="test", SIGNALIS_FMOD_EVENTS="override"),
              patch.object(port.locate, "radical", return_value=self.engine)):
            for args in ([], ["--frames", "23"]):
                argv = ["port.py", "play", "--game", str(self.game), *args]
                with self.subTest(args=args), patch.object(sys, "argv", argv):
                    self.assertEqual(port.main(), 17)
                    self.assertEqual(self.call.call_args.args[0], self.command(work) + args)
                    self.assertEqual(self.call.call_args.kwargs["cwd"], work)
                    env = self.call.call_args.kwargs["env"]
                    self.assertNotIn("RADICAL_INPUT_SCRIPT", env)
                    self.assertEqual(env["RADICAL_WINDOW"], "normal")
                    self.assertEqual(env["RADICAL_AUDIO"], "device")
                    self.assertEqual(env["SIGNALIS_FMOD_EVENTS"], str(port.FMOD_EVENTS))

    def test_rejections_precede_fmod_export_and_launch(self):
        for frames in (0, -1, True, 2147483648):
            with self.subTest(frames=frames), self.assertRaises(ValueError):
                port.run(self.engine, self.game, frames, env={})
        info = json.loads(self.info.read_text())
        for update in ({"replaced": []}, {self.dll.name: "stale"}):
            self.info.write_text(json.dumps({**info, **update}))
            with self.subTest(update=update), self.assertRaisesRegex(SystemExit, "build again"):
                port.run(self.engine, self.game, 20, env={})
        self.dll.unlink()
        with self.assertRaisesRegex(SystemExit, "build first"):
            port.verified_assembly(self.engine, self.game)
        self.export.assert_not_called()
        self.call.assert_not_called()

    def test_old_harness_requests_update(self):
        old = self.root / "tools/coverage/common.py"
        old.parent.mkdir(parents=True)
        old.touch()
        with self.assertRaisesRegex(SystemExit, "Update Radical"):
            port.run(self.root, self.game, 20, env={})
        self.rewind.assert_not_called()
        self.call.assert_not_called()
