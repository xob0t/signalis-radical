"""Diagnose stable UI from full-frame PNG sequences. This does not run the synchronized Unity pose gate."""

import argparse
import json
from pathlib import Path
import sys

import numpy as np
from PIL import Image

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from room_suite import WORK, image_stats
from unity_oracle.gate import SIZE, load_png


def sequence(paths):
    frames = []
    for path in paths:
        try:
            image = load_png(path)
            with Image.open(path) as png:
                png.verify()  # Also check chunk CRCs.
            if image_stats(image, oracle=True)["is_black"]:
                raise ValueError("black frame")
        except (OSError, SyntaxError, ValueError) as exc:
            raise ValueError(f"{path}: {exc}") from exc
        frames.append(np.asarray(image))
    return frames, np.median(np.stack(frames), axis=0)


def errors(diff):
    return {"mae": float(diff.mean()), "max": float(diff.max()),
            "pixels_over_24": int(np.count_nonzero(diff.max(axis=2) > 24))}


def compare(unity, target, out):
    out = out.resolve()
    if not out.is_relative_to(WORK.resolve()) or out == WORK.resolve():
        raise ValueError("output must be below work/")
    references, reference = sequence(unity)
    frames, candidate = sequence(target)
    diff = np.abs(candidate - reference)

    def raw(paths, images):
        return [{"path": str(path), **errors(np.abs(image - reference))}
                for path, image in zip(paths, images)]

    report = {
        "diagnostic": __doc__, "size": SIZE,
        "unity_vs_unity_median": raw(unity, references),
        "target_vs_unity_median": raw(target, frames),
        "median_vs_median": errors(diff),
    }
    out.mkdir(parents=True)
    # Preserve half-level errors from even-length sequences in the JSON.
    Image.fromarray(np.ceil(diff).astype(np.uint8)).save(out / "diff.png")
    (out / "metrics.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    return report


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", nargs="+", required=True, type=Path, help="Unity reference PNGs")
    parser.add_argument("--target", nargs="+", required=True, type=Path, help="Radical PNGs")
    parser.add_argument("--out", required=True, type=Path, help="fresh output directory under work/")
    args = parser.parse_args(argv)
    try:
        report = compare(args.unity, args.target, args.out)
    except (ValueError, OSError) as exc:
        parser.error(str(exc))
    print(json.dumps(report["median_vs_median"]))
    print(args.out / "metrics.json")


if __name__ == "__main__":
    main()
