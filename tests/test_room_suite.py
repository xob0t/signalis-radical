"""Unit tests for tools/room_suite.py (curated room & overlay-menu benchmark + comparison harness)."""

from __future__ import annotations

import hashlib
import io
import json
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import room_suite  # noqa: E402


EXPECTED_ROOMS = (
    "title",
    "pen-cryo",
    "med-mynah",
    "res-music",
    "res-stcr-dorm",
    "exc-combat",
    "lab-sacrifice",
    "lab-surgery",
    "lab-glass",
    "rot-metro",
    "bos-falke",
)
EXPECTED_MENUS = (
    "menu-inventory",
    "menu-map",
    "menu-radio",
    "menu-quickradio",
    "menu-pause",
    "menu-options",
)


class CaseTableTests(unittest.TestCase):
    def test_case_table_completeness_and_uniqueness(self):
        names = [c.name for c in room_suite.CASES]
        self.assertEqual(len(names), len(set(names)), "duplicate case names found")
        self.assertEqual(tuple(names), EXPECTED_ROOMS + EXPECTED_MENUS)
        self.assertEqual(len(room_suite.CASES), 17)

        for c in room_suite.CASES:
            self.assertTrue(c.scene and " " not in c.scene, f"invalid scene on {c.name}: {c.scene!r}")
            self.assertTrue(c.tags, f"case {c.name} has no tags")
            for tag in c.tags:
                self.assertIn(tag, room_suite.VALID_TAGS, f"invalid tag {tag!r} on {c.name}")
            if c.menu is not None:
                self.assertIn(c.menu, room_suite.VALID_MENUS)
                self.assertIn("menu", c.tags)
            else:
                self.assertNotIn("menu", c.tags)

    def test_bench_env_generation_and_vita_syntax(self):
        title_env = room_suite.CASES_BY_NAME["title"].bench_env()
        self.assertEqual(title_env, {"RADICAL_GAME_BENCH_SCENE": "MainMenu"})

        stcr_env = room_suite.CASES_BY_NAME["res-stcr-dorm"].bench_env()
        self.assertEqual(
            stcr_env,
            {
                "RADICAL_GAME_BENCH_SCENE": "RES_Residential",
                "RADICAL_GAME_BENCH_ROOM": "KNCR_Dorm",
            },
        )

        opt_env = room_suite.CASES_BY_NAME["menu-options"].bench_env()
        self.assertEqual(
            opt_env,
            {
                "RADICAL_GAME_BENCH_SCENE": "ROT_Rotfront",
                "RADICAL_GAME_BENCH_ROOM": "Metro_Station",
                "RADICAL_GAME_BENCH_MENU": "options",
            },
        )

        # Every generated env pair must satisfy Radical tools/vita-console/run.py validation.
        for c in room_suite.CASES:
            for k, v in c.bench_env().items():
                pair = f"{k}={v}"
                self.assertRegex(
                    pair,
                    room_suite.VITA_ENV_RE,
                    f"case {c.name} generated Vita-incompatible env {pair!r}",
                )

    def test_select_cases_filtering_and_errors(self):
        menus = room_suite.select_cases(tags=["menu"])
        self.assertEqual(tuple(c.name for c in menus), EXPECTED_MENUS)

        bosses = room_suite.select_cases(tags=["boss"])
        self.assertEqual([c.name for c in bosses], ["med-mynah", "bos-falke"])

        subset = room_suite.select_cases(cases=["rot-metro,title", "menu-pause"])
        # Preserves curated suite order.
        self.assertEqual([c.name for c in subset], ["title", "rot-metro", "menu-pause"])

        intersected = room_suite.select_cases(cases=["rot-metro", "title"], tags=["heavy"])
        self.assertEqual([c.name for c in intersected], ["rot-metro"])

        with self.assertRaises(ValueError):
            room_suite.select_cases(cases=["does-not-exist"])
        with self.assertRaises(ValueError):
            room_suite.select_cases(tags=["not-a-tag"])

    def test_pc_removes_stale_screenshot_and_pose_before_launch(self):
        with (tempfile.TemporaryDirectory() as tmp, patch.object(room_suite, "_load_locate"),
              patch.object(room_suite, "_load_port") as load_port, redirect_stdout(io.StringIO())):
            folder = Path(tmp) / "res-music"
            folder.mkdir()
            stale = [folder / name for name in ("screenshot.png", "bodypose.txt", "bodies.txt",
                                                "shot-200-backbuffer.png")]
            for path in stale:
                path.touch()

            def run(*args, **kwargs):
                self.assertEqual(kwargs["work"], folder.resolve())
                self.assertFalse(any(path.exists() for path in stale))
                return 0

            port = load_port.return_value
            port.FMOD_EVENTS = None
            port.run.side_effect = run
            self.assertEqual(room_suite.main(["pc", "--cases", "res-music", "--out", tmp]), 0)
            port.run.assert_called_once()

    def test_pc_capture_hz_reaches_hidden_launch_and_metrics(self):
        port = room_suite._load_port()
        initial = "ffffffff,00000000,00000002,00000003"
        for hz in (None, 60):
            with (self.subTest(hz=hz), tempfile.TemporaryDirectory() as tmp,
                  patch.object(room_suite, "_load_locate"), patch.object(port, "verified_assembly"),
                  patch.object(port, "launch", return_value=0) as launch,
                  patch.dict("os.environ", RADICAL_FIXED_DT="90", RADICAL_INITIAL_RANDOM_STATE=initial,
                             RADICAL_AUDIO="device"),
                  redirect_stdout(io.StringIO())):
                args = ["pc", "--cases", "title", "--out", tmp, "--game", tmp]
                if hz is not None:
                    args.extend(["--capture-hz", str(hz)])
                self.assertEqual(room_suite.main(args), 0)
                env = launch.call_args.args[-1]
                self.assertEqual(env["RADICAL_FIXED_DT"], "1" if hz is None else str(hz))
                self.assertEqual(env["RADICAL_WINDOW"], "hidden")
                self.assertEqual(env["RADICAL_AUDIO"], "null")
                summary = json.loads((Path(tmp) / "summary.json").read_text(encoding="utf-8"))
                metrics = json.loads((Path(tmp) / "title/metrics.json").read_text(encoding="utf-8"))
                self.assertEqual(summary["capture_hz"], hz)
                self.assertEqual(summary["cases"]["title"]["capture_hz"], hz)
                self.assertEqual(metrics["capture_hz"], hz)
                self.assertEqual(env["RADICAL_INITIAL_RANDOM_STATE"], initial)
                self.assertEqual(metrics["initial_random_state"], initial)
                self.assertEqual(summary["cases"]["title"]["initial_random_state"], initial)

    def test_paired_trace_applies_only_setup_and_update(self):
        with (tempfile.TemporaryDirectory() as tmp, patch.object(room_suite, "_load_locate"),
              patch.object(room_suite, "_load_port") as load, redirect_stdout(io.StringIO())):
            trace = Path(tmp) / "reference" / "title" / "trace.jsonl"
            trace.parent.mkdir(parents=True)
            words = ["aaaaaaaa", "00000000", "33333333", "ffffffff"]
            rows = [{"phase": "setup", "frame": 0, "rng": words},
                    {"phase": "fixed", "frame": 1, "unscaled": -1},
                    {"phase": "update", "frame": 1, "unscaled": 0.6, "unscaledTime": 0.6},
                    {"phase": "end", "frame": 1, "rng": list(reversed(words))},
                    {"phase": "update", "frame": 2, "unscaled": 1.5, "unscaledTime": 2.1}]
            trace.write_text("\n".join(map(json.dumps, rows)), encoding="utf-8")
            port = load.return_value
            port.FMOD_EVENTS = None
            clock = b"1 0.6 0.6\n2 1.5 2.1\n"

            def run(*args, work, env, capture_hz):
                self.assertEqual(env["RADICAL_INITIAL_RANDOM_STATE"], ",".join(words))
                self.assertEqual(Path(env["RADICAL_UNSCALED_TRACE"]).read_bytes(), clock)
                (work / "shot-1-backbuffer.png").touch()
                return 0

            port.run.side_effect = run
            args = ["pc", "--cases", "title", "--out", tmp, "--capture-hz", "60",
                    "--unity-update-frame", "2", "--frames", "2", "--replay-traces", str(trace.parent.parent)]
            self.assertEqual(room_suite.main(args), 0)
            meta = json.loads((Path(tmp) / "title/metrics.json").read_text())
            self.assertEqual(meta["replay_trace_sha256"], hashlib.sha256(trace.read_bytes()).hexdigest())
            self.assertEqual(meta["unscaled_clock_sha256"], hashlib.sha256(clock).hexdigest())
            for bad in ([], rows[:-1], rows[1:], rows + [rows[-1]],
                        [dict(rows[0], rng=["00000000"] * 4), *rows[1:]],
                        [*rows[:-1], dict(rows[-1], unscaledTime=0.1)],
                        [*rows[:-1], dict(rows[-1], unscaled=float("nan"))]):
                trace.write_text("\n".join(map(json.dumps, bad)), encoding="utf-8")
                with self.assertRaises(ValueError):
                    room_suite.replay_inputs(trace, 2)
            port.run.assert_called_once()

    def test_unity_update_frame_maps_to_render_and_state_indices(self):
        with (tempfile.TemporaryDirectory() as tmp, patch.object(room_suite, "_load_locate"),
              patch.object(room_suite, "_load_port") as load, redirect_stdout(io.StringIO())):
            port = load.return_value
            port.FMOD_EVENTS = None

            def run(*args, work, env, capture_hz):
                self.assertEqual(capture_hz, 60)
                self.assertEqual(env["RADICAL_FIXED_DT_AFTER_UPDATE"], "1")
                self.assertEqual(env["RADICAL_STATE_HASH"], "1")
                self.assertEqual(env["RADICAL_STATE_HASH_DETAIL"], "0,199")
                self.assertEqual(env["RADICAL_RENDER_SHOT"], "199")
                (work / "shot-199-backbuffer.png").touch()
                return 0

            port.run.side_effect = run
            args = ["pc", "--cases", "title", "--out", tmp, "--capture-hz", "60",
                    "--unity-update-frame", "200", "--frames", "200"]
            self.assertEqual(room_suite.main(args), 0)
            summary = json.loads((Path(tmp) / "summary.json").read_text())
            for entry in (summary, summary["cases"]["title"]):
                self.assertEqual(entry["unity_update_frame"], 200)
                self.assertEqual(entry["shot_frame"], 199)

    def test_invalid_unity_update_frame_cannot_launch(self):
        with patch.object(room_suite, "_load_port") as load, redirect_stderr(io.StringIO()):
            args = ["pc", "--unity-update-frame"]
            self.assertEqual(room_suite.main(args + ["200"]), 2)
            for frame in ("1", "301"):
                self.assertEqual(room_suite.main(args + [frame, "--capture-hz", "60"]), 2)
            with self.assertRaises(SystemExit):
                room_suite.main(args + ["200", "--capture-hz", "60", "--shot-frame", "199"])
            load.assert_not_called()

    def test_invalid_pc_frame_limit_fails_before_room_setup(self):
        with patch.object(room_suite, "_load_port") as load, redirect_stderr(io.StringIO()):
            for frames in ("0", "2147483648"):
                self.assertEqual(room_suite.main(["pc", "--frames", frames]), 2)
            load.assert_not_called()

    def test_invalid_pc_capture_hz_fails_before_launch(self):
        port = room_suite._load_port()
        with patch.object(port, "launch") as launch, redirect_stderr(io.StringIO()):
            for hz in (0, 1, -2):
                self.assertEqual(room_suite.main(["pc", "--capture-hz", str(hz)]), 2)
            with self.assertRaises(SystemExit):
                room_suite.main(["pc", "--capture-hz", "60.5"])
            for hz in (0, 1, -2, 60.5, True, "60"):
                with self.assertRaises(ValueError):
                    port.run(None, None, 100, capture_hz=hz)
            launch.assert_not_called()

    def test_hidden_audio_for_port_and_room_suite(self):
        port = room_suite._load_port()
        wav = f"wav:{port.WORK.resolve() / 'mix.wav'}"
        with patch.object(port, "launch") as launch:
            port.run(None, None, 20, env={"RADICAL_AUDIO": "device"})
            self.assertEqual(launch.call_args.args[-1]["RADICAL_AUDIO"], "null")
            for spec in ("device", "", "other", "wav:relative.wav", f"wav:{port.WORK / '../out.wav'}",
                         f"wav:{port.WORK / 'events.json'}", wav):
                with self.subTest(spec=spec), patch.dict("os.environ", RADICAL_AUDIO=spec):
                    expected = wav if spec == wav else "null"
                    port.run(None, None, 20)
                    self.assertEqual(launch.call_args.args[-1]["RADICAL_AUDIO"], expected)
                    for capture in (True, False):
                        env = room_suite.build_pc_env(room_suite.CASES_BY_NAME["title"],
                                                      case_dir=port.WORK, shot_frame=10,
                                                      capture_from_update=capture)
                        self.assertEqual(env["RADICAL_AUDIO"], "null" if capture else expected)
            with patch.dict("os.environ", RADICAL_AUDIO=wav, RADICAL_WINDOW="hidden"):
                port.play(None, None, 20)
                env = launch.call_args.args[-1]
                self.assertEqual(env["RADICAL_AUDIO"], "device")
                self.assertEqual(env["RADICAL_WINDOW"], "normal")

    def test_hidden_audio_checks_resolved_capture_extension(self):
        port = room_suite._load_port()
        with tempfile.TemporaryDirectory() as tmp, patch.object(port, "WORK", Path(tmp)):
            target = Path(tmp) / "events.json"
            target.touch()
            alias = Path(tmp) / "capture.wav"
            try:
                alias.symlink_to(target)
            except OSError as exc:
                self.skipTest(str(exc))
            self.assertEqual(port.hidden_audio(f"wav:{alias}"), "null")

    def test_pc_env_and_vita_cmd_builders(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            case = room_suite.CASES_BY_NAME["menu-quickradio"]
            env = room_suite.build_pc_env(
                case,
                case_dir=tmp_path,
                shot_frame=260,
                base_env={
                    "PATH": "x",
                    "RADICAL_GAME_BENCH_ROOM": "Stale_Room",
                    "RADICAL_GAME_BENCH_MENU": "stale",
                },
            )
            self.assertEqual(env["RADICAL_WINDOW"], "hidden")
            self.assertEqual(env["RADICAL_FIXED_DISPLAY"], "960x544")
            self.assertEqual(env["RADICAL_RENDER_SHOT"], "260")
            self.assertEqual(env["RADICAL_RENDER_PROBE_DIR"], str(tmp_path.resolve()))
            self.assertEqual(env["RADICAL_GAME_BENCH_SCENE"], "ROT_Rotfront")
            self.assertEqual(env["RADICAL_GAME_BENCH_ROOM"], "Metro_Station")
            self.assertEqual(env["RADICAL_GAME_BENCH_MENU"], "quickradio")

            cmd = room_suite.build_vita_run_cmd(
                radical_root=tmp_path / "radical",
                host="192.0.2.2",
                vpk=tmp_path / "game.vpk",
                case_out=tmp_path / "out",
                case=case,
                frames=750,
                shot_frame=680,
                window=(300, 700),
                profile=1,
                deploy_mode="none",
            )
            self.assertIn("--host", cmd)
            self.assertIn("192.0.2.2", cmd)
            self.assertIn("--no-install", cmd)
            self.assertIn("--window", cmd)
            self.assertIn("300-700", cmd)
            self.assertIn("RADICAL_RENDER_SHOT=680", cmd)
            self.assertIn("RADICAL_PROFILE_WINDOW=300-700", cmd)
            self.assertIn("RADICAL_GAME_BENCH_MENU=quickradio", cmd)

            lock_cmd = room_suite.build_vita_lock_cmd(
                radical_root=tmp_path / "radical",
                holder="test: suite",
                wait_seconds=600,
                inner_cmd=["python", "-I", "room_suite.py"],
            )
            self.assertIn("vita-device", lock_cmd)
            self.assertIn("--wait", lock_cmd)
            self.assertIn("--", lock_cmd)


class VitaHeightFogTests(unittest.TestCase):
    def test_lower_deck_is_opt_in_and_targets_the_starting_room(self):
        extra = room_suite.VITA_FOG_CASES
        self.assertEqual(room_suite.select_cases(extra_cases=extra), list(room_suite.CASES))
        selected = room_suite.select_cases(["pen-maint,pen-lower"], extra_cases=extra)
        self.assertEqual([c.bench_env()["RADICAL_GAME_BENCH_ROOM"] for c in selected],
                         ["Maintenance", "Lower_Gallery"])
        aula, = room_suite.select_cases(["lov-aula"], extra_cases=extra)
        self.assertEqual(aula.bench_env()["RADICAL_GAME_BENCH_POS"], "-496,294,0")

    def test_cli_rejects_invalid_layers_and_pc_override(self):
        parser = room_suite.build_parser()
        for platform, layers in (("vita", "-1"), ("vita", "8"), ("vita", "1.5"), ("pc", "1")):
            with self.subTest(platform=platform, layers=layers), redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                parser.parse_args([platform, "--height-fog", layers])

    def test_vita_override_and_marker_checks(self):
        room = "I Debug    SIGNALIS_BENCH: activated room 'Cryogenics' (RoomComp=True)\n"
        marker = room + "I Debug    SIGNALIS_BENCH: height fog layers=7 active=1 split=0\n"
        inactive = marker.replace("active=1", "active=0")
        disabled = inactive.replace("layers=7", "layers=0").replace("split=0", "split=1")
        maint = marker.replace("Cryogenics", "Maintenance (Start)").replace("layers=7", "layers=3")
        lower = marker.replace("Cryogenics", "Lower Gallery").replace("layers=7", "layers=1")
        for case, layers, log, expected in (
            ("lov-aula", 3, maint.replace("Maintenance (Start)", "Aula"), 0),
            ("lov-aula", 3, inactive.replace("Cryogenics", "Aula").replace("layers=7", "layers=3"), 1),
            ("pen-maint", 3, maint, 0),
            ("pen-maint", 3, maint.replace("active=1", "active=0"), 1),
            ("pen-maint", 3, maint.replace("Maintenance (Start)", "Cryogenics"), 1),
            ("pen-lower", 1, lower, 0),
            ("pen-lower", 1, lower.replace("active=1", "active=0"), 1),
            ("pen-lower", 0, disabled.replace("Cryogenics", "Lower Gallery"), 0),
            ("pen-cryo", None, "", 0),
            ("pen-cryo", 0, disabled, 0),
            ("pen-cryo", 2, marker.replace("layers=7", "layers=2"), 0),
            ("pen-cryo", 7, marker, 0),
            ("rot-metro", 7, inactive, 0),
            ("pen-cryo", 7, "", 1),
            ("pen-cryo", 7, marker * 2, 1),
            ("pen-cryo", 7, marker.replace("Cryogenics", "Other"), 1),
            ("pen-cryo", 7, room + marker.replace("Cryogenics", "Other"), 1),
            ("rot-metro", 0, disabled.replace("active=0", "active=1"), 1),
            ("pen-cryo", 7, marker.replace("layers=7", "layers=1"), 1),
            ("pen-cryo", 7, inactive, 1),
            ("pen-cryo", 7, marker.replace("active=1", "active=2"), 1),
            ("pen-cryo", 0, disabled.replace("active=0", "active=1"), 1),
        ):
            with self.subTest(case=case, layers=layers, log=log), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                (root / case).mkdir()
                (root / case / "radical.log").write_text(log, encoding="utf-8")
                vpk = root / "game.vpk"
                vpk.touch()
                argv = ["vita", "--cases", case, "--out", tmp, "--vpk", str(vpk), "--host", "test"]
                if layers is not None:
                    argv.extend(["--height-fog", str(layers)])
                with (patch.object(room_suite, "_load_locate") as locate,
                      patch.object(room_suite, "_load_module_from_path"),
                      patch.object(room_suite, "_already_holding_vita_lock", return_value=True),
                      patch.object(room_suite.subprocess, "run") as run,
                      redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO())):
                    locate.return_value.radical.return_value = root
                    run.return_value.returncode = 0
                    self.assertEqual(room_suite.main(argv), expected)
                env = [s for s in run.call_args.args[0] if s.startswith("RADICAL_GAME_HEIGHT_FOG=")]
                metrics = json.loads((root / case / "metrics.json").read_text(encoding="utf-8"))
                if layers is None:
                    self.assertFalse(env)
                    self.assertFalse(any(k.startswith("height_fog") for k in metrics))
                    continue
                self.assertEqual(env, [f"RADICAL_GAME_HEIGHT_FOG={layers}"])
                self.assertEqual(metrics["height_fog_requested"], layers)
                self.assertEqual("height_fog_error" in metrics, bool(expected))
                if not expected:
                    self.assertEqual(metrics["height_fog_layers"], layers)
                    self.assertEqual(metrics["height_fog_active"], int("active=1" in log))
                    self.assertEqual(metrics["height_fog_split"], int("split=1" in log))


