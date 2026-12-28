"""Import a Unity development build's per-case exports without launching a player.

The input tree is <case>/{capture.json,screenshot.png,bodypose.txt}. The title
screen needs no bodypose.txt. Only those files are copied. Publish a new case
directory after validating the staged bytes, leaving previous runs intact.
"""
from __future__ import annotations

import os
from pathlib import Path
import shutil
import tempfile

from .gate import check_manifest, load_png
from .pose import arm_geometry, read_pose


def stage_cases(cases, source: Path, output: Path, work: Path, frame: int | None,
                image_stats) -> list[str]:
    if not cases:
        raise ValueError("no cases selected")
    if frame is not None and frame < 1:
        raise ValueError("--frames must be positive")
    source, output, work = source.resolve(), output.resolve(), work.resolve()
    if not output.is_relative_to(work) or output == work:
        raise ValueError("Unity output must be below work/")
    if output.is_relative_to(source) or source.is_relative_to(output):
        raise ValueError("source and output must be separate trees")
    if not source.is_dir():
        raise ValueError(f"no development captures in {source}, supply --source")
    output.mkdir(parents=True, exist_ok=True)
    reports = []
    with tempfile.TemporaryDirectory(dir=output, prefix=".import-") as temp:
        for case in cases:
            incoming = source / case.name
            staged = Path(temp) / case.name
            if (incoming / "metrics.json").exists():
                raise ValueError(f"{case.name} Radical metrics in reference folder")
            if (output / case.name).exists() or (output / (case.name + ".png")).exists():
                raise ValueError(f"{case.name} already exists, choose a fresh --out")
            staged.mkdir()
            files = ["capture.json", "screenshot.png"]
            if case.room:
                files.append("bodypose.txt")
            for filename in files:
                path = incoming / filename
                if not path.resolve().is_relative_to(source) or not path.is_file():
                    raise ValueError(f"{case.name} missing or out-of-tree {filename}")
                shutil.copyfile(path, staged / filename)
            number = check_manifest(staged, case)
            if frame is not None and number != frame:
                raise ValueError(f"{case.name} expected frame {frame}, got {number}")
            stats = image_stats(load_png(staged / "screenshot.png"), oracle=True)
            if stats["is_black"]:
                raise ValueError(f"{case.name} black reference")
            bones = 0
            if case.room:
                pose = read_pose(staged, number, unity=True)
                geometry = arm_geometry(pose)
                if geometry["bind_pose"]:
                    label = "T-pose" if geometry["t_pose"] else "A-pose"
                    raise ValueError(f"{case.name} {label} (bind pose) in reference")
                bones = len(pose)
            reports.append(f"{case.name} frame={number} luma={stats['mean_luma']} bones={bones}")
        for case in cases:
            os.rename(Path(temp) / case.name, output / case.name)
    return reports
