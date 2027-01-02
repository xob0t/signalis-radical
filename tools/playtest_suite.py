#!/usr/bin/env python3
"""Layer 1 Automated Gamepad Playtest Runner for SIGNALIS on Radical.

Supports both offline PC (`x64-dn2cpp`, hidden, muted, BELOW_NORMAL priority)
and PS Vita (`tools/vita-console/run.py --screen off` under host lock), plus
`--dry-run` and `--self-test` with zero game launch or console access.

For the Mess Hall tape pickup, use `--target vita --routes tape_pickup` with
stock controls. To test a broken saved mapping, add `--tape-remap --dry-run`
to generate `<out>/tape_pickup/controls.xml`. Under the device lock, stage that
file at `<test sandbox>/SIGNALIS/save/controls.xml` in a disposable sandbox
using Alternate (layout 1) with no existing controls file. To check startup
import with the default layout, use `--tape-layout 0` and select layout 0
in that sandbox. Run the same command without `--dry-run`, then remove
only the staged fixture. The runner never
uploads it. The duplicate Circle entries should become a full horizontal axis.
Vertical movement uses the right stick so skipping the import fails the test.
"""

from __future__ import annotations

import argparse
import dataclasses
import hashlib
import json
import math
import os
import pathlib
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import zlib
from typing import Any, Callable, Dict, Iterable, List, Optional, Sequence, Tuple

try:
    import numpy as np
    from PIL import Image
except ImportError:  # pragma: no cover - optional fallback for minimal Python envs
    np = None
    Image = None

BELOW_NORMAL_PRIORITY_CLASS = 0x00004000

# PS Vita / Unity PSP2 layout (runtime/input/input_vita.cpp)
BTN_CROSS = 0
BTN_CIRCLE = 1
BTN_SQUARE = 2
BTN_TRIANGLE = 3
BTN_L = 4
BTN_R = 5
BTN_SELECT = 6
BTN_START = 7
BTN_DPAD_UP = 8
BTN_DPAD_RIGHT = 9
BTN_DPAD_DOWN = 10
BTN_DPAD_LEFT = 11

AXIS_LS_X = 0  # -1 left, +1 right
AXIS_LS_Y = 1  # -1 up,   +1 down
AXIS_RS_X = 3  # -1 left, +1 right
AXIS_RS_Y = 4  # -1 up,   +1 down
AXIS_DPAD_X = 5  # -1 left, +1 right
AXIS_DPAD_Y = 6  # +1 up,   -1 down
AXIS_LT = 8      # PC Xbox 360 Left Trigger (Aim Mode), paired with Rear L on Vita
AXIS_RT = 9      # PC Xbox 360 Right Trigger (Attack), paired with Rear R on Vita

# Strict fatal log patterns that fail ANY playtest route immediately.
FATAL_LOG_PATTERNS: Tuple[Tuple[str, re.Pattern[str]], ...] = (
    ("PlatformNotSupportedException", re.compile(r"\bPlatformNotSupportedException\b")),
    ("NotSupportedException", re.compile(r"\bNotSupportedException\b")),
    ("MethodAccessException", re.compile(r"\bMethodAccessException\b")),
    ("NullReferenceException", re.compile(r"\bNullReferenceException\b")),
    ("MissingMethodException", re.compile(r"\bMissingMethodException\b")),
    ("InvalidProgramException", re.compile(r"\bInvalidProgramException\b")),
    ("__Rewind", re.compile(r"__Rewind")),
    ("canvas rebind failed", re.compile(r"canvas rebind failed", re.IGNORECASE)),
    ("drawn with no Cg program", re.compile(r"drawn with no Cg program", re.IGNORECASE)),
    ("input-script error", re.compile(r"\bE\s+input-script\b")),
)

KNOWN_KEYCODES = frozenset({
    "return", "escape", "space", "tab", "backspace", "uparrow", "downarrow",
    "leftarrow", "rightarrow", "w", "a", "s", "d", "e", "f", "r", "q", "z", "x",
    "c", "m", "i", "leftshift", "rightshift", "leftcontrol", "rightcontrol",
    "joystickbutton0", "joystickbutton1", "joystickbutton2", "joystickbutton3",
    "joystick1button0", "joystick1button1", "joystick1button2", "joystick1button3",
    "joystick1button4", "joystick1button5", "joystick1button6", "joystick1button7",
})


# ---------------------------------------------------------------------------
# Input script builder & exact runtime/input/script.cpp syntax validator
# ---------------------------------------------------------------------------

class ScriptBuilder:
    """Builds Radical RADICAL_INPUT_SCRIPT files matching runtime/input/script.cpp."""

    def __init__(self, header_comment: str = "", connect_vita_pad: bool = True) -> None:
        self._lines: List[str] = []
        if header_comment:
            for line in header_comment.splitlines():
                self._lines.append(f"# {line}" if line else "#")
        if connect_vita_pad:
            self._lines.append('frame -1 connect joystick1 "PS Vita"')

    def comment(self, text: str) -> "ScriptBuilder":
        self._lines.append(f"# {text}")
        return self

    def button(self, frame: int, btn: int, down: bool, joy: int = 1) -> "ScriptBuilder":
        state = "down" if down else "up"
        self._lines.append(f"frame {frame} button joystick{joy} {btn} {state}")
        return self

    def tap_button(self, frame: int, btn: int, hold: int = 4, joy: int = 1) -> "ScriptBuilder":
        self.button(frame, btn, True, joy=joy)
        self.button(frame + hold, btn, False, joy=joy)
        return self

    def axis(self, frame: int, axis_idx: int, value: float, joy: int = 1) -> "ScriptBuilder":
        self._lines.append(f"frame {frame} axis joystick{joy} {axis_idx} {value:.3f}")
        return self

    def hold_axis(self, start: int, end: int, axis_idx: int, value: float, joy: int = 1) -> "ScriptBuilder":
        self.axis(start, axis_idx, value, joy=joy)
        self.axis(end, axis_idx, 0.0, joy=joy)
        return self

    def tap_dpad(self, frame: int, direction: str, hold: int = 4, joy: int = 1) -> "ScriptBuilder":
        """Drives both D-pad button (8..11) and D-pad axis (5/6), matching runtime/input/input_vita.cpp."""
        table = {
            "up": (BTN_DPAD_UP, AXIS_DPAD_Y, 1.0),
            "down": (BTN_DPAD_DOWN, AXIS_DPAD_Y, -1.0),
            "right": (BTN_DPAD_RIGHT, AXIS_DPAD_X, 1.0),
            "left": (BTN_DPAD_LEFT, AXIS_DPAD_X, -1.0),
        }
        btn, axis_idx, val = table[direction]
        self.button(frame, btn, True, joy=joy)
        self.axis(frame, axis_idx, val, joy=joy)
        self.button(frame + hold, btn, False, joy=joy)
        self.axis(frame + hold, axis_idx, 0.0, joy=joy)
        return self

    def backtouch_tap(self, frame: int, contact_id: int, x: float, y: float, hold: int = 6) -> "ScriptBuilder":
        self._lines.append(f"frame {frame} backtouch {contact_id} down {x:.3f} {y:.3f}")
        self._lines.append(f"frame {frame + hold} backtouch {contact_id} up")
        return self

    def end(self, frame: int) -> "ScriptBuilder":
        self._lines.append(f"frame {frame} end")
        return self

    def render(self) -> str:
        return "\n".join(self._lines) + "\n"


def _tokenize_script_line(line: str) -> Tuple[Optional[List[str]], str]:
    """Exact port of tokenize() in runtime/input/script.cpp."""
    out: List[str] = []
    i = 0
    n = len(line)
    while i < n:
        c = line[i]
        if c in (" ", "\t", "\r"):
            i += 1
            continue
        if c == "#":
            break
        tok: List[str] = []
        if c == '"':
            i += 1
            closed = False
            while i < n:
                d = line[i]
                i += 1
                if d == "\\" and i < n and line[i] in ('"', "\\"):
                    tok.append(line[i])
                    i += 1
                elif d == '"':
                    closed = True
                    break
                else:
                    tok.append(d)
            if not closed:
                return None, "unterminated quote"
        else:
            while i < n and line[i] not in (" ", "\t", "\r", "#"):
                if line[i] == '"':
                    return None, "a quote inside an unquoted argument"
                tok.append(line[i])
                i += 1
        out.append("".join(tok))
    return out, ""


def _parse_int(s: str, lo: int, hi: int) -> Optional[int]:
    if not s or not re.fullmatch(r"[+-]?\d+", s):
        return None
    v = int(s, 10)
    return v if lo <= v <= hi else None


def _parse_float(s: str) -> Optional[float]:
    if not s:
        return None
    try:
        v = float(s)
    except ValueError:
        return None
    return v if math.isfinite(v) else None


def _parse_joystick(s: str) -> Optional[int]:
    t = s[8:] if s.startswith("joystick") else s
    return _parse_int(t, 1, 16)


def validate_input_script(text: str) -> List[str]:
    """Validates script text against runtime/input/script.cpp rules. Returns list of errors."""
    errors: List[str] = []
    events: List[Tuple[int, str, int]] = []  # (frame, verb, line_no)
    for line_no, raw in enumerate(text.splitlines(), start=1):
        line = raw[:-1] if raw.endswith("\r") else raw
        tok, err = _tokenize_script_line(line)
        if err:
            errors.append(f"line {line_no}: {err}")
            continue
        if not tok:
            continue
        if len(tok) < 3 or tok[0] != "frame":
            errors.append(f"line {line_no}: expected 'frame <n> <verb> ...'")
            continue
        frame = _parse_int(tok[1], -1, 1 << 30)
        if frame is None:
            errors.append(f"line {line_no}: bad frame '{tok[1]}'")
            continue
        verb = tok[2]
        args = tok[3:]
        if frame == -1 and verb != "connect":
            errors.append(f"line {line_no}: frame -1 takes only connect")
            continue

        if verb in ("down", "up", "tap"):
            hi = 2 if verb == "tap" else 1
            if not (1 <= len(args) <= hi):
                errors.append(f"line {line_no}: bad arg count for {verb}")
                continue
            if args[0].lower() not in KNOWN_KEYCODES:
                errors.append(f"line {line_no}: unknown KeyCode '{args[0]}'")
                continue
            if verb == "tap":
                hold = 2
                if len(args) == 2:
                    h = _parse_int(args[1], 1, 1 << 20)
                    if h is None:
                        errors.append(f"line {line_no}: bad tap frames '{args[1]}'")
                        continue
                    hold = h
                events.append((frame, "down", line_no))
                events.append((frame + hold, "up", line_no))
                continue
        elif verb == "axis":
            if len(args) != 3:
                errors.append(f"line {line_no}: axis takes 3 args")
                continue
            if _parse_joystick(args[0]) is None:
                errors.append(f"line {line_no}: bad joystick '{args[0]}'")
                continue
            if _parse_int(args[1], 0, 27) is None:
                errors.append(f"line {line_no}: bad axis '{args[1]}'")
                continue
            val = _parse_float(args[2])
            if val is None or val < -1.0 or val > 1.0:
                errors.append(f"line {line_no}: bad axis value '{args[2]}'")
                continue
        elif verb == "button":
            if len(args) != 3:
                errors.append(f"line {line_no}: button takes 3 args")
                continue
            if _parse_joystick(args[0]) is None:
                errors.append(f"line {line_no}: bad joystick '{args[0]}'")
                continue
            if _parse_int(args[1], 0, 19) is None:
                errors.append(f"line {line_no}: bad button '{args[1]}'")
                continue
            if args[2] not in ("down", "up"):
                errors.append(f"line {line_no}: bad button state '{args[2]}'")
                continue
        elif verb == "connect":
            if not (1 <= len(args) <= 2):
                errors.append(f"line {line_no}: connect takes 1..2 args")
                continue
            if _parse_joystick(args[0]) is None:
                errors.append(f"line {line_no}: bad joystick '{args[0]}'")
                continue
            if len(args) == 2 and not args[1]:
                errors.append(f"line {line_no}: empty joystick name")
                continue
        elif verb == "backtouch":
            if not (2 <= len(args) <= 4):
                errors.append(f"line {line_no}: backtouch takes 2..4 args")
                continue
            if _parse_int(args[0], 0, 1023) is None:
                errors.append(f"line {line_no}: bad backtouch id '{args[0]}'")
                continue
            action = args[1]
            if action in ("down", "move"):
                if len(args) != 4:
                    errors.append(f"line {line_no}: backtouch {action} needs x y")
                    continue
                x, y = _parse_float(args[2]), _parse_float(args[3])
                if x is None or y is None or not (0.0 <= x <= 1.0 and 0.0 <= y <= 1.0):
                    errors.append(f"line {line_no}: backtouch coords out of 0..1")
                    continue
            elif action == "up":
                if len(args) not in (2, 4):
                    errors.append(f"line {line_no}: backtouch up takes 0 or 2 coords")
                    continue
                if len(args) == 4:
                    x, y = _parse_float(args[2]), _parse_float(args[3])
                    if x is None or y is None or not (0.0 <= x <= 1.0 and 0.0 <= y <= 1.0):
                        errors.append(f"line {line_no}: backtouch coords out of 0..1")
                        continue
            else:
                errors.append(f"line {line_no}: bad backtouch action '{action}'")
                continue
        elif verb in ("close", "end"):
            if args:
                errors.append(f"line {line_no}: {verb} takes no args")
                continue
        elif verb == "focus":
            if len(args) != 1 or args[0] not in ("0", "1"):
                errors.append(f"line {line_no}: focus takes 0 or 1")
                continue
        elif verb == "mouse":
            if len(args) != 2 or _parse_float(args[0]) is None or _parse_float(args[1]) is None:
                errors.append(f"line {line_no}: mouse takes two floats")
                continue
        elif verb in ("mousedown", "mouseup"):
            if len(args) != 1 or _parse_int(args[0], 0, 6) is None:
                errors.append(f"line {line_no}: {verb} takes 0..6")
                continue
        elif verb == "scroll":
            if not (1 <= len(args) <= 2) or any(_parse_float(a) is None for a in args):
                errors.append(f"line {line_no}: scroll takes 1..2 floats")
                continue
        elif verb == "text":
            if len(args) != 1:
                errors.append(f"line {line_no}: text takes 1 arg")
                continue
        else:
            errors.append(f"line {line_no}: unknown verb '{verb}'")
            continue

        events.append((frame, verb, line_no))

    # Enforce `end` is strictly the last event (matching script.cpp's sorted multimap check).
    # In script.cpp, multimap preserves insertion order for equal keys, so events after `end`
    # at the same frame or any later frame are errors.
    ordered = sorted(enumerate(events), key=lambda pair: (pair[1][0], pair[0]))
    for idx, (_, (frame, verb, line_no)) in enumerate(ordered):
        if verb == "end" and idx + 1 < len(ordered):
            _, (later_frame, later_verb, later_line) = ordered[idx + 1]
            errors.append(
                f"line {later_line}: event '{later_verb}' at frame {later_frame} comes after 'end' at frame {frame} (line {line_no})"
            )
            break
    return errors


# ---------------------------------------------------------------------------
# Artifact parsing: radical.log, state.tsv, PNG screenshots
# ---------------------------------------------------------------------------