class LogAndProfileParserTests(unittest.TestCase):
    SAMPLE_LOG = """\
I host     radical_vita_game SGNL00001 (SIGNALIS)
W icalls   implementation matches no metadata method: UnityEngine.DebugLogHandler::Internal_LogException_Injected(System.Exception,System.IntPtr)
I Debug    SIGNALIS_BENCH: loading scene 'ROT_Rotfront'
I Debug    SIGNALIS_BENCH: activated room 'Metro Station' (RoomComp=True) at (1291.5,-1771.5,0.0)
I Debug    SIGNALIS_BENCH: opened menu 'quickradio'
E managed  exception in ObservationDialogue.Update [frame 25 Update]: System.NotSupportedException: __native
E managed  exception in ObservationDialogue.Update [frame 26 Update]: System.NotSupportedException: __native
I stats    frames 300-599: work p50 36.79 p99 42.09 max 43.33 ms
I stats    frames 300-599: per frame DrawMesh 0.0 (max 0), DrawMeshNow 0.0, device draws 288.7 (max 303), batches 3.2 of 6.3 draws
I time     frames 301-600: 26.8 fps real (frame 33.48-43.61 ms); FixedUpdate 50.0/s real
I render-probe PASS render: wrote ux0:data/radical-game/SGNL00001/shot-680-backbuffer.png (960x544)
I progress frame 749 end: active scene 'ROT_Rotfront', 1 loaded
I profile  end of run: 139031 ms since the profile started; 854 counters, by self time:
I profile      22980.8 ms self   30377.0 ms total      5313 calls   5717.5 us/call  render: scene_meshes
I profile       3944.4 ms self    3944.4 ms total      2497 calls   1579.7 us/call  render: cull_and_sort
I profile       1713.0 ms self    1713.0 ms total      1429 calls   1198.8 us/call  physics3d: step
I profile      10973.3 ms self   70143.5 ms total   1558374 calls  (814 more counters)
I host     display: 750 flips over 7279 vblanks; 6530 vblanks repeated a frame (3226.3 dropped frames a minute)
I host     RESULT exit 0
"""

    def test_parse_radical_log_full(self):
        parsed = room_suite.parse_radical_log(self.SAMPLE_LOG)
        self.assertEqual(parsed["active_scene"], "ROT_Rotfront")
        self.assertEqual(parsed["bench_room"], "Metro Station")
        self.assertEqual(parsed["bench_menu"], "quickradio")
        self.assertEqual(parsed["exit_code"], 0)
        self.assertAlmostEqual(parsed["fps"], 26.8, places=1)
        self.assertAlmostEqual(parsed["draw_calls_avg"], 288.7, places=1)
        self.assertEqual(parsed["draw_calls_max"], 303)
        # Duplicate per-frame exceptions count as 2 total, 1 unique; warning line must NOT count.
        self.assertEqual(parsed["exception_count"], 2)
        self.assertEqual(len(parsed["unique_exceptions"]), 1)
        self.assertEqual(len(parsed["render_shots"]), 1)
        self.assertEqual(parsed["render_shots"][0]["width"], 960)
        self.assertEqual(parsed["render_shots"][0]["height"], 544)
        self.assertEqual(len(parsed["top_profile_scopes"]), 3)
        self.assertEqual(parsed["top_profile_scopes"][0]["name"], "render: scene_meshes")
        self.assertAlmostEqual(parsed["top_profile_scopes"][0]["self_ms"], 22980.8, places=1)

    def test_parse_compact_frame_time_and_profile_summary(self):
        compact_log = "\n".join([
            "FRAME_TIME frame=10 ms=30.0",
            "FRAME_TIME frame=11 ms=35.0",
            "FRAME_TIME frame=12 ms=40.0",
            "PROFILE_SUMMARY render:meshes=14.2ms physics:step=5.1ms",
            "RESULT exit 0",
        ])
        parsed = room_suite.parse_radical_log(compact_log)
        self.assertAlmostEqual(parsed["avg_frame_ms"], 35.0, places=2)
        self.assertAlmostEqual(parsed["fps"], 1000.0 / 35.0, places=1)
        self.assertEqual(parsed["top_profile_scopes"][0]["name"], "render:meshes")
        self.assertAlmostEqual(parsed["top_profile_scopes"][0]["self_ms"], 14.2, places=1)

    def test_parse_run_directory_combines_tsv_and_log(self):
        with tempfile.TemporaryDirectory() as tmp:
            run_dir = Path(tmp)
            (run_dir / "radical.log").write_text(self.SAMPLE_LOG, encoding="utf-8")

            # Build realistic frames.tsv over frames 300..319, with frame 310 as a tooling shot frame.
            header = (
                "frame\twork_ms\tframe_ms\texcluded_ms\tdevice_draws\tgpu_wait_ms\t"
                "host_ms\tdisp_missed\tc_heap_used_mib\tcdram_used_mib\tgc_heap_mib\n"
            )
            rows = []
            for f in range(300, 320):
                is_shot = f == 310
                work = 32.0 + (f - 300) * 0.5
                fms = work + 0.3
                excl = 45.0 if is_shot else 0.0
                draws = 280 + (f % 5)
                gwait = 0.25 if not is_shot else 0.50
                missed = 9 if is_shot else 1
                rows.append(
                    f"{f}\t{work:.2f}\t{fms:.2f}\t{excl:.2f}\t{draws}\t{gwait:.2f}\t"
                    f"0.03\t{missed}\t110.5\t24.9\t72.1\n"
                )
            (run_dir / "frames.tsv").write_text(header + "".join(rows), encoding="utf-8")

            (run_dir / "profile.tsv").write_text(
                "name\tcalls\ttotal_ms\tself_ms\n"
                "physics3d: step\t100\t120.0\t120.0\n"
                "render: scene_meshes\t200\t540.0\t480.0\n"
                "anim: animators\t50\t80.0\t75.0\n",
                encoding="utf-8",
            )
            (run_dir / "timings.json").write_text(
                json.dumps({"run_id": "test-run-1", "metrics": {"phases": {"wall_s": 42.5}}}),
                encoding="utf-8",
            )

            parsed = room_suite.parse_run_directory(run_dir, window=(300, 319))
            self.assertEqual(parsed["frame_count"], 20)
            self.assertEqual(parsed["frames_range"], "300-319")
            # Mean frame_ms is mean(32.3..41.8) = 37.05 -> ~26.99 fps
            self.assertAlmostEqual(parsed["avg_frame_ms"], 37.05, places=2)
            self.assertAlmostEqual(parsed["fps"], 1000.0 / 37.05, places=1)
            self.assertGreaterEqual(parsed["p99_frame_ms"], parsed["p95_frame_ms"])
            self.assertGreaterEqual(parsed["p95_frame_ms"], parsed["p50_frame_ms"])
            # Tooling frames 310, 311, 312, 313 excluded -> 16 frames * 1 missed = 16 dropped
            self.assertEqual(parsed["dropped_frames"], 16)
            self.assertEqual(parsed["dropped_source"], "display")
            self.assertAlmostEqual(parsed["draw_calls_avg"], 282.0, places=1)
            self.assertEqual(parsed["draw_calls_max"], 284)
            self.assertGreater(parsed["gpu_wait_avg_ms"], 0.2)
            self.assertEqual(parsed["run_id"], "test-run-1")
            # profile.tsv overrides log scopes and sorts by self_ms descending
            self.assertEqual(parsed["top_profile_scopes"][0]["name"], "render: scene_meshes")
            self.assertEqual(parsed["top_profile_scopes"][1]["name"], "physics3d: step")

    def test_window_profile_excludes_stalls_and_preserves_whole_run(self):
        with tempfile.TemporaryDirectory() as tmp:
            run = Path(tmp)
            (run / "frames.tsv").write_text("frame\twork_ms\n10\t40\n11\t150\n12\t42\n")
            columns = "name\tcalls\ttotal_ms\tself_ms\n"
            (run / "profile.tsv").write_text(columns + "load\t1\t1000\t1000\n")
            path = run / "profile-window.tsv"
            path.write_text(
                "# frames 10-12: 2 frames, 82.000 ms of work; 1 frames left out as load stalls\n"
                + columns + "mesh\t5\t23.0\t12.5\nskin\t3\t7.0\t7.0\n"
            )
            metrics = room_suite.parse_run_directory(run, window=(10, 12), top_n=1)
            self.assertEqual(metrics["top_profile_scopes"][0]["name"], "load")
            window = metrics["profile_window"]
            self.assertEqual(window["frame_count"], 2)
            self.assertEqual(window["excluded"], 1)
            self.assertEqual(len(window["scopes"]), 1)
            self.assertEqual(window["scopes"][0]["self_ms_per_frame"], 6.25)
            self.assertNotIn("profile_window", room_suite.parse_run_directory(run, window=(10, 11)))
            for count, excluded in [(0, 3), (2, 0)]:
                path.write_text(
                    f"# frames 10-12: {count} frames, 0.000 ms of work; {excluded} frames left out as load stalls\n"
                    + columns + "mesh\t2\t20\t15\n"
                )
                self.assertNotIn("profile_window", room_suite.parse_run_directory(run, window=(10, 12)))

    def test_profile_window_ranks_before_rounding(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "profile-window.tsv"
            path.write_text(
                "# frames 10-11: 2 frames, 20.000 ms of work; 0 frames left out as load stalls\n"
                "name\tcalls\ttotal_ms\tself_ms\n"
                "alpha\t2\t8.000\t0.003\n"
                "beta\t9007199254740993\t4.001\t0.004\n"
            )
            scope = room_suite.parse_profile_window(path, "10-11", 1)["scopes"][0]
            self.assertEqual(scope, {"name": "beta", "calls": 9007199254740993,
                                     "total_ms": 4.001, "self_ms": 0.004, "self_ms_per_frame": 0.002})

    def test_invalid_profile_window_preserves_whole_run_fallback(self):
        with tempfile.TemporaryDirectory() as tmp:
            run = Path(tmp)
            (run / "frames.tsv").write_text("frame\twork_ms\n10\t40\n11\t42\n")
            columns = "name\tcalls\ttotal_ms\tself_ms\n"
            valid = "mesh\t5\t23.000\t12.500\n"
            (run / "profile.tsv").write_text(columns + valid + "truncated\t1\n")
            header = "# frames 10-11: 2 frames, 82.000 ms of work; 0 frames left out as load stalls\n"
            for invalid in (
                header.replace("82.000", "8..2") + columns + valid,
                header + "name\tcalls\ttotal_ms\nmesh\t5\t23.000\n",
                *(header + columns + valid + row for row in (
                    "skin\t2\t3", "skin\t1\t3\t", "skin\t1.5\t3\t1", "skin\t-1\t3\t1",
                    "skin\t1\tnan\t1", "skin\t1\tinf\t1", "skin\t1\t3\t-1", "skin\t1\t1\t2",
                    "skin\t18446744073709551616\t3\t1",
                )),
            ):
                with self.subTest(invalid=invalid):
                    (run / "profile-window.tsv").write_text(invalid)
                    result = room_suite.parse_run_directory(run, window=(10, 11))
                    self.assertNotIn("profile_window", result)
                    self.assertEqual(result["top_profile_scopes"][0]["name"], "mesh")

    def test_window_profile_requires_contiguous_frame_coverage(self):
        with tempfile.TemporaryDirectory() as tmp:
            run = Path(tmp)
            (run / "profile-window.tsv").write_text(
                "# frames 10-13: 4 frames, 40.000 ms of work; 0 frames left out as load stalls\n"
                "name\tcalls\ttotal_ms\tself_ms\nmesh\t4\t23.000\t12.500\n"
            )
            for middle in ("11\t10\n", "11\t10\n11\t10\n", "12\t10\n11\t10\n",
                           "11\t10\n12\tnan\n", "11\t10\n12\n"):
                with self.subTest(middle=middle):
                    (run / "frames.tsv").write_text("frame\twork_ms\n10\t10\n" + middle + "13\t10\n")
                    result = room_suite.parse_run_directory(run, window=(10, 13))
                    self.assertFalse(result["window_complete"])
                    self.assertNotIn("profile_window", result)

    def test_invalid_frame_columns_do_not_report_complete_window(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "frames.tsv"
            for header in ("work_ms\thost_ms", "frame\thost_ms", "frame\tframe\twork_ms"):
                with self.subTest(header=header):
                    path.write_text(header + "\n" + "\t".join("10" for _ in header.split("\t")) + "\n")
                    metrics = room_suite.parse_frames_metrics(path, window=(10, 10))
                    self.assertFalse(metrics["window_complete"])
                    self.assertEqual(metrics["frame_count"], 0)


class CompareSubcommandTests(unittest.TestCase):
    @staticmethod
    def _save_solid_png(path: Path, size: tuple[int, int], rgb: tuple[int, int, int]) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        Image.new("RGB", size, rgb).save(path)

    def test_compare_two_way_identical_shifted_and_black(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            pc_dir = root / "pc"
            vita_dir = root / "vita"
            report_dir = root / "report-2way"

            # 1. Identical pair (title)
            self._save_solid_png(pc_dir / "title" / "screenshot.png", (960, 544), (40, 80, 120))
            self._save_solid_png(vita_dir / "title" / "screenshot.png", (960, 544), (40, 80, 120))

            # 2. Brightness/RGB-shifted pair with non-matching input size (pen-cryo)
            self._save_solid_png(pc_dir / "pen-cryo" / "screenshot.png", (640, 360), (100, 100, 100))
            self._save_solid_png(vita_dir / "pen-cryo" / "screenshot.png", (960, 544), (110, 120, 130))

            # 3. Black frame on Vita (rot-metro)
            self._save_solid_png(pc_dir / "rot-metro" / "screenshot.png", (960, 544), (60, 50, 70))
            self._save_solid_png(vita_dir / "rot-metro" / "screenshot.png", (960, 544), (1, 1, 1))

            # Minimal summary.json metrics to verify FPS/perf columns populate in report.md
            (pc_dir / "summary.json").write_text(
                json.dumps({
                    "platform": "pc",
                    "cases": {
                        "title": {"fps": 60.0},
                        "pen-cryo": {"fps": 60.0},
                        "rot-metro": {"fps": 59.8},
                    },
                }),
                encoding="utf-8",
            )
            (vita_dir / "summary.json").write_text(
                json.dumps({
                    "platform": "vita",
                    "cases": {
                        "title": {"fps": 59.5, "p95_frame_ms": 17.2, "p99_frame_ms": 18.0, "dropped_frames": 0, "draw_calls_avg": 45},
                        "pen-cryo": {"fps": 42.1, "p95_frame_ms": 26.0, "p99_frame_ms": 28.5, "dropped_frames": 12, "draw_calls_avg": 190},
                        "rot-metro": {"fps": 27.4, "p95_frame_ms": 40.5, "p99_frame_ms": 43.1, "dropped_frames": 300, "draw_calls_avg": 288},
                    },
                }),
                encoding="utf-8",
            )

            with redirect_stdout(io.StringIO()):
                rc = room_suite.main([
                    "compare",
                    "--pc", str(pc_dir),
                    "--vita", str(vita_dir),
                    "--unity", str(root / "nonexistent-unity"),
                    "--out", str(report_dir),
                ])
            self.assertEqual(rc, 0)

            report_md = (report_dir / "report.md").read_text(encoding="utf-8")
            compare_data = json.loads((report_dir / "compare.json").read_text(encoding="utf-8"))
            sheet_path = report_dir / "contact_sheet.png"
            self.assertTrue(sheet_path.is_file())
            self.assertFalse(compare_data["has_unity"])

            by_case = {c["case"]: c for c in compare_data["cases"]}
            self.assertEqual(set(by_case), {"title", "pen-cryo", "rot-metro"})

            # Identical check
            self.assertTrue(by_case["title"]["pc_vs_vita"]["identical"])
            self.assertEqual(by_case["title"]["pc_vs_vita"]["mae"], 0.0)
            self.assertIsNone(by_case["title"]["pc_vs_vita"]["psnr_db"])
            self.assertEqual(by_case["title"]["flags"], [])

            # Brightness shift check: |10, 20, 30| -> MAE = 20.0
            self.assertAlmostEqual(by_case["pen-cryo"]["pc_vs_vita"]["mae"], 20.0, places=2)
            self.assertAlmostEqual(by_case["pen-cryo"]["pc_vs_vita"]["delta_rgb"][0], 10.0, places=1)
            self.assertAlmostEqual(by_case["pen-cryo"]["pc_vs_vita"]["delta_rgb"][1], 20.0, places=1)
            self.assertAlmostEqual(by_case["pen-cryo"]["pc_vs_vita"]["delta_rgb"][2], 30.0, places=1)
            self.assertIsNotNone(by_case["pen-cryo"]["pc_vs_vita"]["psnr_db"])

            # Black-frame detection check
            self.assertTrue(by_case["rot-metro"]["vita_image"]["is_black"])
            self.assertIn("BLACK(VITA)", by_case["rot-metro"]["flags"])
            self.assertIn("BLACK(VITA)", report_md)
            self.assertIn("2-way (PC vs Vita)", report_md)
            self.assertNotIn("Unity-PC MAE/PSNR", report_md)

            with Image.open(sheet_path) as sheet:
                self.assertEqual(sheet.mode, "RGB")
                # 3 columns * 480 + 4 * 10px padding = 1480 px wide
                self.assertEqual(sheet.size[0], 3 * 480 + 4 * 10)

    def test_compare_three_way_with_unity(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            pc_dir = root / "pc"
            vita_dir = root / "vita"
            unity_dir = root / "unity"
            report_dir = root / "report-3way"

            self._save_solid_png(pc_dir / "menu-options" / "screenshot.png", (960, 544), (50, 60, 70))
            self._save_solid_png(vita_dir / "menu-options" / "screenshot.png", (960, 544), (54, 64, 74))
            self._save_solid_png(unity_dir / "menu-options.png", (1280, 720), (50, 60, 70))

            payload = room_suite.run_compare(
                pc_dir=pc_dir,
                vita_dir=vita_dir,
                unity_dir=unity_dir,
                out_dir=report_dir,
                cases=room_suite.select_cases(cases=["menu-options"]),
            )
            self.assertTrue(payload["has_unity"])
            entry = payload["cases"][0]
            self.assertTrue(entry["unity_vs_pc"]["identical"])
            self.assertAlmostEqual(entry["unity_vs_vita"]["mae"], 4.0, places=2)

            report_md = (report_dir / "report.md").read_text(encoding="utf-8")
            self.assertIn("3-way (PC vs Vita vs Unity)", report_md)
            self.assertIn("Unity-PC MAE/PSNR", report_md)
            self.assertIn("Unity-Vita MAE/PSNR", report_md)

            with Image.open(report_dir / "contact_sheet.png") as sheet:
                # 4 columns * 480 + 5 * 10px padding = 1970 px wide
                self.assertEqual(sheet.size[0], 4 * 480 + 5 * 10)

    def test_list_cli_stdout_and_json(self):
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = room_suite.main(["list", "--tag", "menu"])
        self.assertEqual(rc, 0)
        text = buf.getvalue()
        for name in EXPECTED_MENUS:
            self.assertIn(name, text)

        buf_json = io.StringIO()
        with redirect_stdout(buf_json):
            rc = room_suite.main(["list", "--json"])
        self.assertEqual(rc, 0)
        items = json.loads(buf_json.getvalue())
        self.assertEqual(len(items), 17)


if __name__ == "__main__":
    unittest.main()
