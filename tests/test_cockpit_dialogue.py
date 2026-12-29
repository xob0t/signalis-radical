"""Cockpit dialogue checks using synthetic backbuffers. No game data required."""

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import playtest_suite as suite


class CockpitDialogue(unittest.TestCase):
    route = suite.ROUTES["cockpit_dialogue"]

    def test_route_enters_through_forward_hall(self):
        self.assertEqual(self.route.bench_room, "Forward_Hall")
        self.assertEqual(self.route.extra_env["RADICAL_GAME_BENCH_POS"], "607.2,-1426,0")
        script = self.route.build_script()
        self.assertEqual(suite.validate_input_script(script), [])
        self.assertIn("frame 455 button joystick1 0 down", script)
        self.assertIn("frame 850 button joystick1 0 down", script)

    @unittest.skipIf(suite.Image is None or suite.np is None, "requires NumPy and Pillow")
    def test_panel_must_show_text_then_dismiss(self):
        from PIL import ImageDraw

        state = suite.StateTsvData()
        for frame in self.route.detail_frames:
            state.details[frame] = [("go", "CameraPivot/EventCameraCockpit", {"px": 1, "py": 2})]
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            for x, y, width, height in ((324, 354, 312, 72), (246, 395, 468, 108)):
                view = suite.Image.new("RGB", (960, 544), "#383848")
                blank = view.copy()
                draw = ImageDraw.Draw(blank)
                draw.rectangle((x, y, x + width - 1, y + height - 1), "#0b0b0b", "white")
                draw.polygon([(473, y + height - 12), (487, y + height - 12),
                              (480, y + height - 5)], fill="white")
                text = blank.copy()
                ImageDraw.Draw(text).text((388, y + 15), "Inspect the controls.", fill="white")
                black = suite.Image.new("RGB", (960, 544))
                for opened, waiting, dismissed, failure in (
                    (text, text, view, None),
                    (blank, blank, view, "f550: cockpit panel blank"),
                    (view, view, view, "f550: cockpit panel closed"),
                    (text, view, view, "f810: cockpit panel closed"),
                    (text, text, text, "f935: cockpit panel text"),
                    (text, text, black, "f935: cockpit view is dark"),
                ):
                    with self.subTest(width=width, failure=failure):
                        for frame, image in ((453, view), (550, opened), (810, waiting), (935, dismissed)):
                            image.save(root / f"shot-{frame}-backbuffer.png")
                        result = self.route.verify(root, "", state, 0, False)
                        if failure is None:
                            self.assertTrue(result.passed, result.failures)
                        else:
                            self.assertFalse(result.passed)
                            self.assertIn(failure, " ".join(result.failures))