@dataclasses.dataclass
class StateTsvData:
    hashes: Dict[int, str] = dataclasses.field(default_factory=dict)
    counts: Dict[int, int] = dataclasses.field(default_factory=dict)
    # frame -> list of (kind, path, fields_dict)
    details: Dict[int, List[Tuple[str, str, Dict[str, float]]]] = dataclasses.field(default_factory=dict)

    def find_position(self, frame: int, path_patterns: Sequence[str]) -> Optional[Tuple[float, float, float]]:
        """Returns (x, y, z) for the first matching GameObject/Rigidbody2D detail at `frame`."""
        entries = self.details.get(frame, [])
        for pat in path_patterns:
            rx = re.compile(pat, re.IGNORECASE)
            for kind, path, fields in entries:
                if not rx.search(path):
                    continue
                if kind == "go" and "px" in fields and "py" in fields:
                    return (fields["px"], fields["py"], fields.get("pz", 0.0))
                if kind == "rb2d" and "x" in fields and "y" in fields:
                    return (fields["x"], fields["y"], 0.0)
        return None


_STATE_RE = re.compile(r"^STATE\s+f=(\d+)\s+h=([0-9a-fA-F]{16})\s+n=(\d+)\s*$")
_DETAIL_HEAD_RE = re.compile(r"^DETAIL\s+f=(\d+)\s+s=([^\s]+)\s+(\S+)\s+id=(-?\d+)\s+sub=(-?\d+)\s+(.*)$")


def parse_state_tsv(text: str) -> StateTsvData:
    data = StateTsvData()
    for raw in text.splitlines():
        line = raw.strip()
        if not line:
            continue
        m = _STATE_RE.match(line)
        if m:
            f = int(m.group(1))
            data.hashes[f] = m.group(2).lower()
            data.counts[f] = int(m.group(3))
            continue
        dm = _DETAIL_HEAD_RE.match(line)
        if dm:
            f = int(dm.group(1))
            kind = dm.group(3)
            rest = dm.group(6)
            path_idx = rest.find(" path=")
            if path_idx >= 0:
                kv_part = rest[:path_idx]
                path = rest[path_idx + 6:]
            elif rest.startswith("path="):
                kv_part = ""
                path = rest[5:]
            else:
                kv_part = rest
                path = ""
            fields: Dict[str, float] = {}
            for tok in kv_part.split():
                if "=" in tok:
                    k, v = tok.split("=", 1)
                    fv = _parse_float(v)
                    if fv is not None:
                        fields[k] = fv
            data.details.setdefault(f, []).append((kind, path, fields))
    return data


def scan_log_for_fatals(log_text: str, check_cg: bool = True) -> List[str]:
    hits: List[str] = []
    for lineno, line in enumerate(log_text.splitlines(), start=1):
        for label, rx in FATAL_LOG_PATTERNS:
            if label == "drawn with no Cg program" and not check_cg:
                continue
            if rx.search(line):
                hits.append(f"[{label}] line {lineno}: {line.strip()[:180]}")
    return hits


def _load_rgb_array(path: pathlib.Path) -> Optional[Any]:
    if Image is None or np is None or not path.is_file():
        return None
    with Image.open(path) as im:
        return np.asarray(im.convert("RGB"), dtype=np.float32)


def screenshot_mae(path_a: pathlib.Path, path_b: pathlib.Path) -> Optional[float]:
    a = _load_rgb_array(path_a)
    b = _load_rgb_array(path_b)
    if a is not None and b is not None:
        if a.shape != b.shape:
            return 255.0
        return float(np.abs(a - b).mean())
    if path_a.is_file() and path_b.is_file():
        return 0.0 if path_a.read_bytes() == path_b.read_bytes() else 1.0
    return None


def screenshot_metrics(path: pathlib.Path) -> Optional[Dict[str, float]]:
    """Returns basic luma, non-black fraction, and high-frequency edge sharpness metrics."""
    arr = _load_rgb_array(path)
    if arr is None:
        return None
    luma = 0.299 * arr[:, :, 0] + 0.587 * arr[:, :, 1] + 0.114 * arr[:, :, 2]
    dx = np.abs(luma[:, 1:] - luma[:, :-1])
    dy = np.abs(luma[1:, :] - luma[:-1, :])
    edge_p99 = float(max(np.percentile(dx, 99.0), np.percentile(dy, 99.0))) if luma.size > 4 else 0.0
    edge_mean = float(0.5 * (dx.mean() + dy.mean())) if luma.size > 4 else 0.0
    lit_ratio = float((luma > 4.0).mean())
    return {
        "width": float(arr.shape[1]),
        "height": float(arr.shape[0]),
        "mean_luma": float(luma.mean()),
        "luma_std": float(luma.std()),
        "lit_ratio": lit_ratio,
        "edge_mean": edge_mean,
        "edge_p99": edge_p99,
    }


def find_shot(run_dir: pathlib.Path, frame: int) -> Optional[pathlib.Path]:
    """Locates a captured backbuffer PNG for `frame` across Radical probe naming patterns."""
    name = re.compile(rf"(?:shot-0*{frame}(?:-backbuffer)?|(?:frame-|f)0*{frame}-backbuffer)\.png")
    for folder in (run_dir, run_dir / "run"):
        for path in folder.glob("*.png"):
            if name.fullmatch(path.name) and path.is_file():
                return path
    return None


# ---------------------------------------------------------------------------
# Route definitions & per-route semantic oracles
# ---------------------------------------------------------------------------

@dataclasses.dataclass
class OracleResult:
    route: str
    passed: bool
    failures: List[str] = dataclasses.field(default_factory=list)
    notes: List[str] = dataclasses.field(default_factory=list)


@dataclasses.dataclass
class RouteSpec:
    name: str
    description: str
    frames: int
    bench_scene: Optional[str]
    bench_room: Optional[str]
    bench_menu: Optional[str]
    shots: Tuple[int, ...]
    detail_frames: Tuple[int, ...]
    extra_env: Dict[str, str]
    build_script: Callable[[], str]
    verify: Callable[[pathlib.Path, str, StateTsvData, int, bool], OracleResult]
    opt_in: bool = False
    vita_only: bool = False
    clear_vita_sandbox: bool = False


def _build_title_and_firstpress_script() -> str:
    # Start on MainMenu (Title screen), wait for full fade-in + input unlock (frame 160),
    # press Cross ONCE at frame 170 (testing zero first-press button drop), capture after at 220.
    sb = ScriptBuilder("Route 1: Title -> single Cross press -> MainMenu (zero first-press drop)")
    sb.comment("Single Cross press after full title fade-in (no warm-up press!)")
    sb.tap_button(170, BTN_CROSS, hold=5)
    sb.end(235)
    return sb.render()


def _verify_title_and_firstpress(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="title_and_firstpress", passed=True)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))

    if not re.search(r"MainMenu", log_text):
        res.failures.append("MainMenu scene load not observed in log")

    shot_before = find_shot(run_dir, 160)
    shot_after = find_shot(run_dir, 220)
    if shot_before is None or shot_after is None:
        res.failures.append(f"missing title/menu screenshots (before={shot_before}, after={shot_after})")
    else:
        mae = screenshot_mae(shot_before, shot_after)
        if mae is None or mae < 0.25:
            res.failures.append(f"single Cross press did not advance Title -> MainMenu (MAE={mae})")
        else:
            res.notes.append(f"Title->MainMenu single Cross diff MAE={mae:.3f}")
        m = screenshot_metrics(shot_before)
        if m is not None:
            if m["lit_ratio"] < 0.01:
                res.failures.append(f"Title screenshot appears blank (lit_ratio={m['lit_ratio']:.4f})")
            if m["edge_p99"] < 12.0:
                res.failures.append(
                    f"Title screenshot sharpness too low / possible downscale blur (edge_p99={m['edge_p99']:.2f} < 12.0)"
                )
            else:
                res.notes.append(f"Title sharpness edge_p99={m['edge_p99']:.2f} lit={m['lit_ratio']:.3f}")

    if 160 in state.hashes and 220 in state.hashes and state.hashes[160] == state.hashes[220]:
        res.failures.append("state.tsv hash unchanged between frame 160 (Title) and frame 220 (post-Cross)")

    res.passed = not res.failures
    return res


def _build_cryo_analog_and_door_script() -> str:
    # PEN_Wreck / Cryogenics: Left Analog Stick ONLY (0 D-pad events!).
    # Spawn is at (612.15, -290.90) east of the cryo pod; PEN_DoorS is at (607.21, -324.85).
    # Walk south along the east aisle, test +X and +Y in the clear aisle, step down into open floor,
    # walk -X across open floor to x~607.2, walk -Y straight into PEN_DoorS, and press Cross ONCE.
    sb = ScriptBuilder("Route 2: PEN_Wreck Cryogenics - Left Analog Stick ONLY 4-dir + PEN_DoorS traversal")
    sb.comment("Step south out of spawn along the clear east aisle")
    sb.hold_axis(40, 100, AXIS_LS_Y, 1.0)
    sb.comment("Right (+X): axis 0 = +1.0")
    sb.hold_axis(105, 130, AXIS_LS_X, 1.0)
    sb.comment("Up (+Y in clear east aisle): axis 1 = -1.0")
    sb.hold_axis(135, 165, AXIS_LS_Y, -1.0)
    sb.comment("Down (-Y past the cryo pod into open south floor): axis 1 = +1.0")
    sb.hold_axis(170, 250, AXIS_LS_Y, 1.0)
    sb.comment("Left (-X across open floor to PEN_DoorS X=607.2): axis 0 = -1.0")
    sb.hold_axis(255, 340, AXIS_LS_X, -1.0)
    sb.comment("Down (-Y straight into PEN_DoorS): axis 1 = +1.0")
    sb.hold_axis(345, 385, AXIS_LS_Y, 1.0)
    sb.comment("Single Cross press at PEN_DoorS to enter next room")
    sb.tap_button(392, BTN_CROSS, hold=5)
    sb.end(465)
    return sb.render()


PLAYER_PATH_PATTERNS = (
    r"(^|/)Character Root$",
    r"(^|/)Elster(\b|_)",
    r"(^|/)Player(\b|_)",
    r"CharacterRoot",
)


def _verify_cryo_analog_and_door(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="cryo_analog_and_door", passed=True)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))

    p_pre_r = state.find_position(102, PLAYER_PATH_PATTERNS)
    p_right = state.find_position(132, PLAYER_PATH_PATTERNS)
    p_up = state.find_position(167, PLAYER_PATH_PATTERNS)
    p_down = state.find_position(252, PLAYER_PATH_PATTERNS)
    p_left = state.find_position(342, PLAYER_PATH_PATTERNS)
    p_pre_door = state.find_position(388, PLAYER_PATH_PATTERNS)
    p_door = state.find_position(458, PLAYER_PATH_PATTERNS)

    missing = [name for name, val in (
        ("f102", p_pre_r), ("f132", p_right), ("f167", p_up),
        ("f252", p_down), ("f342", p_left), ("f388", p_pre_door), ("f458", p_door)
    ) if val is None]
    if missing:
        res.failures.append(f"missing player position DETAIL rows in state.tsv for frames: {', '.join(missing)}")
    else:
        assert p_pre_r and p_right and p_up and p_down and p_left and p_pre_door and p_door
        dx_right = p_right[0] - p_pre_r[0]
        dy_up = p_up[1] - p_right[1]
        dy_down = p_down[1] - p_up[1]
        dx_left = p_left[0] - p_down[0]

        if dx_right <= 1.5:
            res.failures.append(f"Left Stick RIGHT failed or inverted: dx={dx_right:.3f} (want > +1.5)")
        if dx_left >= -3.0:
            res.failures.append(f"Left Stick LEFT failed or inverted: dx={dx_left:.3f} (want < -3.0)")
        if dy_up <= 1.5:
            res.failures.append(f"Left Stick UP failed or inverted: dy={dy_up:.3f} (want > +1.5)")
        if dy_down >= -5.0:
            res.failures.append(f"Left Stick DOWN failed or inverted: dy={dy_down:.3f} (want < -5.0)")
        if p_door[1] >= -340.0 or (p_pre_door[1] - p_door[1]) <= 15.0:
            res.failures.append(
                f"PEN_DoorS single Cross press did not traverse into next room: pre_y={p_pre_door[1]:.2f} post_y={p_door[1]:.2f} (door_x={p_pre_door[0]:.2f}, want post_y < -340 and drop > 15)"
            )
        res.notes.append(
            f"LeftStick dx_R={dx_right:+.2f} dx_L={dx_left:+.2f} dy_U={dy_up:+.2f} dy_D={dy_down:+.2f} door_x={p_pre_door[0]:.2f} post_door_y={p_door[1]:.2f}"
        )

    res.passed = not res.failures
    return res


TURN_RELEASE_FRAMES = (38, 69, 81, 98, 115, 131)


def _build_cryo_turn_release_script() -> str:
    sb = ScriptBuilder("Cryo: turn from down to right without a neutral frame, then release")
    sb.hold_axis(40, 70, AXIS_LS_Y, 1.0)
    sb.hold_axis(70, 82, AXIS_LS_X, 1.0)
    sb.end(132)
    return sb.render()


def _verify_cryo_turn_release(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="cryo_turn_release", passed=False)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))

    for frame, axis, value in ((40, AXIS_LS_Y, 1), (70, AXIS_LS_Y, 0),
                               (70, AXIS_LS_X, 1), (82, AXIS_LS_X, 0)):
        event = f"input-script frame {frame}: axis joystick1 {axis} {value}"
        if not re.search(re.escape(event) + r"(?:\.0+)?(?:\s|$)", log_text):
            res.failures.append(f"missing {event}")

    positions = {}
    peak_tilt = 0.0
    for frame in TURN_RELEASE_FRAMES:
        roots = [fields for kind, path, fields in state.details.get(frame, [])
                 if kind == "go" and path.rsplit("/", 1)[-1] == "Character Root"]
        if len(roots) != 1 or not all(math.isfinite(roots[0].get(k, math.nan))
                                      for k in ("px", "py", "rx", "ry", "rz", "rw")):
            res.failures.append(f"f{frame}: expected one complete Character Root transform")
            continue
        root = roots[0]
        x, y, z, w = (root[k] for k in ("rx", "ry", "rz", "rw"))
        norm_sq = x * x + y * y + z * z + w * w
        if not math.isfinite(norm_sq) or norm_sq < 1e-12:
            res.failures.append(f"f{frame}: invalid Character Root rotation")
            continue
        # The root's local +Y must stay aligned with world -Z through any yaw.
        up_dot = -2 * (y * z + x * w) / norm_sq
        tilt = math.degrees(math.acos(max(-1.0, min(1.0, up_dot))))
        peak_tilt = max(peak_tilt, tilt)
        positions[frame] = (root["px"], root["py"])

    if len(positions) != len(TURN_RELEASE_FRAMES):
        return res
    down = positions[38][1] - positions[69][1]
    right = positions[81][0] - positions[69][0]
    # Allow 16 frames of deceleration before testing the game's 0.3-unit idle radius.
    drift = max(math.dist(positions[98], positions[f]) for f in (115, 131))
    if down <= 1.0 or right <= 0.2:
        res.failures.append(f"expected down then right movement, got down={down:.3f} right={right:.3f}")
    if drift > 0.3:
        res.failures.append(f"sliding after release: f98-131 XY drift={drift:.4f} (limit 0.3)")
    if peak_tilt > 0.1:
        res.failures.append(f"Character Root tilted {peak_tilt:.4f} degrees (limit 0.1)")
    res.notes.append(f"down={down:.3f} right={right:.3f} drift={drift:.5f} peak tilt={peak_tilt:.5f} deg")
    res.passed = not res.failures
    return res


# Sample every frame while pushing against the lip and releasing the stick.
BED_FRAMES = (38, 65, *range(90, 221), 240, 259, 285, 309)
BED_STICK = ((40, -1), (170, 0), (210, 1), (260, 0))


