"""Unit tests for cheap PS Vita flickering-lights restoration (VitaOpt + VitaRuntime)."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import UNITY_STUBS_CS, _find_cecil, _find_csc

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"


class VitaLampFlickerTests(unittest.TestCase):
    def test_vita_lamp_flicker_source_invariants(self):
        hooks = (ROOT / "recovered/passes/VitaOpt.cs").read_text(encoding="utf-8")
        for needle in (
            "HookLightFlicker(",
            "IVitaLightFlicker",
            "VitaFlickerConfig",
            "FillVitaFlickerConfig",
            "__VitaIsPhotosensitive",
            "PhotosensitiveModeProvider",
            "OnRoomEntered",
            "expected 5 Vita lamp flicker hooks",
        ):
            self.assertIn(needle, hooks)

        runtime = (ROOT / "recovered/compat/VitaRuntime.cs").read_text(encoding="utf-8")
        for needle in (
            "public sealed class VitaFlickerConfig",
            "public interface IVitaLightFlicker",
            "const int MaxActiveFlickerLamps = 6;",
            "const float FlickerTickStep = 1f / 12f;",
            "const byte KindLightFlicker = 12;",
            "SceneManager.sceneUnloaded += OnSceneUnloaded;",
            "UnloadSceneLampFlicker(",
            "ResetLampFlicker()",
            "RegisterSceneFlickerSources(",
            "TickLampFlicker(",
            "public static void OnRoomEntered()",
            'WarnScenePhase("flicker", e)',
        ):
            self.assertIn(needle, runtime)

        # Invariant check: grain, VHS, vignette/scanlines, and dust remain disabled on Vita.
        heavy_block = runtime.split("HeavyPostFxTypes =", 1)[1].split("};", 1)[0]
        for must_stay_disabled in (
            '"NoiseAndGrain"',
            '"UnityStandardAssets.ImageEffects.NoiseAndGrain"',
            '"postVHSPro"',
            '"VignetteAndChromaticAberration"',
            '"Kino.Vignette"',
            '"CRT"',
            '"CRTFlicker"',
            '"CRTEffect"',
            '"VLB.VolumetricDustParticles"',
        ):
            self.assertIn(must_stay_disabled, heavy_block)
        # LightFlicker is handled via KindLightFlicker (disabled + registered for cheap Vita tick).
        self.assertNotIn('"LightFlicker"', heavy_block)
        self.assertIn('map["LightFlicker"] = KindLightFlicker;', runtime)

        controls = (ROOT / "recovered/compat/VitaControls.cs").read_text(encoding="utf-8")
        hidden_block = controls.split("HiddenGraphicsRows =", 1)[1].split("};", 1)[0]
        for row in ("Veil", "Decal Lasers", "Film Grain", "CRT Mode"):
            self.assertIn(f'"{row}"', hidden_block)

    def test_vita_opt_light_flicker_pass_csharp5_and_behavior(self):
        csc = _find_csc()
        cecil = _find_cecil()
        if csc is None or cecil is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime, and Mono.Cecil")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "Host.cs").write_text(
                """
                using System.Collections.Generic;
                using Mono.Cecil;
                using Mono.Cecil.Cil;
                static class PlatformStubs {
                    public static void CheckStacks(ISet<MethodDefinition> methods, string tag, List<string> errors) {}
                }
                static class AssemblyRefs {
                    public static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types) { return types; }
                }
                namespace Repairs {
                    static class Cleanup { public static void LongBranches(MethodBody body) {} }
                    static class Engine { public static string Name(MethodDefinition m) { return m.FullName; } }
                }
                """,
                encoding="utf-8",
            )
            # Compile VitaOpt.cs strictly as C# 5 with warnings-as-errors.
            r_opt = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-target:library", "-out:VitaOptPass.dll",
                    "-r:" + str(cecil), "Host.cs", str(ROOT / "recovered/passes/VitaOpt.cs"),
                ],
                cwd=tmp, text=True, capture_output=True,
            )
            self.assertEqual(r_opt.returncode, 0, r_opt.stdout + r_opt.stderr)

            # Build FmodCompat.dll with real VitaRuntime.cs and toggleable target ("vita" vs "pc").
            (tmp / "TargetSwitch.cs").write_text(
                """
                namespace Radical {
                    public static class Runtime {
                        public static string Mode = "vita";
                        public static string Target() { return Mode; }
                    }
                }
                """,
                encoding="utf-8",
            )
            r_compat = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-target:library", "-out:FmodCompat.dll",
                    "UnityStubs.cs", "TargetSwitch.cs",
                    str(ROOT / "recovered/compat/VitaRuntime.cs"),
                ],
                cwd=tmp, text=True, capture_output=True,
            )
            self.assertEqual(r_compat.returncode, 0, r_compat.stdout + r_compat.stderr)

            # Build synthetic Assembly-CSharp.dll matching real SIGNALIS LightFlicker/PlayerState/ElsterSettings.
            (tmp / "GameSynth.cs").write_text(
                """
                using UnityEngine;
                public class ElsterSettings : ScriptableObject {
                    public bool photosensitiveMode;
                }
                public class Room : MonoBehaviour {
                    public string roomName;
                }
                public class PlayerState : MonoBehaviour {
                    public static ElsterSettings settings;
                    public static Room currentRoom;
                    public int awakeRuns;
                    public void Awake() { awakeRuns++; }
                    public static void EnterRoom(Room r) { currentRoom = r; }
                }
                public class LightFlicker : MonoBehaviour {
                    public Light lamp;
                    public bool complex = true;
                    public float flickerHertz = 50f;
                    public float HertzIntensity = 0.5f;
                    public float flickerChance;
                    public AnimationCurve chanceCurve;
                    public float chanceTime;
                    public Vector2 intensityRange;
                    public float modifier = 1f;
                    public int startCalls;
                    public int updateCalls;
                    public void Start() { startCalls++; }
                    public void Update() { updateCalls++; if (lamp != null) lamp.intensity = 99f; }
                }
                """,
                encoding="utf-8",
            )
            r_game = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-target:library",
                    "-out:Assembly-CSharp.dll", "-r:FmodCompat.dll", "GameSynth.cs",
                ],
                cwd=tmp, text=True, capture_output=True,
            )
            self.assertEqual(r_game.returncode, 0, r_game.stdout + r_game.stderr)

            # Apply real VitaOpt.HookLightFlicker to Assembly-CSharp.dll.
            (tmp / "PatchFlicker.cs").write_text(
                """
                using System;
                using System.Collections.Generic;
                using Mono.Cecil;
                class PatchFlicker {
                    static int Main() {
                        var rp = new ReaderParameters();
                        var res = new DefaultAssemblyResolver();
                        res.AddSearchDirectory(".");
                        rp.AssemblyResolver = res;
                        var asm = AssemblyDefinition.ReadAssembly("Assembly-CSharp.dll", rp);
                        var changed = new HashSet<MethodDefinition>();
                        var log = new List<string>();
                        var errs = new List<string>();
                        int hits = VitaOpt.HookLightFlicker(asm.MainModule, changed, log, errs);
                        if (errs.Count > 0 || hits != 5) {
                            Console.Error.WriteLine("hits=" + hits + " errs=" + string.Join("; ", errs));
                            return 2;
                        }
                        asm.Write("Assembly-CSharp.patched.dll");
                        asm.Dispose();
                        System.IO.File.Delete("Assembly-CSharp.dll");
                        System.IO.File.Move("Assembly-CSharp.patched.dll", "Assembly-CSharp.dll");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            r_patch_build = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-out:PatchFlicker.exe",
                    "-r:" + str(cecil), "Host.cs",
                    str(ROOT / "recovered/passes/VitaOpt.cs"), "PatchFlicker.cs",
                ],
                cwd=tmp, text=True, capture_output=True,
            )
            self.assertEqual(r_patch_build.returncode, 0, r_patch_build.stdout + r_patch_build.stderr)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            cmd_patch = [str(tmp / "PatchFlicker.exe")]
            r_patch = subprocess.run(
                cmd_patch if os.name == "nt" else ["mono", *cmd_patch],
                cwd=tmp, text=True, capture_output=True,
            )
            self.assertEqual(r_patch.returncode, 0, r_patch.stdout + r_patch.stderr)

            # Execute patched Assembly-CSharp.dll on BOTH Vita and PC targets.
            for mode in ("vita", "pc"):
                (tmp / f"Verify_{mode}.cs").write_text(
                    f"""
                    using System;
                    using Signalis;
                    using UnityEngine;
                    using UnityEngine.SceneManagement;
                    class Verify_{mode} {{
                        static void Assert(bool cond, string msg) {{
                            if (!cond) throw new Exception("FAIL [{mode}]: " + msg);
                        }}
                        static int Main() {{
                            Radical.Runtime.Mode = "{mode}";
                            bool isVita = "{mode}" == "vita";
                            Assert(VitaRuntime.IsVita() == isVita, "IsVita matches target");

                            var psGo = new GameObject("PlayerState");
                            var ps = psGo.AddComponent<PlayerState>();
                            ps.Awake();
                            Assert(ps.awakeRuns == 1, "PlayerState.Awake ran");

                            if (isVita) {{
                                Assert(VitaRuntime.PhotosensitiveModeProvider != null, "PhotosensitiveModeProvider wired on Vita");
                                PlayerState.settings = null;
                                Assert(VitaRuntime.PhotosensitiveModeProvider(), "null settings safely treated as photosensitive");
                                PlayerState.settings = new ElsterSettings {{ photosensitiveMode = true }};
                                Assert(VitaRuntime.PhotosensitiveModeProvider(), "photosensitiveMode=true reported");
                                PlayerState.settings.photosensitiveMode = false;
                                Assert(!VitaRuntime.PhotosensitiveModeProvider(), "photosensitiveMode=false reported");
                                PlayerState.settings.destroyed = true;
                                Assert(VitaRuntime.PhotosensitiveModeProvider(), "destroyed Unity ScriptableObject settings safely treated as photosensitive");
                                PlayerState.settings.destroyed = false;
                            }} else {{
                                Assert(VitaRuntime.PhotosensitiveModeProvider == null, "PC does not wire Vita PhotosensitiveModeProvider");
                            }}

                            var lightGo = new GameObject("Lamp");
                            lightGo.scene = new Scene {{ handle = 1, name = "PEN_Wreck" }};
                            var l = lightGo.AddComponent<Light>();
                            l.intensity = 4.25f;
                            l.shadows = LightShadows.None;
                            var lf = lightGo.AddComponent<LightFlicker>();
                            lf.lamp = l;
                            lf.complex = false;
                            lf.flickerHertz = 4f;
                            lf.HertzIntensity = 0.25f;
                            var curve = new AnimationCurve {{ constantValue = 0.75f }};
                            lf.chanceCurve = curve;
                            lf.chanceTime = 2.5f;
                            lf.intensityRange = new Vector2(1.2f, 3.4f);
                            lf.modifier = 0.9f;

                            // Typed IVitaLightFlicker interface check (zero reflection, class config avoids StructBits FmodCompat resolve).
                            IVitaLightFlicker iface = lf as IVitaLightFlicker;
                            Assert(iface != null, "LightFlicker implements IVitaLightFlicker");
                            Assert(!typeof(VitaFlickerConfig).IsValueType, "VitaFlickerConfig must be a class so StructBits skips it");
                            iface.FillVitaFlickerConfig(null);
                            var cfg = new VitaFlickerConfig();
                            iface.FillVitaFlickerConfig(cfg);
                            Assert(object.ReferenceEquals(cfg.Lamp, l), "cfg.Lamp");
                            Assert(cfg.Complex == false, "cfg.Complex");
                            Assert(cfg.Hertz == 4f, "cfg.Hertz");
                            Assert(cfg.HertzIntensity == 0.25f, "cfg.HertzIntensity");
                            Assert(object.ReferenceEquals(cfg.ChanceCurve, curve), "cfg.ChanceCurve");
                            Assert(cfg.ChanceTime == 2.5f, "cfg.ChanceTime");
                            Assert(cfg.IntensityRange.x == 1.2f && cfg.IntensityRange.y == 3.4f, "cfg.IntensityRange");
                            Assert(cfg.Modifier == 0.9f, "cfg.Modifier");

                            // Start() & Update() guarded on Vita, untouched on PC.
                            lf.Start();
                            lf.Update();
                            if (isVita) {{
                                Assert(lf.startCalls == 0 && lf.updateCalls == 0, "stock Start/Update skipped on Vita");
                                Assert(l.intensity == 4.25f, "stock Update did not touch lamp intensity on Vita");
                            }} else {{
                                Assert(lf.startCalls == 1 && lf.updateCalls == 1, "stock Start/Update ran on PC");
                                Assert(l.intensity == 99f, "stock Update ran normally on PC");
                            }}

                            // EnterRoom notifies VitaRuntime.OnRoomEntered() on Vita ONLY without disrupting Room assignment.
                            var refreshFld = typeof(VitaRuntime).GetField("s_FlickerNeedsRefresh",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                            Assert(refreshFld != null, "s_FlickerNeedsRefresh field present");
                            refreshFld.SetValue(null, false);
                            var roomGo = new GameObject("Maintenance");
                            var room = roomGo.AddComponent<Room>();
                            room.roomName = "Maintenance";
                            PlayerState.EnterRoom(room);
                            Assert(object.ReferenceEquals(PlayerState.currentRoom, room), "currentRoom updated");
                            bool refreshAfter = (bool)refreshFld.GetValue(null);
                            Assert(refreshAfter == isVita, "EnterRoom requests flicker refresh exclusively on Vita");
                            return 0;
                        }}
                    }}
                    """,
                    encoding="utf-8",
                )
                r_vb = subprocess.run(
                    [
                        str(csc), "-nologo", "-langversion:5", f"-out:Verify_{mode}.exe",
                        "-r:FmodCompat.dll", "-r:Assembly-CSharp.dll", f"Verify_{mode}.cs",
                    ],
                    cwd=tmp, text=True, capture_output=True,
                )
                self.assertEqual(r_vb.returncode, 0, r_vb.stdout + r_vb.stderr)
                cmd_v = [str(tmp / f"Verify_{mode}.exe")]
                r_v = subprocess.run(
                    cmd_v if os.name == "nt" else ["mono", *cmd_v],
                    cwd=tmp, text=True, capture_output=True,
                )
                self.assertEqual(r_v.returncode, 0, r_v.stdout + r_v.stderr)

    def test_vita_lamp_flicker_throttling_visibility_and_cleanup(self):
        csc = _find_csc()
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and runtime")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "CheckLampFlicker.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                using System.Reflection;
                using Signalis;
                using UnityEngine;
                using UnityEngine.SceneManagement;

                namespace Radical {
                    public static class Runtime { public static string Target() { return "vita"; } }
                }

                public class LightFlicker : MonoBehaviour, IVitaLightFlicker {
                    public Light lamp;
                    public bool complex;
                    public float flickerHertz = 50f;
                    public float HertzIntensity = 0.5f;
                    public AnimationCurve chanceCurve;
                    public float chanceTime = 1f;
                    public Vector2 intensityRange;
                    public float modifier = 1f;

                    public void FillVitaFlickerConfig(VitaFlickerConfig dst) {
                        if (dst == null) return;
                        dst.Lamp = lamp;
                        dst.Complex = complex;
                        dst.Hertz = flickerHertz;
                        dst.HertzIntensity = HertzIntensity;
                        dst.ChanceCurve = chanceCurve;
                        dst.ChanceTime = chanceTime;
                        dst.IntensityRange = intensityRange;
                        dst.Modifier = modifier;
                    }
                }

                class CheckLampFlicker {
                    static void Assert(bool cond, string msg) {
                        if (!cond) throw new Exception("FAIL: " + msg);
                    }

                    static GameObject MakeGo(string name, int sceneHandle, Vector3 pos, bool active) {
                        var go = new GameObject(name);
                        go.scene = new Scene { handle = sceneHandle, name = "Scene_" + sceneHandle };
                        go.transform.position = pos;
                        go.activeSelf = active;
                        go.activeInHierarchy = active;
                        return go;
                    }

                    static LightFlicker AddSimpleLamp(
                        List<UnityEngine.Object> objs, string name, int sceneHandle, Vector3 pos,
                        bool active, LightType ltype, LightShadows shadows, float range,
                        float intensity, float hertz, float dim, float modifier, bool lfEnabled) {
                        var go = MakeGo(name, sceneHandle, pos, active);
                        var light = go.AddComponent<Light>();
                        light.type = ltype;
                        light.shadows = shadows;
                        light.range = range;
                        light.intensity = intensity;
                        var lf = go.AddComponent<LightFlicker>();
                        lf.enabled = lfEnabled;
                        lf.lamp = light;
                        lf.complex = false;
                        lf.flickerHertz = hertz;
                        lf.HertzIntensity = dim;
                        lf.modifier = modifier;
                        objs.Add(light);
                        objs.Add(lf);
                        return lf;
                    }

                    static void StepFrame(float dt, bool covered, Camera cam) {
                        Time.frameCount++;
                        Time.deltaTime = dt;
                        VitaRuntime.TickLampFlickerForTest(covered, cam);
                    }

                    static int Main() {
                        bool photosensitive = false;
                        VitaRuntime.PhotosensitiveModeProvider = delegate { return photosensitive; };
                        VitaRuntime.EnsureInitialized();
                        Time.timeScale = 1f;
                        Time.frameCount = 10;

                        // Setup orthographic world camera centered at (0, 0, -10), halfH=10, aspect=1.777 (width ~35.5).
                        var camGo = MakeGo("Main Camera", 1, new Vector3(0f, 0f, -10f), true);
                        var cam = camGo.AddComponent<Camera>();
                        cam.orthographic = true;
                        cam.orthographicSize = 10f;
                        cam.aspect = 16f / 9f;
                        Camera.mainCamera = cam;

                        // --- 1. Registration filtering & shadow interaction ---
                        var objs = new List<UnityEngine.Object>();
                        // Point light with Hard shadows -> Phase 4 clears shadow, Phase flicker registers it!
                        var lPoint = AddSimpleLamp(objs, "PointLamp", 1, new Vector3(0f, 0f, 0f), true,
                            LightType.Point, LightShadows.Hard, 12f, 4.0f, 50f, 0.25f, 1.0f, true);
                        // Short-range Spot with Soft shadows (range=20 <= 32) -> shadow cleared, registered!
                        var lShortSpot = AddSimpleLamp(objs, "ShortSpot", 1, new Vector3(2f, 1f, 0f), true,
                            LightType.Spot, LightShadows.Soft, 20f, 3.0f, 2f, 0.0f, 1.0f, true);
                        // Long-range Spot with Hard shadows (range=67 > 32) -> keeps shadow AND registers
                        // because Spot intensity modulation has zero shadow-map overhead on Vita (Surface Access booth)!
                        var lLongSpot = AddSimpleLamp(objs, "LongSpot", 1, new Vector3(1f, 0f, 0f), true,
                            LightType.Spot, LightShadows.Hard, 67f, 3.5f, 2f, 0.0f, 1.0f, true);
                        // Authored disabled LightFlicker -> NOT registered!
                        var lDisabled = AddSimpleLamp(objs, "DisabledLf", 1, new Vector3(0f, 2f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 2.5f, 4f, 0.5f, 1.0f, false);
                        // Unlit SignalFlare (modifier=0, intensity=0) -> NOT registered!
                        var lFlare = AddSimpleLamp(objs, "FlareLight", 1, new Vector3(0f, -2f, 0f), true,
                            LightType.Point, LightShadows.None, 22f, 0f, 50f, 0.5f, 0f, true);
                        // Duplicate LightFlicker targeting the same Light as lPoint -> NOT double-registered!
                        var dupLf = lPoint.gameObject.AddComponent<LightFlicker>();
                        dupLf.lamp = lPoint.lamp;
                        dupLf.complex = false;
                        dupLf.flickerHertz = 3f;
                        dupLf.HertzIntensity = 0.5f;
                        dupLf.modifier = 1f;
                        objs.Add(dupLf);
                        // Complex curve lamp in an initially INACTIVE room chunk (Room B).
                        var roomBGo = MakeGo("RoomB_Complex", 1, new Vector3(1f, 1f, 0f), false);
                        var roomBLight = roomBGo.AddComponent<Light>();
                        roomBLight.type = LightType.Point;
                        roomBLight.shadows = LightShadows.None;
                        roomBLight.range = 15f;
                        roomBLight.intensity = 5.0f;
                        float curveProb = 1.0f;
                        var roomBLf = roomBGo.AddComponent<LightFlicker>();
                        roomBLf.lamp = roomBLight;
                        roomBLf.complex = true;
                        roomBLf.chanceTime = 2.0f;
                        roomBLf.chanceCurve = new AnimationCurve { evaluator = delegate(float t) { return curveProb; } };
                        roomBLf.intensityRange = new Vector2(1.0f, 3.0f);
                        roomBLf.modifier = 1.0f;
                        objs.Add(roomBLight);
                        objs.Add(roomBLf);

                        Resources.sceneObjects = objs.ToArray();
                        Resources.cameras = new[] { cam };
                        SceneManager.RaiseLoaded(new Scene { handle = 1, name = "PEN_Wreck" }, LoadSceneMode.Single);

                        Assert(!lPoint.enabled && !lShortSpot.enabled && !lLongSpot.enabled && !lFlare.enabled && !roomBLf.enabled,
                               "all authored-enabled LightFlicker behaviours disabled on Vita");
                        Assert(!lDisabled.enabled, "authored-disabled LightFlicker remains disabled");
                        Assert(lPoint.lamp.shadows == LightShadows.None && lShortSpot.lamp.shadows == LightShadows.None,
                               "Point and short Spot shadows cleared by shadows phase");
                        Assert(lLongSpot.lamp.shadows == LightShadows.Hard, "Long Spot shadows preserved");
                        Assert(VitaRuntime.FlickerSceneLampCount == 4,
                               "expected 4 eligible lamps (PointLamp, ShortSpot, LongSpot, RoomB_Complex), got " + VitaRuntime.FlickerSceneLampCount);

                        // --- 2. Throttling (12 Hz), pause/cover freeze, and dt spike clamping ---
                        // 4 frames at 60 FPS (4/60 = 0.0667s < 1/12 = 0.0833s) -> 0 ticks, 0 writes!
                        for (int i = 0; i < 4; i++) StepFrame(1f / 60f, false, cam);
                        Assert(VitaRuntime.FlickerTickCount == 0 && VitaRuntime.FlickerWriteCount == 0,
                               "no flicker tick before 1/12s elapsed");

                        // World covered (Inventory/Pause) or timeScale=0 -> still 0 ticks!
                        StepFrame(0.2f, true, cam);
                        Time.timeScale = 0f;
                        StepFrame(0.2f, false, cam);
                        Time.timeScale = 1f;
                        Assert(VitaRuntime.FlickerTickCount == 0 && VitaRuntime.FlickerWriteCount == 0,
                               "worldCovered and timeScale=0 freeze flicker updates");

                        // 5th 60 FPS frame crosses 1/12s -> 1 tick! 3 active lamps (Room B is inactive!).
                        StepFrame(1f / 60f, false, cam);
                        Assert(VitaRuntime.FlickerTickCount == 1, "5th 60 FPS frame fires exactly 1 tick");
                        Assert(VitaRuntime.FlickerActiveLampCount == 3,
                               "3 active visible lamps (Room B inactive), got " + VitaRuntime.FlickerActiveLampCount);
                        Assert(roomBLight.intensity == 5.0f, "inactive Room B lamp untouched");

                        // dt spike clamping: single 0.5s hitch followed by 1/60s frames should NOT burst 6 ticks in a row.
                        int ticksBeforeSpike = VitaRuntime.FlickerTickCount;
                        StepFrame(0.5f, false, cam); // 1 tick; remaining wait clamped to 1/12s
                        StepFrame(1f / 60f, false, cam); // drains clamped 1/12s -> 1 tick
                        StepFrame(1f / 60f, false, cam); // wait is now 1/60 < 1/12 -> 0 ticks!
                        Assert(VitaRuntime.FlickerTickCount == ticksBeforeSpike + 2,
                               "dt spike clamped cleanly without 6-frame burst, delta=" + (VitaRuntime.FlickerTickCount - ticksBeforeSpike));

                        // Run 1 full second (12 ticks) and verify 50 Hz lamp is capped to <= 6 transitions/sec
                        // and oscillates cleanly between 4.0 and 1.0 (4.0 * 0.25).
                        int pointChanges = 0;
                        float prevPointInt = lPoint.lamp.intensity;
                        bool sawHigh = prevPointInt == 4.0f;
                        bool sawLow = prevPointInt == 1.0f;
                        for (int t = 0; t < 12; t++) {
                            StepFrame(1f / 12f, false, cam);
                            float cur = lPoint.lamp.intensity;
                            Assert(Math.Abs(cur - 4.0f) < 0.001f || Math.Abs(cur - 1.0f) < 0.001f,
                                   "simple lamp intensity in {4.0, 1.0}, got " + cur);
                            if (Math.Abs(cur - prevPointInt) > 0.001f) {
                                pointChanges++;
                                prevPointInt = cur;
                            }
                            if (Math.Abs(cur - 4.0f) < 0.001f) sawHigh = true;
                            if (Math.Abs(cur - 1.0f) < 0.001f) sawLow = true;
                        }
                        Assert(sawHigh && sawLow && pointChanges >= 4 && pointChanges <= 7,
                               "50 Hz lamp capped to ~6 Hz toggle rate, changes=" + pointChanges);

                        // --- 3. Room transition + Complex curve mode ---
                        // Force lPoint into its dimmed state (1.0) so we prove room deactivation restores OriginalIntensity (4.0)!
                        for (int k = 0; k < 6 && Math.Abs(lPoint.lamp.intensity - 1.0f) > 0.001f; k++)
                            StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(lPoint.lamp.intensity - 1.0f) < 0.001f, "lPoint dimmed before room leave");

                        // Leave Room A (deactivate) and enter Room B (activate) + notify OnRoomEntered().
                        lPoint.gameObject.activeInHierarchy = false;
                        lShortSpot.gameObject.activeInHierarchy = false;
                        lLongSpot.gameObject.activeInHierarchy = false;
                        roomBGo.activeInHierarchy = true;
                        VitaRuntime.OnRoomEntered();
                        StepFrame(1f / 12f, false, cam);

                        Assert(Math.Abs(lPoint.lamp.intensity - 4.0f) < 0.001f,
                               "deactivated Room A lamp restored to original intensity 4.0, got " + lPoint.lamp.intensity);
                        Assert(Math.Abs(lShortSpot.lamp.intensity - 3.0f) < 0.001f,
                               "deactivated Room A short spot restored to 3.0");
                        Assert(Math.Abs(lLongSpot.lamp.intensity - 3.5f) < 0.001f,
                               "deactivated Room A shadowed spot restored to 3.5");
                        Assert(VitaRuntime.FlickerActiveLampCount == 1,
                               "Room B complex lamp active, got " + VitaRuntime.FlickerActiveLampCount);
                        Assert(roomBLight.intensity >= 1.0f && roomBLight.intensity <= 3.0f,
                               "complex lamp sampled intensityRange [1,3], got " + roomBLight.intensity);

                        // Curve drops to 0 chance -> complex lamp restores to original (5.0).
                        curveProb = 0.0f;
                        StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(roomBLight.intensity - 5.0f) < 0.001f,
                               "complex lamp returns to original intensity when curve=0, got " + roomBLight.intensity);

                        // --- 4. Live Photosensitive Mode toggle ---
                        curveProb = 1.0f;
                        StepFrame(1f / 12f, false, cam);
                        Assert(roomBLight.intensity <= 3.0f, "complex lamp dimmed before photosensitive toggle");
                        photosensitive = true;
                        StepFrame(1f / 60f, false, cam); // immediate restore even on non-12Hz frame!
                        Assert(Math.Abs(roomBLight.intensity - 5.0f) < 0.001f,
                               "photosensitive=true immediately restores original intensity");
                        Assert(VitaRuntime.FlickerActiveLampCount == 0, "photosensitive=true releases all active slots");
                        int writesDuringPhoto = VitaRuntime.FlickerWriteCount;
                        for (int t = 0; t < 6; t++) StepFrame(1f / 12f, false, cam);
                        Assert(VitaRuntime.FlickerWriteCount == writesDuringPhoto, "zero writes while photosensitive=true");
                        photosensitive = false;
                        StepFrame(1f / 12f, false, cam);
                        Assert(VitaRuntime.FlickerActiveLampCount == 1, "flicker resumes cleanly when photosensitive=false");

                        // --- 5. External/scripted ownership yield ---
                        roomBLight.intensity = 7.77f;
                        StepFrame(1f / 12f, false, cam);
                        for (int t = 0; t < 6; t++) StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(roomBLight.intensity - 7.77f) < 0.001f,
                               "external intensity write takes ownership and is never overwritten");
                        Assert(VitaRuntime.FlickerSceneLampCount == 3,
                               "abandoned lamp pruned cleanly from scene catalog, got " + VitaRuntime.FlickerSceneLampCount);

                        // --- 6. Visibility gating (frustum/range + 6-lamp budget + perspective behind-camera) ---
                        var visObjs = new List<UnityEngine.Object>();
                        var visibleLamps = new List<LightFlicker>();
                        // 8 visible lamps at increasing distances from camera center (0,0)
                        for (int i = 0; i < 8; i++) {
                            var lf = AddSimpleLamp(visObjs, "Vis_" + i, 2, new Vector3(i * 1.5f, 0f, 0f), true,
                                LightType.Point, LightShadows.None, 8f, 2.0f, 6f, 0.2f, 1.0f, true);
                            visibleLamps.Add(lf);
                        }
                        // 2 far offscreen lamps (x = 80 -> vp.x >> 1 + margin)
                        var offA = AddSimpleLamp(visObjs, "OffA", 2, new Vector3(80f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 8f, 2.0f, 6f, 0.2f, 1.0f, true);
                        var offB = AddSimpleLamp(visObjs, "OffB", 2, new Vector3(-80f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 8f, 2.0f, 6f, 0.2f, 1.0f, true);
                        Resources.sceneObjects = visObjs.ToArray();
                        SceneManager.RaiseLoaded(new Scene { handle = 2, name = "MED_Medical" }, LoadSceneMode.Single);

                        Assert(VitaRuntime.FlickerSceneLampCount == 10, "10 lamps registered in scene 2");
                        for (int t = 0; t < 4; t++) StepFrame(1f / 12f, false, cam);
                        Assert(VitaRuntime.FlickerActiveLampCount == 6,
                               "concurrent active lamps capped at 6, got " + VitaRuntime.FlickerActiveLampCount);
                        Assert(offA.lamp.intensity == 2.0f && offB.lamp.intensity == 2.0f,
                               "offscreen lamps never modified");

                        // Pan camera to x=80 so all 8 old lamps go offscreen and OffA comes into view!
                        cam.transform.position = new Vector3(80f, 0f, -10f);
                        for (int t = 0; t < 5; t++) StepFrame(1f / 12f, false, cam);
                        Assert(VitaRuntime.FlickerActiveLampCount == 1,
                               "after pan to OffA, only 1 visible lamp active, got " + VitaRuntime.FlickerActiveLampCount);
                        for (int i = 0; i < 8; i++) {
                            Assert(Math.Abs(visibleLamps[i].lamp.intensity - 2.0f) < 0.001f,
                                   "offscreen lamp " + i + " restored to original 2.0");
                        }
                        // Confirm OffA actually flickers now that it's visible.
                        bool offAFlickered = false;
                        for (int t = 0; t < 6; t++) {
                            StepFrame(1f / 12f, false, cam);
                            if (Math.Abs(offA.lamp.intensity - 2.0f) > 0.01f) offAFlickered = true;
                        }
                        Assert(offAFlickered, "OffA flickers once panned into view");

                        // Perspective camera behind-camera singularity check:
                        // lamps with x < 50 are far behind camera (vp.z = -50 < -range), only OffA (x=80) is in front.
                        cam.orthographic = false;
                        cam.transform.position = new Vector3(80f, 0f, 0f);
                        cam.worldToViewportOverride = delegate(Vector3 p) {
                            if (p.x < 50f) return new Vector3(0.5f, 0.5f, -50f); // far behind camera (> range)
                            return new Vector3(0.5f, 0.5f, 5f); // in front
                        };
                        VitaRuntime.OnRoomEntered();
                        StepFrame(1f / 12f, false, cam);
                        Assert(VitaRuntime.FlickerActiveLampCount == 1,
                               "perspective behind-camera lamps rejected, front lamp kept, got " + VitaRuntime.FlickerActiveLampCount);
                        // Lamp slightly behind perspective camera plane but within illumination range (dist=2 <= range=8).
                        cam.transform.position = new Vector3(80f, 0f, 2f);
                        cam.worldToViewportOverride = delegate(Vector3 p) {
                            if (p.x < 50f) return new Vector3(0.5f, 0.5f, -50f);
                            return new Vector3(-9f, -9f, -2f); // flipped viewport coords, but within range=8
                        };
                        VitaRuntime.OnRoomEntered();
                        StepFrame(1f / 12f, false, cam);
                        Assert(VitaRuntime.FlickerActiveLampCount == 1,
                               "perspective near-behind lamp within range stays active despite flipped viewport coords");
                        cam.worldToViewportOverride = null;
                        cam.orthographic = true;

                        // --- 7. Destroyed Unity objects + Additive & Single scene unload + Monitor OnDisable ---
                        // Destroy OffA's Light while active -> must not throw and must prune cleanly!
                        offA.lamp.destroyed = true;
                        StepFrame(1f / 12f, false, cam);
                        StepFrame(1f / 12f, false, cam); // triggers refresh & prune
                        Assert(VitaRuntime.FlickerActiveLampCount == 0, "destroyed lamp removed from active slots");
                        Assert(VitaRuntime.FlickerSceneLampCount == 9, "destroyed lamp pruned from scene catalog");

                        // Additive scene 3 loads alongside scene 2.
                        cam.transform.position = new Vector3(0f, 0f, -10f);
                        var addObjs = new List<UnityEngine.Object>();
                        var addLamp = AddSimpleLamp(addObjs, "AddLamp", 3, new Vector3(0f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 6.0f, 6f, 0.1f, 1.0f, true);
                        Resources.sceneObjects = addObjs.ToArray();
                        SceneManager.RaiseLoaded(new Scene { handle = 3, name = "AdditiveRoom" }, LoadSceneMode.Additive);
                        Assert(VitaRuntime.FlickerSceneLampCount == 10, "additive scene appends to scene catalog");
                        // Step until addLamp dims, then unload ONLY scene 3!
                        for (int k = 0; k < 8 && Math.Abs(addLamp.lamp.intensity - 0.6f) > 0.01f; k++)
                            StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(addLamp.lamp.intensity - 0.6f) < 0.01f, "additive lamp dimmed before unload");
                        SceneManager.RaiseUnloaded(new Scene { handle = 3, name = "AdditiveRoom" });
                        Assert(Math.Abs(addLamp.lamp.intensity - 6.0f) < 0.001f, "additive scene unload restores lamp intensity");
                        Assert(VitaRuntime.FlickerSceneLampCount == 9, "additive scene unload removes only scene 3 lamps");

                        // Unload scene 2 completely -> zero lingering references.
                        SceneManager.RaiseUnloaded(new Scene { handle = 2, name = "MED_Medical" });
                        Assert(VitaRuntime.FlickerSceneLampCount == 0 && VitaRuntime.FlickerActiveLampCount == 0,
                               "scene unload clears all scene 2 lamps cleanly");

                        // Monitor OnDisable restores and clears active lamps.
                        // First verify review regressions:
                        // (a) Destroyed source & shadow-enable restore dimmed surviving light (1.0 -> 4.0) before abandoning.
                        // (b) External intensity write before photosensitive toggle OR offscreen/onscreen refresh permanently abandons lamp.
                        // (c) Perspective camera-inside-light stays visible just in front of camera (z = 0.05, range = 8, dist ~ 1).
                        var regObjs = new List<UnityEngine.Object>();
                        var srcKill = AddSimpleLamp(regObjs, "SrcKill", 6, new Vector3(0f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        var shadOn = AddSimpleLamp(regObjs, "ShadOn", 6, new Vector3(0.1f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        var extPhoto = AddSimpleLamp(regObjs, "ExtPhoto", 6, new Vector3(0.2f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        var extOff = AddSimpleLamp(regObjs, "ExtOff", 6, new Vector3(0.3f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        var extWhilePhoto = AddSimpleLamp(regObjs, "ExtWhilePhoto", 6, new Vector3(0.4f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        var extWhileOff = AddSimpleLamp(regObjs, "ExtWhileOff", 6, new Vector3(0.5f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        Resources.sceneObjects = regObjs.ToArray();
                        SceneManager.RaiseLoaded(new Scene { handle = 6, name = "REG_Test" }, LoadSceneMode.Single);
                        for (int k = 0; k < 12 && (
                            Math.Abs(srcKill.lamp.intensity - 1.0f) > 0.01f ||
                            Math.Abs(shadOn.lamp.intensity - 1.0f) > 0.01f ||
                            Math.Abs(extPhoto.lamp.intensity - 1.0f) > 0.01f ||
                            Math.Abs(extOff.lamp.intensity - 1.0f) > 0.01f ||
                            Math.Abs(extWhilePhoto.lamp.intensity - 1.0f) > 0.01f ||
                            Math.Abs(extWhileOff.lamp.intensity - 1.0f) > 0.01f); k++)
                        {
                            StepFrame(1f / 12f, false, cam);
                        }
                        Assert(Math.Abs(srcKill.lamp.intensity - 1.0f) < 0.01f &&
                               Math.Abs(shadOn.lamp.intensity - 1.0f) < 0.01f &&
                               Math.Abs(extPhoto.lamp.intensity - 1.0f) < 0.01f &&
                               Math.Abs(extOff.lamp.intensity - 1.0f) < 0.01f &&
                               Math.Abs(extWhilePhoto.lamp.intensity - 1.0f) < 0.01f &&
                               Math.Abs(extWhileOff.lamp.intensity - 1.0f) < 0.01f, "regression lamps dimmed to 1.0");
                        // Destroy source of srcKill and enable shadows on shadOn -> next tick restores both to 4.0 and abandons.
                        srcKill.destroyed = true;
                        shadOn.lamp.shadows = LightShadows.Hard;
                        StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(srcKill.lamp.intensity - 4.0f) < 0.001f, "destroyed source restores surviving light to 4.0");
                        Assert(Math.Abs(shadOn.lamp.intensity - 4.0f) < 0.001f, "shadow change restores owned intensity to 4.0");
                        // External write on extPhoto BEFORE photosensitive toggle, and on extWhilePhoto AFTER release while photosensitive -> neither reacquired or overwritten on any tick.
                        extPhoto.lamp.intensity = 7.77f;
                        photosensitive = true;
                        StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(extPhoto.lamp.intensity - 7.77f) < 0.001f, "photosensitive release preserves external 7.77");
                        Assert(Math.Abs(extWhilePhoto.lamp.intensity - 4.0f) < 0.001f, "extWhilePhoto restored to 4.0 on release");
                        extWhilePhoto.lamp.intensity = 7.77f;
                        photosensitive = false;
                        for (int k = 0; k < 10; k++) {
                            StepFrame(1f / 12f, false, cam);
                            Assert(Math.Abs(extPhoto.lamp.intensity - 7.77f) < 0.001f, "photosensitive resume preserves extPhoto on tick " + k);
                            Assert(Math.Abs(extWhilePhoto.lamp.intensity - 7.77f) < 0.001f, "photosensitive resume preserves extWhilePhoto written while released on tick " + k);
                        }
                        // External write on extOff BEFORE offscreen release, and on extWhileOff AFTER offscreen release -> neither reacquired or overwritten on any tick.
                        for (int k = 0; k < 10 && (Math.Abs(extOff.lamp.intensity - 1.0f) > 0.01f || Math.Abs(extWhileOff.lamp.intensity - 1.0f) > 0.01f); k++)
                            StepFrame(1f / 12f, false, cam);
                        extOff.lamp.intensity = 7.77f;
                        extOff.gameObject.transform.position = new Vector3(500f, 500f, 0f);
                        extWhileOff.gameObject.transform.position = new Vector3(500f, 500f, 0f);
                        VitaRuntime.OnRoomEntered();
                        StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(extOff.lamp.intensity - 7.77f) < 0.001f, "offscreen release preserves external 7.77");
                        Assert(Math.Abs(extWhileOff.lamp.intensity - 4.0f) < 0.001f, "extWhileOff restored to 4.0 on offscreen release");
                        extWhileOff.lamp.intensity = 7.77f;
                        extOff.gameObject.transform.position = new Vector3(0.3f, 0f, 0f);
                        extWhileOff.gameObject.transform.position = new Vector3(0.5f, 0f, 0f);
                        VitaRuntime.OnRoomEntered();
                        for (int k = 0; k < 10; k++) {
                            StepFrame(1f / 12f, false, cam);
                            Assert(Math.Abs(extOff.lamp.intensity - 7.77f) < 0.001f, "onscreen return preserves extOff on tick " + k);
                            Assert(Math.Abs(extWhileOff.lamp.intensity - 7.77f) < 0.001f, "onscreen return preserves extWhileOff written while offscreen on tick " + k);
                        }

                        // Perspective camera-inside-light just in front of camera (z = 0.05, projected x/y far outside viewport).
                        var pCamGo = new GameObject("NearPerspCam");
                        pCamGo.transform.position = new Vector3(0f, 0f, 0f);
                        var pCam = pCamGo.AddComponent<Camera>();
                        pCam.orthographic = false;
                        pCam.worldToViewportOverride = delegate(Vector3 p) {
                            float z = p.z;
                            if (Math.Abs(z) < 1e-4f) return new Vector3(100f, 100f, z);
                            return new Vector3(0.5f + p.x / z, 0.5f + p.y / z, z);
                        };
                        var nearObjs = new List<UnityEngine.Object>();
                        var nearLamp = AddSimpleLamp(nearObjs, "NearFront", 7, new Vector3(1.0f, 0f, 0.05f), true,
                            LightType.Point, LightShadows.None, 8f, 4.0f, 6f, 0.25f, 1.0f, true);
                        Resources.sceneObjects = nearObjs.ToArray();
                        SceneManager.RaiseLoaded(new Scene { handle = 7, name = "NEAR_Test" }, LoadSceneMode.Single);
                        StepFrame(1f / 12f, false, pCam);
                        Assert(VitaRuntime.FlickerActiveLampCount == 1, "enclosing lamp at z=0.05 stays visible in perspective");
                        Assert(nearLamp != null, "nearLamp present");

                        // Monitor OnDisable restores and clears active lamps.
                        var monObjs = new List<UnityEngine.Object>();
                        var monLamp = AddSimpleLamp(monObjs, "MonLamp", 4, new Vector3(0f, 0f, 0f), true,
                            LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                        Resources.sceneObjects = monObjs.ToArray();
                        SceneManager.RaiseLoaded(new Scene { handle = 4, name = "ROT_Rotfront" }, LoadSceneMode.Single);
                        for (int k = 0; k < 8 && Math.Abs(monLamp.lamp.intensity - 1.0f) > 0.01f; k++)
                            StepFrame(1f / 12f, false, cam);
                        Assert(Math.Abs(monLamp.lamp.intensity - 1.0f) < 0.01f, "MonLamp dimmed before monitor OnDisable");
                        Type monType = typeof(VitaRuntime).GetNestedType("VitaCameraMonitor", BindingFlags.NonPublic);
                        object mon = Activator.CreateInstance(monType, true);
                        monType.GetMethod("OnDisable", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(mon, null);
                        Assert(Math.Abs(monLamp.lamp.intensity - 4.0f) < 0.001f, "monitor OnDisable restores dimmed lamp");
                        Assert(VitaRuntime.FlickerSceneLampCount == 0 && VitaRuntime.FlickerActiveLampCount == 0,
                               "monitor OnDisable clears all flicker state");

                        // RADICAL_GAME_VITA_LAMP_FLICKER=0 kill switch prevents registration.
                        string prevEnv = Environment.GetEnvironmentVariable("RADICAL_GAME_VITA_LAMP_FLICKER");
                        try {
                            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_LAMP_FLICKER", "0");
                            var offObjs = new List<UnityEngine.Object>();
                            AddSimpleLamp(offObjs, "DisabledByEnv", 5, new Vector3(0f, 0f, 0f), true,
                                LightType.Point, LightShadows.None, 10f, 4.0f, 6f, 0.25f, 1.0f, true);
                            Resources.sceneObjects = offObjs.ToArray();
                            SceneManager.RaiseLoaded(new Scene { handle = 5, name = "BOS_Adler" }, LoadSceneMode.Single);
                            Assert(VitaRuntime.FlickerSceneLampCount == 0, "kill switch skips lamp registration");
                        } finally {
                            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_LAMP_FLICKER", prevEnv);
                            VitaRuntime.PhotosensitiveModeProvider = null;
                            Camera.mainCamera = null;
                            VitaRuntime.ResetLampFlickerForTest();
                        }

                        Console.WriteLine("LAMP_FLICKER_RUNTIME_OK");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            build = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-out:CheckLampFlicker.exe", "UnityStubs.cs",
                    str(ROOT / "recovered/compat/VitaRuntime.cs"),
                    str(ROOT / "recovered/compat/VitaControls.cs"),
                    "CheckLampFlicker.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "CheckLampFlicker.exe")]
            run = subprocess.run(
                cmd if os.name == "nt" else ["mono", *cmd],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertIn("LAMP_FLICKER_RUNTIME_OK", run.stdout)


if __name__ == "__main__":
    unittest.main()
