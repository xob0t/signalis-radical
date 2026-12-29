"""Export SIGNALIS FMOD Studio 2.01.09 banks into work/fmod/events.json (zero-transcode FSB5)."""

import argparse
import importlib.util
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"
DEFAULT_OUT = WORK / "fmod" / "events.json"

sys.path.insert(0, str(ROOT / "scripts"))
if sys.platform != "emscripten":
    import locate  # noqa: E402

# Pinned SIGNALIS Steam build 20243420 FMOD Studio 2.01.09 bank/project counts.
EXPECTED_COUNTS = {
    "banks": 14,
    "events": 500,
    "snapshots": 3,
    "buses": 32,
    "vcas": 4,
    "parameters": 41,
}


def load_fmod_rules(radical_root: Path | None = None):
    """Load Radical's shared tools/fmod/fmod_rules.py module."""
    root = Path(radical_root).resolve() if radical_root else locate.radical(exe=False)
    fmod_dir = root / "tools" / "fmod"
    rules_path = fmod_dir / "fmod_rules.py"
    if not rules_path.is_file():
        raise FileNotFoundError(
            f"{rules_path} not found; point RADICAL_ROOT at a Radical checkout with tools/fmod/"
        )
    if str(fmod_dir) not in sys.path:
        sys.path.insert(0, str(fmod_dir))
    spec = importlib.util.spec_from_file_location("radical_fmod_rules", rules_path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def export_signalis_fmod(
    game_dir: Path | None = None,
    out_path: Path | None = DEFAULT_OUT,
    *,
    radical_root: Path | None = None,
    indent: int | None = None,
    stream_min: float | None = None,
    fsb5_key_env: str | None = None,
    expected: dict[str, int] | None = EXPECTED_COUNTS,
    write: bool = True,
):
    """Export SIGNALIS's FMOD banks to events.json using in-memory FSB5 decryption."""
    game = (Path(game_dir) if game_dir is not None else locate.default_game()).resolve()
    data_dir = game / "SIGNALIS_Data"
    banks_dir = data_dir / "StreamingAssets"
    if not banks_dir.is_dir():
        raise FileNotFoundError(f"SIGNALIS StreamingAssets folder not found: {banks_dir}")

    fr = load_fmod_rules(radical_root)
    kwargs = {
        "stream_min": stream_min,
        "fsb5_key_env": fsb5_key_env,
        "unity_data_dir": None if fsb5_key_env else data_dir,
        "expected": expected,
    }
    if write and out_path is not None:
        return fr.write_events_json(banks_dir, Path(out_path), indent=indent, **kwargs)
    return fr.export_events(banks_dir, **kwargs)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, help="SIGNALIS install folder (or set SIGNALIS_GAME)")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT, help="output events.json path")
    parser.add_argument("--indent", type=int, default=None, help="JSON indentation (default compact)")
    parser.add_argument("--stream-min", type=float, default=None, help="stream threshold in seconds")
    parser.add_argument("--fsb5-key-env", help="optional environment variable holding FSB5 key")
    parser.add_argument("--no-write", action="store_true", help="verify banks without writing events.json")
    args = parser.parse_args(argv)

    data, notes, project = export_signalis_fmod(
        game_dir=args.game,
        out_path=None if args.no_write else args.out,
        indent=args.indent,
        stream_min=args.stream_min,
        fsb5_key_env=args.fsb5_key_env,
        write=not args.no_write,
    )

    events = [e for e in data["events"] if e["path"].startswith("event:/")]
    streamed = sum(1 for c in data["clips"] if c["stream"])
    markers = sum(len(e["markers"]) for e in data["events"])
    tempos = sum(len(e["tempos"]) for e in data["events"])
    crcs = project.vorbis_setup_crcs()
    print(
        f"SIGNALIS FMOD: {len(project.banks)} banks, {project.total_subsounds()} FSB5 subsounds "
        f"({len(crcs)} setup CRCs), {len(events)} events, {len(data['snapshots'])} snapshots, "
        f"{len(data['buses'])} buses, {len(data['vcas'])} VCAs, {len(data['parameters'])} parameters, "
        f"{len(data['instruments'])} instruments, {len(data['clips'])} clips ({streamed} streamed), "
        f"{markers} markers, {tempos} tempos"
    )
    if notes:
        summary = ", ".join(f"{k}: {v}" for k, v in sorted(notes.items()))
        print(f"notes: {summary}")
    if not args.no_write and args.out is not None:
        print(f"wrote {args.out} ({args.out.stat().st_size // 1024} KB)")
    return 0


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
