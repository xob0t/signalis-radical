# SIGNALIS on Radical — Architecture & Bringup Status

## Verified Game Inventory

Inspected from the pinned Steam build (`AppID 1262350`, build `20243420`, depot `1262351` manifest `6323355527625119871`):

- **Engine:** Unity `2020.3.36f1` (`2020.3.36.7469419`), **IL2CPP** (`GameAssembly.dll` + `SIGNALIS_Data/il2cpp_data/Metadata/global-metadata.dat`)
- **Graphics:** Built-in Render Pipeline (`m_CustomRenderPipeline = null`), Gamma color space (`m_ActiveColorSpace = 0`), D3D11 (`m_GraphicsAPIs = [2]`), `gc-max-time-slice=3`
- **Data layout:** Single `SIGNALIS_Data/data.unity3d` (~582 MiB UnityFS bundle containing 104 internal files: `globalgamemanagers`, `level0`–`level29`, `sharedassets*`, `Resources/unity_builtin_extra`)
- **Scenes (30 total):** `StartupPC`, `OpeningCard`, `HumbleCard`, `Fmod`, `Disclaimer`, `MainMenu`, `LoadingScreen`, `Credits`, `PEN_Wreck`, `PEN_Hole`, `LOV_Reeducation`, `DET_Detention`, `MED_Medical`, `RES_School`, `RES_Residential`, `ROT_Rotfront`, `BOS_Adler`, `LAB_Labyrinth`, `MEM_Gestade`, and remaining campaign areas
- **Audio:** FMOD Studio (`FMODUnity.dll`, `FMODUnityResonance.dll`) with 15 banks under `SIGNALIS_Data/StreamingAssets/`: `Master.bank`, `Master.strings.bank`, `Ambience.bank`, `DET.bank`, `Enemy.bank`, `LAB.bank`, `MED.bank`, `Music.bank`, `PEN.bank`, `Radio.bank`, `RES.bank`, `ROT.bank`, `UI.bank`, `Weapons.bank`, `World.bank`
- **Third-party middleware replaced/stubbed at the port level (`recovered/game-pack.json`, `recovered/passes/Platform.cs`):**
  - Store / Native SDKs: `com.rlabrecque.steamworks.net.dll`, `steam_api*`, `DualSenseWindowsNative`, `fccore`, `SDL2`, and outbound Trello/URL calls
  - Input: `Rewired_Core.dll`, `Rewired_Windows.dll`, `Rewired_DirectInput` (bridged to Unity legacy `Input` and PS Vita gamepad + rear/front touch zones in `recovered/passes/RewiredStub.cs`)
  - Audio: `FMODUnity.dll`, `fmodstudio` (replaced by `FmodCompat` + `tools/export_fmod.py` + `recovered/passes/SignalisFmodPass.cs`)

## Comparing the port with FMOD Studio

The default test suite runs synthetic checks for the comparator and bank reader. To enable the live comparison, use 64-bit Python on Windows with the .NET Framework C# compiler, Steam build `20243420` and the matching Radical checkout. Set `RADICAL_ROOT` to the checkout containing both the updated FMOD exporter and managed getters. Set `SIGNALIS_GAME` if the installation is outside the default Steam library.

The test reads `work/fmod/events.json` by default. After changing exporter versions, regenerate it from your installed copy with `python -I tools/export_fmod.py` or set `SIGNALIS_FMOD_EVENTS` to an existing matching export. The comparison itself never runs the exporter or the retail player.

```powershell
$env:SIGNALIS_FMOD_LIVE = '1'
$env:SIGNALIS_FMOD_UPDATE = '1'
$env:SIGNALIS_FMOD_TRANSPORT = '1'
python -I -m unittest discover -s tests -p test_fmod_live.py -v
python -I -m unittest discover -s tests -p test_fmod_transport.py -v
```

Each switch enables a separate comparison against the installed FMOD Studio 2.01.09 DLL. Tests verify the DLL hash, select silent output and expose only the validated metadata prefix of each bank through file callbacks. They never supply sample bytes.

- `SIGNALIS_FMOD_LIVE` compares 503 listed events and two anonymous children by GUID. It checks path results, duration, playback flags and 169 parameter slots. A fresh session checks all 505 stopped instances and 14 system parameters without starting events or advancing the mixer. The tests compare name and ID lookups, write results, clamping, user and final values, and attempts to use a parameter outside its scope. Each runtime must round-trip its own opaque IDs. Both sessions fail on a sample request.
- `SIGNALIS_FMOD_UPDATE` advances the clock three times with a single unstarted LAB event. The test compares the discrete local `Chimera` and continuous global `ElsterHealth` before each write, immediately afterwards and after the next update. It includes fractional and integral inputs, requires successful loading without sample requests and checks that the event remains stopped.
- `SIGNALIS_FMOD_TRANSPORT` starts three silent cutscene timelines and compares 14 release decisions at 60 Hz. It checks whether the timeline loops and compares wrap positions within one tick. MEM and ROT must reach the stopped state. EXC checks the first second after release because its final stop depends on unavailable stream data. The callbacks return end-of-file for stream requests. The test fails on a sample loading error or any real audio channel.

