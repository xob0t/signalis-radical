"""Opt-in differential check against the installed Studio DLL and the current managed port."""
import ctypes as c
import io
import json
import os
import re
import struct
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import fmod_reference


HERE = Path(__file__).resolve().parent


def differences(native, managed):
    issues = []
    for key in sorted(native.keys() | managed.keys()):
        if key not in managed or key not in native:
            issues.append(f"{key}: " + ("missing managed event" if key not in managed else "extra managed event"))
            continue
        expected, actual = native[key], managed[key]
        for field in sorted(expected.keys() | actual.keys()):
            left, right = expected.get(field), actual.get(field)
            if type(left) is type(right) and left == right and field in expected and field in actual:
                continue
            issues.append(f"{key} {expected['path']} {field}: native {left!r}, managed {right!r}")
    return issues


def compile_probe(scratch, extra_sources=(), main="FmodLiveProbe"):
    import test_fmod_export as smoke

    compiler = os.environ.get("RADICAL_CSC") or smoke._find_csc()
    if not compiler:
        raise RuntimeError("Set RADICAL_CSC to a .NET Framework C# compiler")
    core = smoke.locate.radical(exe=False) / "tools/fmod/compat"
    stubs = smoke.UNITY_STUBS_CS
    for method, args in (("Play()", "this"), ("PlayScheduled(double time)", "this, time")):
        signature = method + " { isPlaying = true;"
        if stubs.count(signature) != 1:
            raise ValueError(f"Unity stub changed: {method}")
        stubs = stubs.replace(signature, signature + f" FmodSchedule.Record({args});")
    end = "SetScheduledEndTime(double time) { }"
    if stubs.count(end) != 1:
        raise ValueError("Unity scheduled end stub changed")
    stubs = stubs.replace(end, "SetScheduledEndTime(double time) { FmodSchedule.RecordEnd(this, time); }")
    (scratch / "Unity.cs").write_text(stubs, encoding="utf-8")

    # Redirect only the target query and mixer sinks unavailable in a standalone CLR.
    runtime = (core / "FmodRuntime.cs").read_text(encoding="utf-8")
    internal = r"\[MethodImpl\(MethodImplOptions.InternalCall\)\]\s+public static extern "
    runtime, count = re.subn(internal + r"string Target\(\);", 'public static string Target() { return "vita"; }', runtime)
    if count != 1 or runtime.count("new System.Random();") != 1:
        raise ValueError("Review the FMOD target and deterministic RNG setup")
    runtime = runtime.replace("new System.Random();", "new System.Random(173);")
    runtime = re.sub(internal + r"void (AddBus\w+\([^;]*?\));", r"public static void \1 {}", runtime)
    (scratch / "Runtime.cs").write_text(runtime, encoding="utf-8")

    sources = [core / f"Fmod{name}.cs" for name in ("Config", "Instance", "Json", "Native")]
    sources += [smoke.COMPAT_DIR / f"{name}.cs" for name in
                ("VitaRuntime", "VitaControls", "VitaTrophies", "FmodUnityBridge", "SignalisFmodSetup")]
    env = {k: v for k, v in os.environ.items() if not k.startswith(("SIGNALIS_FMOD_", "RADICAL_GAME_", "RADICAL_AUDIO"))}
    options = dict(cwd=scratch, env=env, timeout=60, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    exe = scratch / "Compare.exe"
    build = subprocess.run([compiler, "-nologo", "-langversion:5", "-unsafe+", "-warnaserror+",
                            "-r:System.Web.Extensions.dll", f"-main:{main}", f"-out:{exe}", "Unity.cs", "Runtime.cs", *sources,
                            HERE / "fmod_live_probe.cs", HERE / "fmod_schedule_probe.cs", *extra_sources], **options)
    if build.returncode:
        raise RuntimeError(build.stdout)
    return exe, options


def managed_probe(events, scratch):
    exe, options = compile_probe(scratch)
    output = scratch / "descriptions.json"
    run = subprocess.run([exe, events, output], **options)
    if not output.exists():
        raise RuntimeError(f"Managed description sweep failed: {run.stdout}")
    rows = json.loads(output.read_bytes())
    managed = {row.pop("guid"): row for row in rows}
    if len(managed) != len(rows):
        raise ValueError("Duplicate managed GUID")
    sweeps = [subprocess.run([exe, events, flag], **options) for flag in ("--defaults", "--radio")]
    return managed, [run, *sweeps]


class ComparatorTests(unittest.TestCase):
    def test_missing_extra_and_renamed_events(self):
        native = {"aaaaaaaa": {"path": "A"}, "bbbbbbbb": {"path": "B"}}
        managed = {"cccccccc": {"path": "C"}, "bbbbbbbb": {"path": "renamed"}}
        self.assertEqual(differences(native, managed), [
            "aaaaaaaa: missing managed event",
            "bbbbbbbb B path: native 'B', managed 'renamed'",
            "cccccccc: extra managed event",
        ])

    def test_every_field_is_strict(self):
        event = {"path": "A", "IsStream": True, "lengthMs": 5, "IsOneshot": False}
        self.assertEqual(differences({"a": event}, {"a": dict(event)}), [])
        for field, value in [("IsStream", False), ("IsStream", 1), ("lengthMs", 4), ("IsOneshot", True)]:
            changed = dict(event, **{field: value})
            for a, b in ((event, changed), (changed, event)):
                self.assertEqual(differences({"a": a}, {"a": b}),
                                 [f"a A {field}: native {a[field]!r}, managed {b[field]!r}"])

    def test_metadata_reader_stops_at_sound_header(self):
        class GuardedFile(io.BytesIO):
            def read(self, n=-1):
                if n < 0 or self.tell() + n > 48:
                    raise AssertionError("Read beyond the metadata boundary")
                return super().read(n)

        header = struct.pack("<4sI4s4sI8x4sI4s", b"RIFF", 44, b"FEV ", b"FMT ", 8, b"LIST", 4, b"PROJ")
        prefix = header + struct.pack("<4sI", b"SND ", 4)
        stream = GuardedFile(prefix + bytes(4))
        self.assertEqual(fmod_reference.metadata_prefix(stream, 48, 52), prefix)
        for offset, changed in [(0, b"JUNK"), (32, struct.pack("<I", 65536)), (40, b"JUNK")]:
            bad = GuardedFile(stream.getvalue())
            bad.seek(offset)
            bad.write(changed)
            with self.assertRaises(ValueError):
                fmod_reference.metadata_prefix(bad, 48, 52)

    def test_callback_blocks_reads_inside_the_sound_chunk(self):
        path = mock.Mock(stem="Test")
        with mock.patch.dict(fmod_reference.BANKS, {"Test": (4, 9)}), \
                mock.patch.object(fmod_reference, "metadata_prefix", return_value=b"data"):
            path.open.return_value = io.BytesIO()
            bank = fmod_reference.MetadataBank(path)
        count, destination = c.pointer(fmod_reference.UInt()), c.create_string_buffer(b"xxxx")
        bank.seek(1, 2, None)
        self.assertEqual(bank.read(1, destination, 4, count, None), 16)
        self.assertEqual((count[0], destination.value, bank.blocked_sample_requests), (2, b"taxx", 0))
        self.assertEqual(bank.read(1, destination, 4, count, None), 16)
        self.assertEqual((count[0], destination.value, bank.blocked_sample_requests), (0, b"taxx", 1))


class LiveFmodTests(unittest.TestCase):
    def inputs(self):
        import test_fmod_export as smoke

        if os.name != "nt":
            self.fail("The installed FMOD comparison requires 64-bit Windows")
        events = Path(os.environ.get("SIGNALIS_FMOD_EVENTS", smoke.WORK / "fmod/events.json")).resolve()
        if not events.is_file():
            self.fail("Missing events.json. Export current metadata or set SIGNALIS_FMOD_EVENTS")
        smoke.WORK.mkdir(exist_ok=True)
        return events, smoke.WORK, smoke.locate.default_game() / "SIGNALIS_Data"

    def trace(self, mode):
        events, work, data = self.inputs()
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            exe, options = compile_probe(Path(tmp))
            output = Path(tmp) / "trace.json"
            run = subprocess.run([exe, events, mode, output], **options)
            self.assertEqual(run.returncode, 0, run.stdout)
            return data, json.loads(output.read_bytes())

    @unittest.skipUnless(os.environ.get("SIGNALIS_FMOD_LIVE") == "1", "set SIGNALIS_FMOD_LIVE=1 for the installed FMOD comparison")
    def test_installed_descriptions_and_schedule(self):
        events, work, data = self.inputs()
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            managed, runs = managed_probe(events, Path(tmp))
        native = fmod_reference.descriptions(data)
        self.assertEqual(len(native), 505)
        self.assertEqual(sum(len(row["parameters"]) for row in native.values()), 169)
        issues = differences(native, managed)
        for run in runs:
            if run.returncode:
                issues.append("Managed scheduling failed: " + run.stdout)
        if issues:
            self.fail("Check for a stale events.json and matching RADICAL_ROOT.\n" + "\n".join(issues))
        print("505 native descriptions and 169 parameter slots agree")
        for run in runs:
            print(run.stdout.strip())

    @unittest.skipUnless(os.environ.get("SIGNALIS_FMOD_LIVE") == "1", "set SIGNALIS_FMOD_LIVE=1 for the installed FMOD comparison")
    def test_installed_instances(self):
        data, managed = self.trace("--instances")
        native = fmod_reference.instances(data)
        self.assertEqual(native.keys(), managed.keys())
        self.assertEqual(len(native), 506)  # 505 unstarted events plus system parameters
        for guid, row in native.items():
            self.assertEqual(row.keys(), managed[guid].keys(), guid)
            for key, value in row.items():
                self.assertEqual(value, managed[guid][key], f"{guid} {key}")
        print("505 stopped events, 169 event slots and 14 globals agree before updates")

    @unittest.skipUnless(os.environ.get("SIGNALIS_FMOD_UPDATE") == "1", "set SIGNALIS_FMOD_UPDATE=1 for the unstarted update test")
    def test_installed_parameter_updates(self):
        data, managed = self.trace("--updates")
        native = fmod_reference.parameter_updates(data)
        for before, after in zip(native[1::2], native[2::2]):
            self.assertNotEqual(before, after)
        self.assertEqual(native, managed)
        print("Unstarted local and global user and final values agree across three Studio updates")
