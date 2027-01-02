"""Opt-in comparison of Studio's silent timeline decisions with the Vita scheduler."""
import ctypes as c
import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

import fmod_reference as ref
import test_fmod_live as live


# Both clocks advance 800 samples per tick at 48 kHz. Trigger on the returned
# timeline position instead of counting from Start (Studio has startup latency).
FRAMES = 800
TICK_MS = 17  # One 60 Hz tick, rounded up.


def scenarios():
    for path, edge, destination, window in (
        ("event:/Cutscenes/MEM/MEM_Repair", 90000, 49000, "full"),
        ("event:/Cutscenes/ROT/ROT_Vineta_Intro", 20800, 7000, "full"),
        ("event:/Cutscenes/EXC/EXC_Gestade_Music", 180000, 0, "edge"),
    ):
        # Stay clear of the ambiguous tick around -450 ms. EXC can land
        # directly on its stop region there rather than visiting zero first.
        for lead in (750, 500, 400, 250):
            yield path, edge - lead, 0, window
        if window == "full":
            yield path, destination + 250, 1, window


def native_probe(data, cases):
    """No audio device, samples, or decoded output. Only inspect transport."""
    with ref.session(data, dsp_frames=FRAMES) as (dll, studio, _):
        core = ref.Ptr(ref.get(dll, "System_GetCoreSystem", studio, kind=ref.Ptr))
        output, group = ref.Int(), ref.Ptr()
        if dll.FMOD_System_GetOutput(core, c.byref(output)) or output.value != 4:
            raise RuntimeError("Expected NOSOUND_NRT output")
        if dll.FMOD_System_GetMasterChannelGroup(core, c.byref(group)):
            raise RuntimeError("No master channel group")

        def clock():
            now = c.c_uint64()
            if dll.FMOD_ChannelGroup_GetDSPClock(group, c.byref(now), None):
                raise RuntimeError("Cannot read the DSP clock")
            return now.value

        def observe(path, target, prior_wraps, window):
            desc = ref.Ptr(ref.get(dll, "System_GetEvent", studio, path.encode(), kind=ref.Ptr))
            instance = ref.Ptr(ref.get(dll, "EventDescription_CreateInstance", desc, kind=ref.Ptr))
            ref.call(dll, "EventInstance_Start", instance)
            start = clock()
            release, position, wraps = None, 0, []
            for tick in range(1, 185 * 60 + 1):
                ref.call(dll, "System_Update", studio)
                if clock() - start != tick * FRAMES:
                    raise RuntimeError("Studio DSP clock did not advance by one tick")
                real = ref.Int()
                if dll.FMOD_System_GetChannelsPlaying(core, None, c.byref(real)) or real.value:
                    raise RuntimeError("Expected zero real audio channels")
                if ref.get(dll, "EventDescription_GetSampleLoadingState", desc) == 4:
                    raise RuntimeError(f"{path} reported a sample error, cannot compare transport")
                state = ref.get(dll, "EventInstance_GetPlaybackState", instance)
                if state == 2:  # STOPPED resets the position. Never count that as a loop.
                    if window != "full" or release is None:
                        raise RuntimeError(f"{path} stopped before observation completed")
                    break
                previous = position
                position = ref.get(dll, "EventInstance_GetTimelinePosition", instance)
                if previous - position > 5000:  # Exclude smaller crossfade corrections.
                    wraps.append([previous, position])
                if release is None and len(wraps) == prior_wraps and position >= target:
                    if state != 0:  # PLAYING
                        raise RuntimeError(f"{path} was not playing at release")
                    release, stop_tick = position, tick
                    ref.call(dll, "EventInstance_Stop", instance, 0)  # ALLOWFADEOUT
                if window == "edge" and release is not None and tick - stop_tick == 60:
                    # EXC's final stop depends on unavailable stream data.
                    break
            else:
                raise RuntimeError(f"{path} did not complete observation for release {target}")
            ref.call(dll, "EventInstance_Stop", instance, 1)
            ref.call(dll, "EventInstance_Release", instance)
            ref.call(dll, "System_Update", studio)
            length = ref.get(dll, "EventDescription_GetLength", desc)
            return dict(release=release, wraps=wraps, position=position, length=length)

        return [observe(*case) for case in cases]


class TransportTests(unittest.TestCase):
    @unittest.skipUnless(os.environ.get("SIGNALIS_FMOD_TRANSPORT") == "1",
                         "set SIGNALIS_FMOD_TRANSPORT=1 for the installed FMOD transport test")
    def test_release_branches(self):
        import test_fmod_export as smoke

        if os.name != "nt":
            self.fail("The installed FMOD comparison requires 64-bit Windows")
        events = Path(os.environ.get("SIGNALIS_FMOD_EVENTS", smoke.WORK / "fmod/events.json")).resolve()
        if not events.is_file():
            self.fail("Missing events.json. Export current metadata or set SIGNALIS_FMOD_EVENTS")
        cases = list(scenarios())
        smoke.WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=smoke.WORK) as tmp:
            exe, options = live.compile_probe(Path(tmp), [live.HERE / "fmod_transport_probe.cs"], "FmodTransportProbe")
            args = [str(field) for case in cases for field in case]
            run = subprocess.run([exe, events, *args], **options)
            self.assertEqual(run.returncode, 0, run.stdout)
            managed = json.loads(run.stdout)
        native = native_probe(smoke.locate.default_game() / "SIGNALIS_Data", cases)
        self.assertEqual(len(managed), len(cases))
        self.assertEqual(len(native), len(cases))
        for case, reference, actual in zip(cases, native, managed):
            path, target, _, window = case
            with self.subTest(path=path, release_ms=target):
                for result in (reference, actual):
                    self.assertLessEqual(target, result["release"])
                    self.assertLessEqual(result["release"], target + TICK_MS)
                self.assertEqual(len(reference["wraps"]), len(actual["wraps"]),
                                 f"Studio {reference}, managed {actual}")
                for expected, observed in zip(reference["wraps"], actual["wraps"]):
                    for before, after in zip(expected, observed):
                        self.assertAlmostEqual(before, after, delta=TICK_MS)
                if window == "edge":
                    # A committed EXC loop also has a stop-only branch to 150 s.
                    self.assertAlmostEqual(reference["position"], actual["position"], delta=TICK_MS)
                else:
                    # The silent stream can run beyond its authored length, but
                    # neither transport should truncate the tail after release.
                    for result in (reference, actual):
                        self.assertGreaterEqual(result["position"], reference["length"] - TICK_MS)
