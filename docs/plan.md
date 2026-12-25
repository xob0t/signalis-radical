# SIGNALIS on Radical — Bringup Plan

## Verified Game Inventory

Inspected from the pinned Steam build (`AppID 1262350`, build `20243420`, depot `1262351` manifest `6323355527625119871`):

- **Engine:** Unity `2020.3.36f1` (`2020.3.36.7469419`), **IL2CPP** (`GameAssembly.dll` + `SIGNALIS_Data/il2cpp_data/Metadata/global-metadata.dat`)
- **Graphics:** Built-in Render Pipeline (`m_CustomRenderPipeline = null`), Gamma color space (`m_ActiveColorSpace = 0`), D3D11 (`m_GraphicsAPIs = [2]`), `gc-max-time-slice=3`
- **Data layout:** Single `SIGNALIS_Data/data.unity3d` (~610 MB UnityFS bundle containing 104 internal files: `globalgamemanagers`, `level0`–`level29`, `sharedassets*`, `Resources/unity_builtin_extra`)
- **Scenes (30 total):** `StartupPC`, `OpeningCard`, `HumbleCard`, `Fmod`, `Disclaimer`, `MainMenu`, `LoadingScreen`, `Credits`, `PEN_Wreck`, `PEN_Hole`, `LOV_Reeducation`, `DET_Detention`, `MED_Medical`, `RES_School`, `RES_Residential`, plus 15 later areas
- **Audio:** FMOD Studio (`FMODUnity.dll`, `FMODUnityResonance.dll`, `fmodstudio.dll`, `resonanceaudio.dll`) with 15 banks under `SIGNALIS_Data/StreamingAssets/`: `Master.bank`, `Master.strings.bank`, `Ambience.bank`, `DET.bank`, `Enemy.bank`, `LAB.bank`, `MED.bank`, `Music.bank`, `PEN.bank`, `Radio.bank`, `RES.bank`, `ROT.bank`, `UI.bank`, `Weapons.bank`, `World.bank`
- **Native plugins (`SIGNALIS_Data/Plugins/x86_64/`):**
  - `steam_api64.dll` — Steamworks.NET (`com.rlabrecque.steamworks.net.dll`)
  - `fmodstudio.dll`, `resonanceaudio.dll` — FMOD Studio + Resonance Audio
  - `Rewired_DirectInput.dll` — Rewired input (`Rewired_Core.dll`, `Rewired_Windows.dll`)
  - `ds5w_x64.dll`, `DualSenseWindowsNative.dll` — DualSense haptics/adaptive triggers
  - `fccore.dll`
- **Third-party managed assemblies (`ScriptingAssemblies.json`):**
  - Game code: `Assembly-CSharp.dll`, `Assembly-CSharp-firstpass.dll`
  - Store / Console SDKs (to stub/prune): `com.rlabrecque.steamworks.net.dll`, `XGamingRuntime.dll`, `GdkUtilities.dll`, `XblPCSandbox.dll`, `SonyPS4SaveData.dll`, `SonyPS4CommonDialog.dll`, `SonyNP.dll`
  - Input: `Rewired_Core.dll`, `Rewired_Windows.dll`
  - Audio: `FMODUnity.dll`, `FMODUnityResonance.dll`
  - Serialization: `Sirenix.Serialization.dll`, `Sirenix.Serialization.Config.dll`, `Sirenix.Serialization.AOTGenerated.dll`, `Sirenix.OdinInspector.Attributes.dll`, `Sirenix.OdinInspector.CompatibilityLayer.dll`, `Sirenix.Utilities.dll`
  - Pathfinding: `AstarPathfindingProject.dll`, `Pathfinding.Ionic.Zip.Reduced.dll`, `Pathfinding.ClipperLib.dll`, `Pathfinding.Poly2Tri.dll`
  - Rendering / Utility: `Unity.Timeline.dll`, `Unity.RenderPipelines.Core.Runtime.dll`, `Unity.RenderPipelines.Core.ShaderLibrary.dll`, `Unity.RenderPipelines.ShaderGraph.ShaderGraphLibrary.dll`, `UnityEngine.UI.dll`, `AmplifyShaderEditor.Samples.BuiltIn.dll`, `MeshExtension.dll`, `ch.sycoforge.Decal.dll`, `ch.sycoforge.Logging.dll`, `ch.sycoforge.Unity.Runtime.dll`

## Milestones

1. **Stage 1 — Rewind IL recovery & gap inventory**
   - Run `python -I port.py build recover` using `rewind-fork` (`unity-2020.3.49f1-windows-x64.sig`, or generate a `2020.3.36f1` signature if needed).
   - Inspect recovered assemblies, gap counts, assembly reference graph, and P/Invoke inventory.
   - Finalize the full `assemblies` list in `recovered/game-pack.json`.
2. **Stage 2 — Platform / middleware passes & `dn2cpp` PC compile**
   - Add `Platform` pass to stub/prune Steamworks, Xbox GDK, PS4 SDK, DualSense native plugins, and outbound network calls (`forbid` / `forbid_native`).
   - Add Rewind repair rules for any IL gaps blocking compilation or runtime behaviour.
   - Replace/shim Rewired (mapping onto Unity legacy `Input` / Vita pad) and FMOD Studio (starting with a minimal no-crash shim, then porting the `rubinite-radical` FSB5/bank-metadata approach).
   - Get a clean `python -I port.py build` producing `work/recovered-build/x64-dn2cpp/GameAssembly.dll`.
3. **Stage 3 — Static icall audit**
   - Run `python -I <radical>/tools/audit_icalls.py --cpp-dir work/recovered-build/x64-dn2cpp/cpp --no-navmesh`.
   - Triage missing/stubbed icalls against SIGNALIS callers and land gameplay-, physics-, animation-, rendering-, and audio-critical icalls in `xob0t/radical` up front.
4. **Stage 4 — PC headless boot to Main Menu & first gameplay (`PEN_Wreck`)**
   - Verify `data.unity3d` loading, type-tree schema `2020.3.36f1`, `StartupPC` -> `MainMenu` -> New Game -> `PEN_Wreck`.
   - Verify Odin serialization, A* pathfinding, Timeline cutscenes, saves, CRT/post-processing, and FMOD bank playback.
   - Add automated route scripts and visual checks.
5. **Stage 5 — PS Vita (`SGNL00001`) bringup & optimization**
   - Build ARMv7 `dn2cpp` VPK, Vita3K smoke test, custom Cg shaders, texture/audio memory budgets, and console hardware benchmarks.
