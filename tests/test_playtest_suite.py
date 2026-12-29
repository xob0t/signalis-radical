"""Check the playtest runner's artifact paths without starting a game."""

import dataclasses
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import playtest_suite as suite


class PersonellBed(unittest.TestCase):
    def setUp(self):
        self.route = suite.ROUTES["personell_bed"]
        self.log = "SIGNALIS_BENCH: activated room 'Personell' (RoomComp=True)\n" + "".join(
            f"I input-script frame {f}: axis joystick1 1 {value}.000\n"
            for f, value in ((40, -1), (170, 0), (210, 1), (260, 0)))
        self.state = suite.StateTsvData()
        for frame in self.route.detail_frames:
            y = -590 if frame < 90 or frame >= 240 else -582.7
            root = dict(px=934.25, py=y, pz=0, rx=-0.70710678, ry=0, rz=0, rw=0.70710678)
            bed = dict(px=933.1, py=-580.21, sy=1.735)
            self.state.details[frame] = [
                ("go", "Character Origin/Character Root", root),
                ("go", "Personell/Chunk/Static Objects/Bed", bed),
            ]

    def verify(self):
        return self.route.verify(Path("."), self.log, self.state, 0)

    def test_optional_route_reaches_wall_then_backs_away(self):
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        self.assertEqual(suite.parse_args(["--routes", self.route.name]).routes, [self.route.name])
        self.assertFalse(suite.validate_input_script(self.route.build_script()))
        result = self.verify()
        self.assertTrue(result.passed, result.failures)

    def test_detects_transient_penetration_and_missing_motion(self):
        player = self.state.details[121][0][2]
        player["py"] = -576.993
        self.assertTrue(any("bed penetration at f121" in f for f in self.verify().failures))
        player["py"] = -582.7
        self.state.details[309][0][2]["py"] = -582.7
        self.assertTrue(any("reversal" in f for f in self.verify().failures))

    def test_requires_input_room_and_valid_pose(self):
        self.state.details[145][0][2]["rw"] = float("nan")
        self.log = ""
        failures = self.verify().failures
        for fragment in ("room activation", "input-script frame", "incomplete player pose"):
            self.assertTrue(any(fragment in msg for msg in failures))


