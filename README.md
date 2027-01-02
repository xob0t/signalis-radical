# SIGNALIS on Radical

Code-only port of SIGNALIS (rose-engine, Unity `2020.3.36f1` IL2CPP, Steam AppID `1262350`, build `20243420`) for [Radical](https://github.com/xob0t/radical), targeting **Windows x64** and **PS Vita (`SGNL00001`)**. Recovers IL from your own PC install via Rewind, applies offline repair and compatibility passes, compiles to C++ via Radical's `dn2cpp` AOT pipeline, and loads the original Unity data (`SIGNALIS_Data/data.unity3d`). No game, Unity, or Sony binaries live in this repository.

## Browser VPK builder

Open the [staged builder](#staging-the-builder) in desktop Chrome or Edge and choose your original Steam build `20243420` folder, containing `GameAssembly.dll` and `SIGNALIS_Data`. The browser checks the build, recovers and repairs the code, converts the assets and compiles the Vita executable locally. No PC preparation tools are required to use the site. Your files stay on your computer.

Allow an hour or more and leave the tab open. A desktop with plenty of free memory is recommended. Save `SIGNALIS.vpk`, copy it to the Vita and install it with VitaShell. First launch compiles the shaders and requires `libshacccg.suprx`. Keep your VPK private.

### Staging the builder

For maintainers, the [builder workflow](.github/workflows/web-builder.yml) pins Radical, dn2cpp and Rewind. It publishes the .NET WebAssembly worker, generates the schemas and downloads the [compiler artifacts](web/aot-toolchain.json). Staging needs no game installation. Serve only `work/web-builder` over localhost or HTTPS. The separate `python -I port.py web` command stages a small install checker for development.

To exercise the staged site in headless Edge with Playwright installed, pass the original game folder.

```powershell
python -I ../radical/tools/web-builder/check_web.py --site work/web-builder --game "$env:SIGNALIS_GAME" --channel msedge --timeout 14400
```

## Status

Playable on **Windows x64 (`x64-dn2cpp`)** and **PS Vita (`SGNL00001`)** with full audio, custom FP16 Vita shaders, Vita controls/remapping, fast room loading, LiveArea packaging, and native trophies. See [docs/plan.md](docs/plan.md) for architecture and milestone details, and [docs/trophies.md](docs/trophies.md) for the PS Vita trophy set.

### PS Vita Features (`SGNL00001`)

- **Graphics & Scaling (`Settings -> Graphics`):**
  - **Fitting:** `Pixel Perfect` (`640x360`), `Letterboxed` (`960x540`, default), and `Distorted` (`960x544`) with Sharp-Bilinear presentation (`CRT/Blur` custom Cg shader).
  - **3D Resolution:** `640x360` (default) or `960x544 (Native)`.
  - **FPS Cap:** `60 FPS` (default) or `30 FPS` via hardware V-Sync (`QualitySettings.vSyncCount`), persisted in `PlayerPrefs` (`VitaFpsCap`).
  - **Fog Quality** controls height fog in supported rooms and the haze in Arena and Sacrifice. Choose `Off`, `Low` (default), or `High`. Existing Medium settings load as Low. Changes preview immediately. Choose **Apply** to keep them. Fog quality and the FPS cap are saved independently.
  - **Shaders & Textures** include cleanroom Cg vertex and fragment programs for 3D, Toon, TMP, post-processing and scene effects (`recovered/cg/cg-programs.txt`), a pre-swizzled Vita texture substitution pack (`tools/build_vita_textures.py`) and compact `data.unity3d` bundle staging (`scripts/vita/stage_data.py`).
- **Controls & Remapping (`Settings -> Controls`):**
  - Built-in Console Mode with PlayStation button prompts (`Cross`, `Circle`, `Square`, `Triangle`, `L`/`R`, `Rear L`/`Rear R`, `Touch L`/`Touch R`) and rumble disabled.
  - By default, physical `L` toggles the Tool/Flashlight and `R` reloads. Hold `Rear L` to aim and tap `Rear R` to attack. Saved control layouts keep their bindings. To apply the new defaults and clear custom bindings, open `Settings` → `Controls` → `Remap Controls` and select `Defaults` in the gamepad popup.
  - **Rear Deadzone:** configurable rear-touchpad edge deadzone (`Off`, `10%`–`40%`, default `15%`, persisted via `PlayerPrefs`).
  - **Remap Controls:** opens the native `RebindMenu` with custom per-layout persistence to `save/controls.xml` (`Start` cancels listening; keyboard-only tabs hidden).
- **Audio & Loading:**
  - FMOD Studio compatibility bridge (`recovered/compat/SignalisFmodSetup.cs`, `FmodUnityBridge.cs`, `tools/export_fmod.py`) covering all 15 shipped FMOD banks with Vita voice/stream budgets and radio FFT tap support.
  - Fast room and scene loading via deferred door GC, tight camera culling layers, GPU skinning, and compact bundle staging.
- **LiveArea & Native Trophies:**
  - Automated LiveArea packaging from pinned Steam store artwork (`tools/signalis_livearea.py`, `recovered/livearea.json`; requires cached store art when offline).
  - Native `SceNpTrophy` set (`SGNL00001_00`, 13 trophies locked in `trophies.lock`; see [docs/trophies.md](docs/trophies.md)). Requires `NoTrpDrm` on retail HENkaku/Ensō consoles; local offline use only.

## Setup and Windows Build

Requires a sibling checkout of [xob0t/radical](https://github.com/xob0t/radical) (or `RADICAL_ROOT`), a sibling checkout of `rewind-fork` / [xob0t/Rewind-IL2CPP-Decompiler](https://github.com/xob0t/Rewind-IL2CPP-Decompiler) (or `REWIND_ROOT` / `REWIND_EXE` + `REWIND_SIGNATURES`), MinGW-w64, Python 3.11+ with `UnityPy`, `Pillow`, and `NumPy`, .NET Framework `csc`, the .NET SDK, and Radical's pinned [dn2cpp checkout](https://github.com/xob0t/radical/blob/main/docs/aot-runtime.md#setup-and-updating-the-dn2cpp-pin). Set `SIGNALIS_GAME` to the folder containing `SIGNALIS_Data` (or pass `--game <folder>`); Steam's default library path is checked automatically.

1. In the Radical checkout, build with 3D physics enabled:
   ```powershell
   cmake -G Ninja -B build -DRADICAL_PHYSICS3D=ON
   cmake --build build
   ```
2. In the SIGNALIS port checkout, validate the pack and run unit tests:
   ```powershell
   python -I -m unittest discover -s tests -v
   python -I tools/playtest_suite.py --self-test
   ```
3. Build the offline package and audit the generated C++ before playtesting. Adjust `../radical` if the engine checkout is elsewhere. The audit defaults enable both Physics3D and NavMesh, matching the game pack.
   ```powershell
   python -I port.py build
   python -I ../radical/tools/audit_icalls.py --cpp-dir work/recovered/x64-release-dn2cpp/il2cpp/cpp
   ```
4. Review missing and stubbed calls against their game callers, then test headless on PC.
   ```powershell
   python -I port.py run --frames 120
   ```

`port.py build` fetches SHA-256-verified `Mono.Cecil 0.10.0-beta6` into `work/`, generates Unity `2020.3.36f1` type-tree schemas, verifies the pinned Steam build (`GameAssembly.dll` + `global-metadata.dat`), recovers IL via Rewind, runs repair/compat passes, exports FMOD bank metadata, and builds `work/recovered-build/x64-dn2cpp/GameAssembly.dll`.

- **Automated runs (`port.py run --frames N`):** Hidden window, silent audio, fixed timestep (`RADICAL_FIXED_DT=1`), saves in `work/sandbox/`, outputs in `work/run/` (`radical.log`, `icall-report.txt`, `frames.tsv`). Set `RADICAL_RENDER_SHOT=f1,f2` for backbuffer readbacks. To record the mix, set `RADICAL_AUDIO=wav:<absolute path to a .wav file under the port's work/>`. Other audio settings are muted.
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

The preload list moves shader preparation, texture uploads and mesh reads into scene loading to shorten pauses during the Cryogenics opening and the snowy Gate approach.

- **Manual staging with external data** requires regenerating the staged data and copying the updated `Data/radical-first-use.txt` to the same location on the Vita. Installing the executable VPK alone leaves the old list in place.
- **Browser builds** include `data/radical-first-use.txt` in the generated VPK. Rebuild and install the VPK to update the list.

## Verification Tools

- `python -I -m unittest discover -s tests -v` — pack validation, C# 5 compat/pass compilation & runtime smoke tests, trophy & LiveArea checks, texture quantization checks, and oracle/suite tests.
- `python -I tools/playtest_suite.py --list-routes` — automated gamepad playtest routes (Title first-press, Cryogenics Left Stick / turn-release / door traversal, Cockpit dialogue, Options/Graphics/Controls menus, Metro combat/rear-touch/HUD controls, and `BOS_Adler` `CRT/Blur` passthrough, plus opt-in `personell_bed`, `cryo_panel`, and `field_manual`).
- `python -I tools/room_suite.py` — multi-room PC/Vita rendering and performance benchmark suite.

### Checking recovered gameplay

The repair stage scans both script assemblies, including nested coroutine bodies and handlers with no managed callers. The two `repair-Assembly-CSharp*.log` files under `work/recovered` list findings marked `GAMEPLAY`. Region scripts and the shared gameplay types listed in `GameplayAudit.cs` fail repair on unresolved operations, discarded implementations or unsupported bodies. Recovery notes alone are informational.

After a dn2cpp build, run `python -I tools/audit_gameplay.py`. If several builds exist, select one with `--events work/recovered/armv7-release-dn2cpp/persistent-calls.tsv`. Use `--recovered` to select a different recovery directory. Keep the event list, original assemblies and repaired assemblies from the same build.

The command reports a path from a serialized Unity event to each suspect method and exits with status 1 when it finds any. It follows direct script references, delegates and iterator construction. Review the path and the relevant branch conditions. Offline platform stubs, alternate save formats and unused controller screens can appear. Dynamic dispatch, reflection, native behavior and visual layout still need separate checks.

On the pinned Steam build, the Vita scan reports 14 sites for review. Six Trello calls and one Steam check use offline stubs. Seven calls belong to the inactive Rewired ControlMapper screens. Vita uses the separate `RebindMenu`. Recheck these assumptions if the platform configuration or scene data changes.

For automated checks on the pinned offline Vita build, add `--check-vita`. It prints the reviewed findings and fails on other findings or changed counts of script targets and external bases. Each review covers the reported flags, the first caller chain's signatures and the affected method body. Inspect changed instructions and branch conditions before updating a review in `tools/GameplayEvents.cs`. Each method is visited once, so a clean result cannot establish that every route through a shared method is safe.

For Vita builds use a Radical revision containing the ARM triangle-mesh collision fix from [Radical #1097](https://github.com/xob0t/radical/pull/1097). The optional `personell_bed` route in `tools/playtest_suite.py` walks into the recessed bed in the Penrose crew quarters, releases the stick and backs away. It checks the player capsule against the authored collision surface. Run this route on the target architecture.

The optional `cryo_panel` route opens the Cryogenics override and toggles its center button twice. It checks both the active light and the displayed button. The Vita runner also checks shader diagnostics, including the separate StylizedWater spot pass warning.

The optional `field_manual` route reads the English Penrose manual in Stern Hall. It checks that the cover, title and three body pages appear separately, that the page indicator stays clear and that turning back and forward restores the same pages. Other alphabets and alternate fonts need separate rendering checks.

The optional `school_visibility` route enters the first-person `RES_School` sequence (`Events/ROT_School`), leaves `CullZoneClassRoom` so the classroom culls, and stays inside `CullZoneLibrary` to verify `SchoolPotato::Update()` keeps `Classroom_1` and `LibraryFurniture` active across consecutive frames with a non-blank library backbuffer.

The optional `sidestep_foot_lift` route picks up and equips the flare gun in `EXC_Mines` (`Office (Save Room)`), holds aim (Vita `Rear L` and PC left trigger), and sidesteps west and east to verify `ikSidestepFootPlacer::LateUpdate()` lifts and grounds both feet in bounded sine arcs while Elster moves horizontally.

### Checking the code room cutscene audio

Run `python -I tools/check_oddity.py --prepare work/oddity.txt` to create a gamepad script and print the arguments for Radical's sandboxed Vita game runner. Use the default controller layout and hold the device lock while running it. Afterward, run `python -I tools/check_oddity.py --check <run-directory>` with the directory containing `radical.log` and `frames.tsv`. Pass `--events <events.json>` if the matching FMOD export is outside `work/fmod`.

The check confirms the book pickup and fresh clip starts across the first 90 seconds of the cutscene. Listen on the console to check the mix and the transition into the next room.

### Checking the bathroom mirrors

Use NumPy, Pillow and a disposable Vita sandbox with default controls and fitting. With the device lock held, run

```sh
python -I tools/playtest_suite.py --target vita --routes overlook_mirror --host <console> --vita-run-py ../radical/tools/vita-console/run.py --vpk <installed-vpk> --out work/mirror-check
```

The route steps left and right in front of the Overlook bathroom sinks. It measures movement and the reflected red chest panel in three 960×544 backbuffer captures. The unlit panes provide a control for flicker and dust.

### Checking the Mess Hall tape pickup

Use a disposable Vita test sandbox with layout 0 (Default) and no `controls.xml`. Run this command under [Radical's device lock](https://github.com/xob0t/radical/blob/main/docs/vita-console.md) with NumPy and Pillow installed. Replace the placeholders with the locked console and the local VPK matching its installed build.

```sh
python -I tools/playtest_suite.py --target vita --routes tape_pickup --host <console> --vita-run-py ../radical/tools/vita-console/run.py --vpk <installed-vpk> --out work/tape-check
```

The route moves the cursor over the tape, checks the pickup prompt and verifies that the tape disappears from the desk.

To test a damaged remap on the same layout, append `--tape-remap --tape-layout 0 --dry-run`. The runner writes `work/tape-check/tape_pickup/controls.xml` locally. While holding the lock, copy it to `<test sandbox>/SIGNALIS/save/controls.xml`, run again without `--dry-run`, then remove only the file you staged. Never overwrite existing controls or use real saves. For Alternate, select layout 1 in the sandbox and use `--tape-layout 1` for both commands. The test puts vertical movement on the right stick and duplicates Circle on the horizontal axis so that both loading and repairing the map are necessary for the pickup.

### Measuring Vita height fog

Low samples one translucent layer and High samples three from the original 19, 35 or 127 planes. Both settings preserve full-stack opacity and approximate the lighting. More layers soften depth transitions and cost more to render. Edges where a plane intersects scenery can still be visible.

The Vita renderer uses private meshes for the game's managed height fog. For stacks baked into shared geometry, it reconstructs the local planes from the renderer bounds. VertexFog materials use a transparent approximation that omits scrolling noise. Low and High share the same single-pass haze in Arena and Sacrifice. Off disables both height fog and that haze. Scripted particles, mirror cameras and volumetric effects have separate controls in the game code.

For benchmarking, `RADICAL_GAME_HEIGHT_FOG` overrides the saved `VitaFogQuality` for the run. Use 0 for off or 1 through 7 for an exact layer count. Omit the override to test a saved menu setting.

With a test build and a configured Vita, use the same graphics settings and separate output folders for both runs.

```sh
python -I tools/room_suite.py vita --cases pen-maint,pen-lower,pen-cryo --profile 0 --frames 350 --window 150-300 --shot-frame 320 --height-fog 0 --out work/fog-off
python -I tools/room_suite.py vita --cases pen-maint,pen-lower,pen-cryo --profile 0 --frames 350 --window 150-300 --shot-frame 320 --height-fog 3 --out work/fog-high
```

The opening room is Maintenance (Start). Check it and Lower Gallery separately from Cryogenics, which uses a different fog material. To check a statically batched stack, use `--cases lov-aula`. In each room’s `metrics.json`, check that `height_fog_split` matches across runs (0 for default, 1 for native). The suite verifies the room and active stack count. Compare the screenshots, FPS, display misses and draw counts as well. A log marker alone cannot show whether the fog contributed pixels.
