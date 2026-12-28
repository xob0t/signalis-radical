"""Compare random overlays by file number, player time and independent visibility observations."""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import sys

from PIL import ImageChops, ImageStat

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from unity_oracle.gate import load_png, pct_over_24


def draw_intervals(path, scene, name):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        rows = [row for row in csv.DictReader(stream, delimiter="\t")
                if row["scene"] == scene and row["object"] == name]
    if len(rows) != 1:
        raise ValueError(f"expected one draw row for {scene}/{name}, got {len(rows)}")
    row, intervals = rows[0], []
    for token in row["ranges"].split(","):
        start, sep, end = token.partition("-")
        lo, hi = int(start), int(end if sep else start)
        if lo < 1 or hi < lo or (intervals and lo <= intervals[-1][1]):
            raise ValueError("invalid draw ranges")
        intervals.append((lo, hi))
    if (int(row["first"]), int(row["last"]), int(row["frames"])) != (
        intervals[0][0], intervals[-1][1], sum(hi - lo + 1 for lo, hi in intervals)
    ):
        raise ValueError("inconsistent draw counts")
    return intervals


def compare(index, pc, review, max_offset):
    """Choose only by time and draw visibility. Never search for a smaller image error."""
    if max_offset < 0:
        raise ValueError("negative search radius")
    route = json.loads(index.read_text(encoding="utf-8"))
    scene = route["route"][0]
    samples = route["samples"]
    if not samples or any(s["scene"] != scene for s in samples):
        raise ValueError("expected one nonempty single-scene sequence")
    frames = [s["frame"] for s in samples]
    if (any(type(f) is not int or f < 1 for f in frames) or
            frames != sorted(set(frames))):
        raise ValueError("expected positive, strictly increasing frame numbers")
    intervals = draw_intervals(pc / "run/draw-log.tsv", scene, review["object"])
    labels = review["visible_by_sha256"]
    if set(labels) != {s["sha256"] for s in samples} or any(type(v) is not bool for v in labels.values()):
        raise ValueError("review must label every Unity image digest with a boolean")

    def drawn(frame):
        return any(lo <= frame <= hi for lo, hi in intervals)

    def measure(frame, reference):
        # Radical draw logs use player::state.frame_count = frame + 1.
        # RADICAL_RENDER_SHOT and state.tsv use the zero-based render index.
        shot = frame - 1
        candidate = load_png(pc / f"shot-{shot}-backbuffer.png")
        diff = ImageChops.difference(reference, candidate)
        return dict(player_frame=frame, shot=shot, drawn=drawn(frame), mae=sum(ImageStat.Stat(diff).mean) / 3,
                    pct_over_24=pct_over_24(diff))

    results = []
    for sample in samples:
        frame = sample["frame"]
        path = index.parent / sample["file"]
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        if digest != sample["sha256"]:
            raise ValueError(f"changed Unity frame {frame}")
        visible = labels[digest]
        reference = load_png(path)
        aligned = measure(frame, reference)
        row = dict(unity_frame=frame, unity_visible=visible, same_number=measure(frame + 1, reference),
                   same_player_frame=aligned, nearest_draw_match=None)
        if visible != aligned["drawn"]:
            # Search symmetrically within the sampled route. Break a tie towards the earlier frame.
            for offset in range(1, max_offset + 1):
                candidates = (frame - offset, frame + offset)
                match = next((n for n in candidates if frames[0] <= n <= frames[-1]
                              and drawn(n) == visible), None)
                if match is not None:
                    row["nearest_draw_match"] = dict(offset=match - frame, **measure(match, reference))
                    break
        results.append(row)
    return dict(diagnostic=__doc__, route=route["route"], object=review["object"],
                draw_ranges=intervals, max_offset=max_offset, samples=results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", type=Path, required=True, help="Unity sequence index.json")
    parser.add_argument("--pc", type=Path, required=True, help="Dense PC capture including run/draw-log.tsv")
    parser.add_argument("--review", type=Path, required=True, help="Object name and observed visibility per Unity digest")
    parser.add_argument("--max-offset", type=int, required=True, help="Maximum time separation in frames")
    args = parser.parse_args()
    review = json.loads(args.review.read_text(encoding="utf-8-sig"))
    print(json.dumps(compare(args.unity, args.pc, review, args.max_offset), indent=2))


if __name__ == "__main__":
    main()