@unittest.skipIf(suite.np is None or suite.Image is None, "needs NumPy and Pillow")
class CryoPanel(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.route = suite.ROUTES["cryo_panel"]
        self.log = "SIGNALIS_BENCH: activated room 'Cryogenics' (RoomComp=True)\n" + "".join(
            f"I input-script frame {f}: button joystick1 0 {edge}\n"
            for press in (83, 165, 225) for f, edge in ((press, "down"), (press + 4, "up")))
        self.state = suite.StateTsvData()
        prefix = "Events/PEN_CryoOverride/Pivot/Empty/LAB_PatternLockButton "
        for f in (161, 208, 260):
            self.state.details[f] = [("go", prefix + str(i), {}) for i in range(1, 10)]
            image = suite.Image.new("RGB", (320, 180), (30, 30, 30))
            if f == 208:
                self.state.details[f].append(("go", prefix + "5/Point light (2)", {}))
                image.paste("white", (148, 78, 172, 102))
            image.save(self.directory / f"shot-{f}-backbuffer.png")

    def verify(self):
        return self.route.verify(self.directory, self.log, self.state, 0)

    def test_optional_route_toggles_center_button(self):
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        self.assertFalse(suite.validate_input_script(self.route.build_script()))
        result = self.verify()
        self.assertTrue(result.passed, result.failures)

    def test_light_must_turn_on_then_off(self):
        self.state.details[260].append(self.state.details[208].pop())
        failures = self.verify().failures
        for frame in (208, 260):
            self.assertTrue(any(f"f{frame}: lit buttons" in msg for msg in failures))

    def test_background_dimming_is_not_a_button_press(self):
        for f, level in ((161, 80), (208, 30), (260, 80)):
            image = suite.Image.new("RGB", (320, 180), (level,) * 3)
            image.paste((110,) * 3, (148, 78, 172, 102))
            image.save(self.directory / f"shot-{f}-backbuffer.png")
        self.assertTrue(any("brighten" in f for f in self.verify().failures))

    def test_frozen_image_and_render_target_are_insufficient(self):
        shot = self.directory / "shot-208-backbuffer.png"
        shot.rename(self.directory / "shot-208-rt-EventCamera.png")
        self.assertTrue(any("backbuffer" in msg for msg in self.verify().failures))
        shot.write_bytes((self.directory / "shot-161-backbuffer.png").read_bytes())
        self.assertTrue(any("feedback" in msg for msg in self.verify().failures))

    def test_missing_input_and_cg_failure(self):
        self.log = "E shader drawn with no Cg program\n"
        failures = self.verify().failures
        for fragment in ("input-script frame", "room activation", "drawn with no Cg program"):
            self.assertTrue(any(fragment in msg for msg in failures))


@unittest.skipIf(suite.np is None or suite.Image is None, "needs NumPy and Pillow")
class FieldManual(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.route = suite.ROUTES["field_manual"]
        self.state = suite.StateTsvData()
        self.state.details[82] = [("go", "Stern Hall/Chunk/FieldGuide", {})]
        for frame, page in zip(self.route.shots, (1, 2, 3, 4, 5, 4, 5)):
            self.state.details[frame] = [("go", "UI/Book Content", {})]
            image = suite.Image.new("RGB", (480, 272))
            if page == 1:
                image.paste((200, 60, 10), (140, 75, 340, 180))
            else:
                for y in range(80, 80 + (page - 1) * 16, 16):
                    for x in range(90, 350, 8):
                        image.paste("white", (x, y, x + 3, y + 7))
                for x in (222, 232, 242, 252):
                    image.paste("gray", (x, 201, x + 3, 206))
                image.paste("gray", (227, 201, 229, 201 + page))
            image.save(self.shot(frame))

    def shot(self, frame):
        return self.directory / f"shot-{frame}-backbuffer.png"

    def verify(self):
        log = "SIGNALIS_BENCH: activated room 'Stern Hall' (RoomComp=True)"
        return self.route.verify(self.directory, log, self.state, 0)

    def test_opt_in_manual_pages(self):
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        self.assertFalse(suite.validate_input_script(self.route.build_script()))
        result = self.verify()
        self.assertTrue(result.passed, result.failures)

    def test_detects_text_over_cover_and_overflow(self):
        with suite.Image.open(self.shot(304)) as image:
            image.paste((200, 60, 10), (140, 75, 340, 180))
            image.paste("white", (80, 200, 200, 205))
            image.save(self.shot(152))
            image.save(self.shot(404))
        failures = self.verify().failures
        for fragment in ("cover", "footer"):
            self.assertTrue(any(fragment in msg for msg in failures))

    def test_rejects_cover_behind_valid_text(self):
        with suite.Image.open(self.shot(254)) as image:
            image.paste((200, 60, 10), (140, 120, 340, 180))
            image.save(self.shot(254))
        self.assertIn("f254: cover still visible behind manual text", self.verify().failures)

    def test_rejects_central_overflow_in_place_of_counter(self):
        with suite.Image.open(self.shot(254)) as image:
            image.paste("black", (180, 188, 300, 272))
            for y in (191, 216):
                for x in range(214, 266, 6):
                    image.paste("white", (x, y, x + 3, y + 7))
            image.save(self.shot(254))
        self.assertIn("f254: text extends into footer", self.verify().failures)

    def test_rejects_frozen_counter_while_body_pages_turn(self):
        with suite.Image.open(self.shot(304)) as image:
            footer = image.crop((180, 188, 300, 272))
        with suite.Image.open(self.shot(254)) as image:
            image.paste(footer, (180, 188))
            image.save(self.shot(254))
        self.assertIn("page indicator did not change", self.verify().failures)

    def test_detects_missing_text_and_failed_revisit(self):
        self.shot(254).write_bytes(self.shot(152).read_bytes())
        self.shot(404).write_bytes(self.shot(354).read_bytes())
        failures = self.verify().failures
        for fragment in ("missing manual text", "missing page indicator", "revisit"):
            self.assertTrue(any(fragment in msg for msg in failures))


class PlaytestRunner(unittest.TestCase):
    def test_capture_requires_current_directory_and_exact_frame(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            old = root / "old-console"
            old.mkdir()
            (old / "shot-161-backbuffer.png").touch()
            (root / "shot-1161-backbuffer.png").touch()
            self.assertIsNone(suite.find_shot(root, 161))
            current = root / "shot-0161-backbuffer.png"
            current.touch()
            self.assertEqual(suite.find_shot(root, 161), current)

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
            (route_dir / "shot-90.png").touch()
            with patch.object(suite, "ROUTES", {"cryo_turn_release": self.route()}):
                self.assertEqual(suite.main(args), 0)
            repeat = Path(call.call_args.kwargs["cwd"])
            self.assertNotEqual(repeat, route_dir)
            self.assertIsNone(suite.find_shot(repeat, 90))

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
