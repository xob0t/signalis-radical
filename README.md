# SIGNALIS on Radical

Code-only port of SIGNALIS (rose-engine, Unity `2020.3.36f1` IL2CPP, Steam AppID `1262350`, build `20243420`) for [Radical](https://github.com/xob0t/radical), targeting **Windows x64** and **PS Vita (`SGNL00001`)**. Recovers IL from your own PC install via Rewind, applies offline repair and compatibility passes, compiles to C++ via Radical's `dn2cpp` AOT pipeline, and loads the original Unity data (`SIGNALIS_Data/data.unity3d`). No game, Unity, or Sony binaries live in this repository.

## Browser VPK builder

The builder takes a **private folder prepared on your PC**. It runs the ARM compiler and writes a self-contained `SIGNALIS.vpk` in desktop Chrome or Edge. The PC step handles Rewind, the offline compatibility passes, dn2cpp and the asset conversions. You need the PC tools from [Setup](#setup-and-windows-build), including `radical.exe` and `radical-dump.exe`. No VitaSDK, build host or console connection is required.

1. In this checkout, run `python -I port.py web --prepare`. Set `SIGNALIS_GAME` or use `--game <folder>` for a non-default Steam installation. Leave several GB free for intermediate files.
2. Open the [builder](#staging-the-builder) in desktop Chrome or Edge. Choose `work/web-input`. Keep this folder private. It contains your game data and translated C++.
3. Keep the tab open while it compiles. When prompted, save `SIGNALIS.vpk`. Install with VitaShell. The VPK includes the data, texture pack, audio banks, LiveArea, trophies and first-launch shader jobs. Install `libshacccg.suprx` before starting the game. The first launch compiles shaders and saves progress.

Selecting an unprepared Steam installation checks the binary and metadata against the game pack. To stage just this small checker locally, run `python -I port.py web` and serve `work/web-site` over localhost or HTTPS.

### Staging the builder

Use the engine at [aot-toolchain-v3](https://github.com/xob0t/radical/tree/aot-toolchain-v3) for the PC step. Download the four compiler artifacts pinned in [web/aot-toolchain.json](web/aot-toolchain.json) and stage the site.

```sh
gh release download aot-toolchain-v3 -R xob0t/radical -D work/toolchain -p llvm.wasm.gz -p headers.tar.gz -p sdk-3d.tar.gz -p vita-elf-create.wasm
python -I scripts/vita/stage_web.py --toolchain work/toolchain
```

Serve **only** `work/web-builder` over localhost or HTTPS. This directory contains the static builder and verified compiler downloads. Never serve `work/` or `work/web-input`.

To test the whole flow headlessly with Playwright and Edge, run the following from the port checkout, adjusting the engine path as needed.

```powershell
python -I ../radical/tools/web-builder/check_web.py --site work/web-builder --game work/web-input --channel msedge
```

## Status

Playable on **Windows x64 (`x64-dn2cpp`)** and **PS Vita (`SGNL00001`)** with full audio, custom FP16 Vita shaders, Vita controls/remapping, fast room loading, LiveArea packaging, and native trophies. See [docs/plan.md](docs/plan.md) for architecture and milestone details, and [docs/trophies.md](docs/trophies.md) for the PS Vita trophy set.

### PS Vita Features (`SGNL00001`)

- **Graphics & Scaling (`Settings -> Graphics`):**
  - **Fitting:** `Pixel Perfect` (`640x360`), `Letterboxed` (`960x540`, default), and `Distorted` (`960x544`) with Sharp-Bilinear presentation (`CRT/Blur` custom Cg shader).
  - **3D Resolution:** `640x360` (default), `480x272 (2x)` split-resolution 3D with crisp native-resolution UI, and `960x544 (Native)`.
  - **FPS Cap:** `60 FPS` (default) or `30 FPS` via hardware V-Sync (`QualitySettings.vSyncCount`), persisted in `PlayerPrefs` (`VitaFpsCap`).
  - **Shaders & Textures:** 75 cleanroom FP16 PS Vita Cg shader sources (`recovered/cg/cg-programs.txt`) covering core 3D/Toon/TMP/post-processing/scene shaders, plus a pre-swizzled Vita texture substitution pack (`tools/build_vita_textures.py`) and compact `data.unity3d` bundle staging (`scripts/vita/stage_data.py`).
- **Controls & Remapping (`Settings -> Controls`):**
  - Built-in Console Mode with PlayStation button prompts (`Cross`, `Circle`, `Square`, `Triangle`, `L`/`R`, `Rear L`/`Rear R`, `Touch L`/`Touch R`) and rumble disabled.
  - Ergonomic Vita trigger mapping: physical `L` = Aim Mode, physical `R` = Attack, `Rear L` = Tool/Flashlight, `Rear R` = Reload.
  - **Rear Deadzone:** configurable rear-touchpad edge deadzone (`Off`, `10%`–`40%`, default `15%`, persisted via `PlayerPrefs`).
  - **Remap Controls:** opens the native `RebindMenu` with custom per-layout persistence to `save/controls.xml` (`Start` cancels listening; keyboard-only tabs hidden).
- **Audio & Loading:**
  - FMOD Studio compatibility bridge (`recovered/compat/SignalisFmodSetup.cs`, `FmodUnityBridge.cs`, `tools/export_fmod.py`) covering all 15 shipped FMOD banks with Vita voice/stream budgets and radio FFT tap support.
  - Fast room and scene loading via deferred door GC, tight camera culling layers, GPU skinning, and compact bundle staging.
- **LiveArea & Native Trophies:**
  - Automated LiveArea packaging from pinned Steam store artwork (`tools/signalis_livearea.py`, `recovered/livearea.json`) with offline fallback.
  - Native `SceNpTrophy` set (`SGNL00001_00`, 13 trophies locked in `trophies.lock`; see [docs/trophies.md](docs/trophies.md)). Requires `NoTrpDrm` on retail HENkaku/Ensō consoles; local offline use only.

## Setup and Windows Build

Requires a sibling checkout of [xob0t/radical](https://github.com/xob0t/radical) (or `RADICAL_ROOT`), a sibling checkout of `rewind-fork` / [Rewind-IL2CPP-Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) (or `REWIND_ROOT` / `REWIND_EXE` + `REWIND_SIGNATURES`), MinGW-w64, Python 3.11+ with `UnityPy` and `Pillow`, .NET Framework `csc`, the .NET SDK, and Radical's pinned [dn2cpp checkout](https://github.com/xob0t/radical/blob/main/docs/aot-runtime.md#setup-dn2cpp-external-checkout). Set `SIGNALIS_GAME` to the folder containing `SIGNALIS_Data` (or pass `--game <folder>`); Steam's default library path is checked automatically.

1. Build Radical with 3D physics enabled:
   ```powershell
   cmake -G Ninja -B build -DRADICAL_PHYSICS3D=ON
   cmake --build build
   ```
2. Validate the pack and run unit tests:
   ```powershell
   python -I -m unittest discover -s tests -v
   python -I tools/playtest_suite.py --self-test
   ```
3. Run the recovered-IL pipeline and test headless on PC:
   ```powershell
   python -I port.py build recover
   python -I port.py build
   python -I port.py run --frames 120
   ```

`port.py build` fetches SHA-256-verified `Mono.Cecil 0.10.0-beta6` into `work/`, generates Unity `2020.3.36f1` type-tree schemas, verifies the pinned Steam build (`GameAssembly.dll` + `global-metadata.dat`), recovers IL via Rewind, runs repair/compat passes, exports FMOD bank metadata, and builds `work/recovered-build/x64-dn2cpp/GameAssembly.dll`.

- **Automated runs (`port.py run --frames N`):** Hidden window, silent audio, fixed timestep (`RADICAL_FIXED_DT=1`), saves in `work/sandbox/`, outputs in `work/run/` (`radical.log`, `icall-report.txt`, `frames.tsv`). Set `RADICAL_RENDER_SHOT=f1,f2` for backbuffer readbacks.
- **Interactive play (`port.py play`):** Normal window, device audio, real-time pacing, persistent saves in `work/desktop/sandbox/`, clears inherited `RADICAL_*` test switches.

## PS Vita Build and Data Staging

```powershell
# Export the audio metadata before staging the compact bundle, textures and schemas
python -I tools/export_fmod.py
python -I scripts/vita/stage_data.py

# Build release VPK (exports app0:cg-jobs.bin for first-launch shader compilation via libshacccg.suprx,
# LiveArea assets, and SGNL00001_00 TROPHY.TRP, then verifies the VPK)
python -I scripts/vita/build.py --release

# Or build a local development VPK with precompiled shaders
python -I scripts/vita/build.py --precompile-shaders
```

Stage `work/vita-stage/Data` and `work/vita-stage/typetrees` under `ux0:radical-data/signalis/` on your PS Vita (or pass `--console <HOST>` / `--publish-host` to `scripts/vita/stage_data.py`), install `work/recovered-build/armv7-dn2cpp/vpk/radical_vita_game.vpk`, and ensure `libshacccg.suprx` is installed for first-launch shader compilation.

## Verification Tools

- `python -I -m unittest discover -s tests -v` — pack validation, C# 5 compat/pass compilation & runtime smoke tests, trophy & LiveArea checks, texture quantization checks, and oracle/suite tests.
- `python -I tools/playtest_suite.py --list-routes` — automated gamepad playtest routes (Title first-press, Cryogenics Left Stick & door traversal, Options/Graphics/Controls menus, Metro combat/rear-touch/HUD controls, and `BOS_Adler` `CRT/Blur` passthrough).
- `python -I tools/room_suite.py` — multi-room PC/Vita rendering and performance benchmark suite.