def _build_personell_bed_script() -> str:
    sb = ScriptBuilder("Personell: approach the bed between its shutters, stop and back away")
    for frame, value in BED_STICK:
        sb.axis(frame, AXIS_LS_Y, float(value))
    return sb.end(310).render()


def _verify_personell_bed(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="personell_bed", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if "activated room 'Personell' (RoomComp=True)" not in log_text:
        res.failures.append("missing Personell room activation")
    for frame, value in BED_STICK:
        event = f"input-script frame {frame}: axis joystick1 {AXIS_LS_Y} {value}"
        if not re.search(re.escape(event) + r"(?:\.0+)?(?:\s|$)", log_text):
            res.failures.append(f"missing {event}")

    positions = {}
    gaps = {}
    for frame in BED_FRAMES:
        rows = state.details.get(frame, [])
        roots = [r for kind, path, r in rows if kind == "go" and path.endswith("Character Origin/Character Root")]
        beds = [r for kind, path, r in rows if kind == "go" and path.endswith("Personell/Chunk/Static Objects/Bed")]
        if len(roots) != 1 or len(beds) != 1:
            res.failures.append(f"f{frame}: expected one player and one bed")
            continue
        root, bed = roots[0], beds[0]
        if not all(math.isfinite(root.get(k, math.nan)) for k in ("px", "py", "pz", "rx", "ry", "rz", "rw")):
            res.failures.append(f"f{frame}: incomplete player pose")
            continue
        if not all(abs(bed.get(k, math.inf) - v) < 0.01 for k, v in
                   (("px", 933.1), ("py", -580.21), ("sy", 1.735))):
            res.failures.append(f"f{frame}: unexpected bed transform")
            continue
        x, y, z, w = (root[k] for k in ("rx", "ry", "rz", "rw"))
        norm = x*x + y*y + z*z + w*w
        if abs(norm - 1) > 0.001 or abs(root["pz"]) > 0.1 or -2*(y*z + x*w) / norm < 0.99:
            res.failures.append(f"f{frame}: invalid capsule orientation or depth")
            continue
        positions[frame] = (root["px"], root["py"])
        # At local (0, 2, 0.5) the player capsule has its full 1.8-unit radius.
        # The lower lip of PEN-Bed_Wall spans the opening at world Y=-580.2318.
        # Rotate the sample into world space to account for turning during release.
        up_x, up_y = 2 * (x*y - z*w) / norm, 1 - 2 * (x*x + z*z) / norm
        forward_x, forward_y = 2 * (x*z + y*w) / norm, 2 * (y*z - x*w) / norm
        cx = root["px"] + 2 * up_x + 0.5 * forward_x
        cy = root["py"] + 2 * up_y + 0.5 * forward_y
        if 90 <= frame <= 209 and not 932 <= cx <= 936:
            res.failures.append(f"f{frame}: approach missed the bed opening at X={cx:.3f}")
        gaps[frame] = -580.2318 - 1.8 - cy
    if len(positions) != len(BED_FRAMES):
        return res

    closest = min(gaps, key=gaps.get)
    if gaps[closest] < -0.1:
        res.failures.append(f"bed penetration at f{closest}: {-gaps[closest]:.3f} world units")
    if math.dist(positions[38], (934.25, -590)) > 1 or max(gaps[f] for f in (145, 169, 209)) > 1:
        res.failures.append("did not approach and stay against the bed")
    drift = math.dist(positions[190], positions[209])
    reverse = positions[209][1] - positions[309][1]
    if drift > 0.3 or reverse < 4:
        res.failures.append(f"failed stop or reversal: drift={drift:.3f}, reverse={reverse:.3f}")
    res.notes.append(f"minimum clearance={gaps[closest]:.3f} at f{closest}, drift={drift:.3f}, reverse={reverse:.3f}")
    res.passed = not res.failures
    return res


CRYO_PANEL_FRAMES = (161, 208, 260)


def _build_cryo_panel_script() -> str:
    sb = ScriptBuilder("Cryogenics: open the override panel, toggle the center button twice")
    sb.axis(40, AXIS_LS_Y, -1.0)
    sb.button(83, BTN_CROSS, True)
    sb.axis(85, AXIS_LS_Y, 0.0)
    sb.button(87, BTN_CROSS, False)
    # The event camera centers its cursor on button 5 on entry.
    sb.tap_button(165, BTN_CROSS)
    sb.tap_button(225, BTN_CROSS)
    return sb.end(266).render()


def _verify_cryo_panel(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="cryo_panel", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if "activated room 'Cryogenics' (RoomComp=True)" not in log_text:
        res.failures.append("missing Cryogenics room activation")
    for frame in (83, 165, 225):
        for f, action in ((frame, "down"), (frame + 4, "up")):
            event = f"input-script frame {f}: button joystick1 {BTN_CROSS} {action}"
            if event not in log_text:
                res.failures.append(f"missing {event}")

    prefix = "Events/PEN_CryoOverride/Pivot/Empty/LAB_PatternLockButton "
    centers = []
    for frame in CRYO_PANEL_FRAMES:
        paths = {p for kind, p, _ in state.details.get(frame, []) if kind == "go"}
        if not all(f"{prefix}{i}" in paths for i in range(1, 10)):
            res.failures.append(f"f{frame}: missing active override buttons")
        lights = [i for i in range(1, 10) if any(p.startswith(f"{prefix}{i}/Point light") for p in paths)]
        expected = [5] if frame == 208 else []
        if lights != expected:
            res.failures.append(f"f{frame}: lit buttons {lights}, expected {expected}")

        # Check the displayed button, independently of the active point light.
        shot = find_shot(run_dir, frame)
        rgb = _load_rgb_array(shot) if shot and "-rt-" not in shot.name else None
        if rgb is None:
            res.failures.append(f"f{frame}: need backbuffer, NumPy and Pillow")
            continue
        h, w = rgb.shape[:2]
        r = max(1, h // 32)

        def brightness(x: int) -> float:
            return float(rgb[h // 2 - r:h // 2 + r, x - r:x + r].mean())

        center = brightness(w // 2)
        centers.append(center)
        sides = max(brightness(w * 40 // 100), brightness(w * 60 // 100))
        res.notes.append(f"f{frame}: center={center:.1f}, sides={sides:.1f}")
        correct = center > sides + 60 if expected else 5 < center < sides + 40
        if not 5 < sides < 125 or not correct:
            res.failures.append(f"f{frame}: incorrect center button feedback")
    if len(centers) == 3:
        before, lit, after = centers
        if lit < max(before, after) + 60 or abs(before - after) > 25:
            res.failures.append("center button feedback did not brighten and return to baseline")
    res.passed = not res.failures
    return res


MANUAL_FRAMES = (152, 204, 254, 304, 354, 404, 454)


def _build_field_manual_script() -> str:
    sb = ScriptBuilder("Stern Hall, approach FieldGuide from the south")
    sb.axis(40, AXIS_LS_Y, -1.0)
    sb.button(83, BTN_CROSS, True)
    sb.axis(85, AXIS_LS_Y, 0.0)
    sb.button(87, BTN_CROSS, False)
    for frame in (170, 220, 270, 320, 370, 420):
        sb.tap_dpad(frame, "left" if frame == 370 else "right")
    return sb.end(460).render()


def _verify_field_manual(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="field_manual", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if "activated room 'Stern Hall' (RoomComp=True)" not in log_text:
        res.failures.append("missing Stern Hall room activation")
    if not any(k == "go" and p.endswith("/FieldGuide") for k, p, _ in state.details.get(82, [])):
        res.failures.append("missing FieldGuide before opening the manual")

    pages = {}
    counters = {}
    for frame in MANUAL_FRAMES:
        if not any(k == "go" and p.endswith("/Book Content") for k, p, _ in state.details.get(frame, [])):
            res.failures.append(f"f{frame}: missing active book content")
        shot = find_shot(run_dir, frame)
        rgb = _load_rgb_array(shot) if shot and "-rt-" not in shot.name else None
        if rgb is None:
            res.failures.append(f"f{frame}: need backbuffer, NumPy and Pillow")
            continue

        # Keep gray and white glyphs, excluding the orange cover and the FPS overlay.
        h, w = rgb.shape[:2]
        ink = rgb.min(axis=2) >= 110
        body = ink[h * 128 // 544:h * 374 // 544, w // 10:-w // 10]
        pages[frame] = body
        strokes = (body[:, 1:] & ~body[:, :-1]).sum(axis=1)
        text_rows = int((strokes >= 6).sum())
        res.notes.append(f"f{frame}: text rows={text_rows}, ink={body.sum()}")
        orange = (rgb[:, :, 0] - rgb[:, :, 1] > 65).mean() >= 0.002
        if frame == 152:
            if text_rows or not orange:
                res.failures.append("expected an orange cover without body text")
            continue
        if orange:
            res.failures.append(f"f{frame}: cover still visible behind manual text")
        if text_rows < 3 or (frame >= 254 and body.mean() < 0.0025):
            res.failures.append(f"f{frame}: missing manual text")
        # Only one compact line of counter glyphs belongs in the footer.
        footer = ink[h * 374 // 544:, w // 10:-w // 10]
        left = footer.shape[1] * 3 // 8
        counter = footer[h * 3 // 544:h * 96 // 544, left:-left]
        counters[frame] = counter
        rows = np.flatnonzero(counter.any(axis=1))
        if (body[-3:].any() or footer.sum() - counter.sum() > 10 or
                (rows.size and rows[-1] - rows[0] > h // 20)):
            res.failures.append(f"f{frame}: text extends into footer")
        starts = (counter[:, 1:] & ~counter[:, :-1]).sum(axis=1)
        if frame >= 254 and (counter.sum() < 15 or not (starts >= 3).any()):
            res.failures.append(f"f{frame}: missing page indicator")

    if len(pages) != len(MANUAL_FRAMES):
        return res
    if len({page.shape for page in pages.values()}) != 1:
        res.failures.append("manual capture size changed")
        return res
    if any(np.array_equal(counters[a], counters[b]) for a, b in ((254, 304), (304, 354))):
        res.failures.append("page indicator did not change")
    # Expect cover, title, three different body pages, then revisit pages 4 and 5.
    if pages[204].sum() >= min(pages[f].sum() for f in (254, 304, 354)):
        res.failures.append("expected a separate title page")
    changes = [(pages[a] != pages[b]).mean() for a, b in ((204, 254), (254, 304), (304, 354), (254, 354))]
    repeats = [(pages[a] != pages[b]).mean() for a, b in ((304, 404), (354, 454))]
    if min(changes) < 0.001 or max(repeats) > min(changes) / 3:
        res.failures.append("manual pages did not turn or match on revisit")
    res.passed = not res.failures
    return res


SCHOOL_FRAMES = (835, 1025, 1045, 1046, 1047, 1060, 1080)
SCHOOL_SHOTS = (835, 1080)
_SCHOOL_CLASSROOM = "Events/ROT_School/RES_School/Classroom"
_SCHOOL_LIBRARY = "Events/ROT_School/RES_School/Classroom_1"
_SCHOOL_LIBRARY_PROPS = "Events/ROT_School/RES_School/LibraryFurniture"
_SCHOOL_WALKER = "Events/ROT_School/CameraOrigin/Walker"


def _build_school_visibility_script() -> str:
    # Enter Events/ROT_School through the normal RES_School intro transition so
    # ZoomInPoint._active enables EventWalking, then traverse from CullZoneClassRoom
    # out through the gap and into CullZoneLibrary to verify SchoolPotato::Update().
    # Note: current Radical Physics3D CharacterController overlaps Walker's child
    # Interactor BoxCollider (layer 16 vs 17), ejecting Walker by 1.600 units/frame
    # during EventWalking.Move. Once fixed in Radical, recalibrate this path to walk
    # through Interaction_1/RadioBuildingDoor and Interaction_4/RadioBuildingDoor so
    # SchoolPotato's classroom door-open continuation is exercised alongside culling.
    sb = ScriptBuilder("RES_School: skip intro cutscenes, leave classroom cull zone, stay inside library")
    sb.comment("Skip Adler Intro 2 and Isa School cutscenes with Circle holds")
    sb.button(40, BTN_CIRCLE, True)
    sb.button(165, BTN_CIRCLE, False)
    sb.button(185, BTN_CIRCLE, True)
    sb.button(310, BTN_CIRCLE, False)
    sb.comment("Dismiss Isa's three intro dialogue lines")
    for frame in (490, 520, 590, 620, 700, 730, 790, 820):
        sb.tap_button(frame, BTN_CROSS)
    sb.comment("Turn camera (+156 deg) and move from CullZoneClassRoom into CullZoneLibrary")
    sb.hold_axis(840, 996, AXIS_RS_X, 1.0)
    sb.hold_axis(1005, 1038, AXIS_LS_Y, 1.0)
    return sb.end(1085).render()


def _verify_school_visibility(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="school_visibility", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if "loading scene 'RES_School'" not in log_text:
        res.failures.append("missing RES_School scene load")
    for event in (
        f"input-script frame 40: button joystick1 {BTN_CIRCLE} down",
        f"input-script frame 165: button joystick1 {BTN_CIRCLE} up",
        f"input-script frame 185: button joystick1 {BTN_CIRCLE} down",
        f"input-script frame 310: button joystick1 {BTN_CIRCLE} up",
        f"input-script frame 840: axis joystick1 {AXIS_RS_X} 1",
        f"input-script frame 996: axis joystick1 {AXIS_RS_X} 0",
        f"input-script frame 1005: axis joystick1 {AXIS_LS_Y} 1",
        f"input-script frame 1038: axis joystick1 {AXIS_LS_Y} 0",
    ):
        if not re.search(re.escape(event) + r"(?:\.0+)?(?:\s|$)", log_text):
            res.failures.append(f"missing {event}")

    expected_active = {
        835: (True, False, False),
        1025: (False, False, False),
        1045: (False, True, True),
        1046: (False, True, True),
        1047: (False, True, True),
        1060: (False, True, True),
        1080: (False, True, True),
    }
    walker_pos: Dict[int, Tuple[float, float]] = {}
    for frame in SCHOOL_FRAMES:
        rows = state.details.get(frame, [])
        paths = {p for kind, p, _ in rows if kind == "go"}
        walkers = [r for kind, p, r in rows if kind == "go" and p == _SCHOOL_WALKER]
        if len(walkers) != 1:
            res.failures.append(f"f{frame}: missing active ROT_School Walker")
            continue
        w = walkers[0]
        if not all(math.isfinite(w.get(k, math.nan)) for k in ("px", "py", "pz")):
            res.failures.append(f"f{frame}: incomplete Walker position")
            continue
        px, pz = w["px"], w["pz"]
        walker_pos[frame] = (px, pz)
        if frame == 835 and not (2289.45 <= px <= 2338.89 and -246.96 <= pz <= -199.56):
            res.failures.append(f"f{frame}: Walker ({px:.2f}, {pz:.2f}) not inside CullZoneClassRoom")
        elif frame == 1025 and not (-267.70 < pz < -246.96):
            res.failures.append(f"f{frame}: Walker ({px:.2f}, {pz:.2f}) not in gap outside cull zones")
        elif frame >= 1045 and not (2290.68 <= px <= 2340.12 and -315.10 <= pz <= -267.70):
            res.failures.append(f"f{frame}: Walker ({px:.2f}, {pz:.2f}) not inside CullZoneLibrary")

        actual = (
            _SCHOOL_CLASSROOM in paths,
            _SCHOOL_LIBRARY in paths,
            _SCHOOL_LIBRARY_PROPS in paths,
        )
        exp = expected_active[frame]
        if actual != exp:
            res.failures.append(
                f"f{frame}: school chunks (Classroom={actual[0]}, Classroom_1={actual[1]}, "
                f"LibraryFurniture={actual[2]}), expected {exp}"
            )
        res.notes.append(
            f"f{frame}: walker=({px:.2f},{pz:.2f}) cls={actual[0]} lib={actual[1]}/{actual[2]}"
        )

    shots_loaded: Dict[int, pathlib.Path] = {}
    for frame in SCHOOL_SHOTS:
        shot = find_shot(run_dir, frame)
        if shot is None or "-rt-" in shot.name:
            res.failures.append(f"f{frame}: missing school backbuffer")
            continue
        m = screenshot_metrics(shot)
        if m is None:
            res.failures.append(f"f{frame}: need backbuffer, NumPy and Pillow")
            continue
        if (
            m["lit_ratio"] < 0.05
            or m["mean_luma"] < 0.8
            or m["edge_mean"] < 0.05
            or m["luma_std"] < 1.0
        ):
            res.failures.append(
                f"f{frame}: school view appears blank or uniform "
                f"(lit_ratio={m['lit_ratio']:.4f}, luma={m['mean_luma']:.2f}, "
                f"std={m['luma_std']:.2f}, edge={m['edge_mean']:.3f})"
            )
        else:
            shots_loaded[frame] = shot
            res.notes.append(
                f"f{frame}: lit_ratio={m['lit_ratio']:.3f} mean_luma={m['mean_luma']:.2f} "
                f"std={m['luma_std']:.2f} edge={m['edge_mean']:.3f}"
            )

    if 835 in shots_loaded and 1080 in shots_loaded:
        mae = screenshot_mae(shots_loaded[835], shots_loaded[1080])
        if mae is not None and mae < 1.0:
            res.failures.append(f"classroom to library view did not change (MAE={mae:.3f})")
        elif mae is not None:
            res.notes.append(f"classroom->library MAE={mae:.2f}")

    res.passed = not res.failures
    return res


SIDESTEP_WINDOW = tuple(range(525, 724, 2))
SIDESTEP_WEST_WINDOW = (535, 615)
SIDESTEP_EAST_WINDOW = (620, 700)
SIDESTEP_DETAIL_FRAMES = (38, 285, 500) + SIDESTEP_WINDOW
SIDESTEP_SHOTS = (345, 530, 575, 660)
_EQUIPPED_FLAREGUN_SUFFIX = "/WeaponMount/Weapons/FlareGun"


def _completed_step_arcs(
    samples: Sequence[Tuple[int, float]],
    ground_max: float = 0.03,
    lift_thresh: float = 0.05,
    min_peak: float = 0.08,
    min_lifted: int = 3,
) -> List[Tuple[int, float, int]]:
    """Returns (peak_frame, peak_lift, lifted_count) for each grounded->peak->grounded arc."""
    arcs: List[Tuple[int, float, int]] = []
    seen_ground = False
    in_arc = False
    peak_f = -1
    peak_v = -math.inf
    lifted = 0

    for frame, lift in samples:
        if lift <= ground_max:
            if in_arc:
                if peak_v >= min_peak and lifted >= min_lifted:
                    arcs.append((peak_f, peak_v, lifted))
                in_arc = False
                peak_f = -1
                peak_v = -math.inf
                lifted = 0
            seen_ground = True
        elif seen_ground:
            if not in_arc:
                in_arc = True
                peak_f = frame
                peak_v = lift
                lifted = 1 if lift >= lift_thresh else 0
            else:
                if lift > peak_v:
                    peak_f = frame
                    peak_v = lift
                if lift >= lift_thresh:
                    lifted += 1
    return arcs


def _build_sidestep_foot_lift_script() -> str:
    # EXC_Mines Office (Save Room): pick up FlareGun, equip it in Inventory, move onto
    # the open floor, hold Aim (Rear L for Vita + AXIS_LT for PC Xbox 360 map), and
    # sidestep west then east so ikSidestepFootPlacer::LateUpdate() runs full step arcs.
    sb = ScriptBuilder("EXC_Mines Office (Save Room): equip FlareGun, aim and sidestep west/east")
    sb.comment("Approach FlareGun pickup and dismiss pickup dialogue")
    sb.hold_axis(40, 52, AXIS_LS_Y, 1.0)
    for frame in (55, 130, 195, 260):
        sb.tap_button(frame, BTN_CROSS)
    sb.comment("Open Inventory, select FlareGun, equip and close")
    sb.tap_button(290, BTN_SQUARE)
    sb.tap_dpad(315, "right")
    sb.tap_button(335, BTN_CROSS)
    sb.tap_button(355, BTN_CROSS)
    sb.tap_button(380, BTN_CIRCLE)
    sb.comment("Walk north and west onto clear office floor")
    sb.hold_axis(400, 445, AXIS_LS_Y, -1.0)
    sb.hold_axis(450, 485, AXIS_LS_X, -1.0)
    sb.comment("Hold Aim (Rear L on Vita, AXIS_LT on PC) and sidestep west then east")
    sb.backtouch_tap(505, contact_id=0, x=0.20, y=0.50, hold=220)
    sb.axis(505, AXIS_LT, 1.0)
    sb.hold_axis(535, 615, AXIS_LS_X, -1.0)
    sb.hold_axis(620, 700, AXIS_LS_X, 1.0)
    sb.axis(725, AXIS_LT, 0.0)
    return sb.end(735).render()


def _verify_sidestep_foot_lift(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="sidestep_foot_lift", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if "activated room 'Office (Save Room)' (RoomComp=True)" not in log_text:
        res.failures.append("missing Office (Save Room) room activation")
    for event in (
        "input-script frame 505: backtouch 0 down 0.200 0.500",
        f"input-script frame 505: axis joystick1 {AXIS_LT} 1",
        f"input-script frame 535: axis joystick1 {AXIS_LS_X} -1",
        f"input-script frame 615: axis joystick1 {AXIS_LS_X} 0",
        f"input-script frame 620: axis joystick1 {AXIS_LS_X} 1",
        f"input-script frame 700: axis joystick1 {AXIS_LS_X} 0",
        f"input-script frame 725: axis joystick1 {AXIS_LT} 0",
        "input-script frame 725: backtouch 0 up",
    ):
        if not re.search(re.escape(event) + r"(?:\.0+)?(?:\s|$)", log_text):
            res.failures.append(f"missing {event}")

    rows_38 = state.details.get(38, [])
    rows_285 = state.details.get(285, [])
    rows_500 = state.details.get(500, [])
    office_after = any(
        k == "go" and (p == "Office (Save Room)" or p.startswith("Office (Save Room)/"))
        for k, p, _ in rows_285
    )
    weapon_before = any(
        k == "go" and p.endswith("/ItemPickup_FlareGun") for k, p, _ in rows_38
    )
    weapon_after = any(
        k == "go" and p.endswith("/ItemPickup_FlareGun") for k, p, _ in rows_285
    )
    if not office_after:
        res.failures.append("f285: missing active Office (Save Room) telemetry at pickup completion")
    if not weapon_before or weapon_after:
        res.failures.append(
            f"expected FlareGun pickup transition (before={weapon_before}, after={weapon_after})"
        )

    flares_500 = [
        r for k, p, r in rows_500
        if k == "go" and p.endswith(_EQUIPPED_FLAREGUN_SUFFIX)
    ]
    if len(flares_500) != 1 or not all(
        math.isfinite(flares_500[0].get(axis, math.nan)) for axis in ("px", "py", "pz")
    ):
        res.failures.append("f500: missing or non-finite equipped WeaponMount/Weapons/FlareGun")

    root_x: Dict[int, float] = {}
    feet_lifts: Dict[str, List[Tuple[int, float]]] = {"Left": [], "Right": []}
    feet_xs: Dict[str, List[float]] = {"Left": [], "Right": []}
    missing_frames = 0
    missing_weapon_frames = 0
    for frame in SIDESTEP_WINDOW:
        rows = state.details.get(frame, [])
        roots = [r for k, p, r in rows if k == "go" and p.endswith("Character Origin/Character Root")]
        ctrs = [r for k, p, r in rows if k == "go" and p.endswith("/IK Walker/Center")]
        lefts = [r for k, p, r in rows if k == "go" and p.endswith("/IK Walker/Center/Left")]
        rights = [r for k, p, r in rows if k == "go" and p.endswith("/IK Walker/Center/Right")]
        flares = [r for k, p, r in rows if k == "go" and p.endswith(_EQUIPPED_FLAREGUN_SUFFIX)]
        if len(flares) != 1:
            missing_weapon_frames += 1
        elif not all(math.isfinite(flares[0].get(axis, math.nan)) for axis in ("px", "py", "pz")):
            res.failures.append(f"f{frame}: non-finite equipped WeaponMount/Weapons/FlareGun transform")
        if len(roots) != 1 or len(ctrs) != 1 or len(lefts) != 1 or len(rights) != 1:
            missing_frames += 1
            continue
        root, ctr, left, right = roots[0], ctrs[0], lefts[0], rights[0]
        if not all(
            math.isfinite(tr.get(axis, math.nan))
            for tr in (root, ctr, left, right)
            for axis in ("px", "py", "pz")
        ):
            res.failures.append(f"f{frame}: non-finite player or IK foot transform")
            continue
        root_x[frame] = root["px"]
        for name, ft in (("Left", left), ("Right", right)):
            # In SIGNALIS top-down rooms, -Z is up so foot lift is center.pz - foot.pz.
            feet_lifts[name].append((frame, ctr["pz"] - ft["pz"]))
            feet_xs[name].append(ft["px"])

    if missing_weapon_frames:
        res.failures.append(
            f"missing equipped WeaponMount/Weapons/FlareGun on {missing_weapon_frames} aiming frames"
        )
    if missing_frames:
        res.failures.append(f"missing player/IK Walker transforms on {missing_frames} aiming frames")
    elif not res.failures or len(root_x) == len(SIDESTEP_WINDOW):
        if 531 in root_x and 615 in root_x and 701 in root_x:
            west_dx = root_x[531] - root_x[615]
            east_dx = root_x[701] - root_x[615]
            if west_dx < 2.0 or east_dx < 2.0:
                res.failures.append(
                    f"insufficient aiming sidestep travel (west_dx={west_dx:.2f}, east_dx={east_dx:.2f})"
                )
            else:
                res.notes.append(f"aim sidestep west_dx={west_dx:.2f}, east_dx={east_dx:.2f}")
        else:
            res.failures.append("missing anchor root samples at f531/f615/f701")

        for name in ("Left", "Right"):
            samples = feet_lifts[name]
            if len(samples) != len(SIDESTEP_WINDOW):
                continue
            vals = [v for _, v in samples]
            base = [abs(v) for f, v in samples if f <= 533]
            if max(base) > 0.03:
                res.failures.append(f"{name} foot not grounded before sidestep (baseline max={max(base):.4f})")
            if min(vals) < -0.05 or max(vals) > 0.60:
                res.failures.append(
                    f"{name} foot lift out of physical range (min={min(vals):.4f}, max={max(vals):.4f})"
                )
            dir_notes = []
            for dir_name, (start_f, end_f) in (
                ("west", SIDESTEP_WEST_WINDOW),
                ("east", SIDESTEP_EAST_WINDOW),
            ):
                dir_samples = [(f, v) for f, v in samples if start_f <= f <= end_f]
                arcs = _completed_step_arcs(dir_samples)
                if not arcs:
                    dir_vals = [v for _, v in dir_samples]
                    dir_max = max(dir_vals) if dir_vals else math.nan
                    dir_min = min(dir_vals) if dir_vals else math.nan
                    dir_lifted = sum(1 for v in dir_vals if v >= 0.05)
                    if not dir_vals or dir_max < 0.08 or dir_lifted < 3:
                        res.failures.append(
                            f"{name} foot did not lift cleanly during {dir_name} sidestep "
                            f"(f{start_f}-f{end_f}: max={dir_max:.4f}, lifted_frames={dir_lifted})"
                        )
                    else:
                        res.failures.append(
                            f"{name} foot did not complete a rise/peak/return arc during {dir_name} sidestep "
                            f"(f{start_f}-f{end_f}: min={dir_min:.4f}, max={dir_max:.4f})"
                        )
                else:
                    best_f, best_v, best_lifted = max(arcs, key=lambda item: item[1])
                    dir_notes.append(f"{dir_name}={best_v:.4f}@f{best_f}({best_lifted})")
            foot_dx = max(feet_xs[name]) - min(feet_xs[name])
            if foot_dx < 1.5:
                res.failures.append(f"{name} foot horizontal span too small ({foot_dx:.2f})")
            if dir_notes:
                res.notes.append(f"{name}: {' '.join(dir_notes)} dx={foot_dx:.2f}")

    shots_loaded: Dict[int, pathlib.Path] = {}
    for frame in (530, 575):
        shot = find_shot(run_dir, frame)
        if shot is None or "-rt-" in shot.name:
            res.failures.append(f"f{frame}: missing aiming backbuffer")
            continue
        m = screenshot_metrics(shot)
        if m is None:
            res.failures.append(f"f{frame}: need backbuffer, NumPy and Pillow")
            continue
        if m["lit_ratio"] < 0.05 or m["edge_mean"] < 0.1 or m["luma_std"] < 2.0:
            res.failures.append(
                f"f{frame}: aiming frame appears blank or uniform "
                f"(lit_ratio={m['lit_ratio']:.4f}, std={m['luma_std']:.2f}, edge={m['edge_mean']:.3f})"
            )
        else:
            shots_loaded[frame] = shot
            res.notes.append(
                f"f{frame}: lit_ratio={m['lit_ratio']:.3f} mean_luma={m['mean_luma']:.2f} "
                f"std={m['luma_std']:.2f} edge={m['edge_mean']:.3f}"
            )
    if 530 in shots_loaded and 575 in shots_loaded:
        mae = screenshot_mae(shots_loaded[530], shots_loaded[575])
        if mae is not None and mae < 0.05:
            res.failures.append(f"aiming sidestep frames showed no visual change (MAE={mae:.4f})")
        elif mae is not None:
            res.notes.append(f"aim sidestep MAE(530,575)={mae:.3f}")

    res.passed = not res.failures
    return res


def _tape_controls_xml(layout: int) -> bytes:
    # Reproduce the two identical positive Circle bindings on Move X. A valid
    # right-stick Move Y makes silently falling back to stock controls observable.
    buttons = ((12, 16), (22, 17), (11, 17), (2, 6), (7, 7), (6, 8), (14, 9),
               (16, 11), (9, 6), (3, 6), (4, 7), (21, 12), (8, 13), (17, 10),
               (25, 8), (5, 10), (9, 11))
    rows = [(action, 0, element, 1, 0) for action, element in buttons]
    rows.extend((action, 1, element, 1, 0) for action, element in ((12, 18), (22, 19), (11, 19)))
    rows.extend(((0, 0, 7, 1, 1), (0, 0, 7, 1, 1), (11, 0, 0, 0, 0), (1, 0, 3, 0, 0),
                 (12, 0, 1, 0, 0), (27, 0, 2, 0, 0), (28, 0, 1, 0, 0),
                 (29, 0, 4, 0, 1), (10, 0, 5, 0, 1)))
    lines = ['<VitaControls version="1">', f'<Map categoryId="0" layoutId="{layout}">']
    for action, pole, element, kind, axis_range in rows:
        lines.append(f'<Bind action="{action}" pole="{pole}" elem="{element}" type="{kind}" '
                     f'range="{axis_range}" invert="0" />')
    return "\n".join([*lines, "</Map>", "</VitaControls>", ""]).encode("ascii")


MIRROR_FRAMES = (300, 480, 660)


def _build_overlook_mirror_script() -> str:
    sb = ScriptBuilder("Overlook bathroom: face the sinks, step left and turn back right")
    sb.hold_axis(330, 350, AXIS_LS_X, -1.0)
    sb.hold_axis(510, 530, AXIS_LS_X, 1.0)
    return sb.end(720).render()


def _verify_overlook_mirror(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    result = OracleResult(route="overlook_mirror", passed=False)
    result.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if exit_code or "RESULT exit 0" not in log_text:
        result.failures.append("missing clean run exit")
    if "activated room 'OverlookBathroom' (RoomComp=True)" not in log_text:
        result.failures.append("missing bathroom activation")
    if np is None or Image is None:
        result.failures.append("overlook_mirror requires NumPy and Pillow")
        return result
    shots = []
    for frame in MIRROR_FRAMES:
        path = find_shot(run_dir, frame)
        image = _load_rgb_array(path) if path else None
        if image is None or image.shape != (544, 960, 3):
            result.failures.append(f"f{frame}: expected a 960x544 Vita backbuffer")
            return result
        shots.append(image)
    # Sample above the character's head, inside the two illuminated mirror panes.
    # The two unlit panes measure unrelated flicker and dust in the same room.
    images = np.stack(shots)
    lit = np.concatenate((images[:, 105:139, 369:420], images[:, 105:139, 438:488]), axis=2)
    dark = np.concatenate((images[:, 105:139, 238:289], images[:, 105:139, 303:354]), axis=2)
    actor = images[:, 180:236, 370:491]
    red = [int(((im[:, :, 0] > 32) & (im[:, :, 0] - im[:, :, 1:].max(axis=2) > 10)).sum()) for im in lit]
    result.notes.append(f"red chest pixels in reflected area {red}")
    if max(red) < 16 or max(red) - min(red) < 10:
        result.failures.append("expected the reflected red chest panel to change as the player turns")

    def changed(region, i, j):
        diff = region[j] - region[i]
        diff -= np.median(diff, axis=(0, 1))
        return int((np.abs(diff).max(axis=2) > 12).sum())

    # The return reaches the same sink with a different facing. Check it
    # directly so a static texture that blanks during the turn cannot pass.
    for i, j in ((0, 1), (1, 2), (0, 2)):
        body, pane, control = (changed(region, i, j) for region in (actor, lit, dark))
        label = f"f{MIRROR_FRAMES[i]}-{MIRROR_FRAMES[j]}"
        result.notes.append(f"{label} changed pixels in player={body}, mirror={pane}, control={control}")
        if (j == i + 1 and body < 200) or pane < max(32, 4 * control) or pane > lit.shape[1] * lit.shape[2] // 2:
            result.failures.append(f"{label}: missing player or localized mirror motion")
    result.passed = not result.failures
    return result


def _build_tape_pickup_script(vertical: int = AXIS_LS_Y) -> str:
    sb = ScriptBuilder("Mess Hall: approach the terminal and pick up Adhesive Tape")
    sb.axis(40, vertical, -1.0)
    sb.button(83, BTN_CROSS, True)
    sb.axis(85, vertical, 0.0)
    sb.button(87, BTN_CROSS, False)
    # Test each stick axis separately. A vertical-only cursor selects the monitor.
    sb.hold_axis(200, 233, AXIS_LS_X, -1.0)
    sb.hold_axis(253, 260, vertical, 1.0)
    for frame in (290, 365, 430, 495):
        sb.tap_button(frame, BTN_CROSS, hold=6)
    return sb.end(555).render()


def _verify_tape_pickup(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="tape_pickup", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    # A missing or truncated DETAIL line must never count as collecting the tape.
    for frame in (165, 342, 545):
        details = state.details.get(frame, [])
        if state.counts.get(frame) != len(details) or not details:
            res.failures.append(f"f{frame}: incomplete state capture")
        for kind, path, fields in details:
            if kind != "go":
                continue
            if not path or not all(math.isfinite(fields.get(k, math.nan)) for k in ("px", "py", "pz")):
                res.failures.append(f"f{frame}: malformed GameObject telemetry")
                break
    for frame, expected in ((165, True), (545, False)):
        if state.find_position(frame, (r"/PEN_PC/CameraOrigin/CameraPivot/EventCameraPC$",)) is None:
            res.failures.append(f"f{frame}: missing active Mess Hall terminal camera")
        if state.find_position(frame, (r"/PEN_PC/PEN_PC/Keyboard$",)) is None:
            res.failures.append(f"f{frame}: missing terminal keyboard telemetry")
        present = any(path.casefold().endswith("/pen_pc/tapepickup") for _, path, _ in state.details.get(frame, []))
        if present != expected:
            res.failures.append(f"f{frame}: TapePickup present={present}, expected {expected}")
    if np is None or Image is None:
        res.failures.append("tape_pickup requires NumPy and Pillow for cursor checks")
        return res
    # On hover the reticle becomes a white hand. Its hotspot differs from
    # the reticle, so compare the two hand positions for vertical movement.
    positions = []
    for frame, expected_y in ((165, None), (236, 290), (275, 314)):
        shot = find_shot(run_dir, frame)
        if shot is None:
            res.failures.append(f"f{frame}: missing terminal backbuffer")
            continue
        rgb = _load_rgb_array(shot)
        h, w = rgb.shape[:2]
        tape = rgb[200:360, 176:310]
        y, x = np.where(tape.min(axis=2) > 100)
        if expected_y is None:
            # The initial reticle has four white marks around the dark screen center.
            # The Vita reference has 12 lit pixels here and ~1000 on the left monitor text.
            center = rgb[266:279, 474:487].min(axis=2) > 100
            if ((w, h) != (960, 544) or not 8 <= center.sum() <= 32 or
                    not all(zone.any() for zone in (center[:5, 5:8], center[8:, 5:8],
                                                    center[5:8, :5], center[5:8, 8:]))):
                res.failures.append("f165: missing initial cursor at the terminal center")
            if (rgb[200:320, 326:430].min(axis=2) > 100).sum() < 100:
                res.failures.append("f165: blank terminal display")
            if len(y) > 16:
                res.failures.append("cursor already on tape before horizontal input")
            continue
        # Vita backbuffers show 138 and 184 bright pixels near (261, 290)
        # and (261, 314). Reject isolated highlights and broad white overlays.
        if ((w, h) != (960, 544) or not 75 <= len(y) <= 260 or
                abs(np.median(x) + 176 - 261) > 12 or abs(np.median(y) + 200 - expected_y) > 14 or
                np.ptp(x) > 26 or np.ptp(y) > 40):
            res.failures.append(f"f{frame}: cursor did not reach the tape left of the monitor")
            continue
        positions.append((np.median(x) / w, np.median(y) / h))
    if len(positions) == 2:
        (x1, y1), (x2, y2) = positions
        if abs(x2 - x1) > 0.02 or y2 - y1 < 0.015:
            res.failures.append("cursor did not move down across the tape")
    prompt = find_shot(run_dir, 342)
    if prompt is None or _dialogue_panel(_load_rgb_array(prompt)) != "text":
        res.failures.append("f342: missing or blank tape pickup prompt on the backbuffer")
    preview = prompt.parent / "shot-342-rt-ItemCamera.png" if prompt else None
    if preview is None or not preview.is_file():
        res.failures.append("f342: missing item preview at the tape pickup prompt")
    else:
        bright = (_load_rgb_array(preview).min(axis=2) > 100).mean()
        if not 0.04 < bright < 0.30:
            res.failures.append("f342: blank or obscured item preview")
    if state.find_position(342, (r"/ItemCamera/3DObjHolder/Adhesive Tape\(Clone\)$",)) is None:
        res.failures.append("f342: missing Adhesive Tape in item preview")
    res.passed = not res.failures
    return res


def _build_cockpit_dialogue_script() -> str:
    # The Flight Deck event starts on door traversal. Warping there skips its camera.
    sb = ScriptBuilder("Forward Hall: enter Flight Deck, inspect the left controls and dismiss")
    sb.axis(40, AXIS_LS_Y, 1.0)
    sb.tap_button(83, BTN_CROSS)
    sb.axis(100, AXIS_LS_Y, 0.0)
    sb.tap_button(215, BTN_CROSS, hold=5)
    sb.tap_button(315, BTN_CROSS, hold=5)
    sb.axis(420, AXIS_LS_X, -0.8)
    sb.axis(420, AXIS_LS_Y, 0.65)
    sb.tap_button(455, BTN_CROSS)
    sb.axis(460, AXIS_LS_X, 0.0)
    sb.axis(460, AXIS_LS_Y, 0.0)
    sb.tap_button(850, BTN_CROSS)
    sb.end(950)
    return sb.render()


def _dialogue_panel(rgb: Any) -> str:
    """Detect the dialogue borders, then look for text strokes inside them."""
    h, w = rgb.shape[:2]
    # Both 640-wide pixel-perfect and 960-wide fitted presentations cover this strip.
    strip = rgb[:, w * 36 // 100:w * 64 // 100]
    white = strip.min(axis=2) > 110
    borders = np.flatnonzero(white.mean(axis=1) > 0.85)
    borders = borders[borders >= h * 0.58]
    if len(borders) < 2 or not h * 0.10 <= borders[-1] - borders[0] <= h * 0.24:
        return "closed"
    # Ignore border bloom and the bottom row with the advance prompt. A single
    # icon or a bright rectangle should never count as a line of dialogue.
    top, bottom = borders[0], borders[-1]
    ink = strip[top + 5:bottom - 10].max(axis=2) > 100
    starts = (ink[:, 1:] & ~ink[:, :-1]).sum(axis=1)
    if (starts >= 6).sum() < 3 or ink.any(axis=0).sum() < w * 0.04:
        return "blank"
    return "text"


def _verify_cockpit_dialogue(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="cockpit_dialogue", passed=False)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    if np is None or Image is None:
        res.failures.append("cockpit_dialogue requires NumPy and Pillow to verify visible text")
        return res
    for frame, expected in ((453, "closed"), (550, "text"), (810, "text"), (935, "closed")):
        if state.find_position(frame, (r"/EventCameraCockpit$",)) is None:
            res.failures.append(f"f{frame}: missing active cockpit camera")
        shot = find_shot(run_dir, frame)
        if shot is None or "-rt-" in shot.name:
            res.failures.append(f"f{frame}: missing cockpit backbuffer")
            continue
        rgb = _load_rgb_array(shot)
        panel = _dialogue_panel(rgb)
        if panel != expected:
            res.failures.append(f"f{frame}: cockpit panel {panel}, expected {expected}")
        if expected == "closed" and (rgb.max(axis=2) > 60).mean() < 0.03:
            res.failures.append(f"f{frame}: cockpit view is dark")
        res.notes.append(f"f{frame}: cockpit panel {panel}")
    res.passed = not res.failures
    return res


def _build_menus_and_graphics_modes_script() -> str:
    # ROT_Rotfront Metro: Start -> Pause -> Options -> Graphics (Fitting, 3D Resolution, FPS Cap)
    # -> cycle & preview -> Back (Circle) revert -> re-enter -> Apply -> Defaults -> Tab to Controls
    # (Rear Deadzone, Remap Controls). Uses tap_dpad (both button + axis 5/6) matching Vita hardware.
    sb = ScriptBuilder("Route 3: Pause -> Options -> Graphics (Fitting/3D Res/FPS Cap) & Controls (Rear Deadzone/Remap)")
    sb.comment("Open Pause menu with Start")
    sb.tap_button(50, BTN_START, hold=4)
    sb.comment("Navigate to Options (D-pad down x2) and open with Cross")
    sb.tap_dpad(65, "down", hold=4)
    sb.tap_dpad(75, "down", hold=4)
    sb.tap_button(85, BTN_CROSS, hold=4)
    sb.comment("Graphics tab: cycle Fitting (Row 0), 3D Resolution (Row 1), FPS Cap (Row 2)")
    sb.tap_dpad(105, "right", hold=4)
    sb.tap_dpad(115, "down", hold=4)
    sb.tap_dpad(125, "right", hold=4)
    sb.tap_dpad(135, "down", hold=4)
    sb.tap_dpad(145, "right", hold=4)
    sb.comment("Back (Circle) to test revert of unapplied live preview, then re-open Options")
    sb.tap_button(165, BTN_CIRCLE, hold=4)
    sb.tap_button(185, BTN_CROSS, hold=4)
    sb.comment("Cycle 3D Resolution & Apply (Cross) + reset Defaults (Triangle)")
    sb.tap_dpad(200, "down", hold=4)
    sb.tap_dpad(210, "right", hold=4)
    sb.tap_button(225, BTN_CROSS, hold=4)
    sb.tap_button(245, BTN_TRIANGLE, hold=4)
    sb.comment("Switch to Controls tab (R) and inspect Rear Deadzone / Remap Controls rows")
    sb.tap_button(265, BTN_R, hold=4)
    sb.tap_dpad(280, "down", hold=4)
    sb.tap_dpad(290, "right", hold=4)
    sb.tap_dpad(300, "down", hold=4)
    sb.tap_button(310, BTN_CIRCLE, hold=4)
    sb.end(335)
    return sb.render()


def _verify_menus_and_graphics_modes(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="menus_and_graphics_modes", passed=True)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))

    # Verify UI actually transitioned between gameplay (f45), Graphics tab (f155), and Controls tab (f295).
    s_play = find_shot(run_dir, 45)
    s_gfx = find_shot(run_dir, 155)
    s_ctrl = find_shot(run_dir, 295)
    if s_play and s_gfx:
        mae_gfx = screenshot_mae(s_play, s_gfx)
        if mae_gfx is not None and mae_gfx < 0.25:
            res.failures.append(f"Options/Graphics screen did not visually change from gameplay (MAE={mae_gfx:.3f})")
        elif mae_gfx is not None:
            res.notes.append(f"Play->Graphics MAE={mae_gfx:.2f}")
    if s_gfx and s_ctrl:
        mae_ctrl = screenshot_mae(s_gfx, s_ctrl)
        if mae_ctrl is not None and mae_ctrl < 0.10:
            res.failures.append(f"Controls tab did not visually differ from Graphics tab (MAE={mae_ctrl:.3f})")
        elif mae_ctrl is not None:
            res.notes.append(f"Graphics->Controls MAE={mae_ctrl:.2f}")

    # Require state hash progression across menu actions (catches frozen input / dead Options menu).
    distinct_hashes = {state.hashes[f] for f in (45, 100, 155, 235, 295) if f in state.hashes}
    if state.hashes and len(distinct_hashes) < 3:
        res.failures.append(f"menu state hashes barely changed across Options/Graphics/Controls ({len(distinct_hashes)} distinct)")

    # On Vita runs, check that Vita graphics/controls labels or hooks logged cleanly without warnings.
    if re.search(r"SIGNALIS_VITA", log_text):
        res.notes.append("Vita runtime active in log")
        if re.search(r"options.*failed|failed.*options", log_text, re.IGNORECASE):
            res.failures.append("Vita OptionsMenu patch failure logged")

    res.passed = not res.failures
    return res


def _build_vita_rebind_script() -> str:
    sb = ScriptBuilder("Calibration: Controls -> Remap Controls -> poll a row -> assign Square")
    sb.tap_button(235, BTN_L)
    for frame in range(255, 306, 10):
        sb.tap_dpad(frame, "down")
    sb.tap_button(322, BTN_CROSS)
    sb.tap_dpad(355, "down").tap_dpad(365, "down")
    sb.tap_button(375, BTN_CROSS)
    sb.tap_button(415, BTN_SQUARE)
    return sb.end(460).render()


def _verify_vita_rebind(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="vita_rebind", passed=False)
    if exit_code:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))
    for line in log_text.splitlines():
        if re.match(r"^E\s+managed\s+exception\b", line) and not scan_log_for_fatals(line):
            res.failures.append(line[:180])
    if "loading scene 'Calibration'" not in log_text:
        res.failures.append("missing Calibration scene load")
    for frame, button in ((235, BTN_L), (322, BTN_CROSS), (375, BTN_CROSS), (415, BTN_SQUARE)):
        for f, action in ((frame, "down"), (frame + 4, "up")):
            event = f"input-script frame {f}: button joystick1 {button} {action}"
            if event not in log_text:
                res.failures.append(f"missing {event}")

    menu = "UI/PauseMenu/MenuOptions/"
    if not any(k == "go" and p == menu + "Controls" for k, p, _ in state.details.get(318, [])):
        res.failures.append("f318: missing Controls tab")
    row = menu + "Binds/FieldGroup/Button(Clone)"
    overlay = menu + "Binds/PollingOverlay"
    for frame in (345, 410, 445):
        # Active rows share a path. Keep all instances, including invisible
        # clones left at zero world height after the popup has opened.
        active = [(p, fields) for k, p, fields in state.details.get(frame, []) if k == "go"]
        for path in (row, row + "/Label"):
            items = [fields for p, fields in active if p == path]
            if len(items) != 19:
                res.failures.append(f"f{frame}: expected 19 active {path}, got {len(items)}")
            collapsed = sum(not fields.get("sx") or not fields.get("sy") for fields in items)
            if collapsed:
                res.failures.append(f"f{frame}: {collapsed} collapsed {path}")
        paths = {p for p, _ in active}
        if frame == 410:
            if overlay not in paths or not any(p == overlay + "/Label" and fields.get("sx") and fields.get("sy")
                                               for p, fields in active):
                res.failures.append("f410: missing active polling prompt")
        elif overlay in paths:
            res.failures.append(f"f{frame}: unexpected polling overlay")

    # Check the one-map file emitted by CommitVitaControlsSave on this clean
    # route. The game's line reader rejects even well-formed inline XML.
    try:
        saved = (run_dir / "saves/save/controls.xml").read_text(encoding="utf-8-sig")
        lines = [line.strip() for line in saved.split("\n") if line.strip()]
        binds = lines[2:-2]
        row_format = re.compile(r'<Bind action="([0-9]{1,10})" pole="[01]" elem="([0-9]{1,10})" '
                                r'type="[01]" range="[012]" invert="[01]" />')
        if (lines[:2] != ['<VitaControls version="1">', '<Map categoryId="0" layoutId="0">']
                or lines[-2:] != ['</Map>', '</VitaControls>'] or not binds
                or any(not (m := row_format.fullmatch(line)) or max(map(int, m.groups())) > 2147483647
                       for line in binds)):
            res.failures.append("controls.xml: malformed Vita controller map")
        elif '<Bind action="0" pole="0" elem="8" type="1" range="1" invert="0" />' not in binds:
            res.failures.append("controls.xml: Square was not assigned to the selected action")
        else:
            # This route starts clean. Adding a direction must preserve the full stick
            # axis and the four default shoulder / rear bindings in the saved map.
            expected = (
                ("Move Horizontal", 0, 0, 0, 0),
                ("L Tool", 29, 10, 1, 0),
                ("R Reload", 10, 11, 1, 0),
                ("Rear L Aim", 5, 4, 0, 1),
                ("Rear R Attack", 9, 5, 0, 1),
            )
            for label, action, elem, kind, axis_range in expected:
                binding = (f'<Bind action="{action}" pole="0" elem="{elem}" type="{kind}" '
                           f'range="{axis_range}" invert="0" />')
                if binds.count(binding) != 1:
                    res.failures.append(f"controls.xml: expected one {label} binding")
    except (OSError, UnicodeError) as exc:
        res.failures.append(f"cannot read saved controls.xml: {exc}")
    res.passed = not res.failures
    return res


def _build_metro_combat_controls_script() -> str:
    sb = ScriptBuilder("Route 4: ROT_Rotfront Metro - full combat, rear-touch, and HUD controls")
    sb.comment("Hold Rear L (Aim Mode), sweep Right Stick, fire Rear R (Attack)")
    sb.backtouch_tap(45, contact_id=0, x=0.20, y=0.50, hold=39)
    sb.hold_axis(45, 84, AXIS_LT, 1.0)
    sb.axis(50, AXIS_RS_X, 0.9)
    sb.axis(55, AXIS_RS_Y, -0.7)
    sb.backtouch_tap(62, contact_id=1, x=0.80, y=0.50, hold=4)
    sb.hold_axis(62, 66, AXIS_RT, 1.0)
    sb.axis(72, AXIS_RS_X, -0.9)
    sb.axis(72, AXIS_RS_Y, 0.7)
    sb.axis(82, AXIS_RS_X, 0.0)
    sb.axis(82, AXIS_RS_Y, 0.0)
    sb.comment("L (Tool / Flashlight) and R (Reload)")
    sb.tap_button(95, BTN_L, hold=6)
    sb.tap_button(112, BTN_R, hold=6)
    sb.comment("Sprint (Circle) + Left Stick movement")
    sb.button(130, BTN_CIRCLE, True)
    sb.hold_axis(132, 160, AXIS_LS_X, 1.0)
    sb.button(162, BTN_CIRCLE, False)
    sb.comment("Square (Inventory) open & close")
    sb.tap_button(175, BTN_SQUARE, hold=4)
    sb.tap_button(200, BTN_CIRCLE, hold=4)
    sb.comment("Triangle (Map) open & close")
    sb.tap_button(215, BTN_TRIANGLE, hold=4)
    sb.tap_button(240, BTN_CIRCLE, hold=4)
    sb.comment("Select (Radio) open & close")
    sb.tap_button(255, BTN_SELECT, hold=4)
    sb.tap_button(280, BTN_CIRCLE, hold=4)
    sb.end(298)
    return sb.render()


def _verify_metro_combat_controls(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="metro_combat_controls", passed=True)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))

    if re.search(r"split-res.*error|render mode.*failed", log_text, re.IGNORECASE):
        res.failures.append("split-resolution fallback error logged during HUD/overlay toggles")

    # Verify HUD overlays (Inventory f190, Map f230, Radio f270) produced distinct states/screens vs play (f40).
    distinct_hashes = {state.hashes[f] for f in (40, 70, 155, 190, 230, 270) if f in state.hashes}
    if state.hashes and len(distinct_hashes) < 4:
        res.failures.append(f"combat/HUD controls did not produce expected distinct states ({len(distinct_hashes)} distinct)")
    else:
        res.notes.append(f"distinct combat/HUD state hashes: {len(distinct_hashes)}")

    s_play = find_shot(run_dir, 40)
    for label, f in (("Inventory", 190), ("Map", 230), ("Radio", 270)):
        s_hud = find_shot(run_dir, f)
        if s_play and s_hud:
            mae = screenshot_mae(s_play, s_hud)
            if mae is not None and mae < 0.25:
                res.failures.append(f"{label} toggle at frame {f} showed no screen change vs gameplay (MAE={mae:.3f})")
            elif mae is not None:
                res.notes.append(f"{label} MAE={mae:.2f}")

    res.passed = not res.failures
    return res


def _build_cryocover_passthrough_script() -> str:
    sb = ScriptBuilder("Route 5: BOS_Adler (level24) FrostedGlass_blurOnly / CRT/Blur passthrough sanity")
    sb.comment("Hold steady to render level24 FrostedGlass_blurOnly / CRT/Blur cleanly")
    sb.end(95)
    return sb.render()


def _verify_cryocover_passthrough(
    run_dir: pathlib.Path, log_text: str, state: StateTsvData, exit_code: int, check_cg: bool = True
) -> OracleResult:
    res = OracleResult(route="cryocover_passthrough", passed=True)
    if exit_code != 0:
        res.failures.append(f"non-zero exit code: {exit_code}")
    res.failures.extend(scan_log_for_fatals(log_text, check_cg=check_cg))

    if re.search(r"sharp-bilinear.*error|CRT/Blur.*(error|fail|missing)", log_text, re.IGNORECASE):
        res.failures.append("CRT/Blur or sharp-bilinear shader error logged on level24")

    shot = find_shot(run_dir, 80)
    if shot is not None:
        m = screenshot_metrics(shot)
        if m is not None:
            if m["lit_ratio"] < 0.005:
                res.failures.append(f"level24 CryoCover shot appears completely blank (lit_ratio={m['lit_ratio']:.4f})")
            else:
                res.notes.append(f"level24 shot lit_ratio={m['lit_ratio']:.3f} mean_luma={m['mean_luma']:.2f}")

    res.passed = not res.failures
    return res


ROUTES: Dict[str, RouteSpec] = {
    "title_and_firstpress": RouteSpec(
        name="title_and_firstpress",
        description="Title -> single Cross press -> MainMenu (zero first-press drop + Title sharpness)",
        frames=240,
        bench_scene="MainMenu",
        bench_room=None,
        bench_menu=None,
        shots=(160, 220),
        detail_frames=(160, 220),
        extra_env={},
        build_script=_build_title_and_firstpress_script,
        verify=_verify_title_and_firstpress,
    ),
    "cryo_analog_and_door": RouteSpec(
        name="cryo_analog_and_door",
        description="PEN_Wreck Cryogenics - Left Analog Stick ONLY 4-dir polarity + PEN_DoorS traversal",
        frames=470,
        bench_scene="PEN_Wreck",
        bench_room="Cryo",
        bench_menu=None,
        shots=(102, 388, 458),
        detail_frames=(102, 132, 167, 252, 342, 388, 458),
        extra_env={},
        build_script=_build_cryo_analog_and_door_script,
        verify=_verify_cryo_analog_and_door,
    ),
    "cryo_turn_release": RouteSpec(
        name="cryo_turn_release",
        description="Cryo - sudden turn, upright root and no sliding after stick release",
        frames=133,
        bench_scene="PEN_Wreck",
        bench_room="Cryo",
        bench_menu=None,
        shots=(81, 131),
        detail_frames=TURN_RELEASE_FRAMES,
        extra_env={"RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_cryo_turn_release_script,
        verify=_verify_cryo_turn_release,
    ),
    "personell_bed": RouteSpec(
        name="personell_bed",
        description="Penrose Personell - walk into the bed lip, stop and reverse",
        frames=311,
        bench_scene="PEN_Wreck",
        bench_room="Personell",
        bench_menu=None,
        shots=(38, 90, 120, 169, 209, 220, 240, 309),
        detail_frames=BED_FRAMES,
        extra_env={"RADICAL_GAME_BENCH_POS": "934.25,-590,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_personell_bed_script,
        verify=_verify_personell_bed,
        opt_in=True,
    ),
    "cryo_panel": RouteSpec(
        name="cryo_panel",
        description="Cryogenics - open the override panel and toggle the center button on and off",
        frames=267,
        bench_scene="PEN_Wreck",
        bench_room="Cryo",
        bench_menu=None,
        shots=CRYO_PANEL_FRAMES,
        detail_frames=CRYO_PANEL_FRAMES,
        extra_env={"RADICAL_GAME_BENCH_POS": "607.05,-312,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_cryo_panel_script,
        verify=_verify_cryo_panel,
        opt_in=True,
    ),
    "field_manual": RouteSpec(
        name="field_manual",
        description="Stern Hall - read the Penrose manual, turn back and revisit its last page",
        frames=461,
        bench_scene="PEN_Wreck",
        bench_room="Stern_Hall",
        bench_menu=None,
        shots=MANUAL_FRAMES,
        detail_frames=(82,) + MANUAL_FRAMES,
        extra_env={"RADICAL_GAME_BENCH_POS": "604.79,-615.2,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_field_manual_script,
        verify=_verify_field_manual,
        opt_in=True,
    ),
    "school_visibility": RouteSpec(
        name="school_visibility",
        description="RES_School ROT_School - SchoolPotato classroom cull and sustained library visibility",
        frames=1088,
        bench_scene="RES_School",
        bench_room=None,
        bench_menu=None,
        shots=SCHOOL_SHOTS,
        detail_frames=SCHOOL_FRAMES,
        extra_env={"RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_school_visibility_script,
        verify=_verify_school_visibility,
        opt_in=True,
    ),
    "sidestep_foot_lift": RouteSpec(
        name="sidestep_foot_lift",
        description="EXC_Mines Office (Save Room) - aim sidestep ikSidestepFootPlacer sine foot-lift arcs",
        frames=738,
        bench_scene="EXC_Mines",
        bench_room="Office",
        bench_menu=None,
        shots=SIDESTEP_SHOTS,
        detail_frames=SIDESTEP_DETAIL_FRAMES,
        extra_env={"RADICAL_GAME_BENCH_POS": "392.0,-4746.0,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_sidestep_foot_lift_script,
        verify=_verify_sidestep_foot_lift,
        opt_in=True,
    ),
    "overlook_mirror": RouteSpec(
        name="overlook_mirror",
        description="Overlook bathroom, check that the character's reflection moves in the lit mirrors",
        frames=720,
        bench_scene="LOV_Reeducation",
        bench_room="OverlookBathroom",
        bench_menu=None,
        shots=MIRROR_FRAMES,
        detail_frames=MIRROR_FRAMES,
        extra_env={"RADICAL_GAME_BENCH_POS": "-1271.75,-635.4,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_overlook_mirror_script,
        verify=_verify_overlook_mirror,
        opt_in=True,
        vita_only=True,
    ),
    "tape_pickup": RouteSpec(
        name="tape_pickup",
        description="Enter the Mess Hall PC, move the cursor left then down and collect Adhesive Tape",
        frames=556,
        bench_scene="PEN_Wreck",
        bench_room="Mess_Hall",
        bench_menu=None,
        shots=(165, 236, 275, 342, 545),
        detail_frames=(165, 342, 545),
        extra_env={"RADICAL_GAME_BENCH_POS": "933.1,-935.2,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_tape_pickup_script,
        verify=_verify_tape_pickup,
        opt_in=True,
        vita_only=True,
    ),
    "cockpit_dialogue": RouteSpec(
        name="cockpit_dialogue",
        description="Forward Hall to Flight Deck, read the controls dialogue and dismiss with Cross",
        frames=951,
        bench_scene="PEN_Wreck",
        bench_room="Forward_Hall",
        bench_menu=None,
        shots=(453, 550, 810, 935),
        detail_frames=(453, 550, 810, 935),
        extra_env={"RADICAL_GAME_BENCH_POS": "607.2,-1426,0",
                   "RADICAL_FIXED_DT": "60", "RADICAL_FIXED_DT_AFTER_UPDATE": "1"},
        build_script=_build_cockpit_dialogue_script,
        verify=_verify_cockpit_dialogue,
    ),
    "menus_and_graphics_modes": RouteSpec(
        name="menus_and_graphics_modes",
        description="Pause -> Options -> Graphics (Fitting, 3D Resolution, FPS Cap) & Controls (Rear Deadzone, Remap)",
        frames=340,
        bench_scene="ROT_Rotfront",
        bench_room="Metro_Station",
        bench_menu=None,
        shots=(45, 155, 235, 295),
        detail_frames=(45, 100, 155, 235, 295),
        extra_env={},
        build_script=_build_menus_and_graphics_modes_script,
        verify=_verify_menus_and_graphics_modes,
    ),
    "vita_rebind": RouteSpec(
        name="vita_rebind",
        description="Vita only - Calibration -> Controls -> Remap -> assign Square (clears test saves)",
        frames=460,
        bench_scene="Calibration",
        bench_room=None,
        bench_menu=None,
        shots=(318, 345, 370, 410, 445),
        detail_frames=(318, 345, 410, 445),
        extra_env={},
        build_script=_build_vita_rebind_script,
        verify=_verify_vita_rebind,
        opt_in=True,
        vita_only=True,
        clear_vita_sandbox=True,
    ),
    "metro_combat_controls": RouteSpec(
        name="metro_combat_controls",
        description="ROT_Rotfront Metro - Rear L Aim, Right Stick, Rear R Attack, L Tool, R Reload, Sprint, Inventory, Map, Radio",
        frames=300,
        bench_scene="ROT_Rotfront",
        bench_room="Metro_Station",
        bench_menu=None,
        shots=(40, 70, 190, 230, 270),
        detail_frames=(40, 70, 155, 190, 230, 270),
        extra_env={},
        build_script=_build_metro_combat_controls_script,
        verify=_verify_metro_combat_controls,
    ),
    "cryocover_passthrough": RouteSpec(
        name="cryocover_passthrough",
        description="BOS_Adler (level24) FrostedGlass_blurOnly / CRT/Blur passthrough sanity",
        frames=100,
        bench_scene="BOS_Adler",
        bench_room=None,
        bench_menu=None,
        shots=(60, 80),
        detail_frames=(60, 80),
        extra_env={},
        build_script=_build_cryocover_passthrough_script,
        verify=_verify_cryocover_passthrough,
    ),
}


# ---------------------------------------------------------------------------
# Target runners: PC (offline x64-dn2cpp) & Vita (vita-console/run.py)
# ---------------------------------------------------------------------------

def _is_inside_dir(child: pathlib.Path, parent: pathlib.Path) -> bool:
    try:
        child.resolve().relative_to(parent.resolve())
        return True
    except ValueError:
        return False


def build_pc_invocation(
    route: RouteSpec,
    run_dir: pathlib.Path,
    script_path: pathlib.Path,
    radical_exe: pathlib.Path,
    game_dir: pathlib.Path,
    game_assembly: pathlib.Path,
    schemas_dir: pathlib.Path,
    fmod_events: Optional[pathlib.Path] = None,
) -> Tuple[List[str], Dict[str, str]]:
    """Builds a safe hidden/muted offline x64-dn2cpp command + env."""
    if radical_exe.name.lower() == "signalis.exe":
        raise ValueError("Refusing to launch retail SIGNALIS.exe; pass Radical's radical.exe")
    if _is_inside_dir(game_assembly, game_dir):
        raise ValueError(
            "Refusing to run against shipped GameAssembly.dll inside the game install; "
            "pass the offline x64-dn2cpp GameAssembly.dll"
        )
    env = {k: v for k, v in os.environ.items() if not k.startswith(("RADICAL_", "SIGNALIS_"))}
    env.update(
        RADICAL_WINDOW="hidden",
        RADICAL_AUDIO="null",
        RADICAL_FIXED_DT="60",
        RADICAL_FIXED_DT_AFTER_UPDATE="1",
        RADICAL_FIXED_DISPLAY="960x544",
        RADICAL_SYSTEM_LANGUAGE="English",
        RADICAL_FRAMES="1",
        RADICAL_STATE_HASH="1",
        RADICAL_STATE_HASH_KEY="path",
        RADICAL_STATE_HASH_DETAIL=",".join(str(f) for f in route.detail_frames),
        RADICAL_RENDER_SHOT=",".join(str(f) for f in route.shots),
        RADICAL_RENDER_PROBE_DIR=str(run_dir),
        RADICAL_INPUT_SCRIPT=str(script_path),
    )
    if fmod_events is not None:
        env["SIGNALIS_FMOD_EVENTS"] = str(fmod_events)
    if route.bench_scene:
        env["RADICAL_GAME_BENCH_SCENE"] = route.bench_scene
    if route.bench_room:
        env["RADICAL_GAME_BENCH_ROOM"] = route.bench_room
    if route.bench_menu:
        env["RADICAL_GAME_BENCH_MENU"] = route.bench_menu
    env.update(route.extra_env)

    cmd = [
        str(radical_exe),
        "--game", str(game_dir),
        "--game-assembly", str(game_assembly),
        "--work", str(run_dir),
        "--schemas", str(schemas_dir),
        "--frames", str(route.frames),
    ]
    return cmd, env


def build_vita_invocation(
    route: RouteSpec,
    script_path: pathlib.Path,
    vita_run_py: pathlib.Path,
    vpk_path: pathlib.Path,
    out_dir: pathlib.Path,
    host: str,
    screen: str = "off",
    deploy: str = "none",
    no_install: bool = True,
) -> List[str]:
    """Builds a tools/vita-console/run.py game command line (default --screen off).

    Caller should hold Radical's console host lock before invoking.
    """
    cmd = [
        sys.executable, "-I", str(vita_run_py),
        "--host", host,
        "game",
        "--vpk", str(vpk_path),
        "--out", str(out_dir),
        "--screen", screen,
        "--deploy", deploy,
        "--frames", str(route.frames),
        "--input", str(script_path),
        "--env", "RADICAL_STATE_HASH=1",
        "--env", "RADICAL_STATE_HASH_KEY=path",
        "--env", "RADICAL_STATE_HASH_DETAIL=" + ",".join(str(f) for f in route.detail_frames),
    ]
    if route.shots:
        cmd += ["--env", "RADICAL_RENDER_SHOT=" + ",".join(str(f) for f in route.shots)]
    if no_install:
        cmd.append("--no-install")
    if route.clear_vita_sandbox:
        cmd.append("--clear-saves")
    if route.bench_scene:
        cmd += ["--env", f"RADICAL_GAME_BENCH_SCENE={route.bench_scene}"]
    if route.bench_room:
        cmd += ["--env", f"RADICAL_GAME_BENCH_ROOM={route.bench_room}"]
    if route.bench_menu:
        cmd += ["--env", f"RADICAL_GAME_BENCH_MENU={route.bench_menu}"]
    for k, v in route.extra_env.items():
        cmd += ["--env", f"{k}={v}"]
    return cmd


def _collect_log_text(run_dir: pathlib.Path) -> str:
    parts: List[str] = []
    for rel in ("radical.log", "run/radical.log", "console.log"):
        p = run_dir / rel
        if p.is_file():
            parts.append(p.read_text(encoding="utf-8", errors="ignore"))
    return "\n".join(parts)


def _collect_state_tsv(run_dir: pathlib.Path) -> StateTsvData:
    for rel in ("run/state.tsv", "state.tsv"):
        p = run_dir / rel
        if p.is_file():
            return parse_state_tsv(p.read_text(encoding="utf-8", errors="ignore"))
    return StateTsvData()


def run_route(
    route: RouteSpec,
    args: argparse.Namespace,
    out_root: pathlib.Path,
) -> OracleResult:
    run_dir = out_root / route.name
    run_dir.mkdir(parents=True, exist_ok=True)
    if args.target == "pc" and any(run_dir.iterdir()):
        run_dir = pathlib.Path(tempfile.mkdtemp(prefix="pc-", dir=run_dir))
    remapped_tape = route.name == "tape_pickup" and getattr(args, "tape_remap", False)
    if remapped_tape:
        (run_dir / "controls.xml").write_bytes(_tape_controls_xml(args.tape_layout))
        script_text = _build_tape_pickup_script(AXIS_RS_Y)
    else:
        script_text = route.build_script()
    errs = validate_input_script(script_text)
    if errs:
        return OracleResult(route=route.name, passed=False, failures=[f"invalid generated script: {e}" for e in errs])

    script_path = run_dir / "input.txt"
    script_path.write_text(script_text, encoding="utf-8", newline="\n")

    if args.target == "pc":
        cmd, env = build_pc_invocation(
            route=route,
            run_dir=run_dir,
            script_path=script_path,
            radical_exe=pathlib.Path(args.radical_exe).resolve(),
            game_dir=pathlib.Path(args.game).resolve(),
            game_assembly=pathlib.Path(args.game_assembly).resolve(),
            schemas_dir=pathlib.Path(args.schemas).resolve(),
            fmod_events=pathlib.Path(args.fmod_events).resolve() if args.fmod_events else None,
        )
        if args.dry_run:
            return OracleResult(
                route=route.name,
                passed=True,
                notes=[f"[dry-run pc] script={script_path} cmd={' '.join(cmd)}"],
            )
        t0 = time.time()
        with (run_dir / "console.log").open("wb") as fp:
            kwargs: Dict[str, Any] = {
                "cwd": str(run_dir),
                "env": env,
                "stdout": fp,
                "stderr": subprocess.STDOUT,
                "timeout": args.timeout,
            }
            if os.name == "nt":
                kwargs["creationflags"] = BELOW_NORMAL_PRIORITY_CLASS
            rc = subprocess.call(cmd, **kwargs)
        dt = time.time() - t0
    else:
        cmd = build_vita_invocation(
            route=route,
            script_path=script_path,
            vita_run_py=pathlib.Path(args.vita_run_py),
            vpk_path=pathlib.Path(args.vpk),
            out_dir=run_dir,
            host=args.host,
            screen=args.screen,
            deploy=args.deploy,
            no_install=not args.install,
        )
        if args.dry_run:
            return OracleResult(
                route=route.name,
                passed=True,
                notes=[f"[dry-run vita] script={script_path} cmd={' '.join(cmd)}"],
            )
        # Vita run.py writes its artifacts under a timestamped child of --out.
        previous = set(run_dir.glob("*-console"))
        t0 = time.time()
        with (run_dir / "console.log").open("wb") as fp:
            rc = subprocess.call(cmd, stdout=fp, stderr=subprocess.STDOUT, timeout=args.timeout)
        dt = time.time() - t0
        fresh = set(run_dir.glob("*-console")) - previous
        if len(fresh) != 1:
            return OracleResult(route=route.name, passed=False,
                                failures=[f"expected one new Vita capture, found {len(fresh)} (rc={rc})"])
        run_dir = fresh.pop()

    log_text = _collect_log_text(run_dir)
    if args.target == "vita":
        log_text += "\n" + (run_dir.parent / "console.log").read_text(encoding="utf-8", errors="ignore")
    state = _collect_state_tsv(run_dir)
    result = route.verify(run_dir, log_text, state, rc, args.target == "vita")
    if route.name == "tape_pickup":
        saved = run_dir / "saves/save/controls.xml"
        settings = run_dir / "saves/save/01/settings.ini"
        layout = args.tape_layout if remapped_tape else 0
        if not settings.is_file() or f"clayout={layout}" not in settings.read_text(encoding="utf-8-sig").splitlines():
            result.failures.append(f"expected controller layout {layout} in captured settings")
        if remapped_tape and (not saved.is_file() or saved.read_bytes() != _tape_controls_xml(layout)):
            result.failures.append("expected synthetic tape remap in the Vita sandbox")
        if not remapped_tape and saved.exists():
            result.failures.append("unexpected saved controls on stock tape route")
        result.passed = not result.failures
    result.notes.append(f"elapsed={dt:.1f}s rc={rc}")
    return result


# ---------------------------------------------------------------------------
# Pure-Python minimal PNG writer for zero-dependency --self-test fixtures
# ---------------------------------------------------------------------------

def _write_png_rgb(path: pathlib.Path, width: int, height: int, rgb_bytes: bytes) -> None:
    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    rows = bytearray()
    stride = width * 3
    for y in range(height):
        rows.append(0)  # filter type 0
        rows.extend(rgb_bytes[y * stride:(y + 1) * stride])
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(bytes(rows))) + chunk(b"IEND", b"")
    path.write_bytes(png)


def _make_pattern_png(path: pathlib.Path, mode: str) -> None:
    w, h = 64, 36
    buf = bytearray(w * h * 3)
    for y in range(h):
        for x in range(w):
            i = (y * w + x) * 3
            if mode == "sharp_title":
                v = 220 if ((x // 4 + y // 4) % 2 == 0 and 8 <= x < 56 and 8 <= y < 28) else 10
                buf[i:i + 3] = bytes((v, v // 2, v // 2))
            elif mode == "blurry_title":
                v = 40 + (x % 3)
                buf[i:i + 3] = bytes((v, v, v))
            elif mode == "main_menu":
                v = 180 if (12 <= y < 24 and 10 <= x < 50) else 25
                buf[i:i + 3] = bytes((v // 2, v, v))
            elif mode == "blank":
                buf[i:i + 3] = b"\x00\x00\x00"
            elif mode == "hud_a":
                v = 200 if x < 32 else 30
                buf[i:i + 3] = bytes((v, 40, 200 - v // 2))
            elif mode == "hud_b":
                v = 200 if y < 18 else 20
                buf[i:i + 3] = bytes((40, v, 80))
            elif mode == "hud_c":
                v = 210 if ((x + y) % 8 < 4) else 15
                buf[i:i + 3] = bytes((v, v, 40))
    _write_png_rgb(path, w, h, bytes(buf))


# ---------------------------------------------------------------------------
# Self-test suite (zero game launch, zero console access)
# ---------------------------------------------------------------------------

def run_self_test() -> int:
    failures: List[str] = []

    def check(cond: bool, msg: str) -> None:
        if not cond:
            failures.append(msg)

    # 1. Validate all route scripts against runtime/input/script.cpp grammar
    for name, spec in ROUTES.items():
        script = spec.build_script()
        errs = validate_input_script(script)
        check(not errs, f"route '{name}' script invalid: {errs}")
        # Route 2 MUST use Left Analog Stick ONLY (no D-pad button or D-pad axis events!)
        if name == "cryo_analog_and_door":
            check("axis joystick1 5" not in script and "axis joystick1 6" not in script,
                  "cryo_analog_and_door must not use D-pad axes 5/6")
            for b in (BTN_DPAD_UP, BTN_DPAD_RIGHT, BTN_DPAD_DOWN, BTN_DPAD_LEFT):
                check(f"button joystick1 {b} " not in script,
                      f"cryo_analog_and_door must not use D-pad button {b}")

    # 2. Negative tests for the script.cpp syntax validator
    bad_scripts = [
        ("frame -1 non-connect", 'frame -1 button joystick1 0 down\n'),
        ("axis out of range", 'frame 10 axis joystick1 0 1.5\n'),
        ("button out of range", 'frame 10 button joystick1 20 down\n'),
        ("backtouch coord > 1", 'frame 10 backtouch 0 down 1.2 0.5\n'),
        ("unterminated quote", 'frame -1 connect joystick1 "PS Vita\n'),
        ("event after end", 'frame 10 end\nframe 11 button joystick1 0 down\n'),
        ("same-frame event after end", 'frame 10 end\nframe 10 button joystick1 0 down\n'),
        ("unknown verb", 'frame 10 warp 1 2 3\n'),
    ]
    for label, text in bad_scripts:
        check(bool(validate_input_script(text)), f"validator failed to reject bad script: {label}")

    # 3. Fatal log oracle patterns
    clean_log = "I host radical_vita_game SGNL00001\nI scene Loaded MainMenu\nI Debug SIGNALIS_VITA [PEN_Wreck]: ok\n"
    check(not scan_log_for_fatals(clean_log), "clean log triggered fatal scan")
    for label, _ in FATAL_LOG_PATTERNS:
        sample = f"E input-script bad line" if label == "input-script error" else f"W Debug {label} happened"
        hits = scan_log_for_fatals(sample)
        check(len(hits) == 1, f"fatal pattern '{label}' did not trigger on synthetic log")

    # 4. Synthetic end-to-end oracle verification (pass + regression catch) for all routes
    with tempfile.TemporaryDirectory(prefix="playtest_suite_selftest_") as td:
        tmp = pathlib.Path(td)

        # Route 1: title_and_firstpress
        d1 = tmp / "r1"
        d1.mkdir()
        _make_pattern_png(d1 / "shot-160.png", "sharp_title")
        _make_pattern_png(d1 / "shot-220.png", "main_menu")
        st1 = parse_state_tsv("STATE f=160 h=0000000000000001 n=10\nSTATE f=220 h=0000000000000002 n=12\n")
        r1_ok = ROUTES["title_and_firstpress"].verify(d1, clean_log, st1, 0, True)
        check(r1_ok.passed, f"r1 pass fixture failed: {r1_ok.failures}")

        # Regression: first-press drop (identical screenshots & hash)
        d1_drop = tmp / "r1_drop"
        d1_drop.mkdir()
        _make_pattern_png(d1_drop / "shot-160.png", "sharp_title")
        _make_pattern_png(d1_drop / "shot-220.png", "sharp_title")
        st1_same = parse_state_tsv("STATE f=160 h=0000000000000001 n=10\nSTATE f=220 h=0000000000000001 n=10\n")
        r1_drop = ROUTES["title_and_firstpress"].verify(d1_drop, clean_log, st1_same, 0, True)
        check(not r1_drop.passed, "r1 failed to catch first-press drop")

        # Regression: blurry Title screen
        if Image is not None and np is not None:
            d1_blur = tmp / "r1_blur"
            d1_blur.mkdir()
            _make_pattern_png(d1_blur / "shot-160.png", "blurry_title")
            _make_pattern_png(d1_blur / "shot-220.png", "main_menu")
            r1_blur = ROUTES["title_and_firstpress"].verify(d1_blur, clean_log, st1, 0, True)
            check(not r1_blur.passed, "r1 failed to catch downscale-blurred Title")

        # Route 2: cryo_analog_and_door
        def cryo_state(positions: Dict[int, Tuple[float, float]]) -> StateTsvData:
            lines = []
            for f, (x, y) in positions.items():
                lines.append(f"STATE f={f} h={f:016x} n=5")
                lines.append(
                    f"DETAIL f={f} s=- go id=10 sub=0 px={x:.3f} py={y:.3f} pz=0 "
                    "rx=-0.707107 ry=0 rz=0 rw=0.707107 sx=1 sy=1 sz=1 path=Character Root"
                )
            return parse_state_tsv("\n".join(lines))

        st2_ok = cryo_state({
            102: (610.0, -305.0),
            132: (614.0, -305.0),
            167: (614.0, -298.0),
            252: (614.0, -320.0),
            342: (607.2, -320.0),
            388: (607.2, -325.0),
            458: (607.2, -594.8),
        })
        r2_ok = ROUTES["cryo_analog_and_door"].verify(tmp, clean_log, st2_ok, 0, True)
        check(r2_ok.passed, f"r2 pass fixture failed: {r2_ok.failures}")

        # Regression: inverted Y polarity / blocked door
        st2_bad = cryo_state({
            102: (610.0, -305.0),
            132: (614.0, -305.0),
            167: (614.0, -312.0),  # inverted UP!
            252: (614.0, -320.0),
            342: (607.2, -320.0),
            388: (607.2, -325.0),
            458: (607.2, -325.0),  # stuck at door!
        })
        r2_bad = ROUTES["cryo_analog_and_door"].verify(tmp, clean_log, st2_bad, 0, True)
        check(not r2_bad.passed and len(r2_bad.failures) >= 2, "r2 failed to catch inverted Y and blocked door")

        turn = ROUTES["cryo_turn_release"]
        turn_log = clean_log + (
            "I input-script frame 40: axis joystick1 1 1.000\n"
            "I input-script frame 70: axis joystick1 1 0.000\n"
            "I input-script frame 70: axis joystick1 0 1.000\n"
            "I input-script frame 82: axis joystick1 0 0.000\n"
        )
        walk = {38: (0, 0), 69: (0, -4), 81: (0.7, -5), 98: (1, -5), 115: (1, -5), 131: (1.01, -5)}
        check(turn.verify(tmp, turn_log, cryo_state(walk), 0).passed, "turn rejected a clean stop")
        no_release = turn_log.replace("frame 82:", "frame 83:")
        check(not turn.verify(tmp, no_release, cryo_state(walk), 0).passed, "turn missed absent release")
        for f in (115, 131):
            slide = cryo_state({**walk, f: (1, -9)})
            check(not turn.verify(tmp, turn_log, slide, 0).passed, f"turn missed sliding at f{f}")
        tilted = cryo_state(walk)
        tilted.details[81][0][2]["rx"] = -0.68
        check(not turn.verify(tmp, turn_log, tilted, 0).passed, "turn missed a tilted root")
        frozen = cryo_state(dict.fromkeys(walk, (0, 0)))
        check(not turn.verify(tmp, turn_log, frozen, 0).passed, "turn accepted a frozen player")
        missing = cryo_state(walk)
        del missing.details[98]
        check(not turn.verify(tmp, turn_log, missing, 0).passed, "turn accepted missing state")

        # Route 3: menus_and_graphics_modes
        d3 = tmp / "r3"
        d3.mkdir()
        _make_pattern_png(d3 / "shot-45.png", "sharp_title")
        _make_pattern_png(d3 / "shot-155.png", "hud_a")
        _make_pattern_png(d3 / "shot-295.png", "hud_b")
        st3 = parse_state_tsv("\n".join(f"STATE f={f} h={f:016x} n=20" for f in (45, 100, 155, 235, 295)))
        r3_ok = ROUTES["menus_and_graphics_modes"].verify(d3, clean_log, st3, 0)
        check(r3_ok.passed, f"r3 pass fixture failed: {r3_ok.failures}")

        # Route 4: metro_combat_controls
        d4 = tmp / "r4"
        d4.mkdir()
        _make_pattern_png(d4 / "shot-40.png", "sharp_title")
        _make_pattern_png(d4 / "shot-190.png", "hud_a")
        _make_pattern_png(d4 / "shot-230.png", "hud_b")
        _make_pattern_png(d4 / "shot-270.png", "hud_c")
        st4 = parse_state_tsv("\n".join(f"STATE f={f} h={f:016x} n=30" for f in (40, 70, 155, 190, 230, 270)))
        r4_ok = ROUTES["metro_combat_controls"].verify(d4, clean_log, st4, 0)
        check(r4_ok.passed, f"r4 pass fixture failed: {r4_ok.failures}")

        # Route 5: cryocover_passthrough
        d5 = tmp / "r5"
        d5.mkdir()
        _make_pattern_png(d5 / "shot-80.png", "main_menu")
        r5_ok = ROUTES["cryocover_passthrough"].verify(d5, clean_log, StateTsvData(), 0)
        check(r5_ok.passed, f"r5 pass fixture failed: {r5_ok.failures}")
        d5_blank = tmp / "r5_blank"
        d5_blank.mkdir()
        _make_pattern_png(d5_blank / "shot-80.png", "blank")
        r5_blank = ROUTES["cryocover_passthrough"].verify(d5_blank, clean_log, StateTsvData(), 0)
        if Image is not None and np is not None:
            check(not r5_blank.passed, "r5 failed to catch blank CryoCover screenshot")
        r5_err = ROUTES["cryocover_passthrough"].verify(d5, "E shader drawn with no Cg program\n", StateTsvData(), 0)
        check(not r5_err.passed, "r5 failed to catch missing Cg program error")

        # 5. PC & Vita command builders (including retail GameAssembly.dll / SIGNALIS.exe refusal)
        game_dir = tmp / "GameInstall"
        game_dir.mkdir()
        shipped_dll = game_dir / "GameAssembly.dll"
        offline_dll = tmp / "x64-dn2cpp" / "GameAssembly.dll"
        pc_refused_dll = False
        try:
            build_pc_invocation(
                ROUTES["title_and_firstpress"], tmp, tmp / "in.txt",
                tmp / "radical.exe", game_dir, shipped_dll, tmp / "schemas"
            )
        except ValueError:
            pc_refused_dll = True
        check(pc_refused_dll, "build_pc_invocation must refuse shipped GameAssembly.dll inside game dir")

        pc_refused_exe = False
        try:
            build_pc_invocation(
                ROUTES["title_and_firstpress"], tmp, tmp / "in.txt",
                game_dir / "SIGNALIS.exe", game_dir, offline_dll, tmp / "schemas"
            )
        except ValueError:
            pc_refused_exe = True
        check(pc_refused_exe, "build_pc_invocation must refuse retail SIGNALIS.exe")

        pc_cmd, pc_env = build_pc_invocation(
            turn, tmp, tmp / "in.txt",
            tmp / "radical.exe", game_dir, offline_dll, tmp / "schemas"
        )
        check(pc_env["RADICAL_WINDOW"] == "hidden" and pc_env["RADICAL_AUDIO"] == "null",
              "PC invocation must enforce hidden window and null audio")
        check("--frames" in pc_cmd and str(turn.frames) in pc_cmd,
              "PC invocation must pass bounded --frames")

        vita_cmd = build_vita_invocation(
            turn, tmp / "in.txt",
            tmp / "run.py", tmp / "game.vpk", tmp / "out", host="192.0.2.1"
        )
        check("--screen" in vita_cmd and vita_cmd[vita_cmd.index("--screen") + 1] == "off",
              "Vita invocation must default to --screen off")
        check("--input" in vita_cmd and "--vpk" in vita_cmd and "--out" in vita_cmd,
              "Vita invocation must pass --input, --vpk, and --out")
        for key, value in (("RADICAL_FIXED_DT", "60"), ("RADICAL_FIXED_DT_AFTER_UPDATE", "1")):
            check(pc_env.get(key) == value and f"{key}={value}" in vita_cmd,
                  f"turn requires {key}={value} on PC and Vita")

    if failures:
        print("SELF-TEST FAILED:")
        for f in failures:
            print("  -", f)
        return 1
    print(f"SELF-TEST OK: {len(ROUTES)} routes validated against script.cpp grammar, "
          f"{len(FATAL_LOG_PATTERNS)} fatal oracle regexes verified, "
          "all route oracles + PC/Vita safety guards passed.")
    return 0


# ---------------------------------------------------------------------------
# CLI entry point
# ---------------------------------------------------------------------------

def parse_args(argv: Optional[Sequence[str]] = None) -> argparse.Namespace:
    ap = argparse.ArgumentParser(description="Layer 1 Automated Gamepad Playtest Runner for SIGNALIS on Radical")
    ap.add_argument("--self-test", action="store_true", help="Run built-in validator & oracle self-tests (no game/console)")
    ap.add_argument("--list-routes", action="store_true", help="List available playtest routes and exit")
    ap.add_argument("--target", choices=("pc", "vita"), default="pc", help="Execution target (default: pc)")
    ap.add_argument("--routes", nargs="+", default=[name for name, spec in ROUTES.items() if not spec.opt_in],
                    help="Route names to run, or 'all' to include optional routes for this target "
                         "(vita_rebind clears sandbox saves)")
    ap.add_argument("--tape-remap", action="store_true",
                    help="Generate the tape_pickup controls.xml fixture locally and require it in the Vita sandbox")
    ap.add_argument("--tape-layout", type=int, choices=(0, 1), help="Layout for --tape-remap (default 1)")
    ap.add_argument("--dry-run", action="store_true", help="Write/validate input.txt scripts and print commands without executing")
    ap.add_argument("--out", default=str(pathlib.Path(__file__).resolve().parent.parent / "work" / "playtest-runs"), help="Output directory for artifacts")
    ap.add_argument("--timeout", type=int, help="Per-route subprocess timeout in seconds (PC 300, Vita 900)")

    # PC offline x64-dn2cpp arguments
    ap.add_argument("--radical-exe", help="Path to Radical PC radical.exe (never SIGNALIS.exe)")
    ap.add_argument("--game", help="Path to read-only SIGNALIS install directory")
    ap.add_argument("--game-assembly", help="Path to offline x64-dn2cpp GameAssembly.dll")
    ap.add_argument("--schemas", help="Path to typetrees schemas directory")
    ap.add_argument("--fmod-events", help="Optional path to exported events.json")

    # Vita console arguments (via tools/vita-console/run.py game)
    ap.add_argument("--host", help="PS Vita host address for --target vita")
    ap.add_argument("--vita-run-py", help="Path to Radical tools/vita-console/run.py")
    ap.add_argument("--vpk", help="Path to VPK (required by run.py game)")
    ap.add_argument("--screen", choices=("off", "on"), default="off", help="Vita screen mode (default: off)")
    ap.add_argument("--deploy", choices=("none", "auto", "full"), default="none", help="Vita deploy mode (default: none)")
    ap.add_argument("--install", action="store_true", help="Install VPK on Vita (default passes --no-install)")
    args = ap.parse_args(argv)
    if args.tape_remap and (args.target != "vita" or args.routes != ["tape_pickup"]):
        ap.error("--tape-remap requires --target vita --routes tape_pickup")
    if args.tape_layout is not None and not args.tape_remap:
        ap.error("--tape-layout requires --tape-remap")
    if args.tape_layout is None:
        args.tape_layout = 1
    if args.timeout is None:
        # Vita's inner game timeout is 600 s. Allow the console runner to
        # finish pulling dense state traces and close its session afterwards.
        args.timeout = 900 if args.target == "vita" else 300
    return args


def main(argv: Optional[Sequence[str]] = None) -> int:
    args = parse_args(argv)
    if args.self_test:
        return run_self_test()
    if args.list_routes:
        for name, spec in ROUTES.items():
            print(f"{name:26s} frames={spec.frames:<4d} {spec.description}")
        return 0

    selected_names = ([n for n, route in ROUTES.items() if args.target == "vita" or not route.vita_only]
                      if "all" in args.routes else args.routes)
    unknown = [n for n in selected_names if n not in ROUTES]
    if unknown:
        print(f"Unknown route(s): {', '.join(unknown)}", file=sys.stderr)
        return 2

    if args.target == "pc":
        vita_only = [n for n in selected_names if ROUTES[n].vita_only]
        if vita_only:
            print(f"Requires --target vita: {', '.join(vita_only)}", file=sys.stderr)
            return 2
        missing = [f for f in ("radical_exe", "game", "game_assembly", "schemas") if not getattr(args, f)]
        if missing:
            print(f"--target pc requires: {', '.join('--' + m.replace('_', '-') for m in missing)}", file=sys.stderr)
            return 2
    else:
        missing = [f for f in ("host", "vita_run_py", "vpk") if not getattr(args, f)]
        if missing:
            print(f"--target vita requires: {', '.join('--' + m.replace('_', '-') for m in missing)}", file=sys.stderr)
            return 2

    out_root = pathlib.Path(args.out).resolve()
    out_root.mkdir(parents=True, exist_ok=True)
    results: List[OracleResult] = []
    for name in selected_names:
        res = run_route(ROUTES[name], args, out_root)
        results.append(res)
        status = "PASS" if res.passed else "FAIL"
        print(f"[{status}] {res.route}")
        for note in res.notes:
            print(f"       {note}")
        for fail in res.failures:
            print(f"  FAIL {fail}")

    summary = {
        "target": args.target,
        "dry_run": args.dry_run,
        "passed": sum(1 for r in results if r.passed),
        "total": len(results),
        "results": [dataclasses.asdict(r) for r in results],
    }
    (out_root / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    return 0 if all(r.passed for r in results) else 1


if __name__ == "__main__":
    sys.exit(main())
