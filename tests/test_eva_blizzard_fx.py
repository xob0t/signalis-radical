"""Unit tests for EVA Suit cutscene and opening blizzard / first-person Vita FX."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import UNITY_STUBS_CS, _find_cecil, _find_csc

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"


class EvaBlizzardFxTests(unittest.TestCase):
    def test_pack_and_source_invariants(self):
        pack = json.loads((ROOT / "recovered/game-pack.json").read_text(encoding="utf-8"))
        asm_names = [a["name"] for a in pack["assemblies"]]
        self.assertIn("UnityEngine.ParticleSystemModule", asm_names)
        self.assertLess(
            asm_names.index("UnityEngine.ParticleSystemModule"),
            asm_names.index("FmodCompat"),
            "UnityEngine.ParticleSystemModule must be restored before FmodCompat compiles",
        )
        ps_entry = next(a for a in pack["assemblies"] if a["name"] == "UnityEngine.ParticleSystemModule")
        self.assertEqual(ps_entry["passes"], ["UnityApiRestore"])

        restore = (ROOT / "recovered/passes/UnityApiRestore.cs").read_text(encoding="utf-8")
        for needle in (
            'if (asm == "UnityEngine.ParticleSystemModule")',
            "RestoreParticleSystemModule(",
            "m_ConstantMax",
            "m_ConstantMin",
            "m_CurveMultiplier",
            "m_Mode",
            '"constantMax"',
            '"constantMin"',
            '"constant"',
            '"curveMultiplier"',
            '"mode"',
            '"EmissionModule"',
            '"enabled"',
        ):
            self.assertIn(needle, restore)

        hooks = (ROOT / "recovered/passes/VitaOpt.cs").read_text(encoding="utf-8")
        for needle in (
            '"VolumetricFogAndMist.VolumetricFogPosT"',
            '"VolumetricFogAndMist.VolumetricFog"',
            "HookDirectScreenOverlayWriters(",
            "HookAirlockSnowEmit(",
            '"PEN_Airlock"',
            '"EventOnlyRoom"',
            '"TraversedDoor"',
            '"BookScreen"',
            '"PEN_HoleSnowblind"',
            '"SyncOverlayEnabled"',
            '"EmitAirlockSnow"',
        ):
            self.assertIn(needle, hooks)

        runtime = (ROOT / "recovered/compat/VitaRuntime.cs").read_text(encoding="utf-8")
        for needle in (
            "EstimateCurveUpperBound(",
            "ComputeAirlockEmitBudget(",
            "EmitAirlockSnow(",
            "ComputeVitaParticleCap(",
            "ComputeScaledEmissionRate(",
            "ShouldDisableEmptyCamera(",
            "TrySelectFpFogConfig(",
            "ComputeUnityFogParams(",
            "IsOpaqueUberSimpleMaterial(",
            "UpgradeOutdoorFpFogMaterials(",
            "ApplyFpFog(",
            "OnSceneChangedFpFog(",
            "RestoreFpFog(",
            "SyncFpFog(",
            "UBER - Metallic Setup/ Core - simple (no normalmap)",
            '"FOG_EXP2"',
            '"unity_FogParams"',
            '"unity_FogColor"',
        ):
            self.assertIn(needle, runtime)

    def test_blizzard_particles_fp_fog_and_fx_cam_runtime_csharp5(self):
        csc = _find_csc()
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and .NET/Mono runtime")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "CheckEvaBlizzardFx.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                using Signalis;
                using UnityEngine;
                using UnityEngine.SceneManagement;

                namespace Radical {
                    public static class Runtime {
                        public static string CurrentTarget = "vita";
                        public static string Target() { return CurrentTarget; }
                    }
                }
                namespace UnityStandardAssets.ImageEffects {
                    public class ScreenOverlay : MonoBehaviour {
                        public float intensity;
                    }
                }
                public class EventScreen3DCam : MonoBehaviour { }
                public class FogVolumeRenderer : MonoBehaviour { }
                namespace VolumetricFogAndMist {
                    public class VolumetricFog : MonoBehaviour { }
                }
                namespace Kino {
                    public class Fog : MonoBehaviour { }
                }

                static class Program {
                    static void Assert(bool cond, string msg) {
                        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
                    }
                    static bool Near(float a, float b, float eps) {
                        return Math.Abs(a - b) <= eps;
                    }

                    static int Main() {
                        // 1. Particle cap, MinMaxCurve modes, & burst-stall rate scaling math.
                        Assert(VitaRuntime.ComputeVitaParticleCap("Snow Far", 50000) == 1200, "Snow Far cap=1200");
                        Assert(VitaRuntime.ComputeVitaParticleCap("Snow Close", 50000) == 1200, "Snow Close cap=1200");
                        Assert(VitaRuntime.ComputeVitaParticleCap("Snow Particles", 5000) == 1200, "Airlock snow cap=1200");
                        Assert(VitaRuntime.ComputeVitaParticleCap("Rolling Fog Particles", 1000) == 500, "Rolling Fog cap=500");
                        Assert(VitaRuntime.ComputeVitaParticleCap("Rolling Fog Particles Close", 100) == 100, "Small fog untouched");
                        Assert(VitaRuntime.ComputeVitaParticleCap("HeavyDebris", 3000) == 250, "Generic heavy cap=250");

                        var cConst = new ParticleSystem.MinMaxCurve { mode = ParticleSystemCurveMode.Constant, constantMax = 4.0f };
                        var cTwoConst = new ParticleSystem.MinMaxCurve { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 2.0f, constantMax = 5.0f };
                        var cTwoConstSwapped = new ParticleSystem.MinMaxCurve { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 6.0f, constantMax = 3.0f };
                        var cCurve = new ParticleSystem.MinMaxCurve { mode = ParticleSystemCurveMode.Curve, constantMax = 1.0f, curveMultiplier = 7.5f };
                        var cTwoCurves = new ParticleSystem.MinMaxCurve { mode = ParticleSystemCurveMode.TwoCurves, constantMax = 2.0f, curveMultiplier = 9.0f };
                        Assert(Near(VitaRuntime.EstimateCurveUpperBound(cConst), 4.0f, 0.001f), "Constant upper bound");
                        Assert(Near(VitaRuntime.EstimateCurveUpperBound(cTwoConst), 5.0f, 0.001f), "TwoConstants upper bound");
                        Assert(Near(VitaRuntime.EstimateCurveUpperBound(cTwoConstSwapped), 6.0f, 0.001f), "TwoConstants max(min,max)");
                        Assert(Near(VitaRuntime.EstimateCurveUpperBound(cCurve), 7.5f, 0.001f), "Curve multiplier upper bound");
                        Assert(Near(VitaRuntime.EstimateCurveUpperBound(cTwoCurves), 9.0f, 0.001f), "TwoCurves multiplier upper bound");

                        float snowRate = VitaRuntime.ComputeScaledEmissionRate(1200, 15000f, 0.1f);
                        Assert(Near(snowRate, 11400f, 1f), "Snow Far scaled rate=11400, got " + snowRate);
                        Assert(snowRate * 0.1f <= 1200f, "Snow Far steady state fits in cap");

                        float fogRate = VitaRuntime.ComputeScaledEmissionRate(500, 250f, 4.0f);
                        Assert(Near(fogRate, 118.75f, 0.05f), "Rolling Fog scaled rate=118.75, got " + fogRate);
                        Assert(fogRate * 4.0f <= 500f, "Rolling Fog steady state fits in cap");

                        float untouchedRate = VitaRuntime.ComputeScaledEmissionRate(100, 25f, 4.0f);
                        Assert(Near(untouchedRate, 25f, 0.001f), "Rate already within cap stays unchanged");

                        // 2. PEN_Airlock Emit(count): sustained 30 FPS & 60 FPS budgeting, auto-rate subtraction,
                        //    proportional modulation, and exact PC passthrough!
                        var airlockPsGo = new GameObject("Snow Particles");
                        var airlockPs = airlockPsGo.AddComponent<ParticleSystem>();
                        airlockPs.stubMaxParticles = 1200;
                        airlockPs.stubStartLifetime = 1.0f;
                        airlockPs.stubEmissionEnabled = false;
                        airlockPs.stubRateOverTime = 0f;

                        // 60 FPS over 1.0s: 60 calls of Emit(400) -> sustained total strictly <= 1200 (1080), zero stall!
                        VitaRuntime.ResetAirlockSnowForTest();
                        Time.deltaTime = 1f / 60f;
                        int minFrame60 = 999999;
                        for (int f = 0; f < 60; f++) {
                            int before = airlockPs.totalEmitted;
                            VitaRuntime.EmitAirlockSnow(airlockPs, 400);
                            int step = airlockPs.totalEmitted - before;
                            if (step < minFrame60) minFrame60 = step;
                        }
                        Assert(airlockPs.totalEmitted > 900 && airlockPs.totalEmitted <= 1200,
                               "60 FPS 1s total must stay <= 1200 without stall, got " + airlockPs.totalEmitted);
                        Assert(minFrame60 >= 15, "60 FPS emits smoothly every frame, min=" + minFrame60);

                        // 30 FPS over 1.0s: 30 calls of Emit(400) -> sustained total strictly <= 1200 (1080), zero stall!
                        airlockPs.totalEmitted = 0;
                        airlockPs.emitCalls = 0;
                        VitaRuntime.ResetAirlockSnowForTest();
                        Time.deltaTime = 1f / 30f;
                        int minFrame30 = 999999;
                        for (int f = 0; f < 30; f++) {
                            int before = airlockPs.totalEmitted;
                            VitaRuntime.EmitAirlockSnow(airlockPs, 400);
                            int step = airlockPs.totalEmitted - before;
                            if (step < minFrame30) minFrame30 = step;
                        }
                        Assert(airlockPs.totalEmitted > 900 && airlockPs.totalEmitted <= 1200,
                               "30 FPS 1s total must stay <= 1200 without stall, got " + airlockPs.totalEmitted);
                        Assert(minFrame30 >= 30, "30 FPS emits smoothly every frame, min=" + minFrame30);

                        // Proportional modulation when requested count is smaller (100/400 = 0.25 -> ~270/s).
                        airlockPs.totalEmitted = 0;
                        VitaRuntime.ResetAirlockSnowForTest();
                        Time.deltaTime = 1f / 60f;
                        for (int f = 0; f < 60; f++) VitaRuntime.EmitAirlockSnow(airlockPs, 100);
                        Assert(airlockPs.totalEmitted >= 250 && airlockPs.totalEmitted <= 290,
                               "Proportional modulation for count=100 -> ~270/s, got " + airlockPs.totalEmitted);

                        // Non-zero automatic emission subtracts from manual budget so combined stays <= 1200/s.
                        airlockPs.totalEmitted = 0;
                        airlockPs.stubEmissionEnabled = true;
                        airlockPs.stubRateOverTime = 600f;
                        VitaRuntime.ResetAirlockSnowForTest();
                        for (int f = 0; f < 60; f++) VitaRuntime.EmitAirlockSnow(airlockPs, 400);
                        Assert(airlockPs.totalEmitted + 600 <= 1200 && airlockPs.totalEmitted >= 450,
                               "Combined manual+auto emission stays <= 1200, manual=" + airlockPs.totalEmitted);

                        // Exact PC passthrough (IsVita() == false) forwards count verbatim without filtering!
                        // Note: VitaRuntime caches IsVita(), so verify ComputeAirlockEmitBudget edge cases here
                        // and verify exact PC passthrough in a separate process below.
                        float acc = 0f;
                        Assert(VitaRuntime.ComputeAirlockEmitBudget(0, 1f / 60f, 1200, 1f, 0f, ref acc) == 0, "Zero count -> 0");
                        Assert(VitaRuntime.ComputeAirlockEmitBudget(400, 0.5f, 1200, 1f, 0f, ref acc) <= 180, "Spike dt clamped");

                        // 3. Empty camera preservation when ScreenOverlay is attached (FX Cam).
                        Assert(!VitaRuntime.ShouldDisableEmptyCamera(0, true, true), "FX Cam with ScreenOverlay preserved");
                        Assert(VitaRuntime.ShouldDisableEmptyCamera(0, true, false), "Empty camera without overlay disabled");
                        Assert(!VitaRuntime.ShouldDisableEmptyCamera(1, true, false), "Non-empty camera preserved");

                        // 4. FP fog selection rules & strict opaque UBER material filter.
                        Color fc;
                        float fd;
                        Assert(VitaRuntime.TrySelectFpFogConfig("PEN_Hole", "END_Gate", false,
                               new Color(0.592f, 0.698f, 0.816f, 0f), out fc, out fd), "END_Gate selects FP fog");
                        Assert(Near(fc.r, 0.82f, 0.001f) && Near(fc.g, 0.88f, 0.001f) && Near(fc.b, 0.93f, 0.001f) && Near(fc.a, 1f, 0.001f),
                               "END_Gate fog color matches luminous blizzard whiteout haze");
                        Assert(Near(fd, 0.035f, 0.0001f), "END_Gate fog density=0.035 for near-zero visibility");

                        Assert(VitaRuntime.TrySelectFpFogConfig("EXC_Gestade", "EXC_Gestade", false,
                               new Color(0f, 0f, 0f, 0f), out fc, out fd), "EXC_Gestade selects FP fog");
                        Assert(Near(fc.r, 0.194f, 0.002f) && Near(fd, 0.0075f, 0.0001f), "EXC_Gestade fallback color/density");

                        Assert(!VitaRuntime.TrySelectFpFogConfig("PEN_Wreck", "PEN_Airlock", false,
                               new Color(0f, 0f, 0f, 0f), out fc, out fd), "Indoor dark PEN_Airlock excluded");
                        Assert(!VitaRuntime.TrySelectFpFogConfig("RES_School", "ROT_School", false,
                               new Color(0f, 0f, 0f, 0f), out fc, out fd), "Dark ROT_School excluded");
                        Assert(!VitaRuntime.TrySelectFpFogConfig("PEN_Hole", "END_Gate", true,
                               new Color(0.592f, 0.698f, 0.816f, 0f), out fc, out fd), "Ortho camera excluded");

                        var uberShader = new Shader { name = "UBER - Metallic Setup/ Core - simple (no normalmap)" };
                        var uberOpaque = new Material(uberShader) { name = "Snowground", renderQueue = 2000 };
                        uberOpaque.SetFloat("_Mode", 0f);
                        var uberCutout = new Material(uberShader) { name = "SnowCutout", renderQueue = 2450, alphaTest = true };
                        var uberTrans = new Material(uberShader) { name = "SnowTrans", renderQueue = 3000, alphaBlend = true };
                        var uberModeFade = new Material(uberShader) { name = "SnowFade", renderQueue = 2000 };
                        uberModeFade.SetFloat("_Mode", 2f);
                        Assert(VitaRuntime.IsOpaqueUberSimpleMaterial(uberOpaque), "Opaque UBER Snowground eligible");
                        Assert(!VitaRuntime.IsOpaqueUberSimpleMaterial(uberCutout), "Cutout UBER rejected");
                        Assert(!VitaRuntime.IsOpaqueUberSimpleMaterial(uberTrans), "Transparent UBER rejected");
                        Assert(!VitaRuntime.IsOpaqueUberSimpleMaterial(uberModeFade), "Non-opaque _Mode UBER rejected");

                        Vector4 fp = VitaRuntime.ComputeUnityFogParams(0.011f);
                        Assert(Near(fp.x, 0.011f / 0.8325546f, 0.0001f) && Near(fp.y, 0.011f / 0.6931472f, 0.0001f),
                               "ComputeUnityFogParams matches Unity EXP2/EXP encoding");

                        // 5. End-to-end OptimizeScenePostFx:
                        //    - END_Gate active FogVolumeRenderer -> eligible, Snowground upgraded, cutout UBER untouched
                        //    - ROT_School with ONLY disabled FogVolumeRenderer (en=0) -> NOT eligible
                        //    - Rolling Fog TwoConstants/Curve particle cap + rate scaling
                        //    - Idempotency on second OptimizeScenePostFx call
                        //    - Active FP fog -> authored-fog scene transition preserves incoming RenderSettings!
                        var scene9 = new Scene { handle = 9, name = "PEN_Hole" };
                        SceneManager.current = scene9;
                        var objs = new List<UnityEngine.Object>();
                        var cams = new List<Camera>();

                        var eventsGo = new GameObject("Events") { scene = scene9 };
                        var endGateGo = new GameObject("END_Gate") { scene = scene9 };
                        endGateGo.transform.SetParent(eventsGo.transform, false);

                        var snowGroundGo = new GameObject("SnowGround") { scene = scene9 };
                        snowGroundGo.transform.SetParent(endGateGo.transform, false);
                        var snowMr = snowGroundGo.AddComponent<MeshRenderer>();
                        var snowMat = new Material(uberShader) { name = "Snowground", renderQueue = 2000 };
                        snowMat.SetFloat("_Mode", 0f);
                        var cutoutMat = new Material(uberShader) { name = "FenceCutout", renderQueue = 2450, alphaTest = true };
                        snowMr.sharedMaterials = new Material[] { snowMat, cutoutMat };

                        var fpCamGo = new GameObject("Camera") { scene = scene9, activeSelf = true, activeInHierarchy = true };
                        var pivot = new GameObject("CameraPivot") { scene = scene9 };
                        pivot.transform.SetParent(endGateGo.transform, false);
                        fpCamGo.transform.SetParent(pivot.transform, false);
                        var gate = new GameObject("GatePosition") { scene = scene9 };
                        gate.transform.SetParent(endGateGo.transform, false);
                        gate.transform.position = new Vector3(55f, 0f, 0f);
                        var gateOverlay = fpCamGo.AddComponent<UnityStandardAssets.ImageEffects.ScreenOverlay>();
                        var noise = new Texture();
                        Resources.assets["textures/noise1"] = noise;
                        var fpCam = fpCamGo.AddComponent<Camera>();
                        fpCam.orthographic = false;
                        fpCam.cullingMask = -1;
                        fpCam.backgroundColor = new Color(0.592f, 0.698f, 0.816f, 0f);
                        var fpScript = fpCamGo.AddComponent<EventScreen3DCam>();
                        var fpFogVol = fpCamGo.AddComponent<FogVolumeRenderer>();
                        fpFogVol.enabled = true;
                        var fpVolFog = fpCamGo.AddComponent<VolumetricFogAndMist.VolumetricFog>();
                        fpVolFog.enabled = false;
                        cams.Add(fpCam);
                        objs.Add(fpScript);
                        objs.Add(fpFogVol);
                        objs.Add(fpVolFog);

                        // Disabled-only FogVolumeRenderer camera (mirrors level13 ROT_School) must NOT qualify!
                        var schoolGo = new GameObject("ROT_School") { scene = scene9 };
                        schoolGo.transform.SetParent(eventsGo.transform, false);
                        var schoolCamGo = new GameObject("EventCamera") { scene = scene9, activeSelf = true, activeInHierarchy = true };
                        schoolCamGo.transform.SetParent(schoolGo.transform, false);
                        var schoolCam = schoolCamGo.AddComponent<Camera>();
                        schoolCam.orthographic = false;
                        schoolCam.backgroundColor = new Color(0.4f, 0.45f, 0.5f, 0f);
                        var schoolScript = schoolCamGo.AddComponent<EventScreen3DCam>();
                        var schoolFogVol = schoolCamGo.AddComponent<FogVolumeRenderer>();
                        schoolFogVol.enabled = false; // authored-disabled!
                        cams.Add(schoolCam);
                        objs.Add(schoolScript);
                        objs.Add(schoolFogVol);

                        var fxCamGo = new GameObject("FX Cam") { scene = scene9, activeSelf = true, activeInHierarchy = true };
                        var fxCam = fxCamGo.AddComponent<Camera>();
                        fxCam.cullingMask = 0;
                        fxCam.enabled = true;
                        var fxOverlay = fxCamGo.AddComponent<UnityStandardAssets.ImageEffects.ScreenOverlay>();
                        fxOverlay.intensity = 0.5f;
                        cams.Add(fxCam);
                        objs.Add(fxOverlay);

                        var emptyCamGo = new GameObject("DummyEmptyCam") { scene = scene9, activeSelf = true, activeInHierarchy = true };
                        var emptyCam = emptyCamGo.AddComponent<Camera>();
                        emptyCam.cullingMask = 0;
                        emptyCam.enabled = true;
                        cams.Add(emptyCam);

                        var rollingFogGo = new GameObject("Rolling Fog Particles") { scene = scene9 };
                        rollingFogGo.transform.SetParent(endGateGo.transform, false);
                        var rollingPs = rollingFogGo.AddComponent<ParticleSystem>();
                        rollingPs.stubMaxParticles = 1000;
                        rollingPs.stubRateOverTimeMode = ParticleSystemCurveMode.Curve;
                        rollingPs.stubRateOverTime = 200f;
                        rollingPs.stubRateOverTimeCurveMul = 250f;
                        rollingPs.stubStartLifetimeMode = ParticleSystemCurveMode.TwoConstants;
                        rollingPs.stubStartLifetimeMin = 2.0f;
                        rollingPs.stubStartLifetime = 4.0f;
                        objs.Add(rollingPs);

                        var snowCloseGo = new GameObject("Snow Close") { scene = scene9 };
                        var snowClosePs = snowCloseGo.AddComponent<ParticleSystem>();
                        snowClosePs.stubMaxParticles = 50000;
                        snowClosePs.stubRateOverTime = 15000f;
                        snowClosePs.stubStartLifetime = 0.1f;
                        objs.Add(snowClosePs);

                        RenderSettings.fog = false;
                        RenderSettings.fogMode = FogMode.ExponentialSquared;
                        RenderSettings.fogColor = new Color(0.5f, 0.5f, 0.5f, 1f);
                        RenderSettings.fogDensity = 0.01f;
                        RenderSettings.ambientLight = new Color(0.212f, 0.227f, 0.259f, 1f);
                        Shader.enabledKeywords.Clear();
                        Shader.globalColors.Clear();
                        Shader.globalVectors.Clear();
                        Resources.sceneObjects = objs.ToArray();
                        Resources.cameras = cams.ToArray();

                        VitaRuntime.ResetFpFogForTest();
                        VitaRuntime.OptimizeScenePostFx("PEN_Hole");

                        Assert(!fpFogVol.enabled, "FogVolumeRenderer disabled on Vita");
                        Assert(fxCam.enabled, "FX Cam with ScreenOverlay stays enabled");
                        Assert(!emptyCam.enabled, "Empty camera without ScreenOverlay disabled");
                        Assert(rollingPs.stubMaxParticles == 500, "Rolling Fog capped to 500, got " + rollingPs.stubMaxParticles);
                        Assert(Near(rollingPs.stubRateOverTimeMultiplier, 118.75f, 0.05f),
                               "Rolling Fog Curve/TwoConstants rate scaled to 118.75, got " + rollingPs.stubRateOverTimeMultiplier);
                        Assert(snowMat.shader != null && snowMat.shader.name == "Standard",
                               "Opaque Snowground shader upgraded to Standard");
                        Assert(Near(snowMat.GetColor("_Color").r, 0.95f, 0.001f) && Near(snowMat.GetColor("_Color").b, 1.0f, 0.001f),
                               "Snowground albedo lifted to bright snow white");
                        Assert(cutoutMat.shader == uberShader, "Cutout UBER material left untouched");
                        Assert(VitaRuntime.FpFogCamCountForTest == 1,
                               "Only authored-enabled END_Gate camera registered (ROT_School en=0 excluded), got " + VitaRuntime.FpFogCamCountForTest);
                        Assert(VitaRuntime.IsFpFogActiveForTest, "FP fog active while END_Gate camera active");
                        Assert(Near(fpCam.backgroundColor.r, 0.82f, 0.001f) && Near(fpCam.backgroundColor.b, 0.93f, 0.001f),
                               "END_Gate camera sky synced to blizzard whiteout fog color");
                        Assert(Near(RenderSettings.ambientLight.r, 0.76f, 0.001f) && Near(RenderSettings.ambientLight.b, 0.88f, 0.001f),
                               "END_Gate snowy daylight ambient applied");
                        int blizzardSnowCount = 0, blizzardMistCount = 0;
                        GameObject blizzardSnowGo = null, blizzardMistGo = null;
                        for (int ci = 0; ci < fpCam.transform.childCount; ci++) {
                            var ch = fpCam.transform.GetChild(ci);
                            if (ch.gameObject.name == "__VitaBlizzardSnow") { blizzardSnowCount++; blizzardSnowGo = ch.gameObject; }
                            if (ch.gameObject.name == "__VitaBlizzardMist") { blizzardMistCount++; blizzardMistGo = ch.gameObject; }
                        }
                        Assert(blizzardSnowCount == 1 && blizzardMistCount == 1,
                               "Camera-attached blizzard snow & mist emitters spawned on END_Gate camera");
                        Assert(blizzardSnowGo.activeSelf && blizzardMistGo.activeSelf,
                               "Blizzard emitters active while END_Gate camera is active");

                        var whiteout = fpCamGo.GetComponent<VitaRuntime.GateWhiteout>();
                        Assert(whiteout != null && whiteout.enabled, "Gate has a running whiteout");
                        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        var draw = whiteout.GetType().GetMethod("OnRenderImage", flags);
                        var tick = whiteout.GetType().GetMethod("Update", flags);
                        var buffers = new object[] { new RenderTexture(), new RenderTexture() };
                        gateOverlay.enabled = true;
                        draw.Invoke(whiteout, buffers);
                        var veil = Graphics.lastEffect;
                        Assert(veil != null && veil.shader.name == "Hidden/NoiseAndGrain" &&
                               veil.textures["_NoiseTex"] == noise && veil.colors["_MidGrey"].r == -1f,
                               "The private Gate material selects the wind shader and binds the cloud map");
                        Assert(veil.colors["_NoisePerChannel"].b == 0f, "Start of walk is obscured");
                        var start = veil.colors["_NoisePerChannel"];
                        Time.deltaTime = 0.25f;
                        tick.Invoke(whiteout, null);
                        draw.Invoke(whiteout, buffers);
                        Assert(veil.colors["_NoiseAmount"].b == 0.25f, "Wind moves while standing still");
                        Time.deltaTime = 0f;
                        tick.Invoke(whiteout, null);
                        fpCam.transform.position = new Vector3(50f, 0f, 0f);
                        gateOverlay.intensity = 0.5f;
                        draw.Invoke(whiteout, buffers);
                        Assert(veil.colors["_NoiseAmount"].b == 0.25f && veil.colors["_NoiseAmount"].g == 0.5f,
                               "Pause freezes drifting clouds and half fade scales the added light");
                        Assert(veil.colors["_NoisePerChannel"].r != start.r && veil.colors["_NoisePerChannel"].b > 0.8f,
                               "The moving camera shifts the clouds and reveals nearby posts");
                        gateOverlay.intensity = 1f;
                        int copies = Graphics.copies;
                        draw.Invoke(whiteout, buffers);
                        Assert(Graphics.copies == copies + 1, "Full fade remains black");
                        Time.deltaTime = 0.02f;
                        gateOverlay.intensity = 0f;

                        // Component-only disable (GameObject stays active) must turn off blizzard emitters & restore ambient!
                        fpCam.enabled = false;
                        VitaRuntime.SyncFpFogForTest();
                        Assert(!VitaRuntime.IsFpFogActiveForTest, "Component-only disable deactivates FP fog");
                        Assert(!whiteout.enabled, "Disabled camera stops the whiteout");
                        Assert(!blizzardSnowGo.activeSelf && !blizzardMistGo.activeSelf,
                               "Blizzard emitters deactivate on Camera.enabled=false even while GameObject stays active");
                        Assert(Near(RenderSettings.ambientLight.r, 0.212f, 0.001f),
                               "Component-only disable restores ambientLight");
                        // Re-enabling Camera restores blizzard emitters & ambient!
                        fpCam.enabled = true;
                        VitaRuntime.SyncFpFogForTest();
                        Assert(VitaRuntime.IsFpFogActiveForTest && blizzardSnowGo.activeSelf && blizzardMistGo.activeSelf,
                               "Re-enabling Camera reactivates blizzard emitters");
                        Assert(Near(RenderSettings.ambientLight.r, 0.76f, 0.001f),
                               "Re-enabling Camera reapplies END_Gate ambient");

                        Assert(whiteout.enabled, "Re-enabling the camera resumes the whiteout");
                        draw.Invoke(whiteout, buffers);
                        Assert(veil == Graphics.lastEffect, "Reactivation reuses the same material");

                        // Idempotency: re-running OptimizeScenePostFx on same scene must not double-clamp or duplicate entries!
                        float rateBeforeRepeat = rollingPs.stubRateOverTimeMultiplier;
                        int capBeforeRepeat = rollingPs.stubMaxParticles;
                        VitaRuntime.OptimizeScenePostFx("PEN_Hole");
                        Assert(rollingPs.stubMaxParticles == capBeforeRepeat, "Idempotent particle cap on repeat");
                        Assert(Near(rollingPs.stubRateOverTimeMultiplier, rateBeforeRepeat, 0.001f), "Idempotent emission rate on repeat");
                        Assert(VitaRuntime.FpFogCamCountForTest == 1, "Idempotent FP fog camera registration");
                        blizzardSnowCount = 0; blizzardMistCount = 0;
                        for (int ci = 0; ci < fpCam.transform.childCount; ci++) {
                            var ch = fpCam.transform.GetChild(ci);
                            if (ch.gameObject.name == "__VitaBlizzardSnow") blizzardSnowCount++;
                            if (ch.gameObject.name == "__VitaBlizzardMist") blizzardMistCount++;
                        }
                        Assert(blizzardSnowCount == 1 && blizzardMistCount == 1,
                               "Idempotent blizzard emitter attachment on repeat OptimizeScenePostFx");

                        // Same-scene deactivation restores RenderSettings.fog = false, ambientLight, and camera background cleanly.
                        fpCamGo.activeInHierarchy = false;
                        VitaRuntime.SyncFpFogForTest();
                        Assert(!VitaRuntime.IsFpFogActiveForTest, "FP fog deactivated when camera inactive");
                        Assert(!RenderSettings.fog, "Same-scene deactivate restores RenderSettings.fog=false");
                        Assert(Near(RenderSettings.ambientLight.r, 0.212f, 0.001f) && Near(RenderSettings.ambientLight.b, 0.259f, 0.001f),
                               "Same-scene deactivate restores RenderSettings.ambientLight");
                        Assert(Near(fpCam.backgroundColor.r, 0.592f, 0.001f) && Near(fpCam.backgroundColor.b, 0.816f, 0.001f),
                               "Same-scene deactivate restores END_Gate camera background color");
                        Assert(!Shader.enabledKeywords.Contains("FOG_EXP2"), "FOG_EXP2 disabled on restore");
                        Assert(Near(Shader.globalVectors["unity_FogParams"].x, 0f, 1e-6f), "unity_FogParams zeroed on restore");

                        // Major 2 Regression: Active FP fog in PEN_Hole -> scene transition into DET_Detention
                        // where Radical has ALREADY activated the incoming scene with authored Linear fog!
                        fpCamGo.activeInHierarchy = true;
                        VitaRuntime.SyncFpFogForTest();
                        Assert(VitaRuntime.IsFpFogActiveForTest && RenderSettings.fog, "FP fog re-activated in PEN_Hole");

                        // Simulate Radical activating incoming scene level11 (DET_Detention) BEFORE sceneLoaded fires:
                        var scene11 = new Scene { handle = 11, name = "DET_Detention" };
                        SceneManager.current = scene11;
                        RenderSettings.fog = true;
                        RenderSettings.fogMode = FogMode.Linear;
                        RenderSettings.fogColor = new Color(0.194f, 0.206f, 0.213f, 1f);
                        RenderSettings.fogStartDistance = 20f;
                        RenderSettings.fogEndDistance = 151.8f;
                        RenderSettings.ambientLight = new Color(0.11f, 0.12f, 0.13f, 1f);

                        VitaRuntime.OnSceneChangedFpFogForTest();
                        Assert(!VitaRuntime.IsFpFogActiveForTest, "FP fog tracking cleared on scene change");
                        Assert(VitaRuntime.FpFogCamCountForTest == 0, "FP fog camera list cleared on scene change");
                        Assert(Near(fpCam.backgroundColor.r, 0.592f, 0.001f) && Near(fpCam.backgroundColor.b, 0.816f, 0.001f),
                               "Surviving camera background color restored on scene change");
                        Assert(Near(RenderSettings.ambientLight.r, 0.11f, 0.001f),
                               "Incoming scene authored RenderSettings.ambientLight preserved on scene change");
                        Assert(RenderSettings.fog && RenderSettings.fogMode == FogMode.Linear,
                               "Incoming scene authored RenderSettings.fog=true & Linear mode preserved!");
                        Assert(Near(RenderSettings.fogColor.r, 0.194f, 0.001f),
                               "Incoming scene authored RenderSettings.fogColor preserved!");
                        Assert(Shader.enabledKeywords.Contains("FOG_LINEAR") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP2"),
                               "FOG_LINEAR enabled exclusively when incoming scene uses Linear fog");
                        Assert(Near(Shader.globalColors["unity_FogColor"].r, 0.194f, 0.001f),
                               "Global unity_FogColor synced to incoming scene (no stale snow-blue bleed)");
                        Assert(Shader.globalVectors["unity_FogParams"].z < 0f && Shader.globalVectors["unity_FogParams"].w > 1f,
                               "Global unity_FogParams synced to incoming Linear fog");

                        // Chained load: authored Linear -> authored Exponential -> authored Exp2 -> disabled fog:
                        Assert(!whiteout.enabled, "The whiteout stays behind when changing scenes");
                        SceneManager.current = new Scene { handle = 14, name = "EXP_Scene" };
                        RenderSettings.fog = true;
                        RenderSettings.fogMode = FogMode.Exponential;
                        RenderSettings.fogColor = new Color(0.25f, 0.26f, 0.27f, 1f);
                        RenderSettings.fogDensity = 0.02f;
                        VitaRuntime.OnSceneChangedFpFogForTest();
                        Assert(Shader.enabledKeywords.Contains("FOG_EXP") &&
                               !Shader.enabledKeywords.Contains("FOG_LINEAR") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP2"),
                               "FOG_EXP enabled exclusively on chained Exponential scene");
                        Assert(Near(Shader.globalVectors["unity_FogParams"].y, 0.02f / 0.6931472f, 1e-4f),
                               "Global unity_FogParams synced to Exponential density");

                        SceneManager.current = new Scene { handle = 15, name = "EXP2_Scene" };
                        RenderSettings.fog = true;
                        RenderSettings.fogMode = FogMode.ExponentialSquared;
                        RenderSettings.fogColor = new Color(0.30f, 0.31f, 0.32f, 1f);
                        RenderSettings.fogDensity = 0.015f;
                        VitaRuntime.OnSceneChangedFpFogForTest();
                        Assert(Shader.enabledKeywords.Contains("FOG_EXP2") &&
                               !Shader.enabledKeywords.Contains("FOG_LINEAR") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP"),
                               "FOG_EXP2 enabled exclusively on chained ExponentialSquared scene");
                        Assert(Near(Shader.globalVectors["unity_FogParams"].x, 0.015f / 0.8325546f, 1e-4f),
                               "Global unity_FogParams synced to ExponentialSquared density");

                        // Next chained load disables fog: stale FOG_EXP2 and unity_FogParams MUST clear!
                        SceneManager.current = new Scene { handle = 12, name = "MED_Medical" };
                        RenderSettings.fog = false;
                        RenderSettings.fogColor = new Color(0.194f, 0.206f, 0.213f, 1f);
                        VitaRuntime.OnSceneChangedFpFogForTest();
                        Assert(!RenderSettings.fog, "Chained non-fog scene stays fog=false");
                        Assert(!Shader.enabledKeywords.Contains("FOG_LINEAR") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP2"),
                               "All fog keywords disabled after chained authored -> disabled transition");
                        Assert(Near(Shader.globalVectors["unity_FogParams"].x, 0f, 1e-6f) &&
                               Near(Shader.globalVectors["unity_FogParams"].y, 0f, 1e-6f) &&
                               Near(Shader.globalVectors["unity_FogParams"].z, 0f, 1e-6f) &&
                               Near(Shader.globalVectors["unity_FogParams"].w, 0f, 1e-6f),
                               "unity_FogParams fully zeroed after chained authored -> disabled transition");

                        // Direct transition from active FP fog into a non-fog scene:
                        SceneManager.current = scene9;
                        RenderSettings.fog = false;
                        fpFogVol.enabled = true;
                        VitaRuntime.OptimizeScenePostFx("PEN_Hole");
                        Assert(VitaRuntime.IsFpFogActiveForTest, "FP fog active again in PEN_Hole");
                        SceneManager.current = new Scene { handle = 12, name = "MED_Medical" };
                        RenderSettings.fog = false;
                        RenderSettings.fogColor = new Color(0.194f, 0.206f, 0.213f, 1f);
                        VitaRuntime.OnSceneChangedFpFogForTest();
                        Assert(!RenderSettings.fog, "Non-fog incoming scene stays fog=false");
                        Assert(!Shader.enabledKeywords.Contains("FOG_LINEAR") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP") &&
                               !Shader.enabledKeywords.Contains("FOG_EXP2"),
                               "All fog keywords disabled for non-fog incoming scene");
                        Assert(Near(Shader.globalVectors["unity_FogParams"].x, 0f, 1e-6f), "unity_FogParams zeroed for non-fog incoming scene");

                        // Authored Kino.Fog (en=1) on EXC_Gestade qualifies when RenderSettings.fog == false,
                        // and must NEVER overwrite gameplay ambientLight changes!
                        var scene16 = new Scene { handle = 16, name = "EXC_Gestade" };
                        SceneManager.current = scene16;
                        RenderSettings.fog = false;
                        RenderSettings.ambientLight = new Color(0.18f, 0.19f, 0.20f, 1f);
                        var gEvents = new GameObject("Events") { scene = scene16 };
                        var gRoot = new GameObject("EXC_Gestade") { scene = scene16 };
                        gRoot.transform.SetParent(gEvents.transform, false);
                        var gCamGo = new GameObject("EventCamera") { scene = scene16, activeSelf = true, activeInHierarchy = true };
                        gCamGo.transform.SetParent(gRoot.transform, false);
                        var gCam = gCamGo.AddComponent<Camera>();
                        gCam.orthographic = false;
                        gCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                        var gScript = gCamGo.AddComponent<EventScreen3DCam>();
                        var gKinoFog = gCamGo.AddComponent<Kino.Fog>();
                        gKinoFog.enabled = true;
                        Resources.sceneObjects = new UnityEngine.Object[] { gScript, gKinoFog };
                        Resources.cameras = new Camera[] { gCam };
                        VitaRuntime.OptimizeScenePostFx("EXC_Gestade");
                        Assert(!gKinoFog.enabled, "Kino.Fog disabled on Vita");
                        Assert(gCamGo.GetComponent<VitaRuntime.GateWhiteout>() == null,
                               "Other first-person cameras retain their own effect");
                        Resources.assets.Clear();
                        var missing = new GameObject("NoNoise");
                        Assert(VitaRuntime.GateWhiteout.Attach(missing) == null &&
                               !missing.GetComponent<VitaRuntime.GateWhiteout>().enabled,
                               "A missing cloud map leaves distance fog intact");
                        Assert(VitaRuntime.FpFogCamCountForTest == 1 && VitaRuntime.IsFpFogActiveForTest,
                               "EXC_Gestade with authored-enabled Kino.Fog qualifies for FP fog");
                        // Gameplay updates ambientLight while EXC_Gestade FP fog is active; deactivating must NOT clobber it!
                        RenderSettings.ambientLight = new Color(0.42f, 0.43f, 0.44f, 1f);
                        gCam.enabled = false;
                        VitaRuntime.SyncFpFogForTest();
                        Assert(!VitaRuntime.IsFpFogActiveForTest, "EXC_Gestade FP fog deactivated");
                        Assert(Near(RenderSettings.ambientLight.r, 0.42f, 0.001f),
                               "Non-END_Gate FP fog restore does not overwrite gameplay ambientLight");

                        Console.WriteLine("EVA_BLIZZARD_FX_RUNTIME_OK");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            build = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-out:CheckEvaBlizzardFx.exe", "UnityStubs.cs",
                    str(ROOT / "recovered/compat/VitaRuntime.cs"),
                    str(ROOT / "recovered/compat/VitaControls.cs"),
                    "CheckEvaBlizzardFx.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "CheckEvaBlizzardFx.exe")]
            run = subprocess.run(
                cmd if os.name == "nt" else ["mono", *cmd],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertIn("EVA_BLIZZARD_FX_RUNTIME_OK", run.stdout)

            # Separate PC-target process verifying 100% exact EmitAirlockSnow PC passthrough.
            (tmp / "CheckPcPassthrough.cs").write_text(
                r"""
                using System;
                using Signalis;
                using UnityEngine;
                namespace Radical { public static class Runtime { public static string Target() { return "win"; } } }
                static class Program {
                    static int Main() {
                        var ps = new GameObject("Snow Particles").AddComponent<ParticleSystem>();
                        ps.stubMaxParticles = 5000;
                        VitaRuntime.EmitAirlockSnow(ps, 400);
                        if (ps.emitCalls != 1 || ps.lastEmitCount != 400)
                            throw new Exception("PC passthrough failed for 400: " + ps.lastEmitCount);
                        VitaRuntime.EmitAirlockSnow(ps, 0);
                        if (ps.emitCalls != 2 || ps.lastEmitCount != 0)
                            throw new Exception("PC passthrough failed for 0: calls=" + ps.emitCalls);
                        Console.WriteLine("PC_PASSTHROUGH_OK");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            build_pc = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-out:CheckPcPassthrough.exe", "UnityStubs.cs",
                    str(ROOT / "recovered/compat/VitaRuntime.cs"),
                    "CheckPcPassthrough.cs",
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build_pc.returncode, 0, build_pc.stdout + build_pc.stderr)
            cmd_pc = [str(tmp / "CheckPcPassthrough.exe")]
            run_pc = subprocess.run(
                cmd_pc if os.name == "nt" else ["mono", *cmd_pc],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run_pc.returncode, 0, run_pc.stdout + run_pc.stderr)
            self.assertIn("PC_PASSTHROUGH_OK", run_pc.stdout)

    def test_unity_api_restore_and_vita_opt_cecil_csharp5(self):
        csc = _find_csc()
        cecil = _find_cecil()
        if csc is None or cecil is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime, and Mono.Cecil")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy(cecil, tmp / "Mono.Cecil.dll")
            (tmp / "Host.cs").write_text(
                r"""
                using System;
                using System.Collections.Generic;
                using System.Linq;
                using Mono.Cecil;
                using Mono.Cecil.Cil;

                static class PlatformStubs {
                    // Real IL stack-depth and branch-target verifier (catches stack imbalance,
                    // underflow, invalid branch targets, and return-stack mismatches in patched methods).
                    public static void CheckStacks(ISet<MethodDefinition> methods, string tag, List<string> errors) {
                        foreach (var m in methods) {
                            if (m == null || !m.HasBody) continue;
                            var insns = m.Body.Instructions;
                            var indexOf = new Dictionary<Instruction, int>();
                            for (int i = 0; i < insns.Count; i++) indexOf[insns[i]] = i;
                            var depthAt = new Dictionary<int, int>();
                            var work = new Queue<int>();
                            depthAt[0] = 0;
                            work.Enqueue(0);
                            bool returnsVoid = m.ReturnType.FullName == "System.Void";

                            while (work.Count > 0) {
                                int idx = work.Dequeue();
                                int d = depthAt[idx];
                                Instruction ins = insns[idx];
                                int pop = ComputePop(ins, returnsVoid);
                                int push = ComputePush(ins);
                                if (d - pop < 0) {
                                    errors.Add(tag + ": stack underflow in " + m.FullName + " at IL_" + idx + " (" + ins.OpCode + ")");
                                    break;
                                }
                                int nextD = d - pop + push;
                                FlowControl fc = ins.OpCode.FlowControl;
                                if (fc == FlowControl.Return) {
                                    int expect = returnsVoid ? 0 : 1;
                                    if (d != expect) {
                                        errors.Add(tag + ": bad ret stack depth " + d + " (expected " + expect + ") in " + m.FullName);
                                        break;
                                    }
                                    continue;
                                }
                                if (fc == FlowControl.Branch || fc == FlowControl.Cond_Branch) {
                                    var target = ins.Operand as Instruction;
                                    if (target == null || !indexOf.ContainsKey(target)) {
                                        errors.Add(tag + ": dangling branch target in " + m.FullName);
                                        break;
                                    }
                                    int tidx = indexOf[target];
                                    if (!EnqueueDepth(depthAt, work, tidx, nextD)) {
                                        errors.Add(tag + ": branch join depth mismatch in " + m.FullName);
                                        break;
                                    }
                                    if (fc == FlowControl.Branch) continue;
                                }
                                if (idx + 1 < insns.Count) {
                                    if (!EnqueueDepth(depthAt, work, idx + 1, nextD)) {
                                        errors.Add(tag + ": fallthrough join depth mismatch in " + m.FullName);
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    static bool EnqueueDepth(Dictionary<int, int> depthAt, Queue<int> work, int idx, int d) {
                        int existing;
                        if (depthAt.TryGetValue(idx, out existing)) return existing == d;
                        depthAt[idx] = d;
                        work.Enqueue(idx);
                        return true;
                    }

                    static int ComputePop(Instruction ins, bool returnsVoid) {
                        switch (ins.OpCode.StackBehaviourPop) {
                            case StackBehaviour.Pop0: return 0;
                            case StackBehaviour.Pop1:
                            case StackBehaviour.Popi:
                            case StackBehaviour.Popref: return 1;
                            case StackBehaviour.Pop1_pop1:
                            case StackBehaviour.Popi_pop1:
                            case StackBehaviour.Popi_popi:
                            case StackBehaviour.Popi_popi8:
                            case StackBehaviour.Popi_popr4:
                            case StackBehaviour.Popi_popr8:
                            case StackBehaviour.Popref_pop1:
                            case StackBehaviour.Popref_popi: return 2;
                            case StackBehaviour.Varpop:
                                if (ins.OpCode == OpCodes.Ret) return returnsVoid ? 0 : 1;
                                var mr = ins.Operand as IMethodSignature;
                                if (mr == null) return 0;
                                int n = mr.Parameters.Count;
                                if (mr.HasThis && ins.OpCode != OpCodes.Newobj) n++;
                                return n;
                            default: return 0;
                        }
                    }

                    static int ComputePush(Instruction ins) {
                        switch (ins.OpCode.StackBehaviourPush) {
                            case StackBehaviour.Push0: return 0;
                            case StackBehaviour.Push1:
                            case StackBehaviour.Pushi:
                            case StackBehaviour.Pushi8:
                            case StackBehaviour.Pushr4:
                            case StackBehaviour.Pushr8:
                            case StackBehaviour.Pushref: return 1;
                            case StackBehaviour.Push1_push1: return 2;
                            case StackBehaviour.Varpush:
                                var mr = ins.Operand as IMethodSignature;
                                if (mr == null) return 0;
                                return mr.ReturnType.FullName == "System.Void" ? 0 : 1;
                            default: return 0;
                        }
                    }
                }
                static class AssemblyRefs {
                    public static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types) {
                        foreach (var t in types) {
                            yield return t;
                            if (t.HasNestedTypes)
                                foreach (var n in t.NestedTypes) yield return n;
                        }
                    }
                }
                namespace Repairs {
                    static class Cleanup { public static void LongBranches(MethodBody body) {} }
                    static class Engine { public static string Name(MethodDefinition m) { return m.FullName; } }
                }

                static class Program {
                    static void Assert(bool cond, string msg) {
                        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
                    }
                    static int Main() {
                        // 1. Test UnityApiRestore on synthetic UnityEngine.ParticleSystemModule (5 MinMaxCurve + 1 EmissionModule.enabled).
                        var psAsm = AssemblyDefinition.CreateAssembly(
                            new AssemblyNameDefinition("UnityEngine.ParticleSystemModule", new Version(0, 0, 0, 0)),
                            "UnityEngine.ParticleSystemModule.dll", ModuleKind.Dll);
                        var mod = psAsm.MainModule;
                        var psType = new TypeDefinition("UnityEngine", "ParticleSystem", TypeAttributes.Public, mod.TypeSystem.Object);
                        mod.Types.Add(psType);
                        var curveMode = new TypeDefinition("UnityEngine", "ParticleSystemCurveMode",
                            TypeAttributes.Public | TypeAttributes.Sealed, mod.ImportReference(typeof(Enum)));
                        curveMode.Fields.Add(new FieldDefinition("value__", FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName, mod.TypeSystem.Int32));
                        mod.Types.Add(curveMode);
                        var mmc = new TypeDefinition("", "MinMaxCurve",
                            TypeAttributes.NestedPublic | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                            mod.ImportReference(typeof(ValueType)));
                        mmc.Fields.Add(new FieldDefinition("m_Mode", FieldAttributes.Private, curveMode));
                        mmc.Fields.Add(new FieldDefinition("m_CurveMultiplier", FieldAttributes.Private, mod.TypeSystem.Single));
                        mmc.Fields.Add(new FieldDefinition("m_ConstantMin", FieldAttributes.Private, mod.TypeSystem.Single));
                        mmc.Fields.Add(new FieldDefinition("m_ConstantMax", FieldAttributes.Private, mod.TypeSystem.Single));
                        psType.NestedTypes.Add(mmc);
                        var em = new TypeDefinition("", "EmissionModule",
                            TypeAttributes.NestedPublic | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                            mod.ImportReference(typeof(ValueType)));
                        psType.NestedTypes.Add(em);

                        var log = new List<string>();
                        var errs = new List<string>();
                        int restored = UnityApiRestore.Run(mod, log, errs);
                        Assert(errs.Count == 0, "UnityApiRestore errors: " + string.Join("; ", errs));
                        Assert(restored == 6, "expected 6 restored ParticleSystemModule members, got " + restored);
                        var mmcSet = new HashSet<MethodDefinition>();
                        foreach (var getter in new[] { "get_constantMax", "get_constantMin", "get_constant", "get_curveMultiplier", "get_mode" }) {
                            var m = mmc.Methods.FirstOrDefault(x => x.Name == getter);
                            Assert(m != null && m.HasBody && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld),
                                   "missing pure-IL field getter " + getter);
                            mmcSet.Add(m);
                        }
                        var emGetEnabled = em.Methods.FirstOrDefault(x => x.Name == "get_enabled");
                        Assert(emGetEnabled != null && emGetEnabled.IsInternalCall && emGetEnabled.ReturnType.FullName == "System.Boolean",
                               "missing InternalCall EmissionModule::get_enabled()");
                        PlatformStubs.CheckStacks(mmcSet, "UNITYAPI", errs);
                        Assert(errs.Count == 0, "UnityApiRestore IL stack check failed: " + string.Join("; ", errs));

                        // 1b. Test UnityApiRestore on synthetic UnityEngine.CoreModule restoring RenderSettings.set_ambientLight.
                        var coreAsm = AssemblyDefinition.CreateAssembly(
                            new AssemblyNameDefinition("UnityEngine.CoreModule", new Version(0, 0, 0, 0)),
                            "UnityEngine.CoreModule.dll", ModuleKind.Dll);
                        var cmod = coreAsm.MainModule;
                        var colorType = new TypeDefinition("UnityEngine", "Color",
                            TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                            cmod.ImportReference(typeof(ValueType)));
                        cmod.Types.Add(colorType);
                        var rsType = new TypeDefinition("UnityEngine", "RenderSettings",
                            TypeAttributes.Public | TypeAttributes.Sealed, cmod.TypeSystem.Object);
                        var getAmb = new MethodDefinition("get_ambientLight",
                            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName, colorType);
                        getAmb.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                        rsType.Methods.Add(getAmb);
                        var ambProp = new PropertyDefinition("ambientLight", PropertyAttributes.None, colorType);
                        ambProp.GetMethod = getAmb;
                        rsType.Properties.Add(ambProp);
                        cmod.Types.Add(rsType);
                        int coreRestored = UnityApiRestore.Run(cmod, log, errs);
                        Assert(errs.Count == 0, "CoreModule UnityApiRestore errors: " + string.Join("; ", errs));
                        Assert(coreRestored == 2, "expected 2 restored RenderSettings ambientLight members, got " + coreRestored);
                        var setAmb = rsType.Methods.FirstOrDefault(x => x.Name == "set_ambientLight");
                        var setAmbInj = rsType.Methods.FirstOrDefault(x => x.Name == "set_ambientLight_Injected");
                        Assert(setAmb != null && setAmb.HasBody && ambProp.SetMethod == setAmb, "missing RenderSettings.set_ambientLight");
                        Assert(setAmbInj != null && setAmbInj.IsInternalCall && setAmbInj.Parameters[0].ParameterType.IsByReference,
                               "missing InternalCall RenderSettings.set_ambientLight_Injected(ref Color)");
                        PlatformStubs.CheckStacks(new HashSet<MethodDefinition> { setAmb }, "UNITYAPI", errs);
                        Assert(errs.Count == 0, "RenderSettings.set_ambientLight IL stack check failed: " + string.Join("; ", errs));

                        // 2. Test VitaOpt Cecil hooks on synthetic Assembly-CSharp + verify real IL stack balance!
                        var gameAsm = AssemblyDefinition.CreateAssembly(
                            new AssemblyNameDefinition("Assembly-CSharp", new Version(0, 0, 0, 0)),
                            "Assembly-CSharp.dll", ModuleKind.Dll);
                        var gmod = gameAsm.MainModule;
                        gmod.AssemblyReferences.Add(new AssemblyNameReference("UnityEngine.CoreModule", new Version(0, 0, 0, 0)));
                        gmod.AssemblyReferences.Add(new AssemblyNameReference("UnityEngine.ParticleSystemModule", new Version(0, 0, 0, 0)));
                        var rtType = new TypeDefinition("UnityEngine", "RenderTexture", TypeAttributes.Public, gmod.TypeSystem.Object);
                        gmod.Types.Add(rtType);
                        var soType = new TypeDefinition("UnityStandardAssets.ImageEffects", "ScreenOverlay", TypeAttributes.Public, gmod.TypeSystem.Object);
                        var soIntensity = new FieldDefinition("intensity", FieldAttributes.Public, gmod.TypeSystem.Single);
                        soType.Fields.Add(soIntensity);
                        gmod.Types.Add(soType);
                        var psRef = new TypeDefinition("UnityEngine", "ParticleSystem", TypeAttributes.Public, gmod.TypeSystem.Object);
                        var psEmit = new MethodDefinition("Emit", MethodAttributes.Public, gmod.TypeSystem.Void);
                        psEmit.Parameters.Add(new ParameterDefinition("count", ParameterAttributes.None, gmod.TypeSystem.Int32));
                        psEmit.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                        psRef.Methods.Add(psEmit);
                        gmod.Types.Add(psRef);

                        var vfType = new TypeDefinition("VolumetricFogAndMist", "VolumetricFog", TypeAttributes.Public, gmod.TypeSystem.Object);
                        foreach (var mname in new[] { "OnEnable", "Start", "Update" }) {
                            var vm = new MethodDefinition(mname, MethodAttributes.Private, gmod.TypeSystem.Void);
                            vm.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                            vfType.Methods.Add(vm);
                        }
                        gmod.Types.Add(vfType);
                        var vfPosT = new TypeDefinition("VolumetricFogAndMist", "VolumetricFogPosT", TypeAttributes.Public, gmod.TypeSystem.Object);
                        var onRi = new MethodDefinition("OnRenderImage", MethodAttributes.Private, gmod.TypeSystem.Void);
                        onRi.Parameters.Add(new ParameterDefinition("src", ParameterAttributes.None, rtType));
                        onRi.Parameters.Add(new ParameterDefinition("dst", ParameterAttributes.None, rtType));
                        onRi.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                        vfPosT.Methods.Add(onRi);
                        gmod.Types.Add(vfPosT);

                        var airlock = new TypeDefinition("", "PEN_Airlock", TypeAttributes.Public, gmod.TypeSystem.Object);
                        var airlockSo = new FieldDefinition("whiteout", FieldAttributes.Public, soType);
                        var airlockSnow = new FieldDefinition("Snow", FieldAttributes.Public, psRef);
                        airlock.Fields.Add(airlockSo);
                        airlock.Fields.Add(airlockSnow);
                        var airlockUpd = new MethodDefinition("Update", MethodAttributes.Private, gmod.TypeSystem.Void);
                        var ail = airlockUpd.Body.GetILProcessor();
                        ail.Append(Instruction.Create(OpCodes.Ldarg_0));
                        ail.Append(Instruction.Create(OpCodes.Ldfld, airlockSo));
                        ail.Append(Instruction.Create(OpCodes.Ldc_R4, 0.75f));
                        ail.Append(Instruction.Create(OpCodes.Stfld, soIntensity));
                        ail.Append(Instruction.Create(OpCodes.Ldarg_0));
                        ail.Append(Instruction.Create(OpCodes.Ldfld, airlockSnow));
                        ail.Append(Instruction.Create(OpCodes.Ldc_I4, 400));
                        ail.Append(Instruction.Create(OpCodes.Callvirt, psEmit));
                        ail.Append(Instruction.Create(OpCodes.Ret));
                        airlock.Methods.Add(airlockUpd);
                        gmod.Types.Add(airlock);

                        var eor = new TypeDefinition("", "EventOnlyRoom", TypeAttributes.Public, gmod.TypeSystem.Object);
                        var eorSo = new FieldDefinition("overlay", FieldAttributes.Public, soType);
                        eor.Fields.Add(eorSo);
                        var eorTrav = new MethodDefinition("TraversedDoor", MethodAttributes.Public, gmod.TypeSystem.Void);
                        eorTrav.Parameters.Add(new ParameterDefinition("entered", ParameterAttributes.None, gmod.TypeSystem.Boolean));
                        var eil = eorTrav.Body.GetILProcessor();
                        for (int k = 0; k < 2; k++) {
                            eil.Append(Instruction.Create(OpCodes.Ldarg_0));
                            eil.Append(Instruction.Create(OpCodes.Ldfld, eorSo));
                            eil.Append(Instruction.Create(OpCodes.Ldc_R4, (float)k));
                            eil.Append(Instruction.Create(OpCodes.Stfld, soIntensity));
                        }
                        eil.Append(Instruction.Create(OpCodes.Ret));
                        eor.Methods.Add(eorTrav);
                        gmod.Types.Add(eor);

                        var book = new TypeDefinition("", "BookScreen", TypeAttributes.Public, gmod.TypeSystem.Object);
                        foreach (var nestedName in new[] { "<Open>d__19", "<Close>d__20" }) {
                            var nt = new TypeDefinition("", nestedName, TypeAttributes.NestedPrivate, gmod.TypeSystem.Object);
                            var moveNext = new MethodDefinition("MoveNext", MethodAttributes.Private, gmod.TypeSystem.Boolean);
                            var mil = moveNext.Body.GetILProcessor();
                            mil.Append(Instruction.Create(OpCodes.Ldnull));
                            mil.Append(Instruction.Create(OpCodes.Ldc_R4, 0.5f));
                            mil.Append(Instruction.Create(OpCodes.Stfld, soIntensity));
                            mil.Append(Instruction.Create(OpCodes.Ldc_I4_0));
                            mil.Append(Instruction.Create(OpCodes.Ret));
                            nt.Methods.Add(moveNext);
                            book.NestedTypes.Add(nt);
                        }
                        gmod.Types.Add(book);

                        var sb = new TypeDefinition("", "PEN_HoleSnowblind", TypeAttributes.Public, gmod.TypeSystem.Object);
                        var sbNt = new TypeDefinition("", "<Event>d__23", TypeAttributes.NestedPrivate, gmod.TypeSystem.Object);
                        var sbMn = new MethodDefinition("MoveNext", MethodAttributes.Private, gmod.TypeSystem.Boolean);
                        var sbil = sbMn.Body.GetILProcessor();
                        sbil.Append(Instruction.Create(OpCodes.Ldnull));
                        sbil.Append(Instruction.Create(OpCodes.Ldc_R4, 0.9f));
                        sbil.Append(Instruction.Create(OpCodes.Stfld, soIntensity));
                        sbil.Append(Instruction.Create(OpCodes.Ldc_I4_0));
                        sbil.Append(Instruction.Create(OpCodes.Ret));
                        sbNt.Methods.Add(sbMn);
                        sb.NestedTypes.Add(sbNt);
                        gmod.Types.Add(sb);

                        var changed = new HashSet<MethodDefinition>();
                        var vlog = new List<string>();
                        var verrs = new List<string>();
                        var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                        var mGuardVoid = typeof(VitaOpt).GetMethod("GuardVoidOnVita", bf);
                        var mGuardRi = typeof(VitaOpt).GetMethod("GuardOnRenderImagePassthroughOnVita", bf);
                        var mHookSo = typeof(VitaOpt).GetMethod("HookDirectScreenOverlayWriters", bf);
                        var mHookEmit = typeof(VitaOpt).GetMethod("HookAirlockSnowEmit", bf);

                        int g1 = (int)mGuardVoid.Invoke(null, new object[] { gmod, "VolumetricFogAndMist.VolumetricFog", "OnEnable", 0, changed, vlog, verrs });
                        int g2 = (int)mGuardVoid.Invoke(null, new object[] { gmod, "VolumetricFogAndMist.VolumetricFog", "Start", 0, changed, vlog, verrs });
                        int g3 = (int)mGuardVoid.Invoke(null, new object[] { gmod, "VolumetricFogAndMist.VolumetricFog", "Update", 0, changed, vlog, verrs });
                        int g4 = (int)mGuardRi.Invoke(null, new object[] { gmod, "VolumetricFogAndMist.VolumetricFogPosT", changed, vlog, verrs });
                        int g5 = (int)mHookSo.Invoke(null, new object[] { gmod, changed, vlog, verrs });
                        int g6 = (int)mHookEmit.Invoke(null, new object[] { gmod, changed, vlog, verrs });

                        PlatformStubs.CheckStacks(changed, "VITAOPT", verrs);
                        Assert(verrs.Count == 0, "VitaOpt hook/stack errors: " + string.Join("; ", verrs));
                        Assert(g1 == 1 && g2 == 1 && g3 == 1 && g4 == 1, "VolumetricFog guards failed");
                        Assert(g5 == 6, "expected 6 hooked ScreenOverlay.intensity writers, got " + g5);
                        Assert(g6 == 1, "expected 1 hooked EmitAirlockSnow in synthetic PEN_Airlock, got " + g6);
                        Assert(airlockUpd.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "SyncOverlayEnabled"),
                               "PEN_Airlock::Update calls SyncOverlayEnabled");
                        Assert(airlockUpd.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "EmitAirlockSnow"),
                               "PEN_Airlock::Update calls EmitAirlockSnow");

                        Console.WriteLine("CECIL_PASSES_OK");
                        return 0;
                    }
                }
                """,
                encoding="utf-8",
            )
            build = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-r:" + str(tmp / "Mono.Cecil.dll"),
                    "-out:" + str(tmp / "CheckCecil.exe"),
                    str(ROOT / "recovered/passes/UnityApiRestore.cs"),
                    str(ROOT / "recovered/passes/VitaOpt.cs"),
                    str(tmp / "Host.cs"),
                ],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "CheckCecil.exe")]
            run = subprocess.run(
                cmd if os.name == "nt" else ["mono", *cmd],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertIn("CECIL_PASSES_OK", run.stdout)


if __name__ == "__main__":
    unittest.main()
