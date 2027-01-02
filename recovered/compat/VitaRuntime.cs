// PS Vita runtime optimizations, Rewired fast-path, and rear-touch L2/R2 controller glue for SIGNALIS (C# 5).
//
// Vita-specific hooks are guarded by IsVita() (Radical.Runtime.Target() == "vita"), except GetJoystickNames()
// which maps "PS Vita" -> "Xbox 360 Controller" so both real PS Vita hardware and PC scripted tests using
// `frame -1 connect joystick1 "PS Vita"` exercise Rewired's 1:1 MicrosoftXbox360 fallback_Windows map.
// Compiled into FmodCompat alongside Radical's shared FMOD runtime (zero compile-time dependency on
// Assembly-CSharp or FMODUnity).

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Radical
{
    public static partial class Input
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool BackTouchSupported();

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int BackTouchCount();

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool GetBackTouch(
            int index, out int fingerId, out float x, out float y, out int phase);
    }
}

namespace Signalis
{
    public sealed class VitaFlickerConfig
    {
        public Light Lamp;
        public bool Complex;
        public float Hertz;
        public float HertzIntensity;
        public AnimationCurve ChanceCurve;
        public float ChanceTime;
        public Vector2 IntensityRange;
        public float Modifier;

        public void Clear()
        {
            Lamp = null;
            Complex = false;
            Hertz = 0f;
            HertzIntensity = 0f;
            ChanceCurve = null;
            ChanceTime = 0f;
            IntensityRange = default(Vector2);
            Modifier = 0f;
        }
    }

    public interface IVitaLightFlicker
    {
        void FillVitaFlickerConfig(VitaFlickerConfig dst);
    }

    public static class VitaRuntime
    {
        const string VitaJoystickName = "PS Vita";
        const string RewiredXbox360Name = "Xbox 360 Controller";

        // Configurable rear-touch deadzone steps (-1 = Off/disabled, 10..40 = outer border % on [0,1]).
        const string RearDeadzonePrefKey = "VitaRearDeadzonePct";
        const int DefaultRearDeadzoneStep = 2; // 15%
        const float FrontTouchMargin = 0.06f;
        static readonly int[] s_RearDeadzoneSteps = new int[] { -1, 10, 15, 20, 25, 30, 35, 40 };
        static int s_RearDeadzoneStep = DefaultRearDeadzoneStep;
        static int s_RearDeadzonePct = 15;

        static bool s_TargetChecked;
        static bool s_IsVita;
        static bool s_Installed;
        static bool s_BackTouchAvailable = true;
        static bool s_BackTouchSupportChecked;
        static bool s_BackTouchSupported;

        // Pre-cached Unity axis names for the 6 physical Vita axes on Joystick 0 (0-based indices 0,1,3,4,5,6 ->
        // Unity 1-based Joy1Axis{1,2,4,5,6,7}). Avoids 21 dead axis polls and per-axis UnityInputHelper dispatch.
        static readonly string[] s_VitaPhysicalAxisNames = new string[]
        {
            "Joy1Axis1", "Joy1Axis2", "Joy1Axis4", "Joy1Axis5", "Joy1Axis6", "Joy1Axis7"
        };
        static readonly int[] s_VitaPhysicalAxisIndices = new int[] { 0, 1, 3, 4, 5, 6 };

        static int s_BackTouchFrame = -1;
        static uint s_ValidLeftFingerMask;
        static uint s_ValidRightFingerMask;
        static bool s_RearL2;
        static bool s_RearR2;

        static int s_FrontTouchFrame = -1;
        static uint s_ValidFrontLeftMask;
        static uint s_ValidFrontRightMask;
        static bool s_FrontL;
        static bool s_FrontR;
        static bool s_RebindMenuOpen;
        static bool s_RebindListening;
        static int s_RebindInputFrame = -1;
        static bool s_NonRebindMenuOpen;

        static bool s_ShadowCascadesLookedUp;
        static PropertyInfo s_ShadowCascadesProp;

        static bool s_GlyphLookedUp;
        static FieldInfo s_DesiredIconTypeField;
        static FieldInfo s_UsingControllerField;
        static FieldInfo s_ControllerTypeField;

        static bool s_GameTogglesLookedUp;
        static MethodInfo s_SetEnemyFxMethod;
        static FieldInfo s_ComplexEnemyFxField;
        static MethodInfo s_SetFogMethod;
        static MethodInfo s_SetMirrorsMethod;
        static FieldInfo s_FogEnabledField;
        static FieldInfo s_MirrorsEnabledField;
        static FieldInfo s_UseDecalLaserField;
        static FieldInfo s_SettingsVeilField;
        static FieldInfo s_SettingsFogField;
        static FieldInfo s_SettingsMirrorField;
        static FieldInfo s_SettingsNoiseField;
        static FieldInfo s_SettingsJtacField;
        static Type s_DebugButtonType;
        static FieldInfo s_DebugGrainField;
        static FieldInfo s_DebugNoGrainField;
        static MethodInfo s_DebugToggleGrainMethod;

        static bool s_WaterFieldsLookedUp;
        static FieldInfo s_WaterUseReflection;
        static FieldInfo s_WaterUseRefractionCam;
        static FieldInfo s_WaterShowReflection;
        static FieldInfo s_WaterEnableMask;
        static FieldInfo s_WaterEnableShadows;

        static bool s_OverlayIntensityLookedUp;
        static FieldInfo s_OverlayIntensityField;
        static bool s_EasyDecalBakedLookedUp;
        static FieldInfo s_EasyDecalBakedField;
        static bool s_EnemyNodeTaggerLookedUp;
        static FieldInfo s_EnemyNodeTaggerCycleField;
        static bool s_VlbDepthBlendLookedUp;
        static FieldInfo s_VlbDepthBlendField;
        static bool s_AiPathRepathLookedUp;
        static FieldInfo s_AiPathRepathField;
        static bool s_RvoSimLookedUp;
        static FieldInfo s_RvoSimFpsField;

        const byte KindIgnore = 0;
        const byte KindHeavyPostFx = 1;
        const byte KindNonCriticalLight = 2;
        const byte KindStylizedWater = 3;
        const byte KindScreenOverlay = 4;
        const byte KindEasyDecal = 5;
        const byte KindEnemyNodeTagger = 6;
        const byte KindVolumetricLightBeam = 7;
        const byte KindCustomImageEffect = 8;
        const byte KindAIPath = 9;
        const byte KindRVOSimulator = 10;
        const byte KindEnemyIk = 11;
        const byte KindLightFlicker = 12;
        const byte KindEventScreen3DCam = 13;
        const byte KindHeavyFpFog = 14;
        const byte KindGradientFog = 15;
        const byte KindSavePoint = 16;

        // First-person outdoor atmospheric fog fallback (replaces disabled FogVolume/VolumetricFog/Kino.Fog
        // on Vita using standard hardware FOG_EXP2 via Shader globals while an outdoor FP camera is active).
        sealed class FpFogEntry
        {
            public Camera Cam;
            public Color FogColor;
            public float FogDensity;
            public bool SyncCameraBackground;
            public bool OverrideAmbient;
            public Color AmbientColor;
            public GameObject BlizzardSnowGo;
            public GameObject BlizzardMistGo;
        }

        static readonly System.Collections.Generic.List<FpFogEntry> s_FpFogCams =
            new System.Collections.Generic.List<FpFogEntry>();
        static bool s_FpFogActive;
        static FpFogEntry s_FpFogActiveEntry;
        static Camera s_FpFogActiveCam;
        static bool s_FpFogBgSaved;
        static Camera s_FpFogBgCam;
        static Color s_SavedCamBgColor;
        static bool s_FpFogAmbientSaved;
        static Color s_SavedAmbientLight;
        static bool s_FpFogSaved;
        static bool s_FpFogGlobalsDirty;
        static int s_FpFogSceneHandle = int.MinValue;
        static bool s_SavedFogEnabled;
        static FogMode s_SavedFogMode;
        static Color s_SavedFogColor;
        static float s_SavedFogDensity;
        static ParticleSystem s_AirlockSnowPs;
        static float s_AirlockSnowAccum;

        static System.Collections.Generic.Dictionary<string, byte> s_BehaviourKindByName;
        static readonly System.Collections.Generic.Dictionary<Type, byte> s_BehaviourKindCache =
            new System.Collections.Generic.Dictionary<Type, byte>();

        // Throttled Vita lamp flicker state (12 Hz tick, max 6 concurrent visible non-shadow lamps,
        // zero added lights/shadows, zero UnityEngine.Random mutations).
        public static Func<bool> PhotosensitiveModeProvider;
        const int MaxActiveFlickerLamps = 6;
        const float FlickerTickStep = 1f / 12f;
        const int FlickerRefreshIntervalTicks = 4;
        const uint DefaultFlickerSeed = 12345u;

        sealed class FlickerLamp
        {
            public MonoBehaviour Source;
            public GameObject SourceGo;
            public Light Lamp;
            public GameObject LampGo;
            public Transform LampTr;
            public int SceneHandle;
            public float OriginalIntensity;
            public float LastWrittenIntensity;
            public float Modifier;
            public bool Complex;
            public float Hertz;
            public float Dim;
            public AnimationCurve Curve;
            public float Duration;
            public Vector2 Range;
            public float Clock;
            public bool Low;
            public bool PhaseInitialized;
            public bool Abandoned;
            public int ActiveSlot;
        }

        static readonly System.Collections.Generic.List<FlickerLamp> s_SceneFlickerLamps =
            new System.Collections.Generic.List<FlickerLamp>();
        static readonly FlickerLamp[] s_ActiveFlickerLamps = new FlickerLamp[MaxActiveFlickerLamps];
        static readonly FlickerLamp[] s_BestCandidateBuf = new FlickerLamp[MaxActiveFlickerLamps];
        static readonly float[] s_BestScoreBuf = new float[MaxActiveFlickerLamps];
        static int s_ActiveFlickerCount;
        static float s_FlickerWait;
        static int s_FlickerRefreshCountdown;
        static bool s_FlickerNeedsRefresh;
        static uint s_FlickerSeed = DefaultFlickerSeed;
        static int s_FlickerWriteCount;
        static int s_FlickerTickCount;

        static bool s_PhotoFallbackLookedUp;
        static FieldInfo s_PhotoPlayerSettingsField;
        static FieldInfo s_PhotoModeField;
        static bool s_FlickerFallbackLookedUp;
        static FieldInfo s_LfLampField;
        static FieldInfo s_LfComplexField;
        static FieldInfo s_LfHertzField;
        static FieldInfo s_LfHertzIntField;
        static FieldInfo s_LfCurveField;
        static FieldInfo s_LfChanceTimeField;
        static FieldInfo s_LfRangeField;
        static FieldInfo s_LfModifierField;

        // Configurable high-water delta for door-transition GC gating on Vita
        // (SIGNALIS_VITA_DOOR_GC_MB: default 16 MiB, 0 = always collect, <0 = never collect on door).
        const string DoorGcEnvVar = "SIGNALIS_VITA_DOOR_GC_MB";
        const int DefaultDoorGcThresholdMb = 16;
        const long BytesPerMiB = 1024L * 1024L;
        static bool s_DoorGcWatermarkInit;
        static long s_LastDoorGcMemBytes;
        static int s_DoorGcSkippedCount;
        static int s_DoorGcTriggeredCount;
        internal static Func<long> s_DoorGcMemoryProvider;
        internal static Action s_DoorGcCollectAction;

        static readonly string[] HeavyPostFxTypes =
        {
            "VolumetricFogAndMist.VolumetricFogPreT",
            "VolumetricFogAndMist.VolumetricFogPosT",
            "VolumetricFogAndMist.VolumetricFog",
            "DynamicFogAndMist.DynamicFog",
            "VolumetricLightRenderer",
            "VLB.DynamicOcclusion",
            "VLB.VolumetricDustParticles",
            "EnableDepthInForwardCamera",
            "EnableCameraDepthInForward",
            "UnityStandardAssets.ImageEffects.ScreenSpaceAmbientOcclusion",
            "UnityStandardAssets.ImageEffects.VignetteAndChromaticAberration",
            "VignetteAndChromaticAberration",
            "UnityStandardAssets.ImageEffects.DepthOfField",
            "UnityStandardAssets.ImageEffects.BloomOptimized",
            "UnityStandardAssets.ImageEffects.BlurOptimized",
            "UnityStandardAssets.ImageEffects.TiltShift",
            "UnityStandardAssets.ImageEffects.NoiseAndScratches",
            "UnityStandardAssets.ImageEffects.NoiseAndGrain",
            "UnityStandardAssets.ImageEffects.Fisheye",
            "UnityStandardAssets.ImageEffects.Vortex",
            "NoiseAndGrain",
            "UnityEngine.PostProcessing.PostProcessingBehaviour",
            "Kino.Bokeh",
            "Kino.DigitalGlitch",
            "Kino.DigitalGlitchMesh",
            "Kino.AnalogGlitch",
            "Kino.Fog",
            "Kino.Binary",
            "Kino.Vignette",
            "Kino.Fringe",
            "DigitalGlitch",
            "DigitalGlitchMesh",
            "AnalogGlitch",
            "GlitchEffect",
            "FogVolume",
            "FogVolumeRenderer",
            "FogVolumeScreen",
            "FogVolumeTAA",
            "cakeslice.OutlineEffect",
            "postVHSPro",
            "CRT",
            "CRTFlicker",
            "CRTEffect",
            "ColorSuite",
            "CommandBufferBlur",
            "DisableBlurBuffer",
            "StylizedWater.EnableDepthBuffer",
            "ch.sycoforge.Decal.DecalRoot",
            "LlockhamIndustries.Decals.DynamicDecals",
        };

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string QueryTarget()
        {
            return Radical.Runtime.Target();
        }

