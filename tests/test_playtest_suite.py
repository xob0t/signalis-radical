"""Check the playtest runner's artifact paths without starting a game."""

import dataclasses
import math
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


@unittest.skipIf(suite.np is None or suite.Image is None, "needs NumPy and Pillow")
class SchoolVisibility(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.route = suite.ROUTES["school_visibility"]
        self.log = (
            "I Debug    SIGNALIS_BENCH: loading scene 'RES_School'\n"
            f"I input-script frame 40: button joystick1 {suite.BTN_CIRCLE} down\n"
            f"I input-script frame 165: button joystick1 {suite.BTN_CIRCLE} up\n"
            f"I input-script frame 185: button joystick1 {suite.BTN_CIRCLE} down\n"
            f"I input-script frame 310: button joystick1 {suite.BTN_CIRCLE} up\n"
            f"I input-script frame 840: axis joystick1 {suite.AXIS_RS_X} 1.000\n"
            f"I input-script frame 996: axis joystick1 {suite.AXIS_RS_X} 0.000\n"
            f"I input-script frame 1005: axis joystick1 {suite.AXIS_LS_Y} 1.000\n"
            f"I input-script frame 1038: axis joystick1 {suite.AXIS_LS_Y} 0.000\n"
        )
        self.state = suite.StateTsvData()
        positions = {
            835: (2305.90, 184.70, -225.00),
            1025: (2326.54, 184.78, -253.94),
            1045: (2336.72, 184.78, -270.25),
            1046: (2336.72, 184.78, -270.25),
            1047: (2336.72, 184.78, -270.25),
            1060: (2336.72, 184.78, -270.25),
            1080: (2336.72, 184.78, -270.25),
        }
        for frame, (px, py, pz) in positions.items():
            entries = [("go", suite._SCHOOL_WALKER, dict(px=px, py=py, pz=pz))]
            if frame == 835:
                entries.append(("go", suite._SCHOOL_CLASSROOM, {}))
            elif frame >= 1045:
                entries.append(("go", suite._SCHOOL_LIBRARY, {}))
                entries.append(("go", suite._SCHOOL_LIBRARY_PROPS, {}))
            self.state.details[frame] = entries

        cls_img = suite.Image.new("RGB", (160, 90), (8, 10, 14))
        cls_img.paste((95, 110, 125), (25, 20, 135, 65))
        cls_img.save(self.shot(835))

        lib_img = suite.Image.new("RGB", (160, 90), (4, 6, 10))
        lib_img.paste((55, 70, 88), (20, 35, 65, 58))
        lib_img.save(self.shot(1080))

    def shot(self, frame):
        return self.directory / f"shot-{frame}-backbuffer.png"

    def verify(self):
        return self.route.verify(self.directory, self.log, self.state, 0)

    def test_optional_route_transitions_classroom_to_library(self):
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        self.assertEqual(suite.parse_args(["--routes", self.route.name]).routes, [self.route.name])
        self.assertFalse(suite.validate_input_script(self.route.build_script()))
        result = self.verify()
        self.assertTrue(result.passed, result.failures)

    def test_detects_library_immediate_hide_regression(self):
        # Simulate pre-Build 77 SchoolPotato Loop 3 -> Loop 4 fallthrough hiding the library.
        self.state.details[1060] = [
            e for e in self.state.details[1060]
            if e[1] not in (suite._SCHOOL_LIBRARY, suite._SCHOOL_LIBRARY_PROPS)
        ]
        failures = self.verify().failures
        self.assertTrue(any("f1060: school chunks" in msg for msg in failures))

    def test_detects_one_frame_adjacent_disappearance(self):
        # Library disappearing on a single consecutive frame (f1046) must fail.
        self.state.details[1046] = [
            e for e in self.state.details[1046]
            if e[1] not in (suite._SCHOOL_LIBRARY, suite._SCHOOL_LIBRARY_PROPS)
        ]
        failures = self.verify().failures
        self.assertTrue(any("f1046: school chunks" in msg for msg in failures), failures)

    def test_detects_classroom_not_culled_outside_zone(self):
        self.state.details[1025].append(("go", suite._SCHOOL_CLASSROOM, {}))
        failures = self.verify().failures
        self.assertTrue(any("f1025: school chunks" in msg for msg in failures))

    def test_detects_walker_out_of_zone_and_non_finite_pose(self):
        self.state.details[1080][0][2]["pz"] = -250.0
        self.assertTrue(any("not inside CullZoneLibrary" in msg for msg in self.verify().failures))
        self.state.details[1080][0][2]["pz"] = -270.25
        self.state.details[1045][0][2]["px"] = float("nan")
        self.assertTrue(any("incomplete Walker position" in msg for msg in self.verify().failures))

    def test_rejects_rt_blank_and_unchanged_backbuffer(self):
        shot = self.shot(1080)
        rt = self.directory / "shot-1080-rt-EventCamera.png"
        shot.rename(rt)
        self.assertTrue(any("missing school backbuffer" in msg for msg in self.verify().failures))
        suite.Image.new("RGB", (160, 90), (0, 0, 0)).save(shot)
        self.assertTrue(any("appears blank" in msg for msg in self.verify().failures))
        # Uniform gray backbuffers must fail spatial variation even when MAE differs.
        suite.Image.new("RGB", (160, 90), (10, 10, 10)).save(self.shot(835))
        suite.Image.new("RGB", (160, 90), (20, 20, 20)).save(shot)
        failures = self.verify().failures
        self.assertTrue(any("f835: school view appears blank or uniform" in msg for msg in failures), failures)
        self.assertTrue(any("f1080: school view appears blank or uniform" in msg for msg in failures), failures)
        # Restore classroom image and verify identical backbuffers are rejected.
        cls_img = suite.Image.new("RGB", (160, 90), (8, 10, 14))
        cls_img.paste((95, 110, 125), (25, 20, 135, 65))
        cls_img.save(self.shot(835))
        shot.write_bytes(self.shot(835).read_bytes())
        self.assertTrue(any("did not change" in msg for msg in self.verify().failures))

    def test_requires_scene_load_inputs_and_rejects_cg_fatal(self):
        self.log = "E shader drawn with no Cg program\n"
        failures = self.verify().failures
        for fragment in ("RES_School scene load", "input-script frame", "drawn with no Cg program"):
            self.assertTrue(any(fragment in msg for msg in failures))


@unittest.skipIf(suite.np is None or suite.Image is None, "needs NumPy and Pillow")
class SidestepFootLift(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.route = suite.ROUTES["sidestep_foot_lift"]
        self.log = (
            "I Debug    SIGNALIS_BENCH: activated room 'Office (Save Room)' "
            "(RoomComp=True) at (392.0,-4746.0,0.0)\n"
            f"I input-script frame 505: button joystick1 {suite.BTN_L} down\n"
            f"I input-script frame 505: axis joystick1 {suite.AXIS_LT} 1.000\n"
            f"I input-script frame 535: axis joystick1 {suite.AXIS_LS_X} -1.000\n"
            f"I input-script frame 615: axis joystick1 {suite.AXIS_LS_X} 0.000\n"
            f"I input-script frame 620: axis joystick1 {suite.AXIS_LS_X} 1.000\n"
            f"I input-script frame 700: axis joystick1 {suite.AXIS_LS_X} 0.000\n"
            f"I input-script frame 725: axis joystick1 {suite.AXIS_LT} 0.000\n"
            f"I input-script frame 725: button joystick1 {suite.BTN_L} up\n"
        )
        self.state = suite.StateTsvData()
        self.flare_path = (
            "__Prerequisites__/Character Origin/Character Root/Ellie_Default/metarig/Root/hips/spine/"
            "chest/shoulder_R/upper_arm_R/forearm_R/hand_R/WeaponMount/Weapons/FlareGun"
        )
        self.state.details[38] = [
            ("go", "Office (Save Room)", {}),
            ("go", "Office (Save Room)/Chunk/ItemPickup_FlareGun", {}),
        ]
        self.state.details[285] = [
            ("go", "Office (Save Room)", {}),
            ("go", "Office (Save Room)/Chunk", {}),
        ]
        self.state.details[500] = [
            ("go", "Character Origin/Character Root", dict(px=383.55, py=-4742.64, pz=0.0)),
            ("go", self.flare_path, dict(px=383.55, py=-4742.20, pz=-1.20)),
        ]

        for frame in suite.SIDESTEP_WINDOW:
            if frame <= 535:
                rx = 383.56
            elif frame <= 615:
                rx = 383.56 - 3.12 * (frame - 535) / 80.0
            elif frame <= 700:
                rx = 380.44 + 3.23 * (frame - 615) / 85.0
            else:
                rx = 383.67

            # Alternating half-sine foot-lift arcs during sidestepping (540..700),
            # grounded baseline before f535 and grounded finish after f700.
            left_lift = 0.0
            right_lift = 0.0
            if 540 <= frame <= 576:
                left_lift = 0.14 * math.sin(math.pi * (frame - 540) / 36.0)
            elif 630 <= frame <= 666:
                left_lift = 0.13 * math.sin(math.pi * (frame - 630) / 36.0)
            if 568 <= frame <= 604:
                right_lift = 0.24 * math.sin(math.pi * (frame - 568) / 36.0)
            elif 660 <= frame <= 696:
                right_lift = 0.22 * math.sin(math.pi * (frame - 660) / 36.0)

            self.state.details[frame] = [
                ("go", "__Prerequisites__/Character Origin/Character Root", dict(px=rx, py=-4742.65, pz=0.0)),
                ("go", "__Prerequisites__/Character Origin/Character Root/Ellie_Default/IK Walker/Center",
                 dict(px=rx, py=-4742.65, pz=0.0)),
                ("go", "__Prerequisites__/Character Origin/Character Root/Ellie_Default/IK Walker/Center/Left",
                 dict(px=rx - 0.25, py=-4742.65, pz=-left_lift)),
                ("go", "__Prerequisites__/Character Origin/Character Root/Ellie_Default/IK Walker/Center/Right",
                 dict(px=rx + 0.25, py=-4742.65, pz=-right_lift)),
                ("go", self.flare_path, dict(px=rx, py=-4742.20, pz=-1.20)),
            ]

        img_a = suite.Image.new("RGB", (160, 90), (14, 14, 16))
        img_a.paste((80, 120, 80), (45, 35, 95, 60))
        img_a.save(self.shot(530))

        img_b = suite.Image.new("RGB", (160, 90), (14, 14, 16))
        img_b.paste((80, 120, 80), (35, 35, 85, 60))
        img_b.save(self.shot(575))

    def shot(self, frame):
        return self.directory / f"shot-{frame}-backbuffer.png"

    def verify(self):
        return self.route.verify(self.directory, self.log, self.state, 0)

    def test_optional_route_and_cross_platform_aim_script(self):
        self.assertNotIn(self.route.name, suite.parse_args([]).routes)
        self.assertEqual(suite.parse_args(["--routes", self.route.name]).routes, [self.route.name])
        script = self.route.build_script()
        self.assertFalse(suite.validate_input_script(script))
        # Must drive both Vita L button and PC Xbox 360 Left Trigger for Aim Mode.
        self.assertIn(f"frame 505 button joystick1 {suite.BTN_L} down", script)
        self.assertIn(f"frame 505 axis joystick1 {suite.AXIS_LT} 1.000", script)
        self.assertIn(f"frame 725 button joystick1 {suite.BTN_L} up", script)
        self.assertIn(f"frame 725 axis joystick1 {suite.AXIS_LT} 0.000", script)
        result = self.verify()
        self.assertTrue(result.passed, result.failures)

    def test_detects_flat_sliding_foot_regression(self):
        # Simulate pre-Build 77 lost Mathf.Sin result (feet slide flat with pz == center.pz).
        for idx, name in ((2, "Left"), (3, "Right")):
            saved = {}
            for frame in suite.SIDESTEP_WINDOW:
                saved[frame] = self.state.details[frame][idx][2]["pz"]
                self.state.details[frame][idx][2]["pz"] = 0.0
            failures = self.verify().failures
            self.assertTrue(any(f"{name} foot did not lift cleanly" in msg for msg in failures), failures)
            for frame, pz in saved.items():
                self.state.details[frame][idx][2]["pz"] = pz

    def test_detects_post_release_only_and_single_direction_lifts(self):
        # 1. Feet flat throughout active westward and eastward stick input, lifting only post-release.
        saved = {f: (self.state.details[f][2][2]["pz"], self.state.details[f][3][2]["pz"])
                 for f in suite.SIDESTEP_WINDOW}
        for frame in suite.SIDESTEP_WINDOW:
            lift = 0.0
            if 703 <= frame <= 719:
                lift = 0.18 * math.sin(math.pi * (frame - 703) / 16.0)
            self.state.details[frame][2][2]["pz"] = -lift
            self.state.details[frame][3][2]["pz"] = -lift
        failures = self.verify().failures
        for name in ("Left", "Right"):
            for direction in ("west", "east"):
                self.assertTrue(
                    any(f"{name} foot did not lift cleanly during {direction} sidestep" in msg for msg in failures),
                    failures,
                )
        # 2. Restored westward lift, but flat during eastward movement must still fail.
        for frame, (lpz, rpz) in saved.items():
            self.state.details[frame][2][2]["pz"] = lpz if frame <= 615 else 0.0
            self.state.details[frame][3][2]["pz"] = rpz if frame <= 615 else 0.0
        failures = self.verify().failures
        for name in ("Left", "Right"):
            self.assertTrue(
                any(f"{name} foot did not lift cleanly during east sidestep" in msg for msg in failures),
                failures,
            )

    def test_detects_out_of_range_spike_and_nan(self):
        self.state.details[579][3][2]["pz"] = -1.5
        self.assertTrue(any("Right foot lift out of physical range" in msg for msg in self.verify().failures))
        self.state.details[579][3][2]["pz"] = -0.20
        self.state.details[575][2][2]["pz"] = float("nan")
        self.assertTrue(any("non-finite player or IK foot transform" in msg for msg in self.verify().failures))
        # All three position components (px, py, pz) must be finite on every required transform.
        self.state.details[575][2][2]["pz"] = 0.0
        self.state.details[575][2][2]["py"] = float("nan")
        self.assertTrue(
            any("f575: non-finite player or IK foot transform" in msg for msg in self.verify().failures)
        )
        self.state.details[575][2][2]["py"] = -4742.65
        self.state.details[575][0][2]["pz"] = float("nan")
        self.assertTrue(
            any("f575: non-finite player or IK foot transform" in msg for msg in self.verify().failures)
        )
        self.state.details[575][0][2]["pz"] = 0.0
        self.state.details[575][1][2]["px"] = float("nan")
        self.assertTrue(
            any("f575: non-finite player or IK foot transform" in msg for msg in self.verify().failures)
        )

    def test_detects_hovering_foot_and_ungrounded_baseline(self):
        for frame in suite.SIDESTEP_WINDOW:
            self.state.details[frame][2][2]["pz"] = -0.14
        failures = self.verify().failures
        self.assertTrue(any("Left foot not grounded before sidestep" in msg for msg in failures), failures)
        self.assertTrue(
            any("Left foot did not complete a rise/peak/return arc during west sidestep" in msg for msg in failures),
            failures,
        )
        self.assertTrue(
            any("Left foot did not complete a rise/peak/return arc during east sidestep" in msg for msg in failures),
            failures,
        )

    def test_detects_missing_pickup_telemetry_and_equipped_weapon(self):
        # Deleting frame 285 entirely must fail rather than passing as "pickup gone".
        del self.state.details[285]
        self.assertTrue(
            any("f285: missing active Office (Save Room) telemetry" in msg for msg in self.verify().failures)
        )
        # Restore f285, then remove equipped FlareGun at f500 and during aiming.
        self.state.details[285] = [("go", "Office (Save Room)", {})]
        self.state.details[500] = [e for e in self.state.details[500] if e[1] != self.flare_path]
        self.assertTrue(
            any("f500: missing or non-finite equipped WeaponMount/Weapons/FlareGun" in msg
                for msg in self.verify().failures)
        )
        self.state.details[500].append(("go", self.flare_path, dict(px=383.55, py=-4742.20, pz=-1.20)))
        self.state.details[575] = [e for e in self.state.details[575] if e[1] != self.flare_path]
        self.assertTrue(
            any("missing equipped WeaponMount/Weapons/FlareGun on 1 aiming frames" in msg
                for msg in self.verify().failures)
        )

    def test_detects_missing_weapon_pickup_and_stuck_player(self):
        self.state.details[285] = [
            ("go", "Office (Save Room)", {}),
            ("go", "Office (Save Room)/Chunk/ItemPickup_FlareGun", {}),
        ]
        self.assertTrue(any("FlareGun pickup transition" in msg for msg in self.verify().failures))
        self.state.details[285] = [("go", "Office (Save Room)", {})]
        for frame in suite.SIDESTEP_WINDOW:
            self.state.details[frame][0][2]["px"] = 383.56
        self.assertTrue(any("insufficient aiming sidestep travel" in msg for msg in self.verify().failures))

    def test_rejects_uniform_frozen_shot_and_missing_log_events(self):
        # Uniform gray backbuffers must fail spatial variation even when MAE differs.
        suite.Image.new("RGB", (160, 90), (10, 10, 10)).save(self.shot(530))
        suite.Image.new("RGB", (160, 90), (12, 12, 12)).save(self.shot(575))
        failures = self.verify().failures
        self.assertTrue(any("f530: aiming frame appears blank or uniform" in msg for msg in failures), failures)
        self.assertTrue(any("f575: aiming frame appears blank or uniform" in msg for msg in failures), failures)

        # Restore patterned shots, then check frozen shot and missing log events.
        img_a = suite.Image.new("RGB", (160, 90), (14, 14, 16))
        img_a.paste((80, 120, 80), (45, 35, 95, 60))
        img_a.save(self.shot(530))
        self.shot(575).write_bytes(self.shot(530).read_bytes())
        self.assertTrue(any("no visual change" in msg for msg in self.verify().failures))
        self.log = "E shader drawn with no Cg program\n"
        failures = self.verify().failures
        for fragment in ("Office (Save Room) room activation", "input-script frame", "drawn with no Cg program"):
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
