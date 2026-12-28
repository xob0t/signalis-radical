"""Fail closed on missing, corrupt, black, or divergent room evidence."""
from __future__ import annotations

from dataclasses import asdict, dataclass
import json
import math
from pathlib import Path
import re

from .pose import arm_geometry, compare_poses, read_pose

SIZE = (960, 544)


@dataclass(frozen=True)
class Limits:
    mae: float = 8.0
    pct_over_24: float = 10.0
    angle_deg: float = 15.0
    position: float = 0.25

    def __post_init__(self):
        if not all(math.isfinite(n) and n >= 0 for n in asdict(self).values()):
            raise ValueError("gate limits must be finite and nonnegative")
        if self.pct_over_24 > 100 or self.angle_deg > 180:
            raise ValueError("gate percentage or angle out of range")


def load_png(path: Path):
    from PIL import Image
    try:
        with Image.open(path) as image:
            if image.format != "PNG" or image.size != SIZE or image.is_animated:
                raise ValueError("expected one 960x544 PNG")
            return image.convert("RGB")
    except Image.DecompressionBombError as exc:
        raise ValueError("oversized PNG") from exc


def pct_over_24(diff) -> float:
    """Count pixels where at least one absolute channel difference exceeds 24."""
    from PIL import ImageChops
    r, g, b = diff.split()
    histogram = ImageChops.lighter(r, ImageChops.lighter(g, b)).histogram()
    return 100 * sum(histogram[25:]) / sum(histogram)


def check_manifest(directory: Path, case) -> int:
    data = json.loads((directory / "capture.json").read_text(encoding="utf-8-sig"))
    if not isinstance(data, dict):
        raise ValueError("invalid capture.json")
    expected = {"platform": "unity", "case": case.name, "scene": case.scene,
                "room_env": case.effective_room_env or "", "menu": case.menu or ""}
    for key, value in expected.items():
        if data.get(key) != value:
            raise ValueError(f"capture.json {key} does not match {case.name}")
    frame = data.get("shot_frame")
    if type(frame) is not int or frame < 1:
        raise ValueError("invalid capture.json shot_frame")
    return frame


def check_update_clock(directory: Path, mapping: dict[int, int]) -> None:
    """Verify the startup clock and render indices against the player's actual state."""
    for frame, update in mapping.items():
        if type(update) is not int or update < 2 or frame != update - 1:
            raise ValueError("invalid Unity Update to Radical shot mapping")
    path = directory / "run/state.tsv"
    if not path.is_file():
        path = directory / "state.tsv"
    expected = {0: 1, **mapping}
    with path.open(encoding="utf-8", errors="replace") as stream:
        for line in stream:
            if not line.startswith("DETAIL f=") or " s=- globals " not in line:
                continue
            fields = dict(item.split("=", 1) for item in line.split() if "=" in item)
            index = int(fields["f"])
            if index != 0 and index not in mapping:
                continue
            if int(fields.get("frame_count", -1)) != expected.pop(index, None):
                raise ValueError("unexpected Update frame count")
            if index == 0 and float(fields.get("time", "nan")) != 0:
                raise ValueError("first Update did not start at time zero")
    if expected:
        raise ValueError("missing Update clock detail")


def evaluate(case, row: dict, directories: dict[str, Path], limits: Limits, failures: list[str]) -> dict:
    targets = [name for name in directories if name != "unity"]
    result = {"failures": failures, "targets": targets, "pose": {}, "deltas": {}}
    poses = {}
    reference_frame = None
    for platform, directory in directories.items():
        image = row[platform + "_image"]
        if image and image["is_black"]:
            failures.append(f"{platform} black frame")
        metrics = row.get(platform + "_metrics", {})
        if (metrics.get("returncode") or metrics.get("exit_code")
                or metrics.get("bench_room_missing") or metrics.get("bench_menu_missing")):
            failures.append(f"{platform} route failed")
        if metrics.get("active_scene") and metrics["active_scene"] != case.scene:
            failures.append(f"{platform} wrong scene")
        if case.menu in ("radio", "quickradio") and metrics.get("radio_bank_failures"):
            failures.append(f"{platform} Radio.bank clip failed to load for the spectrum display")
        for key, expected in (("case", case.name), ("platform", platform), ("scene", case.scene),
                              ("room_env", case.effective_room_env), ("menu", case.menu)):
            if key in metrics and metrics[key] != expected:
                failures.append(f"{platform} wrong {key}")
        try:
            frame = metrics.get("shot_frame")
            shot = row[platform + "_shot"]
            if platform == "unity":
                if (directory / "metrics.json").exists():
                    failures.append("unity Radical metrics in reference folder")
                frame = check_manifest(directory, case)
                reference_frame = frame
            elif "shot_frame" in metrics and (type(frame) is not int or frame < 1):
                raise ValueError("invalid shot_frame")
            if shot:
                raw = re.fullmatch(r"shot-(\d+)-backbuffer.png", Path(shot).name)
                if raw:
                    if frame is not None and frame != int(raw[1]):
                        raise ValueError("screenshot frame mismatch")
                    frame = int(raw[1])
            if platform == "pc" and metrics.get("unity_update_frame") is not None:
                check_update_clock(directory, {frame: metrics["unity_update_frame"]})
            if case.room:
                pose = read_pose(directory, frame, unity=platform == "unity")
                geometry = arm_geometry(pose)
                result["pose"][platform] = dict(geometry, frame=pose.frame, bones=len(pose))
                poses[platform] = pose
                if geometry["bind_pose"]:
                    label = "T-pose" if geometry["t_pose"] else "A-pose"
                    failures.append(f"{platform} {label} (bind pose)")
        except (ValueError, OSError) as exc:
            failures.append(f"{platform} {exc}")

    for platform in targets:
        update = row.get(platform + "_metrics", {}).get("unity_update_frame")
        if update is not None and update != reference_frame:
            failures.append(f"{platform} Unity Update frame does not match reference")
        if row["unity_shot"] and row[platform + "_shot"]:
            try:
                if Path(row["unity_shot"]).samefile(row[platform + "_shot"]):
                    failures.append(f"{platform} screenshot aliases Unity input")
            except OSError as exc:
                failures.append(f"{platform} cannot check screenshot identity ({exc})")
        measured = dict(row["unity_vs_" + platform] or {})
        if "unity" in poses and platform in poses:
            delta = compare_poses(poses["unity"], poses[platform])
            result["deltas"][platform] = delta
            measured.update(angle_deg=delta["max_angle_deg"], position=delta["max_position"])
        for key, limit in asdict(limits).items():
            if key in measured and measured[key] > limit:
                failures.append(f"{platform} {key} {measured[key]:.4g} > {limit:g}")
    result["target_failures"] = {
        target: [msg for msg in failures if msg.startswith(("unity ", target + " "))]
        for target in targets
    }
    result["passed"] = not failures
    return result
