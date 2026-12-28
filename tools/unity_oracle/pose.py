"""Player world transforms from Unity BODYPOSE or Radical's frame-end state.tsv.

BODYPOSE uses '<frame> BODYPOSE <owner-id> <bone> (x,y,z) (x,y,z,w)'.
State samples require RADICAL_STATE_HASH=1 and RADICAL_STATE_HASH_DETAIL
set to the screenshot frame. Only the active Character Root rig qualifies.
"""
from __future__ import annotations

from dataclasses import dataclass
import math
from pathlib import Path
import re
from typing import Iterable

BONES = {"hips": "Hips", "spine": "Spine", "head": "Head"}
for side, prefix in (("L", "Left"), ("R", "Right")):
    for raw, part in (("upper_arm", "Arm"), ("forearm", "ForeArm"),
                      ("hand", "Hand"), ("thigh", "UpLeg")):
        BONES[f"{raw}_{side}"] = prefix + part

_BODY = re.compile(r"(\d+)\s+BODYPOSE\s+(-?\d+)\s+(.+?)\s+\(([^()]*)\)\s+\(([^()]*)\)(?:\s+.*)?")
Vector = tuple[float, ...]


@dataclass(frozen=True)
class Bone:
    position: Vector
    rotation: Vector


class Pose(dict[str, Bone]):
    """One player's bones, keyed by name, at the selected capture frame."""

    def __init__(self, frame: int, bones: dict[str, Bone]):
        super().__init__(bones)
        self.frame = frame


def _unit(values: Vector) -> Vector:
    norm = math.hypot(*values)
    if not norm or not math.isfinite(norm):
        raise ValueError("zero or invalid vector")
    return tuple(x / norm for x in values)


def _bone(position: Iterable[str], rotation: Iterable[str]) -> Bone:
    p, q = tuple(map(float, position)), tuple(map(float, rotation))
    if len(p) != 3 or len(q) != 4 or not all(map(math.isfinite, p)):
        raise ValueError("invalid position or quaternion")
    return Bone(p, _unit(q))


def _select(samples: dict, frame: int | None) -> Pose:
    if not samples:
        raise ValueError(f"no player samples at frame {frame}" if frame is not None else "no player samples")
    if len(samples) != 1:
        raise ValueError("ambiguous player rigs or frames")
    (number, _), pose = next(iter(samples.items()))
    missing = set(BONES.values()) - pose.keys()
    if missing:
        raise ValueError("missing " + ", ".join(sorted(missing)))
    return Pose(number, pose)


def parse_bodypose(lines: Iterable[str], frame: int | None = None) -> Pose:
    samples = {}
    for line in lines:
        if "BODYPOSE" not in line:
            continue
        match = _BODY.fullmatch(line.strip())
        if not match:
            raise ValueError("malformed BODYPOSE row")
        number, owner, path, position, rotation = match.groups()
        if frame is not None and int(number) != frame:
            continue
        name = path.rsplit("/", 1)[-1]
        name = BONES.get(name, name)
        if name not in BONES.values():
            continue
        pose = samples.setdefault((int(number), int(owner)), {})
        if name in pose:
            raise ValueError(f"duplicate {name}")
        pose[name] = _bone(position.split(","), rotation.split(","))
    return _select(samples, frame)


def parse_state(lines: Iterable[str], frame: int | None) -> Pose:
    samples = {}
    for line in lines:
        if not line.startswith("DETAIL f=") or " s=- go " not in line:
            continue
        fields, _, path = line.rstrip().partition(" path=")
        root, player, rig = path.partition("Character Root/")
        if not player or (root and not root.endswith("/")):
            continue
        if "/Root/hips/" not in rig and not rig.endswith("/Root/hips"):
            continue
        name = BONES.get(rig.rsplit("/", 1)[-1])
        if not name:
            continue
        data = dict(item.split("=", 1) for item in fields.split() if "=" in item)
        try:
            number = int(data["f"])
            if frame is not None and number != frame:
                continue
            pose = samples.setdefault((number, path.partition("/Root/hips")[0]), {})
            if name in pose:
                raise ValueError(f"duplicate {name}")
            pose[name] = _bone((data["p" + axis] for axis in "xyz"),
                               (data["r" + axis] for axis in "xyzw"))
        except KeyError as exc:
            raise ValueError(f"missing state field {exc}") from exc
    return _select(samples, frame)


def read_pose(directory: Path, frame: int | None, *, unity: bool) -> Pose:
    for name in ("bodypose.txt", "bodies.txt"):
        path = directory / name
        if path.is_file():
            with path.open(encoding="utf-8-sig") as stream:
                return parse_bodypose(stream, frame)
    if not unity:
        for path in (directory / "run/state.tsv", directory / "state.tsv"):
            if path.is_file():
                with path.open(encoding="utf-8", errors="replace") as stream:
                    return parse_state(stream, frame)
    raise ValueError("missing BODYPOSE" + ("" if unity else " or state.tsv"))


def _angle(a: Vector, b: Vector) -> float:
    return math.degrees(math.acos(max(-1.0, min(1.0, sum(x*y for x, y in zip(a, b))))))


def arm_geometry(pose: dict[str, Bone]) -> dict:
    """Test straight arms against the shoulder axis, independent of the world up axis."""
    def axis(start, end):
        return _unit(tuple(b - a for a, b in zip(pose[start].position, pose[end].position)))

    angles, bends = [], []
    for side, other in (("Left", "Right"), ("Right", "Left")):
        shoulder, elbow, hand = side + "Arm", side + "ForeArm", side + "Hand"
        angles.append(_angle(axis(other + "Arm", shoulder), axis(shoulder, hand)))
        bends.append(_angle(axis(shoulder, elbow), axis(elbow, hand)))
    straight = max(bends) <= 15
    return {"t_pose": straight and max(angles) <= 15,
            "bind_pose": straight and max(angles) <= 45,
            "arm_from_lateral_deg": angles, "elbow_bend_deg": bends}


def compare_poses(reference: dict[str, Bone], actual: dict[str, Bone]) -> dict:
    errors = {}
    for name, expected in reference.items():
        bone = actual[name]
        # q and -q represent the same rotation. atan2 stays stable close to zero.
        q, r = expected.rotation, bone.rotation
        if sum(x*y for x, y in zip(q, r)) < 0:
            r = tuple(-v for v in r)
        angle = 4 * math.atan2(math.dist(q, r), math.hypot(*(x+y for x, y in zip(q, r))))
        errors[name] = {"angle_deg": math.degrees(angle),
                        "position": math.dist(expected.position, bone.position)}
    return {
        "bones": errors,
        "max_angle_deg": max(err["angle_deg"] for err in errors.values()),
        "max_position": max(err["position"] for err in errors.values()),
    }
