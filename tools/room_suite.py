"""Curated room & overlay-menu benchmark and PC-vs-Vita visual comparison harness for SIGNALIS.

Subcommands:
    python -I tools/room_suite.py list [--cases ...] [--tag ...] [--json]
    python -I tools/room_suite.py unity [--source work/unity-oracle/incoming] [--cases ...] [--frames N]
    python -I tools/room_suite.py compare --gate --pc work/room-suite/pc --unity work/room-suite/unity
    python -I tools/room_suite.py pc [--cases ...] [--tag ...] [--frames 300] [--out work/room-suite/pc]
    python -I tools/room_suite.py vita [--cases ...] [--tag ...] [--frames 750] [--profile 1|0] [--height-fog 0..7] [--install-first] [--out work/room-suite/vita]
    python -I tools/room_suite.py compare [--pc work/room-suite/pc] [--vita work/room-suite/vita] [--unity work/room-suite/unity] [--out work/room-suite/report]

Keep local machine paths, console addresses, and lock paths out of tracked files:
the `vita` subcommand discovers configured consoles and locks through Radical's
`tools/vita-console/device.py`, `tools/vita-console/lock.py`, and `tools/vita-console/run.py`.
"""

from __future__ import annotations

import argparse
import csv
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from typing import Any

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT / "tools") not in sys.path:
    sys.path.insert(0, str(ROOT / "tools"))
from unity_oracle import capture, gate  # noqa: E402

WORK = ROOT / "work"
DEFAULT_PC_OUT = WORK / "room-suite" / "pc"
DEFAULT_VITA_OUT = WORK / "room-suite" / "vita"
DEFAULT_UNITY_DIR = WORK / "room-suite" / "unity"
DEFAULT_REPORT_OUT = WORK / "room-suite" / "report"
DEFAULT_VPK = WORK / "recovered-build" / "armv7-dn2cpp" / "vpk" / "radical_vita_game.vpk"
DEFAULT_VITA_DATA = "ux0:radical-data/signalis/Data"
DEFAULT_VITA_SCHEMAS = "ux0:radical-data/signalis/typetrees"

VITA_WIDTH = 960
VITA_HEIGHT = 544
VBLANK_MS = 1000.0 / 59.94
TOOLING_LAG_FRAMES = 3
BLACK_LUMA_THRESHOLD = 3.0

VALID_TAGS = frozenset({"core", "combat", "boss", "menu", "heavy"})
VALID_MENUS = frozenset({"inventory", "map", "radio", "quickradio", "pause", "options"})

# Matches Radical's tools/vita-console/run.py _validate_env_list() accepted character set.
VITA_ENV_RE = re.compile(r"^RADICAL_[A-Z0-9_]+=[A-Za-z0-9_.,:/=+@-]*$")


@dataclass(frozen=True)
class BenchCase:
    name: str
    scene: str
    room: str | None = None
    room_env: str | None = None
    menu: str | None = None
    tags: tuple[str, ...] = ()
    notes: str = ""
    position: str | None = None

    @property
    def effective_room_env(self) -> str | None:
        if self.room_env is not None:
            return self.room_env
        if self.room is None:
            return None
        return self.room.replace(" ", "_")

    def bench_env(self) -> dict[str, str]:
        env: dict[str, str] = {"RADICAL_GAME_BENCH_SCENE": self.scene}
        room_val = self.effective_room_env
        if room_val:
            env["RADICAL_GAME_BENCH_ROOM"] = room_val
        if self.menu:
            env["RADICAL_GAME_BENCH_MENU"] = self.menu
        if self.position:
            env["RADICAL_GAME_BENCH_POS"] = self.position
        return env


CASES: tuple[BenchCase, ...] = (
    # Curated Rooms (11 cases)
    BenchCase(
        name="title",
        scene="MainMenu",
        room=None,
        tags=("core",),
        notes="Title screen, Console Mode Manual button, PS glyphs",
    ),
    BenchCase(
        name="pen-cryo",
        scene="PEN_Wreck",
        room="Cryo",
        room_env="Cryo",
        tags=("core",),
        notes="Cryogenics, shadows/lighting",
    ),
    BenchCase(
        name="med-mynah",
        scene="MED_Medical",
        room="MED Lower/Surgery Mynah",
        # Room.Awake() unparents every Room to scene root via Transform.SetParent(null, true).
        room_env="Surgery_Mynah",
        tags=("core", "boss", "heavy"),
        notes="Mynah boss + 12 lights",
    ),
    BenchCase(
        name="res-music",
        scene="RES_Residential",
        room="6F Staff Apartments/STCR Dorm (Music Hater)",
        # vita-console/run.py disallows '(' and ')' in --env; VitaRuntime partial-matches "Music Hater".
        room_env="Music_Hater",
        tags=("core", "combat"),
        notes="3 enemies, music box FMOD test, 350 rends",
    ),
    BenchCase(
        name="res-stcr-dorm",
        scene="RES_Residential",
        room="8F Admin Apartments/STCR/KNCR Dorm",
        # Partial-matches "STCR/KNCR Dorm" without triggering VitaRuntime's '/' parent-prefix parser.
        room_env="KNCR_Dorm",
        tags=("combat", "heavy"),
        notes="4 active enemies, 36 SMR (#1 in game), 383 rends",
    ),
    BenchCase(
        name="exc-combat",
        scene="EXC_Mines",
        room="Mines/Combat Room",
        room_env="Combat_Room",
        tags=("combat", "heavy"),
        notes="4 roaming enemies, 11 lights",
    ),
    BenchCase(
        name="lab-sacrifice",
        scene="LAB_Labyrinth",
        room="Labyrinth High/Sacrifice",
        room_env="Sacrifice",
        tags=("core", "combat", "heavy"),
        notes="7 active enemies (#1 raw count), 507 rends",
    ),
    BenchCase(
        name="lab-surgery",
        scene="LAB_Labyrinth",
        room="Labyrinth Mid/Surgery",
        room_env="Surgery",
        tags=("combat", "heavy"),
        notes="5 roaming enemies (Mynah + Storch + 3 Eules), 26 SMR, 14 PS",
    ),
    BenchCase(
        name="lab-glass",
        scene="LAB_Labyrinth",
        room="Labyrinth Mid/Glass Cage Room",
        room_env="Glass_Cage_Room",
        tags=("combat", "heavy"),
        notes="5 roaming enemies (2 Storch + 3 Eules), 22 SMR",
    ),
    BenchCase(
        name="rot-metro",
        scene="ROT_Rotfront",
        room="Metro/Metro Station",
        room_env="Metro_Station",
        tags=("core", "combat", "heavy"),
        notes="4+5 Kolibri, 10 lights, 26 SMR, 150 MR",
    ),
    BenchCase(
        name="bos-falke",
        scene="BOS_Adler",
        room="Falke/Arena",
        room_env="Arena",
        tags=("core", "boss"),
        notes="Falke boss arena",
    ),
    # Curated Overlay Menus over Live 3D Gameplay (6 cases)
    BenchCase(
        name="menu-inventory",
        scene="RES_Residential",
        room="6F Staff Apartments/STCR Dorm (Music Hater)",
        room_env="Music_Hater",
        menu="inventory",
        tags=("core", "menu"),
        notes="Inventory overlay over 3D gameplay",
    ),
    BenchCase(
        name="menu-map",
        scene="RES_Residential",
        room="6F Staff Apartments/STCR Dorm (Music Hater)",
        room_env="Music_Hater",
        menu="map",
        tags=("menu",),
        notes="Map overlay over 3D gameplay",
    ),
    BenchCase(
        name="menu-radio",
        scene="RES_Residential",
        room="6F Staff Apartments/STCR Dorm (Music Hater)",
        room_env="Music_Hater",
        menu="radio",
        tags=("menu",),
        notes="Radio overlay over 3D gameplay",
    ),
    BenchCase(
        name="menu-quickradio",
        scene="ROT_Rotfront",
        room="Metro/Metro Station",
        room_env="Metro_Station",
        menu="quickradio",
        tags=("menu", "combat", "heavy"),
        notes="Quick-Radio live over active 3D combat",
    ),
    BenchCase(
        name="menu-pause",
        scene="ROT_Rotfront",
        room="Metro/Metro Station",
        room_env="Metro_Station",
        menu="pause",
        tags=("core", "menu"),
        notes="Pause menu over frozen 3D combat",
    ),
    BenchCase(
        name="menu-options",
        scene="ROT_Rotfront",
        room="Metro/Metro Station",
        room_env="Metro_Station",
        menu="options",
        tags=("core", "menu"),
        notes="Options menu (Console Mode PC-settings/Rumble/Graphics hidden)",
    ),
)

CASES_BY_NAME: dict[str, BenchCase] = {c.name: c for c in CASES}

# Opt in by name so the default cross-platform suite keeps its Unity reference set.
VITA_FOG_CASES = (
    BenchCase("pen-maint", "PEN_Wreck", room="Maintenance (Start)", room_env="Maintenance"),
    BenchCase("pen-lower", "PEN_Wreck", room="Lower Gallery"),
    # The camera target sits above one statically batched 19-plane stack.
    BenchCase("lov-aula", "LOV_Reeducation", room="Aula", position="-496,294,0"),
)
FOG_ROOMS = {"pen-cryo": "Cryogenics", **{c.name: c.room for c in VITA_FOG_CASES}}


def _split_csv_args(values: list[str] | None) -> list[str]:
    out: list[str] = []
    for raw in values or ():
        for part in raw.split(","):
            item = part.strip()
            if item and item not in out:
                out.append(item)
    return out


def select_cases(
    cases: list[str] | None = None,
    tags: list[str] | None = None,
    *,
    extra_cases: tuple[BenchCase, ...] = (),
) -> list[BenchCase]:
    """Select cases by explicit names and/or tags while preserving curated order."""
    wanted_names = _split_csv_args(cases)
    wanted_tags = _split_csv_args(tags)

    available = CASES + extra_cases if wanted_names else CASES
    names = {case.name for case in available}
    unknown_names = [n for n in wanted_names if n not in names]
    if unknown_names:
        raise ValueError(
            f"Unknown case(s): {', '.join(unknown_names)}. "
            f"Valid cases: {', '.join(c.name for c in available)}"
        )
    unknown_tags = [t for t in wanted_tags if t not in VALID_TAGS]
    if unknown_tags:
        raise ValueError(
            f"Unknown tag(s): {', '.join(unknown_tags)}. "
            f"Valid tags: {', '.join(sorted(VALID_TAGS))}"
        )

    selected = list(available)
    if wanted_names:
        name_set = set(wanted_names)
        selected = [c for c in selected if c.name in name_set]
    if wanted_tags:
        tag_set = set(wanted_tags)
        selected = [c for c in selected if any(t in tag_set for t in c.tags)]
    return selected


def default_shot_frame(frames: int) -> int:
    """Choose a steady-state screenshot frame comfortably before run end."""
    if frames >= 700:
        return min(680, frames - 20)
    if frames >= 200:
        return frames - 40
    if frames >= 40:
        return frames - 10
    return max(1, frames - 1)