        public static bool IsVita()
        {
            if (!s_TargetChecked)
            {
                s_TargetChecked = true;
                try
                {
                    s_IsVita = string.Equals(QueryTarget(), "vita", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    s_IsVita = false;
                }
            }
            return s_IsVita;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void OnBeforeSceneLoad()
        {
            EnsureInitialized();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void OnAfterSceneLoad()
        {
            if (!IsVita()) return;
            ApplyQualitySettings();
            ApplyLowSpecGameToggles();
            ForcePlayStationGlyphsAndController();
            OptimizeScenePostFx(SceneManager.GetActiveScene().name);
            EnsureCameraMonitor();
            ResetDoorGcWatermark();
        }

        public static void EnsureInitialized()
        {
            TryInstallBenchDriver();
            if (s_Installed) return;
            s_Installed = true;
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            if (!IsVita()) return;

            // Prevent Vita front touchscreen taps from synthesizing mouse clicks on UI colliders.
            try { UnityEngine.Input.simulateMouseWithTouches = false; }
            catch { }
            ReloadRearDeadzoneFromPrefs();
            LoadAndApplyFogQuality();

            ApplyQualitySettings();
            ApplyLowSpecGameToggles();
            ForcePlayStationGlyphsAndController();
            ResetDoorGcWatermark();

            Debug.Log("SIGNALIS_VITA: Vita runtime initialized (EnemyFX=off, Mirrors=opaque only, camera-layers=tight, PS glyphs, Xbox360->PS4 pad, rear/front touch zones, rearDeadzone=" + FormatRearDeadzoneStep(s_RearDeadzoneStep) + ")");
        }

        static long ReadManagedMemoryBytes()
        {
            return s_DoorGcMemoryProvider != null ? s_DoorGcMemoryProvider() : GC.GetTotalMemory(false);
        }

        static void InvokeGcCollect()
        {
            if (s_DoorGcCollectAction != null) s_DoorGcCollectAction();
            else GC.Collect();
        }

        internal static void ResetDoorGcWatermark()
        {
            s_LastDoorGcMemBytes = ReadManagedMemoryBytes();
            s_DoorGcWatermarkInit = true;
        }

        internal static void SetDoorGcHooksForTest(Func<long> memoryProvider, Action collectAction)
        {
            s_DoorGcMemoryProvider = memoryProvider;
            s_DoorGcCollectAction = collectAction;
        }

        internal static void ResetDoorGcStateForTest()
        {
            s_DoorGcWatermarkInit = false;
            s_LastDoorGcMemBytes = 0L;
            s_DoorGcSkippedCount = 0;
            s_DoorGcTriggeredCount = 0;
        }

        internal static int DoorGcSkippedCount { get { return s_DoorGcSkippedCount; } }
        internal static int DoorGcTriggeredCount { get { return s_DoorGcTriggeredCount; } }

        // Replaces unconditional System.GC.Collect() in PlayerState::EnterRoom(Room).
        // PC preserves vanilla behavior; Vita avoids ~430-540 ms STW freezes on every door unless
        // managed heap growth since the last collection/scene load reaches SIGNALIS_VITA_DOOR_GC_MB.
        public static void MaybeCollectOnEnterRoom()
        {
            if (!IsVita())
            {
                InvokeGcCollect();
                return;
            }

            int thresholdMb = ReadEnvInt(DoorGcEnvVar, DefaultDoorGcThresholdMb);
            if (thresholdMb < 0)
            {
                s_DoorGcSkippedCount++;
                Debug.Log("SIGNALIS_VITA: door GC skipped #" + s_DoorGcSkippedCount +
                          " (disabled via " + DoorGcEnvVar + "=" + thresholdMb + ")");
                return;
            }

            long nowBytes = ReadManagedMemoryBytes();
            if (!s_DoorGcWatermarkInit)
            {
                s_LastDoorGcMemBytes = nowBytes;
                s_DoorGcWatermarkInit = true;
            }

            if (thresholdMb == 0)
            {
                InvokeGcCollect();
                long afterBytes = ReadManagedMemoryBytes();
                s_LastDoorGcMemBytes = afterBytes;
                s_DoorGcTriggeredCount++;
                Debug.Log("SIGNALIS_VITA: door GC triggered #" + s_DoorGcTriggeredCount +
                          " (skipped=" + s_DoorGcSkippedCount + ", before=" + (nowBytes / BytesPerMiB) +
                          "MiB, after=" + (afterBytes / BytesPerMiB) + "MiB, thresh=0MiB)");
                return;
            }

            long deltaBytes = nowBytes - s_LastDoorGcMemBytes;
            if (deltaBytes < 0L)
            {
                // Re-anchor floor if automatic/incremental GC shrank the heap since the last watermark.
                s_LastDoorGcMemBytes = nowBytes;
                deltaBytes = 0L;
            }

            long thresholdBytes = (long)thresholdMb * BytesPerMiB;
            if (deltaBytes >= thresholdBytes)
            {
                InvokeGcCollect();
                long afterBytes = ReadManagedMemoryBytes();
                s_LastDoorGcMemBytes = afterBytes;
                s_DoorGcTriggeredCount++;
                Debug.Log("SIGNALIS_VITA: door GC triggered #" + s_DoorGcTriggeredCount +
                          " (skipped=" + s_DoorGcSkippedCount + ", delta=" + (deltaBytes / BytesPerMiB) +
                          "MiB, before=" + (nowBytes / BytesPerMiB) + "MiB, after=" +
                          (afterBytes / BytesPerMiB) + "MiB, thresh=" + thresholdMb + "MiB)");
            }
            else
            {
                s_DoorGcSkippedCount++;
                Debug.Log("SIGNALIS_VITA: door GC skipped #" + s_DoorGcSkippedCount +
                          " (delta=" + (deltaBytes / 1024L) + "KiB, thresh=" + thresholdMb + "MiB)");
            }
        }

        static bool s_CamMonitorInstalled;
        static VitaCameraMonitor s_CamMonitor;

        // Hardware V-Sync FPS cap persisted in PlayerPrefs (0 = 60 FPS / vSyncCount=1, 1 = 30 FPS / vSyncCount=2).
        const string VitaFpsCapPrefKey = "VitaFpsCap";
        static int s_ActiveFpsCap;
        static int s_SavedFpsCap;
        static bool s_FpsCapLoaded;

        internal static int ActiveFpsCap { get { return s_ActiveFpsCap; } }
        internal static int SavedFpsCap { get { return s_SavedFpsCap; } }
        internal static bool IsFpsCapLoaded { get { return s_FpsCapLoaded; } }

        internal static int NormalizeFpsCap(int value)
        {
            return value == 1 ? 1 : 0;
        }

        internal static void ApplyFpsCap(int mode)
        {
            if (!IsVita()) return;
            int norm = NormalizeFpsCap(mode);
            s_ActiveFpsCap = norm;
            try
            {
                QualitySettings.vSyncCount = (norm == 1) ? 2 : 1;
                Application.targetFrameRate = -1;
            }
            catch { }
        }

        internal static void LoadAndApplyFpsCap()
        {
            if (!IsVita()) return;
            int saved = 0;
            try { saved = NormalizeFpsCap(PlayerPrefs.GetInt(VitaFpsCapPrefKey, 0)); }
            catch { saved = 0; }
            s_SavedFpsCap = saved;
            s_FpsCapLoaded = true;
            ApplyFpsCap(saved);
        }

        internal static void SaveAndApplyFpsCap(int mode)
        {
            if (!IsVita()) return;
            int norm = NormalizeFpsCap(mode);
            ApplyFpsCap(norm);
            if (s_FpsCapLoaded && s_SavedFpsCap == norm)
                return;
            try
            {
                int persisted = NormalizeFpsCap(PlayerPrefs.GetInt(VitaFpsCapPrefKey, 0));
                if (persisted == norm)
                {
                    s_SavedFpsCap = norm;
                    s_FpsCapLoaded = true;
                    return;
                }
                PlayerPrefs.SetInt(VitaFpsCapPrefKey, norm);
                PlayerPrefs.Save();
                s_SavedFpsCap = norm;
                s_FpsCapLoaded = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("SIGNALIS_VITA: SaveAndApplyFpsCap error: " + ex.Message);
            }
        }

        internal static void RevertFpsCapToSaved()
        {
            if (!IsVita()) return;
            if (!s_FpsCapLoaded)
            {
                LoadAndApplyFpsCap();
                return;
            }
            ApplyFpsCap(s_SavedFpsCap);
        }

        internal static void EnforceFpsCap()
        {
            if (!IsVita()) return;
            if (!s_FpsCapLoaded)
            {
                LoadAndApplyFpsCap();
                return;
            }
            ApplyFpsCap(s_ActiveFpsCap);
        }

        // Keep the saved Native ID. Retired mode 1 and unknown values use 640x360.
        internal const int NativeRenderMode = 2;

        internal static int NormalizeRenderMode(int value)
        {
            return value == NativeRenderMode ? NativeRenderMode : 0;
        }

        static int s_ActiveFitMode = 1;
        static int s_ActiveRenderMode;
        static Func<int> s_LiveFitModeProvider;

        internal static int ActiveRenderMode { get { return s_ActiveRenderMode; } }

        internal static void SetLiveFitModeProvider(Func<int> provider)
        {
            s_LiveFitModeProvider = provider;
        }

        internal static void SetDisplayModes(int fitMode, int renderMode)
        {
            s_ActiveFitMode = (fitMode >= 0 && fitMode <= 2) ? fitMode : 1;
            s_ActiveRenderMode = NormalizeRenderMode(renderMode);
            NotifyDisplayModeChanged();
        }

        static int QueryLiveFitMode()
        {
            if (s_LiveFitModeProvider != null)
            {
                try { return s_LiveFitModeProvider(); }
                catch { }
            }
            return s_ActiveFitMode;
        }

        static Transform s_RenderScreenTr;
        static Renderer s_RenderScreenRenderer;
        static RenderTexture s_RenderMainTex;
        static Material s_OrigSharedMat;
        static Material s_OwnedScreenMat;
        static Shader s_SharpBilinearShader;
        static bool s_SharpShaderLookedUp;
        static int s_LastAppliedFit = -1;
        static RenderTexture s_LastAppliedTex;
        static float s_LastScaleX = -1f;
        static float s_LastScaleY = -1f;

        static void RestoreAndDestroyOwnedScreenMat()
        {
            try
            {
                if (s_RenderScreenRenderer != null && s_OrigSharedMat != null &&
                    !ReferenceEquals(s_RenderScreenRenderer.sharedMaterial, s_OrigSharedMat))
                    s_RenderScreenRenderer.sharedMaterial = s_OrigSharedMat;
            }
            catch { }
            if (s_OwnedScreenMat != null)
            {
                try { UnityEngine.Object.Destroy(s_OwnedScreenMat); }
                catch { }
                s_OwnedScreenMat = null;
            }
        }

        static Material EnsureOwnedScreenMat()
        {
            if (s_RenderScreenRenderer == null || s_OrigSharedMat == null) return null;
            if (s_OwnedScreenMat == null)
            {
                s_OwnedScreenMat = new Material(s_OrigSharedMat);
                s_OwnedScreenMat.name = "VitaMainScreenOwned";
            }
            if (!ReferenceEquals(s_RenderScreenRenderer.sharedMaterial, s_OwnedScreenMat))
                s_RenderScreenRenderer.sharedMaterial = s_OwnedScreenMat;
            return s_OwnedScreenMat;
        }

        internal static void NotifyDisplayModeChanged()
        {
            if (!IsVita()) return;
            if (s_CamMonitor != null)
                s_CamMonitor.OnDisplayModeChanged();
            SyncRenderCamPresentation();
        }

        internal static void ApplyRenderCamPresentation(Component scalePP, Transform screenTr, RenderTexture mainScreenTex)
        {
            if (!IsVita() || screenTr == null || mainScreenTex == null) return;
            if (!ReferenceEquals(screenTr, s_RenderScreenTr))
            {
                // Restore previous presentation rig and destroy owned material clone before binding new rig.
                RestoreAndDestroyOwnedScreenMat();
                s_RenderScreenTr = screenTr;
                s_RenderScreenRenderer = screenTr.gameObject != null
                    ? screenTr.gameObject.GetComponent<Renderer>()
                    : screenTr.GetComponent<Renderer>();
                s_OrigSharedMat = s_RenderScreenRenderer != null ? s_RenderScreenRenderer.sharedMaterial : null;
                s_LastAppliedFit = -1;
                s_LastAppliedTex = null;
                s_LastScaleX = -1f;
                s_LastScaleY = -1f;
            }
            s_RenderMainTex = mainScreenTex;
            SyncRenderCamPresentation();
        }

        static void SyncRenderCamPresentation()
        {
            if (!IsVita() || s_RenderScreenTr == null || s_RenderMainTex == null) return;
            try
            {
                int fit = QueryLiveFitMode();
                bool sharp = (fit != 0);
                FilterMode wantFilter = sharp ? FilterMode.Bilinear : FilterMode.Point;
                if (s_RenderMainTex.filterMode != wantFilter)
                    s_RenderMainTex.filterMode = wantFilter;

                if (s_RenderScreenRenderer != null && s_OrigSharedMat != null)
                {
                    if (sharp)
                    {
                        if (!s_SharpShaderLookedUp)
                        {
                            s_SharpShaderLookedUp = true;
                            s_SharpBilinearShader = Shader.Find("CRT/Blur");
                        }
                        if (s_SharpBilinearShader != null)
                        {
                            Material owned = EnsureOwnedScreenMat();
                            if (owned != null)
                            {
                                if (!ReferenceEquals(s_LastAppliedTex, s_RenderMainTex))
                                    owned.mainTexture = s_RenderMainTex;
                                if (!ReferenceEquals(owned.shader, s_SharpBilinearShader))
                                    owned.shader = s_SharpBilinearShader;
                                float texW = s_RenderMainTex.width > 0 ? (float)s_RenderMainTex.width : 640f;
                                float texH = s_RenderMainTex.height > 0 ? (float)s_RenderMainTex.height : 360f;
                                Vector3 ls = s_RenderScreenTr.localScale;
                                float sx = ls.x > 1f ? Mathf.Max(ls.x * 10f / texW, 1f) : 1.5f;
                                float sy = ls.y > 1f ? Mathf.Max(ls.y * 10f / texH, 1f) : 1.5f;
                                if (s_LastAppliedFit != fit ||
                                    Mathf.Abs(sx - s_LastScaleX) > 0.0005f || Mathf.Abs(sy - s_LastScaleY) > 0.0005f)
                                {
                                    // Negative sentinel activates sharp-bilinear in CRT/Blur while leaving
                                    // FrostedGlass_blurOnly (pixelSizeX/Y == 0.0) on exact passthrough.
                                    owned.SetFloat("pixelSizeX", -sx);
                                    owned.SetFloat("pixelSizeY", -sy);
                                    s_LastScaleX = sx;
                                    s_LastScaleY = sy;
                                }
                            }
                        }
                        else
                        {
                            RestoreAndDestroyOwnedScreenMat();
                        }
                    }
                    else
                    {
                        RestoreAndDestroyOwnedScreenMat();
                        s_LastScaleX = -1f;
                        s_LastScaleY = -1f;
                    }
                }
                s_LastAppliedFit = fit;
                s_LastAppliedTex = s_RenderMainTex;
            }
            catch { }
        }

        internal static void ResetRenderCamPresentation()
        {
            try
            {
                if (s_RenderMainTex != null && s_RenderMainTex.filterMode != FilterMode.Point)
                    s_RenderMainTex.filterMode = FilterMode.Point;
                RestoreAndDestroyOwnedScreenMat();
            }
            catch { }
            s_RenderScreenTr = null;
            s_RenderScreenRenderer = null;
            s_RenderMainTex = null;
            s_OrigSharedMat = null;
            s_LastAppliedFit = -1;
            s_LastAppliedTex = null;
            s_LastScaleX = -1f;
            s_LastScaleY = -1f;
        }

        static void EnsureCameraMonitor()
        {
            if (s_CamMonitorInstalled && s_CamMonitor != null) return;
            s_CamMonitorInstalled = true;
            var go = new GameObject("__SignalisVitaCamMonitor");
            UnityEngine.Object.DontDestroyOnLoad(go);
            s_CamMonitor = go.AddComponent<VitaCameraMonitor>();
        }

        // Saved values are layer counts. Keep High at 3 for existing saves.
        const string FogQualityPref = "VitaFogQuality";
        internal const int DefaultFogQuality = 1;
        static int s_ActiveFogQuality, s_SavedFogQuality;
        static bool s_FogQualityLoaded, s_RoomFogEnabled;
        internal static bool FogQualityPreview { get { return s_ActiveFogQuality != s_SavedFogQuality; } }

        internal static int ActiveFogQuality
        {
            get
            {
                if (!s_FogQualityLoaded) LoadAndApplyFogQuality();
                return s_ActiveFogQuality;
            }
        }

        static int NormalizeFogQuality(int quality)
        {
            // Retired Medium (2) and invalid preferences fall back to Low.
            return quality == 0 || quality == 3 ? quality : DefaultFogQuality;
        }

        internal static void LoadAndApplyFogQuality()
        {
            if (!IsVita()) return;
            ReadSavedFogQuality();
            ApplyFogQuality(s_SavedFogQuality);
        }

        static void ReadSavedFogQuality()
        {
            try { s_SavedFogQuality = NormalizeFogQuality(PlayerPrefs.GetInt(FogQualityPref, DefaultFogQuality)); }
            catch { s_SavedFogQuality = DefaultFogQuality; }
            s_FogQualityLoaded = true;
        }

        internal static void ApplyFogQuality(int quality)
        {
            if (!IsVita()) return;
            if (!s_FogQualityLoaded) ReadSavedFogQuality();
            int previous = s_ActiveFogQuality;
            s_ActiveFogQuality = NormalizeFogQuality(quality);
            int layers = HeightFogLayers();
            s_RoomFogEnabled = layers > 0;
            Debug.Log("SIGNALIS_VITA: height fog quality=" + s_ActiveFogQuality + " layers=" + layers);
            // The manager owns the full list, including currently inactive
            // rooms. Revisit it on preview and discard, never per frame.
            if (previous != s_ActiveFogQuality && s_SetFogMethod != null)
            {
                try { s_SetFogMethod.Invoke(null, new object[] { false }); }
                catch (Exception ex) { Debug.LogWarning("SIGNALIS_VITA: height fog refresh failed: " + ex.Message); }
            }
        }

        internal static void SaveAndApplyFogQuality(int quality)
        {
            if (!IsVita()) return;
            ApplyFogQuality(quality);
            if (s_ActiveFogQuality == s_SavedFogQuality) return;
            try
            {
                PlayerPrefs.SetInt(FogQualityPref, s_ActiveFogQuality);
                PlayerPrefs.Save();
                s_SavedFogQuality = s_ActiveFogQuality;
            }
            catch (Exception ex) { Debug.LogWarning("SIGNALIS_VITA: fog quality save failed: " + ex.Message); }
        }

        internal static void RevertFogQualityToSaved()
        {
            if (!s_FogQualityLoaded) LoadAndApplyFogQuality();
            else ApplyFogQuality(s_SavedFogQuality);
        }

        static int HeightFogLayers()
        {
            // A benchmark can force any supported layer count, including
            // zero, without changing the menu preference.
            string value = Environment.GetEnvironmentVariable("RADICAL_GAME_HEIGHT_FOG");
            if (string.IsNullOrEmpty(value)) return ActiveFogQuality;
            int n;
            return int.TryParse(value, out n) && n >= 1 && n <= 7 ? n : 0;
        }

        public static void SetHeightFogActive(GameObject go, bool active)
        {
            if (!IsVita()) { go.SetActive(active); return; }
            int layers = HeightFogLayers();
            bool show = false;
            if (layers > 0 && (go.name == "3pxHeightFog" || go.name == "4pxHeightFog"))
            {
                try
                {
                    show = PrepareHeightFog(go, layers);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("SIGNALIS_VITA: height fog disabled: " + ex.Message);
                }
            }
            go.SetActive(show);
        }

        // The manager visits imposters after the regular fog list. A room
        // can be inactive during this pass, so check the stack's own state.
        public static void SetFogImposterActive(GameObject go, bool active)
        {
            if (IsVita() && active)
            {
                Transform parent = go.transform.parent;
                Transform group = null;
                string scene = go.scene.name;
                if (parent != null)
                {
                    if ((scene == "DET_Detention" && go.name == "ImposterFog") ||
                        ((scene == "ROT_Rotfront" || scene == "LAB_Labyrinth") &&
                         go.name == "FogImposter" && parent.name == "Chunk"))
                        group = parent;
                    else if (scene == "BOS_Adler" && go.name == "Imposter")
                    {
                        if (parent.name == "Lighting Low") group = parent;
                        else if (parent.name == "Arena_Darkness") group = parent.parent;
                        else if (parent.name == "Lights" && parent.parent != null &&
                                 parent.parent.name == "Arena_RES_Carpet") group = parent.parent.parent;
                    }
                    else if (scene == "LAB_Labyrinth" && go.name == "Square" &&
                             parent.name == "Camera" && parent.parent != null && parent.parent.parent != null)
                        group = parent.parent.parent.Find("Chunk");
                }
                Transform stack = group == null ? null : group.Find("3pxHeightFog");
                if (stack != null && stack.gameObject.activeSelf && stack.GetComponent<HeightFog>() != null)
                    active = false;
            }
            go.SetActive(active);
        }

        static float BatchedFogDepth(int planes)
        {
            return planes == 19 ? 12.585059f : 12.670325f;
        }

        static int BatchedFogPlanes(GameObject go, MeshRenderer renderer)
        {
            if (!renderer.isPartOfStaticBatch) return 0;
            // The combined mesh is unreadable. Each renderer exposes the bounds
            // of its own range. These stacks are axis-aligned after baking,
            // so the two opposite corners also span the original local box.
            Bounds bounds = renderer.bounds;
            Transform tr = go.transform;
            Vector3 a = tr.InverseTransformPoint(bounds.min);
            Vector3 b = tr.InverseTransformPoint(bounds.max);
            const float tolerance = 0.002f;
            if (!(Math.Abs(Math.Abs(a.x) - 1f) < tolerance && Math.Abs(a.x + b.x) < tolerance &&
                  Math.Abs(Math.Abs(a.y) - 1f) < tolerance && Math.Abs(a.y + b.y) < tolerance))
                return 0;
            float first = Math.Min(a.z, b.z);
            float last = Math.Max(a.z, b.z);
            if (Math.Abs(first - 0.662371f) < tolerance && Math.Abs(last - BatchedFogDepth(19)) < tolerance)
                return 19;
            if (Math.Abs(first - 0.362010f) < tolerance && Math.Abs(last - BatchedFogDepth(35)) < tolerance)
                return 35;
            return 0;
        }

        static void WriteBatchedFogPlane(int planes, int plane, int i, Vector3[] vertices,
                                         Vector3[] directions, int[] triangles)
        {
            // Both source meshes start one step from the origin. Sample the
            // original depth and preserve the winding of each UV-less quad.
            float last = BatchedFogDepth(planes);
            float z = (plane + 1) * last / planes;
            int v = i * 4;
            vertices[v]     = new Vector3( 1f, -1f, z);
            vertices[v + 1] = new Vector3( 1f,  1f, z);
            vertices[v + 2] = new Vector3(-1f,  1f, z);
            vertices[v + 3] = new Vector3(-1f, -1f, z);
            for (int k = 0; k < 4; ++k) directions[v + k] = Vector3.forward;
            int t = i * 6;
            triangles[t]     = v;
            triangles[t + 1] = v + 1;
            triangles[t + 2] = v + 2;
            triangles[t + 3] = v;
            triangles[t + 4] = v + 2;
            triangles[t + 5] = v + 3;
        }

        static MeshRenderer CreateFogRenderer(GameObject go, MeshRenderer original, Mesh slices, Material tint)
        {
            // Keep the static renderer's submesh range and shared mesh intact.
            var child = new GameObject("__SignalisHeightFog");
            try
            {
                child.layer = go.layer;
                Transform tr = child.transform;
                tr.SetParent(go.transform, false);
                tr.localPosition = Vector3.zero;
                tr.localRotation = Quaternion.identity;
                tr.localScale = new Vector3(1f, 1f, 1f);
                child.AddComponent<MeshFilter>().sharedMesh = slices;
                var renderer = child.AddComponent<MeshRenderer>();
                renderer.sortingLayerID = original.sortingLayerID;
                renderer.sortingOrder = original.sortingOrder;
                renderer.shadowCastingMode = original.shadowCastingMode;
                renderer.receiveShadows = original.receiveShadows;
                renderer.sharedMaterial = tint;
                return renderer;
            }
            catch
            {
                UnityEngine.Object.Destroy(child);
                throw;
            }
        }

        static bool FogMaterialSupported(Material fade, Texture albedo)
        {
            if (!fade.IsKeywordEnabled("_ALPHABLEND_ON") ||
                fade.IsKeywordEnabled("_ALPHATEST_ON") || fade.IsKeywordEnabled("_ALPHAPREMULTIPLY_ON"))
                return false;

            string shaderName = fade.shader.name;
            string materialName = fade.name;
            if (shaderName == "Standard")
            {
                if (albedo == null)
                    return materialName == "PEN_Cryo" || materialName == "FogTest2" || materialName == "MirrorFog";
                // The white texel's alpha is 3/255. Opacity must come from _Color alone.
                return (materialName == "FHF-Neutral" || materialName == "FHF-Penrose-LowerDeck" ||
                        materialName == "FakeHeightFog-Airlock" || materialName == "FakeHeightFog-Blue" ||
                        materialName == "FakeHeightFog-test 1") &&
                       fade.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A") &&
                       albedo.name == "WhitePixel01" && albedo.width == 1 && albedo.height == 1;
            }

            // These saved Fade keywords become effective after switching the private copy to Standard.
            if (shaderName != "Shader Forge/VertexFog" || albedo == null ||
                !fade.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A")) return false;
            switch (materialName)
            {
                case "FHF-BIO":
                    return albedo.name == "WhitePixel01" && albedo.width == 1 && albedo.height == 1;
                case "LAB_lower_Fog":
                    return albedo.name == "Noise1" && albedo.width == 256 && albedo.height == 256;
                case "END_Penrose":
                    return albedo.name == "sf_noise_clouds_01" && albedo.width == 1024 && albedo.height == 1024;
                default:
                    return false;
            }
        }

        // Called only for a new owner after geometry validation. The caller must
        // reject null before assigning a mesh or material to the renderer.
        static Material CreateFogTint(Material fade)
        {
            if (fade.shader.name == "Standard") return new Material(fade);
            Shader standard = Shader.Find("Standard");
            if (standard == null) return null;
            var tint = new Material(fade);
            try
            {
                // VertexFog's compiled passes lack alpha blend variants. Retain
                // the source's Fade state and tint but omit scrolling noise on
                // these UV-less planes. Standard defaults to a white albedo.
                tint.shader = standard;
                tint.renderQueue = 3000;
                tint.SetTexture("_MainTex", null);
                if (tint.shader == standard && tint.IsKeywordEnabled("_ALPHABLEND_ON") &&
                    tint.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A")) return tint;
            }
            catch
            {
                UnityEngine.Object.Destroy(tint);
                throw;
            }
            UnityEngine.Object.Destroy(tint);
            return null;
        }

        internal static float HeightFogScatter(int layers)
        {
            // Calibrated so Low (1 slice) remains clearly visible in rooms like Surface Access
            // and Cryogenics while High (3 slices) scales smoothly without blowing out highlights.
            if (layers <= 1) return 0.32f;
            if (layers == 2) return 0.28f;
            if (layers == 3) return 0.24f;
            return 0.22f;
        }

        static bool PrepareHeightFog(GameObject go, int layers)
        {
            var renderer = go.GetComponent<MeshRenderer>();
            var filter = go.GetComponent<MeshFilter>();
            if (renderer == null || filter == null) return false;
            bool batched = renderer.isPartOfStaticBatch;
            var owner = go.GetComponent<HeightFog>();
            if (owner == null)
            {
                if (!renderer.enabled) return false;
            }
            else
            {
                if (owner.slices == null || owner.tint == null) return false;
                if (batched)
                {
                    if (renderer.enabled || owner.child == null || !owner.child.enabled ||
                        filter.sharedMesh != owner.source || renderer.sharedMaterial != owner.fade ||
                        owner.child.sharedMaterial != owner.tint ||
                        owner.child.GetComponent<MeshFilter>().sharedMesh != owner.slices) return false;
                }
                else if (!renderer.enabled || filter.sharedMesh != owner.slices ||
                         renderer.sharedMaterial != owner.tint) return false;
                if (owner.layers == layers) return true;
            }

            // Always resample the original planes and tint. Repeated changes
            // must not multiply the previous preview's opacity or scatter.
            Mesh source = owner == null ? filter.sharedMesh : owner.source;
            Material fade = owner == null ? renderer.sharedMaterial : owner.fade;
            if (source == null || fade == null || fade.shader == null ||
                !FogMaterialSupported(fade, fade.GetTexture("_MainTex"))) return false;
            Color color = fade.GetColor("_Color");
            if (!(color.a > 0 && color.a < 1)) return false;

            int planes;
            Vector3[] positions = null, normals = null;
            int[] indices = null;
            if (batched)
            {
                planes = owner == null ? BatchedFogPlanes(go, renderer) : owner.planes;
                if (planes == 0) return false;
            }
            else
            {
                if (!source.isReadable || source.subMeshCount != 1) return false;
                positions = source.vertices;
                normals = source.normals;
                indices = source.triangles;
                planes = positions.Length / 4;
                if ((planes != 19 && planes != 35 && planes != 127) ||
                    positions.Length != planes * 4 || normals.Length != positions.Length ||
                    indices.Length != planes * 6) return false;
            }

            var vertices = new Vector3[layers * 4];
            var directions = new Vector3[vertices.Length];
            var triangles = new int[layers * 6];
            for (int i = 0; i < layers; ++i)
            {
                // Midpoints of equal ranges in the authored depth order.
                int plane = (2 * i + 1) * planes / (2 * layers);
                if (batched)
                {
                    WriteBatchedFogPlane(planes, plane, i, vertices, directions, triangles);
                    continue;
                }
                int first = plane * 4;
                for (int k = 0; k < 4; ++k)
                {
                    // Exported corners differ slightly even on one plane.
                    if (Math.Abs(positions[first + k].z - positions[first].z) > 0.0001f) return false;
                    vertices[i * 4 + k] = positions[first + k];
                    directions[i * 4 + k] = normals[first + k];
                }
                for (int k = 0; k < 6; ++k)
                {
                    int corner = indices[plane * 6 + k] - first;
                    if (corner < 0 || corner >= 4) return false;
                    triangles[i * 6 + k] = i * 4 + corner;
                }
            }
            // Preserve transmission through the entire stack for SrcAlpha,
            // OneMinusSrcAlpha. Opaque scenery can still occlude each slice.
            color.a = 1f - (float)Math.Pow(1.0 - color.a, (double)planes / layers);
            // Scale scattered light by layer count so Low (1 slice) stays visible
            // while High (3 slices) avoids blowing out bright spotlight cones.
            float scatter = HeightFogScatter(layers);
            color.r *= scatter;
            color.g *= scatter;
            color.b *= scatter;
            if (owner == null)
            {
                Material tint = CreateFogTint(fade);
                if (tint == null) return false;
                owner = go.AddComponent<HeightFog>();
                owner.planes = planes;
                owner.source = source;
                owner.fade = fade;
                owner.slices = new Mesh();
                owner.tint = tint;
            }
            else
            {
                owner.layers = 0;
                owner.slices.Clear();
            }
            owner.slices.vertices = vertices;
            owner.slices.normals = directions;
            owner.slices.triangles = triangles;
            owner.tint.SetColor("_Color", color);
            if (batched)
            {
                // The combined mesh bounds are in world space and include
                // unrelated geometry. Keep this renderer in its own local box.
                float last = BatchedFogDepth(planes);
                float first = last / planes;
                owner.slices.bounds = new Bounds(new Vector3(0, 0, (first + last) * 0.5f),
                                                 new Vector3(2, 2, last - first));
                if (owner.child == null)
                    owner.child = CreateFogRenderer(go, renderer, owner.slices, owner.tint);
                renderer.enabled = false;
            }
            else
            {
                owner.slices.bounds = source.bounds;
                filter.sharedMesh = owner.slices;
                renderer.sharedMaterial = owner.tint;
            }
            owner.layers = layers;
            return true;
        }

        sealed class HeightFog : MonoBehaviour
        {
            public Mesh source, slices;
            public Material fade, tint;
            public MeshRenderer child;
            public int planes, layers;

            void OnDestroy()
            {
                if (child != null) UnityEngine.Object.Destroy(child.gameObject);
                if (slices != null) UnityEngine.Object.Destroy(slices);
                if (tint != null) UnityEngine.Object.Destroy(tint);
            }
        }

        // The main camera uses VolumetricFogPosT, not RenderSettings fog.
        // Reuse a single blit shader without starting the depth/noise controllers.
        sealed class RoomAtmosphere : MonoBehaviour
        {
            Material _material;
            Behaviour _overlay;
            Color _tint;
            float _visibility;

            public void Configure(Color tint)
            {
                if (_material == null)
                {
                    Shader shader = Shader.Find("DynamicFog/Image Effect/Basic");
                    if (shader == null)
                    {
                        Debug.LogWarning("SIGNALIS_VITA: room fog shader unavailable");
                        enabled = false;
                        return;
                    }
                    _material = new Material(shader);
                }
                Type overlay = FindGameType("UnityStandardAssets.ImageEffects.ScreenOverlay");
                _overlay = overlay == null ? null : gameObject.GetComponent(overlay) as Behaviour;
                if (_overlay != null) EnsureOverlayIntensity(overlay);
                _tint = tint;
                _visibility = -1f;
                enabled = true;
            }

            void OnRenderImage(RenderTexture source, RenderTexture destination)
            {
                if (_material == null)
                {
                    Graphics.Blit(source, destination);
                    return;
                }

                // MainFader's overlay has already darkened the source. Fade the
                // additive haze with it, preserving the shaft width in alpha.
                float intensity = 0f;
                if (_overlay != null && _overlay.enabled && s_OverlayIntensityField != null)
                    intensity = (float)s_OverlayIntensityField.GetValue(_overlay);
                if (intensity >= 0.999f)
                {
                    Graphics.Blit(source, destination);
                    return;
                }
                float visibility = Mathf.Clamp01(1f - intensity);
                if (visibility != _visibility)
                {
                    _material.SetColor("_FogColor", new Color(_tint.r * visibility, _tint.g * visibility,
                                                            _tint.b * visibility, _tint.a));
                    _visibility = visibility;
                }
                Graphics.Blit(source, destination, _material, 0);
            }

            void OnDestroy()
            {
                if (_material != null) UnityEngine.Object.Destroy(_material);
            }
        }

        // Syncs EKGCam with Inventory Camera, keeps merged/killed cameras and PixelPerfectCameras disabled,
        // and throttles all decorative in-world CRT/TV monitor cameras.
        sealed class VitaCameraMonitor : MonoBehaviour
        {
            Camera _roomCamera;
            Component _lastRoom;
            FieldInfo _currentRoom;
            RoomAtmosphere _atmosphere;
            bool _lastFogEnabled;

            void SyncAtmosphere()
            {
                if (_roomCamera == null || _currentRoom == null) return;
                Component room = _currentRoom.GetValue(null) as Component;
                if (object.ReferenceEquals(room, _lastRoom) && _lastFogEnabled == s_RoomFogEnabled) return;
                _lastRoom = room;
                _lastFogEnabled = s_RoomFogEnabled;
                if (_atmosphere != null) _atmosphere.enabled = false;
                if (room == null || !s_RoomFogEnabled) return;

                // Both scenes have RenderSettings.fog off. Approximate the warm
                // spot-lit mist only in the two verified room/scene pairs.
                string scene = room.gameObject.scene.name;
                Color tint;
                if (scene == "BOS_Adler" && room.gameObject.name == "Arena")
                    tint = new Color(0.31f, 0.18f, 0.08f, 1.65f);
                else if (scene == "LAB_Labyrinth" && room.gameObject.name == "Sacrifice")
                    tint = new Color(0.17f, 0.09f, 0.015f, 7f);
                else return;
                if (_atmosphere == null)
                    _atmosphere = _roomCamera.gameObject.AddComponent<RoomAtmosphere>();
                _atmosphere.Configure(tint);
            }

            Camera _invCam;
            Camera _ekgCam;
            Camera _itemCam;
            Camera _mapCam;
            float _mapDepth;
            bool _mapRequested, _mapMoved;
            Transform _invMask, _radioMask, _boxMask;
            FieldInfo _inspectField, _dialogItemField;
            bool _itemSuppressed;
            RenderTexture _emptyItemTarget;
            int _screen;
            Camera _inventoryOutput;
            Camera[] _worldCams;
            bool[] _suppressed;
            Component _inventory;
            Behaviour _inventoryFade;
            bool _fadeSuppressed;
            GameObject _inventoryCanvas;
            FieldInfo _openField, _screenField;
            bool _covered;
            PauseCover _pause;

            // Native resolution renders the world and UI directly to the backbuffer.
            Camera _mainCam;
            Camera _vhsUiCam;
            Camera _uiCam;
            Camera _renderCam;
            RenderTexture _mainScreenRt;
            Camera[] _otherMainScreenCams;
            Camera[] _activeCamBuf = new Camera[16];
            bool _splitActive;
            public bool SplitActive { get { return _splitActive; } }

            // Restore partially applied changes even if native setup fails.
            bool _mutatedMainTarget;
            RenderTexture _savedMainTarget;
            bool _mutatedVhsUiTarget;
            RenderTexture _savedVhsUiTarget;
            bool _mutatedUiTarget;
            RenderTexture _savedUiTarget;
            bool _mutatedUiDepth;
            float _savedUiDepth;
            bool _mutatedUiClearFlags;
            CameraClearFlags _savedUiClearFlags;
            bool _renderCamSuppressed;

            // Fallback state bindings (PlayerState cutscene/pause + SaveManager UI panels).
            static bool s_FallbackStateLookedUp;
            static FieldInfo s_PlayerCutsceneField;
            static FieldInfo s_PlayerPausedField;
            static FieldInfo s_PlayerPauseMenuField;
            GameObject _saveUiGroup;
            GameObject _saveUiPanel;
            GameObject _saveConfirmPanel;

            struct UiCanvasEntry
            {
                public Canvas Canvas;
                public float OrigCanvasScale;
                public Component Scaler;
                public float OrigScalerScale;
                public bool NeedsRestore;
            }
            UiCanvasEntry[] _uiCanvases;
            bool _uiCanvasesScaled;

            // Canvas uses direct UnityEngine.UIModule properties (zero reflection); only optional
            // UnityEngine.UI.CanvasScaler uses guarded reflection.
            static bool s_CanvasScalerLookedUp;
            static Type s_CanvasScalerType;
            static PropertyInfo s_CanvasScalerModeProp;
            static PropertyInfo s_CanvasScalerScaleProp;

            static void EnsureFallbackStateLookups()
            {
                if (s_FallbackStateLookedUp) return;
                s_FallbackStateLookedUp = true;
                const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                Type psType = FindGameType("PlayerState");
                if (psType != null)
                {
                    s_PlayerCutsceneField = psType.GetField("cutscene", anyStatic);
                    s_PlayerPausedField = psType.GetField("paused", anyStatic);
                    s_PlayerPauseMenuField = psType.GetField("pauseMenu", anyStatic);
                }
            }

            void BindSaveUi()
            {
                _saveUiGroup = _saveUiPanel = _saveConfirmPanel = null;
                Type smType = FindGameType("SaveManager");
                if (smType == null) return;
                try
                {
                    UnityEngine.Object[] objs = Resources.FindObjectsOfTypeAll(smType);
                    for (int i = 0; i < objs.Length; i++)
                    {
                        Component sm = objs[i] as Component;
                        if (sm == null || sm.gameObject == null || !sm.gameObject.scene.IsValid()) continue;
                        FieldInfo fGroup = FindInstanceField(smType, "_saveUIGroup");
                        FieldInfo fPanel = FindInstanceField(smType, "_saveUI");
                        FieldInfo fConf = FindInstanceField(smType, "SaveConfirmation");
                        if (fGroup != null) _saveUiGroup = fGroup.GetValue(sm) as GameObject;
                        if (fPanel != null) _saveUiPanel = fPanel.GetValue(sm) as GameObject;
                        if (fConf != null) _saveConfirmPanel = fConf.GetValue(sm) as GameObject;
                        if (_saveUiGroup != null || _saveUiPanel != null || _saveConfirmPanel != null) break;
                    }
                }
                catch { }
            }

            bool IsCutsceneOrSaveUiActive()
            {
                EnsureFallbackStateLookups();
                try
                {
                    if (s_PlayerCutsceneField != null && (bool)s_PlayerCutsceneField.GetValue(null)) return true;
                    if (s_PlayerPausedField != null && (bool)s_PlayerPausedField.GetValue(null)) return true;
                    if (s_PlayerPauseMenuField != null && (bool)s_PlayerPauseMenuField.GetValue(null)) return true;
                }
                catch { }
                if ((_saveUiGroup != null && _saveUiGroup.activeInHierarchy) ||
                    (_saveUiPanel != null && _saveUiPanel.activeInHierarchy) ||
                    (_saveConfirmPanel != null && _saveConfirmPanel.activeInHierarchy))
                    return true;
                return false;
            }

            static void EnsureCanvasScalerLookups()
            {
                if (s_CanvasScalerLookedUp) return;
                s_CanvasScalerLookedUp = true;
                const BindingFlags pubInst = BindingFlags.Public | BindingFlags.Instance;
                s_CanvasScalerType = FindUnityType("UnityEngine.UI.CanvasScaler");
                if (s_CanvasScalerType != null)
                {
                    s_CanvasScalerModeProp = s_CanvasScalerType.GetProperty("uiScaleMode", pubInst);
                    s_CanvasScalerScaleProp = s_CanvasScalerType.GetProperty("scaleFactor", pubInst);
                }
            }

            void CollectUiCanvases(Camera uiCam)
            {
                // Preserve any still-unrestored entries across Rescan() so their true original
                // baseline is never overwritten with a scaled value before retry restoration succeeds.
                var pending = new System.Collections.Generic.List<UiCanvasEntry>();
                if (_uiCanvasesScaled && _uiCanvases != null)
                {
                    for (int i = 0; i < _uiCanvases.Length; i++)
                    {
                        UiCanvasEntry prev = _uiCanvases[i];
                        if (prev.NeedsRestore && prev.Canvas != null)
                            pending.Add(prev);
                    }
                }
                if (uiCam == null)
                {
                    _uiCanvases = pending.Count > 0 ? pending.ToArray() : null;
                    _uiCanvasesScaled = pending.Count > 0;
                    return;
                }
                EnsureCanvasScalerLookups();
                try
                {
                    var list = new System.Collections.Generic.List<UiCanvasEntry>(pending);
                    Canvas[] canvases = Resources.FindObjectsOfTypeAll<Canvas>();
                    for (int i = 0; i < canvases.Length; i++)
                    {
                        Canvas canvas = canvases[i];
                        if (canvas == null || canvas.gameObject == null || !canvas.gameObject.scene.IsValid()) continue;
                        if (!canvas.isRootCanvas) continue;
                        if (canvas.renderMode != RenderMode.ScreenSpaceCamera) continue;
                        if (canvas.worldCamera != uiCam) continue;

                        bool alreadyPending = false;
                        for (int p = 0; p < pending.Count; p++)
                        {
                            if (pending[p].Canvas == canvas)
                            {
                                alreadyPending = true;
                                break;
                            }
                        }
                        if (alreadyPending) continue;

                        Component scaler = null;
                        float origScalerScale = 1f;
                        if (s_CanvasScalerType != null)
                        {
                            scaler = canvas.gameObject.GetComponent(s_CanvasScalerType);
                            if (scaler != null)
                            {
                                // Leave ScaleWithScreenSize / ConstantPhysicalSize scalers untouched.
                                if (s_CanvasScalerModeProp != null &&
                                    Convert.ToInt32(s_CanvasScalerModeProp.GetValue(scaler, null)) != 0)
                                    continue;
                                if (s_CanvasScalerScaleProp != null)
                                    origScalerScale = (float)s_CanvasScalerScaleProp.GetValue(scaler, null);
                            }
                        }

                        float origCanvasScale = canvas.scaleFactor;
                        if (origCanvasScale <= 0f) origCanvasScale = 1f;
                        if (origScalerScale <= 0f) origScalerScale = 1f;
                        list.Add(new UiCanvasEntry
                        {
                            Canvas = canvas,
                            OrigCanvasScale = origCanvasScale,
                            Scaler = scaler,
                            OrigScalerScale = origScalerScale,
                            NeedsRestore = false,
                        });
                    }
                    _uiCanvases = list.ToArray();
                    _uiCanvasesScaled = pending.Count > 0;
                }
                catch
                {
                    _uiCanvases = pending.Count > 0 ? pending.ToArray() : null;
                    _uiCanvasesScaled = pending.Count > 0;
                }
            }

            void ApplyUiCanvasScale(bool scaled)
            {
                if (!scaled)
                {
                    if (!_uiCanvasesScaled) return;
                    if (_uiCanvases == null || _uiCanvases.Length == 0)
                    {
                        _uiCanvasesScaled = false;
                        return;
                    }
                    bool allRestored = true;
                    for (int i = 0; i < _uiCanvases.Length; i++)
                    {
                        UiCanvasEntry e = _uiCanvases[i];
                        if (e.Canvas == null)
                        {
                            _uiCanvases[i].NeedsRestore = false;
                            continue;
                        }
                        bool entryRestored = true;
                        if (e.Scaler != null && s_CanvasScalerScaleProp != null && s_CanvasScalerScaleProp.CanWrite)
                        {
                            try { s_CanvasScalerScaleProp.SetValue(e.Scaler, e.OrigScalerScale, null); }
                            catch { entryRestored = false; allRestored = false; }
                        }
                        try { e.Canvas.scaleFactor = e.OrigCanvasScale; }
                        catch { entryRestored = false; allRestored = false; }
                        _uiCanvases[i].NeedsRestore = !entryRestored;
                    }
                    _uiCanvasesScaled = !allRestored;
                    return;
                }
                if (_uiCanvases == null || _uiCanvases.Length == 0)
                {
                    _uiCanvasesScaled = true;
                    return;
                }
                float uiScale = 1f;
                if (Screen.width > 0 && Screen.height > 0)
                    uiScale = Mathf.Max(Mathf.Min((float)Screen.width / 640f, (float)Screen.height / 360f), 1f);
                // Mark mutated before touching entries so rollback restores partial updates if an entry throws.
                _uiCanvasesScaled = true;
                for (int i = 0; i < _uiCanvases.Length; i++)
                {
                    UiCanvasEntry e = _uiCanvases[i];
                    if (e.Canvas == null) continue;
                    _uiCanvases[i].NeedsRestore = true;
                    if (e.Scaler != null && s_CanvasScalerScaleProp != null && s_CanvasScalerScaleProp.CanWrite)
                        s_CanvasScalerScaleProp.SetValue(e.Scaler, e.OrigScalerScale * uiScale, null);
                    e.Canvas.scaleFactor = e.OrigCanvasScale * uiScale;
                }
            }

            bool AnyOtherMainScreenCamActive()
            {
                if (_mainScreenRt == null) return false;
                if (_otherMainScreenCams != null)
                {
                    for (int i = 0; i < _otherMainScreenCams.Length; i++)
                    {
                        Camera c = _otherMainScreenCams[i];
                        if (c != null && c.enabled &&
                            c.gameObject.activeInHierarchy && c.targetTexture == _mainScreenRt)
                            return true;
                    }
                }
                // Detect runtime-created or dynamically retargeted cameras targeting MainScreen
                // (zero managed allocation: reuses _activeCamBuf; Radical builds a native vector per call).
                // Includes cullingMask == 0 cameras because Radical still executes clear-only / image-effect passes.
                // Ordinary Minimap cameras target their own "Minimap" RT and remain unaffected.
                try
                {
                    int n = Camera.allCamerasCount;
                    if (n > 0)
                    {
                        if (_activeCamBuf == null || _activeCamBuf.Length < n)
                            _activeCamBuf = new Camera[n];
                        int got = Camera.GetAllCameras(_activeCamBuf);
                        for (int i = 0; i < got; i++)
                        {
                            Camera c = _activeCamBuf[i];
                            _activeCamBuf[i] = null;
                            if (c == null || c == _mainCam || c == _vhsUiCam || c == _uiCam || c == _renderCam) continue;
                            if (c.enabled && c.gameObject.activeInHierarchy && c.targetTexture == _mainScreenRt)
                                return true;
                        }
                    }
                }
                catch { }
                return false;
            }

            bool ShouldUseSplitMode(int wantMode, bool inventory)
            {
                if (wantMode != NativeRenderMode) return false;
                if (_mainCam == null || _uiCam == null || _renderCam == null || _mainScreenRt == null) return false;
                if (!_mainCam.enabled || !_mainCam.gameObject.activeInHierarchy) return false;
                if (!_uiCam.enabled || !_uiCam.gameObject.activeInHierarchy) return false;
                if (inventory) return false;
                if (_pause != null && _pause.IsMenuOpen()) return false;
                if (IsCutsceneOrSaveUiActive()) return false;
                if (AnyOtherMainScreenCamActive()) return false;
                return true;
            }

            void RollbackSplitMutations()
            {
                bool hadChanges = _splitActive || _mutatedMainTarget || _mutatedVhsUiTarget || _mutatedUiTarget ||
                                  _mutatedUiDepth || _mutatedUiClearFlags || _renderCamSuppressed || _uiCanvasesScaled;
                _splitActive = false;
                if (_mutatedMainTarget)
                {
                    try { if (_mainCam != null) _mainCam.targetTexture = _savedMainTarget; }
                    catch { }
                    _mutatedMainTarget = false;
                    _savedMainTarget = null;
                }
                if (_mutatedVhsUiTarget)
                {
                    try { if (_vhsUiCam != null) _vhsUiCam.targetTexture = _savedVhsUiTarget; }
                    catch { }
                    _mutatedVhsUiTarget = false;
                    _savedVhsUiTarget = null;
                }
                if (_mutatedUiTarget)
                {
                    try { if (_uiCam != null) _uiCam.targetTexture = _savedUiTarget; }
                    catch { }
                    _mutatedUiTarget = false;
                    _savedUiTarget = null;
                }
                if (_mutatedUiDepth)
                {
                    try { if (_uiCam != null) _uiCam.depth = _savedUiDepth; }
                    catch { }
                    _mutatedUiDepth = false;
                }
                if (_mutatedUiClearFlags)
                {
                    try { if (_uiCam != null) _uiCam.clearFlags = _savedUiClearFlags; }
                    catch { }
                    _mutatedUiClearFlags = false;
                }
                if (_renderCamSuppressed)
                {
                    try { if (_renderCam != null) _renderCam.enabled = true; }
                    catch { }
                    _renderCamSuppressed = false;
                }
                if (_uiCanvasesScaled)
                    ApplyUiCanvasScale(false);
                if (hadChanges)
                    SyncRenderCamPresentation();
            }

            void EnterSplitMode()
            {
                if (_splitActive) return;
                if (_mainCam == null || _uiCam == null || _renderCam == null || _mainScreenRt == null) return;
                try
                {
                    _savedMainTarget = _mainCam.targetTexture;
                    _mutatedMainTarget = true;
                    _mainCam.targetTexture = null;
                    if (_vhsUiCam != null)
                    {
                        _savedVhsUiTarget = _vhsUiCam.targetTexture;
                        _mutatedVhsUiTarget = true;
                        _vhsUiCam.targetTexture = null;
                        _vhsUiCam.depth = _mainCam.depth + 0.01f;
                        _vhsUiCam.clearFlags = CameraClearFlags.Depth;
                    }
                    if (_renderCam.enabled)
                    {
                        _renderCam.enabled = false;
                        _renderCamSuppressed = true;
                    }

                    if (!_mutatedUiTarget)
                    {
                        _savedUiTarget = _uiCam.targetTexture;
                        _mutatedUiTarget = true;
                    }
                    _uiCam.targetTexture = null;

                    if (!_mutatedUiDepth)
                    {
                        _savedUiDepth = _uiCam.depth;
                        _mutatedUiDepth = true;
                    }
                    _uiCam.depth = 100f;

                    if (!_mutatedUiClearFlags)
                    {
                        _savedUiClearFlags = _uiCam.clearFlags;
                        _mutatedUiClearFlags = true;
                    }
                    _uiCam.clearFlags = CameraClearFlags.Depth;

                    ApplyUiCanvasScale(true);
                    _splitActive = true;
                    SyncRenderCamPresentation();
                }
                catch
                {
                    RollbackSplitMutations();
                }
            }

            internal void OnDisplayModeChanged()
            {
                if (s_ActiveRenderMode != NativeRenderMode)
                    RollbackSplitMutations();
            }

            // The persistent UI rig owns the menu, while each level supplies its own
            // world camera. Only the merged Vita UI draws Darkneer onto MainScreen.
            sealed class PauseCover
            {
                Camera main, ui;
                Behaviour pause, blur, mainFade, uiFade;
                SpriteRenderer backdrop;
                Sprite black;
                GameObject menu, home, options, manual, quit, cutscenePause, controlsMenu, binds;
                FieldInfo cutscenePauseFlag;

                GameObject Panel(string name)
                {
                    FieldInfo field = FindInstanceField(pause.GetType(), name);
                    return field == null ? null : field.GetValue(pause) as GameObject;
                }

                static Behaviour Fade(Camera camera)
                {
                    Type type = FindGameType("MainFader");
                    if (type == null) return null;
                    Component fader = camera.GetComponent(type);
                    FieldInfo so = FindInstanceField(type, "so");
                    // Main Camera has several ScreenOverlays. Only MainFader.so
                    // tracks the transition, so taking the first one is unsafe.
                    return fader == null || so == null ? null : so.GetValue(fader) as Behaviour;
                }

                public static PauseCover Bind(Camera main, Camera ui)
                {
                    if (main == null || ui == null || ui.transform.parent == null) return null;
                    Transform root = ui.transform.parent.Find("PauseMenu");
                    Type type = FindGameType("PauseMenu");
                    Type blurType = FindGameType("CommandBufferBlur");
                    if (root == null || type == null || blurType == null) return null;
                    var cover = new PauseCover();
                    cover.main = main;
                    cover.ui = ui;
                    cover.pause = root.gameObject.GetComponent(type) as Behaviour;
                    if (cover.pause == null) return null;
                    cover.menu = cover.Panel("MenuObject");
                    if (cover.menu == null) return null;
                    Transform dark = cover.menu.transform.Find("Darkneer");
                    if (dark == null) return null;
                    cover.backdrop = dark.gameObject.GetComponent<SpriteRenderer>();
                    if (cover.backdrop == null) return null;
                    cover.black = cover.backdrop.sprite;
                    if (cover.black == null || cover.black.name != "BlackPixel") return null;
                    cover.home = cover.Panel("BaseMenu");
                    cover.options = cover.Panel("OptionsMenu");
                    cover.manual = cover.Panel("manual");
                    cover.quit = cover.Panel("areYouSure");
                    cover.cutscenePause = cover.Panel("CutscenePause");
                    cover.controlsMenu = cover.Panel("ControlsMenu");
                    cover.cutscenePauseFlag = FindInstanceField(type, "cutscenePause");
                    if (cover.options != null)
                    {
                        Transform bindsTr = cover.options.transform.Find("Binds");
                        if (bindsTr != null) cover.binds = bindsTr.gameObject;
                    }
                    cover.blur = main.GetComponent(blurType) as Behaviour;
                    cover.mainFade = Fade(main);
                    cover.uiFade = Fade(ui);
                    if (cover.mainFade == null || cover.uiFade == null) return null;
                    EnsureOverlayIntensity(cover.mainFade.GetType());
                    return cover;
                }

                static bool Active(GameObject panel)
                {
                    return panel != null && panel.activeInHierarchy;
                }

                public bool IsMenuOpen()
                {
                    if (s_RebindMenuOpen || Active(menu) || Active(options) || Active(home) || Active(manual) ||
                        Active(quit) || Active(cutscenePause) || Active(controlsMenu) || Active(binds))
                        return true;
                    if (pause != null && cutscenePauseFlag != null)
                    {
                        try { if ((bool)cutscenePauseFlag.GetValue(pause)) return true; }
                        catch { }
                    }
                    return false;
                }

                public bool IsAnyNonRebindMenuOpen()
                {
                    if (s_RebindMenuOpen || Active(controlsMenu) || Active(binds)) return false;
                    return Active(menu) || Active(options) || Active(home) || Active(manual) || Active(quit);
                }

                public bool CoversWorld()
                {
                    // Options is a sibling of MenuObject. Opening it from another
                    // screen or pausing a cutscene must never hide gameplay.
                    if (!Active(menu) || Time.timeScale != 0f || pause == null || !pause.enabled ||
                        !(Active(home) || Active(options) || Active(manual) || Active(quit) ||
                          Active(controlsMenu) || Active(binds))) return false;
                    if (main == null || ui == null || !ui.enabled || !Active(ui.gameObject) ||
                        ui.targetTexture == null || ui.targetTexture != main.targetTexture ||
                        (blur != null && blur.enabled) || backdrop == null || !backdrop.enabled ||
                        !Active(backdrop.gameObject) || (ui.cullingMask & (1 << backdrop.gameObject.layer)) == 0 ||
                        black == null || backdrop.sprite != black || backdrop.color.a != 1f) return false;
                    // The UI rig is axis-aligned. BlackPixel is 1x1 at ten pixels
                    // per unit. Allow for rounding of the two serialized centers.
                    Vector3 size = backdrop.transform.lossyScale;
                    Vector3 offset = backdrop.transform.position - ui.transform.position;
                    float height = ui.orthographicSize;
                    float aspect = ui.aspect;
                    return ui.orthographic && height > 0f && aspect > 0f && offset.z > 0f &&
                           size.x * 0.05f + 0.0001f >= height * aspect + Mathf.Abs(offset.x) &&
                           size.y * 0.05f + 0.0001f >= height + Mathf.Abs(offset.y) &&
                           mainFade != null && uiFade != null && s_OverlayIntensityField != null &&
                           (float)s_OverlayIntensityField.GetValue(mainFade) == 0f &&
                           (float)s_OverlayIntensityField.GetValue(uiFade) == 0f;
                }
            }

            void BindInventory()
            {
                _inventory = _inventoryFade = null;
                _inventoryOutput = null;
                _inventoryCanvas = null;
                _itemCam = null;
                _mapCam = null;
                _invMask = _radioMask = _boxMask = null;
                _inspectField = _dialogItemField = null;
                if (_invCam == null) return;
                Type inventory = FindGameType("InventoryBase");
                Type overlay = FindGameType("UnityStandardAssets.ImageEffects.ScreenOverlay");
                if (inventory == null || overlay == null) return;
                Transform parent = _invCam.transform.parent;
                if (parent == null) return;
                _inventory = parent.gameObject.GetComponent(inventory);
                _inventoryFade = _invCam.GetComponent(overlay) as Behaviour;
                if (_inventory == null || _inventoryFade == null) return;
                _openField = FindInstanceField(inventory, "inventoryOpen");
                _screenField = inventory.GetField("Screen", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                EnsureOverlayIntensity(overlay);
                FieldInfo output = FindInstanceField(inventory, "InventoryRenTexCam");
                FieldInfo canvas = FindInstanceField(inventory, "InventoryCanvas");
                if (output != null) _inventoryOutput = output.GetValue(_inventory) as Camera;
                if (canvas != null) _inventoryCanvas = canvas.GetValue(_inventory) as GameObject;
                if (_inventoryCanvas == null) return;
                Transform root = _inventoryCanvas.transform;
                _invMask = root.Find("Inv Mask");
                _radioMask = root.Find("Radio Diagnostics Mask");
                _boxMask = root.Find("Box Mask");
                FieldInfo item = FindInstanceField(inventory, "ItemCamera");
                if (item != null) _itemCam = item.GetValue(_inventory) as Camera;
                _inspectField = FindInstanceField(inventory, "InspectObj");
                Type dialogue = FindGameType("BlackSleekGuiSubs");
                if (dialogue != null)
                    _dialogItemField = dialogue.GetField("itemView", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                Transform ui = parent.parent;
                if (ui == null || ui.name != "UI") return;
                Transform map = ui.Find("Minimap Persistent/CameraPivot/Gimbal/Camera");
                if (map == null) return;
                _mapCam = map.gameObject.GetComponent<Camera>();
            }

            void SyncMapOrder(bool map)
            {
                // The map normally splits two MainScreen draws (RenTexCamInventory
                // at 4, Diag/Effects at 50), forcing a GXM store and reload. Keep
                // it AFTER Inventory Camera so its RawImage samples the same frame.
                if (_mapRequested == map || _mapCam == null) return;
                _mapRequested = map;
                try
                {
                    if (map)
                    {
                        if (_mapCam.targetTexture == null || _mapCam.targetTexture.name != "Minimap" ||
                            _inventoryOutput.targetTexture == null || _inventoryOutput.targetTexture.name != "MainScreen" ||
                            _invCam.depth != 0f || _inventoryOutput.depth != 4f) return;
                        _mapDepth = _mapCam.depth;
                        if (_mapDepth <= 4f || _mapDepth >= 50f) return;
                        _mapCam.depth = 2f;
                    }
                    else if (_mapMoved && _mapCam.depth == 2f)
                        _mapCam.depth = _mapDepth;
                    _mapMoved = map;
                }
                catch { }
            }

            bool InventoryCoversWorld()
            {
                if (_invCam == null || !_invCam.enabled || !_invCam.gameObject.activeInHierarchy ||
                    _inventoryOutput == null || !_inventoryOutput.enabled || !_inventoryOutput.gameObject.activeInHierarchy ||
                    _inventoryCanvas == null || !_inventoryCanvas.activeInHierarchy ||
                    _inventory == null || _inventoryFade == null || _openField == null ||
                    _screenField == null || s_OverlayIntensityField == null) return false;
                _screen = (int)_screenField.GetValue(null);
                // FadeIn finishes at zero. FadeOut raises intensity before ToggleInventory closes.
                return _screen >= 0 && _screen <= 2 && (bool)_openField.GetValue(_inventory) &&
                       (float)s_OverlayIntensityField.GetValue(_inventoryFade) == 0f;
            }

            // SlidingInventoryScreens moves 320/340-high masks 450 units apart on
            // the 360-high canvas. Screen changes at the START of the slide.
            static bool Offscreen(Transform mask)
            {
                return mask != null && Mathf.Abs(mask.localPosition.y) >= 400f;
            }

            void SyncPreviews(bool opaque)
            {
                SyncMapOrder(opaque && _screen == 0);
                bool hideEkg = false, hideItem = false;
                RenderTexture empty = null;
                if (opaque)
                {
                    try
                    {
                        bool hidden = _screen != 1 && Offscreen(_invMask) && Offscreen(_boxMask);
                        hideEkg = hidden && _screen == 0 && Offscreen(_radioMask);
                        if (_itemCam != null && (_itemCam.enabled || _itemSuppressed) &&
                            _itemCam.gameObject.activeInHierarchy && _itemCam.targetTexture != null &&
                            _dialogItemField != null && !(bool)_dialogItemField.GetValue(null))
                        {
                            hideItem = hidden;
                            // Render one clear after removing an item, including when
                            // returning from a hidden tab. Never cache a live model.
                            if (_screen == 1 && _inspectField != null &&
                                (Transform)_inspectField.GetValue(_inventory) == null)
                            {
                                empty = _itemCam.targetTexture;
                                hideItem = empty == _emptyItemTarget;
                            }
                        }
                    }
                    catch { hideEkg = hideItem = false; }
                }
                _emptyItemTarget = empty;
                bool open = _invCam != null && _invCam.enabled && _invCam.gameObject.activeInHierarchy;
                if (_ekgCam != null && _invCam != null && _ekgCam.enabled != (open && !hideEkg))
                    _ekgCam.enabled = open && !hideEkg;
                if (_itemCam != null)
                {
                    if (hideItem && _itemCam.enabled)
                    {
                        _itemCam.enabled = false;
                        _itemSuppressed = true;
                    }
                    // ToggleInventory and ResetInventory disable both cameras on
                    // close. Do not undo that write or take over dialogue previews.
                    else if (!hideItem && _itemSuppressed && open) _itemCam.enabled = true;
                }
                if (!hideItem) _itemSuppressed = false;
            }

            void SetWorldCovered(bool inventory, bool paused)
            {
                SyncPreviews(inventory);
                bool covered = inventory || paused;
                if (_worldCams == null || (!covered && !_covered)) return;
                // The inventory ScreenOverlay otherwise blits a zero-intensity
                // BlackPixel every frame. Its coroutine writes intensity even
                // while disabled, so restore it on the very first fade frame.
                if (_inventoryFade != null)
                {
                    if (inventory && _inventoryFade.enabled)
                    {
                        _inventoryFade.enabled = false;
                        _fadeSuppressed = true;
                    }
                    else if (!inventory && _fadeSuppressed) _inventoryFade.enabled = true;
                }
                if (!inventory) _fadeSuppressed = false;
                _covered = covered;
                for (int i = 0; i < _worldCams.Length; i++)
                {
                    Camera c = _worldCams[i];
                    if (c == null) continue;
                    if (covered && c.enabled && c.gameObject.activeInHierarchy)
                    {
                        _suppressed[i] = true;
                        c.enabled = false;
                    }
                    else if (!covered && _suppressed[i])
                    {
                        // ToggleInventory already owns the active camera. Never enable
                        // a camera that the monitor found disabled.
                        c.enabled = true;
                        _suppressed[i] = false;
                    }
                }
            }

            void Update()
            {
                s_Frame = Time.frameCount;
                // Quality presets or stray scripts may touch QualitySettings after sceneLoaded.
                if ((s_Frame & 31) == 0)
                {
                    if (QualitySettings.pixelLightCount > s_PixelLights)
                        QualitySettings.pixelLightCount = s_PixelLights;
                    int wantVsync = (s_ActiveFpsCap == 1) ? 2 : 1;
                    if (QualitySettings.vSyncCount != wantVsync)
                    {
                        QualitySettings.vSyncCount = wantVsync;
                        Application.targetFrameRate = -1;
                    }
                }
            }
            void OnDisable()
            {
                s_Frame = -1;
                s_NonRebindMenuOpen = false;
                RestoreFpFog();
                ResetLampFlicker();
                RollbackSplitMutations();
                ResetRenderCamPresentation();
                SetWorldCovered(false, false);
            }
            void OnDestroy()
            {
                RestoreFpFog();
                ResetLampFlicker();
            }
            Camera[] _pcCams;
            Camera[] _killedCams;
            Behaviour[] _ppcBehaviours;
            bool _initialSynced;
            int _scanCounter;

            public void Rescan()
            {
                RollbackSplitMutations();
                SetWorldCovered(false, false);
                _mapRequested = _mapMoved = false;
                _pause = null;
                _mainCam = null;
                _vhsUiCam = null;
                _uiCam = null;
                _renderCam = null;
                _mainScreenRt = null;
                _otherMainScreenCams = null;
                _saveUiGroup = _saveUiPanel = _saveConfirmPanel = null;
                Camera main = null, vhsUi = null, ui = null, renderCam = null;
                if (_atmosphere != null) _atmosphere.enabled = false;
                _roomCamera = null;
                _atmosphere = null;
                _lastRoom = null;
                var world = new System.Collections.Generic.List<Camera>();
                _invCam = null;
                _ekgCam = null;
                bool mergeVhsUi = ReadEnvInt("RADICAL_GAME_VITA_MERGE_VHS_UI", 1) != 0;
                var pcList = new System.Collections.Generic.List<Camera>();
                var killList = new System.Collections.Generic.List<Camera>();
                var ppcB = new System.Collections.Generic.List<Behaviour>();
                var otherMainScreenList = new System.Collections.Generic.List<Camera>();
                Camera[] allCams = null;

                try
                {
                    Camera[] cams = Resources.FindObjectsOfTypeAll<Camera>();
                    allCams = cams;
                    for (int i = 0; i < cams.Length; i++)
                    {
                        Camera c = cams[i];
                        if (c == null || c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                        string n = c.name;
                        if (mergeVhsUi && n == "Diag/Effects Camera" && c.transform.parent != null &&
                            c.transform.parent.name == "UI") ui = c;
                        else if (n == "Camera" && c.transform.parent != null &&
                                 c.transform.parent.name == "RenderCam") renderCam = c;
                        // Exclude cutscene, map, diagnostic, item and presentation cameras.
                        if ((n == "Main Camera" && c.transform.parent != null && c.transform.parent.name == "LocalSpace") ||
                            (n == "Enemy FX Camera" && c.transform.parent != null && c.transform.parent.name == "Main Camera"))
                        {
                            // Cutscenes can contain their own LocalSpace/Main Camera.
                            Transform rig = n == "Main Camera" ? c.transform.parent : c.transform.parent.parent;
                            if (rig != null && rig.parent != null && rig.parent.name == "Angled Camera Rig")
                            {
                                world.Add(c);
                                if (n == "Main Camera") main = c;
                                string scene = c.gameObject.scene.name;
                                if (n == "Main Camera" && (scene == "BOS_Adler" || scene == "LAB_Labyrinth"))
                                {
                                    _roomCamera = c;
                                    _atmosphere = c.GetComponent<RoomAtmosphere>();
                                    Type state = FindGameType("PlayerState");
                                    if (state != null) _currentRoom = state.GetField("currentRoom",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                                }
                            }
                        }
                        if (n == "Inventory Camera") _invCam = c;
                        else if (n == "EKGCam") _ekgCam = c;
                        else if (mergeVhsUi && n == "VHS UI")
                        {
                            // Keep VHS UI enabled as a Depth-clear Layer 23 overlay on MainScreen so
                            // world-space door/interaction indicators never depth-clip against 3D walls.
                            Transform par = c.transform.parent;
                            bool underMain = par != null && par.name == "Main Camera";
                            if (vhsUi == null || underMain)
                                vhsUi = c;
                            world.Add(c);
                        }
                        else if (n == "DistortionCam" ||
                                 (mergeVhsUi && n == "UI Overlay Camera" &&
                                  c.transform.parent != null && c.transform.parent.name == "Diag/Effects Camera") ||
                                 (n == "UICamera" && c.transform.parent != null && c.transform.parent.name == "Kolibri"))
                        {
                            c.cullingMask = 0;
                            c.enabled = false;
                            killList.Add(c);
                        }
                        else if (c.cullingMask != 0 && c.targetTexture != null)
                        {
                            string rtn = c.targetTexture.name;
                            if (rtn.StartsWith("PC", StringComparison.Ordinal) ||
                                rtn == "TinyPCScreen" ||
                                rtn == "RadioStationSmall" ||
                                rtn == "Oszilloscope")
                            {
                                pcList.Add(c);
                            }
                        }
                    }

                    // Resolve MainScreen RT and any other cameras targeting it (Inventory, Map, EventCamera*, etc.).
                    if (main != null && main.targetTexture != null && main.targetTexture.name == "MainScreen")
                        _mainScreenRt = main.targetTexture;
                    else if (ui != null && ui.targetTexture != null && ui.targetTexture.name == "MainScreen")
                        _mainScreenRt = ui.targetTexture;
                    if (mergeVhsUi && vhsUi != null)
                    {
                        RenderTexture vhsTarget = (main != null && main.targetTexture != null)
                            ? main.targetTexture
                            : _mainScreenRt;
                        if (vhsTarget != null) vhsUi.targetTexture = vhsTarget;
                        vhsUi.cullingMask = 1 << 23;
                        SetCameraClearFlagsDepth(vhsUi);
                        if (main != null) vhsUi.depth = main.depth + 0.01f;
                    }
                    if (_mainScreenRt != null && allCams != null)
                    {
                        for (int i = 0; i < allCams.Length; i++)
                        {
                            Camera c = allCams[i];
                            if (c == null || c == main || c == vhsUi || c == ui || c == renderCam || killList.Contains(c)) continue;
                            if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                            if (c.targetTexture == _mainScreenRt)
                                otherMainScreenList.Add(c);
                        }
                    }

                    // Run AdjustSize() once on PixelPerfectCamera{,Local} so orthoSize is cleanly set for the
                    // fixed Vita 640x360 RT, then disable the behaviours to skip per-frame Update/OnPreRender/OnPostRender.
                    CollectAndDisablePixelPerfect(FindGameType("PixelPerfectCamera"), ppcB);
                    CollectAndDisablePixelPerfect(FindGameType("PixelPerfectCameraLocal"), ppcB);
                }
                catch { }

                _mainCam = main;
                _vhsUiCam = vhsUi;
                _uiCam = ui;
                _renderCam = renderCam;
                _otherMainScreenCams = otherMainScreenList.ToArray();
                _worldCams = world.ToArray();
                _suppressed = new bool[_worldCams.Length];
                try { BindInventory(); }
                catch { _inventory = null; }
                CollectUiCanvases(_uiCam);
                BindSaveUi();
                try { _pause = PauseCover.Bind(main, ui); }
                catch { _pause = null; }
                _pcCams = pcList.ToArray();
                _killedCams = killList.ToArray();
                _ppcBehaviours = ppcB.ToArray();
                _initialSynced = true;
                SyncPreviews(false);
                SyncOnce();
            }

            void LateUpdate()
            {
                if (!_initialSynced)
                {
                    Rescan();
                    return;
                }
                // Check every frame, independently of the six-frame decorative camera tick.
                int wantMode = s_ActiveRenderMode;
                bool inventory = false, paused = false;
                try
                {
                    SyncAtmosphere();
                    SyncFpFog();
                    inventory = InventoryCoversWorld();
                    s_NonRebindMenuOpen = _pause != null && _pause.IsAnyNonRebindMenuOpen();
                    // Exit split mode BEFORE PauseCover.CoversWorld() when Pause/Options/Inventory/Cutscene/
                    // SaveUI/EventCam activates so Main Camera and Diag/Effects Camera both target MainScreen again.
                    if (_splitActive && !ShouldUseSplitMode(wantMode, inventory))
                        RollbackSplitMutations();
                    paused = _pause != null && _pause.CoversWorld();
                }
                catch
                {
                    // A stale scene binding must leave the world visible and
                    // let the decorative camera tick run during transitions.
                    RollbackSplitMutations();
                    inventory = paused = false;
                }
                SetWorldCovered(inventory, paused);
                try
                {
                    if (!inventory && !paused && ShouldUseSplitMode(wantMode, false))
                        EnterSplitMode();
                    else if (_splitActive || _uiCanvasesScaled)
                        RollbackSplitMutations();
                }
                catch
                {
                    RollbackSplitMutations();
                }
                try
                {
                    TickLampFlicker(_covered, _mainCam);
                }
                catch { }
                int phase = Frame % 6;
                if (phase != 0)
                {
                    // Turn decorative PC/CRT monitor cameras back off after their 10 Hz tick frame.
                    if (phase == 1 && _pcCams != null && _pcCams.Length > 0)
                    {
                        for (int i = 0; i < _pcCams.Length; i++)
                        {
                            Camera c = _pcCams[i];
                            if (c != null && c.enabled) c.enabled = false;
                        }
                    }
                    return;
                }
                if (_ekgCam == null && (_scanCounter++ & 15) == 0)
                    Rescan();
                SyncOnce();
            }

            void SyncOnce()
            {
                if (_killedCams != null)
                {
                    for (int i = 0; i < _killedCams.Length; i++)
                    {
                        Camera c = _killedCams[i];
                        if (c != null && c.enabled) c.enabled = false;
                    }
                }
                if (_ppcBehaviours != null)
                {
                    for (int i = 0; i < _ppcBehaviours.Length; i++)
                    {
                        Behaviour b = _ppcBehaviours[i];
                        if (b != null && b.enabled) b.enabled = false;
                    }
                }
                if (_pcCams != null && _pcCams.Length > 0)
                {
                    // Render decorative in-world CRT/TV monitor cameras at 10 Hz (every 6th frame).
                    bool tick = !_covered && (Frame % 6) == 0;
                    for (int i = 0; i < _pcCams.Length; i++)
                    {
                        Camera c = _pcCams[i];
                        if (c == null) continue;
                        if (c.enabled != tick) c.enabled = tick;
                    }
                }
            }
        }

        public static void FinishVitaSetup(Behaviour self, bool enemyWalk)
        {
            if (!IsVita() || self == null) return;
            if (enemyWalk)
            {
                // Start has reset both feet, their weights and the IKwalk flag.
                if (ReadEnvInt("RADICAL_GAME_VITA_ENEMY_IK", 0) != 0) return;
                Type enemy = FindGameType("EnemyController");
                if (enemy == null || !HasEnemyParent(self.transform, enemy)) return;
            }
            self.enabled = false;
        }

        static bool HasEnemyParent(Transform tr, Type enemy)
        {
            for (Transform p = tr; p != null; p = p.parent)
                if (p.GetComponent(enemy) != null) return true;
            return false;
        }

        public static void SetSlidePosition(Transform panel, Vector3 next, Vector3 previous)
        {
            if (!IsVita() || previous.x != next.x || previous.y != next.y || previous.z != next.z)
                panel.localPosition = next;
        }

        public static void PassthroughAndDisable(Behaviour self, RenderTexture src, RenderTexture dst)
        {
            if (src != null) Graphics.Blit(src, dst);
            if (self != null && self.enabled) self.enabled = false;
        }

        static int s_Frame = -1;
        static int Frame { get { return s_Frame < 0 ? Time.frameCount : s_Frame; } }

        public static bool ShouldSkipPeriodic(int period)
        {
            return IsVita() && (Frame % period) != 0;
        }

        struct Sight
        {
            public int id, frame;
            public bool visible, valid;
        }
        static readonly Sight[] s_Sight = new Sight[128];

        // Collisions only evict a result. Never use a different enemy's sight.
        public static bool TrySight(int id, out bool visible)
        {
            Sight entry = s_Sight[id & (s_Sight.Length - 1)];
            int frame = Frame;
            visible = entry.visible;
            return entry.valid && entry.id == id && (uint)(frame - entry.frame) < 4 &&
                   (frame == entry.frame || ((frame + id) & 3) != 0);
        }

        public static bool StoreSight(bool visible, int id)
        {
            if (id == 0) return visible;
            s_Sight[id & (s_Sight.Length - 1)] =
                new Sight { id = id, frame = Frame, visible = visible, valid = true };
            return visible;
        }

        public static void ForgetSight(int id)
        {
            int slot = id & (s_Sight.Length - 1);
            if (s_Sight[slot].id == id) s_Sight[slot].valid = false;
            if (s_StopBox[slot].id == id) s_StopBox[slot].valid = false;
        }

        struct StopBox
        {
            public int id, frame;
            public Vector3 center;
            public bool blocked, valid;
        }
        static readonly StopBox[] s_StopBox = new StopBox[128];

        // Stagger EnemyController::Movement's 6.4m cube stopping BoxCast to 1/3 frames per enemy
        // on Vita while the enemy has moved <= 0.20 m since its last cast. Exact pass-through on PC.
        public static bool TryStopBoxCast(int id, Vector3 center, out bool blocked)
        {
            StopBox entry = s_StopBox[id & (s_StopBox.Length - 1)];
            int frame = Frame;
            blocked = entry.blocked;
            return id != 0 && entry.valid && entry.id == id && (uint)(frame - entry.frame) < 3u &&
                   (frame == entry.frame || ((frame + id) % 3) != 0) &&
                   (center - entry.center).sqrMagnitude <= 0.04f;
        }

        public static bool StoreStopBoxCast(bool blocked, int id, Vector3 center)
        {
            if (id != 0)
                s_StopBox[id & (s_StopBox.Length - 1)] =
                    new StopBox { id = id, frame = Frame, center = center, blocked = blocked, valid = true };
            return blocked;
        }

        struct DuplicateBarsCache
        {
            public Transform[] Key;
            public float[] BarY;
            public float[] GhostY;
        }
        static readonly DuplicateBarsCache[] s_DupBarsCache = new DuplicateBarsCache[4];
        static int s_DupBarsNext;

        static DuplicateBarsCache GetOrCreateDupBarsCache(Transform[] bars, int n)
        {
            for (int i = 0; i < s_DupBarsCache.Length; i++)
            {
                if (ReferenceEquals(s_DupBarsCache[i].Key, bars) &&
                    s_DupBarsCache[i].BarY != null && s_DupBarsCache[i].BarY.Length >= n)
                    return s_DupBarsCache[i];
            }
            var entry = new DuplicateBarsCache
            {
                Key = bars,
                BarY = new float[n],
                GhostY = new float[n],
            };
            for (int i = 0; i < n; i++)
            {
                entry.BarY[i] = float.NaN;
                entry.GhostY[i] = float.NaN;
            }
            int slot = s_DupBarsNext++ & (s_DupBarsCache.Length - 1);
            s_DupBarsCache[slot] = entry;
            return entry;
        }

        // Single-pass, dirty-checked replacement for DuplicateBars::Update on Vita when the radio
        // spectrum is visible. Skips completely if the bar hierarchy is inactive; otherwise caches
        // last written bar/ghost Y scales per array so only src.localScale is read (1 icall/bar
        // instead of 3) and unchanged Transform.localScale writes are skipped.
        public static void UpdateDuplicateBars(Transform[] bars, Transform[] ghosts, Transform[] sourceBars,
                                               float scale, float ghostSpeed)
        {
            if (bars == null || ghosts == null || sourceBars == null) return;
            int n = bars.Length;
            if (ghosts.Length < n) n = ghosts.Length;
            if (sourceBars.Length < n) n = sourceBars.Length;
            if (n <= 0) return;
            for (int i = 0; i < n; i++)
            {
                if (bars[i] != null)
                {
                    if (!bars[i].gameObject.activeInHierarchy) return;
                    break;
                }
            }
            DuplicateBarsCache cache = GetOrCreateDupBarsCache(bars, n);
            float[] barCache = cache.BarY;
            float[] ghostCache = cache.GhostY;
            float step = ghostSpeed * Time.unscaledDeltaTime;
            float decay = step > 0f ? step : 0f;
            for (int i = 0; i < n; i++)
            {
                Transform bar = bars[i];
                Transform ghost = ghosts[i];
                Transform src = sourceBars[i];
                if (bar == null || ghost == null || src == null) continue;
                float barY = src.localScale.y * scale;
                float prevBarY = barCache[i];
                if (prevBarY != barY)
                {
                    bar.localScale = new Vector3(1f, barY, 1f);
                    barCache[i] = barY;
                }
                float curGhostY = ghostCache[i];
                if (float.IsNaN(curGhostY))
                {
                    curGhostY = ghost.localScale.y;
                    ghostCache[i] = curGhostY;
                }
                float nextGhostY = curGhostY < barY
                    ? barY
                    : (step >= 0f && curGhostY - barY <= step ? barY : curGhostY - decay);
                if (curGhostY != nextGhostY)
                {
                    ghost.localScale = new Vector3(1f, nextGhostY, 1f);
                    ghostCache[i] = nextGhostY;
                }
            }
        }

        // Per-frame cached Time.deltaTime for hot Vita scripts (avoids repeated icalls in a frame).
        static int s_DtFrame = -1;
        static float s_DtValue;

        public static float CachedDeltaTime()
        {
            int frame = Frame;
            if (s_DtFrame != frame)
            {
                s_DtFrame = frame;
                s_DtValue = Time.deltaTime;
            }
            return s_DtValue;
        }

        // Per-instance staggered periodic skip on Vita (spreads work evenly across `period` frames).
        public static bool ShouldSkipStaggered(int instanceId, int period)
        {
            if (!IsVita() || period <= 1) return false;
            return ((Frame + instanceId) % period) != 0;
        }

        // Per-frame Transform.position cache for shared targets (e.g. AudioDistanceBased::player).
        static int s_CachedPosFrame = -1;
        static Transform s_CachedPosTr;
        static Vector3 s_CachedPosVal;

        public static Vector3 GetCachedTransformPos(Transform tr)
        {
            if (tr == null) return Vector3.zero;
            int frame = Frame;
            if (s_CachedPosFrame == frame && ReferenceEquals(s_CachedPosTr, tr))
                return s_CachedPosVal;
            Vector3 p = tr.position;
            s_CachedPosFrame = frame;
            s_CachedPosTr = tr;
            s_CachedPosVal = p;
            return p;
        }

        // Cached Transform.localPosition.y = 0 snap for EnemyController::UpdateDataBlock.
        // Replaces 3x get_transform() + 2x get_localPosition() + unconditional set_localPosition()
        // with 1 cached Transform + 1 get_localPosition() + dirty-checked write.
        public static void SnapLocalYZero(ref Transform cachedTr, Component self)
        {
            Transform tr = cachedTr;
            if (tr == null)
            {
                if (self == null) return;
                tr = self.transform;
                cachedTr = tr;
            }
            Vector3 lp = tr.localPosition;
            if (lp.y != 0f)
                tr.localPosition = new Vector3(lp.x, 0f, lp.z);
        }

        // State-cached GameObject.SetActive (0 = unknown, 1 = false, 2 = true) for EnemyController
        // owned child GameObjects (hurtbox, downedHitbox) to skip redundant SetActive icalls.
        public static void SetActiveCached(GameObject go, bool active, ref byte state)
        {
            byte want = active ? (byte)2 : (byte)1;
            if (state == want) return;
            state = want;
            if (go != null) go.SetActive(active);
        }

        // State-cached Animator.SetBool(int, bool) (0 = unknown, 1 = false, 2 = true).
        public static void SetBoolCached(Animator anim, int id, bool value, ref byte state)
        {
            byte want = value ? (byte)2 : (byte)1;
            if (state == want) return;
            state = want;
            if (anim != null) anim.SetBool(id, value);
        }

        // Dirty-check for AraNestLidUndistort::Update: returns true if reference.localRotation
        // is bit-identical to the last observed rotation (skipping eulerAngles + set_localScale).
        public static bool IsLocalRotUnchanged(ref byte valid, ref Quaternion lastRot, Transform reference)
        {
            if (reference == null) return false;
            Quaternion q = reference.localRotation;
            if (valid != 0 && q.x == lastRot.x && q.y == lastRot.y && q.z == lastRot.z && q.w == lastRot.w)
                return true;
            valid = 1;
            lastRot = q;
            return false;
        }

        // Dirty-check for AudioDistanceBased::Update FMOD parameter writes (tolerance 1e-4f).
        public static bool IsFloatUnchanged(ref byte sent, ref float lastVal, float nextVal)
        {
            if (sent != 0 && Math.Abs(nextVal - lastVal) <= 1e-4f)
                return true;
            sent = 1;
            lastVal = nextVal;
            return false;
        }

        // Dirty-check for AudioDistanceBased::Update AudioSource.volume writes (tolerance 1e-4f).
        public static void SetAudioVolumeCached(AudioSource src, float nextVal, ref byte sent, ref float lastVal)
        {
            if (sent != 0 && Math.Abs(nextVal - lastVal) <= 1e-4f)
                return;
            sent = 1;
            lastVal = nextVal;
            if (src != null) src.volume = nextVal;
        }

        // Pure-managed ZXY Euler delta quaternion matching UnityEngine.Quaternion.Euler(x, y, z)
        // in degrees, with fast single-axis paths (1 sin + 1 cos, 0 native FromEulerRad icalls).
        const float Deg2RadHalf = 0.008726646259971648f; // (pi / 180) * 0.5

        public static Quaternion EulerDegToQuaternion(float ex, float ey, float ez)
        {
            bool nx = ex != 0f, ny = ey != 0f, nz = ez != 0f;
            if (ny && !nx && !nz)
            {
                float a = ey * Deg2RadHalf;
                return new Quaternion(0f, (float)Math.Sin(a), 0f, (float)Math.Cos(a));
            }
            if (nz && !nx && !ny)
            {
                float a = ez * Deg2RadHalf;
                return new Quaternion(0f, 0f, (float)Math.Sin(a), (float)Math.Cos(a));
            }
            if (nx && !ny && !nz)
            {
                float a = ex * Deg2RadHalf;
                return new Quaternion((float)Math.Sin(a), 0f, 0f, (float)Math.Cos(a));
            }
            // Unity's Euler order is Z, then X, then Y: q = qY * qX * qZ
            float hx = ex * Deg2RadHalf;
            float hy = ey * Deg2RadHalf;
            float hz = ez * Deg2RadHalf;
            float sx = (float)Math.Sin(hx), cx = (float)Math.Cos(hx);
            float sy = (float)Math.Sin(hy), cy = (float)Math.Cos(hy);
            float sz = (float)Math.Sin(hz), cz = (float)Math.Cos(hz);
            return new Quaternion(
                cy * sx * cz + sy * cx * sz,
                sy * cx * cz - cy * sx * sz,
                cy * cx * sz - sy * sx * cz,
                cy * cx * cz + sy * sx * sz);
        }

        // Vita replacement for AutoRotate::Update: caches Transform and per-frame deltaTime,
        // skips zero-rotation instances, and avoids Quaternion.Internal_FromEulerRad_Injected.
        public static void AutoRotateUpdate(ref Transform cachedTr, Component self, Vector3 rotation, bool world)
        {
            if (rotation.x == 0f && rotation.y == 0f && rotation.z == 0f) return;
            float dt = CachedDeltaTime();
            if (dt == 0f) return;
            Transform tr = cachedTr;
            if (tr == null)
            {
                if (self == null) return;
                tr = self.transform;
                cachedTr = tr;
            }
            Quaternion dq = EulerDegToQuaternion(rotation.x * dt, rotation.y * dt, rotation.z * dt);
            if (!world)
                tr.localRotation = tr.localRotation * dq;
            else
                tr.rotation = dq * tr.rotation;
        }

        // Vita replacement for ImprovedAnchor::Update: 1 cached Transform + 1 get_localPosition()
        // + single dirty-checked set_localPosition() only if a locked axis actually differs.
        public static void ImprovedAnchorUpdate(ref Transform cachedTr, Component self, Vector3 offset,
                                                bool lockX, bool lockY, bool lockZ)
        {
            if (!lockX && !lockY && !lockZ) return;
            Transform tr = cachedTr;
            if (tr == null)
            {
                if (self == null) return;
                tr = self.transform;
                cachedTr = tr;
            }
            Vector3 lp = tr.localPosition;
            float nx = lockX ? offset.x : lp.x;
            float ny = lockY ? offset.y : lp.y;
            float nz = lockZ ? offset.z : lp.z;
            if (nx != lp.x || ny != lp.y || nz != lp.z)
                tr.localPosition = new Vector3(nx, ny, nz);
        }

        // Vita replacement for Anchor::Update: 1 cached Transform + dirty-checked set_localPosition().
        public static void AnchorUpdate(ref Transform cachedTr, Component self, bool anchored, ref Vector3 anchor)
        {
            Transform tr = cachedTr;
            if (tr == null)
            {
                if (self == null) return;
                tr = self.transform;
                cachedTr = tr;
            }
            Vector3 lp = tr.localPosition;
            if (!anchored)
            {
                anchor = lp;
            }
            else if (lp.x != anchor.x || lp.y != anchor.y || lp.z != anchor.z)
            {
                tr.localPosition = anchor;
            }
        }

        // Dirty-check for FMODUnity.RuntimeManager attachedInstances 3D-attribute updates on Vita.
        // Returns true when position, rotation, and velocity are unchanged since the last push,
        // skipping To3DAttributes (forward/up) and EventInstance.set3DAttributes (which dirties FmodInstance).
        public static bool IsAttachedPoseUnchanged(ref byte valid, ref Vector3 lastPos, ref Quaternion lastRot,
                                                   ref Vector3 lastVel, Transform tr, Rigidbody rb, Rigidbody2D rb2d)
        {
            if (ReferenceEquals(tr, null) || tr == null) return false;
            Vector3 p = tr.position;
            Quaternion r = tr.rotation;
            Vector3 v = Vector3.zero;
            if (!ReferenceEquals(rb, null) && rb != null)
            {
                v = rb.velocity;
            }
            else if (!ReferenceEquals(rb2d, null) && rb2d != null)
            {
                Vector2 v2 = rb2d.velocity;
                v = new Vector3(v2.x, v2.y, 0f);
            }
            if (valid != 0 &&
                p.x == lastPos.x && p.y == lastPos.y && p.z == lastPos.z &&
                r.x == lastRot.x && r.y == lastRot.y && r.z == lastRot.z && r.w == lastRot.w &&
                v.x == lastVel.x && v.y == lastVel.y && v.z == lastVel.z)
                return true;
            valid = 1;
            lastPos = p;
            lastRot = r;
            lastVel = v;
            return false;
        }

        // Cached Component.transform getter (checks Unity lifetime so destroyed wrappers refresh cleanly).
        public static Transform GetCachedTransform(ref Transform cache, Component self)
        {
            Transform tr = cache;
            if (!ReferenceEquals(tr, null) && tr != null) return tr;
            tr = self.transform;
            cache = tr;
            return tr;
        }

        // Cached GameObject.transform getter for singleton GameObjects (e.g. PlayerState.player).
        static GameObject s_CachedGo;
        static Transform s_CachedGoTr;

        public static Transform GetCachedGoTransform(GameObject go)
        {
            if (ReferenceEquals(go, null)) return go.transform;
            Transform tr = s_CachedGoTr;
            if (ReferenceEquals(go, s_CachedGo) && !ReferenceEquals(tr, null) && tr != null)
                return tr;
            tr = go.transform;
            s_CachedGo = go;
            s_CachedGoTr = tr;
            return tr;
        }

        // Dirty-checked GameObject.SetActive (avoids native SetActive churn when already in desired state).
        public static void SetActiveIfChanged(GameObject go, bool active)
        {
            if (ReferenceEquals(go, null)) { go.SetActive(active); return; }
            if (go.activeSelf != active) go.SetActive(active);
        }

        // Dirty-checked Transform.localScale write (avoids transform/physics3d dirtying when unchanged).
        public static void SetLocalScaleIfChanged(Transform tr, Vector3 scale)
        {
            if (ReferenceEquals(tr, null)) { tr.localScale = scale; return; }
            Vector3 cur = tr.localScale;
            if (cur.x != scale.x || cur.y != scale.y || cur.z != scale.z)
                tr.localScale = scale;
        }

        // Per-instance cached GetInstanceID() preserving bit-exact unchecked (Frame + id) % period parity
        // across all 2^32 int32 values (including negative IDs, 0, int.MinValue, and int.MaxValue)
        // using a single non-zero bit-32 sentinel in a long field with 1 icall per instance.
        public static bool ShouldSkipStaggeredCached(ref long cachedId, UnityEngine.Object self, int period)
        {
            if (!IsVita() || period <= 1) return false;
            long packed = cachedId;
            if (packed == 0L)
            {
                int rawId = !ReferenceEquals(self, null) ? self.GetInstanceID() : 0;
                packed = ((long)(uint)rawId) | (1L << 32);
                cachedId = packed;
            }
            int id = unchecked((int)(uint)packed);
            return (unchecked(Frame + id) % period) != 0;
        }

        // 32-entry open-addressed cache for Collider2D -> Interaction lookups inside Interactor::Update.
        // Caches only live non-null Interaction references; destroyed objects fail the Unity != null check.
        struct InterCacheEntry
        {
            public Component Key;
            public Component Value;
        }
        static readonly InterCacheEntry[] s_InterCache = new InterCacheEntry[32];

        public static bool TryGetCachedInteraction(Component col, out Component result)
        {
            if (!ReferenceEquals(col, null))
            {
                int idx = RuntimeHelpers.GetHashCode(col) & 31;
                if (ReferenceEquals(s_InterCache[idx].Key, col))
                {
                    Component v = s_InterCache[idx].Value;
                    if (!ReferenceEquals(v, null) && v != null)
                    {
                        result = v;
                        return true;
                    }
                    s_InterCache[idx].Key = null;
                    s_InterCache[idx].Value = null;
                }
            }
            result = null;
            return false;
        }

        public static void StoreCachedInteraction(Component col, Component value)
        {
            if (ReferenceEquals(col, null) || ReferenceEquals(value, null) || value == null) return;
            int idx = RuntimeHelpers.GetHashCode(col) & 31;
            s_InterCache[idx].Key = col;
            s_InterCache[idx].Value = value;
        }

        static void ClearManagedCaches()
        {
            s_CachedGo = null;
            s_CachedGoTr = null;
            for (int i = 0; i < s_InterCache.Length; i++)
            {
                s_InterCache[i].Key = null;
                s_InterCache[i].Value = null;
            }
            ResetRewiredIdle();
        }

        static object s_Finder;
        static int s_FinderFrame;
        static Vector3 s_FinderPosition;

        public static bool ReuseWallCheck(object finder, Vector3 position)
        {
            if (!IsVita()) return false;
            int frame = Frame;
            if (ReferenceEquals(finder, s_Finder) && (uint)(frame - s_FinderFrame) < 12 &&
                (position - s_FinderPosition).sqrMagnitude <= 0.01f) return true;
            s_Finder = finder;
            s_FinderFrame = frame;
            s_FinderPosition = position;
            return false;
        }

        static object s_MapRoom, s_MapSet, s_MapFloor, s_Coord;
        static GameObject s_MapCamera;
        static int s_MapIndex;
        static Vector3 s_MapPosition;
        static float s_CoordX, s_CoordY;

        public static bool MapIdle(int screen, int state, bool noData, GameObject camera,
                                   UnityEngine.Object room, GameObject set, UnityEngine.Object floor, int index)
        {
            if (screen != 0 || state != 3 || noData || camera == null || !camera.activeSelf ||
                room == null || set == null || floor == null)
            {
                s_MapCamera = null;
                return false;
            }
            Vector3 p = camera.transform.position;
            bool same = ReferenceEquals(camera, s_MapCamera) && ReferenceEquals(room, s_MapRoom) &&
                        ReferenceEquals(set, s_MapSet) && ReferenceEquals(floor, s_MapFloor) &&
                        index == s_MapIndex && p.x == s_MapPosition.x && p.y == s_MapPosition.y;
            s_MapCamera = camera;
            s_MapRoom = room;
            s_MapSet = set;
            s_MapFloor = floor;
            s_MapIndex = index;
            s_MapPosition = p;
            return same;
        }

        public static bool CoordinatesUnchanged(object label, float x, float y)
        {
            if (!IsVita()) return false;
            if (ReferenceEquals(label, s_Coord) && x == s_CoordX && y == s_CoordY) return true;
            s_Coord = label;
            s_CoordX = x;
            s_CoordY = y;
            return false;
        }

        // Keep both clocks per component. Only carry a skipped sample into the
        // immediately following frame, never across a gap in updates.
        public static bool HalfRate(ref int pendingFrame, ref float pending, ref float pendingReal,
                                    ref float dt, ref float real)
        {
            int frame = Frame;
            if ((frame & 1) != 0)
            {
                pendingFrame = frame;
                pending = dt;
                pendingReal = real;
                return true;
            }
            if (pendingFrame == frame - 1)
            {
                dt += pending;
                real += pendingReal;
            }
            pendingFrame = 0;
            return false;
        }

        public static bool TrailHidden(Camera camera)
        {
            return camera != null && !camera.enabled && camera.name == "EKGCam";
        }

        public static void FixAtZeroUpdate(Component comp, float targetZ)
        {
            if (comp == null) return;
            Transform tr = comp.transform;
            Vector3 p = tr.position;
            float dz = p.z - targetZ;
            if (dz > 0.0001f || dz < -0.0001f)
            {
                p.z = targetZ;
                tr.position = p;
            }
            if (IsVita())
            {
                Behaviour b = comp as Behaviour;
                if (b != null) b.enabled = false;
            }
        }

        static string[] s_CachedNoRotNames;
        static int[] s_CachedNoRotHashes;

        public static bool IsNoRotationPlayerAnim(Animator anim, string[] names)
        {
            if (anim == null || names == null || names.Length == 0) return false;
            if (!object.ReferenceEquals(s_CachedNoRotNames, names))
            {
                int[] hashes = new int[names.Length];
                for (int i = 0; i < names.Length; i++)
                    hashes[i] = Animator.StringToHash("Base Layer." + names[i]);
                s_CachedNoRotHashes = hashes;
                s_CachedNoRotNames = names;
            }
            int curHash = anim.GetCurrentAnimatorStateInfo(0).fullPathHash;
            int[] arr = s_CachedNoRotHashes;
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] == curHash) return true;
            return false;
        }

        static bool s_BenchInstalled;

        static void TryInstallBenchDriver()
        {
            if (s_BenchInstalled) return;
            s_BenchInstalled = true;
            string benchScene = Environment.GetEnvironmentVariable("RADICAL_GAME_BENCH_SCENE");
            if (string.IsNullOrEmpty(benchScene))
                benchScene = Environment.GetEnvironmentVariable("SIGNALIS_BENCH_SCENE");
            if (string.IsNullOrEmpty(benchScene)) return;
            var go = new GameObject("__SignalisBenchDriver");
            UnityEngine.Object.DontDestroyOnLoad(go);
            var drv = go.AddComponent<BenchDriverBehaviour>();
            drv.TargetScene = benchScene;
            drv.TargetRoom = Environment.GetEnvironmentVariable("RADICAL_GAME_BENCH_ROOM")
                ?? Environment.GetEnvironmentVariable("SIGNALIS_BENCH_ROOM");
            if (!string.IsNullOrEmpty(drv.TargetRoom))
                drv.TargetRoom = drv.TargetRoom.Replace('_', ' ');
            drv.TargetPos = Environment.GetEnvironmentVariable("RADICAL_GAME_BENCH_POS")
                ?? Environment.GetEnvironmentVariable("SIGNALIS_BENCH_POS");
            drv.TargetDisable = Environment.GetEnvironmentVariable("RADICAL_GAME_BENCH_DISABLE");
            drv.TargetEnable = Environment.GetEnvironmentVariable("RADICAL_GAME_BENCH_ENABLE");
            drv.TargetMenu = Environment.GetEnvironmentVariable("RADICAL_GAME_BENCH_MENU");
        }

        sealed class BenchDriverBehaviour : MonoBehaviour
        {
            public string TargetScene;
            public string TargetRoom;
            public string TargetPos;
            public string TargetDisable;
            public string TargetEnable;
            public string TargetMenu;
            bool _loaded;
            bool _positioned;
            bool _menuOpened;
            int _afterLoadFrames;
            int _afterPosFrames;
            FieldInfo _hp;
            FieldInfo _inviTimer;
            int _protectedFrame = -15;
            static readonly object FullHealth = 100;
            static readonly object ProtectionSeconds = 2f;

            // Both HurtElster and HurtElsterHug test inviTimer before damage.
            // This component exists only for an explicit benchmark scene.
            void ProtectBenchmarkPlayer()
            {
                // Until the Vita monitor starts (and on desktop), protect on every tick.
                if (s_Frame >= 0 && (uint)(s_Frame - _protectedFrame) < 15) return;
                if (_hp == null)
                {
                    Type state = FindGameType("PlayerState");
                    if (state == null) return;
                    _hp = state.GetField("hp", Static);
                    _inviTimer = state.GetField("inviTimer", Static);
                }
                if (_hp != null) _hp.SetValue(null, FullHealth);
                if (_inviTimer != null) _inviTimer.SetValue(null, ProtectionSeconds);
                _protectedFrame = s_Frame;
            }

            void Update()
            {
                if (!_loaded)
                {
                    // Wait until StartupPC has run its DontDestroyOnLoad setup and switched off StartupPC.
                    if (Time.frameCount < 15) return;
                    _loaded = true;
                    Debug.Log("SIGNALIS_BENCH: loading scene '" + TargetScene + "'");
                    SceneManager.LoadScene(TargetScene);
                    return;
                }
                if (string.IsNullOrEmpty(TargetScene) ||
                    !string.Equals(SceneManager.GetActiveScene().name, TargetScene, StringComparison.OrdinalIgnoreCase))
                    return;
                ProtectBenchmarkPlayer();
                if (!_positioned)
                {
                    _afterLoadFrames++;
                    if (_afterLoadFrames < 5) return;
                    _positioned = true;
                    PositionInRoom();
                    return;
                }
                ++_afterPosFrames;
                if (_afterPosFrames == 120 && IsVita())
                {
                    int count = UnityEngine.Object.FindObjectsOfType<HeightFog>().Length;
                    Debug.Log("SIGNALIS_BENCH: height fog layers=" + HeightFogLayers() + " active=" + count +
                              " split=" + (s_CamMonitor != null && s_CamMonitor.SplitActive ? 1 : 0));
                }
                if (!_menuOpened && !string.IsNullOrEmpty(TargetMenu))
                {
                    if (_afterPosFrames < 15) return;
                    _menuOpened = true;
                    OpenRequestedMenu(TargetMenu.Trim());
                }
            }

            const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            static object Read(Component component, string field)
            {
                if (component == null) return null;
                FieldInfo f = component.GetType().GetField(field, Instance);
                return f != null ? f.GetValue(component) : null;
            }

            static void Call(Component component, string method)
            {
                if (component == null) return;
                MethodInfo m = component.GetType().GetMethod(method, Instance, null, Type.EmptyTypes, null);
                if (m != null) m.Invoke(component, null);
            }

            static int MatchName(string name, string wanted)
            {
                if (string.IsNullOrEmpty(name)) return 0;
                if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) return 3;
                name = name.Replace('_', ' ');
                if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) return 2;
                return name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0;
            }

            GameObject FindRoom(out Component room)
            {
                // Awake detaches rooms from their original floor. A slash can also be
                // part of a real room name, so try the whole name before a path suffix.
                room = null;
                Type type = FindGameType("Room");
                string scene = SceneManager.GetActiveScene().name;
                int slash = TargetRoom.IndexOf('/');
                string leaf = slash > 0 ? TargetRoom.Substring(slash + 1) : TargetRoom;
                if (type != null)
                {
                    UnityEngine.Object[] rooms = Resources.FindObjectsOfTypeAll(type);
                    int best = 0;
                    bool bestByName = false;
                    for (int i = 0; i < rooms.Length; i++)
                    {
                        Component candidate = rooms[i] as Component;
                        if (candidate == null || candidate.gameObject == null || !candidate.gameObject.scene.IsValid() ||
                            candidate.gameObject.scene.name != scene) continue;
                        string name = candidate.gameObject.name;
                        string label = Read(candidate, "roomName") as string;
                        int byName = MatchName(name, TargetRoom);
                        int byLabel = MatchName(label, TargetRoom);
                        if (slash > 0 && byName == 0 && byLabel == 0)
                        {
                            if (MatchName(name, leaf) > 1) byName = 1;
                            if (MatchName(label, leaf) > 1) byLabel = 1;
                        }
                        // Several rooms share a map label. Prefer the GameObject on ties.
                        int score = Math.Max(byName, byLabel);
                        if (score == 0 || score < best || (score == best && (bestByName || byName < score))) continue;
                        best = score;
                        bestByName = byName == score;
                        room = candidate;
                    }
                    if (room != null) return room.gameObject;
                }

                // Some benchmark targets are scenery without a Room script.
                Transform[] all = Resources.FindObjectsOfTypeAll<Transform>();
                GameObject partial = null;
                for (int i = 0; i < all.Length; i++)
                {
                    Transform tr = all[i];
                    if (tr == null || tr.gameObject == null || !tr.gameObject.scene.IsValid() ||
                        tr.gameObject.scene.name != scene) continue;
                    int match = MatchName(tr.name, TargetRoom);
                    if (match > 1) return tr.gameObject;
                    if (slash > 0 && MatchName(tr.name, leaf) > 1)
                    {
                        for (Transform p = tr.parent; p != null; p = p.parent)
                            if (MatchName(p.name, TargetRoom.Substring(0, slash)) > 1) return tr.gameObject;
                    }
                    if (match == 1 && partial == null) partial = tr.gameObject;
                }
                return partial;
            }

            static Component FindUnder(GameObject root, string typeName)
            {
                Type type = FindGameType(typeName);
                if (type == null || root == null) return null;
                foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(type))
                {
                    Component component = obj as Component;
                    if (component == null) continue;
                    for (Transform p = component.transform; p != null; p = p.parent)
                        if (p == root.transform) return component;
                }
                return null;
            }

            static void StopCutscenes(bool roomEntry)
            {
                Type type = FindGameType("CutsceneManager");
                if (type == null) return;
                foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(type))
                {
                    MonoBehaviour manager = obj as MonoBehaviour;
                    if (manager == null || !manager.gameObject.activeInHierarchy || Read(manager, "cutscene") == null) continue;
                    // The scene intro (e.g. Vineta) owns both the delayed dialogue
                    // and a coroutine enforcing gameState=cutscene. Don't dispatch
                    // its completion events into a different room. For an intro
                    // started by EnterRoom, Skip runs the fight setup (Mynah).
                    if (roomEntry) Call(manager, "Skip");
                    else Call(manager, "StopAllCoroutines");
                    manager.gameObject.SetActive(false);
                    Debug.Log("SIGNALIS_BENCH: stopped cutscene '" + manager.name + "'");
                }
            }

            static void ActivateHierarchy(Transform tr)
            {
                for (; tr != null; tr = tr.parent)
                    if (!tr.gameObject.activeSelf) tr.gameObject.SetActive(true);
            }

            static Vector3 RoomPosition(Component room, GameObject roomGo)
            {
                Transform spawn = Read(room, "gotoSpawn") as Transform;
                Component catcher = Read(room, "cameraCatcher") as Component;
                if (catcher == null) return spawn != null ? spawn.position : roomGo.transform.position;

                // Room-local views for the combat suite. Entry doors can be a full
                // screen away from the encounter. Keep Z on the gameplay plane and
                // let the catcher clamp the view to its authored limits.
                Vector3 anchor = catcher.transform.position;
                switch (roomGo.name)
                {
                    case "Surgery Mynah": return anchor + new Vector3(12f, -13f, 0f);
                    case "STCR Dorm (Music Hater)": return anchor + new Vector3(0f, -69f, 0f);
                    case "STCR/KNCR Dorm": return anchor + new Vector3(30f, 30f, 0f);
                    case "Combat Room": return anchor + new Vector3(-10f, 0f, 0f);
                    case "Sacrifice": return anchor + new Vector3(0f, 10f, 0f);
                    case "Surgery": return anchor + new Vector3(0f, -11f, 0f);
                    case "Glass Cage Room": return anchor + new Vector3(-13f, -5f, 0f);
                    case "Arena": return anchor + new Vector3(-9f, -12f, 0f);
                }
                // Bounds include off-plane props, effects and disabled enemy meshes.
                return spawn != null ? spawn.position : anchor;
            }

            static void LightDarkRoom(GameObject player)
            {
                Component flashlight = FindUnder(player, "ElsterFlashLight");
                GameObject holder = Read(flashlight, "FlashLightHolder") as GameObject;
                if (holder == null) return;
                // Direct loading bypasses the pickup. Use the player's light rig
                // without granting inventory or switching on the enemy detection
                // cone (its Vector25.Angle is unrecovered). The VLB beam also has
                // an unrecovered Start, independent of the actual Unity lights.
                foreach (Behaviour effect in holder.GetComponentsInChildren<Behaviour>(true))
                    if (effect != null && effect.GetType().FullName == "VLB.VolumetricLightBeam") effect.enabled = false;
                holder.SetActive(true);
                Debug.Log("SIGNALIS_BENCH: enabled player flashlight");
            }

            static void SetPlayState(Type state)
            {
                if (state == null) return;
                FieldInfo gs = state.GetField("gameState", Static);
                if (gs == null) return;
                gs.SetValue(null, gs.FieldType.IsEnum ? Enum.ToObject(gs.FieldType, 0) : (object)0);
            }

            static void Warp(GameObject roomGo, Component room, Vector3 target)
            {
                Type state = FindGameType("PlayerState");
                FieldInfo current = state != null ? state.GetField("currentRoom", Static) : null;
                Component old = current != null ? (current.GetValue(null) as Component) : null;
                if (roomGo != null)
                {
                    StopCutscenes(false);
                    ActivateHierarchy(roomGo.transform);
                }
                if (room != null && old != room)
                {
                    if (old != null)
                    {
                        Call(old, "LeaveRoom");
                        // LeaveRoom normally delays unloading for two seconds. A
                        // paused benchmark would otherwise keep the old chunk.
                        MethodInfo setChunk = old.GetType().GetMethod("SetChunkStatus", Instance, null, new Type[] { typeof(bool) }, null);
                        if (setChunk != null) setChunk.Invoke(old, new object[] { false });
                    }
                    // Enter before teleporting, as at a door. EnemyManager.Enter
                    // tries to reroute nearby patrols, even those with no waypoints.
                    // EnterRoom enables the chunks, calls OnEnter and registers
                    // currentRoom before dispatching the room events.
                    Behaviour catcher = Read(room, "cameraCatcher") as Behaviour;
                    if (catcher != null) { catcher.gameObject.SetActive(true); catcher.enabled = true; }
                    Call(room, "EnterRoom");
                    StopCutscenes(true);
                    if (current != null && (current.GetValue(null) as Component) != room)
                        throw new InvalidOperationException("EnterRoom did not select " + roomGo.name);
                }
                if (roomGo != null)
                {
                    Type subsType = FindGameType("BlackSleekGuiSubs");
                    MethodInfo cancelDlg = subsType != null ? subsType.GetMethod("CancelDialogue", Static, null, Type.EmptyTypes, null) : null;
                    if (cancelDlg != null) cancelDlg.Invoke(null, null);
                    Type barsType = FindGameType("BlackBars");
                    MethodInfo barsOff = barsType != null ? barsType.GetMethod("Off", Static, null, Type.EmptyTypes, null) : null;
                    if (barsOff != null) barsOff.Invoke(null, null);
                    DisableCoveringCutsceneCameras();
                }
                SetPlayState(state);
                FieldInfo camMainF = state != null ? state.GetField("cameraMain", Static) : null;
                FieldInfo camActiveF = state != null ? state.GetField("cameraActive", Static) : null;
                Camera main = camMainF != null ? (camMainF.GetValue(null) as Camera) : null;
                if (main != null)
                {
                    if (camActiveF != null) camActiveF.SetValue(null, main);
                    main.enabled = true;
                }
                FieldInfo playerF = state != null ? state.GetField("player", Static) : null;
                GameObject player = playerF != null ? (playerF.GetValue(null) as GameObject) : null;
                if (player == null)
                {
                    Type pcType = FindGameType("PlayerController8") ?? FindGameType("PlayerControl");
                    Component controller = pcType != null ? UnityEngine.Object.FindObjectOfType(pcType) as Component : null;
                    if (controller != null) player = controller.gameObject;
                }
                if (player != null)
                {
                    Vector3 delta = target - player.transform.position;
                    player.transform.position = target;
                    if (room == null && main != null) main.transform.position += delta;
                    Debug.Log("SIGNALIS_BENCH: moved player '" + player.name + "' to " + target);
                }
                if (room != null)
                {
                    // Focus moves the pivot used by AngledCamControl. Its child
                    // Enemy FX camera follows automatically in LateUpdate.
                    Call(room, "FocusRoom");
                    if (FindUnder(roomGo, "DarknessInteraction") != null) LightDarkRoom(player);
                    Component boss = FindUnder(roomGo, "END_Boss");
                    // Show Falke in her opening stance. Forcing StartBattle here
                    // calls the unrecovered Vector25.Angle from FaceElster.
                    if (boss != null) boss.gameObject.SetActive(true);
                }
                Type faderType = FindGameType("MainFader");
                if (main != null && faderType != null) Call(main.GetComponent(faderType), "FadeIn");
            }

            void PositionInRoom()
            {
                try
                {
                    Vector3 target = Vector3.zero;
                    bool hasTarget = false;

                    if (!string.IsNullOrEmpty(TargetPos))
                    {
                        string[] parts = TargetPos.Split(',');
                        float px, py, pz;
                        if (parts.Length == 3 &&
                            float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out px) &&
                            float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out py) &&
                            float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out pz))
                        {
                            target = new Vector3(px, py, pz);
                            hasTarget = true;
                        }
                    }

                    GameObject roomGo = null;
                    Component room = null;
                    if (!string.IsNullOrEmpty(TargetRoom))
                    {
                        roomGo = FindRoom(out room);
                        if (roomGo == null)
                            Debug.Log("SIGNALIS_BENCH: room '" + TargetRoom + "' not found in scene '" + TargetScene + "'");
                        else if (!hasTarget)
                        {
                            target = RoomPosition(room, roomGo);
                            hasTarget = true;
                        }
                    }
                    if (hasTarget)
                    {
                        Warp(roomGo, room, target);
                        if (roomGo != null)
                            Debug.Log("SIGNALIS_BENCH: activated room '" + roomGo.name + "' (RoomComp=" + (room != null) + ") at (" +
                                      target.x.ToString("F1") + "," + target.y.ToString("F1") + "," + target.z.ToString("F1") + ")");
                    }

                    if (!string.IsNullOrEmpty(TargetDisable))
                    {
                        string[] names = TargetDisable.Split(',');
                        Transform[] all = Resources.FindObjectsOfTypeAll<Transform>();
                        for (int n = 0; n < names.Length; n++)
                        {
                            string want = names[n].Trim();
                            if (want.Length == 0) continue;
                            for (int i = 0; i < all.Length; i++)
                            {
                                Transform tr = all[i];
                                if (tr == null || tr.gameObject == null || !tr.gameObject.scene.IsValid()) continue;
                                if (string.Equals(tr.name, want, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(tr.name.Replace(' ', '_'), want.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase))
                                {
                                    tr.gameObject.SetActive(false);
                                    Debug.Log("SIGNALIS_BENCH: deactivated '" + tr.name + "'");
                                    break;
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(TargetEnable))
                    {
                        string[] names = TargetEnable.Split(',');
                        Transform[] all = Resources.FindObjectsOfTypeAll<Transform>();
                        for (int n = 0; n < names.Length; n++)
                        {
                            string want = names[n].Trim();
                            if (want.Length == 0) continue;
                            for (int i = 0; i < all.Length; i++)
                            {
                                Transform tr = all[i];
                                if (tr == null || tr.gameObject == null || !tr.gameObject.scene.IsValid()) continue;
                                if (string.Equals(tr.name, want, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(tr.name.Replace(' ', '_'), want.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase))
                                {
                                    ActivateHierarchy(tr);
                                    Debug.Log("SIGNALIS_BENCH: activated '" + tr.name + "'");
                                    break;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.Log("SIGNALIS_BENCH: positioning error: " + ex);
                }
            }

            static void DisableCoveringCutsceneCameras()
            {
                Camera[] cams = Resources.FindObjectsOfTypeAll<Camera>();
                for (int i = 0; i < cams.Length; i++)
                {
                    Camera c = cams[i];
                    if (c == null || c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                    if (!c.enabled || !c.gameObject.activeInHierarchy) continue;
                    bool isCutsceneCam = c.name == "Camera_full" || c.name == "Camera_1";
                    if (!isCutsceneCam)
                    {
                        for (Transform p = c.transform.parent; p != null; p = p.parent)
                        {
                            string pn = p.name;
                            if (pn.IndexOf("Cutscene", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                string.Equals(pn, "Eye Closeup", StringComparison.OrdinalIgnoreCase))
                            {
                                isCutsceneCam = true;
                                break;
                            }
                        }
                    }
                    if (isCutsceneCam)
                    {
                        c.enabled = false;
                        Debug.Log("SIGNALIS_BENCH: disabled cutscene camera '" + c.name + "'");
                    }
                }
            }

            void OpenRequestedMenu(string mode)
            {
                try
                {
                    const BindingFlags statFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    string m = mode.ToLowerInvariant();
                    if (m == "inventory" || m == "map" || m == "radio")
                    {
                        Type psType = FindGameType("PlayerState");
                        if (psType != null)
                        {
                            SetPlayState(psType);
                            FieldInfo camF = psType.GetField("cameraActive", statFlags);
                            if (camF != null && camF.GetValue(null) == null)
                            {
                                Camera[] cams = Resources.FindObjectsOfTypeAll<Camera>();
                                for (int i = 0; i < cams.Length; i++)
                                {
                                    if (cams[i] != null && cams[i].name == "Main Camera" && cams[i].gameObject.scene.IsValid())
                                    {
                                        camF.SetValue(null, cams[i]);
                                        break;
                                    }
                                }
                            }
                        }
                        if (m == "radio")
                        {
                            Type rmType = FindGameType("RadioManager");
                            if (rmType != null)
                            {
                                FieldInfo modF = rmType.GetField("moduleInstalled", statFlags);
                                if (modF != null) modF.SetValue(null, true);
                                FieldInfo tunF = rmType.GetField("tuner", statFlags);
                                if (tunF != null) tunF.SetValue(null, true);
                            }
                        }
                        Type invType = FindGameType("InventoryBase");
                        if (invType != null)
                        {
                            Component inv = UnityEngine.Object.FindObjectOfType(invType) as Component;
                            if (inv == null)
                            {
                                UnityEngine.Object[] allInv = Resources.FindObjectsOfTypeAll(invType);
                                for (int i = 0; i < allInv.Length; i++)
                                {
                                    Component c = allInv[i] as Component;
                                    if (c != null && c.gameObject.scene.IsValid()) { inv = c; break; }
                                }
                            }
                            if (inv != null)
                            {
                                FieldInfo scrF = invType.GetField("Screen", statFlags);
                                int scrVal = (m == "map") ? 0 : (m == "radio" ? 2 : 1);
                                if (scrF != null) scrF.SetValue(null, scrVal);
                                FieldInfo oldF = invType.GetField("oldState", instFlags);
                                if (oldF != null && oldF.FieldType == typeof(int)) oldF.SetValue(inv, 0);
                                MethodInfo tog = invType.GetMethod("ToggleInventory", instFlags, null, Type.EmptyTypes, null);
                                if (tog != null) tog.Invoke(inv, null);
                                Debug.Log("SIGNALIS_BENCH: opened menu '" + m + "' (Screen=" + scrVal + ")");
                                return;
                            }
                        }
                    }
                    else if (m == "quickradio")
                    {
                        Type rmType = FindGameType("RadioManager");
                        if (rmType != null)
                        {
                            // Kolibri can power the tuner even without the module.
                            // Install the module and tune it for a live spectrum.
                            FieldInfo modF = rmType.GetField("moduleInstalled", statFlags);
                            if (modF != null) modF.SetValue(null, true);
                            FieldInfo qrF = rmType.GetField("quickRadio", statFlags);
                            if (qrF != null) qrF.SetValue(null, true);
                            FieldInfo tunF = rmType.GetField("tuner", statFlags);
                            if (tunF != null) tunF.SetValue(null, true);
                            FieldInfo instF = rmType.GetField("instance", statFlags);
                            Component radio = instF != null ? (instF.GetValue(null) as Component) : null;
                            FieldInfo freqF = rmType.GetField("_frequency", instFlags);
                            if (radio != null && freqF != null) freqF.SetValue(radio, 100f);
                            Debug.Log("SIGNALIS_BENCH: opened menu 'quickradio'");
                            return;
                        }
                    }
                    else if (m == "pause" || m == "options")
                    {
                        if (m == "options" && string.Equals(TargetScene, "MainMenu", StringComparison.OrdinalIgnoreCase))
                        {
                            Type mmType = FindGameType("NewMainMenu");
                            Component mm = mmType != null ? (UnityEngine.Object.FindObjectOfType(mmType) as Component) : null;
                            MethodInfo openOpt = mmType != null ? mmType.GetMethod("openOptions", instFlags, null, Type.EmptyTypes, null) : null;
                            if (mm != null && openOpt != null)
                            {
                                openOpt.Invoke(mm, null);
                                Debug.Log("SIGNALIS_BENCH: opened MainMenu options");
                                return;
                            }
                        }
                        Type pmType = FindGameType("PauseMenu");
                        if (pmType != null)
                        {
                            FieldInfo instF = pmType.GetField("instance", statFlags);
                            Component pm = instF != null ? (instF.GetValue(null) as Component) : null;
                            if (pm == null) pm = UnityEngine.Object.FindObjectOfType(pmType) as Component;
                            if (pm != null)
                            {
                                MethodInfo setP = pmType.GetMethod("setPause", instFlags, null, new Type[] { typeof(bool) }, null);
                                if (setP != null) setP.Invoke(pm, new object[] { true });
                                if (m == "options")
                                {
                                    FieldInfo baseF = pmType.GetField("BaseMenu", instFlags);
                                    FieldInfo optF = pmType.GetField("OptionsMenu", instFlags);
                                    GameObject baseGo = baseF != null ? (baseF.GetValue(pm) as GameObject) : null;
                                    GameObject optGo = optF != null ? (optF.GetValue(pm) as GameObject) : null;
                                    if (baseGo != null) baseGo.SetActive(false);
                                    if (optGo != null) optGo.SetActive(true);
                                }
                                Debug.Log("SIGNALIS_BENCH: opened menu '" + m + "'");
                                return;
                            }
                        }
                    }
                    Debug.Log("SIGNALIS_BENCH: could not open menu '" + m + "'");
                }
                catch (Exception ex)
                {
                    Debug.Log("SIGNALIS_BENCH: open menu '" + mode + "' err: " + ex.Message);
                }
            }
        }

        static void OnSceneUnloaded(Scene scene)
        {
            if (!IsVita()) return;
            if (!scene.IsValid())
            {
                ResetLampFlicker();
                return;
            }
            UnloadSceneLampFlicker(scene.handle);
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            ClearManagedCaches();
            if (!IsVita())
            {
                // Radical's D3D11 path has no hull/domain stages. LabRoomTest emits
                // SV_POSITION only in its domain shader. The game ships the same
                // properties on a vertex/pixel variant. Vita has its own Cg programs.
                Shader fallback = null;
                foreach (Material material in Resources.FindObjectsOfTypeAll(typeof(Material)))
                {
                    if (material == null) continue;
                    Shader shader = material.shader;
                    if (shader == null || shader.name != "Shader Forge/LabRoomTest") continue;
                    if (fallback == null)
                    {
                        fallback = Shader.Find("Shader Forge/LabRoomTestNoTess");
                        if (fallback == null)
                        {
                            Debug.LogWarning("SIGNALIS: LabRoomTestNoTess shader unavailable");
                            return;
                        }
                    }
                    material.shader = fallback;
                }
                return;
            }
            if (mode == LoadSceneMode.Single)
            {
                OnSceneChangedFpFog();
                s_AirlockSnowPs = null;
                s_AirlockSnowAccum = 0f;
                ResetLampFlicker();
            }
            else
                s_FlickerNeedsRefresh = true;
            Array.Clear(s_Sight, 0, s_Sight.Length);
            s_MapRoom = s_MapSet = s_MapFloor = s_Coord = s_Finder = null;
            s_MapCamera = null;
            ApplyQualitySettings();
            ApplyLowSpecGameToggles();
            ForcePlayStationGlyphsAndController();
            OptimizeScenePostFx(scene.name);
            EnsureCameraMonitor();
            if (s_CamMonitor != null) s_CamMonitor.Rescan();
            ResetDoorGcWatermark();
        }

        // --- Cheap Throttled Vita Lamp Flicker ---

        internal static int FlickerSceneLampCount { get { return s_SceneFlickerLamps.Count; } }
        internal static int FlickerActiveLampCount { get { return s_ActiveFlickerCount; } }
        internal static int FlickerWriteCount { get { return s_FlickerWriteCount; } }
        internal static int FlickerTickCount { get { return s_FlickerTickCount; } }

        internal static void TickLampFlickerForTest(bool worldCovered, Camera mainCam)
        {
            TickLampFlicker(worldCovered, mainCam);
        }

        internal static void ResetLampFlickerForTest()
        {
            ResetLampFlicker();
        }

        internal static void SetFlickerSeedForTest(uint seed)
        {
            s_FlickerSeed = seed;
        }

        public static void OnRoomEntered()
        {
            if (!IsVita()) return;
            s_FlickerNeedsRefresh = true;
        }

        static float NextFlickerRandom()
        {
            s_FlickerSeed = unchecked(1664525u * s_FlickerSeed + 1013904223u);
            return (s_FlickerSeed >> 8) * (1f / 16777216f);
        }

        static bool IsPhotosensitiveMode()
        {
            Func<bool> provider = PhotosensitiveModeProvider;
            if (provider != null)
            {
                try { return provider(); }
                catch { return true; }
            }
            try
            {
                if (!s_PhotoFallbackLookedUp)
                {
                    s_PhotoFallbackLookedUp = true;
                    const BindingFlags statFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    Type state = FindGameType("PlayerState");
                    if (state != null)
                        s_PhotoPlayerSettingsField = state.GetField("settings", statFlags);
                }
                if (s_PhotoPlayerSettingsField == null) return true;
                object cfg = s_PhotoPlayerSettingsField.GetValue(null);
                UnityEngine.Object uo = cfg as UnityEngine.Object;
                if (cfg == null || (!object.ReferenceEquals(uo, null) && uo == null)) return true;
                if (s_PhotoModeField == null)
                    s_PhotoModeField = FindInstanceField(cfg.GetType(), "photosensitiveMode");
                if (s_PhotoModeField == null) return true;
                return (bool)s_PhotoModeField.GetValue(cfg);
            }
            catch
            {
                return true;
            }
        }

        static readonly VitaFlickerConfig s_FlickerConfigScratch = new VitaFlickerConfig();

        static bool TryReadFlickerConfig(MonoBehaviour source, VitaFlickerConfig cfg)
        {
            cfg.Clear();
            IVitaLightFlicker typed = source as IVitaLightFlicker;
            if (typed != null)
            {
                typed.FillVitaFlickerConfig(cfg);
                return true;
            }
            try
            {
                Type t = source.GetType();
                if (!s_FlickerFallbackLookedUp)
                {
                    s_FlickerFallbackLookedUp = true;
                    s_LfLampField = FindInstanceField(t, "lamp");
                    s_LfComplexField = FindInstanceField(t, "complex");
                    s_LfHertzField = FindInstanceField(t, "flickerHertz");
                    s_LfHertzIntField = FindInstanceField(t, "HertzIntensity");
                    s_LfCurveField = FindInstanceField(t, "chanceCurve");
                    s_LfChanceTimeField = FindInstanceField(t, "chanceTime");
                    s_LfRangeField = FindInstanceField(t, "intensityRange");
                    s_LfModifierField = FindInstanceField(t, "modifier");
                }
                if (s_LfLampField == null || s_LfComplexField == null || s_LfModifierField == null)
                    return false;
                cfg.Lamp = s_LfLampField.GetValue(source) as Light;
                cfg.Complex = (bool)s_LfComplexField.GetValue(source);
                cfg.Modifier = (float)s_LfModifierField.GetValue(source);
                if (s_LfHertzField != null) cfg.Hertz = (float)s_LfHertzField.GetValue(source);
                if (s_LfHertzIntField != null) cfg.HertzIntensity = (float)s_LfHertzIntField.GetValue(source);
                if (s_LfCurveField != null) cfg.ChanceCurve = s_LfCurveField.GetValue(source) as AnimationCurve;
                if (s_LfChanceTimeField != null) cfg.ChanceTime = (float)s_LfChanceTimeField.GetValue(source);
                if (s_LfRangeField != null) cfg.IntensityRange = (Vector2)s_LfRangeField.GetValue(source);
                return true;
            }
            catch
            {
                return false;
            }
        }

        static void RestoreOwnedIntensity(FlickerLamp f)
        {
            if (f == null) return;
            Light light = f.Lamp;
            if (light != null)
            {
                if (light.intensity != f.LastWrittenIntensity)
                {
                    f.Abandoned = true;
                    return;
                }
                if (f.LastWrittenIntensity != f.OriginalIntensity)
                    light.intensity = f.OriginalIntensity;
            }
            f.LastWrittenIntensity = f.OriginalIntensity;
        }

        static void ReleaseAllActiveFlickerLamps()
        {
            for (int i = 0; i < s_ActiveFlickerCount; i++)
            {
                FlickerLamp f = s_ActiveFlickerLamps[i];
                s_ActiveFlickerLamps[i] = null;
                if (f != null)
                {
                    if (!f.Abandoned) RestoreOwnedIntensity(f);
                    f.ActiveSlot = -1;
                }
            }
            s_ActiveFlickerCount = 0;
            s_FlickerNeedsRefresh = true;
        }

        static void ResetLampFlicker()
        {
            ReleaseAllActiveFlickerLamps();
            s_SceneFlickerLamps.Clear();
            Array.Clear(s_BestCandidateBuf, 0, s_BestCandidateBuf.Length);
            s_FlickerWait = 0f;
            s_FlickerRefreshCountdown = 0;
            s_FlickerNeedsRefresh = false;
            s_FlickerSeed = DefaultFlickerSeed;
            s_FlickerWriteCount = 0;
            s_FlickerTickCount = 0;
        }

        static void UnloadSceneLampFlicker(int sceneHandle)
        {
            // Compact active slots first, restoring any live lamp belonging to the unloaded scene.
            int dstActive = 0;
            for (int i = 0; i < s_ActiveFlickerCount; i++)
            {
                FlickerLamp f = s_ActiveFlickerLamps[i];
                s_ActiveFlickerLamps[i] = null;
                if (f == null) continue;
                bool remove = f.Abandoned || f.SceneHandle == sceneHandle ||
                              f.Source == null || f.Lamp == null ||
                              f.SourceGo == null || f.LampGo == null ||
                              f.LampGo.scene.handle == sceneHandle;
                if (remove)
                {
                    if (!f.Abandoned) RestoreOwnedIntensity(f);
                    f.ActiveSlot = -1;
                }
                else
                {
                    f.ActiveSlot = dstActive;
                    s_ActiveFlickerLamps[dstActive++] = f;
                }
            }
            s_ActiveFlickerCount = dstActive;

            for (int i = s_SceneFlickerLamps.Count - 1; i >= 0; i--)
            {
                FlickerLamp f = s_SceneFlickerLamps[i];
                if (f == null || f.Abandoned || f.SceneHandle == sceneHandle ||
                    f.Source == null || f.Lamp == null ||
                    f.SourceGo == null || f.LampGo == null ||
                    f.LampGo.scene.handle == sceneHandle)
                {
                    s_SceneFlickerLamps.RemoveAt(i);
                }
            }
            if (s_SceneFlickerLamps.Count == 0)
            {
                s_FlickerWait = 0f;
                s_FlickerRefreshCountdown = 0;
                s_FlickerNeedsRefresh = false;
            }
            else
            {
                s_FlickerNeedsRefresh = true;
            }
        }

        static int RegisterSceneFlickerSources(System.Collections.Generic.List<MonoBehaviour> sources)
        {
            if (sources == null || sources.Count == 0) return 0;
            int added = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                MonoBehaviour source = sources[i];
                if (source == null) continue;
                GameObject srcGo = source.gameObject;
                if (srcGo == null || !srcGo.scene.IsValid()) continue;

                VitaFlickerConfig cfg = s_FlickerConfigScratch;
                if (!TryReadFlickerConfig(source, cfg)) continue;
                Light light = cfg.Lamp;
                // Spot light intensity modulation incurs zero shadow-map cost on Vita (only uniforms change),
                // so allow shadowed Spot lights (e.g. Surface Access reception booth Spotlight) to flicker.
                if (light == null || (light.shadows != LightShadows.None && light.type != LightType.Spot) || light.intensity <= 0f) continue;
                GameObject lampGo = light.gameObject;
                if (lampGo == null || !lampGo.scene.IsValid()) continue;
                if (cfg.Modifier <= 0f) continue;

                // Deduplicate by Light so multiple LightFlickers on one lamp never fight.
                bool dup = false;
                for (int k = 0; k < s_SceneFlickerLamps.Count; k++)
                {
                    if (s_SceneFlickerLamps[k].Lamp == light)
                    {
                        dup = true;
                        break;
                    }
                }
                if (dup) continue;

                float hertz = 0f;
                if (cfg.Complex)
                {
                    if (cfg.ChanceCurve == null || cfg.ChanceTime <= 0f || cfg.IntensityRange.y <= 0f) continue;
                }
                else
                {
                    hertz = Mathf.Min(6f, cfg.Hertz);
                    if (hertz <= 0f || cfg.HertzIntensity == 1f) continue;
                }

                var entry = new FlickerLamp
                {
                    Source = source,
                    SourceGo = srcGo,
                    Lamp = light,
                    LampGo = lampGo,
                    LampTr = light.transform,
                    SceneHandle = srcGo.scene.handle,
                    OriginalIntensity = light.intensity,
                    LastWrittenIntensity = light.intensity,
                    Modifier = cfg.Modifier,
                    Complex = cfg.Complex,
                    Hertz = hertz,
                    Dim = cfg.HertzIntensity,
                    Curve = cfg.Complex ? cfg.ChanceCurve : null,
                    Duration = cfg.Complex ? cfg.ChanceTime : 0f,
                    Range = cfg.IntensityRange,
                    ActiveSlot = -1,
                };
                s_SceneFlickerLamps.Add(entry);
                added++;
            }
            if (added > 0)
            {
                s_FlickerNeedsRefresh = true;
                s_FlickerRefreshCountdown = 0;
            }
            return added;
        }

        static bool IsLampEligibleNow(FlickerLamp f)
        {
            if (f == null || f.Abandoned) return false;
            if (f.Source == null || f.Lamp == null || f.SourceGo == null || f.LampGo == null) return false;
            if (!f.SourceGo.activeInHierarchy || !f.Lamp.enabled || !f.LampGo.activeInHierarchy) return false;
            if (f.Lamp.shadows != LightShadows.None && f.Lamp.type != LightType.Spot) return false;
            return true;
        }

        static bool IsLampVisibleToCamera(FlickerLamp f, Camera cam, out float score)
        {
            score = 0f;
            if (cam == null || f.LampTr == null || f.Lamp == null) return true;
            Vector3 pos = f.LampTr.position;
            Vector3 vp = cam.WorldToViewportPoint(pos);
            float range = f.Lamp.range;
            if (range < 0f) range = 0f;
            if (!cam.orthographic)
            {
                if (vp.z < -range) return false;
                if (cam.transform != null)
                {
                    float d2 = (pos - cam.transform.position).sqrMagnitude;
                    float r2 = range * range;
                    if (d2 <= r2)
                    {
                        score = 1f + (r2 > 0.0001f ? d2 / r2 : 0f);
                        return true;
                    }
                }
                if (vp.z <= 0.01f) return false;
            }
            else if (vp.z < -range)
            {
                return false;
            }

            float marginX = 0.35f;
            float marginY = 0.35f;
            if (cam.orthographic)
            {
                float halfH = cam.orthographicSize;
                float aspect = cam.aspect > 0.01f ? cam.aspect : (16f / 9f);
                if (halfH > 0.01f)
                {
                    float halfW = halfH * aspect;
                    marginX = Mathf.Clamp(range / (2f * halfW), 0.15f, 0.75f);
                    marginY = Mathf.Clamp(range / (2f * halfH), 0.15f, 0.75f);
                }
            }
            else if (vp.z > 0.1f)
            {
                float m = Mathf.Clamp(range / (vp.z * 1.5f), 0.2f, 0.75f);
                marginX = m;
                marginY = m;
            }
            if (vp.x < -marginX || vp.x > 1f + marginX || vp.y < -marginY || vp.y > 1f + marginY)
                return false;
            float dx = vp.x - 0.5f;
            float dy = vp.y - 0.5f;
            score = dx * dx + dy * dy;
            return true;
        }

        static void RefreshActiveFlickerLamps(Camera mainCam)
        {
            s_FlickerNeedsRefresh = false;
            s_FlickerRefreshCountdown = FlickerRefreshIntervalTicks;

            Camera viewCam = (mainCam != null && mainCam.enabled && mainCam.gameObject.activeInHierarchy)
                ? mainCam
                : Camera.main;
            if (viewCam != null && (!viewCam.enabled || !viewCam.gameObject.activeInHierarchy))
                viewCam = null;

            // 1. Validate existing active slots and release inactive/offscreen/destroyed/abandoned lamps.
            int dst = 0;
            for (int i = 0; i < s_ActiveFlickerCount; i++)
            {
                FlickerLamp f = s_ActiveFlickerLamps[i];
                s_ActiveFlickerLamps[i] = null;
                if (f == null) continue;
                float dummyScore;
                if (!IsLampEligibleNow(f) || (viewCam != null && !IsLampVisibleToCamera(f, viewCam, out dummyScore)))
                {
                    if (!f.Abandoned) RestoreOwnedIntensity(f);
                    f.ActiveSlot = -1;
                    continue;
                }
                f.ActiveSlot = dst;
                s_ActiveFlickerLamps[dst++] = f;
            }
            s_ActiveFlickerCount = dst;

            // 2. Prune destroyed/abandoned entries from the scene catalog so references never linger.
            for (int i = s_SceneFlickerLamps.Count - 1; i >= 0; i--)
            {
                FlickerLamp f = s_SceneFlickerLamps[i];
                if (f == null || f.Abandoned || f.Source == null || f.Lamp == null || f.SourceGo == null || f.LampGo == null)
                {
                    if (f != null && f.ActiveSlot >= 0)
                    {
                        f.ActiveSlot = -1;
                        s_FlickerNeedsRefresh = true;
                    }
                    s_SceneFlickerLamps.RemoveAt(i);
                }
            }

            // 3. Fill any remaining active slots with the closest visible eligible lamps.
            int freeSlots = MaxActiveFlickerLamps - s_ActiveFlickerCount;
            if (freeSlots <= 0 || s_SceneFlickerLamps.Count == 0) return;

            int bestCount = 0;
            for (int i = 0; i < s_SceneFlickerLamps.Count; i++)
            {
                FlickerLamp f = s_SceneFlickerLamps[i];
                if (f.ActiveSlot >= 0 || !IsLampEligibleNow(f)) continue;
                if (f.Lamp.intensity <= 0f) continue;
                float score = (float)i;
                if (viewCam != null && !IsLampVisibleToCamera(f, viewCam, out score)) continue;

                if (bestCount < freeSlots)
                {
                    int pos = bestCount++;
                    while (pos > 0 && score < s_BestScoreBuf[pos - 1])
                    {
                        s_BestCandidateBuf[pos] = s_BestCandidateBuf[pos - 1];
                        s_BestScoreBuf[pos] = s_BestScoreBuf[pos - 1];
                        pos--;
                    }
                    s_BestCandidateBuf[pos] = f;
                    s_BestScoreBuf[pos] = score;
                }
                else if (score < s_BestScoreBuf[bestCount - 1])
                {
                    int pos = bestCount - 1;
                    while (pos > 0 && score < s_BestScoreBuf[pos - 1])
                    {
                        s_BestCandidateBuf[pos] = s_BestCandidateBuf[pos - 1];
                        s_BestScoreBuf[pos] = s_BestScoreBuf[pos - 1];
                        pos--;
                    }
                    s_BestCandidateBuf[pos] = f;
                    s_BestScoreBuf[pos] = score;
                }
            }

            for (int i = 0; i < bestCount; i++)
            {
                FlickerLamp f = s_BestCandidateBuf[i];
                s_BestCandidateBuf[i] = null;
                if (f == null || f.Lamp == null || f.Abandoned) continue;
                // If an external script modified this light's intensity while released (e.g. offscreen or
                // during photosensitive mode), yield ownership permanently rather than adopting it.
                if (f.Lamp.intensity != f.LastWrittenIntensity)
                {
                    f.Abandoned = true;
                    s_FlickerNeedsRefresh = true;
                    continue;
                }
                f.OriginalIntensity = f.LastWrittenIntensity = f.Lamp.intensity;
                if (!f.PhaseInitialized)
                {
                    f.Clock = f.Complex ? 0f : (NextFlickerRandom() / f.Hertz);
                    f.Low = false;
                    f.PhaseInitialized = true;
                }
                f.ActiveSlot = s_ActiveFlickerCount;
                s_ActiveFlickerLamps[s_ActiveFlickerCount++] = f;
            }
        }

        static void TickLampFlicker(bool worldCovered, Camera mainCam)
        {
            if (s_SceneFlickerLamps.Count == 0) return;
            if (s_ActiveFlickerCount > 0 && IsPhotosensitiveMode())
            {
                ReleaseAllActiveFlickerLamps();
                return;
            }
            if (worldCovered || Time.timeScale <= 0f) return;

            float dt = CachedDeltaTime();
            if (dt <= 0f) return;
            s_FlickerWait += dt;
            if (s_FlickerWait < FlickerTickStep) return;
            s_FlickerWait -= FlickerTickStep;
            if (s_FlickerWait > FlickerTickStep) s_FlickerWait = FlickerTickStep;

            if (IsPhotosensitiveMode())
            {
                if (s_ActiveFlickerCount > 0) ReleaseAllActiveFlickerLamps();
                return;
            }

            s_FlickerTickCount++;
            if (s_FlickerNeedsRefresh || s_FlickerRefreshCountdown <= 0)
                RefreshActiveFlickerLamps(mainCam);
            else
                s_FlickerRefreshCountdown--;

            for (int i = 0; i < s_ActiveFlickerCount; i++)
            {
                FlickerLamp f = s_ActiveFlickerLamps[i];
                if (f == null || f.Abandoned) continue;
                Light light = f.Lamp;
                if (f.Source == null || light == null || f.SourceGo == null || f.LampGo == null)
                {
                    RestoreOwnedIntensity(f);
                    f.Abandoned = true;
                    s_FlickerNeedsRefresh = true;
                    continue;
                }
                if (!f.SourceGo.activeInHierarchy || !light.enabled || !f.LampGo.activeInHierarchy)
                {
                    RestoreOwnedIntensity(f);
                    s_FlickerNeedsRefresh = true;
                    continue;
                }
                // An external/scripted intensity write takes ownership without overwriting it.
                if (light.intensity != f.LastWrittenIntensity)
                {
                    f.Abandoned = true;
                    s_FlickerNeedsRefresh = true;
                    continue;
                }
                // If non-Spot shadows are enabled externally, restore owned intensity before abandoning.
                if (light.shadows != LightShadows.None && light.type != LightType.Spot)
                {
                    RestoreOwnedIntensity(f);
                    f.Abandoned = true;
                    s_FlickerNeedsRefresh = true;
                    continue;
                }

                f.Clock += FlickerTickStep;
                float target = f.OriginalIntensity;
                if (f.Complex)
                {
                    if (f.Clock >= f.Duration) f.Clock %= f.Duration;
                    float chance = f.Curve.Evaluate(f.Clock);
                    if (chance > 0f)
                    {
                        if (NextFlickerRandom() >= chance) continue;
                        target = f.Range.x + NextFlickerRandom() * (f.Range.y - f.Range.x);
                    }
                }
                else
                {
                    if (f.Clock * f.Hertz < 1f) continue;
                    f.Clock -= 1f / f.Hertz;
                    f.Low = !f.Low;
                    if (f.Low) target *= f.Dim;
                }
                target = Mathf.Max(0f, target * f.Modifier);
                if (Mathf.Abs(target - f.LastWrittenIntensity) < 0.001f) continue;
                light.intensity = f.LastWrittenIntensity = target;
                s_FlickerWriteCount++;
            }
        }

        static int ReadEnvInt(string name, int fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            int parsed;
            return !string.IsNullOrEmpty(v) && int.TryParse(v, out parsed) ? parsed : fallback;
        }

        static void ApplyQualitySettings()
        {
            try
            {
                EnforceFpsCap();
                ApplyPixelLightLimit();
                QualitySettings.shadowDistance = (float)ReadEnvInt("RADICAL_GAME_VITA_SHADOW_DIST", 35);
                if (!s_ShadowCascadesLookedUp)
                {
                    s_ShadowCascadesLookedUp = true;
                    s_ShadowCascadesProp = typeof(QualitySettings).GetProperty(
                        "shadowCascades", BindingFlags.Public | BindingFlags.Static);
                }
                if (s_ShadowCascadesProp != null && s_ShadowCascadesProp.CanWrite)
                    s_ShadowCascadesProp.SetValue(null, 0, null);
            }
            catch
            {
                // Ignore if a stripped player lacks an optional QualitySettings setter.
            }
        }

        static int s_PixelLights = 4;
        static void ApplyPixelLightLimit()
        {
            s_PixelLights = Math.Max(0, Math.Min(6, ReadEnvInt("RADICAL_GAME_VITA_PIXEL_LIGHTS", 4)));
            QualitySettings.pixelLightCount = s_PixelLights;
        }

        // Opaque reflection quality follows the live FPS cap. Leave the optional comparison
        // overrides out of the hot path and never expand the authored layer mask.
        const int MirrorActors = (1 << 17) | (1 << 18);
        const int MirrorProps = 1 << 22;
        static int s_MirrorMode = -1;
        static int s_MirrorWidth = 320;
        static int s_MirrorDivisor = 1;
        static System.Collections.Generic.Dictionary<RenderTexture, int> s_MirrorLastSeen;

        // The stock Reflections row controls fog quality here. Keep the global reflection
        // flag off and opt in only the opaque mirrors, including those outside the manager.
        public static bool MirrorEnabled(GameObject surface, bool requested)
        {
            if (!IsVita()) return requested;
            if (surface == null || ReadEnvInt("RADICAL_GAME_VITA_MIRRORS", 1) == 0) return false;
            Renderer renderer = surface.GetComponent<Renderer>();
            Material material = renderer != null ? renderer.sharedMaterial : null;
            Shader shader = material != null ? material.shader : null;
            if (shader == null || shader.name != "Custom/Mirror") return false;
            int mode = ReadEnvInt("RADICAL_GAME_VITA_MIRROR_MODE", -1);
            s_MirrorMode = mode >= 0 && mode <= 2 ? mode : -1;
            s_MirrorWidth = ReadEnvInt("RADICAL_GAME_VITA_MIRROR_WIDTH", 320) == 240 ? 240 : 320;
            int divisor = ReadEnvInt("RADICAL_GAME_VITA_MIRROR_DIVISOR", 1);
            s_MirrorDivisor = divisor >= 1 && divisor <= 4 ? divisor : 1;
            return true;
        }

        public static int MirrorDimension(int pixels)
        {
            return IsVita() ? pixels * s_MirrorWidth / 640 : pixels;
        }

        public static bool MirrorRecursion(bool requested)
        {
            return requested && !IsVita();
        }

        public static int MirrorLightLimit(int requested)
        {
            if (!IsVita()) return requested;
            bool full = s_MirrorMode >= 0 ? s_MirrorMode == 2 : ActiveFpsCap == 1;
            return full ? Math.Min(requested, QualitySettings.pixelLightCount) : 0;
        }

        public static void CaptureMirrorState(Camera mirror, out Vector3 position, out bool inverted)
        {
            position = IsVita() ? mirror.transform.position : default(Vector3);
            inverted = IsVita() && GL.invertCulling;
        }

        public static void RestoreMirrorState(Camera mirror, Vector3 position, bool inverted)
        {
            if (!IsVita()) return;
            GL.invertCulling = inverted;
            if (mirror == null) return;
            Transform plane = mirror.transform;
            Vector3 p = plane.position;
            if (p.x != position.x || p.y != position.y || p.z != position.z)
                plane.position = position;
        }

        public static bool CanRenderMirror(Camera source, Camera mirror, RenderTexture texture)
        {
            if (!IsVita()) return true;
            // Camera.Render with a missing target would draw into the screen. The authored
            // mirror camera is disabled and rendered explicitly during OnWillRenderObject.
            if (mirror == null || mirror.enabled || texture == null || mirror.targetTexture != texture ||
                source == null || source == mirror || source.targetTexture == texture || source.name != "Main Camera")
                return false;
            bool fresh = !texture.IsCreated();
            if (fresh && !texture.Create()) return false;
            if (s_MirrorDivisor == 1) return true;
            // OnWillRenderObject only runs while visible. Refresh immediately on first
            // use, after a gap or after losing the target, even on a skipped frame.
            if (s_MirrorLastSeen == null)
                s_MirrorLastSeen = new System.Collections.Generic.Dictionary<RenderTexture, int>();
            int now = Time.frameCount, last;
            bool seen = s_MirrorLastSeen.TryGetValue(texture, out last);
            s_MirrorLastSeen[texture] = now;
            return fresh || !seen || (last != now && (last != now - 1 || now % s_MirrorDivisor == 0));
        }

        public static void DrawMirror(Camera mirror, Renderer surface)
        {
            if (!IsVita()) { mirror.Render(); return; }
            if (surface == null || !surface.enabled) return;
            int mode = s_MirrorMode >= 0 ? s_MirrorMode : (ActiveFpsCap == 1 ? 2 : 1);
            int authored = mirror.cullingMask;
            int mask = mode == 2 ? authored : authored & (MirrorActors | (mode == 1 ? MirrorProps : 0));
            // The mirror and reflected geometry can share layer zero. Disable the surface
            // only if its layer is still visible to this camera during the nested render.
            bool hide = (mask & (1 << surface.gameObject.layer)) != 0;
            try
            {
                if (mask != authored) mirror.cullingMask = mask;
                if (hide) surface.enabled = false;
                mirror.Render();
            }
            finally
            {
                if (hide && surface != null) surface.enabled = true;
                if (mask != authored && mirror != null) mirror.cullingMask = authored;
            }
        }

        public static void UnbindMirror(Camera mirror, Material material, RenderTexture texture)
        {
            if (!IsVita() || texture == null) return;
            if (s_MirrorLastSeen != null) s_MirrorLastSeen.Remove(texture);
            if (mirror != null && mirror.targetTexture == texture) mirror.targetTexture = null;
            if (material != null && material.GetTexture("_MainTex") == texture)
                material.SetTexture("_MainTex", null);
        }

        internal static void ApplyLowSpecGameToggles()
        {
            try
            {
                if (!s_GameTogglesLookedUp)
                {
                    s_GameTogglesLookedUp = true;
                    const BindingFlags statFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                    Type efx = FindGameType("EnemyFXOption");
                    if (efx != null)
                    {
                        s_ComplexEnemyFxField = efx.GetField("ComplexEnemyFX", statFlags);
                        s_SetEnemyFxMethod = efx.GetMethod("setEnemyFX", statFlags);
                    }

                    Type fmm = FindGameType("FogMirrorManager");
                    if (fmm != null)
                    {
                        s_FogEnabledField = fmm.GetField("fogEnabled", statFlags);
                        s_MirrorsEnabledField = fmm.GetField("mirrorsEnabled", statFlags);
                        s_SetFogMethod = fmm.GetMethod("setFog", statFlags);
                        s_SetMirrorsMethod = fmm.GetMethod("setMirrors", statFlags);
                    }

                    Type al = FindGameType("AimLaser");
                    if (al != null)
                        s_UseDecalLaserField = al.GetField("useDecalLaser", statFlags);

                    Type sf = FindGameType("SettingsFile");
                    if (sf != null)
                    {
                        s_SettingsVeilField = sf.GetField("veil", statFlags);
                        s_SettingsFogField = sf.GetField("fog", statFlags);
                        s_SettingsMirrorField = sf.GetField("mirror", statFlags);
                        s_SettingsNoiseField = sf.GetField("noise", statFlags);
                        s_SettingsJtacField = sf.GetField("jtac", statFlags);
                    }

                    const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    Type db = FindGameType("DebugButton");
                    if (db != null)
                    {
                        s_DebugButtonType = db;
                        s_DebugGrainField = db.GetField("grain", statFlags);
                        s_DebugNoGrainField = db.GetField("nograin", instFlags);
                        s_DebugToggleGrainMethod = db.GetMethod("ToggleGrain", instFlags);
                    }
                }

                // Prevent OptionsMenu.Load() / SaveChanges() from flipping EnemyFX/Fog/Mirrors/Grain/DecalLasers back on.
                if (s_SettingsVeilField != null) s_SettingsVeilField.SetValue(null, false);
                if (s_SettingsFogField != null) s_SettingsFogField.SetValue(null, false);
                if (s_SettingsMirrorField != null) s_SettingsMirrorField.SetValue(null, false);
                if (s_SettingsNoiseField != null) s_SettingsNoiseField.SetValue(null, false);
                if (s_SettingsJtacField != null) s_SettingsJtacField.SetValue(null, false);

                // Disable actual film grain controller (DebugButton.grain + live DebugButton instances) so
                // OptionsMenu.Defaults()/SaveChanges() cannot re-enable NoiseAndGrain or save SettingsFile.noise=true.
                // Isolate failures per controller and roll back nograin if ToggleGrain() throws mid-call (since
                // ToggleGrain() flips nograin before touching invFlicker/invVHS/ppb) so subsequent controllers
                // still run and incomplete controllers remain recoverable on retry.
                if (s_DebugButtonType != null && s_DebugToggleGrainMethod != null)
                {
                    UnityEngine.Object[] dbs = null;
                    try { dbs = Resources.FindObjectsOfTypeAll(s_DebugButtonType); }
                    catch { }
                    if (dbs != null)
                    {
                        for (int i = 0; i < dbs.Length; i++)
                        {
                            object inst = dbs[i];
                            if (inst == null) continue;
                            bool prevNoGrain = false;
                            try
                            {
                                prevNoGrain = s_DebugNoGrainField != null && (bool)s_DebugNoGrainField.GetValue(inst);
                                if (!prevNoGrain)
                                    s_DebugToggleGrainMethod.Invoke(inst, null);
                            }
                            catch
                            {
                                if (!prevNoGrain && s_DebugNoGrainField != null)
                                {
                                    try { s_DebugNoGrainField.SetValue(inst, false); }
                                    catch { }
                                }
                            }
                        }
                    }
                }
                if (s_DebugGrainField != null)
                    s_DebugGrainField.SetValue(null, false);

                // Disable secondary full-scene Enemy FX Camera pass (Enemy layer renders cleanly on Main Camera).
                if (s_ComplexEnemyFxField != null)
                    s_ComplexEnemyFxField.SetValue(null, false);
                if (s_SetEnemyFxMethod != null)
                    s_SetEnemyFxMethod.Invoke(null, new object[] { false });

                // Preserve the low-spec defaults. VitaOpt filters each individual mirror separately.
                if (s_FogEnabledField != null)
                    s_FogEnabledField.SetValue(null, false);
                if (s_MirrorsEnabledField != null)
                    s_MirrorsEnabledField.SetValue(null, false);
                if (s_SetFogMethod != null)
                    s_SetFogMethod.Invoke(null, new object[] { false });
                if (s_SetMirrorsMethod != null)
                    s_SetMirrorsMethod.Invoke(null, new object[] { false });

                if (s_UseDecalLaserField != null)
                    s_UseDecalLaserField.SetValue(null, false);
            }
            catch
            {
                // Non-fatal if scene managers are not yet instantiated.
            }
        }

        static void ForcePlayStationGlyphsAndController()
        {
            try
            {
                if (!s_GlyphLookedUp)
                {
                    s_GlyphLookedUp = true;
                    const BindingFlags statFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    Type ig = FindGameType("InputGlyphs");
                    if (ig != null)
                        s_DesiredIconTypeField = ig.GetField("desiredIconType", statFlags);
                    Type ic = FindGameType("InputControl");
                    if (ic != null)
                        s_UsingControllerField = ic.GetField("usingController", statFlags);
                    Type cce = FindGameType("ControllerConnectEvent");
                    if (cce != null)
                        s_ControllerTypeField = cce.GetField("controllerType", statFlags);
                }

                // InputGlyphs.iconType: xbox = 0, ds = 1 (DualShock / PlayStation glyphs).
                if (s_DesiredIconTypeField != null)
                {
                    object dsVal = Enum.ToObject(s_DesiredIconTypeField.FieldType, 1);
                    s_DesiredIconTypeField.SetValue(null, dsVal);
                }
                if (s_UsingControllerField != null)
                {
                    s_UsingControllerField.SetValue(null, true);
                }
                // ControllerConnectEvent.ControllerType: Generic = 0, PS4 = 1.
                if (s_ControllerTypeField != null)
                {
                    object ps4Val = s_ControllerTypeField.FieldType.IsEnum
                        ? Enum.ToObject(s_ControllerTypeField.FieldType, 1)
                        : (object)1;
                    s_ControllerTypeField.SetValue(null, ps4Val);
                }
            }
            catch
            {
                // Non-fatal if game types are not yet loaded.
            }
        }

        static void DisableWaterExtraPasses(Behaviour b, Type t)
        {
            if (!s_WaterFieldsLookedUp)
            {
                s_WaterFieldsLookedUp = true;
                const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                s_WaterUseReflection = t.GetField("useReflection", instFlags);
                s_WaterUseRefractionCam = t.GetField("useRefractionCam", instFlags);
                s_WaterShowReflection = t.GetField("showReflection", instFlags);
                s_WaterEnableMask = t.GetField("enableMaskRendering", instFlags);
                s_WaterEnableShadows = t.GetField("enableShadows", instFlags);
            }
            try
            {
                if (s_WaterUseReflection != null) s_WaterUseReflection.SetValue(b, false);
                if (s_WaterUseRefractionCam != null) s_WaterUseRefractionCam.SetValue(b, false);
                if (s_WaterShowReflection != null) s_WaterShowReflection.SetValue(b, false);
                if (s_WaterEnableMask != null) s_WaterEnableMask.SetValue(b, false);
                if (s_WaterEnableShadows != null) s_WaterEnableShadows.SetValue(b, false);
            }
            catch
            {
            }
        }

        public static void SyncOverlayEnabled(Behaviour so, float intensity)
        {
            if (so == null) return;
            bool want = intensity > 0.001f;
            if (so.enabled != want) so.enabled = want;
        }

        internal static float EstimateCurveUpperBound(ParticleSystem.MinMaxCurve c)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.TwoConstants:
                    return Mathf.Max(c.constantMin, c.constantMax);
                case ParticleSystemCurveMode.Curve:
                case ParticleSystemCurveMode.TwoCurves:
                    return Mathf.Max(c.curveMultiplier, c.constantMax);
                default:
                    return c.constantMax;
            }
        }

        // Sustained-rate Vita budget for PEN_Airlock::Update()'s per-frame Snow.Emit(count) call.
        // Keeps manual + automatic emission strictly under ~90% of (maxParticles / startLifetime)
        // at both 30 FPS and 60 FPS while scaling proportionally with the game's variable count.
        internal static int ComputeAirlockEmitBudget(
            int requestedCount, float dt, int maxParticles, float startLifetime,
            float autoRateOverTime, ref float accumulator)
        {
            if (requestedCount <= 0 || maxParticles <= 0) return 0;
            if (dt <= 0f) return 0;
            if (dt > 0.1f) dt = 0.1f;
            float life = startLifetime > 0.05f ? startLifetime : 1f;
            float autoRate = autoRateOverTime > 0f ? autoRateOverTime : 0f;
            float manualBudgetPerSec = (0.90f * (float)maxParticles / life) - autoRate;
            if (manualBudgetPerSec <= 0f) return 0;
            float scale = requestedCount >= 400 ? 1f : ((float)requestedCount / 400f);
            float want = manualBudgetPerSec * scale * dt;
            float maxFrameStep = 0.15f * (float)maxParticles;
            if (want > maxFrameStep) want = maxFrameStep;
            accumulator += want;
            int emit = (int)accumulator;
            if (emit > 0) accumulator -= (float)emit;
            if (emit > requestedCount) emit = requestedCount;
            if (emit > maxParticles) emit = maxParticles;
            return emit;
        }

        public static void EmitAirlockSnow(ParticleSystem ps, int count)
        {
            if (!IsVita())
            {
                if (ps != null) ps.Emit(count);
                return;
            }
            if (ps == null || count <= 0) return;
            if (ps != s_AirlockSnowPs)
            {
                s_AirlockSnowPs = ps;
                s_AirlockSnowAccum = 0f;
            }
            var main = ps.main;
            int maxP = main.maxParticles;
            if (maxP <= 0) maxP = 1200;
            float life = EstimateCurveUpperBound(main.startLifetime);
            if (life <= 0.05f) life = 1f;
            float autoRate = 0f;
            var emission = ps.emission;
            if (emission.enabled)
                autoRate = EstimateCurveUpperBound(emission.rateOverTime);
            int emit = ComputeAirlockEmitBudget(count, Time.deltaTime, maxP, life, autoRate, ref s_AirlockSnowAccum);
            if (emit > 0) ps.Emit(emit);
        }

        // Weather-aware Vita particle caps and proportional rate scaling (prevents burst-and-stall).
        internal static int ComputeVitaParticleCap(string name, int maxP)
        {
            if (maxP <= 0) return maxP;
            int limit = 250;
            if (!string.IsNullOrEmpty(name))
            {
                if (name.IndexOf("Snow", StringComparison.OrdinalIgnoreCase) >= 0)
                    limit = 1200;
                else if (name.IndexOf("Rolling Fog", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         name.IndexOf("Fog", StringComparison.OrdinalIgnoreCase) >= 0)
                    limit = 500;
            }
            if (maxP <= limit) return maxP;
            if (limit > 250) return limit;
            int capped = maxP / 5;
            if (capped < 64) capped = 64;
            if (capped > limit) capped = limit;
            return capped;
        }

        internal static float ComputeScaledEmissionRate(int cappedMaxP, float rateOverTime, float startLifetime)
        {
            if (cappedMaxP <= 0 || rateOverTime <= 0f || startLifetime <= 0f) return rateOverTime;
            float steadyState = rateOverTime * startLifetime;
            if (steadyState <= (float)cappedMaxP) return rateOverTime;
            float scaled = (0.95f * (float)cappedMaxP) / startLifetime;
            return scaled > 0.1f ? scaled : 0.1f;
        }

        internal static bool ShouldDisableEmptyCamera(int cullingMask, bool enabled, bool hasScreenOverlay)
        {
            return cullingMask == 0 && enabled && !hasScreenOverlay;
        }

        internal static bool TrySelectFpFogConfig(
            string sceneName, string rootName, bool orthographic, Color backgroundColor,
            out Color fogColor, out float fogDensity)
        {
            fogColor = backgroundColor;
            fogDensity = 0f;
            if (orthographic) return false;
            float lumaSum = backgroundColor.r + backgroundColor.g + backgroundColor.b;
            bool knownOutdoor = rootName == "END_Gate" || rootName == "ROT_RadioStation" ||
                                rootName == "EXC_Gestade";
            if (!knownOutdoor && lumaSum <= 0.05f) return false;
            if (rootName == "END_Gate")
            {
                // Match retail PC blizzard: bright icy-white 3D horizon haze with readable foreground
                // snow dunes and smooth EXP2 distance falloff into the whiteout for mid/far pillars.
                fogColor = new Color(0.86f, 0.92f, 0.96f, 1f);
                fogDensity = 0.024f;
                return true;
            }
            if (lumaSum <= 0.05f)
            {
                if (sceneName == "PEN_Hole") fogColor = new Color(0.86f, 0.92f, 0.96f, 1f);
                else if (rootName == "EXC_Gestade") fogColor = new Color(0.194f, 0.206f, 0.213f, 1f);
                else fogColor = new Color(0.25f, 0.28f, 0.30f, 1f);
            }
            fogColor.a = 1f;
            if (rootName == "ROT_RadioStation") fogDensity = 0.011f;
            else if (rootName == "EXC_Gestade") fogDensity = 0.0075f;
            else fogDensity = 0.009f;
            return true;
        }

        internal static Vector4 ComputeUnityFogParams(float density)
        {
            // Unity's unity_FogParams: x = density / sqrt(ln 2), y = density / ln 2.
            return new Vector4(density / 0.8325546f, density / 0.6931472f, 0f, 1f);
        }

        static Vector4 ComputeUnityFogParamsForRenderSettings()
        {
            float d = RenderSettings.fogDensity;
            float start = RenderSettings.fogStartDistance;
            float end = RenderSettings.fogEndDistance;
            float span = end - start;
            float z = span > 1e-4f ? (-1f / span) : 0f;
            float w = span > 1e-4f ? (end / span) : 1f;
            return new Vector4(d / 0.8325546f, d / 0.6931472f, z, w);
        }

        static string FindEventSubtreeName(Transform tr)
        {
            for (Transform cur = tr; cur != null; cur = cur.parent)
            {
                Transform par = cur.parent;
                if (par != null && par.name == "Events")
                    return cur.name;
            }
            return null;
        }

        static Transform FindEventSubtreeRoot(Transform tr)
        {
            for (Transform cur = tr; cur != null; cur = cur.parent)
            {
                Transform par = cur.parent;
                if (par != null && par.name == "Events")
                    return cur;
            }
            return null;
        }

        internal static bool IsOpaqueUberSimpleMaterial(Material mat)
        {
            if (mat == null) return false;
            Shader sh = mat.shader;
            if (sh == null || sh.name != "UBER - Metallic Setup/ Core - simple (no normalmap)")
                return false;
            if (mat.renderQueue >= 2450) return false;
            if (mat.IsKeywordEnabled("_ALPHATEST_ON") ||
                mat.IsKeywordEnabled("_ALPHABLEND_ON") ||
                mat.IsKeywordEnabled("_ALPHAPREMULTIPLY_ON"))
                return false;
            if (mat.HasProperty("_Mode") && mat.GetFloat("_Mode") != 0f)
                return false;
            return true;
        }

        static int UpgradeOutdoorFpFogMaterials(Transform root)
        {
            if (root == null) return 0;
            Shader stdShader = Shader.Find("Standard");
            if (stdShader == null) return 0;
            int swapped = 0;
            MeshRenderer[] mrs = root.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < mrs.Length; i++)
            {
                MeshRenderer mr = mrs[i];
                if (mr == null) continue;
                Material[] mats = mr.sharedMaterials;
                if (mats == null) continue;
                for (int mi = 0; mi < mats.Length; mi++)
                {
                    Material mat = mats[mi];
                    // UBER Core - simple (no normalmap) (e.g. level9 END_Gate Snowground) stripped all FOG_*
                    // variants in the Unity build, while already compiling to standard-fwd on Vita.
                    // Restrict strictly to opaque materials so cutout/transparent materials are never altered.
                    if (IsOpaqueUberSimpleMaterial(mat))
                    {
                        mat.shader = stdShader;
                        if (string.Equals(mat.name, "Snowground", StringComparison.OrdinalIgnoreCase))
                        {
                            // Lift UBER's charcoal albedo while keeping subtle contrast so snow dunes,
                            // terrain undulations, and sparkle remain readable under 3D EXP2 fog.
                            mat.SetColor("_Color", new Color(0.82f, 0.87f, 0.92f, 1f));
                        }
                        swapped++;
                    }
                }
            }
            return swapped;
        }

        static void RestoreFpFogCameraBackground()
        {
            if (s_FpFogBgSaved && s_FpFogBgCam != null)
                s_FpFogBgCam.backgroundColor = s_SavedCamBgColor;
            s_FpFogBgSaved = false;
            s_FpFogBgCam = null;
        }

        static void SetFpFogBlizzardActive(FpFogEntry entry, bool active)
        {
            if (entry == null) return;
            if (entry.BlizzardSnowGo != null && entry.BlizzardSnowGo.activeSelf != active)
                entry.BlizzardSnowGo.SetActive(active);
            if (entry.BlizzardMistGo != null && entry.BlizzardMistGo.activeSelf != active)
                entry.BlizzardMistGo.SetActive(active);
        }

        static int AttachEndGateBlizzardEmitters(FpFogEntry entry, ParticleSystem[] allPs)
        {
            if (entry == null || entry.Cam == null || allPs == null) return 0;
            Transform camTr = entry.Cam.transform;
            if (camTr == null) return 0;

            int childCount = camTr.childCount;
            for (int i = 0; i < childCount; i++)
            {
                Transform t = camTr.GetChild(i);
                if (t == null || t.gameObject == null) continue;
                string cn = t.gameObject.name;
                if (cn == "__VitaBlizzardSnow" && entry.BlizzardSnowGo == null)
                    entry.BlizzardSnowGo = t.gameObject;
                else if (cn == "__VitaBlizzardMist" && entry.BlizzardMistGo == null)
                    entry.BlizzardMistGo = t.gameObject;
            }
            if (entry.BlizzardSnowGo != null && entry.BlizzardMistGo != null) return 0;

            ParticleSystem snowTpl = null;
            ParticleSystem mistTpl = null;
            for (int i = 0; i < allPs.Length; i++)
            {
                ParticleSystem ps = allPs[i];
                if (ps == null || ps.gameObject == null || !ps.gameObject.scene.IsValid()) continue;
                string pn = ps.gameObject.name;
                if (snowTpl == null && pn == "Snow Close")
                    snowTpl = ps;
                if (pn == "Rolling Fog Particles")
                {
                    string sub = FindEventSubtreeName(ps.transform);
                    if (sub == "END_Gate" || mistTpl == null)
                        mistTpl = ps;
                }
            }

            int added = 0;
            // END_Gate has parent scale 0.5 and both templates use scalingMode=Shape + Local space + prewarm=true,
            // so cloning them onto the camera yields prewarmed, camera-following blizzard snow & billowing mist.
            // Keep them inactive until ApplyFpFog activates this camera (handles Camera.enabled=false on active GO).
            if (entry.BlizzardSnowGo == null && snowTpl != null)
            {
                GameObject snowClone = UnityEngine.Object.Instantiate(snowTpl.gameObject, camTr, false) as GameObject;
                if (snowClone != null)
                {
                    snowClone.name = "__VitaBlizzardSnow";
                    Transform st = snowClone.transform;
                    st.localPosition = new Vector3(0f, 0f, 18f);
                    st.localRotation = Quaternion.Euler(0f, 0f, -25f);
                    st.localScale = new Vector3(1.0f, 0.8f, 0.8f);
                    ParticleSystem sps = snowClone.GetComponent<ParticleSystem>();
                    if (sps != null)
                    {
                        var main = sps.main;
                        main.maxParticles = 450;
                        var em = sps.emission;
                        em.rateOverTimeMultiplier = 4200f;
                    }
                    snowClone.SetActive(false);
                    entry.BlizzardSnowGo = snowClone;
                    added++;
                }
            }
            if (entry.BlizzardMistGo == null && mistTpl != null)
            {
                GameObject mistClone = UnityEngine.Object.Instantiate(mistTpl.gameObject, camTr, false) as GameObject;
                if (mistClone != null)
                {
                    mistClone.name = "__VitaBlizzardMist";
                    Transform mt = mistClone.transform;
                    mt.localPosition = new Vector3(0f, 2f, 16f);
                    mt.localRotation = Quaternion.Euler(0f, 0f, -68f);
                    mt.localScale = new Vector3(0.28f, 0.28f, 0.35f);
                    ParticleSystem mps = mistClone.GetComponent<ParticleSystem>();
                    if (mps != null)
                    {
                        var main = mps.main;
                        main.maxParticles = 140;
                        var em = mps.emission;
                        em.rateOverTimeMultiplier = 33f;
                    }
                    mistClone.SetActive(false);
                    entry.BlizzardMistGo = mistClone;
                    added++;
                }
            }
            return added;
        }

        static void RestoreFpFogAmbient()
        {
            if (s_FpFogAmbientSaved && SceneManager.GetActiveScene().handle == s_FpFogSceneHandle)
                RenderSettings.ambientLight = s_SavedAmbientLight;
            s_FpFogAmbientSaved = false;
        }

        static void ApplyFpFog(FpFogEntry entry)
        {
            if (entry == null) return;
            Camera cam = entry.Cam;
            Color fogColor = entry.FogColor;
            float fogDensity = entry.FogDensity;
            if (!s_FpFogSaved)
            {
                s_SavedFogEnabled = RenderSettings.fog;
                s_SavedFogMode = RenderSettings.fogMode;
                s_SavedFogColor = RenderSettings.fogColor;
                s_SavedFogDensity = RenderSettings.fogDensity;
                s_FpFogSceneHandle = SceneManager.GetActiveScene().handle;
                s_FpFogSaved = true;
            }
            if (s_FpFogActiveEntry != null && s_FpFogActiveEntry != entry)
                SetFpFogBlizzardActive(s_FpFogActiveEntry, false);
            if (s_FpFogBgSaved && s_FpFogBgCam != cam)
                RestoreFpFogCameraBackground();
            if (entry.SyncCameraBackground && cam != null)
            {
                if (!s_FpFogBgSaved)
                {
                    s_SavedCamBgColor = cam.backgroundColor;
                    s_FpFogBgCam = cam;
                    s_FpFogBgSaved = true;
                }
                cam.backgroundColor = fogColor;
            }
            else if (s_FpFogBgSaved)
            {
                RestoreFpFogCameraBackground();
            }
            if (entry.OverrideAmbient)
            {
                if (!s_FpFogAmbientSaved)
                {
                    s_SavedAmbientLight = RenderSettings.ambientLight;
                    s_FpFogAmbientSaved = true;
                }
                RenderSettings.ambientLight = entry.AmbientColor;
            }
            else if (s_FpFogAmbientSaved)
            {
                RestoreFpFogAmbient();
            }
            SetFpFogBlizzardActive(entry, true);
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.ExponentialSquared;
            RenderSettings.fogColor = fogColor;
            RenderSettings.fogDensity = fogDensity;
            Shader.SetGlobalColor("unity_FogColor", fogColor);
            Shader.SetGlobalVector("unity_FogParams", ComputeUnityFogParams(fogDensity));
            Shader.DisableKeyword("FOG_LINEAR");
            Shader.DisableKeyword("FOG_EXP");
            Shader.EnableKeyword("FOG_EXP2");
            s_FpFogGlobalsDirty = true;
            s_FpFogActive = true;
            s_FpFogActiveEntry = entry;
            s_FpFogActiveCam = cam;
        }

        static void SyncFogGlobalsToCurrentRenderSettings()
        {
            if (!s_FpFogGlobalsDirty) return;
            Shader.DisableKeyword("FOG_LINEAR");
            Shader.DisableKeyword("FOG_EXP");
            Shader.DisableKeyword("FOG_EXP2");
            if (!RenderSettings.fog)
            {
                Shader.SetGlobalVector("unity_FogParams", Vector4.zero);
                Shader.SetGlobalColor("unity_FogColor", RenderSettings.fogColor);
                s_FpFogGlobalsDirty = false;
            }
            else
            {
                FogMode mode = RenderSettings.fogMode;
                if (mode == FogMode.Linear)
                    Shader.EnableKeyword("FOG_LINEAR");
                else if (mode == FogMode.Exponential)
                    Shader.EnableKeyword("FOG_EXP");
                else
                    Shader.EnableKeyword("FOG_EXP2");
                Shader.SetGlobalColor("unity_FogColor", RenderSettings.fogColor);
                Shader.SetGlobalVector("unity_FogParams", ComputeUnityFogParamsForRenderSettings());
                // Keep dirty=true while active fog globals/keywords remain installed so
                // subsequent scene loads (e.g. FP -> authored fog -> disabled fog) clean up cleanly.
                s_FpFogGlobalsDirty = true;
            }
        }

        static void OnSceneChangedFpFog()
        {
            // Radical activates the incoming scene BEFORE delivering sceneLoaded, so RenderSettings.*
            // already belongs to the newly loaded scene. Never overwrite it with the previous scene's state.
            SetFpFogBlizzardActive(s_FpFogActiveEntry, false);
            RestoreFpFogCameraBackground();
            s_FpFogCams.Clear();
            s_FpFogSaved = false;
            s_FpFogAmbientSaved = false;
            s_FpFogActive = false;
            s_FpFogActiveEntry = null;
            s_FpFogActiveCam = null;
            s_FpFogSceneHandle = int.MinValue;
            SyncFogGlobalsToCurrentRenderSettings();
        }

        static void RestoreFpFog()
        {
            if (!s_FpFogActive && !s_FpFogSaved && !s_FpFogGlobalsDirty && !s_FpFogBgSaved && !s_FpFogAmbientSaved) return;
            SetFpFogBlizzardActive(s_FpFogActiveEntry, false);
            RestoreFpFogCameraBackground();
            RestoreFpFogAmbient();
            if (s_FpFogSaved && SceneManager.GetActiveScene().handle == s_FpFogSceneHandle)
            {
                RenderSettings.fog = s_SavedFogEnabled;
                RenderSettings.fogMode = s_SavedFogMode;
                RenderSettings.fogColor = s_SavedFogColor;
                RenderSettings.fogDensity = s_SavedFogDensity;
            }
            s_FpFogSaved = false;
            s_FpFogActive = false;
            s_FpFogActiveEntry = null;
            s_FpFogActiveCam = null;
            s_FpFogSceneHandle = int.MinValue;
            SyncFogGlobalsToCurrentRenderSettings();
        }

        static void SyncFpFog()
        {
            if (s_FpFogCams.Count == 0)
            {
                if (s_FpFogActive) RestoreFpFog();
                return;
            }
            FpFogEntry active = null;
            for (int i = 0; i < s_FpFogCams.Count; i++)
            {
                FpFogEntry e = s_FpFogCams[i];
                if (e == null || e.Cam == null) continue;
                GameObject go = e.Cam.gameObject;
                if (e.Cam.enabled && go != null && go.activeInHierarchy)
                {
                    active = e;
                    break;
                }
            }
            if (active != null)
            {
                if (!s_FpFogActive && RenderSettings.fog) return;
                if (!s_FpFogActive || s_FpFogActiveCam != active.Cam)
                    ApplyFpFog(active);
            }
            else if (s_FpFogActive)
            {
                RestoreFpFog();
            }
        }

        internal static bool IsFpFogActiveForTest { get { return s_FpFogActive; } }
        internal static int FpFogCamCountForTest { get { return s_FpFogCams.Count; } }
        internal static void SyncFpFogForTest() { SyncFpFog(); }
        internal static void OnSceneChangedFpFogForTest() { OnSceneChangedFpFog(); }
        internal static void ResetFpFogForTest() { RestoreFpFog(); s_FpFogCams.Clear(); }
        internal static void ResetAirlockSnowForTest() { s_AirlockSnowPs = null; s_AirlockSnowAccum = 0f; }

        static FieldInfo FindInstanceField(Type t, string name)
        {
            const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            for (Type cur = t; cur != null; cur = cur.BaseType)
            {
                FieldInfo fi = cur.GetField(name, instFlags);
                if (fi != null) return fi;
            }
            return null;
        }

        static void EnsureOverlayIntensity(Type overlay)
        {
            if (s_OverlayIntensityLookedUp) return;
            s_OverlayIntensityField = FindInstanceField(overlay, "intensity");
            s_OverlayIntensityLookedUp = true;
        }

        static void WarnScenePhase(string phase, Exception error)
        {
            Debug.LogWarning("SIGNALIS_VITA: " + phase + " failed (" +
                             (error.InnerException ?? error).GetType().Name + ")");
        }

        static bool IsMinimapCamera(Transform camera)
        {
            Transform parent = camera.parent;
            if (parent == null) return false;
            if (parent.name == "Gimbal" && parent.parent != null && parent.parent.name == "CameraPivot")
                parent = parent.parent;
            else if (parent.name != "Minimap Preview") return false;
            return parent.parent != null && parent.parent.name == "Minimap Persistent";
        }

        static bool TryGetSceneGameObject(Component c, out GameObject go)
        {
            if (c == null)
            {
                go = null;
                return false;
            }
            go = c.gameObject;
            return go != null && go.scene.IsValid();
        }

        static void CollectAndDisablePixelPerfect(Type ppcType, System.Collections.Generic.List<Behaviour> ppcB)
        {
            if (ppcType == null) return;
            const BindingFlags ppcFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            MethodInfo adj = null;
            try { adj = ppcType.GetMethod("AdjustSize", ppcFlags, null, Type.EmptyTypes, null); }
            catch { }
            UnityEngine.Object[] objs = Resources.FindObjectsOfTypeAll(ppcType);
            if (objs == null) return;
            for (int i = 0; i < objs.Length; i++)
            {
                Behaviour b = objs[i] as Behaviour;
                GameObject go;
                if (!TryGetSceneGameObject(b, out go)) continue;
                if (adj != null)
                {
                    try { adj.Invoke(b, null); }
                    catch { }
                }
                if (b.enabled) b.enabled = false;
                ppcB.Add(b);
            }
        }

        static byte ClassifyBehaviourType(Type t)
        {
            byte kind;
            if (s_BehaviourKindCache.TryGetValue(t, out kind))
                return kind;

            if (s_BehaviourKindByName == null)
            {
                var map = new System.Collections.Generic.Dictionary<string, byte>(
                    HeavyPostFxTypes.Length + 16, StringComparer.Ordinal);
                for (int i = 0; i < HeavyPostFxTypes.Length; i++)
                    map[HeavyPostFxTypes[i]] = KindHeavyPostFx;
                map["FogVolumeRenderer"] = KindHeavyFpFog;
                map["VolumetricFogAndMist.VolumetricFog"] = KindHeavyFpFog;
                map["VolumetricFogAndMist.VolumetricFogPosT"] = KindHeavyFpFog;
                map["VolumetricFogAndMist.VolumetricFogPreT"] = KindHeavyFpFog;
                map["Kino.Fog"] = KindHeavyFpFog;
                map["GradientFog"] = KindGradientFog;
                map["EventScreen3DCam"] = KindEventScreen3DCam;
                map["NonCriticalLight"] = KindNonCriticalLight;
                map["StylizedWater.StylizedWater"] = KindStylizedWater;
                map["UnityStandardAssets.ImageEffects.ScreenOverlay"] = KindScreenOverlay;
                map["ch.sycoforge.Decal.EasyDecal"] = KindEasyDecal;
                map["EnemyNodeTagger"] = KindEnemyNodeTagger;
                map["VLB.VolumetricLightBeam"] = KindVolumetricLightBeam;
                map["CustomImageEffect"] = KindCustomImageEffect;
                map["Pathfinding.AIPath"] = KindAIPath;
                map["Pathfinding.RVO.RVOSimulator"] = KindRVOSimulator;
                map["RootMotion.FinalIK.AimIK"] = KindEnemyIk;
                map["RootMotion.FinalIK.LimbIK"] = KindEnemyIk;
                map["LightFlicker"] = KindLightFlicker;
                map["SavePoint"] = KindSavePoint;
                s_BehaviourKindByName = map;
            }

            string fullName = t.FullName;
            if (string.IsNullOrEmpty(fullName) || !s_BehaviourKindByName.TryGetValue(fullName, out kind))
                kind = KindIgnore;
            s_BehaviourKindCache[t] = kind;
            return kind;
        }

        static void DisableEnemyIkSolvers(
            System.Collections.Generic.List<MonoBehaviour> solvers, Type enemy, ref int enemyIkOff)
        {
            if (solvers == null) return;
            for (int i = 0; i < solvers.Count; i++)
            {
                MonoBehaviour solver = solvers[i];
                if (solver == null || !solver.enabled) continue;
                GameObject go;
                if (!TryGetSceneGameObject(solver, out go) || !HasEnemyParent(solver.transform, enemy)) continue;
                solver.enabled = false;
                enemyIkOff++;
            }
        }

        static void DisableEnemyIkTypeFallback(Type solverType, Type enemy, ref int enemyIkOff)
        {
            if (solverType == null) return;
            UnityEngine.Object[] objs = Resources.FindObjectsOfTypeAll(solverType);
            if (objs == null) return;
            for (int i = 0; i < objs.Length; i++)
            {
                Behaviour solver = objs[i] as Behaviour;
                if (solver == null || !solver.enabled) continue;
                GameObject go;
                if (!TryGetSceneGameObject(solver, out go) || !HasEnemyParent(solver.transform, enemy)) continue;
                solver.enabled = false;
                enemyIkOff++;
            }
        }

        internal static void ClearEmptySolidColorTarget(Camera c)
        {
            if (c == null) return;
            RenderTexture rt = c.targetTexture;
            if (rt == null || c.clearFlags != CameraClearFlags.SolidColor) return;
            RenderTexture prev = RenderTexture.active;
            try
            {
                if (!rt.IsCreated()) rt.Create();
                RenderTexture.active = rt;
                Color bg = c.backgroundColor;
                bg.a = 1f;
                GL.Clear(true, true, bg);
            }
            catch { }
            finally
            {
                RenderTexture.active = prev;
            }
        }

        // Zero-Update helper attached to disabled solid-color empty cameras (e.g. SavePoint/Camera -> TinyPCScreen)
        // so re-entering a save room after another PC overwrote TinyPCScreen restores the solid red TV screen once.
        sealed class EmptySolidColorClearer : MonoBehaviour
        {
            public Camera SourceCamera;
            void OnEnable()
            {
                if (SourceCamera != null)
                    ClearEmptySolidColorTarget(SourceCamera);
            }
        }

        internal static bool ShouldKeepVitaShadowCaster(
            string name, int layer, Vector3 size, bool isSkinned, bool isStaticBatch)
        {
            if (isSkinned) return true;
            // Always preserve Doors (24), Interactables (19), Player (17), and Enemies (18).
            if (layer == 24 || layer == 19 || layer == 17 || layer == 18) return true;
            if (!string.IsNullOrEmpty(name))
            {
                if (name.StartsWith("Chunk", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Combined Mesh", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOf("TileChunk", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Ceiling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Carpet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Decal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Rug", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
            // Giant statically-batched room shells are merged tile chunks, not individual occluders.
            if (isStaticBatch && size.x > 14f && size.z > 14f) return false;
            // Flat horizontal geometry (floors, ceilings, papers, cables, floor grates).
            if (size.y < 0.45f) return false;
            // Tiny decorative clutter props.
            float horiz = size.x > size.z ? size.x : size.z;
            if (size.y < 1.2f && horiz < 1.0f) return false;
            // Keep major vertical/architectural occluders (pillars, walls, shutter grates, cabinets).
            return true;
        }

        internal static void OptimizeScenePostFx(string sceneName)
        {
            MonoBehaviour[] monoBehaviours = null;
            System.Collections.Generic.List<MonoBehaviour> ikSolvers = null;
            System.Collections.Generic.List<MonoBehaviour> flickerSources = null;
            System.Collections.Generic.List<MonoBehaviour> savePoints = null;
            System.Collections.Generic.HashSet<GameObject> screenOverlayGos = null;
            System.Collections.Generic.HashSet<GameObject> fp3DCamGos = null;
            System.Collections.Generic.HashSet<GameObject> disabledFpFogGos = null;
            Camera radarFogCamera = null;
            int disabledCount = 0;
            int nclCount = 0;
            int waterCount = 0;
            int overlayIdleCount = 0;
            int bakedDecalCount = 0;
            int tunedCount = 0;
            int fpFogCamsRegistered = 0;
            int fpFogMatsUpgraded = 0;
            try
            {
                // Include inactive room chunks and cutscenes; all target scripts derive from MonoBehaviour.
                monoBehaviours = Resources.FindObjectsOfTypeAll<MonoBehaviour>();
                for (int i = 0; i < monoBehaviours.Length; i++)
                {
                    MonoBehaviour b = monoBehaviours[i];
                    if (b == null) continue;
                    Type t = b.GetType();
                    byte kind = ClassifyBehaviourType(t);
                    if (kind == KindIgnore) continue;
                    if (kind == KindEnemyIk)
                    {
                        if (ikSolvers == null) ikSolvers = new System.Collections.Generic.List<MonoBehaviour>();
                        ikSolvers.Add(b);
                        continue;
                    }
                    GameObject go;
                    if (!TryGetSceneGameObject(b, out go)) continue;

                    switch (kind)
                    {
                        case KindGradientFog:
                            // The antenna display is an 80x160 blit. Keep the authored
                            // component enabled without activating its inactive hierarchy.
                            if (b.enabled && sceneName == "ROT_Rotfront" && go.name == "Camera")
                            {
                                Transform parent = go.transform.parent;
                                if (parent != null && parent.name == "Dish East")
                                {
                                    Camera radar = go.GetComponent<Camera>();
                                    if (radar != null && radar.targetTexture != null &&
                                        radar.targetTexture.name == "RadioStationSmall")
                                    {
                                        radarFogCamera = radar;
                                        break;
                                    }
                                }
                            }
                            goto case KindHeavyPostFx;
                        case KindHeavyPostFx:
                            if (b.enabled)
                            {
                                b.enabled = false;
                                disabledCount++;
                            }
                            break;

                        case KindHeavyFpFog:
                            if (b.enabled)
                            {
                                if (disabledFpFogGos == null)
                                    disabledFpFogGos = new System.Collections.Generic.HashSet<GameObject>();
                                disabledFpFogGos.Add(go);
                                b.enabled = false;
                                disabledCount++;
                            }
                            break;

                        case KindEventScreen3DCam:
                            if (fp3DCamGos == null)
                                fp3DCamGos = new System.Collections.Generic.HashSet<GameObject>();
                            fp3DCamGos.Add(go);
                            break;

                        case KindLightFlicker:
                            if (b.enabled)
                            {
                                b.enabled = false;
                                disabledCount++;
                                if (flickerSources == null)
                                    flickerSources = new System.Collections.Generic.List<MonoBehaviour>();
                                flickerSources.Add(b);
                            }
                            break;

                        case KindSavePoint:
                            if (savePoints == null)
                                savePoints = new System.Collections.Generic.List<MonoBehaviour>();
                            savePoints.Add(b);
                            break;

                        case KindNonCriticalLight:
                            {
                                Light l = go.GetComponent<Light>();
                                if (l != null && l.enabled)
                                {
                                    l.enabled = false;
                                    nclCount++;
                                }
                            }
                            break;

                        case KindStylizedWater:
                            DisableWaterExtraPasses(b, t);
                            waterCount++;
                            break;

                        case KindScreenOverlay:
                            if (screenOverlayGos == null)
                                screenOverlayGos = new System.Collections.Generic.HashSet<GameObject>();
                            screenOverlayGos.Add(go);
                            // The monitor owns Inventory Camera fade transitions.
                            // NewMainMenu.Start writes EyeFader.so.intensity directly after scene load.
                            if (go.name == "Inventory Camera") break;
                            if (sceneName == "MainMenu")
                            {
                                Transform bTr = b.transform;
                                Transform bPar = bTr != null ? bTr.parent : null;
                                if (bPar != null && bPar.name == "CamPivot") break;
                            }
                            try
                            {
                                EnsureOverlayIntensity(t);
                                if (b.enabled && s_OverlayIntensityField != null)
                                {
                                    float val = (float)s_OverlayIntensityField.GetValue(b);
                                    if (val <= 0.001f)
                                    {
                                        b.enabled = false;
                                        overlayIdleCount++;
                                    }
                                }
                            }
                            catch { }
                            break;

                        case KindEasyDecal:
                            try
                            {
                                if (!s_EasyDecalBakedLookedUp)
                                {
                                    s_EasyDecalBakedLookedUp = true;
                                    s_EasyDecalBakedField = FindInstanceField(t, "baked");
                                }
                                if (b.enabled && s_EasyDecalBakedField != null && (bool)s_EasyDecalBakedField.GetValue(b))
                                {
                                    b.enabled = false;
                                    bakedDecalCount++;
                                }
                            }
                            catch { }
                            break;

                        case KindEnemyNodeTagger:
                            try
                            {
                                if (!s_EnemyNodeTaggerLookedUp)
                                {
                                    s_EnemyNodeTaggerLookedUp = true;
                                    s_EnemyNodeTaggerCycleField = FindInstanceField(t, "updateCycle");
                                }
                                if (s_EnemyNodeTaggerCycleField != null)
                                {
                                    s_EnemyNodeTaggerCycleField.SetValue(b, 0.5f);
                                    tunedCount++;
                                }
                            }
                            catch { }
                            break;

                        case KindVolumetricLightBeam:
                            // Keep light cone visuals, prevent VLB.BeamGeometry from silently re-enabling DepthTextureMode.Depth.
                            try
                            {
                                if (!s_VlbDepthBlendLookedUp)
                                {
                                    s_VlbDepthBlendLookedUp = true;
                                    s_VlbDepthBlendField = FindInstanceField(t, "depthBlendDistance");
                                }
                                if (s_VlbDepthBlendField != null) s_VlbDepthBlendField.SetValue(b, 0f);
                            }
                            catch { }
                            break;

                        case KindCustomImageEffect:
                            if (b.enabled && go.name == "PC Camera")
                            {
                                b.enabled = false;
                                disabledCount++;
                            }
                            break;

                        case KindAIPath:
                            try
                            {
                                // Note: Pathfinding.AIBase.repathRate is a property (not a field) in A* Pathfinding
                                // Project, so FindInstanceField returns null (preserving baseline no-op parity).
                                if (!s_AiPathRepathLookedUp)
                                {
                                    s_AiPathRepathLookedUp = true;
                                    s_AiPathRepathField = FindInstanceField(t, "repathRate");
                                }
                                if (s_AiPathRepathField != null && (float)s_AiPathRepathField.GetValue(b) < 0.75f)
                                {
                                    s_AiPathRepathField.SetValue(b, 0.75f);
                                    tunedCount++;
                                }
                            }
                            catch { }
                            break;

                        case KindRVOSimulator:
                            try
                            {
                                if (!s_RvoSimLookedUp)
                                {
                                    s_RvoSimLookedUp = true;
                                    s_RvoSimFpsField = FindInstanceField(t, "desiredSimulationFPS");
                                }
                                if (s_RvoSimFpsField != null)
                                {
                                    int curFps = (int)s_RvoSimFpsField.GetValue(b);
                                    if (curFps > 15)
                                    {
                                        s_RvoSimFpsField.SetValue(b, 15);
                                        tunedCount++;
                                    }
                                }
                            }
                            catch { }
                            break;
                    }
                }
            }
            catch (Exception e) { ikSolvers = null; flickerSources = null; WarnScenePhase("behaviours", e); }

            // Tighten redundant full-scene cameras, disable empty cameras, and clear DepthTextureMode.
            int depthCleared = 0;
            int camsTightened = 0;
            int camsDisabled = 0;
            int pointShadowsOff = 0;
            int shadowCastersOff = 0;
            int rtsTrimmed = 0, enemyIkOff = 0, masksOff = 0;
            const int kRenderCamLayer = 6;
            const int kDiagCamLayer = 7;
            bool mergeVhsUi = ReadEnvInt("RADICAL_GAME_VITA_MERGE_VHS_UI", 1) != 0;
            Camera diagCam = null;
            Camera sceneMainCam = null;
            RenderTexture[] allRts = null;
            try
            {
                Camera[] cams = Resources.FindObjectsOfTypeAll<Camera>();
                RenderTexture mainScreenRt = null;
                if (mergeVhsUi)
                {
                    allRts = Resources.FindObjectsOfTypeAll<RenderTexture>();
                    for (int ri = 0; ri < allRts.Length; ri++)
                    {
                        if (allRts[ri] != null && allRts[ri].name == "MainScreen")
                        {
                            mainScreenRt = allRts[ri];
                            break;
                        }
                    }
                    for (int mi = 0; mi < cams.Length; mi++)
                    {
                        Camera mc = cams[mi];
                        if (mc != null && mc.name == "Main Camera" && mc.gameObject != null && mc.gameObject.scene.IsValid())
                        {
                            sceneMainCam = mc;
                            break;
                        }
                    }
                }

                for (int i = 0; i < cams.Length; i++)
                {
                    Camera c = cams[i];
                    GameObject cGo;
                    if (!TryGetSceneGameObject(c, out cGo)) continue;
                    // Vita skips StylizedWater.EnableDepthBuffer, including on this camera.
                    if (c == radarFogCamera)
                    {
                        c.depthTextureMode = DepthTextureMode.Depth;
                    }
                    else if (c.depthTextureMode != DepthTextureMode.None)
                    {
                        c.depthTextureMode = DepthTextureMode.None;
                        depthCleared++;
                    }
                    bool hasOverlay = screenOverlayGos != null && screenOverlayGos.Contains(cGo);
                    if (ShouldDisableEmptyCamera(c.cullingMask, c.enabled, hasOverlay))
                    {
                        if (c.targetTexture != null && c.clearFlags == CameraClearFlags.SolidColor)
                        {
                            // Preserve solid-color target fills (e.g. SavePoint/Camera red TinyPCScreen)
                            // with a one-shot clear and zero ongoing per-frame camera cost.
                            ClearEmptySolidColorTarget(c);
                            EmptySolidColorClearer clearer = cGo.GetComponent<EmptySolidColorClearer>();
                            if (clearer == null) clearer = cGo.AddComponent<EmptySolidColorClearer>();
                            if (clearer != null) clearer.SourceCamera = c;
                        }
                        c.enabled = false;
                        camsDisabled++;
                        continue;
                    }
                    if (ReadEnvInt("RADICAL_GAME_VITA_FP_FOG", 1) != 0 &&
                        !RenderSettings.fog &&
                        c.name != "Main Camera" &&
                        fp3DCamGos != null && fp3DCamGos.Contains(cGo) &&
                        disabledFpFogGos != null && disabledFpFogGos.Contains(cGo))
                    {
                        string rootName = FindEventSubtreeName(c.transform);
                        Color fpColor;
                        float fpDensity;
                        if (TrySelectFpFogConfig(sceneName, rootName, c.orthographic, c.backgroundColor,
                                                 out fpColor, out fpDensity))
                        {
                            bool dup = false;
                            for (int fi = 0; fi < s_FpFogCams.Count; fi++)
                            {
                                if (s_FpFogCams[fi].Cam == c) { dup = true; break; }
                            }
                            if (!dup)
                            {
                                var entry = new FpFogEntry();
                                entry.Cam = c;
                                entry.FogColor = fpColor;
                                entry.FogDensity = fpDensity;
                                entry.SyncCameraBackground = (rootName == "END_Gate");
                                if (rootName == "END_Gate")
                                {
                                    entry.OverrideAmbient = true;
                                    // Authentic 3D hardware FOG_EXP2 + Snowground + particles (no opaque 2D cloud wash).
                                    entry.AmbientColor = new Color(0.58f, 0.65f, 0.74f, 1f);
                                }
                                s_FpFogCams.Add(entry);
                                fpFogCamsRegistered++;
                                fpFogMatsUpgraded += UpgradeOutdoorFpFogMaterials(FindEventSubtreeRoot(c.transform));
                            }
                        }
                    }
                    string cname = c.name;
                    Transform ctr = c.transform;
                    Transform cpar = ctr != null ? ctr.parent : null;
                    string cparName = cpar != null ? cpar.name : null;
                    bool isDiagOverlayCam = cname == "UI Overlay Camera" &&
                                            cparName == "Diag/Effects Camera";
                    if (cname == "Main Camera")
                    {
                        if (mergeVhsUi)
                        {
                            // Keep Layer 23 excluded from Main Camera; VHS UI renders Layer 23 with a
                            // Depth-only clear so East/West door icons never clip into 3D walls.
                            c.cullingMask &= ~(1 << 23);
                            camsTightened++;
                        }
                    }
                    else if (mergeVhsUi && cname == "VHS UI")
                    {
                        Camera pairMain = (cpar != null && cparName == "Main Camera")
                            ? cpar.GetComponent<Camera>()
                            : null;
                        if (pairMain == null) pairMain = sceneMainCam;
                        RenderTexture vhsTarget = (pairMain != null && pairMain.targetTexture != null)
                            ? pairMain.targetTexture
                            : mainScreenRt;
                        if (vhsTarget != null) c.targetTexture = vhsTarget;
                        c.cullingMask = 1 << 23;
                        SetCameraClearFlagsDepth(c);
                        c.depth = (pairMain != null ? pairMain.depth : 0f) + 0.01f;
                        camsTightened++;
                    }
                    else if (cname == "Camera" && cparName == "RenderCam")
                    {
                        SetTreeLayer(cpar, kRenderCamLayer, ctr);
                        c.cullingMask = 1 << kRenderCamLayer;
                        camsTightened++;
                    }
                    else if (cname == "Camera" && ctr != null && IsMinimapCamera(ctr))
                    {
                        // Both persistent rigs use 0 for the preview quad, labels,
                        // POIs and indicators, 5 for UI and 23 for room geometry.
                        // Keep level MinimapPOI objects (19) as well.
                        c.cullingMask &= 1 | (1 << 5) | (1 << 19) | (1 << 23);
                        camsTightened++;
                    }
                    else if (cname == "Diag/Effects Camera")
                    {
                        diagCam = c;
                        // Move Layer 0 and Layer 23 children (subtitles, Bars, SkippableCutsceneUI, UI Overlay children)
                        // to Layer 7 so Diag/Effects Camera renders them directly and UI Overlay Camera can be disabled.
                        int childCount = ctr.childCount;
                        for (int ci = 0; ci < childCount; ci++)
                        {
                            Transform ch = ctr.GetChild(ci);
                            if (ch == null) continue;
                            string chName = ch.name;
                            if (chName == "UI_overlay" && mergeVhsUi)
                            {
                                ch.gameObject.SetActive(false);
                                continue;
                            }
                            if (chName == "UI Overlay Camera")
                            {
                                int uCount = ch.childCount;
                                for (int uci = 0; uci < uCount; uci++)
                                {
                                    Transform uch = ch.GetChild(uci);
                                    SetTreeLayerIfLayer(uch, 23, kDiagCamLayer);
                                    SetTreeLayerIfLayer(uch, 0, kDiagCamLayer);
                                }
                                continue;
                            }
                            SetTreeLayerIfLayer(ch, 0, kDiagCamLayer);
                            SetTreeLayerIfLayer(ch, 23, kDiagCamLayer);
                        }
                        // UI/PauseMenu (Menu, MenuOptions, cutscenePause) is a sibling of Diag/Effects Camera on Layer 23
                        // placed directly in front of it; move its Layer 23/0 subtrees to Layer 7 so Pause & Options render!
                        if (mergeVhsUi && cpar != null)
                        {
                            Transform pm = null;
                            int sibCount = cpar.childCount;
                            for (int si = 0; si < sibCount; si++)
                            {
                                Transform sib = cpar.GetChild(si);
                                if (sib != null && sib.name == "PauseMenu") { pm = sib; break; }
                            }
                            if (pm != null)
                            {
                                int pmCount = pm.childCount;
                                for (int pi = 0; pi < pmCount; pi++)
                                {
                                    Transform pch = pm.GetChild(pi);
                                    if (pch == null || pch.name == "ControlMapper") continue;
                                    SetTreeLayerIfLayer(pch, 23, kDiagCamLayer);
                                    SetTreeLayerIfLayer(pch, 0, kDiagCamLayer);
                                }
                            }
                        }
                        SetCameraClearFlagsDepth(c);
                        c.cullingMask = (1 << 5) | (1 << kDiagCamLayer);
                        camsTightened++;
                    }
                    else if (isDiagOverlayCam ||
                             cname == "EKGCam" || cname == "DistortionCam" ||
                             (cname == "UICamera" && cparName == "Kolibri"))
                    {
                        if (cname != "EKGCam") c.cullingMask = 0;
                        c.enabled = false;
                        camsDisabled++;
                    }
                    else if (mergeVhsUi && mainScreenRt != null)
                    {
                        RenderTexture tt = c.targetTexture;
                        if (tt != null && tt.name == "UI Overlay")
                        {
                            // In-scene event/puzzle/terminal/result cameras targeting the released "UI Overlay" RT:
                            // retarget directly onto MainScreen with Depth-only clear so they remain visible.
                            c.targetTexture = mainScreenRt;
                            SetCameraClearFlagsDepth(c);
                            camsTightened++;
                        }
                    }
                }
            }
            catch (Exception e) { WarnScenePhase("cameras", e); }

            try
            {
                Canvas[] canvases = Resources.FindObjectsOfTypeAll<Canvas>();
                bool warned = false;
                for (int i = 0; i < canvases.Length; i++)
                {
                    try
                    {
                        Canvas canvas = canvases[i];
                        if (canvas == null) continue;
                        GameObject go = canvas.gameObject;
                        if (go == null || !go.scene.IsValid()) continue;
                        Transform tr = canvas.transform;
                        if (tr == null) continue;
                        Camera wc = canvas.worldCamera;
                        if (wc == null || wc.gameObject == null) continue;
                        Transform wcTr = wc.transform;
                        if (wcTr == null) continue;
                        Transform parent = wcTr.parent;
                        string wcName = wc.name;
                        if (wcName == "UI Overlay Camera" && diagCam != null &&
                            parent != null && parent.name == "Diag/Effects Camera")
                            canvas.worldCamera = diagCam;
                        else if (wcName != "Diag/Effects Camera")
                        {
                            if (go.layer == 0 && wcName == "Camera" &&
                                parent != null && parent.name == "RenderCam")
                                SetTreeLayerIfLayer(tr, 0, kRenderCamLayer);
                            continue;
                        }
                        SetTreeLayerIfLayer(tr, 23, kDiagCamLayer);
                        SetTreeLayerIfLayer(tr, 0, kDiagCamLayer);
                    }
                    catch (Exception e)
                    {
                        if (!warned) WarnScenePhase("canvas rebind", e);
                        warned = true;
                    }
                }
            }
            catch (Exception e) { WarnScenePhase("canvases", e); }

            try
            {
                // Disable point-light shadows (6 passes/light) and short-range decorative spot shadows on Vita.
                if (ReadEnvInt("RADICAL_GAME_VITA_NO_POINT_SHADOWS", 1) != 0)
                {
                    Light[] lights = Resources.FindObjectsOfTypeAll<Light>();
                    for (int i = 0; i < lights.Length; i++)
                    {
                        Light l = lights[i];
                        if (l == null || l.shadows == LightShadows.None) continue;
                        LightType lt = l.type;
                        if (lt != LightType.Point && !(lt == LightType.Spot && l.range <= 32f)) continue;
                        GameObject lGo;
                        if (!TryGetSceneGameObject(l, out lGo)) continue;
                        l.shadows = LightShadows.None;
                        pointShadowsOff++;
                    }
                }
                // Force SavePoint TV Spotlight/PointLight per-pixel so the iconic red save-room glow
                // is never demoted to vertex/SH lighting under Vita's pixelLightCount budget.
                if (savePoints != null)
                {
                    for (int si = 0; si < savePoints.Count; si++)
                    {
                        MonoBehaviour sp = savePoints[si];
                        if (sp == null) continue;
                        Light[] spLights = sp.GetComponentsInChildren<Light>(true);
                        if (spLights == null) continue;
                        for (int li = 0; li < spLights.Length; li++)
                        {
                            Light sl = spLights[li];
                            if (sl != null) sl.renderMode = LightRenderMode.ForcePixel;
                        }
                    }
                }
            }
            catch (Exception e) { WarnScenePhase("shadows", e); }

            int flickerRegistered = 0;
            try
            {
                if (flickerSources != null && ReadEnvInt("RADICAL_GAME_VITA_LAMP_FLICKER", 1) != 0)
                    flickerRegistered = RegisterSceneFlickerSources(flickerSources);
            }
            catch (Exception e) { WarnScenePhase("flicker", e); }

            try
            {
                Type enemy = FindGameType("EnemyController");
                if (enemy != null && ReadEnvInt("RADICAL_GAME_VITA_ENEMY_IK", 0) == 0)
                {
                    // EnemyProceduralWalk must first run its foot/weight reset.
                    // Its Start postfix uses the same inactive-safe parent walk.
                    if (ikSolvers != null)
                    {
                        DisableEnemyIkSolvers(ikSolvers, enemy, ref enemyIkOff);
                    }
                    else
                    {
                        DisableEnemyIkTypeFallback(FindGameType("RootMotion.FinalIK.AimIK"), enemy, ref enemyIkOff);
                        DisableEnemyIkTypeFallback(FindGameType("RootMotion.FinalIK.LimbIK"), enemy, ref enemyIkOff);
                    }
                }
            }
            catch (Exception e) { WarnScenePhase("enemy IK", e); }

            try
            {
                ParticleSystem[] pss = Resources.FindObjectsOfTypeAll<ParticleSystem>();
                for (int i = 0; i < pss.Length; i++)
                {
                    ParticleSystem ps = pss[i];
                    if (ps == null) continue;
                    var main = ps.main;
                    int maxP = main.maxParticles;
                    var coll = ps.collision;
                    bool disableColl = coll.enabled && maxP >= 100;
                    int capped = ComputeVitaParticleCap(ps.name, maxP);
                    if (capped == maxP && !disableColl) continue;
                    GameObject psGo;
                    if (!TryGetSceneGameObject(ps, out psGo)) continue;
                    if (capped < maxP)
                    {
                        main.maxParticles = capped;
                        var emission = ps.emission;
                        float rate = EstimateCurveUpperBound(emission.rateOverTime);
                        float life = EstimateCurveUpperBound(main.startLifetime);
                        float scaledRate = ComputeScaledEmissionRate(capped, rate, life);
                        if (scaledRate < rate)
                            emission.rateOverTimeMultiplier = scaledRate;
                    }
                    if (disableColl) coll.enabled = false;
                }
                for (int fi = 0; fi < s_FpFogCams.Count; fi++)
                {
                    FpFogEntry fe = s_FpFogCams[fi];
                    if (fe != null && fe.OverrideAmbient && fe.Cam != null)
                        AttachEndGateBlizzardEmitters(fe, pss);
                }
            }
            catch (Exception e) { WarnScenePhase("particles", e); }

            try
            {
                // Release unused Enemy FX / UI Overlay RTs and disable MSAA on RenderTextures to save Vita VRAM.
                RenderTexture[] rts = allRts ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
                for (int i = 0; i < rts.Length; i++)
                {
                    RenderTexture rt = rts[i];
                    if (rt == null) continue;
                    string rtName = rt.name;
                    if (rtName == "Enemy FX" || (mergeVhsUi && rtName == "UI Overlay"))
                    {
                        rt.Release();
                        rtsTrimmed++;
                    }
                    else if (rt.antiAliasing > 1)
                    {
                        rt.Release();
                        rt.antiAliasing = 1;
                        rtsTrimmed++;
                    }
                }
            }
            catch (Exception e) { WarnScenePhase("render textures", e); }

            Renderer[] allRenderers = null;
            try
            {
                bool simple = s_ComplexEnemyFxField != null && !(bool)s_ComplexEnemyFxField.GetValue(null);
                allRenderers = Resources.FindObjectsOfTypeAll<Renderer>();
                for (int i = 0; i < allRenderers.Length; i++)
                {
                    Renderer renderer = allRenderers[i];
                    if (renderer == null) continue;
                    string name = renderer.name;
                    if (string.IsNullOrEmpty(name) || name.Length < 6) continue;
                    bool isMask = (name.Length == 13 && string.Equals(name, "KLBR_BodyMask", StringComparison.Ordinal)) ||
                                  (simple && (name.IndexOf("BodyFX", StringComparison.Ordinal) >= 0 ||
                                              name.IndexOf("ShieldFX", StringComparison.Ordinal) >= 0));
                    if (!isMask) continue;
                    if (!renderer.enabled) continue;
                    GameObject rGo;
                    if (!TryGetSceneGameObject(renderer, out rGo)) continue;
                    renderer.enabled = false;
                    masksOff++;
                }
            }
            catch (Exception e) { WarnScenePhase("enemy masks", e); }

            try
            {
                int casterMode = ReadEnvInt("RADICAL_GAME_VITA_SHADOW_CASTERS", 1);
                if (casterMode != 0)
                {
                    Renderer[] renderers = allRenderers ?? Resources.FindObjectsOfTypeAll<Renderer>();
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        Renderer renderer = renderers[i];
                        if (renderer == null || renderer is SkinnedMeshRenderer) continue;
                        MeshRenderer mr = renderer as MeshRenderer;
                        if (mr == null) continue;
                        UnityEngine.Rendering.ShadowCastingMode castMode = mr.shadowCastingMode;
                        if (castMode == UnityEngine.Rendering.ShadowCastingMode.Off) continue;
                        if (castMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
                        {
                            // Never switch ShadowsOnly (3) -> Off (0), which would expose invisible
                            // authored shadow-blocker geometry (e.g. PEN_Wreck light blocker cubes).
                            if (casterMode == 2)
                            {
                                GameObject sGo;
                                if (TryGetSceneGameObject(mr, out sGo) && mr.enabled)
                                {
                                    mr.enabled = false;
                                    shadowCastersOff++;
                                }
                            }
                            continue;
                        }
                        GameObject rGo;
                        if (!TryGetSceneGameObject(mr, out rGo)) continue;
                        if (casterMode == 2)
                        {
                            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            shadowCastersOff++;
                            continue;
                        }
                        Bounds b = mr.bounds;
                        Vector3 sz = b.max - b.min;
                        if (!ShouldKeepVitaShadowCaster(mr.name, rGo.layer, sz, false, mr.isPartOfStaticBatch))
                        {
                            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            shadowCastersOff++;
                        }
                    }
                }
            }
            catch (Exception e) { WarnScenePhase("shadow casters", e); }

            try { if (fpFogCamsRegistered > 0) SyncFpFog(); }
            catch (Exception e) { WarnScenePhase("fp fog", e); }

            if (disabledCount > 0 || nclCount > 0 || waterCount > 0 || overlayIdleCount > 0 ||
                bakedDecalCount > 0 || tunedCount > 0 || depthCleared > 0 || camsTightened > 0 ||
                camsDisabled > 0 || pointShadowsOff > 0 || shadowCastersOff > 0 || rtsTrimmed > 0 ||
                enemyIkOff > 0 || masksOff > 0 || flickerRegistered > 0 || fpFogCamsRegistered > 0)
            {
                Debug.Log("SIGNALIS_VITA [" + (sceneName ?? "") + "]: disabled " + disabledCount +
                          " heavy FX, " + overlayIdleCount + " idle ScreenOverlay(s), " +
                          bakedDecalCount + " baked EasyDecal(s), " + nclCount + " NonCriticalLight(s), " +
                          waterCount + " water, tuned " + tunedCount + " AI/RVO, cams tightened=" +
                          camsTightened + " disabled=" + camsDisabled + " depthCleared=" + depthCleared +
                          " ptShadowsOff=" + pointShadowsOff + " shadowCastersOff=" + shadowCastersOff +
                          " enemyIkOff=" + enemyIkOff + " masksOff=" + masksOff +
                          " rtsTrim=" + rtsTrimmed + " flickerLamps=" + flickerRegistered +
                          " fpFogCams=" + fpFogCamsRegistered + " fpFogMats=" + fpFogMatsUpgraded);
            }
        }

        static void SetCameraClearFlagsDepth(Camera c)
        {
            if (c == null) return;
            try { c.clearFlags = CameraClearFlags.Depth; }
            catch { }
        }

        static void SetTreeLayer(Transform root, int layer, Transform skip)
        {
            if (root == null || root == skip) return;
            root.gameObject.layer = layer;
            int count = root.childCount;
            for (int i = 0; i < count; i++)
                SetTreeLayer(root.GetChild(i), layer, skip);
        }

        static void SetTreeLayerIfLayer(Transform root, int fromLayer, int toLayer)
        {
            if (root == null) return;
            GameObject go = root.gameObject;
            if (go.layer == fromLayer)
                go.layer = toLayer;
            int count = root.childCount;
            for (int i = 0; i < count; i++)
                SetTreeLayerIfLayer(root.GetChild(i), fromLayer, toLayer);
        }

        static Type FindUnityType(string fullName)
        {
            return typeof(UnityEngine.Object).Assembly.GetType(fullName, false)
                ?? Type.GetType(fullName + ", UnityEngine.UIModule", false)
                ?? Type.GetType(fullName + ", UnityEngine.UI", false);
        }

        internal static Type FindGameType(string fullName)
        {
            return Type.GetType(fullName + ", Assembly-CSharp", false)
                ?? Type.GetType(fullName + ", Assembly-CSharp-firstpass", false)
                ?? Type.GetType(fullName, false);
        }

        // --- PS Vita Rewired Pad Remapping & Rear-Touch L2/R2 ---

        public static string[] GetJoystickNames()
        {
            string[] names = UnityEngine.Input.GetJoystickNames();
            if (names == null || names.Length == 0) return names;
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], VitaJoystickName, StringComparison.Ordinal))
                    names[i] = RewiredXbox360Name;
            }
            return names;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool QueryBackTouchSupported()
        {
            return Radical.Input.BackTouchSupported();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int QueryBackTouchCount()
        {
            return Radical.Input.BackTouchCount();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool QueryBackTouch(int index, out int fingerId, out float x, out float y, out int phase)
        {
            return Radical.Input.GetBackTouch(index, out fingerId, out x, out y, out phase);
        }

        public static int RearDeadzoneStepCount
        {
            get { return s_RearDeadzoneSteps.Length; }
        }

        public static int GetRearDeadzoneStep()
        {
            return s_RearDeadzoneStep;
        }

        public static int GetRearDeadzonePercent()
        {
            return s_RearDeadzonePct;
        }

        public static string FormatRearDeadzoneStep(int step)
        {
            if (step < 0) step = 0;
            if (step >= s_RearDeadzoneSteps.Length) step = s_RearDeadzoneSteps.Length - 1;
            int pct = s_RearDeadzoneSteps[step];
            return pct < 0 ? "OFF" : (pct.ToString() + "%");
        }

        public static float StepToSliderNormalized(int step)
        {
            if (step <= 0) return 0f;
            int last = s_RearDeadzoneSteps.Length - 1;
            if (step >= last) return 1f;
            return (float)step / (float)last;
        }

        public static int PercentToRearDeadzoneStep(int pct)
        {
            if (pct <= 0) return 0; // Off
            int bestStep = DefaultRearDeadzoneStep;
            int bestDiff = int.MaxValue;
            for (int i = 1; i < s_RearDeadzoneSteps.Length; i++)
            {
                int diff = Math.Abs(s_RearDeadzoneSteps[i] - pct);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestStep = i;
                }
            }
            return bestStep;
        }

        public static void SetRearDeadzoneStep(int step, bool persist)
        {
            if (step < 0) step = 0;
            if (step >= s_RearDeadzoneSteps.Length) step = s_RearDeadzoneSteps.Length - 1;
            s_RearDeadzoneStep = step;
            s_RearDeadzonePct = s_RearDeadzoneSteps[step];
            if (s_RearDeadzonePct < 0)
            {
                s_ValidLeftFingerMask = 0u;
                s_ValidRightFingerMask = 0u;
                s_RearL2 = false;
                s_RearR2 = false;
            }
            if (persist)
            {
                try
                {
                    int persisted = PlayerPrefs.HasKey(RearDeadzonePrefKey)
                        ? PlayerPrefs.GetInt(RearDeadzonePrefKey, s_RearDeadzoneSteps[DefaultRearDeadzoneStep])
                        : s_RearDeadzoneSteps[DefaultRearDeadzoneStep];
                    if (persisted != s_RearDeadzonePct)
                    {
                        PlayerPrefs.SetInt(RearDeadzonePrefKey, s_RearDeadzonePct);
                        PlayerPrefs.Save();
                    }
                }
                catch { }
            }
        }

        public static void ReloadRearDeadzoneFromPrefs()
        {
            int pct = s_RearDeadzoneSteps[DefaultRearDeadzoneStep];
            try
            {
                if (PlayerPrefs.HasKey(RearDeadzonePrefKey))
                    pct = PlayerPrefs.GetInt(RearDeadzonePrefKey, pct);
            }
            catch { pct = s_RearDeadzoneSteps[DefaultRearDeadzoneStep]; }
            SetRearDeadzoneStep(PercentToRearDeadzoneStep(pct), false);
        }

        public static void ResetRearDeadzoneDefault(bool persist)
        {
            SetRearDeadzoneStep(DefaultRearDeadzoneStep, persist);
        }

        static int s_RebindSuppressMask;

        public static void SetRebindMenuOpen(bool open)
        {
            s_RebindMenuOpen = open;
            if (!open)
            {
                s_RebindListening = false;
                s_RebindSuppressMask = 0;
            }
        }

        public static void SetRebindListening(bool listening)
        {
            // The mapper can complete before the menu's Update in the same
            // frame. Do not interpret a newly bound button as a menu action.
            if (s_RebindListening && !listening) s_RebindInputFrame = Time.frameCount;
            s_RebindListening = listening;
            if (listening)
            {
                PollBackTouch();
                PollFrontTouch();
                s_RebindSuppressMask =
                    (s_RearL2 ? 1 : 0) |
                    (s_RearR2 ? 2 : 0) |
                    (s_FrontL ? 4 : 0) |
                    (s_FrontR ? 8 : 0);
                s_VitaRewiredSettle = 3;
            }
            else
            {
                s_RebindSuppressMask = 0;
            }
        }

        public static bool IsRebindListening()
        {
            return s_RebindListening;
        }

        internal static bool RebindConsumedInput()
        {
            return s_RebindListening || s_RebindInputFrame == Time.frameCount;
        }

        // True when all 4 Vita touch zones (Rear L/R + Front L/R) are released, so arming
        // Rewired.InputMapper captures a neutral 0 baseline and never binds on release.
        public static bool AreVitaTouchZonesNeutral()
        {
            if (!IsVita()) return true;
            PollBackTouch();
            if (s_RearL2 || s_RearR2) return false;
            PollFrontTouch();
            if (s_FrontL || s_FrontR) return false;
            return true;
        }

        static bool EffectiveRearL2()
        {
            if (s_RebindMenuOpen && !s_RebindListening) return false;
            if ((s_RebindSuppressMask & 1) != 0)
            {
                if (!s_RearL2) s_RebindSuppressMask &= ~1;
                return false;
            }
            return s_RearL2;
        }

        static bool EffectiveRearR2()
        {
            if (s_RebindMenuOpen && !s_RebindListening) return false;
            if ((s_RebindSuppressMask & 2) != 0)
            {
                if (!s_RearR2) s_RebindSuppressMask &= ~2;
                return false;
            }
            return s_RearR2;
        }

        static bool EffectiveFrontL()
        {
            if (s_RebindMenuOpen && !s_RebindListening) return false;
            if ((s_RebindSuppressMask & 4) != 0)
            {
                if (!s_FrontL) s_RebindSuppressMask &= ~4;
                return false;
            }
            return s_FrontL;
        }

        static bool EffectiveFrontR()
        {
            if (s_RebindMenuOpen && !s_RebindListening) return false;
            if ((s_RebindSuppressMask & 8) != 0)
            {
                if (!s_FrontR) s_RebindSuppressMask &= ~8;
                return false;
            }
            return s_FrontR;
        }

        internal static void SetNonRebindMenuOpenForTest(bool open)
        {
            s_NonRebindMenuOpen = open;
        }

        internal static void SetTouchStateForTest(bool rearL, bool rearR, bool frontL, bool frontR)
        {
            int f = Time.frameCount;
            s_BackTouchFrame = f;
            s_FrontTouchFrame = f;
            s_RearL2 = rearL;
            s_RearR2 = rearR;
            s_FrontL = frontL;
            s_FrontR = frontR;
        }

        static void PollBackTouch()
        {
            int frame = Time.frameCount;
            if (s_BackTouchFrame == frame) return;
            if (s_BackTouchFrame >= 0 && frame != s_BackTouchFrame + 1)
            {
                s_ValidLeftFingerMask = 0u;
                s_ValidRightFingerMask = 0u;
            }
            s_BackTouchFrame = frame;

            if (!s_BackTouchAvailable || s_RearDeadzonePct < 0)
            {
                s_ValidLeftFingerMask = 0u;
                s_ValidRightFingerMask = 0u;
                s_RearL2 = false;
                s_RearR2 = false;
                return;
            }

            try
            {
                if (!s_BackTouchSupportChecked)
                {
                    s_BackTouchSupportChecked = true;
                    s_BackTouchSupported = QueryBackTouchSupported();
                }
                if (!s_BackTouchSupported)
                {
                    s_ValidLeftFingerMask = 0u;
                    s_ValidRightFingerMask = 0u;
                    s_RearL2 = false;
                    s_RearR2 = false;
                    return;
                }
                int count = QueryBackTouchCount();
                if (count <= 0)
                {
                    s_ValidLeftFingerMask = 0u;
                    s_ValidRightFingerMask = 0u;
                    s_RearL2 = false;
                    s_RearR2 = false;
                    return;
                }

                uint seenMask = 0u;
                for (int i = 0; i < count; i++)
                {
                    int fingerId, phase;
                    float x, y;
                    if (!QueryBackTouch(i, out fingerId, out x, out y, out phase)) continue;
                    if ((uint)fingerId >= 32u) continue;
                    uint bit = 1u << fingerId;
                    // TouchPhase: 0=Began, 1=Moved, 2=Stationary, 3=Ended, 4=Canceled.
                    if (phase == 3 || phase == 4)
                    {
                        s_ValidLeftFingerMask &= ~bit;
                        s_ValidRightFingerMask &= ~bit;
                        continue;
                    }
                    seenMask |= bit;
                    // Grip-slide protection: only a finger whose Began fell inside the active deadzone margin activates L2/R2.
                    if (phase == 0)
                    {
                        float minC = (float)s_RearDeadzonePct * 0.01f;
                        float maxC = 1f - minC;
                        bool inside = x >= minC && x <= maxC && y >= minC && y <= maxC;
                        s_ValidLeftFingerMask &= ~bit;
                        s_ValidRightFingerMask &= ~bit;
                        if (inside)
                        {
                            if (x < 0.5f) s_ValidLeftFingerMask |= bit;
                            else s_ValidRightFingerMask |= bit;
                        }
                    }
                }
                s_ValidLeftFingerMask &= seenMask;
                s_ValidRightFingerMask &= seenMask;
                s_RearL2 = s_ValidLeftFingerMask != 0u;
                s_RearR2 = s_ValidRightFingerMask != 0u;
            }
            catch
            {
                s_BackTouchAvailable = false;
                s_ValidLeftFingerMask = 0u;
                s_ValidRightFingerMask = 0u;
                s_RearL2 = false;
                s_RearR2 = false;
            }
        }

        // Fast-path raw-axis poller for Rewired's UnityJoystick updater on Vita (1-based joyId).
        // Polls only the 6 physical Vita axes (0,1,3,4,5,6) plus rear-touch triggers (8,9) instead of looping
        // across all 29 Unity axes through UnityInputHelper. Returns false when joyId <= 0 (matching stock).
        // Rewired Vita fast-path state: tracks hardware axis/button changes and 3-frame release settle
        // so settled-idle frames skip heavy Xbox360 fallback map and CoreInputManager loops with 0 latency.
        static void PollFrontTouch()
        {
            int frame = Time.frameCount;
            if (s_FrontTouchFrame == frame) return;
            if (s_FrontTouchFrame >= 0 && frame != s_FrontTouchFrame + 1)
            {
                s_ValidFrontLeftMask = 0u;
                s_ValidFrontRightMask = 0u;
            }
            s_FrontTouchFrame = frame;

            // Gate front touch zones in non-rebind menus so taps never trigger while navigating Pause/Options.
            if (s_NonRebindMenuOpen && !s_RebindListening)
            {
                s_ValidFrontLeftMask = 0u;
                s_ValidFrontRightMask = 0u;
                s_FrontL = false;
                s_FrontR = false;
                return;
            }

            try
            {
                int count = UnityEngine.Input.touchCount;
                if (count <= 0)
                {
                    s_ValidFrontLeftMask = 0u;
                    s_ValidFrontRightMask = 0u;
                    s_FrontL = false;
                    s_FrontR = false;
                    return;
                }

                float invW = Screen.width > 0 ? (1f / (float)Screen.width) : (1f / 960f);
                float invH = Screen.height > 0 ? (1f / (float)Screen.height) : (1f / 544f);
                uint seenMask = 0u;
                for (int i = 0; i < count; i++)
                {
                    Touch t = UnityEngine.Input.GetTouch(i);
                    int fid = t.fingerId;
                    if ((uint)fid >= 32u) continue;
                    uint bit = 1u << fid;
                    TouchPhase ph = t.phase;
                    if (ph == TouchPhase.Ended || ph == TouchPhase.Canceled)
                    {
                        s_ValidFrontLeftMask &= ~bit;
                        s_ValidFrontRightMask &= ~bit;
                        continue;
                    }
                    seenMask |= bit;
                    if (ph == TouchPhase.Began)
                    {
                        Vector2 pos = t.position;
                        float nx = pos.x * invW;
                        float ny = pos.y * invH;
                        bool inside = nx >= FrontTouchMargin && nx <= (1f - FrontTouchMargin) &&
                                      ny >= FrontTouchMargin && ny <= (1f - FrontTouchMargin);
                        s_ValidFrontLeftMask &= ~bit;
                        s_ValidFrontRightMask &= ~bit;
                        if (inside)
                        {
                            if (nx < 0.5f) s_ValidFrontLeftMask |= bit;
                            else s_ValidFrontRightMask |= bit;
                        }
                    }
                }
                s_ValidFrontLeftMask &= seenMask;
                s_ValidFrontRightMask &= seenMask;
                s_FrontL = s_ValidFrontLeftMask != 0u;
                s_FrontR = s_ValidFrontRightMask != 0u;
            }
            catch
            {
                s_ValidFrontLeftMask = 0u;
                s_ValidFrontRightMask = 0u;
                s_FrontL = false;
                s_FrontR = false;
            }
        }

        static bool s_VitaJoyInit;
        static float[] s_VitaJoyRawAxesRef;
        static ushort s_VitaJoyBtnMask;
        static int s_VitaRewiredLastFrame = -1;
        static int s_VitaRewiredSettle = 3;
        static bool s_VitaRewiredAnyActive = true;

        public static void ResetRewiredIdle()
        {
            s_VitaJoyInit = false;
            s_VitaJoyRawAxesRef = null;
            s_VitaJoyBtnMask = 0;
            s_VitaRewiredLastFrame = -1;
            s_VitaRewiredSettle = 3;
            s_VitaRewiredAnyActive = true;
        }

        // Polls Vita's 6 physical axes, rear-touch L2/R2, and 8 physical buttons (Joystick1Button0..7).
        // Returns bitmask: bit 0 (1) = axis map needs update, bit 1 (2) = button map needs update.
        // Returns 0 for non-existent joysticks (joyId != 1) or when raw axes and buttons are unchanged.
        public static int PollVitaJoystickFast(int joyId, float[] rawAxes, bool[] axisCalibrated)
        {
            if (joyId != 1 || rawAxes == null || rawAxes.Length < 10) return 0;

            bool first = !s_VitaJoyInit || !ReferenceEquals(s_VitaJoyRawAxesRef, rawAxes);
            bool axesChanged = first;
            bool dpadChanged = first;
            bool anyActive = false;

            for (int k = 0; k < 6; k++)
            {
                int idx = s_VitaPhysicalAxisIndices[k];
                float v = UnityEngine.Input.GetAxis(s_VitaPhysicalAxisNames[k]);
                if (v != 0f) anyActive = true;
                if (rawAxes[idx] != v)
                {
                    rawAxes[idx] = v;
                    axesChanged = true;
                    if (idx == 5 || idx == 6) dpadChanged = true;
                    if (axisCalibrated != null && idx < axisCalibrated.Length && !axisCalibrated[idx] && v != 0f)
                        axisCalibrated[idx] = true;
                }
            }

            PollBackTouch();
            bool effRearL = EffectiveRearL2();
            bool effRearR = EffectiveRearR2();
            if (effRearL || effRearR) anyActive = true;
            float l2 = effRearL ? 1f : 0f;
            if (rawAxes[8] != l2)
            {
                rawAxes[8] = l2;
                axesChanged = true;
                if (axisCalibrated != null && 8 < axisCalibrated.Length && !axisCalibrated[8] && l2 != 0f)
                    axisCalibrated[8] = true;
            }
            float r2 = effRearR ? 1f : 0f;
            if (rawAxes[9] != r2)
            {
                rawAxes[9] = r2;
                axesChanged = true;
                if (axisCalibrated != null && 9 < axisCalibrated.Length && !axisCalibrated[9] && r2 != 0f)
                    axisCalibrated[9] = true;
            }

            // Physical Vita buttons 0..7 map to Unity KeyCode.Joystick1Button0..7 (350..357);
            // Front Touch Left/Right map to Xbox 360 L3/R3 (buttons 8/9), keeping Vita D-pad raw
            // buttons 8..11 completely isolated (D-pad uses axes 5/6).
            PollFrontTouch();
            bool effFrontL = EffectiveFrontL();
            bool effFrontR = EffectiveFrontR();
            ushort btnMask = 0;
            for (int b = 0; b < 8; b++)
            {
                if (UnityEngine.Input.GetKey((KeyCode)(350 + b)))
                    btnMask |= (ushort)(1 << b);
            }
            if (effFrontL) btnMask |= (ushort)(1 << 8);
            if (effFrontR) btnMask |= (ushort)(1 << 9);
            if (btnMask != 0) anyActive = true;
            bool btnsChanged = dpadChanged || (btnMask != s_VitaJoyBtnMask);

            s_VitaJoyInit = true;
            s_VitaJoyRawAxesRef = rawAxes;
            s_VitaJoyBtnMask = btnMask;
            s_VitaRewiredLastFrame = Frame;
            s_VitaRewiredAnyActive = anyActive;
            if (anyActive || axesChanged || btnsChanged)
                s_VitaRewiredSettle = 3;
            else if (s_VitaRewiredSettle > 0)
                s_VitaRewiredSettle--;

            int flags = 0;
            if (axesChanged) flags |= 1;
            if (btnsChanged) flags |= 2;
            return flags;
        }

        // True on settled-idle Vita frames (after 3 full settle frames with all axes/buttons/rear-touch idle)
        // when CoreInputManager::Update only needs ActionData static frame/time sync.
        public static bool CanSkipIdleRewiredCore(int updateLoop)
        {
            return IsVita() && !s_RebindListening && updateLoop == 0 && s_VitaJoyInit &&
                   s_VitaRewiredLastFrame == Frame && !s_VitaRewiredAnyActive &&
                   s_VitaRewiredSettle == 0;
        }

        public static bool PollVitaJoystickRawAxes(int joyId, float[] rawAxes, bool[] axisCalibrated)
        {
            if (joyId <= 0) return false;
            PollVitaJoystickFast(joyId, rawAxes, axisCalibrated);
            return true;
        }

        // Fast-path axis hook for Rewired.UnityInputHelper on Vita (0-based joystickIndex, 0-based axisIndex).
        // Physical Vita axes 0,1 (L-stick), 3,4 (R-stick), 5,6 (D-pad) fall through to Unity Input.
        // Rear touch left/right halves independently drive Xbox 360 Left/Right Triggers (axes 8 and 9).
        // Combined axis 2, unused axes (7, 10..28), and non-existent joysticks (joystickIndex != 0) short-circuit to 0f.
        public static bool TryGetAxis(int joystickIndex, int axisIndex, out float value)
        {
            if (!IsVita())
            {
                value = 0f;
                return false;
            }
            if (joystickIndex != 0)
            {
                value = 0f;
                return true;
            }
            if (axisIndex == 8)
            {
                PollBackTouch();
                value = EffectiveRearL2() ? 1f : 0f;
                return true;
            }
            if (axisIndex == 9)
            {
                PollBackTouch();
                value = EffectiveRearR2() ? 1f : 0f;
                return true;
            }
            if ((uint)axisIndex > 6u || axisIndex == 2)
            {
                value = 0f;
                return true;
            }
            value = 0f;
            return false;
        }

        // Fast-path button hook for Rewired.UnityInputHelper on Vita (0-based joystickIndex, 0-based buttonIndex).
        // Physical Vita buttons 0..7 (Cross, Circle, Square, Triangle, L, R, Select, Start) fall through to Unity.
        // Buttons 8 and 9 drive Xbox 360 L3/R3 from Front Touch Left/Right (blocking Vita D-pad raw buttons 8..11).
        // Buttons 10+ and unused joystick slots (joystickIndex != 0) short-circuit to false.
        public static bool TryGetButton(int joystickIndex, int buttonIndex, out bool value)
        {
            if (!IsVita())
            {
                value = false;
                return false;
            }
            if (joystickIndex != 0)
            {
                value = false;
                return true;
            }
            if (buttonIndex == 8)
            {
                PollFrontTouch();
                value = EffectiveFrontL();
                return true;
            }
            if (buttonIndex == 9)
            {
                PollFrontTouch();
                value = EffectiveFrontR();
                return true;
            }
            if ((uint)buttonIndex >= 10u)
            {
                value = false;
                return true;
            }
            value = false;
            return false;
        }
    }
}

// Shared by both platforms. The game pass supplies typed field accessors so
// this assembly never needs a compile-time reference to Assembly-CSharp.
namespace Signalis
{
    using System.Collections;
    using System.Collections.Generic;

    public interface IPuzzleData
    {
        void ReadPuzzle(PuzzleReader reader);
    }

    // Keep nested record constructors reachable to the AOT linker. A generic
    // new T() would go through the incomplete recovered Activator instead.
    public interface IPuzzleFactory
    {
        IPuzzleData NewPuzzleItem();
    }

    // Binary Odin subset used by the pattern grids, scale and mural. Type
    // metadata is consumed only to advance the stream, never to load a type.
    public sealed class PuzzleReader
    {
        readonly byte[] data;
        readonly List<UnityEngine.Object> references;
        readonly IPuzzleFactory factory;
        int offset;

        PuzzleReader(byte[] bytes, List<UnityEngine.Object> objects, IPuzzleFactory factory)
        {
            data = bytes;
            references = objects;
            this.factory = factory;
        }

        public static bool TryRead(UnityEngine.Object target, byte[] bytes, List<UnityEngine.Object> objects)
        {
            IPuzzleData puzzle = target as IPuzzleData;
            if (puzzle == null) return false;
            var reader = new PuzzleReader(bytes, objects, puzzle as IPuzzleFactory);
            puzzle.ReadPuzzle(reader);
            reader.Check(reader.offset == bytes.Length);
            return true;
        }

        void Check(bool valid)
        {
            if (!valid) throw new FormatException("Invalid puzzle data at byte " + offset);
        }

        byte Next()
        {
            Check(offset < data.Length);
            return data[offset++];
        }

        int Number()
        {
            Check(data.Length - offset >= 4);
            int result = BitConverter.ToInt32(data, offset);
            offset += 4;
            return result;
        }

        string Text()
        {
            int width = 1 + Next();
            int length = Number();
            Check(width <= 2 && length >= 0 && length <= (data.Length - offset) / width);
            var chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                int c = Next();
                if (width == 2) c |= Next() << 8;
                chars[i] = (char)c;
            }
            return new string(chars);
        }

        void Named(int tag, string name)
        {
            Check(Next() == tag && Text() == name);
        }

        void Node()
        {
            int tag = Next();
            Check(tag == 47 || tag == 48); // inline type name or previous type ID
            Number();
            if (tag == 47) Text();
            Number(); // node ID
        }

        int Begin(string name)
        {
            Named(1, name);
            Node();
            Check(Next() == 6);
            int size = Number();
            Check(Number() == 0 && size >= 0 && size <= data.Length - offset);
            return size;
        }

        void End()
        {
            Check(Next() == 7 && Next() == 5);
        }

        void Grid(string name)
        {
            Check(Begin(name) == 9 && ReadText("ranks") == "3|3");
        }

        UnityEngine.Object Reference()
        {
            int index = Number();
            Check(references != null && (uint)index < (uint)references.Count);
            return references[index];
        }

        public bool[,] ReadBits(string name)
        {
            Grid(name);
            var result = new bool[3, 3];
            for (int i = 0; i < 9; i++)
            {
                Check(Next() == 44);
                result[i / 3, i % 3] = Next() != 0;
            }
            End();
            return result;
        }

        public MeshRenderer[,] ReadButtons(string name)
        {
            Grid(name);
            var result = new MeshRenderer[3, 3];
            for (int i = 0; i < 9; i++)
            {
                Check(Next() == 12);
                result[i / 3, i % 3] = (MeshRenderer)Reference();
            }
            End();
            return result;
        }

        public GameObject[,] ReadLights(string name)
        {
            Grid(name);
            var result = new GameObject[3, 3];
            for (int i = 0; i < 9; i++)
            {
                Check(Next() == 12);
                result[i / 3, i % 3] = (GameObject)Reference();
            }
            End();
            return result;
        }

        public T[] ReadArray<T>(string name) where T : class, IPuzzleData
        {
            var result = new T[Begin(name)];
            for (int i = 0; i < result.Length; i++)
            {
                Check(Next() == 2);
                Node();
                IPuzzleData item = factory.NewPuzzleItem();
                item.ReadPuzzle(this);
                Check(Next() == 5);
                result[i] = (T)item;
            }
            End();
            return result;
        }

        public List<T> ReadList<T>(string name) where T : class, IPuzzleData
        {
            return new List<T>(ReadArray<T>(name));
        }

        public UnityEngine.Object ReadReference(string name) { Named(11, name); return Reference(); }
        public string ReadText(string name) { Named(39, name); return Text(); }
        public int ReadInt(string name) { Named(23, name); return Number(); }

        public float ReadFloat(string name)
        {
            Named(31, name);
            Check(data.Length - offset >= 4);
            float value = BitConverter.ToSingle(data, offset);
            offset += 4;
            return value;
        }
    }

    public interface ITrailPoint
    {
        TrailSample GetTrailSample();
    }

    public struct TrailSample
    {
        readonly Vector3 position;
        readonly float created;
        readonly bool lineBreak;

        public TrailSample(Vector3 position, float created, bool lineBreak)
        {
            this.position = position;
            this.created = created;
            this.lineBreak = lineBreak;
        }

        static TrailSample At(ArrayList points, int i)
        {
            return ((ITrailPoint)points[i]).GetTrailSample();
        }

        static Color Tint(Color[] colors, float age)
        {
            if (colors == null || colors.Length == 0)
                return Color.Lerp(Color.white, new Color(0, 0, 0, 0), age);
            float key = age * (colors.Length - 1);
            int i = (int)key;
            return i >= colors.Length - 1 ? colors[colors.Length - 1] : Color.Lerp(colors[i], colors[i + 1], key - i);
        }

        static float Width(float[] sizes, float age)
        {
            if (sizes == null || sizes.Length == 0) return 1f;
            float key = age * (sizes.Length - 1);
            int i = (int)key;
            return i >= sizes.Length - 1 ? sizes[sizes.Length - 1] : Mathf.Lerp(sizes[i], sizes[i + 1], key - i);
        }

        public static void Rebuild(GameObject owner, Camera camera, ArrayList points, float lifetime,
                                   Color[] colors, float[] sizes, float uvScale, bool highQuality)
        {
            if (owner == null || camera == null || points == null) return;
            Transform cameraTransform = camera.transform;
            if (cameraTransform == null) return;
            MeshFilter filter = owner.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.mesh : null;
            if (mesh == null) return;
            mesh.Clear();
            int count = points.Count;
            if (count < 2) return;
            var vertices = new Vector3[count * 2];
            var tint = new Color[vertices.Length];
            var uv = new Vector2[vertices.Length];
            var indices = new int[(count - 1) * 6];
            float now = Time.unscaledTime;
            Vector3 eye = cameraTransform.position;
            float length = 0;
            TrailSample previous = At(points, 0);
            for (int i = 0; i < count; i++)
            {
                TrailSample current = At(points, i);
                float age = lifetime > 0 ? Mathf.Clamp01((now - current.created) / lifetime) : 1f;
                Vector3 delta = current.position - previous.position;
                Vector3 tangent = i == 0 ? current.position - At(points, 1).position : previous.position - current.position;
                Vector3 side = Vector3.Cross(tangent, eye - current.position).normalized * (0.5f * Width(sizes, age));
                int v = 2 * i;
                vertices[v] = current.position + side;
                vertices[v + 1] = current.position - side;
                tint[v] = tint[v + 1] = Tint(colors, age);
                uv[v] = new Vector2(length * uvScale, 0);
                uv[v + 1] = new Vector2(length * uvScale, 1);
                if (i > 0 && !previous.lineBreak)
                {
                    int j = (i - 1) * 6;
                    indices[j] = v - 2;
                    indices[j + 1] = v - 1;
                    indices[j + 2] = v;
                    indices[j + 3] = v + 1;
                    indices[j + 4] = v;
                    indices[j + 5] = v - 1;
                    length += highQuality ? delta.magnitude : delta.sqrMagnitude;
                }
                previous = current;
            }
            mesh.vertices = vertices;
            mesh.colors = tint;
            mesh.uv = uv;
            mesh.triangles = indices;
        }
    }
}
