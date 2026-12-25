# SIGNALIS on Radical

Code-only port of SIGNALIS (rose-engine, Unity `2020.3.36f1` IL2CPP, Steam AppID `1262350`, build `20243420`) for [Radical](https://github.com/xob0t/radical), targeting **Windows x64** and **PS Vita (`SGNL00001`)**. Recovers IL from your own PC install via Rewind, applies offline repair and compatibility passes, compiles to C++ via Radical's `dn2cpp` AOT pipeline, and loads the original Unity data (`SIGNALIS_Data/data.unity3d`). No game, Unity, or Sony binaries live in this repository.

## Status

Initial project scaffolded for bringup. See [docs/plan.md](docs/plan.md) for the game inventory and milestone plan.

## Setup and Windows Build

Requires a sibling checkout of [xob0t/radical](https://github.com/xob0t/radical) (or `RADICAL_ROOT`), a sibling checkout of `rewind-fork` (or `REWIND_ROOT` / `REWIND_EXE` + `REWIND_SIGNATURES`), MinGW-w64, Python 3.11+ with `UnityPy`, .NET Framework `csc`, the .NET 11 SDK, and Radical's pinned [dn2cpp checkout](https://github.com/xob0t/radical/blob/main/docs/aot-runtime.md#setup-dn2cpp-external-checkout). Set `SIGNALIS_GAME` to the folder containing `SIGNALIS_Data` (or pass `--game <folder>`); Steam's default library path is checked automatically.

1. Build Radical with 3D physics enabled:
   ```powershell
   cmake -G Ninja -B build -DRADICAL_PHYSICS3D=ON
   cmake --build build
   ```
2. Validate the pack and run unit tests:
   ```powershell
   python -I -m unittest discover -s tests -v
   ```
3. Run the recovered-IL pipeline and test headless on PC:
   ```powershell
   python -I port.py build recover
   python -I port.py build
   python -I port.py run --frames 120
   ```

`port.py build` fetches SHA-256-verified `Mono.Cecil 0.10.0-beta6` into `work/`, generates Unity `2020.3.36f1` type-tree schemas, verifies the pinned Steam build (`GameAssembly.dll` + `global-metadata.dat`), recovers IL via Rewind, runs repair/compat passes, and builds `work/recovered-build/x64-dn2cpp/GameAssembly.dll`.

- **Automated runs (`port.py run --frames N`):** Hidden window, silent audio, fixed timestep (`RADICAL_FIXED_DT=1`), saves in `work/sandbox/`, outputs in `work/run/` (`radical.log`, `icall-report.txt`, `frames.tsv`). Set `RADICAL_RENDER_SHOT=f1,f2` for backbuffer readbacks.
- **Interactive play (`port.py play`):** Normal window, device audio, real-time pacing, persistent saves in `work/desktop/sandbox/`, clears inherited `RADICAL_*` test switches.
