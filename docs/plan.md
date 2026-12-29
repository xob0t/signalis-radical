# SIGNALIS on Radical — Architecture & Bringup Status

## Verified Game Inventory

Inspected from the pinned Steam build (`AppID 1262350`, build `20243420`, depot `1262351` manifest `6323355527625119871`):

- **Engine:** Unity `2020.3.36f1` (`2020.3.36.7469419`), **IL2CPP** (`GameAssembly.dll` + `SIGNALIS_Data/il2cpp_data/Metadata/global-metadata.dat`)
- **Graphics:** Built-in Render Pipeline (`m_CustomRenderPipeline = null`), Gamma color space (`m_ActiveColorSpace = 0`), D3D11 (`m_GraphicsAPIs = [2]`), `gc-max-time-slice=3`
- **Data layout:** Single `SIGNALIS_Data/data.unity3d` (~582 MiB UnityFS bundle containing 104 internal files: `globalgamemanagers`, `level0`–`level29`, `sharedassets*`, `Resources/unity_builtin_extra`)
- **Scenes (30 total):** `StartupPC`, `OpeningCard`, `HumbleCard`, `Fmod`, `Disclaimer`, `MainMenu`, `LoadingScreen`, `Credits`, `PEN_Wreck`, `PEN_Hole`, `LOV_Reeducation`, `DET_Detention`, `MED_Medical`, `RES_School`, `RES_Residential`, `ROT_Rotfront`, `BOS_Adler`, `LAB_Labyrinth`, `MEM_Gestade`, and remaining campaign areas
- **Audio:** FMOD Studio (`FMODUnity.dll`, `FMODUnityResonance.dll`) with 15 banks under `SIGNALIS_Data/StreamingAssets/`: `Master.bank`, `Master.strings.bank`, `Ambience.bank`, `DET.bank`, `Enemy.bank`, `LAB.bank`, `MED.bank`, `Music.bank`, `PEN.bank`, `Radio.bank`, `RES.bank`, `ROT.bank`, `UI.bank`, `Weapons.bank`, `World.bank`
- **Third-party middleware replaced/stubbed at the port level:**
  - Store / Console SDKs: `com.rlabrecque.steamworks.net.dll`, `XGamingRuntime.dll`, `GdkUtilities.dll`, `XblPCSandbox.dll`, `SonyPS4SaveData.dll`, `SonyPS4CommonDialog.dll`, `SonyNP.dll`, `steam_api64.dll`, `ds5w_x64.dll`, `DualSenseWindowsNative.dll`
  - Input: `Rewired_Core.dll`, `Rewired_Windows.dll`, `Rewired_DirectInput.dll` (bridged to Unity legacy `Input` and PS Vita gamepad + rear/front touch zones in `recovered/passes/RewiredStub.cs`)
  - Audio: `FMODUnity.dll`, `FMODUnityResonance.dll`, `fmodstudio.dll`, `resonanceaudio.dll` (replaced by `FmodCompat` + `tools/export_fmod.py` + `recovered/passes/SignalisFmodPass.cs`)

## Bringup Milestones

1. **Stage 1 — Rewind IL recovery & game pack (`recovered/game-pack.json`) — Complete**
   - Pinned Steam build verification (`GameAssembly.dll` + `global-metadata.dat` SHA-256).
   - Full recovered assembly graph and IL repair rules (`AstarFixes.cs`, `BclCompat.cs`, `BootFixes.cs`, `RadioFix.cs`, `StructCoerce.cs`, `UnityApiRestore.cs`).
2. **Stage 2 — Middleware replacements & `dn2cpp` PC compile — Complete**
   - `Platform.cs` strips/stubs Steamworks, Xbox GDK, PS4 SDK, DualSense native plugins, and outbound network calls (`forbid` / `forbid_native`).
   - `RewiredStub.cs` bridges Rewired actions, axes, controller layouts, and Vita back/front touch zones onto Radical's input layer.
   - `SignalisFmodPass.cs`, `SignalisFmodSetup.cs`, `FmodUnityBridge.cs`, and `tools/export_fmod.py` implement bank loading, bus routing, Vita voice/stream budgets, and radio FFT spectrum taps across all 15 banks.
3. **Stage 3 — Static icall audit & PC gameplay verification — Complete**
   - `StartupPC` -> `MainMenu` -> New Game -> `PEN_Wreck` and campaign rooms verified under `x64-dn2cpp` with Odin serialization, A* pathfinding, Timeline cutscenes, saves, CRT/post-processing, and FMOD playback.
   - Automated verification via `tests/`, `tools/room_suite.py`, `tools/unity_oracle/`, and `tools/playtest_suite.py`.
4. **Stage 4 — PS Vita (`SGNL00001`) rendering, controls & packaging — Complete**
   - **Shaders & Textures:** 75 cleanroom FP16 Cg shader sources (`recovered/cg/cg-programs.txt`) + pre-swizzled DXT/ETC1/paletted texture substitution pack (`tools/build_vita_textures.py`) + release first-launch shader compilation (`app0:cg-jobs.bin` via `libshacccg.suprx`).
   - **Graphics & Scaling (`VitaControls.cs` / `VitaRuntime.cs` / `VitaOpt.cs`):**
     - `Fitting` (`Pixel Perfect` 640x360, `Letterboxed` 960x540 default, `Distorted` 960x544) with Sharp-Bilinear presentation.
     - `3D Resolution` (`640x360` default or `960x544 (Native)`).
     - `FPS Cap` (`60 FPS` / `30 FPS` via hardware V-Sync, persisted in `PlayerPrefs`).
     - `Fog Quality` (Off / Low / High for crashed Penrose height fog, default Low, stored independently in `PlayerPrefs` as `VitaFogQuality`).
   - **Controls & Remapping:** Console Mode + PlayStation prompts, physical `L`/`R` Aim/Attack + `Rear L`/`Rear R` Tool/Reload defaults, configurable `Rear Deadzone` (`Off` / `10%`–`40%`, default `15%`), and native `Remap Controls` persisted per-layout in `save/controls.xml`.
   - **Fast Loading & Stability:** Compact `data.unity3d` bundle staging (`scripts/vita/stage_data.py`), deferred door GC, GPU skinning, tight camera culling layers, and low-spec toggle enforcement.
   - **LiveArea & Trophies:** Automated LiveArea generation (`tools/signalis_livearea.py`, `recovered/livearea.json`) and native `SceNpTrophy` packaging (`trophies.lock`, `tools/signalis_trophies.py`, `recovered/compat/VitaTrophies.cs`, [docs/trophies.md](trophies.md)).