def default_window(frames: int) -> tuple[int, int]:
    """Choose a steady-state measurement window (FIRST, LAST) for a run of `frames`."""
    if frames >= 700:
        return (300, min(700, frames - 1))
    if frames >= 200:
        lo = int(frames * 0.4)
        hi = max(lo, frames - 20)
        return (lo, hi)
    lo = min(10, max(0, frames // 3))
    hi = max(lo, frames - 1)
    return (lo, hi)


def parse_window_spec(spec: str) -> tuple[int, int]:
    m = re.fullmatch(r"\s*(\d+)\s*-\s*(\d+)\s*", spec or "")
    if not m:
        raise ValueError(f"Invalid --window {spec!r}: expected FIRST-LAST (e.g. 300-700)")
    lo, hi = int(m.group(1)), int(m.group(2))
    if lo > hi:
        raise ValueError(f"Invalid --window {spec!r}: start {lo} > end {hi}")
    return lo, hi


def parse_size_spec(spec: str) -> tuple[int, int]:
    m = re.fullmatch(r"\s*(\d+)\s*[xX]\s*(\d+)\s*", spec or "")
    if not m:
        raise ValueError(f"Invalid size {spec!r}: expected WxH (e.g. 960x544)")
    w, h = int(m.group(1)), int(m.group(2))
    if w <= 0 or h <= 0:
        raise ValueError(f"Invalid size {spec!r}: dimensions must be positive")
    return w, h


# ---- Metrics, frames.tsv, profile.tsv, and radical.log parsing ----

def _quantile(values: list[float], q: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    return ordered[int(q * (len(ordered) - 1) + 0.5)]


def read_frames_tsv(path: Path) -> tuple[list[dict[str, float]], int]:
    """Read a Radical frames.tsv file, skipping any truncated trailing row."""
    rows: list[dict[str, float]] = []
    skipped = 0
    with path.open(newline="", encoding="utf-8", errors="replace") as fh:
        reader = csv.reader(fh, delimiter="\t")
        header = next(reader, None)
        if (not header or len(set(header)) != len(header) or "frame" not in header
                or not {"work_ms", "frame_ms"}.intersection(header)):
            return rows, skipped
        for values in reader:
            if not values:
                continue
            if len(values) != len(header):
                skipped += 1
                continue
            try:
                row = {k: float(v) for k, v in zip(header, values)}
            except ValueError:
                skipped += 1
                continue
            if (not all(map(math.isfinite, row.values())) or not row["frame"].is_integer()
                    or row["frame"] < 0 or row.get("work_ms", 0) < 0 or row.get("frame_ms", 0) < 0):
                skipped += 1
                continue
            rows.append(row)
    return rows, skipped


def parse_frames_metrics(
    tsv_path: Path,
    *,
    window: tuple[int, int] | None = None,
    shot_frames: tuple[int, ...] = (),
) -> dict[str, Any]:
    """Compute steady-state FPS, avg/p50/p95/p99/max frame ms, drops, gpu_wait_ms, and draw calls."""
    rows, skipped = read_frames_tsv(tsv_path)
    if not rows:
        return {"frame_count": 0, "skipped_rows": skipped, "window_complete": False}

    if window is not None:
        lo, hi = window
        sel = [r for r in rows if lo <= r["frame"] <= hi]
    else:
        last_f = int(rows[-1]["frame"])
        lo, hi = default_window(last_f + 1)
        sel = [r for r in rows if lo <= r["frame"] <= hi]
        if not sel:
            lo = 10 if last_f >= 10 else int(rows[0]["frame"])
            hi = last_f
            sel = [r for r in rows if lo <= r["frame"] <= hi]

    if not sel:
        return {
            "frames_range": f"{lo}-{hi}",
            "frame_count": 0,
            "window_complete": False,
            "skipped_rows": skipped,
        }

    interval_col = "frame_ms" if "frame_ms" in sel[0] else "work_ms"
    frame_ms = [r[interval_col] for r in sel]
    work_ms = [r.get("work_ms", r[interval_col]) for r in sel]

    # Steady-state FPS from work+host (matching Radical's run_metrics) and from frame_ms.
    work_total_s = sum(r.get("work_ms", 0.0) + r.get("host_ms", 0.0) for r in sel) / 1000.0
    frame_total_s = sum(frame_ms) / 1000.0
    fps = (len(sel) / frame_total_s) if frame_total_s > 0 else (
        (len(sel) / work_total_s) if work_total_s > 0 else 0.0
    )
    work_fps = (len(sel) / work_total_s) if work_total_s > 0 else 0.0

    # Tooling frames (screenshot readback + trailing display queue flips) are excluded from drops.
    marked = {int(r["frame"]) for r in sel if r.get("excluded_ms", 0.0) > 0.5} | set(shot_frames)
    tooling = {f + k for f in marked for k in range(TOOLING_LAG_FRAMES + 1)}
    if "disp_missed" in sel[0]:
        game_rows = [r for r in sel if int(r["frame"]) not in tooling]
        dropped_frames = int(round(sum(r["disp_missed"] for r in game_rows)))
        dropped_source = "display"
    else:
        game_rows = [r for r in sel if int(r["frame"]) not in tooling]
        dropped_frames = sum(max(0, round(r[interval_col] / VBLANK_MS) - 1) for r in game_rows)
        dropped_source = "estimated"

    out: dict[str, Any] = {
        "frames_range": f"{int(sel[0]['frame'])}-{int(sel[-1]['frame'])}",
        "frame_count": len(sel),
        "window_complete": len(sel) == hi - lo + 1 and all(
            row["frame"] == lo + i for i, row in enumerate(sel)
        ),
        "skipped_rows": skipped,
        "fps": round(fps, 2),
        "work_fps": round(work_fps, 2),
        "avg_frame_ms": round(sum(frame_ms) / len(frame_ms), 2),
        "p50_frame_ms": round(_quantile(frame_ms, 0.50), 2),
        "p95_frame_ms": round(_quantile(frame_ms, 0.95), 2),
        "p99_frame_ms": round(_quantile(frame_ms, 0.99), 2),
        "max_frame_ms": round(max(frame_ms), 2),
        "avg_work_ms": round(sum(work_ms) / len(work_ms), 2),
        "p50_work_ms": round(_quantile(work_ms, 0.50), 2),
        "p95_work_ms": round(_quantile(work_ms, 0.95), 2),
        "p99_work_ms": round(_quantile(work_ms, 0.99), 2),
        "max_work_ms": round(max(work_ms), 2),
        "dropped_frames": dropped_frames,
        "dropped_source": dropped_source,
        "over_33ms": sum(1 for v in frame_ms if v > 2.0 * VBLANK_MS),
        "over_50ms": sum(1 for v in frame_ms if v > 50.0),
    }

    if "gpu_wait_ms" in sel[0]:
        gpu_waits = [r["gpu_wait_ms"] for r in sel]
        out["gpu_wait_avg_ms"] = round(sum(gpu_waits) / len(gpu_waits), 3)
        out["gpu_wait_max_ms"] = round(max(gpu_waits), 3)
    if "device_draws" in sel[0]:
        draws = [r["device_draws"] for r in sel]
        out["draw_calls_avg"] = round(sum(draws) / len(draws), 1)
        out["draw_calls_max"] = int(round(max(draws)))
    if "c_heap_used_mib" in sel[0]:
        out["c_heap_peak_mib"] = round(max(r["c_heap_used_mib"] for r in sel), 1)
    if "cdram_used_mib" in sel[0]:
        out["cdram_peak_mib"] = round(max(r["cdram_used_mib"] for r in sel), 1)
    if "gc_heap_mib" in sel[0]:
        out["gc_heap_mib"] = round(max(r["gc_heap_mib"] for r in sel), 1)
    return out


def parse_profile_tsv(path: Path, *, top_n: int = 8, strict: bool = False) -> list[dict[str, Any]]:
    """Read Radical's profile.tsv and return the top N scopes ordered by self_ms descending."""
    scopes: list[dict[str, Any]] = []
    with path.open(newline="", encoding="utf-8", errors="replace") as fh:
        # A window profile starts with a comment describing the measured frames.
        reader = csv.reader(fh, delimiter="\t", quoting=csv.QUOTE_NONE)
        header = next(reader, [])
        if header and header[0].startswith("# frames "):
            header = next(reader, [])
        if header != ["name", "calls", "total_ms", "self_ms"]:
            return []
        for row in reader:
            try:
                name, calls_text, total_text, self_text = row
                calls = int(calls_text)
                total_ms = float(total_text)
                self_ms = float(self_text)
                if not name.strip() or not (0 < calls < 2**64) or not (0 <= self_ms <= total_ms < math.inf):
                    raise ValueError("invalid profile counter")
            except ValueError:
                # A partial window could omit the hottest scope. Retain the whole-run fallback.
                if strict:
                    return []
                continue
            scopes.append({
                "name": name.strip(),
                "calls": calls,
                "total_ms": total_ms,
                "self_ms": self_ms,
            })
    scopes.sort(key=lambda s: (-s["self_ms"], -s["total_ms"], s["name"]))
    return scopes[:top_n]


def parse_profile_window(path: Path, frames_range: str, top_n: int) -> dict[str, Any] | None:
    """Read steady-state counters separately from the whole-run totals in profile.tsv."""
    with path.open(encoding="utf-8", errors="replace") as fh:
        header = fh.readline().strip()
    match = re.fullmatch(
        r"# frames (\d{1,10})-(\d{1,10}): (\d{1,10}) frames, \d{1,20}(?:\.\d+)? ms of work; "
        r"(\d{1,10}) frames left out as load stalls",
        header,
    )
    if not match:
        return None
    first, last, count, excluded = map(int, match.groups())
    if first < 1 or frames_range != f"{first}-{last}" or not count or count + excluded != last - first + 1:
        return None
    scopes = parse_profile_tsv(path, top_n=top_n, strict=True)
    if not scopes:
        return None
    for scope in scopes:
        scope["self_ms_per_frame"] = round(scope["self_ms"] / count, 3)
    return {"frames_range": frames_range, "frame_count": count, "excluded": excluded, "scopes": scopes}


_RE_PROFILE_SELF_LINE = re.compile(
    r"I\s+profile\s+([0-9.]+)\s+ms\s+self\s+([0-9.]+)\s+ms\s+total\s+(\d+)\s+calls\s+(?:[0-9.]+\s+us/call\s+)?(.+?)\s*$"
)
_RE_PROFILE_SUMMARY_LINE = re.compile(
    r"PROFILE_SUMMARY[:\s]+(.+)"
)
_RE_FRAME_TIME_LINE = re.compile(
    r"FRAME_TIME[:\s]+(?:frame=(\d+)\s+)?(?:ms=)?([0-9.]+)"
)
_RE_TIME_FPS = re.compile(
    r"I\s+time\s+frames\s+(\d+-\d+):\s+([0-9.]+)\s+fps\s+real\s+\(frame\s+([0-9.]+)-([0-9.]+)\s+ms\)"
)
_RE_STATS_WORK = re.compile(
    r"I\s+stats\s+frames\s+(\d+-\d+):\s+work\s+p50\s+([0-9.]+)\s+p99\s+([0-9.]+)\s+max\s+([0-9.]+)\s+ms"
)
_RE_STATS_DRAWS = re.compile(
    r"I\s+stats\s+frames\s+(\d+-\d+):.*?device\s+draws\s+([0-9.]+)\s+\(max\s+(\d+)\)"
)
_RE_DISPLAY_DROPS = re.compile(
    r"I\s+host\s+display:\s+\d+\s+flips\s+over\s+\d+\s+vblanks;\s+(\d+)\s+vblanks\s+repeated\s+a\s+frame"
)
_RE_RESULT_EXIT = re.compile(r"RESULT\s+exit\s+(-?\d+)")
_RE_ACTIVE_SCENE = re.compile(r"I\s+progress\s+.*?active\s+scene\s+'([^']+)'")
_RE_BENCH_ROOM = re.compile(r"SIGNALIS_BENCH:\s+activated\s+room\s+'([^']+)'")
_RE_BENCH_ROOM_MISS = re.compile(r"SIGNALIS_BENCH:\s+room\s+'([^']+)'\s+not\s+found")
_RE_BENCH_MENU = re.compile(r"SIGNALIS_BENCH:\s+opened\s+(?:MainMenu\s+)?menu\s+'?([^'\s(]+)'?")
_RE_BENCH_MENU_MAIN = re.compile(r"SIGNALIS_BENCH:\s+opened\s+MainMenu\s+options")
_RE_BENCH_MENU_MISS = re.compile(r"SIGNALIS_BENCH:\s+could\s+not\s+open\s+menu\s+'([^']+)'")
_RE_MANAGED_EXC = re.compile(r"E\s+managed\s+exception\s+in\s+(.+)")
_RE_RENDER_SHOT_PASS = re.compile(r"PASS\s+render:\s+wrote\s+(\S+)\s+\((\d+)x(\d+)\)")
_RE_RENDER_SHOT_FAIL = re.compile(r"FAIL\s+render:\s+(.+)")


def parse_radical_log(text: str, *, top_n: int = 8) -> dict[str, Any]:
    """Parse a Radical log (PC or Vita) for perf summaries, exceptions, bench markers, and top scopes."""
    active_scene: str | None = None
    bench_room: str | None = None
    bench_room_missing: str | None = None
    bench_menu: str | None = None
    bench_menu_missing: str | None = None
    exit_code: int | None = None

    fps_from_log: float | None = None
    work_p50_log: float | None = None
    work_p99_log: float | None = None
    work_max_log: float | None = None
    draw_calls_avg_log: float | None = None
    draw_calls_max_log: int | None = None
    dropped_log: int | None = None

    exceptions: list[str] = []
    exception_counts: dict[str, int] = {}
    render_shots: list[dict[str, Any]] = []
    render_shot_failures: list[str] = []
    radio_bank_failures = 0
    frame_time_samples: list[float] = []
    profile_summary_lines: list[str] = []

    in_end_profile_self = False
    log_profile_scopes: list[dict[str, Any]] = []

    for line in text.splitlines():
        if "I profile  end of run:" in line and "by self time:" in line:
            in_end_profile_self = True
            log_profile_scopes = []
            continue
        if in_end_profile_self:
            m_prof = _RE_PROFILE_SELF_LINE.search(line)
            if m_prof:
                scope_name = m_prof.group(4).strip()
                if not scope_name.startswith("("):
                    log_profile_scopes.append({
                        "name": scope_name,
                        "calls": int(m_prof.group(3)),
                        "total_ms": round(float(m_prof.group(2)), 2),
                        "self_ms": round(float(m_prof.group(1)), 2),
                    })
                continue
            in_end_profile_self = False

        if m := _RE_PROFILE_SUMMARY_LINE.search(line):
            profile_summary_lines.append(m.group(1).strip())
            # Also parse key=value scope pairs like "render:scene_meshes=12.4ms" if present
            for sm in re.finditer(r"([A-Za-z0-9_.:/-]+)=([0-9.]+)\s*ms", m.group(1)):
                k, v = sm.group(1), float(sm.group(2))
                if k.lower() in ("avg", "p50", "p95", "p99", "max", "frame", "gpu_wait", "work"):
                    continue
                log_profile_scopes.append({
                    "name": k,
                    "calls": 0,
                    "total_ms": round(v, 2),
                    "self_ms": round(v, 2),
                })

        if m := _RE_FRAME_TIME_LINE.search(line):
            frame_time_samples.append(float(m.group(2)))

        if m := _RE_ACTIVE_SCENE.search(line):
            active_scene = m.group(1)
        if m := _RE_BENCH_ROOM.search(line):
            bench_room = m.group(1)
        if m := _RE_BENCH_ROOM_MISS.search(line):
            bench_room_missing = m.group(1)
        if _RE_BENCH_MENU_MAIN.search(line):
            bench_menu = "options"
        elif m := _RE_BENCH_MENU.search(line):
            bench_menu = m.group(1)
        if m := _RE_BENCH_MENU_MISS.search(line):
            bench_menu_missing = m.group(1)
        if m := _RE_RESULT_EXIT.search(line):
            exit_code = int(m.group(1))

        if m := _RE_TIME_FPS.search(line):
            fps_from_log = float(m.group(2))
        if m := _RE_STATS_WORK.search(line):
            work_p50_log = float(m.group(2))
            work_p99_log = float(m.group(3))
            work_max_log = float(m.group(4))
        if m := _RE_STATS_DRAWS.search(line):
            draw_calls_avg_log = float(m.group(2))
            draw_calls_max_log = int(m.group(3))
        if m := _RE_DISPLAY_DROPS.search(line):
            dropped_log = int(m.group(1))

        if m := _RE_MANAGED_EXC.search(line):
            msg = m.group(1).strip()
            # Normalize frame numbers so duplicate per-frame exceptions group cleanly.
            sig = re.sub(r"\[frame \d+ [^\]]*\]", "[frame *]", msg)
            if sig not in exception_counts:
                exceptions.append(sig)
            exception_counts[sig] = exception_counts.get(sig, 0) + 1
        elif line.startswith("E Debug    Caught exception"):
            sig = line.strip()
            if sig not in exception_counts:
                exceptions.append(sig)
            exception_counts[sig] = exception_counts.get(sig, 0) + 1

        # The radio menu draws a spectrum from the mixer even with muted output.
        if "SIGNALIS_FMOD CreateFsb5Clip returned null for Radio.bank#" in line:
            radio_bank_failures += 1
        if m := _RE_RENDER_SHOT_PASS.search(line):
            render_shots.append({
                "path": m.group(1),
                "width": int(m.group(2)),
                "height": int(m.group(3)),
            })
        elif m := _RE_RENDER_SHOT_FAIL.search(line):
            render_shot_failures.append(m.group(1).strip())

    log_profile_scopes.sort(key=lambda s: (-s["self_ms"], -s["total_ms"], s["name"]))

    out: dict[str, Any] = {
        "active_scene": active_scene,
        "bench_room": bench_room,
        "bench_room_missing": bench_room_missing,
        "bench_menu": bench_menu,
        "bench_menu_missing": bench_menu_missing,
        "exit_code": exit_code,
        "exception_count": sum(exception_counts.values()),
        "unique_exceptions": exceptions[:20],
        "render_shots": render_shots,
        "render_shot_failures": render_shot_failures,
        "radio_bank_failures": radio_bank_failures,
        "top_profile_scopes": log_profile_scopes[:top_n],
    }

    if fps_from_log is not None:
        out["fps"] = round(fps_from_log, 2)
    if work_p50_log is not None:
        out["p50_work_ms"] = round(work_p50_log, 2)
        out["p99_work_ms"] = round(work_p99_log or 0.0, 2)
        out["max_work_ms"] = round(work_max_log or 0.0, 2)
    if draw_calls_avg_log is not None:
        out["draw_calls_avg"] = round(draw_calls_avg_log, 1)
        out["draw_calls_max"] = draw_calls_max_log
    if dropped_log is not None:
        out["dropped_frames"] = dropped_log

    if frame_time_samples and "fps" not in out:
        avg_ms = sum(frame_time_samples) / len(frame_time_samples)
        out["avg_frame_ms"] = round(avg_ms, 2)
        out["p50_frame_ms"] = round(_quantile(frame_time_samples, 0.50), 2)
        out["p95_frame_ms"] = round(_quantile(frame_time_samples, 0.95), 2)
        out["p99_frame_ms"] = round(_quantile(frame_time_samples, 0.99), 2)
        out["max_frame_ms"] = round(max(frame_time_samples), 2)
        if avg_ms > 0:
            out["fps"] = round(1000.0 / avg_ms, 2)

    if profile_summary_lines:
        out["profile_summaries"] = profile_summary_lines

    return out


def _shot_frames_from_run_txt(run_dir: Path) -> tuple[int, ...]:
    run_txt = run_dir / "run.txt"
    if not run_txt.is_file():
        return ()
    m = re.search(r"RADICAL_RENDER_SHOT=([0-9,]+)", run_txt.read_text(encoding="utf-8", errors="replace"))
    if not m:
        return ()
    return tuple(int(x) for x in m.group(1).split(",") if x.isdigit())


def parse_run_directory(
    run_dir: Path,
    *,
    window: tuple[int, int] | None = None,
    shot_frames: tuple[int, ...] = (),
    top_n: int = 8,
) -> dict[str, Any]:
    """Combine radical.log, frames.tsv, profile.tsv, and timings.json from a single run folder."""
    result: dict[str, Any] = {"run_dir": str(run_dir)}

    log_path = run_dir / "radical.log"
    if log_path.is_file():
        log_data = parse_radical_log(log_path.read_text(encoding="utf-8", errors="replace"), top_n=top_n)
        result.update(log_data)

    shots = shot_frames or _shot_frames_from_run_txt(run_dir)
    tsv_path = run_dir / "frames.tsv"
    if tsv_path.is_file():
        frames_data = parse_frames_metrics(tsv_path, window=window, shot_frames=shots)
        if frames_data.get("frame_count", 0) > 0:
            result.update(frames_data)

    prof_path = run_dir / "profile.tsv"
    if prof_path.is_file():
        tsv_scopes = parse_profile_tsv(prof_path, top_n=top_n)
        if tsv_scopes:
            result["top_profile_scopes"] = tsv_scopes

    window_path = run_dir / "profile-window.tsv"
    if window_path.is_file() and result.get("window_complete"):
        measured = parse_profile_window(window_path, result["frames_range"], top_n)
        if measured:
            result["profile_window"] = measured

    timings_path = run_dir / "timings.json"
    if timings_path.is_file():
        try:
            timings = json.loads(timings_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            timings = None
        if isinstance(timings, dict):
            result["run_id"] = timings.get("run_id")
            metrics = timings.get("metrics") or {}
            phases = metrics.get("phases")
            if isinstance(phases, dict):
                result["phases"] = phases
            if "fps" not in result and isinstance(metrics.get("fps"), (int, float)):
                result["fps"] = round(float(metrics["fps"]), 2)
            stutter = metrics.get("stutter") or {}
            if "dropped_frames" not in result and isinstance(stutter.get("dropped"), (int, float)):
                result["dropped_frames"] = int(round(stutter["dropped"]))

    return result


def find_latest_backbuffer_shot(search_dir: Path, preferred_frame: int | None = None) -> Path | None:
    """Find the backbuffer screenshot PNG in `search_dir` (exact preferred frame first, else highest frame)."""
    if preferred_frame is not None:
        exact = search_dir / f"shot-{preferred_frame}-backbuffer.png"
        if exact.is_file():
            return exact

    candidates: list[tuple[int, Path]] = []
    if search_dir.is_dir():
        for p in search_dir.glob("shot-*-backbuffer.png"):
            m = re.fullmatch(r"shot-(\d+)-backbuffer\.png", p.name)
            frame_num = int(m.group(1)) if m else -1
            candidates.append((frame_num, p))
    if not candidates:
        return None
    candidates.sort(key=lambda item: (item[0], item[1].stat().st_mtime))
    return candidates[-1][1]


def find_latest_console_subdir(case_dir: Path) -> Path | None:
    if not case_dir.is_dir():
        return None
    subs = [p for p in case_dir.iterdir() if p.is_dir() and p.name.endswith("-console")]
    if not subs:
        return None
    subs.sort(key=lambda p: (p.name, p.stat().st_mtime))
    return subs[-1]


# ---- Dynamic helpers for Radical & port.py ----

def _load_module_from_path(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"Cannot load module {name} from {path}")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _load_locate():
    scripts_dir = str(ROOT / "scripts")
    if scripts_dir not in sys.path:
        sys.path.insert(0, scripts_dir)
    import locate  # type: ignore
    return locate


def _load_port():
    root_str = str(ROOT)
    if root_str not in sys.path:
        sys.path.insert(0, root_str)
    import port  # type: ignore
    return port


# ---- Subcommand: list ----

def format_case_table(cases: list[BenchCase]) -> str:
    headers = ("#", "case", "tags", "scene", "env (room / menu)", "notes")
    rows: list[tuple[str, ...]] = []
    for idx, c in enumerate(cases, start=1):
        env_parts = []
        if c.effective_room_env:
            env_parts.append(f"ROOM={c.effective_room_env}")
        if c.menu:
            env_parts.append(f"MENU={c.menu}")
        env_str = ", ".join(env_parts) if env_parts else "-"
        rows.append((
            str(idx),
            c.name,
            ",".join(c.tags),
            c.scene,
            env_str,
            c.notes,
        ))
    widths = [max(len(h), *(len(r[i]) for r in rows)) for i, h in enumerate(headers)] if rows else [len(h) for h in headers]
    sep = "  "
    lines = [
        sep.join(h.ljust(widths[i]) for i, h in enumerate(headers)).rstrip(),
        sep.join("-" * widths[i] for i in range(len(headers))).rstrip(),
    ]
    for r in rows:
        lines.append(sep.join(r[i].ljust(widths[i]) for i, h in enumerate(headers)).rstrip())
    return "\n".join(lines)


def cmd_list(args: argparse.Namespace) -> int:
    selected = select_cases(args.cases, args.tag)
    if args.json:
        payload = [
            {
                "name": c.name,
                "scene": c.scene,
                "room": c.room,
                "room_env": c.effective_room_env,
                "menu": c.menu,
                "tags": list(c.tags),
                "notes": c.notes,
                "env": c.bench_env(),
            }
            for c in selected
        ]
        print(json.dumps(payload, indent=2))
        return 0
    print(format_case_table(selected))
    print(f"\nTotal: {len(selected)} case(s) | Tags: {', '.join(sorted(VALID_TAGS))}")
    return 0


# ---- Subcommand: pc ----

def replay_inputs(trace: Path, frames: int) -> tuple[str, bytes, str]:
    """Extract only the initial RNG state and Update clock from a Unity observation log."""
    raw = trace.read_bytes()
    rows = (json.loads(line) for line in raw.decode("utf-8-sig").splitlines())
    setup = next(rows, None)
    if not isinstance(setup, dict) or setup.get("phase") != "setup" or setup.get("frame") != 0:
        raise ValueError(f"{trace} must begin with setup at frame zero")
    words = setup.get("rng")
    if (not isinstance(words, list) or len(words) != 4
            or not all(isinstance(w, str) and re.fullmatch(r"[a-fA-F0-9]{8}", w) for w in words)
            or not any(int(w, 16) for w in words)):
        raise ValueError(f"{trace} has invalid startup random state")
    clock = []
    previous = 0.0
    for row in rows:
        if not isinstance(row, dict) or row.get("phase") not in ("fixed", "update", "end"):
            raise ValueError(f"{trace} has unexpected observation")
        if row["phase"] != "update":
            continue
        frame = len(clock) + 1
        delta, time = row.get("unscaled"), row.get("unscaledTime")
        if (type(row.get("frame")) is not int or row["frame"] != frame
                or not all(type(v) in (int, float) and 0 <= v <= 3.40282346e38 for v in (delta, time))
                or time < previous):
            raise ValueError(f"{trace} has invalid clock at Update {frame}")
        clock.append(f"{frame} {delta} {time}\n")
        previous = time
    if len(clock) < frames:
        raise ValueError(f"{trace} has only {len(clock)} Updates for {frames} frames")
    return ",".join(words), "".join(clock[:frames]).encode("ascii"), hashlib.sha256(raw).hexdigest()


def build_pc_env(
    case: BenchCase,
    *,
    case_dir: Path,
    shot_frame: int,
    width: int = VITA_WIDTH,
    height: int = VITA_HEIGHT,
    profile: int = 1,
    capture_hz: int | None = None,
    capture_from_update: bool = False,
    base_env: dict[str, str] | None = None,
    fmod_events: Path | None = None,
) -> dict[str, str]:
    """Construct the clean environment for a PC Radical benchmark run."""
    src = os.environ if base_env is None else base_env
    env = {
        k: v for k, v in src.items()
        if not k.upper().startswith("RADICAL_GAME_BENCH_")
        and not k.upper().startswith("SIGNALIS_BENCH_")
    }
    env["RADICAL_WINDOW"] = "hidden"
    env["RADICAL_AUDIO"] = (
        "null" if capture_from_update else _load_port().hidden_audio(env.get("RADICAL_AUDIO", ""))
    )
    env["RADICAL_FIXED_DT"] = "1" if capture_hz is None else str(capture_hz)
    env["RADICAL_FIXED_DT_AFTER_UPDATE"] = "1" if capture_from_update else "0"
    if capture_from_update:
        env["RADICAL_STATE_HASH"] = "1"
        env["RADICAL_STATE_HASH_DETAIL"] = f"0,{shot_frame}"
    env["RADICAL_FIXED_DISPLAY"] = f"{width}x{height}"
    env["RADICAL_FRAMES"] = "1"
    env["RADICAL_PROFILE"] = "1" if profile else "0"
    env["RADICAL_SYSTEM_LANGUAGE"] = "English"
    env["RADICAL_RENDER_SHOT"] = str(shot_frame)
    env["RADICAL_RENDER_PROBE_DIR"] = str(case_dir.resolve())
    if fmod_events is not None and fmod_events.is_file():
        env.setdefault("SIGNALIS_FMOD_EVENTS", str(fmod_events.resolve()))
    env.update(case.bench_env())
    return env


def cmd_pc(args: argparse.Namespace) -> int:
    selected = select_cases(args.cases, args.tag)
    if not selected:
        print("No cases matched the selection.", file=sys.stderr)
        return 1

    width, height = parse_size_spec(args.size)
    frames = args.frames
    if not 1 <= frames <= 2147483647:
        raise ValueError("--frames must be between 1 and 2147483647")
    if args.capture_hz is not None and args.capture_hz <= 1:
        raise ValueError("--capture-hz must be an integer greater than 1")
    shot_frame = args.shot_frame if args.shot_frame is not None else default_shot_frame(frames)
    if args.unity_update_frame is not None:
        if args.capture_hz is None:
            raise ValueError("--unity-update-frame requires --capture-hz")
        if not 2 <= args.unity_update_frame <= frames:
            raise ValueError("--unity-update-frame must be between 2 and --frames")
        # Update reads Time.frameCount starting at 1. Render and state dumps start at 0.
        shot_frame = args.unity_update_frame - 1
    window = parse_window_spec(args.window) if args.window else default_window(frames)

    replays = {}
    if args.replay_traces is not None:
        if args.unity_update_frame is None:
            raise ValueError("--replay-traces requires --unity-update-frame and --capture-hz")
        for case in selected:
            replays[case.name] = replay_inputs(args.replay_traces / case.name / "trace.jsonl", frames)

    locate = _load_locate()
    port = _load_port()
    engine = locate.radical(needs=("pipeline", "run_harness"), exe=True)
    game = (args.game or port.installed_game()).resolve()
    port.verified_assembly(engine, game)

    out_root = Path(args.out).resolve()
    out_root.mkdir(parents=True, exist_ok=True)

    results: dict[str, Any] = {}
    failures = 0

    for idx, case in enumerate(selected, start=1):
        case_dir = out_root / case.name
        case_dir.mkdir(parents=True, exist_ok=True)
        for stale in case_dir.glob("shot-*-backbuffer.png"):
            stale.unlink(missing_ok=True)
        for name in ("screenshot.png", "bodypose.txt", "bodies.txt"):
            (case_dir / name).unlink(missing_ok=True)

        env = build_pc_env(
            case,
            case_dir=case_dir,
            shot_frame=shot_frame,
            width=width,
            height=height,
            profile=args.profile,
            capture_hz=args.capture_hz,
            capture_from_update=args.unity_update_frame is not None,
            fmod_events=port.FMOD_EVENTS,
        )
        trace_sha = None
        if case.name in replays:
            initial, clock, trace_sha = replays[case.name]
            clock_file = case_dir / "clock.tsv"
            clock_file.write_bytes(clock)
            env["RADICAL_INITIAL_RANDOM_STATE"] = initial
            env["RADICAL_UNSCALED_TRACE"] = str(clock_file)
        clock_path = env.get("RADICAL_UNSCALED_TRACE")
        clock_sha = hashlib.sha256(Path(clock_path).read_bytes()).hexdigest() if clock_path else None
        print(f"[{idx}/{len(selected)}] PC {case.name} (scene={case.scene}, room={case.effective_room_env or '-'}, menu={case.menu or '-'})...", flush=True)
        rc = port.run(engine, game, frames, work=case_dir, env=env, capture_hz=args.capture_hz)

        run_dir = case_dir / "run"
        metrics = parse_run_directory(
            run_dir if run_dir.is_dir() else case_dir,
            window=window,
            shot_frames=(shot_frame,),
        )
        shot = find_latest_backbuffer_shot(case_dir, preferred_frame=shot_frame)
        if args.unity_update_frame is not None and (not shot or shot.name != f"shot-{shot_frame}-backbuffer.png"):
            raise ValueError(f"{case.name} missing requested Radical shot {shot_frame}")
        screenshot_path: str | None = None
        if shot is not None:
            canonical = case_dir / "screenshot.png"
            shutil.copy2(shot, canonical)
            screenshot_path = str(canonical)

        entry = {
            "case": case.name,
            "platform": "pc",
            "scene": case.scene,
            "room": case.room,
            "room_env": case.effective_room_env,
            "menu": case.menu,
            "tags": list(case.tags),
            "frames": frames,
            "capture_hz": args.capture_hz,
            "initial_random_state": env.get("RADICAL_INITIAL_RANDOM_STATE"),
            "replay_trace_sha256": trace_sha,
            "unscaled_clock_sha256": clock_sha,
            "unity_update_frame": args.unity_update_frame,
            "shot_frame": shot_frame,
            "resolution": f"{width}x{height}",
            "returncode": rc,
            "screenshot": screenshot_path,
            "raw_shot": str(shot) if shot else None,
            **metrics,
        }
        (case_dir / "metrics.json").write_text(json.dumps(entry, indent=2) + "\n", encoding="utf-8")
        results[case.name] = entry

        if rc != 0:
            failures += 1
        fps_str = f"{entry['fps']:.1f} fps" if isinstance(entry.get("fps"), (int, float)) else "n/a"
        avg_str = f"{entry['avg_frame_ms']:.1f}ms" if isinstance(entry.get("avg_frame_ms"), (int, float)) else "n/a"
        shot_status = "shot=OK" if shot else "shot=MISSING"
        print(
            f"  -> rc={rc} {fps_str} avg={avg_str} exc={entry.get('exception_count', 0)} {shot_status}",
            flush=True,
        )

    summary = {
        "platform": "pc",
        "generated_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "frames": frames,
        "capture_hz": args.capture_hz,
        "unity_update_frame": args.unity_update_frame,
        "shot_frame": shot_frame,
        "window": f"{window[0]}-{window[1]}",
        "resolution": f"{width}x{height}",
        "profile": bool(args.profile),
        "cases": results,
    }
    summary_path = out_root / "summary.json"
    summary_path.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(f"PC suite summary: {summary_path} ({len(selected) - failures}/{len(selected)} exited 0)", flush=True)
    return 0 if failures == 0 else 1


# ---- Subcommand: vita ----

def _already_holding_vita_lock(env: dict[str, str] | None = None) -> bool:
    env = os.environ if env is None else env
    for key in ("RADICAL_LOCKS", "RUB_LOCKS"):
        val = env.get(key, "")
        tokens = {t.strip() for t in re.split(r"[\s,;]+", val) if t.strip()}
        if "vita-device" in tokens:
            return True
    return False


def build_vita_run_cmd(
    *,
    radical_root: Path,
    host: str,
    vpk: Path,
    case_out: Path,
    case: BenchCase,
    frames: int,
    shot_frame: int,
    window: tuple[int, int],
    profile: int,
    deploy_mode: str,
    data_path: str = DEFAULT_VITA_DATA,
    schemas_path: str = DEFAULT_VITA_SCHEMAS,
    screen: str = "off",
    seconds: int = 600,
    height_fog: int | None = None,
) -> list[str]:
    """Build the exact Radical tools/vita-console/run.py command line for a case."""
    run_py = radical_root / "tools" / "vita-console" / "run.py"
    cmd = [
        sys.executable,
        "-I",
        str(run_py),
        "--host",
        host,
        "game",
        "--vpk",
        str(vpk.resolve()),
        "--out",
        str(case_out.resolve()),
        "--frames",
        str(frames),
        "--seconds",
        str(seconds),
        "--window",
        f"{window[0]}-{window[1]}",
        "--screen",
        screen,
        "--deploy",
        deploy_mode,
    ]
    if deploy_mode == "none":
        cmd.append("--no-install")

    envs = [
        f"RADICAL_DATA={data_path}",
        f"RADICAL_SCHEMAS={schemas_path}",
        f"RADICAL_PROFILE={1 if profile else 0}",
        f"RADICAL_RENDER_SHOT={shot_frame}",
    ]
    if profile and window[0] > 0:
        envs.append(f"RADICAL_PROFILE_WINDOW={window[0]}-{window[1]}")
    if height_fog is not None:
        if type(height_fog) is not int or not 0 <= height_fog <= 7:
            raise ValueError("--height-fog must be an integer from 0 to 7")
        envs.append(f"RADICAL_GAME_HEIGHT_FOG={height_fog}")
    for k, v in case.bench_env().items():
        pair = f"{k}={v}"
        if not VITA_ENV_RE.fullmatch(pair):
            raise ValueError(f"Vita console env rejected by run.py syntax: {pair!r}")
        envs.append(pair)

    for pair in envs:
        cmd.extend(["--env", pair])
    return cmd


def build_vita_lock_cmd(
    *,
    radical_root: Path,
    holder: str,
    wait_seconds: int,
    inner_cmd: list[str],
) -> list[str]:
    lock_py = radical_root / "tools" / "vita-console" / "lock.py"
    return [
        sys.executable,
        "-I",
        str(lock_py),
        "run",
        "vita-device",
        holder,
        "--wait",
        str(wait_seconds),
        "--",
        *inner_cmd,
    ]


def _resolve_vita_host(device_mod: Any, requested_host: str | None) -> str:
    if requested_host:
        return requested_host.strip()
    table = device_mod.devices()
    if not table:
        raise RuntimeError(
            "No PS Vita consoles configured in Radical's local config; "
            "configure one (see Radical docs/local-config.md) or pass --host."
        )
    primary = [h for h, (_, only_while_held) in table.items() if only_while_held is None]
    if len(primary) == 1:
        return primary[0]
    if len(table) == 1:
        return next(iter(table))
    raise RuntimeError(
        f"Multiple Vita consoles configured ({', '.join(sorted(table))}); pass --host explicitly."
    )


def _height_fog_metrics(run_dir: Path, case: BenchCase, requested: int) -> dict[str, Any]:
    log = run_dir / "radical.log"
    text = log.read_text(encoding="utf-8", errors="replace") if log.is_file() else ""
    markers = re.findall(r"SIGNALIS_BENCH: height fog (.*)", text)
    result: dict[str, Any] = {"height_fog_requested": requested}
    if len(markers) != 1:
        result["height_fog_error"] = f"expected one height fog marker, found {len(markers)}"
        return result
    match = re.fullmatch(r"layers=(\d+) active=(\d+) split=([01])\s*", markers[0])
    if not match:
        result["height_fog_error"] = "invalid height fog marker"
        return result
    layers, active, split = map(int, match.groups())
    result.update(height_fog_layers=layers, height_fog_active=active, height_fog_split=split)
    expected_room = FOG_ROOMS.get(case.name)
    if layers != requested:
        result["height_fog_error"] = f"requested {requested} height fog layers, observed {layers}"
    elif expected_room and (
        text.count("SIGNALIS_BENCH: activated room ") != 1
        or f"SIGNALIS_BENCH: activated room '{expected_room}' (RoomComp=True)" not in text
    ):
        result["height_fog_error"] = f"expected exactly one room activation for {expected_room}"
    elif (expected_room or requested == 0) and active != int(requested > 0):
        result["height_fog_error"] = f"expected {int(requested > 0)} active height fog stacks, observed {active}"
    return result


def cmd_vita(args: argparse.Namespace, raw_argv: list[str]) -> int:
    selected = select_cases(args.cases, args.tag, extra_cases=VITA_FOG_CASES)
    if not selected:
        print("No cases matched the selection.", file=sys.stderr)
        return 1

    frames = args.frames
    if frames < 1:
        raise ValueError("--frames must be >= 1")
    shot_frame = args.shot_frame if args.shot_frame is not None else default_shot_frame(frames)
    window = parse_window_spec(args.window) if args.window else default_window(frames)

    vpk = Path(args.vpk).resolve()
    if not vpk.is_file():
        raise FileNotFoundError(f"Vita VPK not found: {vpk} (build it first with scripts/vita/build.py)")

    locate = _load_locate()
    radical_root = locate.radical(needs=("pipeline", "vita_target"), exe=False)
    device_mod = _load_module_from_path(
        "radical_vita_device",
        radical_root / "tools" / "vita-console" / "device.py",
    )
    host = _resolve_vita_host(device_mod, args.host)

    # Acquire Radical's vita-device lock once for the entire suite so nothing disturbs the console
    # between --install-first and subsequent --no-install cases.
    if not _already_holding_vita_lock():
        holder = args.holder or f"room_suite: SIGNALIS ({len(selected)} case(s))"
        lock_env = device_mod.wrapper_env(host)
        inner = [sys.executable, "-I", str(Path(__file__).resolve()), *raw_argv]
        lock_cmd = build_vita_lock_cmd(
            radical_root=radical_root,
            holder=holder,
            wait_seconds=args.wait,
            inner_cmd=inner,
        )
        return subprocess.run(lock_cmd, env=lock_env).returncode

    out_root = Path(args.out).resolve()
    out_root.mkdir(parents=True, exist_ok=True)

    results: dict[str, Any] = {}
    failures = 0

    for idx, case in enumerate(selected, start=1):
        case_dir = out_root / case.name
        case_dir.mkdir(parents=True, exist_ok=True)

        if args.no_install:
            deploy_mode = "none"
        elif idx == 1:
            deploy_mode = "full" if args.install_first else "auto"
        else:
            deploy_mode = "none"

        cmd = build_vita_run_cmd(
            radical_root=radical_root,
            host=host,
            vpk=vpk,
            case_out=case_dir,
            case=case,
            frames=frames,
            shot_frame=shot_frame,
            window=window,
            profile=args.profile,
            deploy_mode=deploy_mode,
            data_path=args.data,
            schemas_path=args.schemas,
            screen=args.screen,
            seconds=args.seconds,
            height_fog=args.height_fog,
        )
        print(
            f"[{idx}/{len(selected)}] VITA {case.name} (deploy={deploy_mode}, scene={case.scene}, "
            f"room={case.effective_room_env or '-'}, menu={case.menu or '-'})...",
            flush=True,
        )
        proc = subprocess.run(cmd)
        rc = proc.returncode

        run_dir = find_latest_console_subdir(case_dir) or case_dir
        metrics = parse_run_directory(run_dir, window=window, shot_frames=(shot_frame,))
        if args.height_fog is not None:
            metrics.update(_height_fog_metrics(run_dir, case, args.height_fog))
            if "height_fog_error" in metrics:
                print(f"  {case.name}: {metrics['height_fog_error']}", file=sys.stderr)
        shot = find_latest_backbuffer_shot(run_dir, preferred_frame=shot_frame)
        screenshot_path: str | None = None
        if shot is not None:
            canonical = case_dir / "screenshot.png"
            shutil.copy2(shot, canonical)
            screenshot_path = str(canonical)

        entry = {
            "case": case.name,
            "platform": "vita",
            "scene": case.scene,
            "room": case.room,
            "room_env": case.effective_room_env,
            "menu": case.menu,
            "tags": list(case.tags),
            "frames": frames,
            "shot_frame": shot_frame,
            "resolution": f"{VITA_WIDTH}x{VITA_HEIGHT}",
            "returncode": rc,
            "screenshot": screenshot_path,
            "raw_shot": str(shot) if shot else None,
            **metrics,
        }
        (case_dir / "metrics.json").write_text(json.dumps(entry, indent=2) + "\n", encoding="utf-8")
        results[case.name] = entry

        if rc != 0 or "height_fog_error" in metrics:
            failures += 1
        fps_str = f"{entry['fps']:.1f} fps" if isinstance(entry.get("fps"), (int, float)) else "n/a"
        p95_str = f"{entry['p95_frame_ms']:.1f}ms" if isinstance(entry.get("p95_frame_ms"), (int, float)) else "n/a"
        drops_str = str(entry.get("dropped_frames", "n/a"))
        draws_str = str(entry.get("draw_calls_avg", "n/a"))
        shot_status = "shot=OK" if shot else "shot=MISSING"
        print(
            f"  -> rc={rc} {fps_str} p95={p95_str} drops={drops_str} draws={draws_str} "
            f"exc={entry.get('exception_count', 0)} {shot_status}",
            flush=True,
        )

    summary = {
        "platform": "vita",
        "generated_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "frames": frames,
        "shot_frame": shot_frame,
        "window": f"{window[0]}-{window[1]}",
        "resolution": f"{VITA_WIDTH}x{VITA_HEIGHT}",
        "profile": bool(args.profile),
        "cases": results,
    }
    summary_path = out_root / "summary.json"
    summary_path.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    status = "passed" if args.height_fog is not None else "exited 0"
    print(f"Vita suite summary: {summary_path} ({len(selected) - failures}/{len(selected)} {status})", flush=True)
    return 0 if failures == 0 else 1


# ---- Subcommand: compare ----

def _import_pillow():
    try:
        from PIL import Image, ImageChops, ImageDraw, ImageFont, ImageStat
    except ImportError as exc:
        raise RuntimeError(
            "Pillow is required for `compare` (install with `pip install pillow`)."
        ) from exc
    return Image, ImageChops, ImageDraw, ImageFont, ImageStat


def find_case_screenshot(root: Path | None, case_name: str) -> Path | None:
    """Locate a case screenshot inside a suite output folder or flat PNG drop folder."""
    if root is None or not root.is_dir():
        return None

    flat = root / f"{case_name}.png"
    if flat.is_file():
        return flat

    case_dir = root / case_name
    if case_dir.is_dir():
        canonical = case_dir / "screenshot.png"
        if canonical.is_file():
            return canonical
        shot = find_latest_backbuffer_shot(case_dir)
        if shot is not None:
            return shot
        console_sub = find_latest_console_subdir(case_dir)
        if console_sub is not None:
            shot = find_latest_backbuffer_shot(console_sub)
            if shot is not None:
                return shot

    # Fallback for prefixed bench folders such as bench6-<case>/<timestamp>-console/shot-*.png
    for cand in sorted(root.glob(f"*-{case_name}")):
        if not cand.is_dir():
            continue
        console_sub = find_latest_console_subdir(cand)
        if console_sub is not None:
            shot = find_latest_backbuffer_shot(console_sub)
            if shot is not None:
                return shot
    return None


def load_case_metrics(root: Path | None, case_name: str, *, strict: bool = False) -> dict[str, Any]:
    """Load per-case perf metrics from summary.json, metrics.json, or raw run artifacts."""
    if root is None or not root.is_dir():
        return {}

    case_dir = root / case_name
    metrics = None
    for path in (root / "summary.json", case_dir / "metrics.json"):
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
            if path.name == "summary.json":
                if not isinstance(data, dict) or not isinstance(data.get("cases"), dict):
                    raise ValueError("expected a cases object")
                if case_name not in data["cases"]:
                    continue
                data = data["cases"][case_name]
            if not isinstance(data, dict):
                raise ValueError("expected a case object")
        except FileNotFoundError:
            continue
        except (OSError, ValueError) as exc:
            if strict:
                raise ValueError(f"invalid {path.name} ({exc})") from exc
            continue
        if not strict:
            return data
        # Never let a summary hide a failed or stale per-case capture.
        if metrics is None:
            metrics = data
        else:
            for key in ("shot_frame", "unity_update_frame", "capture_hz", "radio_bank_failures",
                        "returncode", "exit_code", "bench_room_missing",
                        "bench_menu_missing", "active_scene", "case", "platform", "scene", "room_env", "menu"):
                if key in data and key in metrics and (
                        type(data[key]) is not type(metrics[key]) or data[key] != metrics[key]):
                    raise ValueError(f"conflicting {key} in summary.json and metrics.json")
            metrics.update(data)
    if metrics is not None:
        return metrics

    if case_dir.is_dir():
        for sub in (find_latest_console_subdir(case_dir), case_dir / "run", case_dir):
            if sub is not None and sub.is_dir() and ((sub / "frames.tsv").is_file() or (sub / "radical.log").is_file()):
                return parse_run_directory(sub)

    for cand in sorted(root.glob(f"*-{case_name}")):
        if cand.is_dir():
            console_sub = find_latest_console_subdir(cand)
            if console_sub is not None:
                return parse_run_directory(console_sub)
    return {}


def _load_rgb_image(path: Path, size: tuple[int, int]):
    Image, _, _, _, _ = _import_pillow()
    with Image.open(path) as raw:
        img = raw.convert("RGB")
    if img.size != size:
        resampling = getattr(Image, "Resampling", Image)
        img = img.resize(size, resampling.BILINEAR)
    return img


def image_stats(img, *, oracle: bool = False) -> dict[str, Any]:
    _, _, _, _, ImageStat = _import_pillow()
    stat = ImageStat.Stat(img)
    r, g, b = stat.mean[0], stat.mean[1], stat.mean[2]
    luma = 0.2126 * r + 0.7152 * g + 0.0722 * b
    stats = {
        "mean_rgb": [round(r, 2), round(g, 2), round(b, 2)],
        "mean_luma": round(luma, 2),
        "is_black": luma < BLACK_LUMA_THRESHOLD,
    }
    if oracle:
        # The title logo occupies just over 1% of an otherwise dark frame.
        histogram = img.convert("L").histogram()
        stats["lit_pct"] = 100 * sum(histogram[25:]) / sum(histogram)
        stats["is_black"] = stats["is_black"] and stats["lit_pct"] < 0.1
    return stats


def compare_image_pair(img_a, img_b, *, diff_gain: float = 4.0, oracle: bool = False) -> tuple[dict[str, Any], Any]:
    """Compare two same-size RGB PIL images and return (metrics_dict, boosted_abs_diff_image)."""
    _, ImageChops, _, _, ImageStat = _import_pillow()
    if img_a.size != img_b.size:
        raise ValueError(f"Image sizes must match: {img_a.size} != {img_b.size}")

    stat_a = ImageStat.Stat(img_a)
    stat_b = ImageStat.Stat(img_b)
    luma_a = 0.2126 * stat_a.mean[0] + 0.7152 * stat_a.mean[1] + 0.0722 * stat_a.mean[2]
    luma_b = 0.2126 * stat_b.mean[0] + 0.7152 * stat_b.mean[1] + 0.0722 * stat_b.mean[2]

    diff = ImageChops.difference(img_a, img_b)
    stat_d = ImageStat.Stat(diff)
    mae = sum(stat_d.mean[:3]) / 3.0
    mse = sum(v * v for v in stat_d.rms[:3]) / 3.0
    rmse = math.sqrt(mse)
    psnr_db = None if rmse == 0.0 else round(20.0 * math.log10(255.0 / rmse), 2)
    max_abs = max(hi for _, hi in stat_d.extrema[:3])

    gain = float(diff_gain)
    lut = [min(255, int(round(i * gain))) for i in range(256)]
    diff_vis = diff.point(lut * 3)

    metrics = {
        "mae": mae if oracle else round(mae, 3),
        "rmse": round(rmse, 3),
        "psnr_db": psnr_db,
        "identical": rmse == 0.0,
        "delta_luma": round(luma_b - luma_a, 2),
        "delta_rgb": [
            round(stat_b.mean[0] - stat_a.mean[0], 2),
            round(stat_b.mean[1] - stat_a.mean[1], 2),
            round(stat_b.mean[2] - stat_a.mean[2], 2),
        ],
        "max_abs_diff": int(max_abs),
    }
    if oracle:
        metrics["pct_over_24"] = gate.pct_over_24(diff)
    return metrics, diff_vis


def _fmt_num(val: Any, digits: int = 1, suffix: str = "") -> str:
    if isinstance(val, (int, float)) and not isinstance(val, bool):
        return f"{val:.{digits}f}{suffix}"
    return "-"


def _fmt_psnr(pair: dict[str, Any] | None) -> str:
    if not pair:
        return "-"
    if pair.get("identical"):
        return "inf"
    val = pair.get("psnr_db")
    return f"{val:.1f}" if isinstance(val, (int, float)) else "-"


def _make_placeholder_tile(size: tuple[int, int], label: str, *, bg=(28, 28, 34)):
    Image, _, ImageDraw, ImageFont, _ = _import_pillow()
    tile = Image.new("RGB", size, bg)
    draw = ImageDraw.Draw(tile)
    font = ImageFont.load_default()
    draw.rectangle([0, 0, size[0] - 1, size[1] - 1], outline=(72, 72, 84), width=1)
    draw.text((12, size[1] // 2 - 6), label, fill=(170, 170, 185), font=font)
    return tile


def build_contact_sheet(
    rows: list[dict[str, Any]],
    *,
    has_unity: bool,
    out_path: Path,
    tile_size: tuple[int, int] = (480, 272),
    diff_gain: float = 4.0,
) -> Path:
    """Render a side-by-side visual contact sheet PNG: PC | Vita (| Unity) | AbsDiff(Nx)."""
    Image, _, ImageDraw, ImageFont, _ = _import_pillow()
    font = ImageFont.load_default()

    tw, th = tile_size
    pad = 10
    header_h = 34
    row_label_h = 26
    cols = ["PC Radical", "PS Vita", f"AbsDiff ({diff_gain:g}x)"]
    if has_unity:
        cols = ["PC Radical", "PS Vita", "Original Unity", f"AbsDiff PC-Vita ({diff_gain:g}x)"]
    targets = rows[0]["gate"]["targets"] if rows and "gate" in rows[0] else []
    if targets:
        cols = ["Unity"] + [t.upper() for t in targets] + [
            f"AbsDiff Unity-{t.upper()} ({diff_gain:g}x)" for t in targets]

    num_cols = len(cols)
    sheet_w = pad + num_cols * (tw + pad)
    sheet_h = header_h + max(1, len(rows)) * (row_label_h + th + pad) + pad

    sheet = Image.new("RGB", (sheet_w, sheet_h), (16, 17, 22))
    draw = ImageDraw.Draw(sheet)

    # Top column header bar
    draw.rectangle([0, 0, sheet_w, header_h - 1], fill=(28, 31, 40))
    for ci, col_title in enumerate(cols):
        x = pad + ci * (tw + pad)
        draw.text((x + 6, 10), col_title, fill=(235, 238, 245), font=font)

    resampling = getattr(Image, "Resampling", Image)
    y = header_h + pad // 2
    for row in rows:
        # Row status header
        flags = row.get("flags") or []
        is_warn = any(f.startswith("BLACK") or f in ("EXC", "GATE_FAIL") for f in flags)
        bar_bg = (58, 24, 28) if is_warn else (26, 29, 38)
        draw.rectangle([pad, y, sheet_w - pad, y + row_label_h - 2], fill=bar_bg)

        pc_fps = _fmt_num((row.get("pc_metrics") or {}).get("fps"), 1, "fps")
        vita_fps = _fmt_num((row.get("vita_metrics") or {}).get("fps"), 1, "fps")
        pv = row.get("pc_vs_vita")
        if pv:
            diff_txt = (
                f"MAE={pv['mae']:.2f} RMSE={pv['rmse']:.2f} "
                f"PSNR={_fmt_psnr(pv)}dB dLuma={pv['delta_luma']:+.1f}"
            )
        else:
            diff_txt = "no PC/Vita pair"
        if targets:
            diff_txt = "PASS" if row["gate"]["passed"] else ", ".join(row["gate"]["failures"])
        flag_txt = f"  [{' '.join(flags)}]" if flags else ""
        title_line = f"{row['case']}  |  PC: {pc_fps}  Vita: {vita_fps}  |  {diff_txt}{flag_txt}"
        text_color = (255, 195, 195) if is_warn else (225, 232, 242)
        draw.text((pad + 8, y + 7), title_line, fill=text_color, font=font)

        tile_y = y + row_label_h
        if targets:
            keys = ["unity", *targets] + ["diff_" + t for t in targets]
            tiles = [row.get("_" + k + "_img") or _make_placeholder_tile(tile_size, k + ": missing")
                     for k in keys]
        else:
            tiles = [
                row.get("_pc_img") or _make_placeholder_tile(tile_size, "PC: missing"),
                row.get("_vita_img") or _make_placeholder_tile(tile_size, "Vita: missing"),
            ]
            if has_unity:
                tiles.append(row.get("_unity_img") or _make_placeholder_tile(tile_size, "Unity: not provided"))
            tiles.append(row.get("_diff_img") or _make_placeholder_tile(tile_size, "AbsDiff: n/a"))

        for ci, img in enumerate(tiles):
            x = pad + ci * (tw + pad)
            resized = img if img.size == tile_size else img.resize(tile_size, resampling.BILINEAR)
            sheet.paste(resized, (x, tile_y))
            draw.rectangle([x, tile_y, x + tw - 1, tile_y + th - 1], outline=(55, 60, 74), width=1)

        y += row_label_h + th + pad

    out_path.parent.mkdir(parents=True, exist_ok=True)
    sheet.save(out_path)
    return out_path


def render_markdown_report(
    rows: list[dict[str, Any]],
    *,
    has_unity: bool,
    pc_dir: Path | None,
    vita_dir: Path | None,
    unity_dir: Path | None,
    diff_gain: float,
    contact_sheet_name: str = "contact_sheet.png",
) -> str:
    """Render a concise Markdown comparison report combining FPS/perf and visual metrics."""
    mode = "3-way (PC vs Vita vs Unity)" if has_unity else "2-way (PC vs Vita)"
    black_rule = f"mean_luma < {BLACK_LUMA_THRESHOLD}"
    if rows and "gate" in rows[0]:
        mode = "Unity gate against " + ", ".join(t.upper() for t in rows[0]["gate"]["targets"])
        black_rule += " and <0.1% of pixels above gray level 24"
    lines: list[str] = [
        "# SIGNALIS Room & Overlay-Menu Comparison Report",
        "",
        f"- Generated: {datetime.now(timezone.utc).strftime('%Y-%m-%d %H:%M:%S UTC')}",
        f"- Mode: {mode}",
        f"- Contact sheet: `{contact_sheet_name}` (AbsDiff gain: {diff_gain:g}x)",
    ]
    if pc_dir is not None:
        lines.append(f"- PC source: `{pc_dir.name}`")
    if vita_dir is not None:
        lines.append(f"- Vita source: `{vita_dir.name}`")
    if unity_dir is not None and has_unity:
        lines.append(f"- Unity reference: `{unity_dir.name}`")

    paired = [r for r in rows if r.get("pc_vs_vita")]
    black_cases = [r["case"] for r in rows if any(f.startswith("BLACK") for f in (r.get("flags") or []))]
    vita_fps_vals = [
        r["vita_metrics"]["fps"]
        for r in rows
        if isinstance((r.get("vita_metrics") or {}).get("fps"), (int, float))
    ]

    lines.append("")
    lines.append("## Summary")
    lines.append("")
    lines.append(f"- Cases listed: **{len(rows)}** ({len(paired)} with PC+Vita screenshot pair)")
    if paired:
        avg_mae = sum(r["pc_vs_vita"]["mae"] for r in paired) / len(paired)
        finite_psnr = [r["pc_vs_vita"]["psnr_db"] for r in paired if isinstance(r["pc_vs_vita"].get("psnr_db"), (int, float))]
        psnr_summary = f"{sum(finite_psnr) / len(finite_psnr):.2f} dB avg" if finite_psnr else "inf (all identical)"
        lines.append(f"- PC vs Vita visual diff: **{avg_mae:.2f}** mean MAE, **{psnr_summary}**")
    if vita_fps_vals:
        lines.append(
            f"- Vita steady-state FPS: **{sum(vita_fps_vals) / len(vita_fps_vals):.1f}** avg "
            f"(min {min(vita_fps_vals):.1f}, max {max(vita_fps_vals):.1f})"
        )
    lines.append(
        f"- Black-frame flags (`{black_rule}`): "
        + (f"**{', '.join(black_cases)}**" if black_cases else "none")
    )

    lines.append("")
    lines.append("## Room & Menu Matrix")
    lines.append("")

    headers = [
        "Case",
        "Tags",
        "PC FPS",
        "Vita FPS",
        "Vita p95/p99 ms",
        "Vita Drops",
        "Vita Draws",
        "PC Luma",
        "Vita Luma",
        "PC-Vita MAE",
        "PC-Vita RMSE",
        "PC-Vita PSNR (dB)",
        "dLuma",
    ]
    if has_unity:
        headers.extend(["Unity-PC MAE/PSNR", "Unity-Vita MAE/PSNR"])
    headers.append("Status")

    lines.append("| " + " | ".join(headers) + " |")
    lines.append("| " + " | ".join(["---"] * len(headers)) + " |")

    for r in rows:
        pm = r.get("pc_metrics") or {}
        vm = r.get("vita_metrics") or {}
        pv = r.get("pc_vs_vita")
        p95 = _fmt_num(vm.get("p95_frame_ms"), 1)
        p99 = _fmt_num(vm.get("p99_frame_ms"), 1)
        p95_p99 = f"{p95}/{p99}" if (p95 != "-" or p99 != "-") else "-"
        drops = str(vm["dropped_frames"]) if isinstance(vm.get("dropped_frames"), int) else "-"
        draws = _fmt_num(vm.get("draw_calls_avg"), 0)

        cols = [
            f"`{r['case']}`",
            ",".join(r.get("tags") or ()),
            _fmt_num(pm.get("fps"), 1),
            _fmt_num(vm.get("fps"), 1),
            p95_p99,
            drops,
            draws,
            _fmt_num((r.get("pc_image") or {}).get("mean_luma"), 1),
            _fmt_num((r.get("vita_image") or {}).get("mean_luma"), 1),
            _fmt_num(pv.get("mae") if pv else None, 2),
            _fmt_num(pv.get("rmse") if pv else None, 2),
            _fmt_psnr(pv),
            f"{pv['delta_luma']:+.1f}" if pv else "-",
        ]
        if has_unity:
            up = r.get("unity_vs_pc")
            uv = r.get("unity_vs_vita")
            cols.append(f"{up['mae']:.2f} / {_fmt_psnr(up)}" if up else "-")
            cols.append(f"{uv['mae']:.2f} / {_fmt_psnr(uv)}" if uv else "-")
        flags = r.get("flags") or []
        cols.append(", ".join(flags) if flags else "OK")
        lines.append("| " + " | ".join(cols) + " |")

    if rows and "gate" in rows[0]:
        lines.extend(["", "## Unity gate", "",
                      "| Case | Target | MAE | Pixels >24 (%) | Max angle (deg) | Max distance | Result |",
                      "| --- | --- | --- | --- | --- | --- | --- |"])
        for row in rows:
            check = row["gate"]
            for target in check["targets"]:
                status = ", ".join(check["target_failures"][target]) or "PASS"
                visual = row["unity_vs_" + target] or {}
                pose = check["deltas"].get(target, {})
                values = [_fmt_num(v, 3) for v in (visual.get("mae"), visual.get("pct_over_24"),
                                                  pose.get("max_angle_deg"), pose.get("max_position"))]
                lines.append("| " + " | ".join([row["case"], target, *values, status]) + " |")

    # Optional Vita top profile scopes section
    scoped_rows = [r for r in rows if (r.get("vita_metrics") or {}).get("profile_window")
                   or (r.get("vita_metrics") or {}).get("top_profile_scopes")]
    if scoped_rows:
        lines.append("")
        lines.append("## Vita Top Profile Scopes")
        lines.append("")
        for r in scoped_rows:
            window = r["vita_metrics"].get("profile_window")
            if window:
                label = (f"frames {window['frames_range']}, {window['frame_count']} measured, "
                         f"{window['excluded']} excluded")
                summary_parts = [f"`{s['name']}` ({s['self_ms_per_frame']:.2f} ms self/frame)"
                                 for s in window["scopes"][:5]]
            else:
                label = "whole run"
                summary_parts = [f"`{s['name']}` ({s['self_ms']:.1f} ms self)"
                                 for s in r["vita_metrics"]["top_profile_scopes"][:5]]
            lines.append(f"- **`{r['case']}`** ({label}) " + ", ".join(summary_parts))

    lines.append("")
    lines.append(f"![Contact Sheet]({contact_sheet_name})")
    lines.append("")
    return "\n".join(lines)


def run_compare(
    *,
    pc_dir: Path | None,
    vita_dir: Path | None,
    unity_dir: Path | None,
    out_dir: Path,
    cases: list[BenchCase],
    size: tuple[int, int] = (VITA_WIDTH, VITA_HEIGHT),
    diff_gain: float = 4.0,
    limits: gate.Limits | None = None,
) -> dict[str, Any]:
    """Compare screenshots and metrics across PC, Vita, and optional Unity reference images."""
    roots = {"unity": unity_dir, "pc": pc_dir, "vita": vita_dir}
    if limits is not None:
        if size != gate.SIZE:
            raise ValueError("--gate requires native 960x544 inputs")
        if unity_dir is None or not (pc_dir or vita_dir):
            raise ValueError("--gate requires Unity and at least one Radical target")
        if unity_dir.resolve() in {p.resolve() for p in (pc_dir, vita_dir) if p}:
            raise ValueError("Unity and Radical inputs must be separate")
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    rows: list[dict[str, Any]] = []
    has_unity = False

    for case in cases:
        failures = []
        directories = {name: root / case.name for name, root in roots.items() if root}
        pc_shot = find_case_screenshot(pc_dir, case.name)
        vita_shot = find_case_screenshot(vita_dir, case.name)
        if limits is None:
            unity_shot = find_case_screenshot(unity_dir, case.name)
        else:
            if (unity_dir / f"{case.name}.png").exists():
                failures.append(f"unity unexpected flat {case.name}.png")
            canonical = directories["unity"] / "screenshot.png"
            unity_shot = canonical if canonical.is_file() else None

        def metrics_for(platform):
            try:
                return load_case_metrics(roots[platform], case.name, strict=limits is not None)
            except ValueError as exc:
                failures.append(f"{platform} {exc}")
                return {}

        pc_metrics = metrics_for("pc")
        vita_metrics = metrics_for("vita")

        if limits is None and not any((pc_shot, vita_shot, unity_shot, pc_metrics, vita_metrics)):
            continue

        def load(platform, path):
            if limits is None:
                return _load_rgb_image(path, size) if path else None
            if platform not in directories:
                return None
            if path is None:
                failures.append(f"{platform} missing screenshot")
                return None
            if path.name.startswith("shot-"):
                directories[platform] = path.parent
            try:
                return gate.load_png(path)
            except (ValueError, OSError) as exc:
                failures.append(f"{platform} invalid screenshot ({exc})")
                return None

        pc_img = load("pc", pc_shot)
        vita_img = load("vita", vita_shot)
        unity_img = load("unity", unity_shot)
        if unity_img is not None:
            has_unity = True

        pc_img_stats = image_stats(pc_img, oracle=limits is not None) if pc_img is not None else None
        vita_img_stats = image_stats(vita_img, oracle=limits is not None) if vita_img is not None else None
        unity_img_stats = image_stats(unity_img, oracle=limits is not None) if unity_img is not None else None

        pc_vs_vita = None
        diff_img = None
        if pc_img is not None and vita_img is not None:
            pc_vs_vita, diff_img = compare_image_pair(pc_img, vita_img, diff_gain=diff_gain)

        unity_vs_pc = diff_pc = None
        if unity_img is not None and pc_img is not None:
            unity_vs_pc, diff_pc = compare_image_pair(unity_img, pc_img, diff_gain=diff_gain,
                                                     oracle=limits is not None)

        unity_vs_vita = diff_vita = None
        if unity_img is not None and vita_img is not None:
            unity_vs_vita, diff_vita = compare_image_pair(unity_img, vita_img, diff_gain=diff_gain,
                                                         oracle=limits is not None)

        flags: list[str] = []
        if pc_img_stats and pc_img_stats["is_black"]:
            flags.append("BLACK(PC)")
        if vita_img_stats and vita_img_stats["is_black"]:
            flags.append("BLACK(VITA)")
        if unity_img_stats and unity_img_stats["is_black"]:
            flags.append("BLACK(UNITY)")
        if (pc_metrics.get("exception_count") or 0) > 0 or (vita_metrics.get("exception_count") or 0) > 0:
            flags.append("EXC")
        if pc_img is None and (limits is None or pc_dir):
            flags.append("NO_PC")
        if vita_img is None and (limits is None or vita_dir):
            flags.append("NO_VITA")

        rows.append({
            "case": case.name,
            "scene": case.scene,
            "room": case.room,
            "menu": case.menu,
            "tags": list(case.tags),
            "pc_shot": str(pc_shot) if pc_shot else None,
            "vita_shot": str(vita_shot) if vita_shot else None,
            "unity_shot": str(unity_shot) if unity_shot else None,
            "pc_image": pc_img_stats,
            "vita_image": vita_img_stats,
            "unity_image": unity_img_stats,
            "pc_vs_vita": pc_vs_vita,
            "unity_vs_pc": unity_vs_pc,
            "unity_vs_vita": unity_vs_vita,
            "pc_metrics": pc_metrics,
            "vita_metrics": vita_metrics,
            "flags": flags,
            "_pc_img": pc_img,
            "_vita_img": vita_img,
            "_unity_img": unity_img,
            "_diff_img": diff_img,
        })
        if limits is not None:
            row = rows[-1]
            row.update(_diff_pc_img=diff_pc, _diff_vita_img=diff_vita)
            row["gate"] = gate.evaluate(case, row, directories, limits, failures)
            if failures:
                flags.append("GATE_FAIL")

    if not rows:
        raise FileNotFoundError(
            "No matching case screenshots or metrics found in the provided --pc / --vita / --unity folders."
        )

    contact_sheet_path = out_dir / "contact_sheet.png"
    build_contact_sheet(
        rows,
        has_unity=has_unity,
        out_path=contact_sheet_path,
        tile_size=(size[0] // 2, size[1] // 2),
        diff_gain=diff_gain,
    )

    report_md = render_markdown_report(
        rows,
        has_unity=has_unity,
        pc_dir=pc_dir,
        vita_dir=vita_dir,
        unity_dir=unity_dir,
        diff_gain=diff_gain,
        contact_sheet_name=contact_sheet_path.name,
    )
    report_path = out_dir / "report.md"
    report_path.write_text(report_md, encoding="utf-8")

    # Strip PIL images before JSON serialization
    json_rows = [
        {k: v for k, v in r.items() if not k.startswith("_")}
        for r in rows
    ]
    payload = {
        "generated_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "size": f"{size[0]}x{size[1]}",
        "diff_gain": diff_gain,
        "has_unity": has_unity,
        "report_md": str(report_path),
        "contact_sheet": str(contact_sheet_path),
        "cases": json_rows,
    }
    if limits is not None:
        payload["gate"] = {"limits": asdict(limits), "passed": all(r["gate"]["passed"] for r in rows)}
    compare_json_path = out_dir / "compare.json"
    compare_json_path.write_text(json.dumps(payload, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    return payload


def cmd_compare(args: argparse.Namespace) -> int:
    selected = select_cases(args.cases, args.tag)
    size = parse_size_spec(args.size)
    pc_dir, vita_dir = args.pc, args.vita
    if not args.gate:
        pc_dir, vita_dir = pc_dir or DEFAULT_PC_OUT, vita_dir or DEFAULT_VITA_OUT
    elif not pc_dir and not vita_dir:
        pc_dir = DEFAULT_PC_OUT
        if DEFAULT_VITA_OUT.is_dir():
            vita_dir = DEFAULT_VITA_OUT
    pc_dir = pc_dir.resolve() if pc_dir else None
    vita_dir = vita_dir.resolve() if vita_dir else None
    unity_dir = Path(args.unity).resolve() if args.unity else None
    out_dir = Path(args.out).resolve()

    payload = run_compare(
        pc_dir=pc_dir,
        vita_dir=vita_dir,
        unity_dir=unity_dir,
        out_dir=out_dir,
        cases=selected,
        size=size,
        diff_gain=args.diff_gain,
        limits=gate.Limits(args.max_mae, args.max_pct_over_24, args.max_angle_deg,
                           args.max_position) if args.gate else None,
    )
    mode = "Unity gate" if args.gate else ("3-way" if payload["has_unity"] else "2-way")
    print(f"Compared {len(payload['cases'])} case(s) ({mode})")
    print(f"  report:        {payload['report_md']}")
    print(f"  contact sheet: {payload['contact_sheet']}")
    if args.gate:
        for row in payload["cases"]:
            failures = row["gate"]["failures"]
            print(f"{row['case']}  " + ("FAIL  " + ", ".join(failures) if failures else "PASS"))
        return 0 if payload["gate"]["passed"] else 1
    return 0


# ---- CLI entrypoint ----

def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="room_suite.py",
        description="Curated room & overlay-menu benchmark and PC-vs-Vita visual comparison harness for SIGNALIS.",
        allow_abbrev=False,
    )
    sub = parser.add_subparsers(dest="command", required=True)

    def add_selection_args(p: argparse.ArgumentParser):
        p.add_argument(
            "--cases",
            action="append",
            help="case name(s) to include (comma-separated or repeated; default: all)",
        )
        p.add_argument(
            "--tag",
            action="append",
            help=f"filter by tag ({', '.join(sorted(VALID_TAGS))}; comma-separated or repeated)",
        )

    p_list = sub.add_parser("list", help="list curated room & overlay-menu cases and their env vars")
    add_selection_args(p_list)
    p_list.add_argument("--json", action="store_true", help="emit JSON instead of a table")

    p_pc = sub.add_parser("pc", help="run selected cases on PC Radical at 960x544 and capture screenshots + metrics")
    add_selection_args(p_pc)
    p_pc.add_argument("--frames", type=int, default=300, help="frames per case (default: 300)")
    p_pc.add_argument("--capture-hz", type=int, help="match Unity captureFramerate, e.g. 60 (default: project fixed timestep)")
    p_pc.add_argument("--replay-traces", type=Path,
                      help="read startup randomness and Update clocks from <directory>/<case>/trace.jsonl")
    shot = p_pc.add_mutually_exclusive_group()
    shot.add_argument("--shot-frame", type=int, help="zero-based Radical shot (default: auto)")
    shot.add_argument("--unity-update-frame", type=int,
                      help="one-based Unity frame for a driver that sets captureFramerate in its first Update")
    p_pc.add_argument("--window", default=None, help="steady-state frames window FIRST-LAST (default: auto)")
    p_pc.add_argument("--profile", type=int, choices=(0, 1), default=1, help="RADICAL_PROFILE 1 or 0 (default: 1)")
    p_pc.add_argument("--size", default=f"{VITA_WIDTH}x{VITA_HEIGHT}", help="fixed display WxH (default: 960x544)")
    p_pc.add_argument("--game", type=Path, default=None, help="SIGNALIS install folder (or set SIGNALIS_GAME)")
    p_pc.add_argument("--out", type=Path, default=DEFAULT_PC_OUT, help=f"output folder (default: {DEFAULT_PC_OUT})")

    p_vita = sub.add_parser("vita", help="run selected cases on PS Vita hardware via Radical's vita-console harness")
    add_selection_args(p_vita)
    p_vita.add_argument("--frames", type=int, default=750, help="frames per case (default: 750)")
    p_vita.add_argument("--shot-frame", type=int, default=None, help="frame to capture screenshot (default: 680)")
    p_vita.add_argument("--window", default=None, help="steady-state frames window FIRST-LAST (default: 300-700)")
    p_vita.add_argument("--profile", type=int, choices=(0, 1), default=1, help="RADICAL_PROFILE 1 or 0 (default: 1)")
    p_vita.add_argument("--height-fog", type=int, choices=range(8),
                        help="override and verify height fog layers (0 disables fog, default: no override). "
                             "Use --cases pen-maint,pen-lower for the opening rooms or lov-aula for static batches.")
    p_vita.add_argument("--install-first", action="store_true", help="force full VPK install on the first case")
    p_vita.add_argument("--no-install", action="store_true", help="skip VPK deploy/verify on all cases")
    p_vita.add_argument("--host", default=None, help="Vita console address from Radical local config")
    p_vita.add_argument("--vpk", type=Path, default=DEFAULT_VPK, help=f"VPK path (default: {DEFAULT_VPK})")
    p_vita.add_argument("--data", default=DEFAULT_VITA_DATA, help=f"RADICAL_DATA path (default: {DEFAULT_VITA_DATA})")
    p_vita.add_argument("--schemas", default=DEFAULT_VITA_SCHEMAS, help=f"RADICAL_SCHEMAS path (default: {DEFAULT_VITA_SCHEMAS})")
    p_vita.add_argument("--screen", choices=("off", "on"), default="off", help="console screen mode (default: off)")
    p_vita.add_argument("--seconds", type=int, default=600, help="per-case console timeout seconds (default: 600)")
    p_vita.add_argument("--wait", type=int, default=1800, help="vita-device lock wait seconds (default: 1800)")
    p_vita.add_argument("--holder", default=None, help="optional lock holder description")
    p_vita.add_argument("--out", type=Path, default=DEFAULT_VITA_OUT, help=f"output folder (default: {DEFAULT_VITA_OUT})")

    p_unity = sub.add_parser("unity", help="validate and import Unity development captures (offline)")
    add_selection_args(p_unity)
    p_unity.add_argument("--source", type=Path, default=WORK / "unity-oracle" / "incoming",
                         help="UnityRoomCapture export root (default work/unity-oracle/incoming)")
    p_unity.add_argument("--frames", type=int, help="require this exact Unity capture frame")
    p_unity.add_argument("--out", type=Path, default=DEFAULT_UNITY_DIR)

    p_cmp = sub.add_parser("compare", help="compare PC vs Vita (and optional Unity) screenshots and generate report + contact sheet")
    add_selection_args(p_cmp)
    p_cmp.add_argument("--pc", type=Path, help=f"PC suite output folder (default: {DEFAULT_PC_OUT})")
    p_cmp.add_argument("--vita", type=Path, help=f"Vita suite output folder (default: {DEFAULT_VITA_OUT})")
    p_cmp.add_argument("--gate", action="store_true", help="require each selected case to match Unity on the specified targets")
    p_cmp.add_argument("--max-mae", type=float, default=gate.Limits.mae)
    p_cmp.add_argument("--max-pct-over-24", type=float, default=gate.Limits.pct_over_24)
    p_cmp.add_argument("--max-angle-deg", type=float, default=gate.Limits.angle_deg)
    p_cmp.add_argument("--max-position", type=float, default=gate.Limits.position)
    p_cmp.add_argument("--unity", type=Path, default=DEFAULT_UNITY_DIR, help=f"optional Unity PNG folder (default: {DEFAULT_UNITY_DIR})")
    p_cmp.add_argument("--size", default=f"{VITA_WIDTH}x{VITA_HEIGHT}", help="common comparison WxH (default: 960x544)")
    p_cmp.add_argument("--diff-gain", type=float, default=4.0, help="AbsDiff visual amplification gain (default: 4.0)")
    p_cmp.add_argument("--out", type=Path, default=DEFAULT_REPORT_OUT, help=f"report output folder (default: {DEFAULT_REPORT_OUT})")

    return parser


def main(argv: list[str] | None = None) -> int:
    raw_argv = list(sys.argv[1:] if argv is None else argv)
    parser = build_parser()
    args = parser.parse_args(raw_argv)
    try:
        if args.command == "list":
            return cmd_list(args)
        if args.command == "unity":
            reports = capture.stage_cases(select_cases(args.cases, args.tag), args.source, args.out,
                                          WORK, args.frames, image_stats)
            print("\n".join(reports))
            return 0
        if args.command == "pc":
            return cmd_pc(args)
        if args.command == "vita":
            return cmd_vita(args, raw_argv)
        if args.command == "compare":
            return cmd_compare(args)
    except (ValueError, OSError, RuntimeError) as exc:
        print(f"room_suite.py: {exc}", file=sys.stderr)
        return 2
    return 2


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    raise SystemExit(main())
