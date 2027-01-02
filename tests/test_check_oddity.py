"""Synthetic metadata and trace rows for the opt-in King in Yellow check."""
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_oddity as oddity
from playtest_suite import validate_input_script


class OddityTests(unittest.TestCase):
    def setUp(self):
        self.frames = [{"frame": str(f)} for f in range(2800, 8200)]
        self.events = (
            "I Debug SIGNALIS_FMOD_EV f=2501 start event:/UI/Dialogue/Good vol=1\n"
            f"I Debug SIGNALIS_FMOD_EV f=2800 start {oddity.CUE} vol=1\n"
            "I host RESULT exit 0\n"
        )
        self.clips = {"scene.bank#1", "scene.bank#2", "scene.bank#3"}
        self.positive = self.events + "".join(
            f"I audio trace: frame {f} opens 'scene.bank#{i}' at clip frame 0\n"
            f"I audio start: 'scene.bank#{i}' first play at dspTime {dsp}.000: 0 ms; clip read\n"
            for i, (f, dsp) in enumerate(((2800, 78), (4740, 110), (7610, 158)), 1)
        )

    def test_input(self):
        script = oddity.route()
        self.assertEqual(validate_input_script(script), [])
        self.assertIn("frame 2500 button joystick1 0 down", script)
        self.assertIn("frame 2680 button joystick1 0 down", script)
        self.assertTrue(script.strip().endswith("frame 8470 end"))

    def test_resolve_bank_and_subsound(self):
        data = dict(events=[dict(path=oddity.CUE, placements=[dict(instrument=0)])],
                    instruments=[dict(clip=0)], clips=[dict(bankFile="a.bank", subsound=11)])
        self.assertEqual(oddity.cue_clips(data), {"a.bank#11"})

    def test_event_alone_and_unrelated_audio_fail(self):
        for log in (self.events, self.positive.replace("scene.bank", "other.bank")):
            with self.assertRaisesRegex(ValueError, "0-5s"):
                oddity.check(log, self.frames, self.clips)

    def test_previously_used_clip_does_not_prove_playback(self):
        log = "I audio trace: frame 2501 opens 'scene.bank#1' at clip frame 0\n" + self.positive
        with self.assertRaisesRegex(ValueError, "0-5s"):
            oddity.check(log, self.frames, self.clips)

    def test_missing_late_voice_or_frame_fails(self):
        silent = self.positive.replace("158.000: 0 ms;", "158.000: never sounded;")
        with self.assertRaisesRegex(ValueError, "60-90s"):
            oddity.check(silent, self.frames, self.clips)
        with self.assertRaisesRegex(ValueError, "incomplete"):
            oddity.check(self.positive, self.frames[:-1], self.clips)

    def test_fresh_cue_starts(self):
        self.assertIn("3 distinct", oddity.check(self.positive, self.frames, self.clips))

    def test_successful_opener_does_not_validate_silent_repeat(self):
        repeat = self.positive.replace("scene.bank#2", "scene.bank#1")
        self.assertIn("3 starts of 2 distinct", oddity.check(repeat, self.frames, self.clips))
        for dsp, window in ((110, "20-60s"), (78, "0-5s")):
            muted = repeat.replace(f"{dsp}.000: 0 ms;", f"{dsp}.000: never sounded;")
            with self.assertRaisesRegex(ValueError, window):
                oddity.check(muted, self.frames, self.clips)

    def test_dsp_clock_separates_late_voice_from_middle_window(self):
        log = self.positive.replace("frame 7610", "frame 5972")
        self.assertIn("3 distinct", oddity.check(log, self.frames, self.clips))
        with self.assertRaisesRegex(ValueError, "20-60s"):
            oddity.check(log.replace("110.000: 0 ms;", "110.000: never sounded;"), self.frames, self.clips)


if __name__ == "__main__":
    unittest.main()
