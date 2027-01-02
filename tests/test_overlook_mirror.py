"""Check the opening bathroom reflections without requiring image fixtures."""
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import playtest_suite as suite


class OverlookMirror(unittest.TestCase):
    route = suite.ROUTES["overlook_mirror"]

    def test_deterministic_vita_inputs(self):
        script = self.route.build_script()
        self.assertTrue(self.route.opt_in and self.route.vita_only)
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        self.assertEqual(suite.validate_input_script(script), [])
        self.assertEqual(self.route.shots, (300, 480, 660))
        self.assertEqual(self.route.extra_env["RADICAL_FIXED_DT"], "60")
        for event in ("330 axis joystick1 0 -1.000", "350 axis joystick1 0 0.000",
                      "510 axis joystick1 0 1.000", "530 axis joystick1 0 0.000"):
            self.assertIn("frame " + event, script)

    @unittest.skipUnless(suite.Image is not None and suite.np is not None, "requires Pillow and NumPy")
    def test_motion_requires_both_player_and_reflection(self):
        log = "SIGNALIS_BENCH: activated room 'OverlookBathroom' (RoomComp=True)\nRESULT exit 0"
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            for mode in ("live", "blank", "frozen", "blank turn", "flicker", "static player", "missing"):
                with self.subTest(mode=mode):
                    for j, frame in enumerate(self.route.shots):
                        path = root / f"shot-{frame}-backbuffer.png"
                        if mode == "missing" and j == 2:
                            path.unlink()
                            continue
                        im = suite.Image.new("RGB", (960, 544), (48, 48, 48))
                        x = (456, 409, 456)[j]
                        actor = 456 if mode == "static player" else x
                        im.paste("black", (actor - 11, 186, actor + 11, 228))
                        if mode == "flicker" and j == 1:
                            im.paste("white", (370, 105, 490, 139))
                        if mode != "blank" and not (mode == "blank turn" and j == 1):
                            reflected = 456 if mode in ("frozen", "flicker") else x
                            if mode in ("live", "static player") and j == 2:
                                reflected += 6
                            color = (95, 25, 18) if j != 1 or mode in ("frozen", "flicker") else (25, 25, 22)
                            im.paste(color, (reflected - 7, 114, reflected + 7, 133))
                        im.save(path)
                    result = self.route.verify(root, log, suite.StateTsvData(), 0)
                    self.assertEqual(result.passed, mode == "live", result)
                    if mode == "blank turn":
                        self.assertEqual(len(result.failures), 1)
                        self.assertIn("f300-660", result.failures[0])
