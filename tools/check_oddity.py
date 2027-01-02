"""Opt-in Vita regression for the King in Yellow pickup and its first 90 seconds of audio.

Use "python -I tools/check_oddity.py --prepare work/oddity.txt" to print the
arguments for the normal sandboxed vita-console game runner (default controls).
After that run, pass its *-console directory to this script. The check uses
only the local metadata export and runtime logs. It measures voice starts,
not output loudness or the later transition to the next level.
"""
import argparse
from collections import defaultdict
import csv
import json
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
from playtest_suite import AXIS_LS_X, AXIS_LS_Y, BTN_CROSS, ScriptBuilder

CUE = "event:/Cutscenes/PEN/PEN_Nachricht_Oddity"
END = 8470
ENV = {
    "RADICAL_GAME_BENCH_SCENE": "PEN_Hole",
    "RADICAL_GAME_BENCH_ROOM": "Hole",
    "RADICAL_GAME_BENCH_POS": "744.788,-264.5,0",
    "RADICAL_GAME_BENCH_DISABLE": "Cutscenes",
    "RADICAL_FIXED_DT": "60",
    "RADICAL_FIXED_DT_AFTER_UPDATE": "1",
    "RADICAL_GAME_FMOD_TRACE": "1",
    "RADICAL_AUDIO_TRACE": "1",
    "RADICAL_PROFILE": "0",
}


def route():
    sb = ScriptBuilder()
    # Walk into the trigger, accept the crawl, then advance each tunnel view.
    sb.axis(40, AXIS_LS_Y, -1).button(73, BTN_CROSS, True)
    sb.axis(77, AXIS_LS_Y, 0).button(77, BTN_CROSS, False)
    for f in (102, 134, 165, 197, 233, 265, 305, 345, 397, *range(510, 1500, 107)):
        sb.tap_button(f, BTN_CROSS)
    # Look down past the radio, zoom in, then move the cursor back onto the cover.
    sb.hold_axis(1502, 1585, AXIS_LS_Y, 1).hold_axis(1590, 1597, AXIS_LS_X, -1)
    sb.hold_axis(1614, 1630, AXIS_LS_Y, -1).tap_button(1636, BTN_CROSS)
    sb.hold_axis(1750, 1798, AXIS_LS_Y, -1)
    for f in (1815, 1905, 1995, 2085, 2175, 2500, 2680, 2765, 2850):
        sb.tap_button(f, BTN_CROSS)
    return sb.end(END).render()


def cue_clips(data):
    event = next((e for e in data["events"] if e["path"] == CUE), None)
    if not event or not event["placements"]:
        raise ValueError("missing Oddity placements in FMOD export")
    clips = set()
    for placement in event["placements"]:
        index = data["instruments"][placement["instrument"]]["clip"]
        if index < 0:
            raise ValueError("expected direct clip placements in Oddity")
        clip = data["clips"][index]
        clips.add(f"{clip['bankFile']}#{clip['subsound']}")
    return clips


def check(log, frames, clips):
    if "RESULT exit 0" not in log:
        raise ValueError("incomplete game run")
    events = re.findall(r"SIGNALIS_FMOD_EV f=(\d+) start (event:/\S+)", log)
    cues = [int(f) for f, name in events if name == CUE]
    if len(cues) != 1 or not any(name == "event:/UI/Dialogue/Good" and
                                 2495 <= int(f) < cues[0] for f, name in events):
        raise ValueError("missing pickup confirmation or unique Oddity start")
    begin = cues[0]
    end = begin + 90 * 60
    if [int(r["frame"]) for r in frames if begin <= int(r["frame"]) < end] != list(range(begin, end)):
        raise ValueError("incomplete 90-second frame window")

    # Mixer records arrive at shutdown. Pair each clip's opens with its plays
    # in DSP order, retaining failed plays so repeats don't move up a slot.
    opens = defaultdict(list)
    starts = defaultdict(list)
    for frame, clip in re.findall(r"audio\s+trace: frame (\d+) opens '([^']+)'", log):
        opens[clip].append(int(frame))
    for clip, dsp, status in re.findall(r"audio\s+start: '([^']+)' .*? at dspTime ([\d.]+): ([^;\n]+);", log):
        starts[clip].append((float(dsp), bool(re.fullmatch(r"\d+ ms", status))))
    plays = []
    for clip in clips:
        frames_opened = sorted(opens[clip])
        # Exclude clips shared with the pickup and ambiguous decoder retries.
        if not frames_opened or frames_opened[0] < begin or len(frames_opened) != len(starts[clip]):
            continue
        ordered = sorted(starts[clip], key=lambda item: item[0])
        plays.extend((frame, dsp, clip, ok) for frame, (dsp, ok) in zip(frames_opened, ordered)
                     if frame < end)
    # The DSP clock advances in real time even when the fixed-step game lags.
    # Anchor it to the opening request, including a request that never sounded.
    origin = min((dsp for frame, dsp, _, _ in plays if frame < begin + 5 * 60), default=None)
    matched = [(dsp - origin, clip) for _, dsp, clip, ok in plays
               if origin is not None and ok and origin <= dsp < origin + 90]
    for lo, hi in ((0, 5), (20, 60), (60, 90)):
        if not any(lo <= elapsed < hi for elapsed, _ in matched):
            raise ValueError(f"Oddity requested at frame {begin}, no confirmed cue start in {lo}-{hi}s")
    return f"Oddity at frame {begin}, {len(matched)} starts of {len(set(c for _, c in matched))} distinct fresh clips in 90s"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--prepare", type=Path, metavar="SCRIPT")
    mode.add_argument("--check", type=Path, metavar="RUN_DIR")
    parser.add_argument("--events", type=Path, default=ROOT / "work/fmod/events.json")
    args = parser.parse_args()
    if args.prepare:
        with args.prepare.open("x", encoding="ascii") as output:
            output.write(route())
        print(f'--input "{args.prepare}" --frames {END} --seconds 350',
              *(f"--env {k}={v}" for k, v in ENV.items()))
        return
    try:
        clips = cue_clips(json.loads(args.events.read_text(encoding="utf-8-sig")))
        log = (args.check / "radical.log").read_text(encoding="utf-8", errors="replace")
        with (args.check / "frames.tsv").open(encoding="utf-8") as frames:
            print(check(log, csv.DictReader(frames, delimiter="\t"), clips))
    except (OSError, ValueError, KeyError, IndexError) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