The live suite also runs managed scheduling regressions with numeric clip stand-ins and a fixed clock. They check dispatch for all 505 events at default settings and with `RadioVol=1`, then check individual scenarios such as pod timing, footstep layers, menu sounds and Master volume. Audible output and hardware timing need separate validation.

## Bringup Milestones

1. **Stage 1 — Rewind IL recovery & game pack (`recovered/game-pack.json`) — Complete**
   - Pinned Steam build verification (`GameAssembly.dll` + `global-metadata.dat` SHA-256).
   - Full recovered assembly graph and IL repair passes (`recovered/passes/`, wired via `recovered/game-pack.json`: `AstarFixes`, `BclCompat`/`StructCoerce`, `BookFixes`, `BootFixes`, `CombatFixes`, `EventCameraFixes`, `GameplayAudit`, `GameplayReferenceFixes`, `MapSaveFixes`, `ProgressionFixes`, `PuzzleArrayFixes`, `RadioFix`, `RuntimeMathFixes`, `TimerFixes`, `UnityApiRestore`).
2. **Stage 2 — Middleware replacements & `dn2cpp` PC compile — Complete**
   - `Platform.cs` strips/stubs Steamworks, DualSense native plugins, `fccore`, and outbound network calls (`forbid` / `forbid_native`).
   - `RewiredStub.cs` strips/stubs `SDL2` and bridges Rewired actions, axes, controller layouts, and Vita back/front touch zones onto Radical's input layer.
   - `SignalisFmodPass.cs`, `SignalisFmodSetup.cs`, `FmodUnityBridge.cs`, and `tools/export_fmod.py` implement bank loading, bus routing, Vita voice/stream budgets, and radio FFT spectrum taps across all 15 banks.
3. **Stage 3 — Static icall audit & PC gameplay verification — Complete**
   - `StartupPC` -> `MainMenu` -> New Game -> `PEN_Wreck` and campaign rooms verified under `x64-dn2cpp` with Odin serialization, A* pathfinding, Timeline cutscenes, saves, CRT/post-processing, and FMOD playback.
   - Automated verification via `tests/`, `tools/audit_gameplay.py`, `tools/room_suite.py`, `tools/unity_oracle/`, and `tools/playtest_suite.py`.
4. **Stage 4 — PS Vita (`SGNL00001`) rendering, controls & packaging — Complete**
   - **Shaders & Textures** include cleanroom Cg vertex and fragment programs (`recovered/cg/cg-programs.txt`), a pre-swizzled DXT/ETC1/paletted texture substitution pack (`tools/build_vita_textures.py`) and first-launch shader compilation for release builds (`app0:cg-jobs.bin` via `libshacccg.suprx`).
   - **Graphics & Scaling (`VitaControls.cs` / `VitaRuntime.cs` / `VitaOpt.cs`):**
     - `Fitting` (`Pixel Perfect` 640x360, `Letterboxed` 960x540 default, `Distorted` 960x544) with Sharp-Bilinear presentation.
     - `3D Resolution` (`640x360` default or `960x544 (Native)`).
     - `FPS Cap` (`60 FPS` / `30 FPS` via hardware V-Sync, persisted in `PlayerPrefs`).
     - `Fog Quality` (`Off` / `Low` / `High` for supported room height fog and Arena/Sacrifice haze, default `Low`, legacy `Medium` mapped to `Low`, stored independently in `PlayerPrefs` as `VitaFogQuality`).
   - **Controls & Remapping:** Console Mode + PlayStation prompts, physical `L`/`R` Tool/Reload + `Rear L`/`Rear R` Aim/Attack defaults, configurable `Rear Deadzone` (`Off` / `10%`–`40%`, default `15%`), and native `Remap Controls` persisted per-layout in `save/controls.xml`.
   - **Fast Loading & Stability:** Compact `data.unity3d` bundle staging (`scripts/vita/stage_data.py`), deferred door GC, GPU skinning, tight camera culling layers, and low-spec toggle enforcement.
   - **LiveArea, Trophies & Browser Builder:** Automated LiveArea generation (`tools/signalis_livearea.py`, `recovered/livearea.json`), native `SceNpTrophy` packaging (`trophies.lock`, `tools/signalis_trophies.py`, `recovered/compat/VitaTrophies.cs`, [docs/trophies.md](trophies.md)), and the client-side Browser VPK builder (`web/`, `tools/web-aot/`, `scripts/vita/stage_web.py`).
