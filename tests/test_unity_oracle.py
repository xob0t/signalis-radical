"""Offline tests for the Unity recorder interchange and room gate."""
from contextlib import redirect_stderr, redirect_stdout
import hashlib
import io
import json
import math
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import room_suite as suite
from unity_oracle import gate, pose, sequence, snapshot


def samples(*, straight=False, a_pose=False, rotation="0,0,0,1", frame=200):
    points = {"hips": (0, 0, 0), "spine": (0, 1, 0), "head": (0, 2, 0)}
    for sign, side in ((1, "L"), (-1, "R")):
        points["thigh_" + side] = (sign, 0, 0)
        points["upper_arm_" + side] = (sign, 1, 0)
        points["forearm_" + side] = (sign * 2, 1, 0) if straight else (sign, 0, 0)
        points["hand_" + side] = (sign * 3, 1, 0) if straight else (sign, -1, 0)
        if a_pose:
            # Equal length segments straddling the measured shoulder-to-hand angle.
            x, y = sign, 1
            for part, angle in (("forearm", 36.274 - 6.812 / 2), ("hand", 36.274 + 6.812 / 2)):
                x += sign * math.cos(math.radians(angle))
                y -= math.sin(math.radians(angle))
                points[part + "_" + side] = (x, y, 0)
    return [f"{frame} BODYPOSE -8 {name} {p} ({rotation})\n" for name, p in points.items()]


class PoseChecks(unittest.TestCase):
    def test_quaternion_sign_scale_and_world_position(self):
        ref = pose.parse_bodypose(samples())
        negated = pose.parse_bodypose(samples(rotation="0,0,0,-2"))
        self.assertEqual(pose.compare_poses(ref, negated)["max_angle_deg"], 0)
        rotated = pose.parse_bodypose(samples(rotation="0,1,0,1"))
        rotated["Head"] = pose.Bone((3, 6, 0), rotated["Head"].rotation)
        delta = pose.compare_poses(ref, rotated)
        self.assertAlmostEqual(delta["max_angle_deg"], 90)
        self.assertAlmostEqual(delta["max_position"], 5)

    def test_t_pose_uses_both_arms_and_detects_bent_elbows(self):
        raised = pose.parse_bodypose(samples(straight=True))
        self.assertTrue(pose.arm_geometry(raised)["t_pose"])
        self.assertTrue(pose.arm_geometry(raised)["bind_pose"])
        raised["LeftForeArm"] = pose.Bone((2, 3, 0), (0, 0, 0, 1))
        self.assertFalse(pose.arm_geometry(raised)["t_pose"])
        self.assertFalse(pose.arm_geometry(raised)["bind_pose"])
        self.assertFalse(pose.arm_geometry(pose.parse_bodypose(samples()))["bind_pose"])

    def test_elster_a_pose_is_a_bind_pose(self):
        geometry = pose.arm_geometry(pose.parse_bodypose(samples(a_pose=True)))
        self.assertTrue(geometry["bind_pose"])
        self.assertFalse(geometry["t_pose"])
        for angle, bend in zip(geometry["arm_from_lateral_deg"], geometry["elbow_bend_deg"]):
            self.assertAlmostEqual(angle, 36.274)
            self.assertAlmostEqual(bend, 6.812)

    def test_invalid_data_and_multiple_frames(self):
        rows = samples()
        for bad in ([], rows[:-1], rows * 2, rows + samples(frame=10), rows + ["bad BODYPOSE"],
                    samples(rotation="0,0,0,0"), samples(rotation="1,2,3,inf"),
                    samples(rotation="1,nan,0,1"), [rows[0].replace("-8", "-9"), *rows[1:]]):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                pose.parse_bodypose(bad)
        self.assertEqual(pose.parse_bodypose(rows + samples(frame=10), 200), pose.parse_bodypose(rows))

    def test_state_excludes_enemies_fixed_updates_and_other_frames(self):
        rows = []
        for name in pose.BONES:
            path = "Character Root/Ellie/metarig/Root/hips" + ("/" + name if name != "hips" else "")
            row = f"DETAIL f=200 s=- go id=3 px=1 py=2 pz=3 rx=0 ry=0 rz=0 rw=1 path=Player/{path}"
            rows.extend([row, row.replace("Character Root", "Enemy"), row.replace("s=-", "s=1"),
                         row.replace("f=200", "f=201")])
        rows.append(rows[0].replace("/Root/hips", "/Root/hipsExtra/hips"))
        state = pose.parse_state(rows, 200)
        self.assertEqual(state["LeftArm"].position, (1, 2, 3))
        self.assertEqual(state.frame, 200)
        with self.assertRaises(ValueError):
            pose.parse_state(rows + [rows[0].replace("Ellie", "Ellie2")], 200)

    def test_almost_black_with_visible_detail(self):
        image = Image.new("RGB", gate.SIZE)
        image.putpixel((1, 1), (255, 255, 255))
        self.assertTrue(suite.image_stats(image, oracle=True)["is_black"])
        image.paste((200, 200, 200), (0, 0, 40, 40))
        self.assertFalse(suite.image_stats(image, oracle=True)["is_black"])

    def test_pixel_threshold_counts_any_channel_once_and_excludes_24(self):
        diff = Image.new("RGB", (3, 1))
        diff.putdata([(0, 0, 25), (25, 25, 25), (24, 24, 24)])
        self.assertAlmostEqual(gate.pct_over_24(diff), 200 / 3)

    def test_limits(self):
        for value in (-1, float("nan"), float("inf")):
            with self.assertRaises(ValueError):
                gate.Limits(position=value)


