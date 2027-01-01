"""Exercise both cursor axes and require a complete Adhesive Tape pickup."""
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import playtest_suite as suite


class TapePickup(unittest.TestCase):
    route = suite.ROUTES["tape_pickup"]

    def test_separate_stick_inputs(self):
        script = self.route.build_script()
        self.assertEqual(suite.validate_input_script(script), [])
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        for event in ("200 axis joystick1 0 -1.000", "233 axis joystick1 0 0.000",
                      "253 axis joystick1 1 1.000", "260 axis joystick1 1 0.000",
                      "290 button joystick1 0 down"):
            self.assertIn("frame " + event, script)

    def test_remap_requires_right_stick_and_matching_sandbox_profile(self):
        for layout, captured, saved, expected in (
            (1, 1, 1, True), (0, 0, 0, True), (1, 1, None, False),
            (1, 1, 0, False), (1, 0, 1, False), (1, None, 1, False),
            (None, 0, None, True), (None, 0, 0, False),
        ):
            with self.subTest(layout=layout, captured=captured, saved=saved), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                options = ["--target", "vita", "--routes", "tape_pickup", "--host", "offline",
                           "--vpk", "test.vpk", "--vita-run-py", "run.py"]
                if layout is not None:
                    options.append("--tape-remap")
                    if layout == 0:
                        options.extend(["--tape-layout", "0"])
                folder = root / self.route.name

                def capture(command, **kwargs):
                    for forbidden in ("--real-saves", "--clear-saves", "--clear-real-saves"):
                        self.assertNotIn(forbidden, command)
                    self.assertIn("--no-install", command)
                    output = folder / "test-console/saves/save"
                    (output / "01").mkdir(parents=True)
                    if captured is not None:
                        (output / "01/settings.ini").write_text(f"clayout={captured}\n")
                    if saved is not None:
                        (output / "controls.xml").write_bytes(suite._tape_controls_xml(saved))
                    return 0

                with patch.object(suite.subprocess, "call", side_effect=capture), patch.object(
                    self.route, "verify", return_value=suite.OracleResult(self.route.name, True)
                ):
                    result = suite.run_route(self.route, suite.parse_args(options), root)
                self.assertEqual(result.passed, expected, result.failures)
                if layout is None:
                    self.assertFalse((folder / "controls.xml").exists())
                    continue
                xml = (folder / "controls.xml").read_text()
                self.assertEqual(xml.count('action="0" pole="0" elem="7" type="1" range="1"'), 2)
                self.assertIn('action="1" pole="0" elem="3" type="0" range="0"', xml)
                script = (folder / "input.txt").read_text()
                self.assertIn("frame 40 axis joystick1 4 -1.000", script)
                self.assertIn("frame 253 axis joystick1 4 1.000", script)
                self.assertNotIn("axis joystick1 1 ", script)

    @unittest.skipIf(suite.Image is None or suite.np is None, "requires NumPy and Pillow")
    def test_both_axes_and_collection_required(self):
        camera = ("go", "Events/PEN_PC/CameraOrigin/CameraPivot/EventCameraPC", {"px": 1, "py": 2, "pz": 0})
        tape = ("go", "Events/PEN_PC/TapePickup", {"px": 3, "py": 4, "pz": 0})
        keyboard = ("go", "Events/PEN_PC/PEN_PC/Keyboard", {"px": 0, "py": 0, "pz": 0})
        model = ("go", "UI/Inventory/ItemCamera/3DObjHolder/Adhesive Tape(Clone)", {"px": 0, "py": 0, "pz": 0})
        state = suite.StateTsvData(counts={165: 3, 342: 1, 545: 2},
                                   details={165: [camera, keyboard, tape], 342: [model], 545: [camera, keyboard]})
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)

            def hand(frame, x, y):
                image = suite.Image.new("RGB", (960, 544))
                image.paste("white", (x, y, x + 12, y + 12))
                image.save(root / f"shot-{frame}-backbuffer.png")

            def initial(cursor=True):
                image = suite.Image.new("RGB", (960, 544))
                image.paste("white", (345, 220, 355, 260))
                if cursor:
                    for x, y in ((480, 269), (480, 275), (477, 272), (483, 272)):
                        image.paste("white", (x, y, x + 2, y + 2))
                image.save(root / "shot-165-backbuffer.png")

            def prompt():
                image = suite.Image.new("RGB", (960, 544))
                for y in (395, 502):
                    image.paste("white", (250, y, 710, y + 1))
                for x in range(350, 458, 6):
                    image.paste("white", (x, 416, x + 3, 425))
                image.save(root / "shot-342-backbuffer.png")

            def verify():
                return self.route.verify(root, "", state, 0)

            preview = root / "shot-342-rt-ItemCamera.png"
            initial()
            prompt()
            hand(236, 255, 285)
            hand(275, 255, 309)
            self.assertIn("missing item preview", " ".join(verify().failures))
            suite.Image.new("RGB", (32, 32)).save(preview)
            self.assertIn("blank or obscured", " ".join(verify().failures))
            item = suite.Image.new("RGB", (32, 32))
            item.paste("white", (11, 10, 22, 21))
            item.save(preview)
            self.assertTrue(verify().passed, verify().failures)
            for frame, error, restore in ((165, "blank terminal display", initial),
                                          (342, "blank tape pickup prompt", prompt)):
                suite.Image.new("RGB", (960, 544)).save(root / f"shot-{frame}-backbuffer.png")
                self.assertIn(error, " ".join(verify().failures))
                restore()
            initial(cursor=False)
            self.assertIn("missing initial cursor", " ".join(verify().failures))
            initial()
            for fields in ({}, {"px": float("nan"), "py": 2, "pz": 0},
                           {"px": 1, "py": float("inf"), "pz": 0}):
                with self.subTest(fields=fields):
                    malformed = ("go", tape[1], fields)
                    state.details[545] = [camera, keyboard, malformed]
                    state.counts[545] = 3
                    self.assertIn("TapePickup present=True", " ".join(verify().failures))
                    state.details[545] = [camera, keyboard]
                    state.counts[545] = 2
                    state.details[165] = [camera, keyboard, malformed]
                    self.assertIn("malformed GameObject telemetry", " ".join(verify().failures))
                    state.details[165] = [camera, keyboard, tape]
            state.counts[545] = 3
            self.assertIn("incomplete state capture", " ".join(verify().failures))
            state.counts[545] = 2
            state.details[342] = []
            self.assertIn("missing Adhesive Tape", " ".join(verify().failures))
            state.details[342] = [model]
            hand(165, 255, 285)
            self.assertIn("already on tape", " ".join(verify().failures))
            initial()
            hand(236, 255, 296)
            hand(275, 255, 296)
            self.assertIn("did not move down", " ".join(verify().failures))
            hand(236, 480, 272)
            hand(275, 480, 297)
            self.assertIn("did not reach the tape", " ".join(verify().failures))
            hand(236, 255, 285)
            hand(275, 255, 309)
            state.details[545] = [camera]
            self.assertIn("keyboard telemetry", " ".join(verify().failures))
            state.details[545] = [camera, keyboard, tape]
            self.assertIn("TapePickup present=True", " ".join(verify().failures))
            state.details[545] = []
            self.assertIn("missing active Mess Hall terminal camera", " ".join(verify().failures))
