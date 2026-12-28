"""Check every recorded Unity Update against the corresponding Radical render and pose."""

import argparse
import hashlib
import json
from pathlib import Path
import sys

from PIL import ImageChops, ImageStat

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from unity_oracle import gate, pose


def compare(index: Path, pc: Path) -> list[dict]:
    samples = json.loads(index.read_text(encoding="utf-8-sig"))["samples"]
    frames = [s["frame"] for s in samples]
    if (not frames or any(type(f) is not int or f < 2 for f in frames)
            or frames != sorted(set(frames))):
        raise ValueError("expected strictly increasing Unity frames starting at 2 or later")
    gate.check_update_clock(pc, {f - 1: f for f in frames})
    rows = []
    for sample in samples:
        frame = sample["frame"]
        shot = frame - 1
        ref = index.parent / sample["file"]
        if hashlib.sha256(ref.read_bytes()).hexdigest() != sample["sha256"]:
            raise ValueError(f"changed Unity image at frame {frame}")
        target = pc / f"shot-{shot}-backbuffer.png"
        diff = ImageChops.difference(gate.load_png(ref), gate.load_png(target))
        row = dict(unity_frame=frame, shot_frame=shot, unity_sha256=sample["sha256"],
                   pc_sha256=hashlib.sha256(target.read_bytes()).hexdigest(),
                   mae=sum(ImageStat.Stat(diff).mean) / 3, pct_over_24=gate.pct_over_24(diff))
        if sample.get("pose"):
            with (index.parent / sample["pose"]).open(encoding="utf-8-sig") as stream:
                expected = pose.parse_bodypose(stream, frame)
            actual = pose.read_pose(pc, shot, unity=False)
            row["pose"] = pose.compare_poses(expected, actual)
        rows.append(row)
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", required=True, type=Path, help="Unity sequence index.json")
    parser.add_argument("--pc", required=True, type=Path, help="Radical route output directory")
    args = parser.parse_args()
    try:
        print(json.dumps(compare(args.unity, args.pc), indent=2, allow_nan=False))
    except (OSError, ValueError, KeyError, TypeError) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