class ReadOnlyChecks(unittest.TestCase):
    def test_registry_snapshot_preserves_types_and_missing_key(self):
        reg = MagicMock()
        reg.OpenKey.side_effect = FileNotFoundError
        self.assertIsNone(snapshot.player_prefs(reg))
        reg.OpenKey.side_effect = None
        reg.QueryInfoKey.return_value = (0, 0, 0)
        self.assertEqual(snapshot.player_prefs(reg), ({}, {}))
        reg.QueryInfoKey.side_effect = [(1, 0, 0), (0, 1, 0)]
        reg.EnumKey.return_value = "child"
        reg.EnumValue.return_value = ("data", b"test", 3)
        self.assertEqual(snapshot.player_prefs(reg), ({}, {"child": ({"data": (3, b"test")}, {})}))
        reg.SetValueEx.assert_not_called()

    def test_file_changes_are_detected(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.assertIsNone(snapshot.tree_snapshot(root / "missing"))
            path = root / "save"
            path.write_bytes(b"first")
            before = snapshot.tree_snapshot(root)
            path.write_bytes(b"other")
            self.assertNotEqual(snapshot.tree_snapshot(root), before)

    def test_local_low_prefers_known_folder_with_profile_fallback(self):
        with tempfile.TemporaryDirectory() as temp, patch.dict(os.environ, USERPROFILE=temp):
            redirected = Path(temp) / "redirected"
            with patch.object(snapshot, "_known_local_low", return_value=redirected) as known:
                self.assertEqual(snapshot.local_low(), redirected)
                known.side_effect = OSError
                self.assertEqual(snapshot.local_low(), Path(temp) / "AppData" / "LocalLow")
                del os.environ["USERPROFILE"]
                with patch.object(Path, "home", return_value=Path(temp)):
                    self.assertEqual(snapshot.local_low(), Path(temp) / "AppData" / "LocalLow")

    def test_verify_read_only_checks_both_trees_and_player_prefs(self):
        reg = MagicMock()
        reg.QueryInfoKey.return_value = (0, 1, 0)
        reg.EnumValue.return_value = ("volume", 3, 4)
        with tempfile.TemporaryDirectory() as temp, patch.dict(sys.modules, winreg=reg):
            game = Path(temp) / "game"
            low = Path(temp) / "redirected"
            local = low / "rose-engine" / "SIGNALIS"
            game.mkdir()
            local.mkdir(parents=True)
            with patch.object(snapshot, "local_low", return_value=low):
                with snapshot.verify_read_only(game):
                    pass
                for label, root in (("installation", game), ("LocalLow", local)):
                    with self.subTest(tree=label):
                        save = root / "save"
                        save.write_bytes(b"old")
                        with self.assertRaisesRegex(RuntimeError, label), snapshot.verify_read_only(game):
                            save.write_bytes(b"new")
                        self.assertEqual(save.read_bytes(), b"new")
                        empty = root / "empty"
                        with self.assertRaisesRegex(RuntimeError, label), snapshot.verify_read_only(game):
                            empty.mkdir()
                        with self.assertRaisesRegex(RuntimeError, label), snapshot.verify_read_only(game):
                            empty.rmdir()
                with self.assertRaisesRegex(RuntimeError, "PlayerPrefs"), snapshot.verify_read_only(game):
                    reg.EnumValue.return_value = ("volume", 4, 4)
        reg.SetValueEx.assert_not_called()


class OracleCLI(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.enterContext(patch.object(suite, "WORK", self.root))
        self.source = self.root / "incoming"
        self.unity = self.root / "unity"
        self.pc = self.root / "pc"
        self.vita = self.root / "vita"
        self.report = self.root / "report"

    def cli(self, *args):
        self.output = io.StringIO()
        with redirect_stderr(self.output), redirect_stdout(self.output):
            return suite.main(list(map(str, args)))

    def export(self, root, name, *, color=(60, 60, 60), **pose_args):
        folder = root / name
        folder.mkdir(parents=True, exist_ok=True)
        Image.new("RGB", gate.SIZE, color).save(folder / "screenshot.png")
        case = suite.CASES_BY_NAME[name]
        if case.room:
            (folder / "bodypose.txt").write_text("".join(samples(**pose_args)))
        if root in (self.source, self.unity):
            manifest = {"case": name, "scene": case.scene, "platform": "unity", "shot_frame": 200,
                        "room_env": case.effective_room_env or "", "menu": case.menu or ""}
            (folder / "capture.json").write_text(json.dumps(manifest))
        return folder

    def stage(self, names, *extra):
        return self.cli("unity", "--source", self.source, "--out", self.unity,
                        "--cases", names, *extra)

    def compare(self, names, *extra):
        return self.cli("compare", "--cases", names, "--gate", "--unity", self.unity,
                        "--out", self.report, *extra)

    def test_stage_isolated_then_gate_passes_pc_only(self):
        names = "title,res-music,rot-metro"
        for name in names.split(","):
            self.export(self.source, name)
            self.export(self.pc, name)
        (self.source / "title" / "unrelated.dat").write_bytes(b"ignore")
        with patch("subprocess.run", side_effect=AssertionError("unexpected launch")):
            self.assertEqual(self.stage(names, "--frames", 200), 0, self.output.getvalue())
        self.assertFalse((self.unity / "title" / "unrelated.dat").exists())
        (self.source / "title" / "screenshot.png").write_bytes(b"changed")
        self.assertEqual(self.stage(names), 2)
        self.assertEqual(self.compare(names, "--pc", self.pc), 0, self.output.getvalue())
        report = json.loads((self.report / "compare.json").read_text())
        self.assertTrue(report["gate"]["passed"])
        self.assertEqual(report["cases"][1]["gate"]["deltas"]["pc"]["max_angle_deg"], 0)
        self.assertEqual(report["cases"][1]["gate"]["pose"]["pc"]["frame"], 200)
        self.assertEqual(report["cases"][0]["gate"]["pose"], {})

    def test_radio_gate_rejects_missing_spectrum_input_even_if_pixels_pass(self):
        log = ("W Debug    SIGNALIS_FMOD CreateFsb5Clip returned null for Radio.bank#2\n"
               "W Debug    SIGNALIS_FMOD CreateFsb5Clip returned null for UI.bank#20\n")
        metrics = suite.parse_radical_log(log)
        self.assertEqual(metrics["radio_bank_failures"], 1)
        for name in ("menu-radio", "menu-quickradio"):
            self.export(self.unity, name)
            folder = self.export(self.pc, name)
            (folder / "metrics.json").write_text(json.dumps(metrics))
            self.assertEqual(self.compare(name, "--pc", self.pc), 1)
            self.assertIn("Radio.bank clip failed", self.output.getvalue())

    def test_sequence_checks_every_image_and_pose_at_the_recorded_update(self):
        ref = self.export(self.unity, "res-music")
        pc = self.export(self.pc, "res-music")
        index = ref / "index.json"
        rows = []
        clock = ["DETAIL f=0 s=- globals frame_count=1 time=0\n"]
        for frame in (200, 300):
            image = ref / f"shot-{frame}.png"
            shutil.copyfile(ref / "screenshot.png", image)
            body = ref / f"pose-{frame}.txt"
            body.write_text("".join(samples(frame=frame)))
            rows.append(dict(frame=frame, file=image.name, pose=body.name,
                             sha256=hashlib.sha256(image.read_bytes()).hexdigest()))
            clock.append(f"DETAIL f={frame-1} s=- globals frame_count={frame}\n")
            shutil.copyfile(image, pc / f"shot-{frame-1}-backbuffer.png")
        index.write_text(json.dumps({"samples": rows}))
        (pc / "state.tsv").write_text("".join(clock))
        (pc / "bodypose.txt").write_text("".join(samples(frame=199) + samples(frame=299, rotation="0,1,0,0")))
        result = sequence.compare(index, pc)
        self.assertEqual([r["shot_frame"] for r in result], [199, 299])
        self.assertEqual([r["pose"]["max_angle_deg"] for r in result], [0, 180])
        image.write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "changed Unity image at frame 300"):
            sequence.compare(index, pc)
        index.write_text(json.dumps({"samples": rows[::-1]}))
        with self.assertRaisesRegex(ValueError, "strictly increasing"):
            sequence.compare(index, pc)

    def test_update_capture_checks_both_clocks_and_manifest(self):
        self.export(self.unity, "res-music")
        folder = self.export(self.pc, "res-music", frame=199)
        metrics = folder / "metrics.json"
        state = folder / "state.tsv"
        startup = "DETAIL f=0 s=- globals frame_count=1 time=0\n"
        shot = "DETAIL f=199 s=- globals frame_count=200 time=3.3166668\n"
        metrics.write_text(json.dumps({"shot_frame": 199, "unity_update_frame": 200}))
        state.write_text(startup + shot)
        self.assertEqual(self.compare("res-music", "--pc", self.pc), 0, self.output.getvalue())
        for invalid in (shot, startup, startup + shot + shot, startup.replace("time=0", "time=0.016") + shot,
                        startup + shot.replace("frame_count=200", "frame_count=201")):
            state.write_text(invalid)
            self.assertEqual(self.compare("res-music", "--pc", self.pc), 1)
        state.write_text(startup + shot)
        metrics.write_text(json.dumps({"shot_frame": 199, "unity_update_frame": 201}))
        self.assertEqual(self.compare("res-music", "--pc", self.pc), 1)
        self.assertIn("does not match reference", self.output.getvalue())

    def test_invalid_stage_never_publishes_partial_cases(self):
        self.export(self.source, "title")
        folder = self.export(self.source, "res-music", straight=True)
        self.assertEqual(self.stage("title,res-music"), 2)
        self.assertFalse((self.unity / "title").exists())
        self.assertEqual(self.stage("title", "--frames", 199), 2)
        self.assertEqual(self.stage("title", "--out", self.source), 2)
        self.assertEqual(self.stage("title", "--out", ROOT / "tools"), 2)
        (folder / "capture.json").write_text("{}")
        self.assertEqual(self.stage("res-music"), 2)
        self.assertIn("capture.json", self.output.getvalue())

    def test_bind_pose_rejected_on_import_and_still_compared_in_gate(self):
        self.export(self.source, "res-music", a_pose=True)
        self.assertEqual(self.stage("res-music"), 2)
        self.assertIn("A-pose", self.output.getvalue())
        self.export(self.unity, "res-music")
        self.export(self.pc, "res-music", a_pose=True, rotation="0,1,0,1")
        self.assertEqual(self.compare("res-music", "--pc", self.pc), 1)
        self.assertIn("pc A-pose", self.output.getvalue())
        self.assertIn("pc angle_deg", self.output.getvalue())

    def test_gate_requires_manifest_and_rejects_radical_metrics_independently(self):
        folder = self.export(self.unity, "title")
        self.export(self.pc, "title")
        manifest = folder / "capture.json"
        original = manifest.read_bytes()
        manifest.unlink()
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("capture.json", self.output.getvalue())
        (folder / "metrics.json").write_text("{}")
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("capture.json", self.output.getvalue())
        self.assertIn("Radical metrics", self.output.getvalue())
        manifest.write_bytes(original)
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("Radical metrics", self.output.getvalue())
        self.assertEqual(self.cli("unity", "--source", self.unity, "--out", self.source,
                                  "--cases", "title"), 2)
        self.assertIn("Radical metrics", self.output.getvalue())

    def test_flat_unity_image_cannot_shadow_or_replace_canonical_png(self):
        folder = self.export(self.unity, "title")
        self.export(self.pc, "title")
        Image.new("RGB", gate.SIZE, "white").save(self.unity / "title.png")
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("flat title.png", self.output.getvalue())
        row = json.loads((self.report / "compare.json").read_text())["cases"][0]
        self.assertEqual(Path(row["unity_shot"]), folder / "screenshot.png")
        self.assertTrue(row["unity_vs_pc"]["identical"])
        (folder / "screenshot.png").rename(folder / "shot-200-backbuffer.png")
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("unity missing screenshot", self.output.getvalue())

    def test_gate_checks_route_exit_and_frame_type_even_for_title(self):
        self.export(self.unity, "title")
        metrics = self.export(self.pc, "title") / "metrics.json"
        for field in ("exit_code", "returncode"):
            with self.subTest(field=field):
                metrics.write_text(json.dumps({"returncode": 0, field: 2}))
                self.assertEqual(self.compare("title", "--pc", self.pc), 1)
                self.assertIn("pc route failed", self.output.getvalue())
        for frame in (True, False, 0, -1, 1.0, "1", None):
            with self.subTest(frame=frame):
                metrics.write_text(json.dumps({"shot_frame": frame}))
                self.assertEqual(self.compare("title", "--pc", self.pc), 1)
                self.assertIn("pc invalid shot_frame", self.output.getvalue())

    def test_bad_metrics_fail_even_if_other_file_is_valid(self):
        self.export(self.unity, "title")
        metrics = self.export(self.pc, "title") / "metrics.json"
        summary = self.pc / "summary.json"
        for path in (metrics, summary):
            with self.subTest(path=path):
                metrics.write_text('{"exit_code": 0}')
                summary.write_text('{"cases": {"title": {"exit_code": 0}}}')
                path.write_text("{")
                self.assertEqual(self.compare("title", "--pc", self.pc), 1)
                self.assertIn(f"pc invalid {path.name}", self.output.getvalue())
                self.assertEqual(suite.load_case_metrics(self.pc, "title"), {"exit_code": 0})
                path.unlink()
                path.mkdir()
                self.assertEqual(self.compare("title", "--pc", self.pc), 1)
                self.assertIn(f"pc invalid {path.name}", self.output.getvalue())
                path.rmdir()
        summary.write_text('{"cases": {"title": {"exit_code": 1}}}')
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("pc conflicting exit_code", self.output.getvalue())

    def test_samefile_error_is_a_case_failure(self):
        self.export(self.unity, "title")
        self.export(self.pc, "title")
        with patch.object(Path, "samefile", side_effect=OSError("vanished")):
            self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.assertIn("pc cannot check screenshot identity (vanished)", self.output.getvalue())

    def test_gate_detects_visual_and_pose_regressions_independently(self):
        self.export(self.unity, "res-music")
        self.export(self.pc, "res-music", color=(90, 90, 90))
        self.export(self.vita, "res-music", straight=True, rotation="1,0,0,1")
        self.assertEqual(self.compare("res-music", "--pc", self.pc, "--vita", self.vita), 1)
        for reason in ("pc mae", "pc pct_over_24", "vita T-pose", "vita angle_deg", "vita position"):
            self.assertIn(reason, self.output.getvalue())
        self.assertIn("Max angle", (self.report / "report.md").read_text())
        self.assertEqual(self.compare("res-music", "--pc", self.pc, "--max-mae", 30,
                                      "--max-pct-over-24", 100), 0)

    def test_missing_corrupt_black_and_wrong_size_fail(self):
        self.assertEqual(self.compare("title", "--pc", self.pc), 1)
        self.export(self.unity, "title")
        folder = self.export(self.vita, "title", color=(0, 0, 0))
        self.assertEqual(self.compare("title", "--vita", self.vita), 1)
        self.assertIn("vita black", self.output.getvalue())
        path = folder / "screenshot.png"
        Image.new("RGB", (480, 272), "white").save(path)
        self.assertEqual(self.compare("title", "--vita", self.vita), 1)
        path.write_bytes(b"not a PNG")
        self.assertEqual(self.compare("title", "--vita", self.vita), 1)
        self.assertEqual(self.compare("title", "--vita", self.vita, "--max-mae", "nan"), 2)

    def test_menu_requires_player_pose_and_correct_frame(self):
        self.export(self.unity, "menu-options")
        folder = self.export(self.pc, "menu-options")
        (folder / "metrics.json").write_text('{"shot_frame": 42}')
        self.assertEqual(self.compare("menu-options", "--pc", self.pc), 1)
        self.assertIn("frame 42", self.output.getvalue())
        (folder / "bodypose.txt").unlink()
        self.assertEqual(self.compare("menu-options", "--pc", self.pc), 1)
        self.assertIn("missing BODYPOSE", self.output.getvalue())

    def test_exact_mae_gate_detects_one_pixel_and_rejects_self_comparison(self):
        self.export(self.unity, "title")
        path = self.export(self.pc, "title") / "screenshot.png"
        with Image.open(path) as image:
            rgb = image.convert("RGB")
        rgb.putpixel((1, 1), (61, 60, 60))
        rgb.save(path)
        self.assertEqual(self.compare("title", "--pc", self.pc, "--max-mae", 0), 1)
        self.assertIn("pc mae", self.output.getvalue())
        self.assertEqual(self.compare("title", "--pc", self.unity), 2)

    def test_subprocess_isolated_cli(self):
        import subprocess
        self.export(self.source, "title")
        # The subprocess derives WORK from the script location, independent of our patch.
        tools = self.root / "tools"
        shutil.copytree(ROOT / "tools/unity_oracle", tools / "unity_oracle",
                        ignore=shutil.ignore_patterns("__pycache__"))
        script = shutil.copyfile(ROOT / "tools/room_suite.py", tools / "room_suite.py")
        result = subprocess.run([sys.executable, "-I", str(script), "unity",
                                 "--source", str(self.source), "--out", str(self.root / "work/unity"),
                                 "--cases", "title"], capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("title frame=200", result.stdout)
