"""Unit tests for SIGNALIS Stage 4 FMOD Studio 2.01.09 export, compat glue, and Cecil repair pass."""

import hashlib
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"
TOOLS_DIR = ROOT / "tools"
COMPAT_DIR = ROOT / "recovered" / "compat"
PASSES_DIR = ROOT / "recovered" / "passes"

sys.path.insert(0, str(ROOT / "scripts"))
import locate  # noqa: E402


def _load_export_fmod():
    spec = importlib.util.spec_from_file_location("export_fmod", TOOLS_DIR / "export_fmod.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _find_fmod_dir():
    try:
        radical = locate.radical(exe=False)
    except SystemExit:
        return None
    cand = radical / "tools" / "fmod"
    return cand if (cand / "fmod_rules.py").is_file() else None


def _find_csc():
    env = os.environ.get("RADICAL_CSC")
    if env and Path(env).is_file():
        return Path(env)
    win_csc = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")
    if win_csc.is_file():
        return win_csc
    for name in ("csc", "mcs"):
        found = shutil.which(name)
        if found:
            return Path(found)
    return None


def _find_cecil():
    for env_key in ("MONO_CECIL", "RADICAL_CECIL"):
        val = os.environ.get(env_key)
        if val and Path(val).is_file():
            return Path(val)
    local = WORK / "Mono.Cecil.dll"
    return local if local.is_file() else None


UNITY_STUBS_CS = r"""
using System;

namespace UnityEngine.Rendering
{
    public enum ShadowCastingMode { Off = 0, On = 1, TwoSided = 2, ShadowsOnly = 3 }
}

namespace UnityEngine
{
    public enum AudioDataLoadState { Unloaded, Loading, Loaded, Failed }
    public enum FindObjectsSortMode { None, InstanceID }
    public enum RuntimeInitializeLoadType { AfterSceneLoad, BeforeSceneLoad }
    [Flags] public enum HideFlags { None = 0, HideAndDontSave = 61 }
    [Flags] public enum DepthTextureMode { None = 0, Depth = 1, DepthNormals = 2, MotionVectors = 4 }

    [AttributeUsage(AttributeTargets.Class)]
    public class DefaultExecutionOrderAttribute : Attribute { public DefaultExecutionOrderAttribute(int order) { } }

    [AttributeUsage(AttributeTargets.Method)]
    public class RuntimeInitializeOnLoadMethodAttribute : Attribute
    {
        public RuntimeInitializeOnLoadMethodAttribute() { }
        public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType loadType) { }
    }

    public struct Vector2
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
    }

    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static readonly Vector3 zero = new Vector3(0f, 0f, 0f);
        public static readonly Vector3 forward = new Vector3(0f, 0f, 1f);
        public static readonly Vector3 up = new Vector3(0f, 1f, 0f);
        public float magnitude { get { return (float)Math.Sqrt(x * x + y * y + z * z); } }
        public float sqrMagnitude { get { return x*x + y*y + z*z; } }
        public Vector3 normalized { get { return magnitude > 0 ? this * (1 / magnitude) : zero; } }
        public static Vector3 operator *(Vector3 v, float s) { return new Vector3(v.x*s, v.y*s, v.z*s); }
        public static Vector3 Cross(Vector3 a, Vector3 b)
        {
            return new Vector3(a.y*b.z-a.z*b.y, a.z*b.x-a.x*b.z, a.x*b.y-a.y*b.x);
        }
        public static Vector3 operator +(Vector3 a, Vector3 b) { return new Vector3(a.x + b.x, a.y + b.y, a.z + b.z); }
        public static Vector3 operator -(Vector3 a, Vector3 b) { return new Vector3(a.x - b.x, a.y - b.y, a.z - b.z); }
    }

    public struct Vector4
    {
        public float x, y, z, w;
        public Vector4(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static readonly Vector4 zero = new Vector4(0f, 0f, 0f, 0f);
    }

    public enum FogMode { Linear = 1, Exponential = 2, ExponentialSquared = 3 }

    public static class RenderSettings
    {
        public static bool fog;
        public static FogMode fogMode = FogMode.ExponentialSquared;
        public static Color fogColor = new Color(0.5f, 0.5f, 0.5f, 1f);
        public static float fogDensity = 0.01f;
        public static float fogStartDistance;
        public static float fogEndDistance = 300f;
        public static Color ambientLight = new Color(0.212f, 0.227f, 0.259f, 1f);
    }

    public static class Mathf
    {
        public static float Min(float a, float b) { return a < b ? a : b; }
        public static float Max(float a, float b) { return a > b ? a : b; }
        public static float Abs(float a) { return Math.Abs(a); }
        public static float Ceil(float a) { return (float)Math.Ceiling(a); }
        public static int PowCalls;
        public static float Pow(float a, float b) { PowCalls++; return (float)Math.Pow(a, b); }
        public static float Clamp(float v, float min, float max) { return v < min ? min : (v > max ? max : v); }
        public static float Clamp01(float v) { return Clamp(v, 0f, 1f); }
        public static float Lerp(float a, float b, float t) { return a + (b - a) * Clamp01(t); }
    }

    public struct Bounds
    {
        public Vector3 center, min, max;
        public Bounds(Vector3 center, Vector3 size)
        {
            this.center = center;
            min = center - size * 0.5f;
            max = center + size * 0.5f;
        }
        public void Encapsulate(Bounds other) { }
    }

    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Quaternion identity { get { return new Quaternion(0f, 0f, 0f, 1f); } }
        public static Quaternion Euler(float x, float y, float z) { return new Quaternion(x, y, z, 1f); }
        public static Quaternion operator *(Quaternion a, Quaternion b)
        {
            return new Quaternion(
                a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
                a.w * b.y + a.y * b.w + a.z * b.x - a.x * b.z,
                a.w * b.z + a.z * b.w + a.x * b.y - a.y * b.x,
                a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);
        }
    }

    public class Object
    {
        public string name = "";
        public HideFlags hideFlags;
        public int instanceId;
        public int instanceIdCalls;
        public bool destroyed;
        public int GetInstanceID() { instanceIdCalls++; return instanceId; }
        public static bool operator ==(Object a, Object b)
        {
            bool an = ReferenceEquals(a, null) || a.destroyed;
            bool bn = ReferenceEquals(b, null) || b.destroyed;
            return an && bn ? true : (!an && !bn && ReferenceEquals(a, b));
        }
        public static bool operator !=(Object a, Object b) { return !(a == b); }
        public override bool Equals(object o) { return ReferenceEquals(this, o); }
        public override int GetHashCode() { return base.GetHashCode(); }
        public static void DontDestroyOnLoad(Object obj) { }
        public static Object Instantiate(Object original, Transform parent, bool worldPositionStays)
        {
            GameObject src = original as GameObject;
            if (src == null) return null;
            var clone = new GameObject(src.name + "(Clone)") { scene = src.scene };
            var srcPs = src.GetComponent<ParticleSystem>();
            if (srcPs != null)
            {
                var ps = clone.AddComponent<ParticleSystem>();
                ps.stubMaxParticles = srcPs.stubMaxParticles;
                ps.stubRateOverTime = srcPs.stubRateOverTime;
                ps.stubRateOverTimeMultiplier = srcPs.stubRateOverTimeMultiplier;
                ps.stubStartLifetime = srcPs.stubStartLifetime;
            }
            if (parent != null) clone.transform.SetParent(parent, worldPositionStays);
            return clone;
        }
        public static Object lastDestroyed;
        public int destroyRequests;
        public static void Destroy(Object obj)
        {
            lastDestroyed = obj;
            if (obj != null) obj.destroyRequests++;
        }
        public static void DestroyImmediate(Object obj) { }
        public static Object FindObjectOfType(Type type) { return null; }
        public static T[] FindObjectsOfType<T>() where T : Object { return new T[0]; }
        public static T[] FindObjectsOfType<T>(bool includeInactive) where T : Object { return new T[0]; }
        public static T[] FindObjectsByType<T>(FindObjectsSortMode mode) where T : Object { return new T[0]; }
    }

    public class ScriptableObject : Object { }

    public static class QualitySettings
    {
        public static int pixelLightCount;
        public static float shadowDistance;
        public static int shadowCascades { get; set; }
        public static int vSyncCount { get; set; }
    }

    public static class PlayerPrefs
    {
        static readonly System.Collections.Generic.Dictionary<string, int> ints =
            new System.Collections.Generic.Dictionary<string, int>();
        public static int setIntCalls;
        public static int saveCalls;
        public static bool HasKey(string key) { return ints.ContainsKey(key); }
        public static int GetInt(string key, int defaultValue)
        {
            int v;
            return ints.TryGetValue(key, out v) ? v : defaultValue;
        }
        public static int GetInt(string key) { return GetInt(key, 0); }
        public static void SetInt(string key, int value) { setIntCalls++; ints[key] = value; }
        public static void Save() { saveCalls++; }
        public static void Clear() { ints.Clear(); setIntCalls = 0; saveCalls = 0; }
        public static void DeleteAll() { Clear(); }
    }

    public class Component : Object
    {
        public GameObject gameObject;
        public Transform transform;
        public T GetComponent<T>() where T : Component { return gameObject == null ? null : gameObject.GetComponent<T>(); }
        public Component GetComponent(Type t) { return gameObject == null ? null : gameObject.GetComponent(t); }
        public T GetComponentInParent<T>() where T : Component { return null; }
        public Component GetComponentInParent(Type t) { return null; }
        public T[] GetComponentsInChildren<T>(bool includeInactive) where T : Component
        {
            return gameObject == null ? new T[0] : gameObject.GetComponentsInChildren<T>(includeInactive);
        }
    }
    public class Behaviour : Component { public bool enabled = true; }
    public class MonoBehaviour : Behaviour { }
    public enum FilterMode { Point = 0, Bilinear = 1, Trilinear = 2 }
    public enum RenderTextureFormat { ARGB32 = 0 }
    public enum CameraClearFlags { Skybox = 1, Color = 2, SolidColor = 2, Depth = 3, Nothing = 4 }
    public enum RenderMode { ScreenSpaceOverlay = 0, ScreenSpaceCamera = 1, WorldSpace = 2 }
    public class Renderer : Component
    {
        public Bounds bounds;
        public bool enabled = true;
        public bool isPartOfStaticBatch;
        public int sortingLayerID, sortingOrder;
        public UnityEngine.Rendering.ShadowCastingMode shadowCastingMode;
        public bool receiveShadows;
        public Material material;
        public Material sharedMaterial;
        Material[] sharedMaterialsBacking;
        public Material[] sharedMaterials
        {
            get
            {
                if (sharedMaterialsBacking != null) return sharedMaterialsBacking;
                return sharedMaterial != null ? new Material[] { sharedMaterial } : new Material[0];
            }
            set { sharedMaterialsBacking = value; }
        }
    }
    public class Sprite : Object { }
    public class SpriteRenderer : Renderer { public Sprite sprite; public Color color = Color.white; }
    public class MeshRenderer : Renderer { }
    public class SkinnedMeshRenderer : Renderer { }
    public class MeshFilter : Component
    {
        public Mesh mesh = new Mesh();
        public Mesh sharedMesh { get { return mesh; } set { mesh = value; } }
    }
    public class Mesh : Object
    {
        public bool isReadable = true;
        public int subMeshCount = 1;
        public Bounds bounds;
        public Vector3[] normals;
        public Vector3[] vertices;
        public Vector2[] uv;
        public Color[] colors;
        public int[] triangles;
        public void Clear() { vertices = null; normals = null; uv = null; colors = null; triangles = null; }
    }
    public struct AnimatorStateInfo
    {
        public int fullPathHash { get { return 0; } }
        public bool IsName(string name) { return false; }
    }
    public class Animator : Behaviour
    {
        public int lastBoolId;
        public bool lastBoolValue;
        public int setBoolCalls;
        public static int StringToHash(string name) { return name != null ? name.GetHashCode() : 0; }
        public float GetFloat(int id) { return 0f; }
        public void SetBool(int id, bool value) { lastBoolId = id; lastBoolValue = value; setBoolCalls++; }
        public AnimatorStateInfo GetCurrentAnimatorStateInfo(int layerIndex) { return new AnimatorStateInfo(); }
    }
    public class Canvas : Behaviour
    {
        public Camera worldCamera;
        public RenderMode renderMode { get; set; }
        public bool isRootCanvas { get; set; }
        public float scaleFactor { get; set; }
        public Canvas() { renderMode = RenderMode.ScreenSpaceCamera; isRootCanvas = true; scaleFactor = 1f; }
    }
    public class Texture : Object
    {
        public FilterMode filterMode;
        public int width;
        public int height;
    }
    public class RenderTexture : Texture
    {
        public static RenderTexture active;
        public int antiAliasing = 1;
        public int depth;
        public bool created;
        public bool released;
        public RenderTexture() { }
        public RenderTexture(int width, int height, int depth, RenderTextureFormat format)
        {
            this.width = width;
            this.height = height;
            this.depth = depth;
        }
        public bool Create()
        {
            created = true;
            return true;
        }
        public bool IsCreated() { return created; }
        public void Release() { created = false; released = true; }
    }
    public struct Color
    {
        public float r, g, b, a;
        public Color(float r, float g, float b, float a) { this.r = r; this.g = g; this.b = b; this.a = a; }
        public static Color white { get { return new Color(1, 1, 1, 1); } }
        public static Color Lerp(Color a, Color b, float t)
        {
            return new Color(Mathf.Lerp(a.r, b.r, t), Mathf.Lerp(a.g, b.g, t),
                             Mathf.Lerp(a.b, b.b, t), Mathf.Lerp(a.a, b.a, t));
        }
    }
    public class Shader : Object
    {
        public static bool missing;
        public static readonly System.Collections.Generic.HashSet<string> enabledKeywords =
            new System.Collections.Generic.HashSet<string>();
        public static readonly System.Collections.Generic.Dictionary<string, Color> globalColors =
            new System.Collections.Generic.Dictionary<string, Color>();
        public static readonly System.Collections.Generic.Dictionary<string, Vector4> globalVectors =
            new System.Collections.Generic.Dictionary<string, Vector4>();
        public static Shader Find(string name) { return missing ? null : new Shader { name = name }; }
        public static void EnableKeyword(string keyword) { if (keyword != null) enabledKeywords.Add(keyword); }
        public static void DisableKeyword(string keyword) { if (keyword != null) enabledKeywords.Remove(keyword); }
        public static void SetGlobalColor(string name, Color value) { if (name != null) globalColors[name] = value; }
        public static void SetGlobalVector(string name, Vector4 value) { if (name != null) globalVectors[name] = value; }
    }
    public class Material : Object
    {
        public Shader shader { get; set; }
        public int renderQueue = -1;
        public Texture mainTexture;
        public bool alphaTest;
        public bool alphaBlend;
        public bool alphaPremultiply;
        public bool albedoAlphaIsSmoothness;
        Color color;
        public readonly System.Collections.Generic.Dictionary<string, float> floats =
            new System.Collections.Generic.Dictionary<string, float>();
        public Material(Shader shader) { this.shader = shader; }
        public Material(Material source)
        {
            if (source != null)
            {
                name = source.name;
                shader = source.shader;
                renderQueue = source.renderQueue;
                mainTexture = source.mainTexture;
                alphaTest = source.alphaTest;
                alphaBlend = source.alphaBlend;
                alphaPremultiply = source.alphaPremultiply;
                albedoAlphaIsSmoothness = source.albedoAlphaIsSmoothness;
                color = source.color;
                fog = source.fog;
                foreach (var kv in source.floats) floats[kv.Key] = kv.Value;
            }
        }
        public Color fog;
        public readonly System.Collections.Generic.Dictionary<string, Color> colors =
            new System.Collections.Generic.Dictionary<string, Color>();
        public readonly System.Collections.Generic.Dictionary<string, Texture> textures =
            new System.Collections.Generic.Dictionary<string, Texture>();
        public bool IsKeywordEnabled(string key)
        {
            return (key == "_ALPHATEST_ON" && alphaTest) ||
                   (key == "_ALPHABLEND_ON" && alphaBlend) ||
                   (key == "_ALPHAPREMULTIPLY_ON" && alphaPremultiply) ||
                   (key == "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A" && albedoAlphaIsSmoothness);
        }
        public bool HasProperty(string key) { return key != null && floats.ContainsKey(key); }
        public float GetFloat(string key)
        {
            float v;
            return key != null && floats.TryGetValue(key, out v) ? v : 0f;
        }
        public Texture GetTexture(string key) { return key == "_MainTex" ? mainTexture : null; }
        public void SetTexture(string key, Texture value)
        {
            textures[key] = value;
            if (key == "_MainTex") mainTexture = value;
        }
        public Color GetColor(string key) { return key == "_Color" ? color : fog; }
        public void SetColor(string key, Color value)
        {
            colors[key] = value;
            if (key == "_Color") color = value;
            if (key == "_FogColor") fog = value;
        }
        public void SetFloat(string key, float value) { floats[key] = value; }
    }
    public static class Graphics
    {
        public static int copies, effects;
        public static Material lastEffect;
        public static void Blit(Texture source, RenderTexture dest, Material material, int pass)
        {
            effects++;
            lastEffect = material;
        }
        public static void Blit(Texture source, RenderTexture dest) { copies++; }
    }
    public class RectTransform : Transform { public Vector2 sizeDelta; }
    public class Transform : Component
    {
        public Transform parent;
        public Vector3 position, localPosition, localScale;
        public Quaternion rotation = Quaternion.identity, localRotation = Quaternion.identity;
        public Vector3 lossyScale { get { return localScale; } }
        public Vector3 forward = Vector3.forward;
        public Vector3 up = Vector3.up;
        public readonly System.Collections.Generic.List<Transform> children =
            new System.Collections.Generic.List<Transform>();
        public int childCount { get { return children.Count; } }
        public Transform GetChild(int index) { return children[index]; }
        public Transform Find(string name)
        {
            Transform node = this;
            foreach (string part in name.Split('/'))
            {
                node = node.children.Find(child => child.name == part);
                if (node == null) break;
            }
            return node;
        }
        public void SetParent(Transform next, bool worldPositionStays)
        {
            if (parent != null) parent.children.Remove(this);
            parent = next;
            if (next != null) next.children.Add(this);
        }
        public Vector3 InverseTransformPoint(Vector3 point)
        {
            Vector3 d = point - position;
            var inverse = new Quaternion(-rotation.x, -rotation.y, -rotation.z, rotation.w);
            var p = inverse * new Quaternion(d.x, d.y, d.z, 0) * rotation;
            return new Vector3(p.x / lossyScale.x, p.y / lossyScale.y, p.z / lossyScale.z);
        }
    }
    public class Rigidbody : Component { public Vector3 velocity; }
    public class Rigidbody2D : Component { public Vector2 velocity; }
    public class GameObject : Object
    {
        public UnityEngine.SceneManagement.Scene scene;
        public bool activeSelf = true;
        public bool activeInHierarchy = true;
        public int layer;
        public Transform transform = new Transform();
        public GameObject(string name)
        {
            this.name = name;
            transform.name = name;
            transform.gameObject = this;
        }
        public void SetActive(bool value) { activeSelf = value; }
        readonly System.Collections.Generic.List<Component> attached =
            new System.Collections.Generic.List<Component>();
        public T AddComponent<T>() where T : Component, new()
        {
            T component = new T { transform = transform, gameObject = this, name = name };
            attached.Add(component);
            return component;
        }
        public T GetComponent<T>() where T : Component { return GetComponent(typeof(T)) as T; }
        public Component GetComponent(Type t) { return attached.Find(c => t.IsInstanceOfType(c)); }
        void CollectChildren<T>(System.Collections.Generic.List<T> list, bool includeInactive) where T : Component
        {
            if (!includeInactive && !activeSelf) return;
            for (int i = 0; i < attached.Count; i++)
            {
                T c = attached[i] as T;
                if (c != null) list.Add(c);
            }
            for (int i = 0; i < transform.children.Count; i++)
            {
                Transform ch = transform.children[i];
                if (ch != null && ch.gameObject != null) ch.gameObject.CollectChildren(list, includeInactive);
            }
        }
        public T[] GetComponentsInChildren<T>(bool includeInactive) where T : Component
        {
            var list = new System.Collections.Generic.List<T>();
            CollectChildren(list, includeInactive);
            return list.ToArray();
        }
    }
    public enum LightType { Spot = 0, Directional = 1, Point = 2, Area = 3 }
    public enum LightShadows { None = 0, Hard = 1, Soft = 2 }
    public enum LightRenderMode { Auto = 0, ForcePixel = 1, ForceVertex = 2 }
    public class Light : Behaviour
    {
        public LightType type;
        public LightShadows shadows;
        public LightRenderMode renderMode;
        public float range;
        public float intensity;
    }
    public class AnimationCurve
    {
        public Func<float, float> evaluator;
        public float constantValue = 1f;
        public virtual float Evaluate(float time) { return evaluator != null ? evaluator(time) : constantValue; }
    }
    public enum ParticleSystemCurveMode { Constant = 0, Curve = 1, TwoCurves = 2, TwoConstants = 3 }
    public class ParticleSystem : Component
    {
        public struct MinMaxCurve
        {
            public float constantMax { get; set; }
            public float constantMin { get; set; }
            public float constant { get { return constantMax; } set { constantMax = value; } }
            public float curveMultiplier { get; set; }
            public ParticleSystemCurveMode mode { get; set; }
        }
        public class MainState { public int maxParticles; }
        public class CollState { public bool enabled; }
        public readonly MainState mainState = new MainState();
        public readonly CollState collState = new CollState();
        public int stubMaxParticles { get { return mainState.maxParticles; } set { mainState.maxParticles = value; } }
        public float stubStartLifetime;
        public float stubRateOverTime;
        public float stubRateOverTimeMultiplier;
        public bool stubEmissionEnabled = true;
        public ParticleSystemCurveMode stubStartLifetimeMode;
        public float stubStartLifetimeMin;
        public float stubStartLifetimeCurveMul;
        public ParticleSystemCurveMode stubRateOverTimeMode;
        public float stubRateOverTimeMin;
        public float stubRateOverTimeCurveMul;
        public bool stubCollisionEnabled { get { return collState.enabled; } set { collState.enabled = value; } }
        public int lastEmitCount;
        public int totalEmitted;
        public int emitCalls;
        public struct MainModule
        {
            ParticleSystem ps;
            public MainModule(ParticleSystem ps) { this.ps = ps; }
            public int maxParticles
            {
                get { return ps != null ? ps.mainState.maxParticles : 0; }
                set { if (ps != null) ps.mainState.maxParticles = value; }
            }
            public MinMaxCurve startLifetime
            {
                get
                {
                    if (ps == null) return new MinMaxCurve();
                    return new MinMaxCurve
                    {
                        mode = ps.stubStartLifetimeMode,
                        constantMax = ps.stubStartLifetime,
                        constantMin = ps.stubStartLifetimeMin > 0f ? ps.stubStartLifetimeMin : ps.stubStartLifetime,
                        curveMultiplier = ps.stubStartLifetimeCurveMul > 0f ? ps.stubStartLifetimeCurveMul : ps.stubStartLifetime
                    };
                }
            }
        }
        public struct EmissionModule
        {
            ParticleSystem ps;
            public EmissionModule(ParticleSystem ps) { this.ps = ps; }
            public bool enabled
            {
                get { return ps != null && ps.stubEmissionEnabled; }
                set { if (ps != null) ps.stubEmissionEnabled = value; }
            }
            public MinMaxCurve rateOverTime
            {
                get
                {
                    if (ps == null) return new MinMaxCurve();
                    return new MinMaxCurve
                    {
                        mode = ps.stubRateOverTimeMode,
                        constantMax = ps.stubRateOverTime,
                        constantMin = ps.stubRateOverTimeMin > 0f ? ps.stubRateOverTimeMin : ps.stubRateOverTime,
                        curveMultiplier = ps.stubRateOverTimeCurveMul > 0f ? ps.stubRateOverTimeCurveMul : ps.stubRateOverTime
                    };
                }
            }
            public float rateOverTimeMultiplier
            {
                get { return ps != null ? ps.stubRateOverTimeMultiplier : 0f; }
                set { if (ps != null) { ps.stubRateOverTimeMultiplier = value; ps.stubRateOverTime = value; ps.stubRateOverTimeCurveMul = value; } }
            }
        }
        public struct CollisionModule
        {
            ParticleSystem ps;
            public CollisionModule(ParticleSystem ps) { this.ps = ps; }
            public bool enabled
            {
                get { return ps != null && ps.collState.enabled; }
                set { if (ps != null) ps.collState.enabled = value; }
            }
        }
        public MainModule main { get { return new MainModule(this); } }
        public EmissionModule emission { get { return new EmissionModule(this); } }
        public CollisionModule collision { get { return new CollisionModule(this); } }
        public void Emit(int count) { emitCalls++; lastEmitCount = count; totalEmitted += count; }
    }
    public static class GL
    {
        public static bool invertCulling;
        public static int clearCalls;
        public static Color lastClearColor;
        public static RenderTexture lastClearTarget;
        public static void Clear(bool clearDepth, bool clearColor, Color backgroundColor)
        {
            clearCalls++;
            lastClearColor = backgroundColor;
            lastClearTarget = RenderTexture.active;
        }
    }
    public partial class Camera : Behaviour
    {
        public Action renderOverride;
        public void Render() { if (renderOverride != null) renderOverride(); }
        public bool orthographic;
        public float orthographicSize, aspect;
        public float depth { get; set; }
        public CameraClearFlags clearFlags { get; set; }
        public Color backgroundColor = new Color(0f, 0f, 0f, 1f);
        public DepthTextureMode depthTextureMode;
        public int cullingMask = -1;
        public RenderTexture targetTexture;
        public Func<Vector3, Vector3> worldToViewportOverride;
        public static Camera mainCamera;
        public static Camera main { get { return mainCamera; } }
        public Vector3 WorldToViewportPoint(Vector3 position)
        {
            if (worldToViewportOverride != null) return worldToViewportOverride(position);
            Vector3 rel = transform != null ? (position - transform.position) : position;
            if (orthographic && orthographicSize > 0.01f)
            {
                float a = aspect > 0.01f ? aspect : (16f / 9f);
                return new Vector3(0.5f + rel.x / (2f * orthographicSize * a), 0.5f + rel.y / (2f * orthographicSize), rel.z);
            }
            return new Vector3(0.5f + rel.x * 0.05f, 0.5f + rel.y * 0.05f, rel.z);
        }
        public static Camera[] liveCameras = new Camera[0];
        public static Camera[] allCameras { get { return liveCameras; } }
        public static int allCamerasCount { get { return liveCameras == null ? 0 : liveCameras.Length; } }
        public static int GetAllCameras(Camera[] outCameras)
        {
            if (liveCameras == null || outCameras == null) return 0;
            int n = liveCameras.Length < outCameras.Length ? liveCameras.Length : outCameras.Length;
            Array.Copy(liveCameras, outCameras, n);
            return n;
        }
    }
    public static class Screen
    {
        public static int width = 960;
        public static int height = 544;
    }
    public enum KeyCode { None = 0 }
    public enum TouchPhase { Began = 0, Moved = 1, Stationary = 2, Ended = 3, Canceled = 4 }
    public struct Touch
    {
        public int fingerId { get; set; }
        public Vector2 position { get; set; }
        public TouchPhase phase { get; set; }
    }
    public static class Input
    {
        public static float StubAxisValue;
        public static int StubPressedKey;
        public static bool simulateMouseWithTouches = true;
        public static Touch[] StubTouches = new Touch[0];
        public static int touchCount { get { return StubTouches != null ? StubTouches.Length : 0; } }
        public static Touch GetTouch(int index) { return StubTouches[index]; }
        public static string[] GetJoystickNames() { return new string[0]; }
        public static float GetAxis(string axisName) { return axisName == "Joy1Axis1" ? StubAxisValue : 0f; }
        public static bool GetKey(KeyCode key) { return StubPressedKey != 0 && (int)key == StubPressedKey; }
    }
    public class TextAsset : Object { public string text = ""; }
    public static class Resources
    {
        public static readonly System.Collections.Generic.Dictionary<string, Object> assets =
            new System.Collections.Generic.Dictionary<string, Object>();
        public static Object Load(string path)
        {
            Object obj;
            return assets.TryGetValue(path, out obj) ? obj : null;
        }
        public static T Load<T>(string path) where T : Object { return null; }
        public static Object[] sceneObjects = new Object[0];
        public static Object[] FindObjectsOfTypeAll(Type type)
        {
            return Array.FindAll(sceneObjects, obj => obj != null && type.IsInstanceOfType(obj));
        }
        public static Camera[] cameras = new Camera[0];
        public static T[] FindObjectsOfTypeAll<T>() where T : Object
        {
            if (typeof(T) == typeof(Camera)) return (T[])(object)cameras;
            return Array.ConvertAll(FindObjectsOfTypeAll(typeof(T)), item => (T)item);
        }
        public static void UnloadAsset(Object asset) { }
    }
    public static class Application
    {
        public static bool isPlaying = true;
        public static int targetFrameRate;
        public static string streamingAssetsPath = "";
        public static string dataPath = "";
        public static string persistentDataPath = "";
        public static event Action quitting;
        public static void RaiseQuitting() { if (quitting != null) quitting(); }
    }
    public static class AudioSettings { public static double dspTime; }
    public static class Time
    {
        public static int frameCount = 1;
        public static float timeScale = 1f;
        public static float deltaTime = 0.02f;
        public static float unscaledDeltaTime = 0.02f;
        public static float unscaledTime;
        public static float realtimeSinceStartup = 0f;
    }
    public static class Debug
    {
        public static void Log(object msg) { }
        public static void LogWarning(object msg) { }
        public static void LogError(object msg) { }
        public static void LogException(Exception ex) { }
    }
    public class AudioClip : Object
    {
        public int samples;
        public int frequency;
        public AudioDataLoadState loadState = AudioDataLoadState.Loaded;
        public bool LoadAudioData() { return true; }
    }
    public class AudioSource : Component
    {
        public AudioClip clip;
        public bool loop;
        public bool playOnAwake;
        public float spatialBlend;
        public float dopplerLevel;
        public int timeSamples;
        public float volume;
        public float panStereo;
        public float pitch;
        public int priority = 128;
        public bool isPlaying;
        public void Play() { isPlaying = true; }
        public void PlayScheduled(double time) { isPlaying = true; }
        public void SetScheduledEndTime(double time) { }
        public void Stop() { isPlaying = false; }
    }
    public class AudioListener : Behaviour { public static float volume = 1f; }
}

namespace UnityEngine.UI
{
    public class CanvasScaler : UnityEngine.Behaviour
    {
        public bool throwOnScaleSet;
        float _scale = 1f;
        public int uiScaleMode { get; set; }
        public float scaleFactor
        {
            get { return _scale; }
            set
            {
                if (throwOnScaleSet) throw new InvalidOperationException("simulated CanvasScaler write failure");
                _scale = value;
            }
        }
    }
}

namespace TMPro
{
    public class TMP_Text : UnityEngine.Behaviour
    {
        public string text { get; set; }
    }
    public class TextMeshPro : TMP_Text { }
}

namespace UnityEngine.SceneManagement
{
    public struct Scene
    {
        public int handle;
        public string name;
        public bool IsValid() { return handle != 0; }
    }
    public enum LoadSceneMode { Single, Additive }
    public static class SceneManager
    {
        public static event Action<Scene, LoadSceneMode> sceneLoaded;
        public static event Action<Scene> sceneUnloaded;
        public static Scene current;
        public static Scene GetActiveScene() { return current; }
        public static void LoadScene(string sceneName) { }
        public static void RaiseLoaded() { RaiseLoaded(new Scene(), LoadSceneMode.Single); }
        public static void RaiseLoaded(Scene scene, LoadSceneMode mode) { if (sceneLoaded != null) sceneLoaded(scene, mode); }
        public static void RaiseUnloaded() { RaiseUnloaded(new Scene()); }
        public static void RaiseUnloaded(Scene scene) { if (sceneUnloaded != null) sceneUnloaded(scene); }
    }
}
"""

COMPAT_DRIVER_CS = r"""
using System;
using System.Collections.Generic;
using Radical.Fmod;
using UnityEngine;
using UnityStandardAssets.ImageEffects;

namespace UnityStandardAssets.ImageEffects
{
    public class ScreenOverlay : Behaviour { public float intensity; }
}
public static class LayoutSwitcher { public static int c; }
public class PlayerState
{
    public static Component currentRoom;
    public static int hp;
    public static float inviTimer;
    public static bool cutscene;
    public static bool paused;
    public static bool pauseMenu;
}
public class SaveManager : Component
{
    public GameObject _saveUIGroup;
    public GameObject _saveUI;
    public GameObject SaveConfirmation;
}
public class PauseMenu : Behaviour
{
    public GameObject MenuObject, BaseMenu, OptionsMenu, manual, areYouSure, CutscenePause, ControlsMenu;
    public bool cutscenePause;
}
public class MainFader : Behaviour { public ScreenOverlay so; }
public class CommandBufferBlur : Behaviour { }
public class InventoryBase : Component
{
    public bool inventoryOpen;
    public static int Screen;
    public Camera InventoryRenTexCam;
    public GameObject InventoryCanvas;
}
public class SettingsFile
{
    public static int fit = 1;
    public static int scale;
    public static bool fog, mirror, veil, noise, jtac;
}
public class ScalePPCamera : MonoBehaviour
{
    public Transform Screen;
    public RenderTexture tex;
}
public class DebugButton : Behaviour
{
    public static bool grain;
    public bool nograin;
    public bool throwMidToggle;
    public bool effectsEnabled = true;
    public int toggleCount;
    public void ToggleGrain()
    {
        // Matches recovered DebugButton.ToggleGrain(): flips nograin before touching invFlicker/invVHS/ppb.
        nograin = !nograin;
        if (throwMidToggle) throw new NullReferenceException("incomplete DebugButton");
        effectsEnabled = !nograin;
        grain = !nograin;
        toggleCount++;
    }
}
public struct StubResolution
{
    public int m_Width;
    public int m_Height;
    public int m_RefreshRate;
}
public class ScalingManager
{
    public static int scalingType;
    public static int scaleMode;
    public static Vector2 CurrentResolution;
}
public class FogMirrorManager
{
    public static bool fogEnabled, mirrorsEnabled;
    public static GameObject heightFog;
    public static int trueFogTransitions;
    public static void setFog(bool v)
    {
        // Models VitaOpt's FogMirrorManager::setFog(bool) guard forcing false on Vita.
        if (Signalis.VitaRuntime.IsVita()) v = false;
        if (v) trueFogTransitions++;
        fogEnabled = v;
        if (heightFog != null) Signalis.VitaRuntime.SetHeightFogActive(heightFog, v);
    }
    public static void setMirrors(bool v) { mirrorsEnabled = v; }
}
public class EnemyFXOption
{
    public static bool ComplexEnemyFX;
    public static void setEnemyFX(bool v) { ComplexEnemyFX = v; }
}
public class PcOnlyUiElement : Behaviour { }
public class LocalizedTextMesh : Behaviour { }
public class Interaction : Component { }
public class OptionsMenu : Component
{
    public TabbedNavigation tabController;
    public bool safetyPeriod;
    public bool init = true;
    public int cLayout;
    public int fitMode = 1;
    public int scale;
    public TMPro.TextMeshPro scaleText = new TMPro.TextMeshPro();
    public TMPro.TextMeshPro Fog = new TMPro.TextMeshPro();
    public TMPro.TextMeshPro Mirror = new TMPro.TextMeshPro();
    public TMPro.TextMeshPro HintText = new TMPro.TextMeshPro();
    public bool unsavedChanges;
    public int selectedRes;
    public List<StubResolution> resolutions = new List<StubResolution>();
    public int saveCalls;
    public int refreshCalls;
    public int sfxCalls;
    public void SetInvSize() { }
    public void SaveChanges()
    {
        StubResolution r = resolutions[selectedRes];
        if (r.m_Width < 640 || r.m_Height < 360) throw new Exception("invalid res");
        SettingsFile.fit = fitMode;
        SettingsFile.scale = scale;
        SettingsFile.noise = DebugButton.grain;
        saveCalls++;
    }
    public void refreshLabels()
    {
        refreshCalls++;
        // Models stock OptionsMenu::refreshLabels() setting Fog text to OFF when fogEnabled==false.
        Fog.text = FogMirrorManager.fogEnabled ? "ON" : "OFF";
        Mirror.text = FogMirrorManager.mirrorsEnabled ? "ON" : "OFF";
    }
    public void playSFX() { sfxCalls++; }

    // Models stock OptionsMenu::Load() order: clamp scale on 960px width -> OnOptionsLoaded -> ApplySettings.
    public void SimulateLoadWithVitaHook()
    {
        Signalis.VitaControls.EnsureVitaResolutions(this);
        scale = SettingsFile.scale;
        fitMode = SettingsFile.fit;
        StubResolution r = resolutions[selectedRes];
        if (r.m_Width < scale * 640 || scale * 360 > r.m_Height)
        {
            scale = 0;
            ScalingManager.scaleMode = 0;
        }
        // Hook #12 restores the saved native mode before ApplySettings() writes the settings.
        Signalis.VitaControls.OnOptionsLoaded(this);
        Signalis.VitaControls.ApplyVitaOptions(this);
    }
}
public class TabbedNavigation : Component
{
    public List<GameObject> tabs = new List<GameObject>();
    public List<Component> tabHighlight = new List<Component>();
    public int tab;
}
public class MenuNavigation : Component
{
    public List<Component> MenuObjects = new List<Component>();
    public Component current;
    public Interaction back;
    public int currentInt;
}

static class CompatSmokeDriver
{
    static GameObject Child(GameObject parent, string name)
    {
        GameObject child = new GameObject(name);
        child.transform.SetParent(parent.transform, false);
        return child;
    }

    static void TestPauseCover(Type monitor)
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic |
                                                      System.Reflection.BindingFlags.Instance;
        object watcher = Activator.CreateInstance(monitor, true);
        GameObject rig = Child(new GameObject("Angled Camera Rig"), "LocalSpace");
        Camera main = Child(rig, "Main Camera").AddComponent<Camera>();
        Camera fx = Child(main.gameObject, "Enemy FX Camera").AddComponent<Camera>();
        GameObject ui = new GameObject("UI");
        Camera diag = Child(ui, "Diag/Effects Camera").AddComponent<Camera>();
        main.targetTexture = diag.targetTexture = new RenderTexture { name = "MainScreen" };
        diag.cullingMask = 1 << 7;
        diag.orthographic = true;
        diag.orthographicSize = 18;
        diag.aspect = 640f / 360f;
        diag.transform.position = new Vector3(57.600002f, 99.2f, -50);
        CommandBufferBlur blur = main.gameObject.AddComponent<CommandBufferBlur>();
        blur.enabled = false;
        main.gameObject.AddComponent<ScreenOverlay>().intensity = 1f; // unrelated effect
        MainFader worldFade = main.gameObject.AddComponent<MainFader>();
        worldFade.so = main.gameObject.AddComponent<ScreenOverlay>();
        MainFader uiFade = diag.gameObject.AddComponent<MainFader>();
        uiFade.so = diag.gameObject.AddComponent<ScreenOverlay>();
        PauseMenu pause = Child(ui, "PauseMenu").AddComponent<PauseMenu>();
        GameObject menu = pause.MenuObject = Child(pause.gameObject, "Menu");
        Camera menuCamera = Child(menu, "Camera").AddComponent<Camera>();
        pause.BaseMenu = Child(menu, "MenuBase");
        pause.OptionsMenu = Child(pause.gameObject, "MenuOptions");
        pause.manual = Child(menu, "ManualManager");
        pause.areYouSure = Child(menu, "AreYouSure");
        SpriteRenderer dark = Child(menu, "Darkneer").AddComponent<SpriteRenderer>();
        dark.gameObject.layer = 7;
        dark.sprite = new Sprite { name = "BlackPixel" };
        dark.transform.localScale = new Vector3(640, 360, 1);
        dark.transform.position = new Vector3(57.6f, 99.2f, -45);
        Resources.cameras = new Camera[] { main, fx, diag, menuCamera };
        foreach (Camera camera in Resources.cameras) camera.gameObject.scene.handle = 1;
        Action scan = () => monitor.GetMethod("Rescan").Invoke(watcher, null);
        Action tick = () => monitor.GetMethod("LateUpdate", hidden).Invoke(watcher, null);
        Action<bool, string> check = (covered, why) => {
            tick();
            Assert(main.enabled != covered && fx.enabled != covered, why);
            Assert(diag.enabled && menuCamera.enabled, "pause UI " + why);
        };
        Time.frameCount = 3; // restoration must not wait for the decorative camera tick
        Time.timeScale = 0;
        scan();
        var inventoryFade = new GameObject("Inventory Camera").AddComponent<ScreenOverlay>();
        monitor.GetField("_inventoryFade", hidden).SetValue(watcher, inventoryFade);
        GameObject[] panels = { pause.BaseMenu, pause.OptionsMenu, pause.manual, pause.areYouSure };
        foreach (GameObject panel in panels) panel.activeInHierarchy = false;
        check(false, "no panel");
        foreach (GameObject panel in panels)
        {
            panel.activeInHierarchy = true;
            check(true, panel.name);
            Assert(inventoryFade.enabled, "pause leaves inventory fade alone");
            menu.activeInHierarchy = false;
            check(false, "menu closed " + panel.name);
            menu.activeInHierarchy = true;
            panel.activeInHierarchy = false;
        }
        pause.OptionsMenu.activeInHierarchy = true;
        check(true, "options");
        worldFade.so.intensity = 0.01f;
        check(false, "world transition");
        worldFade.so.intensity = 0;
        check(true, "world transition complete");
        uiFade.so.intensity = 0.1f;
        check(false, "UI transition");
        uiFade.so.intensity = 0;
        blur.enabled = true;
        check(false, "blur needs source");
        blur.enabled = false;
        dark.enabled = false;
        check(false, "hidden backdrop");
        dark.enabled = true;
        dark.color = new Color(1, 1, 1, 0.99f);
        check(false, "translucent backdrop");
        dark.color = Color.white;
        dark.transform.localScale.x = 639;
        check(false, "partial backdrop");
        dark.transform.localScale.x = 640;
        dark.transform.position.x += 1;
        check(false, "off-center backdrop");
        dark.transform.position.x -= 1;
        diag.orthographicSize = 19;
        check(false, "zoomed out");
        diag.orthographicSize = 18;
        diag.cullingMask = 0;
        check(false, "backdrop culled");
        diag.cullingMask = 1 << 7;
        diag.targetTexture = null;
        check(false, "wrong output");
        diag.targetTexture = main.targetTexture;
        Time.timeScale = 1;
        check(false, "resumed");
        Time.timeScale = 0;
        check(true, "before rescan");
        scan();
        Assert(main.enabled && fx.enabled, "rescan restores old rig immediately");
        fx.enabled = false;
        check(true, "after rescan");
        monitor.GetMethod("OnDisable", hidden).Invoke(watcher, null);
        Assert(main.enabled && !fx.enabled && diag.enabled && menuCamera.enabled, "disable restores only owned cameras");
        Resources.cameras = new Camera[0];
        Time.timeScale = 1;
    }

    static void TestDisplayModes(Type monitor)
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic |
                                                      System.Reflection.BindingFlags.Instance;
        const System.Reflection.BindingFlags hiddenStatic = System.Reflection.BindingFlags.NonPublic |
                                                            System.Reflection.BindingFlags.Static;
        object watcher = Activator.CreateInstance(monitor, true);
        typeof(Signalis.VitaRuntime).GetField("s_CamMonitor", hiddenStatic).SetValue(null, watcher);

        var mainScreenRt = new RenderTexture(640, 360, 24, RenderTextureFormat.ARGB32) { name = "MainScreen" };
        mainScreenRt.Create();
        var minimapRt = new RenderTexture(256, 256, 0, RenderTextureFormat.ARGB32) { name = "Minimap" };
        minimapRt.Create();

        GameObject rig = Child(new GameObject("Angled Camera Rig"), "LocalSpace");
        Camera main = Child(rig, "Main Camera").AddComponent<Camera>();
        main.targetTexture = mainScreenRt;
        main.depth = 1f;
        GameObject ui = new GameObject("UI");
        Camera diag = Child(ui, "Diag/Effects Camera").AddComponent<Camera>();
        diag.targetTexture = mainScreenRt;
        diag.depth = 50f;
        diag.clearFlags = CameraClearFlags.SolidColor;
        diag.cullingMask = 1 << 7;
        diag.orthographic = true;
        diag.orthographicSize = 18;
        diag.aspect = 640f / 360f;
        diag.transform.position = new Vector3(57.600002f, 99.2f, -50);

        GameObject renderCamRoot = new GameObject("RenderCam");
        Camera renderCam = Child(renderCamRoot, "Camera").AddComponent<Camera>();
        renderCam.depth = 99f;
        GameObject screenQuad = Child(renderCamRoot, "MainScreen");
        var origShader = new Shader { name = "Unlit/Texture" };
        var sharedScreenMat = new Material(origShader) { mainTexture = mainScreenRt };
        var meshRenderer = screenQuad.AddComponent<MeshRenderer>();
        meshRenderer.sharedMaterial = sharedScreenMat;
        var scalePP = renderCamRoot.AddComponent<ScalePPCamera>();
        scalePP.Screen = screenQuad.transform;
        scalePP.tex = mainScreenRt;

        Camera eventCam = new GameObject("EventCamera").AddComponent<Camera>();
        eventCam.targetTexture = mainScreenRt;
        eventCam.enabled = false;

        Camera minimapCam = new GameObject("MinimapCam").AddComponent<Camera>();
        minimapCam.targetTexture = minimapRt;
        minimapCam.enabled = true;

        // Native mode scales ConstantPixelSize canvases by 1.5x and leaves ScaleWithScreenSize alone.
        GameObject hudCanvasGo = new GameObject("HudCanvas");
        hudCanvasGo.scene.handle = 1;
        Canvas hudCanvas = hudCanvasGo.AddComponent<Canvas>();
        hudCanvas.renderMode = RenderMode.ScreenSpaceCamera;
        hudCanvas.worldCamera = diag;
        hudCanvas.scaleFactor = 1f;
        var hudScaler = hudCanvasGo.AddComponent<UnityEngine.UI.CanvasScaler>();
        hudScaler.uiScaleMode = 0; // ConstantPixelSize

        GameObject hudCanvas2Go = new GameObject("HudCanvas2");
        hudCanvas2Go.scene.handle = 1;
        Canvas hudCanvas2 = hudCanvas2Go.AddComponent<Canvas>();
        hudCanvas2.renderMode = RenderMode.ScreenSpaceCamera;
        hudCanvas2.worldCamera = diag;
        hudCanvas2.scaleFactor = 1f;
        var hudScaler2 = hudCanvas2Go.AddComponent<UnityEngine.UI.CanvasScaler>();
        hudScaler2.uiScaleMode = 0; // ConstantPixelSize
        hudScaler2.scaleFactor = 1f;

        GameObject dynamicCanvasGo = new GameObject("DynamicCanvas");
        dynamicCanvasGo.scene.handle = 1;
        Canvas dynamicCanvas = dynamicCanvasGo.AddComponent<Canvas>();
        dynamicCanvas.renderMode = RenderMode.ScreenSpaceCamera;
        dynamicCanvas.worldCamera = diag;
        dynamicCanvas.scaleFactor = 1f;
        var dynamicScaler = dynamicCanvasGo.AddComponent<UnityEngine.UI.CanvasScaler>();
        dynamicScaler.uiScaleMode = 1; // ScaleWithScreenSize

        // Minimal PauseCover + SaveManager so every fallback path can be exercised.
        CommandBufferBlur blur = main.gameObject.AddComponent<CommandBufferBlur>();
        blur.enabled = false;
        MainFader worldFade = main.gameObject.AddComponent<MainFader>();
        worldFade.so = main.gameObject.AddComponent<ScreenOverlay>();
        MainFader uiFade = diag.gameObject.AddComponent<MainFader>();
        uiFade.so = diag.gameObject.AddComponent<ScreenOverlay>();
        PauseMenu pause = Child(ui, "PauseMenu").AddComponent<PauseMenu>();
        GameObject menu = pause.MenuObject = Child(pause.gameObject, "Menu");
        pause.BaseMenu = Child(menu, "MenuBase");
        pause.OptionsMenu = Child(pause.gameObject, "MenuOptions");
        pause.manual = Child(menu, "ManualManager");
        pause.areYouSure = Child(menu, "AreYouSure");
        pause.CutscenePause = Child(pause.gameObject, "cutscenePause");
        pause.ControlsMenu = Child(pause.gameObject, "ControlsMenu");
        menu.activeInHierarchy = false;
        pause.BaseMenu.activeInHierarchy = false;
        pause.OptionsMenu.activeInHierarchy = false;
        pause.manual.activeInHierarchy = false;
        pause.areYouSure.activeInHierarchy = false;
        pause.CutscenePause.activeInHierarchy = false;
        pause.ControlsMenu.activeInHierarchy = false;
        SpriteRenderer dark = Child(menu, "Darkneer").AddComponent<SpriteRenderer>();
        dark.gameObject.layer = 7;
        dark.sprite = new Sprite { name = "BlackPixel" };
        dark.transform.localScale = new Vector3(640, 360, 1);
        dark.transform.position = new Vector3(57.6f, 99.2f, -45);

        var saveMgrGo = new GameObject("SaveManager");
        saveMgrGo.scene.handle = 1;
        var saveMgr = saveMgrGo.AddComponent<SaveManager>();
        saveMgr._saveUI = Child(saveMgrGo, "SaveUI");
        saveMgr._saveUI.activeInHierarchy = false;

        PlayerState.cutscene = false;
        PlayerState.paused = false;
        PlayerState.pauseMenu = false;

        Resources.cameras = new Camera[] { main, diag, renderCam, eventCam, minimapCam };
        foreach (Camera c in Resources.cameras) c.gameObject.scene.handle = 1;
        Camera.liveCameras = new Camera[] { main, diag, renderCam, minimapCam };
        Resources.sceneObjects = new UnityEngine.Object[] { hudCanvas, hudCanvas2, dynamicCanvas, saveMgr };

        Action scan = () => monitor.GetMethod("Rescan").Invoke(watcher, null);
        Action tick = () => monitor.GetMethod("LateUpdate", hidden).Invoke(watcher, null);
        scan();

        // 1. Exercise all three fitting options at both supported resolutions.
        foreach (int scaleMode in new int[] { 0, 2 })
        {
            for (int fitMode = 0; fitMode <= 2; fitMode++)
            {
                SettingsFile.scale = scaleMode;
                SettingsFile.fit = fitMode;
                Signalis.VitaControls.SyncScalingFromSettings();
                screenQuad.transform.localScale = fitMode == 0 ? new Vector3(64f, 36f, 1f)
                    : (fitMode == 1 ? new Vector3(96f, 54f, 1f) : new Vector3(96f, 54.4f, 1f));
                Signalis.VitaControls.ApplyScalePPCameraPost(scalePP);
                tick();

                // Neither resolution may mutate the shared MainScreenMaterial.
                Assert(sharedScreenMat.shader == origShader && sharedScreenMat.mainTexture == mainScreenRt &&
                       sharedScreenMat.floats.Count == 0,
                       "shared MainScreenMaterial never mutated in scale=" + scaleMode + " fit=" + fitMode);

                if (scaleMode == 0)
                {
                    Assert(main.targetTexture == mainScreenRt && diag.targetTexture == mainScreenRt &&
                           diag.depth == 50f && diag.clearFlags == CameraClearFlags.SolidColor &&
                           renderCam.enabled && Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f,
                           "Mode 0 keeps unified MainScreen fit=" + fitMode);
                    if (fitMode == 0)
                    {
                        Assert(mainScreenRt.filterMode == FilterMode.Point &&
                               ReferenceEquals(meshRenderer.sharedMaterial, sharedScreenMat),
                               "Mode 0 fit=0 restores original sharedMaterial + Point");
                    }
                    else
                    {
                        float expSy = fitMode == 1 ? -1.5f : -(544f / 360f);
                        Material activeMat = meshRenderer.sharedMaterial;
                        Assert(!ReferenceEquals(activeMat, sharedScreenMat) &&
                               activeMat.shader.name == "CRT/Blur" &&
                               mainScreenRt.filterMode == FilterMode.Bilinear &&
                               Math.Abs(activeMat.floats["pixelSizeX"] - (-1.5f)) < 0.001f &&
                               Math.Abs(activeMat.floats["pixelSizeY"] - expSy) < 0.001f,
                               "Mode 0 fit=" + fitMode + " uses owned clone + negative sharp-bilinear sentinel");
                    }
                }
                else
                {
                    Assert(main.targetTexture == null && !renderCam.enabled &&
                           diag.targetTexture == null && diag.depth == 100f &&
                           diag.clearFlags == CameraClearFlags.Depth &&
                           Math.Abs(hudCanvas.scaleFactor - 1.5f) < 0.001f &&
                           Math.Abs(hudScaler.scaleFactor - 1.5f) < 0.001f &&
                           Math.Abs(dynamicCanvas.scaleFactor - 1f) < 0.001f,
                           "Mode 2 renders Main+UI directly to SCREEN and suppresses RenderCam fit=" + fitMode);
                }
            }
        }

        // 2. Loading a legacy profile while native mode is active restores the unified target.
        SettingsFile.fit = 0;
        SettingsFile.scale = 1;
        Signalis.VitaControls.SyncScalingFromSettings();
        Signalis.VitaControls.ApplyScalePPCameraPost(scalePP);
        tick();
        Assert(Signalis.VitaControls.ActiveRenderMode == 0 &&
               main.targetTexture == mainScreenRt && diag.targetTexture == mainScreenRt &&
               diag.depth == 50f && diag.clearFlags == CameraClearFlags.SolidColor && renderCam.enabled &&
               Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudCanvas2.scaleFactor - 1f) < 0.001f &&
               mainScreenRt.filterMode == FilterMode.Point && ReferenceEquals(meshRenderer.sharedMaterial, sharedScreenMat),
               "legacy resolution restores 640x360 and respects pixel-perfect fitting");

        // 3. Transactional rollback when EnterSplitMode throws mid-way (after mutating main/renderCam/uiCam)!
        SettingsFile.scale = 0;
        Signalis.VitaControls.SyncScalingFromSettings();
        tick();
        SettingsFile.scale = 2;
        Signalis.VitaControls.SyncScalingFromSettings();
        hudScaler.throwOnScaleSet = true;
        tick();
        hudScaler.throwOnScaleSet = false;
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled &&
               diag.targetTexture == mainScreenRt && diag.depth == 50f &&
               diag.clearFlags == CameraClearFlags.SolidColor &&
               Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudScaler.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudCanvas2.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudScaler2.scaleFactor - 1f) < 0.001f,
               "mid-EnterSplitMode throw rolls back ALL camera and canvas mutations transactionally");

        // 3b. Multi-canvas per-property isolated rollback: throwing scaler on canvas 0 must NOT skip
        //     restoring canvas 0's own Canvas.scaleFactor or canvas 1's scaler/canvas, and preserves
        //     _uiCanvasesScaled=true so the failed scaler is retried and restored once cleared!
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled && diag.targetTexture == null &&
               Math.Abs(hudCanvas.scaleFactor - 1.5f) < 0.001f &&
               Math.Abs(hudScaler.scaleFactor - 1.5f) < 0.001f &&
               Math.Abs(hudCanvas2.scaleFactor - 1.5f) < 0.001f &&
               Math.Abs(hudScaler2.scaleFactor - 1.5f) < 0.001f,
               "Mode 2 scales both root canvases cleanly");
        hudScaler.throwOnScaleSet = true;
        SettingsFile.scale = 0;
        Signalis.VitaControls.SyncScalingFromSettings();
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled &&
               Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudScaler2.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudCanvas2.scaleFactor - 1f) < 0.001f &&
               (bool)monitor.GetField("_uiCanvasesScaled", hidden).GetValue(watcher),
               "throwing scaler on canvas 0 still restores own canvas and subsequent canvases while preserving rollback flag");
        hudScaler.throwOnScaleSet = false;
        tick();
        Assert(Math.Abs(hudScaler.scaleFactor - 1f) < 0.001f &&
               !(bool)monitor.GetField("_uiCanvasesScaled", hidden).GetValue(watcher),
               "subsequent tick retries and restores failed scaler and clears _uiCanvasesScaled");

        // 3c. Pending canvas restore survives Rescan() without capturing scaled value (1.5f) as baseline!
        SettingsFile.scale = 2;
        Signalis.VitaControls.SyncScalingFromSettings();
        tick();
        Assert(Math.Abs(hudScaler.scaleFactor - 1.5f) < 0.001f &&
               Math.Abs(hudCanvas.scaleFactor - 1.5f) < 0.001f,
               "Mode 2 active before Rescan restore-failure test");
        hudScaler.throwOnScaleSet = true;
        SettingsFile.scale = 0;
        Signalis.VitaControls.SyncScalingFromSettings();
        scan();
        Assert(Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudCanvas2.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudScaler2.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudScaler.scaleFactor - 1.5f) < 0.001f &&
               (bool)monitor.GetField("_uiCanvasesScaled", hidden).GetValue(watcher),
               "Rescan preserves pending unrestored entry and _uiCanvasesScaled=true when scaler throws");
        hudScaler.throwOnScaleSet = false;
        tick();
        Assert(Math.Abs(hudScaler.scaleFactor - 1f) < 0.001f &&
               Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f &&
               !(bool)monitor.GetField("_uiCanvasesScaled", hidden).GetValue(watcher),
               "post-Rescan retry restores true original baseline (1f, not scaled 1.5f) and clears flag");

        // Re-enter Mode 2 cleanly for fallback tests.
        SettingsFile.scale = 2;
        Signalis.VitaControls.SyncScalingFromSettings();
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled && diag.targetTexture == null,
               "Mode 2 active after rollback recovery (ordinary MinimapCam does NOT trigger fallback)");

        // 4. Expanded fallbacks: PauseMenu, CutscenePause, PlayerState.cutscene, SaveUI, EventCam, runtime-retargeted cam!
        Time.timeScale = 0f;
        menu.activeInHierarchy = true;
        pause.OptionsMenu.activeInHierarchy = true;
        tick();
        Assert(!main.enabled && main.targetTexture == mainScreenRt && diag.targetTexture == mainScreenRt &&
               diag.depth == 50f && renderCam.enabled && Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f,
               "PauseMenu fallback restores unified MainScreen and PauseCover suppression");
        Time.timeScale = 1f;
        menu.activeInHierarchy = false;
        pause.OptionsMenu.activeInHierarchy = false;
        tick();
        Assert(main.enabled && main.targetTexture == null && !renderCam.enabled, "closing PauseMenu resumes Mode 2");

        pause.CutscenePause.activeInHierarchy = true;
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled, "PauseMenu.CutscenePause triggers fallback");
        pause.CutscenePause.activeInHierarchy = false;
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled, "closing CutscenePause resumes Mode 2");

        PlayerState.cutscene = true;
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled, "PlayerState.cutscene triggers fallback");
        PlayerState.cutscene = false;
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled, "exiting cutscene resumes Mode 2");

        saveMgr._saveUI.activeInHierarchy = true;
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled, "SaveUI triggers fallback");
        saveMgr._saveUI.activeInHierarchy = false;
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled, "closing SaveUI resumes Mode 2");

        eventCam.enabled = true;
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled, "EventCamera triggers fallback");
        eventCam.enabled = false;
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled, "EventCamera off resumes Mode 2");

        // Runtime-created/retargeted camera NOT present during Rescan() targeting MainScreen -> immediate fallback!
        Camera runtimeCam = new GameObject("RuntimeCutsceneCam").AddComponent<Camera>();
        runtimeCam.targetTexture = mainScreenRt;
        runtimeCam.enabled = true;
        Camera.liveCameras = new Camera[] { main, diag, renderCam, minimapCam, runtimeCam };
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled,
               "runtime-retargeted camera targeting MainScreen triggers immediate fallback");
        // Enabled cullingMask == 0 camera targeting MainScreen (clear-only / image-effect pass) MUST trigger fallback!
        eventCam.cullingMask = 0;
        eventCam.enabled = true;
        runtimeCam.enabled = false;
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled,
               "scanned cullingMask==0 MainScreen camera triggers fallback");
        eventCam.enabled = false;
        eventCam.cullingMask = -1;
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled,
               "disabled cullingMask==0 scanned camera resumes Mode 2");

        runtimeCam.cullingMask = 0;
        runtimeCam.targetTexture = mainScreenRt;
        runtimeCam.enabled = true;
        tick();
        Assert(main.targetTexture == mainScreenRt && renderCam.enabled,
               "live runtime cullingMask==0 MainScreen camera triggers fallback");
        runtimeCam.cullingMask = -1;
        runtimeCam.targetTexture = minimapRt;
        tick();
        Assert(main.targetTexture == null && !renderCam.enabled,
               "camera targeting non-MainScreen RT (Minimap) does NOT trigger fallback");

        // 5. Sequential scene sharing the same MainScreenMaterial destroys previous owned clone and keeps shared untouched!
        SettingsFile.scale = 0;
        SettingsFile.fit = 1;
        Signalis.VitaControls.SyncScalingFromSettings();
        screenQuad.transform.localScale = new Vector3(96f, 54f, 1f);
        Signalis.VitaControls.ApplyScalePPCameraPost(scalePP);
        Material firstOwned = meshRenderer.sharedMaterial;
        Assert(!ReferenceEquals(firstOwned, sharedScreenMat), "scene 1 uses owned material clone");

        GameObject scene2Quad = new GameObject("MainScreenScene2");
        scene2Quad.transform.localScale = new Vector3(64f, 36f, 1f);
        var scene2Renderer = scene2Quad.AddComponent<MeshRenderer>();
        scene2Renderer.sharedMaterial = sharedScreenMat;
        var scene2ScalePP = scene2Quad.AddComponent<ScalePPCamera>();
        scene2ScalePP.Screen = scene2Quad.transform;
        scene2ScalePP.tex = mainScreenRt;
        SettingsFile.fit = 0;
        Signalis.VitaControls.SyncScalingFromSettings();
        Signalis.VitaControls.ApplyScalePPCameraPost(scene2ScalePP);
        Assert(ReferenceEquals(meshRenderer.sharedMaterial, sharedScreenMat) &&
               ReferenceEquals(UnityEngine.Object.lastDestroyed, firstOwned) &&
               ReferenceEquals(scene2Renderer.sharedMaterial, sharedScreenMat) &&
               sharedScreenMat.shader == origShader && sharedScreenMat.mainTexture == mainScreenRt,
               "switching presentation rigs restores original sharedMaterial and destroys previous owned clone");

        // 6. OnDisable cleans up everything cleanly.
        monitor.GetMethod("OnDisable", hidden).Invoke(watcher, null);
        Assert(main.targetTexture == mainScreenRt && diag.targetTexture == mainScreenRt && diag.depth == 50f &&
               diag.clearFlags == CameraClearFlags.SolidColor && renderCam.enabled &&
               Math.Abs(hudCanvas.scaleFactor - 1f) < 0.001f &&
               mainScreenRt.filterMode == FilterMode.Point,
               "OnDisable restores all cameras, canvases, and RenderCam presentation cleanly");

        SettingsFile.fit = 1;
        SettingsFile.scale = 0;
        Signalis.VitaControls.SyncScalingFromSettings();
        typeof(Signalis.VitaRuntime).GetField("s_CamMonitor", hiddenStatic).SetValue(null, null);
        Camera.liveCameras = new Camera[0];
        Resources.cameras = new Camera[0];
        Resources.sceneObjects = new UnityEngine.Object[0];
    }

    static void TestVitaControlsAndRemap()
    {
        // 1. Preserve stock Tool/Reload on L/R and Aim/Attack on rear L/R.
        // Deliberately use non-Vita element IDs. Only redundant Sprint@RT and Reload@R3 disappear.
        int[] ids =     new int[] { 100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110 };
        int[] acts =    new int[] {  17,  29,  16,  10,   5,   9,   7,   3,   9,   7,  10 };
        int[] elems =   new int[] {  10,  10,  12,  12,  11,  13,  13,   4,   4,   5,  17 };
        int[] delIds =  new int[16];
        int count = Signalis.VitaControls.PlanVitaDefaultRemovals(ids, acts, elems, delIds);
        Assert(count == 2 && new HashSet<int> { delIds[0], delIds[1] }.SetEquals(new int[] { 106, 110 }),
               "only redundant Sprint@RT and Reload@R3 removed");
        Assert(Signalis.VitaControls.PlanVitaDefaultRemovals(
                   new int[] { 100, 101, 102, 103, 104, 105, 107, 108, 109 },
                   new int[] {  17,  29,  16,  10,   5,   9,   3,   9,   7 },
                   new int[] {  10,  10,  12,  12,  11,  13,   4,   4,   5 }, delIds) == 0,
               "applying defaults twice preserves the same buttons and axes");
        Assert(Signalis.VitaControls.PlanVitaDefaultRemovals(
                   new int[] { 100, 101, 102, 104, 105, 106, 107, 108, 110 },
                   new int[] {  17,  29,  16,   5,   9,   7,   3,   9,  10 },
                   new int[] {  10,  10,  12,  11,  13,  13,   4,   4,  17 }, delIds) == 0,
               "never remove the only available Sprint or Reload binding");

        // 2. Rear Deadzone steps (Off / 10% / 15% default / 20%..40%), PlayerPrefs persistence, Defaults & Revert.
        PlayerPrefs.DeleteAll();
        Signalis.VitaRuntime.ReloadRearDeadzoneFromPrefs();
        Assert(Signalis.VitaRuntime.GetRearDeadzoneStep() == 2 &&
               Signalis.VitaRuntime.GetRearDeadzonePercent() == 15 &&
               Signalis.VitaControls.GetRearDeadzoneLabel() == "15%",
               "default rear deadzone is 15% (step 2)");
        Time.unscaledTime = 1.0f;
        Assert(Signalis.VitaControls.StepRearDeadzone(-1f) && Signalis.VitaControls.GetRearDeadzoneLabel() == "10%",
               "step down 15% -> 10%");
        Assert(!Signalis.VitaControls.StepRearDeadzone(-1f), "repeat debounce blocks same-frame double step");
        Time.unscaledTime = 1.25f;
        Assert(Signalis.VitaControls.StepRearDeadzone(-1f) &&
               Signalis.VitaControls.GetRearDeadzoneLabel() == "OFF" &&
               Signalis.VitaRuntime.GetRearDeadzonePercent() < 0,
               "step down 10% -> OFF (-1 disables rear touch)");
        Time.unscaledTime = 1.50f;
        Assert(!Signalis.VitaControls.StepRearDeadzone(-1f), "clamps at OFF");
        // Unsaved preview reverts on ReloadRearDeadzoneFromPrefs (OnDisable without Apply).
        Signalis.VitaRuntime.ReloadRearDeadzoneFromPrefs();
        Assert(Signalis.VitaRuntime.GetRearDeadzonePercent() == 15, "unsaved deadzone reverts on OnDisable");
        // Persist 30% (step 5) and verify reload preserves it, then Defaults resets to 15%.
        Signalis.VitaRuntime.SetRearDeadzoneStep(5, true);
        Signalis.VitaRuntime.SetRearDeadzoneStep(1, false);
        Signalis.VitaRuntime.ReloadRearDeadzoneFromPrefs();
        Assert(Signalis.VitaRuntime.GetRearDeadzonePercent() == 30 &&
               Signalis.VitaControls.GetRearDeadzoneLabel() == "30%" &&
               Math.Abs(Signalis.VitaControls.GetRearDeadzoneSliderNorm() - (5f / 7f)) < 0.001f,
               "persisted 30% deadzone reloads cleanly");
        Signalis.VitaRuntime.ResetRearDeadzoneDefault(true);
        Assert(Signalis.VitaRuntime.GetRearDeadzonePercent() == 15, "Defaults resets deadzone to 15%");

        // 3. Front Touch Left/Right -> Xbox 360 L3 (btn 8) / R3 (btn 9), grip-slide guard, menu gating, and idle Rewired skip.
        Signalis.VitaRuntime.ResetRewiredIdle();
        Signalis.VitaRuntime.SetRebindMenuOpen(false);
        Signalis.VitaRuntime.SetRebindListening(false);
        Signalis.VitaRuntime.SetNonRebindMenuOpenForTest(false);
        float[] rawAxes = new float[12];
        bool[] cal = new bool[12];
        bool btnVal;

        // Grip-slide guard: Began inside outer 6% bezel (x=10) then Moved to center (x=200) must NOT activate Front L.
        Time.frameCount = 100;
        Input.StubTouches = new Touch[] { new Touch { fingerId = 1, position = new Vector2(10f, 272f), phase = TouchPhase.Began } };
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && !btnVal, "outer-bezel Began ignored");
        Time.frameCount = 101;
        Input.StubTouches = new Touch[] { new Touch { fingerId = 1, position = new Vector2(200f, 272f), phase = TouchPhase.Moved } };
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && !btnVal, "slide-in from bezel blocked");

        // Valid Front Left (x=200) and Front Right (x=760) touches activate L3 (8) and R3 (9) independently.
        Time.frameCount = 102;
        Input.StubTouches = new Touch[] {
            new Touch { fingerId = 2, position = new Vector2(200f, 272f), phase = TouchPhase.Began },
            new Touch { fingerId = 3, position = new Vector2(760f, 272f), phase = TouchPhase.Began },
        };
        int pollFlags = Signalis.VitaRuntime.PollVitaJoystickFast(1, rawAxes, cal);
        Assert((pollFlags & 2) != 0, "PollVitaJoystickFast detects front touch button change");
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && btnVal, "Front L -> L3 (btn 8)");
        Assert(Signalis.VitaRuntime.TryGetButton(0, 9, out btnVal) && btnVal, "Front R -> R3 (btn 9)");
        Assert(Signalis.VitaRuntime.TryGetButton(0, 10, out btnVal) && !btnVal, "Vita D-pad raw btn 10 stays blocked");

        // Menu gating: non-rebind menu blocks front touch; entering Rebind listening re-enables it and blocks idle skip.
        Signalis.VitaRuntime.SetNonRebindMenuOpenForTest(true);
        Time.frameCount = 103;
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && !btnVal, "front touch gated off in Pause/Options");
        Signalis.VitaRuntime.SetRebindListening(true);
        Time.frameCount = 104;
        Input.StubTouches = new Touch[] { new Touch { fingerId = 4, position = new Vector2(200f, 272f), phase = TouchPhase.Began } };
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && btnVal, "front touch active during Rebind listening");

        // Idle settle + CanSkipIdleRewiredCore: blocked while listening, active after 3 idle frames once stopped.
        Input.StubTouches = new Touch[0];
        for (int f = 105; f <= 110; f++)
        {
            Time.frameCount = f;
            Signalis.VitaRuntime.PollVitaJoystickFast(1, rawAxes, cal);
        }
        Assert(!Signalis.VitaRuntime.CanSkipIdleRewiredCore(0), "idle skip disabled while RebindMenu is listening");
        Signalis.VitaRuntime.SetRebindListening(false);
        Signalis.VitaRuntime.SetNonRebindMenuOpenForTest(false);
        for (int f = 111; f <= 116; f++)
        {
            Time.frameCount = f;
            Signalis.VitaRuntime.PollVitaJoystickFast(1, rawAxes, cal);
        }
        Assert(Signalis.VitaRuntime.CanSkipIdleRewiredCore(0), "idle skip restored once listening ends");

        // 3b. Neutral-before-arming & held-trigger suppression: arming Rebind listening while Rear L or Front L
        //     is held must suppress output to 0f/false until released so releasing never binds on negative pole.
        float axisVal;
        Time.frameCount = 120;
        Signalis.VitaRuntime.SetTouchStateForTest(true, false, true, false);
        Assert(!Signalis.VitaRuntime.AreVitaTouchZonesNeutral(), "held touch zones are not neutral");
        Signalis.VitaRuntime.SetRebindListening(true);
        Assert(Signalis.VitaRuntime.TryGetAxis(0, 8, out axisVal) && axisVal == 0f,
               "held Rear L suppressed to 0f on rebind arming");
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && !btnVal,
               "held Front L suppressed to false on rebind arming");
        // Release held zones: output stays 0f/false (no 1->0 transition) and neutral returns true.
        Time.frameCount = 121;
        Signalis.VitaRuntime.SetTouchStateForTest(false, false, false, false);
        Assert(Signalis.VitaRuntime.AreVitaTouchZonesNeutral(), "released touch zones are neutral");
        Assert(Signalis.VitaRuntime.TryGetAxis(0, 8, out axisVal) && axisVal == 0f,
               "releasing suppressed Rear L emits no transition");
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && !btnVal,
               "releasing suppressed Front L emits no transition");
        // Subsequent fresh press after release registers cleanly as positive 1f / true.
        Time.frameCount = 122;
        Signalis.VitaRuntime.SetTouchStateForTest(true, false, true, false);
        Assert(Signalis.VitaRuntime.TryGetAxis(0, 8, out axisVal) && axisVal == 1f,
               "fresh Rear L press registers 1f after neutral release");
        Assert(Signalis.VitaRuntime.TryGetButton(0, 8, out btnVal) && btnVal,
               "fresh Front L press registers true after neutral release");
        Signalis.VitaRuntime.SetTouchStateForTest(false, false, false, false);
        Signalis.VitaRuntime.SetRebindListening(false);

        // 4. Zero-Rewind typed per-layout controls.xml persistence under Application.persistentDataPath/save/controls.xml.
        string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vita_ctrl_test_" + System.Diagnostics.Process.GetCurrentProcess().Id);
        Application.persistentDataPath = tmpDir;
        try
        {
            Signalis.VitaControls.DeleteVitaControlsXml();
            int[] lActs, lPoles, lElems, lTypes, lRanges, lInvs;
            Assert(!Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                   "missing controls.xml returns false");
            string pth = Signalis.VitaControls.GetVitaControlsXmlPath();
            Assert(pth.EndsWith("controls.xml") && pth.IndexOf("save") >= 0, "persistentDataPath/save/controls.xml path");

            // Save custom Default (layoutId=0) map bindings including Rear/Front touch zones.
            Signalis.VitaControls.BeginVitaControlsSave();
            Signalis.VitaControls.StageVitaMapBindings(
                0, 0,
                new int[] { 5, 9, 29, 10, 6, 14 },
                new int[] { 0, 0, 0, 0, 0, 0 },
                new int[] { 4, 5, 8, 9, 8, 9 },
                new int[] { 1, 1, 0, 0, 1, 1 },
                new int[] { 0, 0, 1, 1, 0, 0 },
                new int[] { 0, 0, 0, 1, 0, 0 });
            Signalis.VitaControls.CommitVitaControlsSave();

            // Per-layout isolation: Alternate (layoutId=1) has no saved map; Default (layoutId=0) round-trips identically.
            Assert(!Signalis.VitaControls.TryLoadVitaMapBindings(0, 1, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                   "saved Default (0) must NOT load for Alternate (1)");
            Assert(Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                   "saved Default (0) loads cleanly");
            Assert(lActs.Length == 6 && lActs[0] == 5 && lElems[0] == 4 && lTypes[2] == 0 && lInvs[3] == 1 && lElems[4] == 8 && lElems[5] == 9,
                   "Default (0) bindings round-trip identically");

            // Saving Alternate (1) merges cleanly without clobbering Default (0).
            Signalis.VitaControls.BeginVitaControlsSave();
            Signalis.VitaControls.StageVitaMapBindings(
                0, 1,
                new int[] { 5 }, new int[] { 0 }, new int[] { 4 }, new int[] { 1 }, new int[] { 0 }, new int[] { 0 });
            Signalis.VitaControls.CommitVitaControlsSave();
            Assert(Signalis.VitaControls.LastSaveSucceeded && !System.IO.File.Exists(pth + ".tmp"),
                   "atomic CommitVitaControlsSave succeeded with no leftover .tmp");
            Assert(Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs) && lActs.Length == 6,
                   "Default (0) preserved when Alternate (1) saved");
            Assert(Signalis.VitaControls.TryLoadVitaMapBindings(0, 1, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs) && lActs.Length == 1,
                   "Alternate (1) saved independently");

            // Strict full-document validation, tokenizer negatives, and orphaned .bak recovery/abort.
            string goodXml = System.IO.File.ReadAllText(pth);
            string bakPath = pth + ".bak";
            System.IO.File.Delete(pth);
            System.IO.File.WriteAllText(bakPath, goodXml);
            Assert(Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs) && lActs.Length == 6,
                   "orphaned valid .bak recovered on load");
            Assert(System.IO.File.Exists(pth) && !System.IO.File.Exists(bakPath), "orphaned .bak moved back to controls.xml");

            System.IO.File.Delete(pth);
            System.IO.File.WriteAllText(bakPath, "<VitaControls version=\"1\" garbage>\n</VitaControls>\n");
            Signalis.VitaControls.BeginVitaControlsSave();
            Signalis.VitaControls.StageVitaMapBindings(
                0, 2, new int[] { 5 }, new int[] { 0 }, new int[] { 4 }, new int[] { 1 }, new int[] { 0 }, new int[] { 0 });
            Signalis.VitaControls.CommitVitaControlsSave();
            Assert(!Signalis.VitaControls.LastSaveSucceeded && !System.IO.File.Exists(pth) && System.IO.File.Exists(bakPath),
                   "orphaned corrupt .bak aborts merge cleanly");

            // Orphaned unreadable .bak (controls.xml absent, .bak exclusively locked) fails load and aborts merge cleanly.
            System.IO.File.WriteAllText(bakPath, goodXml);
            using (var fs = new System.IO.FileStream(bakPath, System.IO.FileMode.Open, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None))
            {
                Assert(!Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                       "orphaned unreadable .bak fails load cleanly");
                Signalis.VitaControls.BeginVitaControlsSave();
                Signalis.VitaControls.StageVitaMapBindings(
                    0, 2, new int[] { 5 }, new int[] { 0 }, new int[] { 4 }, new int[] { 1 }, new int[] { 0 }, new int[] { 0 });
                Signalis.VitaControls.CommitVitaControlsSave();
                Assert(!Signalis.VitaControls.LastSaveSucceeded, "orphaned unreadable .bak aborts merge cleanly");
            }
            Assert(!System.IO.File.Exists(pth) && System.IO.File.Exists(bakPath) && System.IO.File.ReadAllText(bakPath) == goodXml,
                   "orphaned unreadable .bak preserved without creating controls.xml");
            System.IO.File.Delete(bakPath);

            System.IO.File.WriteAllText(pth, goodXml.Replace("<VitaControls version=\"1\">", "<VitaControls version=\"1\" garbage>"));
            Assert(!Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                   "strict tokenizer rejects extra garbage in header");
            System.IO.File.WriteAllText(pth, goodXml.Replace("version=\"1\"", "version=\"1\" version='1'"));
            Assert(!Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                   "strict tokenizer rejects duplicate mixed-quote attr");

            string legacyXml = "<JoystickMap id=\"1\"/>\n";
            System.IO.File.WriteAllText(pth, legacyXml);
            Assert(!Signalis.VitaControls.TryLoadVitaMapBindings(0, 0, out lActs, out lPoles, out lElems, out lTypes, out lRanges, out lInvs),
                   "legacy Rewired XML rejected cleanly");
            Signalis.VitaControls.BeginVitaControlsSave();
            Signalis.VitaControls.StageVitaMapBindings(
                0, 2, new int[] { 5 }, new int[] { 0 }, new int[] { 4 }, new int[] { 1 }, new int[] { 0 }, new int[] { 0 });
            Signalis.VitaControls.CommitVitaControlsSave();
            Assert(!Signalis.VitaControls.LastSaveSucceeded && System.IO.File.ReadAllText(pth) == legacyXml,
                   "corrupt/unrecognized existing controls.xml aborts merge without overwriting");

            Signalis.VitaControls.DeleteVitaControlsXml();
            Assert(!System.IO.File.Exists(pth) && !System.IO.File.Exists(bakPath), "DeleteVitaControlsXml removes file and .bak");
        }
        finally
        {
            Application.persistentDataPath = "";
            try { if (System.IO.Directory.Exists(tmpDir)) System.IO.Directory.Delete(tmpDir, true); } catch { }
        }

        // 5. Vita element labels, Start cancel, Controls tab repurposing, and RebindMenu open/close lifecycle.
        Assert(Signalis.VitaControls.FormatVitaElementLabel("Left Shoulder") == "L", "LB -> L");
        Assert(Signalis.VitaControls.FormatVitaElementLabel("Right Shoulder") == "R", "RB -> R");
        Assert(Signalis.VitaControls.FormatVitaElementLabel("Left Trigger") == "Rear L", "LT -> Rear L");
        Assert(Signalis.VitaControls.FormatVitaElementLabel("Right Trigger") == "Rear R", "RT -> Rear R");
        Assert(Signalis.VitaControls.FormatVitaElementLabel("Left Stick Button") == "Touch L", "L3 -> Touch L");
        Assert(Signalis.VitaControls.FormatVitaElementLabel("Right Stick Button") == "Touch R", "R3 -> Touch R");
        Assert(Signalis.VitaControls.FormatVitaElementLabel("A") == "A", "face buttons stay untouched for PS glyphs");
        Assert(Signalis.VitaControls.IsVitaRebindCancelInput(0, 27, ""), "Escape cancels");
        Assert(Signalis.VitaControls.IsVitaRebindCancelInput(2, 0, "Start"), "Start cancels controller listening");
        Assert(!Signalis.VitaControls.IsVitaRebindCancelInput(2, 0, "Left Trigger"), "Rear L is bindable");

        // Controls tab patching + OpenVitaRebindMenu + OnRebindMenuOpened/Closed.
        var menuRoot = new GameObject("MenuOptions");
        var controlsTab = Child(menuRoot, "Controls");
        var senseRow = Child(controlsTab, "Mouse Aim Sens");
        var sensePc = senseRow.AddComponent<PcOnlyUiElement>();
        var senseLoc = senseRow.AddComponent<LocalizedTextMesh>();
        var senseTitle = senseRow.AddComponent<TMPro.TextMeshPro>();
        senseTitle.text = "Mouse Aim Sensitivity";
        var senseVal = Child(senseRow, "senseValue").AddComponent<TMPro.TextMeshPro>();
        var kbRow = Child(controlsTab, "KBLayout");
        var kbPc = kbRow.AddComponent<PcOnlyUiElement>();
        var kbLoc = kbRow.AddComponent<LocalizedTextMesh>();
        var kbTitle = kbRow.AddComponent<TMPro.TextMeshPro>();
        kbTitle.text = "Keyboard Layout";
        var kbState = Child(kbRow, "KBLayoutState").AddComponent<TMPro.TextMeshPro>();
        var kbPreviews = Child(kbRow, "Previews");
        var bindsGo = Child(menuRoot, "Binds");
        bindsGo.SetActive(false);
        var bindsComp = bindsGo.AddComponent<Component>();
        var topBtns = Child(bindsGo, "Top Buttons");
        var kbBtn = Child(topBtns, "KB");
        var cycleBtn = Child(topBtns, "CyclePad");
        var iconBtn = Child(topBtns, "IconStyleToggle");

        // Exercise direct delegate path (as wired by VitaOpt on Vita) without reflection.
        Signalis.VitaControls.SetTmpTextDirect = delegate(GameObject go, string s)
        {
            var t = go != null ? go.GetComponent<TMPro.TMP_Text>() : null;
            if (t == null) return false;
            t.text = s;
            return true;
        };
        var patchCtrl = typeof(Signalis.VitaControls).GetMethod(
            "PatchControlsTab", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert((bool)patchCtrl.Invoke(null, new object[] { menuRoot.transform }), "PatchControlsTab succeeds");
        Assert(senseRow.activeSelf && !sensePc.enabled && !senseLoc.enabled &&
               senseTitle.text == "Rear Deadzone" && senseVal.text == "15%",
               "Mouse Aim Sens repurposed as Rear Deadzone");
        Assert(kbRow.activeSelf && !kbPc.enabled && !kbLoc.enabled &&
               kbTitle.text == "Remap Controls" && kbState.text == "Customize" && !kbPreviews.activeSelf,
               "KBLayout repurposed as Remap Controls");

        Signalis.VitaControls.OpenVitaRebindMenu(menuRoot.transform);
        Assert(!controlsTab.activeSelf && bindsGo.activeSelf, "OpenVitaRebindMenu swaps Controls -> Binds");
        Signalis.VitaControls.OnRebindMenuOpened(bindsComp);
        Assert(!kbBtn.activeSelf && !cycleBtn.activeSelf && !iconBtn.activeSelf, "Binds hides PC-only top buttons");
        Signalis.VitaControls.OnRebindMenuClosed(bindsComp);
        Assert(controlsTab.activeSelf && !Signalis.VitaRuntime.IsRebindListening(), "closing Binds restores Controls tab");
        Signalis.VitaControls.SetTmpTextDirect = null;
        PlayerPrefs.DeleteAll();
    }

    static GameObject HeightFogFixture(int planes = 35)
    {
        var go = new GameObject("3pxHeightFog") { layer = 1 };
        go.transform.localScale = new Vector3(1, 1, 1);
        go.scene = new UnityEngine.SceneManagement.Scene { name = "PEN_Wreck", handle = 8 };
        go.transform.parent = new GameObject("Lighting Crashed Adjusted").transform;
        var fade = new Material(new Shader { name = "Standard" }) { name = "PEN_Cryo", alphaBlend = true };
        fade.SetColor("_Color", new Color(0.25f, 0.5f, 1f, 6f / 255f));
        go.AddComponent<MeshRenderer>().sharedMaterial = fade;
        var mesh = go.AddComponent<MeshFilter>().sharedMesh;
        mesh.vertices = new Vector3[4 * planes];
        mesh.normals = new Vector3[4 * planes];
        mesh.triangles = new int[6 * planes];
        mesh.bounds = new Bounds { center = new Vector3(0, 0, (planes - 1) / 2f) };
        int[] corners = { 0, 1, 2, 0, 2, 3 };
        for (int i = 0; i < planes; ++i)
        {
            int v = i * 4;
            mesh.vertices[v] = new Vector3(-1, -1, i);
            mesh.vertices[v + 1] = new Vector3(1, -1, i);
            mesh.vertices[v + 2] = new Vector3(1, 1, i);
            mesh.vertices[v + 3] = new Vector3(-1, 1, i);
            for (int j = 0; j < 4; ++j) mesh.normals[v + j] = Vector3.forward;
            for (int j = 0; j < 6; ++j) mesh.triangles[i * 6 + j] = v + corners[j];
        }
        return go;
    }

    static GameObject LowerDeckFogFixture(int planes = 35)
    {
        var go = HeightFogFixture(planes);
        var fade = go.GetComponent<MeshRenderer>().sharedMaterial;
        fade.name = "FHF-Penrose-LowerDeck";
        fade.mainTexture = new Texture { name = "WhitePixel01", width = 1, height = 1 };
        fade.albedoAlphaIsSmoothness = true;
        fade.SetColor("_Color", new Color(1, 1, 1, 3f / 255f));
        return go;
    }

    static void AssertHeightFogTint(Material tint, Material source, int layers)
    {
        Color color = tint.GetColor("_Color");
        Assert(tint != source && tint.shader == source.shader && tint.IsKeywordEnabled("_ALPHABLEND_ON"),
               "height fog clones the original fade material");
        float scatter = Signalis.VitaRuntime.HeightFogScatter(layers);
        Assert(Math.Abs(color.r - 0.25f * scatter) < 1e-6f &&
               Math.Abs(color.g - 0.5f * scatter) < 1e-6f &&
               Math.Abs(color.b - scatter) < 1e-6f,
               "height fog scales scattered light by layer-calibrated scatter");
        Assert(Math.Abs(Math.Pow(1 - color.a, layers) - Math.Pow(1 - 6.0 / 255, 35)) < 0.00001,
               "height fog preserves transmission through the stack");
        Assert(source.GetColor("_Color").Equals(new Color(0.25f, 0.5f, 1f, 6f / 255f)),
               "height fog leaves the source material color unchanged");
    }

    static void TestManagedFogStacks()
    {
        // The object name does not reliably indicate which stack mesh is attached.
        Environment.SetEnvironmentVariable("RADICAL_GAME_HEIGHT_FOG", "3");
        foreach (string name in new[] { "FHF-Neutral", "FakeHeightFog-Blue", "FakeHeightFog-test 1",
                                        "FakeHeightFog-Airlock", "MirrorFog", "FogTest2" })
        {
            int planes = name == "FakeHeightFog-Airlock" ? 127 : name == "FogTest2" ? 35 : 19;
            var go = name == "MirrorFog" || name == "FogTest2"
                ? HeightFogFixture(planes) : LowerDeckFogFixture(planes);
            if (name == "FakeHeightFog-Blue") go.name = "4pxHeightFog";
            go.scene.name = "RES_Residential";
            go.transform.parent.gameObject.name = "Chunk";
            var renderer = go.GetComponent<MeshRenderer>();
            var filter = go.GetComponent<MeshFilter>();
            var source = filter.sharedMesh;
            var fade = renderer.sharedMaterial;
            fade.name = name;
            Signalis.VitaRuntime.SetHeightFogActive(go, false);
            var mesh = filter.sharedMesh;
            var tint = renderer.sharedMaterial;
            Assert(go.activeSelf && mesh != source && mesh.vertices.Length == 12 &&
                   tint != fade && tint.mainTexture == fade.mainTexture,
                   "managed height stack outside Penrose: " + name);
            for (int i = 0; i < 3; ++i)
                Assert(mesh.vertices[i * 4].z == (2 * i + 1) * planes / 6,
                       "sample the authored plane count for " + name);
            Assert(Math.Abs(Math.Pow(1 - tint.GetColor("_Color").a, 3) -
                            Math.Pow(1 - fade.GetColor("_Color").a, planes)) < 0.00001,
                   "preserve full-stack transmission for " + name);
        }
        foreach (string name in new[] { "FHF-BIO", "LAB_lower_Fog", "END_Penrose" })
        {
            var go = LowerDeckFogFixture(name == "FHF-BIO" ? 19 : 35);
            var renderer = go.GetComponent<MeshRenderer>();
            var source = renderer.sharedMaterial;
            source.name = name;
            source.shader.name = "Shader Forge/VertexFog";
            var texture = source.mainTexture;
            if (name != "FHF-BIO")
            {
                texture.name = name == "LAB_lower_Fog" ? "Noise1" : "sf_noise_clouds_01";
                texture.width = texture.height = name == "LAB_lower_Fog" ? 256 : 1024;
            }
            Signalis.VitaRuntime.SetHeightFogActive(go, false);
            var tint = renderer.sharedMaterial;
            Assert(go.activeSelf && tint != source && tint.shader.name == "Standard" &&
                   tint.mainTexture == null && tint.renderQueue == 3000 &&
                   source.shader.name == "Shader Forge/VertexFog" && source.mainTexture == texture &&
                   source.renderQueue == -1, "only private VertexFog material uses the Standard fallback: " + name);
        }
    }

    static GameObject BatchedFogFixture(int planes)
    {
        var go = LowerDeckFogFixture();
        go.scene.name = "DET_Detention";
        go.transform.parent.gameObject.name = "Chunk";
        go.GetComponent<MeshFilter>().sharedMesh = new Mesh { isReadable = false, subMeshCount = 9 };
        var renderer = go.GetComponent<MeshRenderer>();
        renderer.isPartOfStaticBatch = true;
        renderer.sortingLayerID = 7;
        renderer.sortingOrder = -3;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.TwoSided;
        renderer.receiveShadows = true;
        // Half a turn around Y reverses the world X and Z corners of this local box.
        go.transform.position = new Vector3(20, -10, 40);
        go.transform.rotation = new Quaternion(0, 1, 0, 0);
        go.transform.localScale = new Vector3(4, 5, 2);
        float first = planes == 19 ? 0.662371f : 0.362010f;
        float last = planes == 19 ? 12.585059f : 12.670325f;
        renderer.bounds = new Bounds(new Vector3(20, -10, 40 - first - last),
                                     new Vector3(8, 10, 2 * (last - first)));
        return go;
    }

    static void TestBatchedFog(int planes)
    {
        const string key = "RADICAL_GAME_HEIGHT_FOG";
        var go = BatchedFogFixture(planes);
        var renderer = go.GetComponent<MeshRenderer>();
        var source = go.GetComponent<MeshFilter>().sharedMesh;
        var fade = renderer.sharedMaterial;
        Environment.SetEnvironmentVariable(key, "1");
        Signalis.VitaRuntime.SetHeightFogActive(go, false);
        Transform child = go.transform.Find("__SignalisHeightFog");
        Assert(go.activeSelf && !renderer.enabled && child != null && child.parent == go.transform &&
               child.localPosition.Equals(Vector3.zero) && child.localRotation.Equals(Quaternion.identity) &&
               child.localScale.Equals(new Vector3(1, 1, 1)), "static fog uses an identity child");
        var replacement = child.GetComponent<MeshRenderer>();
        var mesh = child.GetComponent<MeshFilter>().sharedMesh;
        var tint = replacement.sharedMaterial;
        Assert(child.gameObject.layer == go.layer && replacement.enabled && !replacement.isPartOfStaticBatch &&
               replacement.sortingLayerID == renderer.sortingLayerID && replacement.sortingOrder == renderer.sortingOrder &&
               replacement.shadowCastingMode == renderer.shadowCastingMode && replacement.receiveShadows &&
               mesh != source && tint != fade, "private non-batched renderer inherits layer and draw settings");
        int[] corners = { 0, 1, 2, 0, 2, 3 };
        float last = planes == 19 ? 12.585059f : 12.670325f;
        foreach (int layers in new[] { 1, 0, 3, 1 })
        {
            Environment.SetEnvironmentVariable(key, layers.ToString());
            Signalis.VitaRuntime.SetHeightFogActive(go, false);
            Assert(go.activeSelf == (layers > 0) && !renderer.enabled &&
                   go.GetComponent<MeshFilter>().sharedMesh == source && renderer.sharedMaterial == fade &&
                   source.subMeshCount == 9 && go.transform.childCount == 1 &&
                   child.GetComponent<MeshFilter>().sharedMesh == mesh && replacement.sharedMaterial == tint,
                   "quality changes reuse one child and leave the combined mesh intact");
            if (layers == 0) continue;
            Assert(mesh.vertices.Length == 4 * layers && mesh.triangles.Length == 6 * layers &&
                   Math.Abs(Math.Pow(1 - tint.GetColor("_Color").a, layers) - Math.Pow(1 - 3.0 / 255, planes)) < 0.00001,
                   "batched stack preserves transmission at each preview quality");
            for (int i = 0; i < layers; ++i)
            {
                int plane = (2 * i + 1) * planes / (2 * layers);
                float depth = (plane + 1) * last / planes;
                for (int j = 0; j < 4; ++j)
                {
                    Vector3 p = mesh.vertices[4 * i + j];
                    Assert(p.x == (j < 2 ? 1 : -1) && p.y == (j == 0 || j == 3 ? -1 : 1) &&
                           Math.Abs(p.z - depth) < 0.0001f && mesh.normals[4 * i + j].Equals(Vector3.forward),
                           "reconstructed quad matches the source in local coordinates");
                }
                for (int j = 0; j < 6; ++j)
                    Assert(mesh.triangles[6 * i + j] == 4 * i + corners[j], "static fog winding");
            }
        }
        foreach (Vector3 offset in new[] { new Vector3(1, 0, 0), new Vector3(0, 0, 1) })
        {
            var bad = BatchedFogFixture(planes);
            var badRenderer = bad.GetComponent<MeshRenderer>();
            badRenderer.bounds.max += offset;
            Signalis.VitaRuntime.SetHeightFogActive(bad, false);
            Assert(!bad.activeSelf && badRenderer.enabled && bad.transform.childCount == 0,
                   "unrecognized static bounds leave the original renderer intact and hidden");
        }
    }

    static void TestFogImposters(System.Reflection.FieldInfo vita)
    {
        const string key = "RADICAL_GAME_HEIGHT_FOG";
        Action<GameObject, bool> fog = Signalis.VitaRuntime.SetHeightFogActive;
        Action<GameObject, bool> imposter = Signalis.VitaRuntime.SetFogImposterActive;
        Environment.SetEnvironmentVariable(key, "1");

        // Detention's imposter is in both lists. The regular list runs first.
        var corridor = Child(Child(Child(new GameObject("Rooms"), "Detention"), "CellBlockCorridor"), "Chunk");
        var stack = BatchedFogFixture(19);
        stack.transform.SetParent(corridor.transform, false);
        var plane = Child(corridor, "ImposterFog");
        plane.scene = stack.scene;
        plane.layer = 1;
        plane.AddComponent<MeshRenderer>();
        imposter(plane, true);
        Assert(plane.activeSelf, "an unprepared stack cannot suppress the fallback");
        fog(stack, false);
        fog(plane, false);
        imposter(plane, true);
        Assert(stack.activeSelf && !plane.activeSelf, "regular and imposter passes draw one fog stack");
        vita.SetValue(null, false);
        imposter(plane, true);
        Assert(plane.activeSelf, "desktop honors the imposter activation argument");
        imposter(plane, false);
        Assert(!plane.activeSelf, "desktop honors the imposter deactivation argument");
        vita.SetValue(null, true);
        Environment.SetEnvironmentVariable(key, "0");
        fog(stack, false);
        imposter(plane, true);
        Assert(!stack.activeSelf && plane.activeSelf, "Off restores the original imposter");

        // A disabled shot can be prepared long before the camera is enabled.
        Environment.SetEnvironmentVariable(key, "3");
        var shot = Child(Child(new GameObject("Cutscenes"), "LAB Chimera End"), "LAB_Cho_3 Kneel");
        shot.SetActive(false);
        var camera = Child(Child(shot, "CameraPivot_Storyboard"), "Camera");
        var square = Child(camera, "Square");
        square.layer = 20;
        square.AddComponent<SpriteRenderer>();
        var lab = LowerDeckFogFixture();
        lab.scene.name = "LAB_Labyrinth";
        square.scene = lab.scene;
        lab.transform.SetParent(Child(shot, "Chunk").transform, false);
        lab.activeInHierarchy = false;
        var renderer = lab.GetComponent<MeshRenderer>();
        var source = renderer.sharedMaterial;
        var mesh = lab.GetComponent<MeshFilter>().sharedMesh;
        source.name = "LAB_lower_Fog";
        source.shader.name = "Shader Forge/VertexFog";
        source.mainTexture = new Texture { name = "Noise1", width = 256, height = 256 };
        Shader.missing = true;
        try { fog(lab, false); }
        finally { Shader.missing = false; }
        imposter(square, true);
        Assert(!lab.activeSelf && square.activeSelf && renderer.sharedMaterial == source &&
               lab.GetComponent<MeshFilter>().sharedMesh == mesh,
               "a missing Standard shader keeps the fallback and original resources");
        fog(lab, false);
        imposter(square, true);
        Assert(lab.activeSelf && !square.activeSelf && renderer.sharedMaterial.shader.name == "Standard",
               "retry prepares the LAB stack and suppresses its camera sprite before shot activation");

        var arena = Child(Child(Child(new GameObject("Rooms"), "Falke"), "Arena"), "Chunk");
        var boss = BatchedFogFixture(35);
        boss.scene.name = "BOS_Adler";
        boss.transform.SetParent(arena.transform, false);
        boss.GetComponent<MeshRenderer>().sharedMaterial = source;
        fog(boss, false);
        var lights = Child(Child(arena, "Arena_RES_Carpet"), "Lights");
        var overlay = Child(lights, "Imposter");
        overlay.scene = boss.scene;
        overlay.layer = 1;
        overlay.AddComponent<SpriteRenderer>();
        imposter(overlay, true);
        Assert(boss.activeSelf && !overlay.activeSelf, "arena stack suppresses the nested carpet imposter");

        var events = new GameObject("Events");
        var enabler = Child(events, "ImposterFogEnabler");
        enabler.scene = stack.scene;
        imposter(enabler, true);
        Assert(enabler.activeSelf, "non-height fog events retain their original behavior");
        imposter(enabler, false);
        Assert(!enabler.activeSelf, "Vita respects a disabled fallback");
    }

    static void TestHeightFog(System.Reflection.FieldInfo vita)
    {
        const string key = "RADICAL_GAME_HEIGHT_FOG";
        string before = Environment.GetEnvironmentVariable(key);
        Action<GameObject, bool> apply = Signalis.VitaRuntime.SetHeightFogActive;
        var go = HeightFogFixture();
        var filter = go.GetComponent<MeshFilter>();
        var renderer = go.GetComponent<MeshRenderer>();
        var original = filter.sharedMesh;
        var fade = renderer.sharedMaterial;
        try
        {
            Environment.SetEnvironmentVariable(key, "5");
            vita.SetValue(null, false);
            apply(go, false);
            Assert(!go.activeSelf, "desktop fog off");
            apply(go, true);
            Assert(go.activeSelf && filter.sharedMesh == original && renderer.sharedMaterial == fade,
                   "desktop fog uses original resources");
            vita.SetValue(null, true);
            foreach (string value in new[] { "0", "-1", "8", "bad" })
            {
                Environment.SetEnvironmentVariable(key, value);
                go.SetActive(true);
                apply(go, false);
                Assert(!go.activeSelf && filter.sharedMesh == original && renderer.sharedMaterial == fade,
                       "disabled height fog leaves assets alone: " + value);
            }

            Environment.SetEnvironmentVariable(key, "1");
            var single = HeightFogFixture();
            var singleRenderer = single.GetComponent<MeshRenderer>();
            singleRenderer.sharedMaterial = fade;
            apply(single, false);
            var midpoint = single.GetComponent<MeshFilter>().sharedMesh;
            Assert(single.activeSelf && midpoint.vertices.Length == 4 && midpoint.triangles.Length == 6,
                   "single-layer height fog draws one quad");
            for (int j = 0; j < 4; ++j)
                Assert(midpoint.vertices[j].Equals(original.vertices[17 * 4 + j]),
                       "single-layer height fog takes the middle plane");
            AssertHeightFogTint(singleRenderer.sharedMaterial, fade, 1);

            // Normal play starts in Maintenance and continues into Lower Gallery.
            var deck = LowerDeckFogFixture();
            var deckRenderer = deck.GetComponent<MeshRenderer>();
            var deckSource = deckRenderer.sharedMaterial;
            foreach (int layers in new[] { 1, 3, 0, 1 })
            {
                Environment.SetEnvironmentVariable(key, layers.ToString());
                apply(deck, false);
                Assert(deck.activeSelf == (layers != 0), "lower deck follows fog quality");
                if (layers == 0) continue;
                var deckTint = deckRenderer.sharedMaterial;
                Assert(deckTint != deckSource && deckTint.mainTexture == deckSource.mainTexture &&
                       deckTint.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A") &&
                       deck.GetComponent<MeshFilter>().sharedMesh.vertices.Length == 4 * layers,
                       "lower deck keeps the white texel and samples the selected planes");
                Assert(Math.Abs(Math.Pow(1 - deckTint.GetColor("_Color").a, layers) -
                                Math.Pow(1 - 3.0 / 255, 35)) < 0.00001,
                       "lower deck uses its own tint opacity across quality changes");
            }
            foreach (Action<Material> change in new Action<Material>[] {
                m => m.mainTexture.name = "OtherTexture",
                m => m.mainTexture.width = 2,
                m => m.mainTexture.height = 2,
                m => m.albedoAlphaIsSmoothness = false
            })
            {
                var other = LowerDeckFogFixture();
                change(other.GetComponent<MeshRenderer>().sharedMaterial);
                apply(other, false);
                Assert(!other.activeSelf, "reject incompatible lower deck material");
            }

            TestFogImposters(vita);
            TestManagedFogStacks();
            TestBatchedFog(19);
            TestBatchedFog(35);
            Environment.SetEnvironmentVariable(key, "5");
            apply(go, false);
            var mesh = filter.sharedMesh;
            var tint = renderer.sharedMaterial;
            Assert(go.activeSelf && mesh != original && tint != fade, "height fog uses private resources");
            Assert(mesh.vertices.Length == 20 && mesh.normals.Length == 20 && mesh.triangles.Length == 30 &&
                   mesh.bounds.center.z == 17, "five quads with original bounds");
            for (int i = 0; i < 5; ++i)
            {
                int plane = 3 + i * 7;
                for (int j = 0; j < 4; ++j)
                    Assert(mesh.vertices[4*i+j].Equals(original.vertices[4*plane+j]) &&
                           mesh.normals[4*i+j].z == 1, "height fog midpoint and normal");
                for (int j = 0; j < 6; ++j)
                    Assert(mesh.triangles[6*i+j] == original.triangles[j] + 4*i, "height fog winding");
            }
            AssertHeightFogTint(tint, fade, 5);
            Assert(original.vertices.Length == 140 && original.triangles.Length == 210,
                   "shared fog mesh unchanged");
            apply(go, false);
            Assert(go.activeSelf && filter.sharedMesh == mesh && renderer.sharedMaterial == tint,
                   "repeat application reuses mesh and material");

            // Invoke the callback directly. The stub does not simulate scene teardown or Awake.
            const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
            var ownerType = typeof(Signalis.VitaRuntime).GetNestedType("HeightFog", hidden);
            var owner = go.GetComponent(ownerType);
            Assert(owner != null && mesh.destroyRequests == 0 && tint.destroyRequests == 0,
                   "height fog retains its resources while active");
            ownerType.GetMethod("OnDestroy", hidden | System.Reflection.BindingFlags.Instance).Invoke(owner, null);
            Assert(mesh.destroyRequests == 1 && tint.destroyRequests == 1 &&
                   original.destroyRequests == 0 && fade.destroyRequests == 0,
                   "height fog cleanup schedules only the private mesh and material for destruction");

            foreach (Action<GameObject> exclude in new Action<GameObject>[] {
                g => g.name = "OtherFog",
                g => g.GetComponent<MeshRenderer>().sharedMaterial.name = "UnknownFog",
                g => g.GetComponent<MeshRenderer>().isPartOfStaticBatch = true,
                g => g.GetComponent<MeshRenderer>().enabled = false,
                g => g.GetComponent<MeshRenderer>().sharedMaterial.alphaBlend = false,
                g => g.GetComponent<MeshRenderer>().sharedMaterial.name = "FHF-Penrose-LowerDeck",
                g => g.GetComponent<MeshRenderer>().sharedMaterial.mainTexture = new Texture(),
                g => g.GetComponent<MeshRenderer>().sharedMaterial.shader.name = "Shader Forge/VertexFog",
                g => g.GetComponent<MeshFilter>().sharedMesh.isReadable = false,
                g => g.GetComponent<MeshFilter>().sharedMesh.subMeshCount = 2,
                g => g.GetComponent<MeshFilter>().sharedMesh.triangles[18] = 0
            })
            {
                var other = HeightFogFixture();
                exclude(other);
                apply(other, false);
                Assert(!other.activeSelf && other.GetComponent<MeshFilter>().sharedMesh.vertices.Length == 140,
                       "ineligible or malformed fog remains off");
            }
        }
        finally
        {
            vita.SetValue(null, true);
            Environment.SetEnvironmentVariable(key, before);
        }
    }

    static void TestFogQuality(System.Reflection.FieldInfo vita)
    {
        const string pref = "VitaFogQuality", key = "RADICAL_GAME_HEIGHT_FOG";
        string before = Environment.GetEnvironmentVariable(key);
        var menu = new GameObject("OptionsManager").AddComponent<OptionsMenu>();
        var go = HeightFogFixture();
        var filter = go.GetComponent<MeshFilter>();
        var renderer = go.GetComponent<MeshRenderer>();
        var source = filter.sharedMesh;
        var fade = renderer.sharedMaterial;
        Action<int> cycle = delta => Signalis.VitaControls.CycleVitaFogQuality(menu, delta);
        try
        {
            Environment.SetEnvironmentVariable(key, null);
            PlayerPrefs.Clear();
            vita.SetValue(null, false);
            menu.Mirror.text = "ON";
            const string fogKey = "OptionsHint ReflexControllerInter";
            Assert(Signalis.VitaControls.FormatGraphicsHint(fogKey, "reflections") == "reflections",
                   "desktop keeps localized reflection hint");
            cycle(1);
            Signalis.VitaRuntime.SaveAndApplyFogQuality(3);
            Signalis.VitaControls.RefreshVitaGraphicsLabels(menu);
            Assert(menu.Mirror.text == "ON" && !menu.unsavedChanges && menu.sfxCalls == 0 &&
                   !PlayerPrefs.HasKey(pref), "desktop keeps stock mirror controls");
            vita.SetValue(null, true);
            FogMirrorManager.heightFog = go;
            Signalis.VitaRuntime.ApplyLowSpecGameToggles();
            menu.SimulateLoadWithVitaHook();
            Assert(menu.Mirror.text == "Low" && !PlayerPrefs.HasKey(pref),
                   "fresh settings select Low without writing a preference");

            string fogHint = Signalis.VitaControls.FormatGraphicsHint(fogKey, "reflections");
            Assert(fogHint == "Height fog. More layers can lower FPS." &&
                   Signalis.VitaControls.FormatGraphicsHint("OptionsHint BackCalibrate", "calibrate") == "calibrate",
                   "focus replaces the Vita fog hint and leaves unrelated localized hints intact");
            var mesh = filter.sharedMesh;
            var tint = renderer.sharedMaterial;
            Action<int[]> checkPlanes = planes =>
            {
                Assert(go.activeSelf && mesh != source && filter.sharedMesh == mesh && renderer.sharedMaterial == tint &&
                       mesh.vertices.Length == 4 * planes.Length && mesh.normals.Length == 4 * planes.Length &&
                       mesh.triangles.Length == 6 * planes.Length && mesh.bounds.center.z == 17,
                       "preview reuses private fog resources for layer count " + planes.Length);
                for (int i = 0; i < planes.Length; ++i)
                    Assert(mesh.vertices[4*i].z == planes[i], "preview samples the original planes");
                AssertHeightFogTint(tint, fade, planes.Length);
            };
            checkPlanes(new[] { 17 });
            cycle(-1);
            Assert(menu.Mirror.text == "Off" && !go.activeSelf && menu.HintText.text == fogHint &&
                   menu.unsavedChanges && menu.sfxCalls == 1, "Low to Off updates the hint and plays one sound");
            cycle(1);
            Assert(menu.Mirror.text == "Low", "Off to Low");
            checkPlanes(new[] { 17 });
            cycle(1);
            Assert(menu.Mirror.text == "High", "Low goes directly to High");
            checkPlanes(new[] { 5, 17, 29 });
            cycle(1);
            Assert(menu.Mirror.text == "Off" && !go.activeSelf, "High wraps right to Off");
            cycle(-1);
            Assert(menu.Mirror.text == "High" && menu.Fog.text == "60 FPS" && QualitySettings.vSyncCount == 1,
                   "Off wraps left to High without changing FPS Cap");
            checkPlanes(new[] { 5, 17, 29 });
            menu.refreshLabels();
            Assert(menu.Mirror.text == "OFF", "stock refresh writes the mirror flag");
            Signalis.VitaControls.RefreshVitaGraphicsLabels(menu);
            Assert(menu.Mirror.text == "High", "graphics postfix restores preview after stock refresh");
            Signalis.VitaControls.SyncScalingFromSettings();
            checkPlanes(new[] { 17 });
            Assert(Signalis.VitaRuntime.ActiveFogQuality == 1 &&
                   PlayerPrefs.setIntCalls == 0 && PlayerPrefs.saveCalls == 0,
                   "Back restores Low without writing previews");

            cycle(1);
            Signalis.VitaControls.ApplyVitaOptions(menu);
            Signalis.VitaControls.ApplyVitaOptions(menu);
            Assert(PlayerPrefs.GetInt(pref, -1) == 3 && PlayerPrefs.setIntCalls == 1 && PlayerPrefs.saveCalls == 1,
                   "repeated Apply saves High once");
            cycle(-1);
            Assert(menu.Mirror.text == "Low", "High goes directly to Low");
            checkPlanes(new[] { 17 });
            Signalis.VitaControls.SyncScalingFromSettings();
            checkPlanes(new[] { 5, 17, 29 });
            Assert(Signalis.VitaRuntime.ActiveFogQuality == 3, "Back restores saved High");

            foreach (string value in new[] { "0", "bad", "-1", "8" })
            {
                Environment.SetEnvironmentVariable(key, value);
                FogMirrorManager.setFog(false);
                Assert(!go.activeSelf, "explicit override disables saved High: " + value);
            }
            Environment.SetEnvironmentVariable(key, "2");
            FogMirrorManager.setFog(false);
            checkPlanes(new[] { 8, 26 });
            Environment.SetEnvironmentVariable(key, "7");
            FogMirrorManager.setFog(false);
            checkPlanes(new[] { 2, 7, 12, 17, 22, 27, 32 });
            Environment.SetEnvironmentVariable(key, null);
            FogMirrorManager.setFog(false);
            checkPlanes(new[] { 5, 17, 29 });
            Assert(Signalis.VitaRuntime.ActiveFogQuality == 3 && PlayerPrefs.GetInt(pref) == 3,
                   "benchmark overrides leave selected and saved quality unchanged");

            PlayerPrefs.SetInt(pref, 0);
            menu.SimulateLoadWithVitaHook();
            Assert(menu.Mirror.text == "Off" && !go.activeSelf && PlayerPrefs.setIntCalls == 2 && PlayerPrefs.saveCalls == 1,
                   "Load honors explicit Off before automatic Apply");
            var disabled = HeightFogFixture();
            var original = disabled.GetComponent<MeshFilter>().sharedMesh;
            var originalFade = disabled.GetComponent<MeshRenderer>().sharedMaterial;
            Signalis.VitaRuntime.SetHeightFogActive(disabled, false);
            Assert(!disabled.activeSelf && disabled.GetComponent<MeshFilter>().sharedMesh == original &&
                   disabled.GetComponent<MeshRenderer>().sharedMaterial == originalFade, "saved Off allocates no fog resources");
            Signalis.VitaControls.ApplyVitaDefaults(menu);
            Assert(menu.Mirror.text == "Low" && PlayerPrefs.GetInt(pref) == 0, "Defaults previews Low until Apply");
            checkPlanes(new[] { 17 });
            Signalis.VitaControls.ApplyVitaOptions(menu);
            Assert(PlayerPrefs.GetInt(pref, -1) == 1 && PlayerPrefs.setIntCalls == 3 && PlayerPrefs.saveCalls == 2,
                   "Apply saves restored Low once");
            foreach (int invalid in new[] { -1, 2, 4 })
            {
                PlayerPrefs.SetInt(pref, invalid);
                int writes = PlayerPrefs.setIntCalls;
                menu.SimulateLoadWithVitaHook();
                Assert(menu.Mirror.text == "Low" && PlayerPrefs.GetInt(pref) == invalid &&
                       PlayerPrefs.setIntCalls == writes && PlayerPrefs.saveCalls == 2,
                       "legacy Medium or invalid preference loads as Low without rewriting it");
                Signalis.VitaRuntime.ApplyFogQuality(3);
                Signalis.VitaRuntime.ApplyFogQuality(invalid);
                Assert(Signalis.VitaRuntime.ActiveFogQuality == 1, "unsupported preview falls back to Low");
                checkPlanes(new[] { 17 });
            }
            Signalis.VitaControls.ToggleVitaFpsCap(menu);
            cycle(1);
            Assert(Signalis.VitaControls.FormatGraphicsHint("OptionsHint FogControllerInter", "fog").Contains("30 FPS"),
                   "the previous fog row describes the active cap on focus");
            Assert(menu.Fog.text == "30 FPS" && menu.Mirror.text == "High" &&
                   QualitySettings.vSyncCount == 2 && !PlayerPrefs.HasKey("VitaFpsCap"),
                   "30 FPS and High preview together before Apply");
            Signalis.VitaControls.ApplyVitaOptions(menu);
            menu.SimulateLoadWithVitaHook();
            Assert(menu.Fog.text == "30 FPS" && menu.Mirror.text == "High" &&
                   QualitySettings.vSyncCount == 2 && PlayerPrefs.GetInt("VitaFpsCap") == 1 &&
                   PlayerPrefs.GetInt(pref) == 3, "Apply and reload retain both preferences");
            cycle(1);
            Assert(!go.activeSelf && QualitySettings.vSyncCount == 2, "turning fog off keeps the 30 FPS lock");
            Signalis.VitaControls.SyncScalingFromSettings();
            checkPlanes(new[] { 5, 17, 29 });
            Assert(QualitySettings.vSyncCount == 2 && PlayerPrefs.GetInt("VitaFpsCap") == 1 &&
                   PlayerPrefs.GetInt(pref) == 3, "discard restores High without changing the cap");
            Assert(!FogMirrorManager.fogEnabled && !FogMirrorManager.mirrorsEnabled &&
                   FogMirrorManager.trueFogTransitions == 0, "fog previews keep stock effects disabled");
        }
        finally
        {
            vita.SetValue(null, true);
            FogMirrorManager.heightFog = null;
            PlayerPrefs.Clear();
            Signalis.VitaRuntime.LoadAndApplyFpsCap();
            Signalis.VitaRuntime.LoadAndApplyFogQuality();
            Environment.SetEnvironmentVariable(key, before);
        }
    }

    static void TestAtmosphere()
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
        Type type = typeof(Signalis.VitaRuntime).GetNestedType("RoomAtmosphere", hidden);
        var atmosphere = (Behaviour)Activator.CreateInstance(type, true);
        atmosphere.gameObject = new GameObject("Main Camera");
        var overlay = atmosphere.gameObject.AddComponent<ScreenOverlay>();
        var render = type.GetMethod("OnRenderImage", hidden | System.Reflection.BindingFlags.Instance);
        var targets = new object[] { new RenderTexture(), new RenderTexture() };
        Action draw = () => render.Invoke(atmosphere, targets);
        draw();
        Assert(Graphics.copies == 1 && Graphics.effects == 0, "missing fog material");
        type.GetMethod("Configure").Invoke(atmosphere, new object[] { new Color(0.5f, 0.25f, 0.125f, 7f) });
        overlay.intensity = 1f;
        draw();
        overlay.intensity = 0.999f;
        draw();
        Assert(Graphics.copies == 3 && Graphics.effects == 0, "black fade bypass");
        overlay.intensity = 0.5f;
        draw();
        Color fog = Graphics.lastEffect.fog;
        Assert(fog.r == 0.25f && fog.g == 0.125f && fog.b == 0.0625f && fog.a == 7f, "partial fade");
        overlay.intensity = 1f;
        overlay.enabled = false;
        draw();
        Assert(Graphics.effects == 2 && Graphics.lastEffect.fog.r == 0.5f, "disabled overlay restores fog");

        // Previewing Off and returning to High must update the same camera
        // even if the player has not left the room.
        const string key = "RADICAL_GAME_HEIGHT_FOG";
        string before = Environment.GetEnvironmentVariable(key);
        int quality = Signalis.VitaRuntime.ActiveFogQuality;
        try
        {
            Environment.SetEnvironmentVariable(key, null);
            Type monitor = typeof(Signalis.VitaRuntime).GetNestedType("VitaCameraMonitor", hidden);
            var watcher = Activator.CreateInstance(monitor, true);
            const System.Reflection.BindingFlags instance = hidden | System.Reflection.BindingFlags.Instance;
            var camera = new GameObject("Main Camera").AddComponent<Camera>();
            monitor.GetField("_roomCamera", instance).SetValue(watcher, camera);
            monitor.GetField("_currentRoom", instance).SetValue(watcher, typeof(PlayerState).GetField("currentRoom"));
            var sync = monitor.GetMethod("SyncAtmosphere", instance);
            foreach (string scene in new[] { "BOS_Adler", "LAB_Labyrinth" })
            {
                var room = new GameObject(scene == "BOS_Adler" ? "Arena" : "Sacrifice");
                room.scene.name = scene;
                PlayerState.currentRoom = room.transform;
                foreach (int q in new[] { 1, 0, 3 })
                {
                    Signalis.VitaRuntime.ApplyFogQuality(q);
                    sync.Invoke(watcher, null);
                    var effect = (Behaviour)camera.gameObject.GetComponent(type);
                    Assert(effect != null && effect.enabled == (q != 0), "room haze follows fog preview in " + scene);
                }
            }
        }
        finally
        {
            PlayerState.currentRoom = null;
            Environment.SetEnvironmentVariable(key, before);
            Signalis.VitaRuntime.ApplyFogQuality(quality);
        }
    }

    static void TestVita()
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
        Type runtime = typeof(Signalis.VitaRuntime);
        runtime.GetField("s_TargetChecked", hidden | System.Reflection.BindingFlags.Static).SetValue(null, true);
        var vita = runtime.GetField("s_IsVita", hidden | System.Reflection.BindingFlags.Static);
        vita.SetValue(null, false);
        Assert(Signalis.VitaControls.PromptBinding("pc", false, 1, true) == "pc", "PC passthrough");
        vita.SetValue(null, true);
        PlayerPrefs.SetInt("VitaFogQuality", 3);
        Assert(Signalis.VitaRuntime.ActiveFogQuality == 3, "first fog query loads saved High before Options");
        PlayerPrefs.Clear();
        Signalis.VitaRuntime.LoadAndApplyFogQuality();
        Assert(Signalis.VitaRuntime.ActiveFogQuality == 1, "no fog preference defaults to Low before Options");
        Func<string, bool, int, bool, string> bind = Signalis.VitaControls.PromptBinding;
        Assert(bind("W", true, 1, true) == "W", "keyboard passthrough");
        LayoutSwitcher.c = 1;
        Assert(bind("", false, 2, true) == "X" && bind("", false, 14, true) == "B", "layout 1 before Options");
        LayoutSwitcher.c = 2;
        Assert(bind("", false, 2, true) == "B" && bind("", false, 4, true) == "A", "layout 2 before Options");
        LayoutSwitcher.c = 0;
        Assert(bind("", false, 2, true) == "A", "default layout");
        Assert(bind("", false, 0, true) == "DLeft" && bind("", false, 0, false) == "DRight", "movement polarity");
        foreach (int axis in new int[] { 11, 22 })
            Assert(bind("", false, axis, true) == "DRight" && bind("", false, axis, false) == "DLeft", "axis " + axis);
        Assert(bind("", false, 1, false) == "DDown", "Map");
        Assert(bind("", false, 1, true) == "DUp", "Diagnostics");
        Assert(bind("Left Trigger", false, 5, true) == "L2", "Aim");
        Assert(bind("Right Trigger", false, 9, true) == "R2", "Shoot");
        Assert(bind("", false, 5, true) == "L2" && bind("", false, 9, true) == "R2",
               "default Aim and Attack prompts use rear touch");
        Assert(bind("", false, 29, true) == "L1" && bind("", false, 10, true) == "R1",
               "default Tool and Reload prompts use shoulder buttons");
        Assert(bind("Left Bumper", false, 5, true) == "L1" && bind("Right Bumper", false, 9, true) == "R1",
               "custom Aim and Attack prompts follow saved shoulder bindings");
        Assert(bind("Y", false, 2, true) == "Y", "custom layout");
        foreach (int action in new int[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 14, 16, 17, 21, 29 })
            Assert(!String.IsNullOrEmpty(bind("", false, action, true)), "missing action " + action);

        // Verify native Fit=1 default, saved-preference persistence (0/1/2), and OptionsMenu scaling helpers.
        ScalingManager.scalingType = 0;
        ScalingManager.CurrentResolution = new Vector2(0f, 0f);
        SettingsFile.fit = 1;
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(ScalingManager.scalingType == 1, "default Fit=1 synced");
        Assert(ScalingManager.CurrentResolution.x == 960f && ScalingManager.CurrentResolution.y == 544f,
               "CurrentResolution seeded from Screen");
        SettingsFile.fit = 0;
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(ScalingManager.scalingType == 0, "saved Integer=0 preserved");
        SettingsFile.fit = 2;
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(ScalingManager.scalingType == 2, "saved Stretch=2 preserved");
        SettingsFile.fit = 99;
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(ScalingManager.scalingType == 1, "invalid fit falls back to Fit=1");

        var optMgr = new GameObject("OptionsManager").AddComponent<OptionsMenu>();
        optMgr.fitMode = 2;
        optMgr.selectedRes = 3;
        DebugButton.grain = true;
        SettingsFile.noise = true;
        SettingsFile.jtac = true;
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(ScalingManager.scalingType == 2 && SettingsFile.fit == 2, "ApplyVitaOptions applies and saves Fit");
        Assert(optMgr.resolutions.Count == 1 && optMgr.resolutions[0].m_Width == 960 &&
               optMgr.resolutions[0].m_Height == 544 && optMgr.selectedRes == 0 && optMgr.saveCalls == 1,
               "empty resolutions seeded with 960x544 and selectedRes clamped on save");
        Assert(!DebugButton.grain && !SettingsFile.noise && !SettingsFile.jtac,
               "ApplyVitaOptions keeps grain and decal lasers disabled across SaveChanges");

        FogMirrorManager.fogEnabled = FogMirrorManager.mirrorsEnabled = EnemyFXOption.ComplexEnemyFX = true;
        DebugButton.grain = true;
        SettingsFile.noise = true;
        optMgr.fitMode = 0;
        optMgr.resolutions.Clear();
        optMgr.selectedRes = -1;
        Signalis.VitaControls.ApplyVitaDefaults(optMgr);
        Assert(optMgr.fitMode == 1 && ScalingManager.scalingType == 1, "Defaults restores Fit=1 on Vita");
        Assert(!FogMirrorManager.fogEnabled && !FogMirrorManager.mirrorsEnabled && !EnemyFXOption.ComplexEnemyFX &&
               !DebugButton.grain && !SettingsFile.noise,
               "Defaults keeps Vita low-spec toggles and DebugButton.grain off");
        Assert(optMgr.refreshCalls == 1, "Defaults refreshes labels");
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(optMgr.saveCalls == 2 && !SettingsFile.noise && !DebugButton.grain && optMgr.selectedRes == 0,
               "Defaults -> ApplySettings keeps noise=false and valid resolution");

        // Live DebugButton controller isolation: (a) multiple controllers, (b) repeated calls,
        // (c) throwing controller followed by healthy controller + rollback recovery on retry.
        var dbThrow = new GameObject("DebugBtnThrow").AddComponent<DebugButton>();
        dbThrow.throwMidToggle = true;
        var dbHealthy1 = new GameObject("DebugBtnHealthy1").AddComponent<DebugButton>();
        var dbHealthy2 = new GameObject("DebugBtnHealthy2").AddComponent<DebugButton>();
        Resources.sceneObjects = new UnityEngine.Object[] { dbThrow, dbHealthy1, dbHealthy2 };

        SettingsFile.fit = 0;
        DebugButton.grain = true;
        SettingsFile.noise = true;
        Signalis.VitaControls.OnSettingsLoaded();
        Assert(ScalingManager.scalingType == 0 && !DebugButton.grain && !SettingsFile.noise,
               "OnSettingsLoaded applies saved fit and enforces low-spec policy");
        Assert(!dbThrow.nograin && dbThrow.effectsEnabled && dbThrow.toggleCount == 0,
               "throwing DebugButton rolled back nograin for future retry");
        Assert(dbHealthy1.nograin && !dbHealthy1.effectsEnabled && dbHealthy1.toggleCount == 1 &&
               dbHealthy2.nograin && !dbHealthy2.effectsEnabled && dbHealthy2.toggleCount == 1,
               "subsequent healthy DebugButtons still disabled despite earlier throw");

        // Repeated call: healthy controllers stay disabled (idempotent), fixed controller recovers on retry.
        dbThrow.throwMidToggle = false;
        Signalis.VitaControls.OnSettingsLoaded();
        Assert(dbThrow.nograin && !dbThrow.effectsEnabled && dbThrow.toggleCount == 1,
               "recovered DebugButton disables grain on retry");
        Assert(dbHealthy1.toggleCount == 1 && dbHealthy2.toggleCount == 1 && !DebugButton.grain,
               "repeated OnSettingsLoaded is idempotent on already-disabled controllers");
        Resources.sceneObjects = new UnityEngine.Object[0];

        Signalis.VitaControls.UpdateVitaScale(optMgr);
        Assert(optMgr.refreshCalls == 2 && optMgr.scaleText.text == "640x360",
               "UpdateVitaScale safely formats 640x360 and refreshes labels with empty resolutions");

        // Both directions toggle between the two persisted IDs, including the wrap back to 0.
        optMgr.unsavedChanges = false;
        optMgr.sfxCalls = 0;
        foreach (int delta in new int[] { 1, -1 })
        {
            Signalis.VitaControls.CycleVitaRenderMode(optMgr, delta);
            Assert(optMgr.scale == 2 && optMgr.scaleText.text == "960x544 (Native)" &&
                   optMgr.unsavedChanges && optMgr.HintText.text.Contains("960x544") &&
                   Signalis.VitaControls.ActiveRenderMode == 2 && ScalingManager.scaleMode == 0 &&
                   SettingsFile.scale == 0, "preview native without saving, direction=" + delta);
            Signalis.VitaControls.CycleVitaRenderMode(optMgr, delta);
            Assert(optMgr.scale == 0 && optMgr.scaleText.text == "640x360" &&
                   optMgr.HintText.text.Contains("640x360") && Signalis.VitaControls.ActiveRenderMode == 0,
                   "return to default resolution, direction=" + delta);
        }
        Assert(optMgr.sfxCalls == 4, "each resolution change plays one sound");

        // Native retains its original ID across Load's desktop resolution clamp and SaveChanges().
        Signalis.VitaControls.CycleVitaRenderMode(optMgr, 1);
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(SettingsFile.scale == 2, "ApplyVitaOptions persists SettingsFile.scale=2");
        optMgr.SimulateLoadWithVitaHook();
        Assert(SettingsFile.scale == 2 && optMgr.scale == 2 && optMgr.scaleText.text == "960x544 (Native)" &&
               ScalingManager.scaleMode == 0, "OptionsMenu.Load preserves native resolution");
        Signalis.VitaControls.CycleVitaRenderMode(optMgr, -1);
        Assert(Signalis.VitaControls.ActiveRenderMode == 0 && SettingsFile.scale == 2,
               "previewing the default keeps the saved native resolution");
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(Signalis.VitaControls.ActiveRenderMode == 2, "Back cancels preview and restores native resolution");

        // Previous releases persisted ID 1. Opening the menu must save the fallback without changing fitting.
        foreach (int invalidScale in new int[] { 1, -1, 3 })
        {
            SettingsFile.scale = invalidScale;
            SettingsFile.fit = 2;
            optMgr.SimulateLoadWithVitaHook();
            Assert(SettingsFile.scale == 0 && SettingsFile.fit == 2 && optMgr.scale == 0 && optMgr.fitMode == 2 &&
                   Signalis.VitaControls.ActiveRenderMode == 0 && optMgr.scaleText.text == "640x360",
                   "unsupported resolution falls back to 640x360, previous ID=" + invalidScale);
        }
        Signalis.VitaControls.CycleVitaRenderMode(optMgr, 1);
        Assert(Signalis.VitaControls.ActiveRenderMode == 2 && SettingsFile.scale == 0,
               "native preview leaves the migrated default in place");
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(Signalis.VitaControls.ActiveRenderMode == 0, "Back cancels preview and restores default resolution");

        // Active-menu profile switch (LoadSettings -> OnSettingsLoaded) applies new profile's scale & fit cleanly.
        SettingsFile.fit = 0;
        SettingsFile.scale = 2;
        Signalis.VitaControls.OnSettingsLoaded();
        Assert(ScalingManager.scalingType == 0 && Signalis.VitaControls.ActiveRenderMode == 2,
               "profile switch applies new profile fit=0 scale=2");

        // Defaults restores fit=1, scale=0 (640x360), and FPS Cap=0 (60 FPS).
        Signalis.VitaControls.ApplyVitaDefaults(optMgr);
        Assert(optMgr.fitMode == 1 && optMgr.scale == 0 && optMgr.scaleText.text == "640x360" &&
               optMgr.Fog.text == "60 FPS" && QualitySettings.vSyncCount == 1 && Application.targetFrameRate == -1,
               "ApplyVitaDefaults resets fit=1, scale=0, and FPS Cap=60 FPS");
        SettingsFile.fit = 1;
        SettingsFile.scale = 0;
        Signalis.VitaControls.SyncScalingFromSettings();

        // Verify Vita FPS Cap (Row 2 repurposed Graphics/Fog: 60 FPS [vSyncCount=1] <-> 30 FPS [vSyncCount=2]):
        // boot load, live toggle, Fog untouched, refreshLabels postfix, PlayerPrefs persistence across Load/Save,
        // OnDisable revert without save, Defaults reset, and vSyncCount drift enforcement!
        PlayerPrefs.Clear();
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = 120;
        var fpsLoadedField = runtime.GetField("s_FpsCapLoaded", hidden | System.Reflection.BindingFlags.Static);
        fpsLoadedField.SetValue(null, false);
        runtime.GetMethod("ApplyQualitySettings", hidden | System.Reflection.BindingFlags.Static).Invoke(null, null);
        Assert(QualitySettings.vSyncCount == 1 && Application.targetFrameRate == -1,
               "default boot applies 60 FPS (vSyncCount=1, targetFrameRate=-1)");

        // Persisted 30 FPS cap in PlayerPrefs applied at boot before opening Options.
        PlayerPrefs.SetInt("VitaFpsCap", 1);
        fpsLoadedField.SetValue(null, false);
        QualitySettings.vSyncCount = 0;
        runtime.GetMethod("ApplyQualitySettings", hidden | System.Reflection.BindingFlags.Static).Invoke(null, null);
        Assert(QualitySettings.vSyncCount == 2 && Application.targetFrameRate == -1,
               "boot loads persisted 30 FPS cap (vSyncCount=2) from PlayerPrefs");

        // Reset PlayerPrefs to default (60 FPS) and exercise interactive Options flow.
        PlayerPrefs.Clear();
        fpsLoadedField.SetValue(null, false);
        optMgr.SimulateLoadWithVitaHook();
        Assert(QualitySettings.vSyncCount == 1 && Application.targetFrameRate == -1 && optMgr.Fog.text == "60 FPS" &&
               PlayerPrefs.setIntCalls == 0 && PlayerPrefs.saveCalls == 0,
               "OptionsMenu.Load shows 60 FPS by default and skips redundant PlayerPrefs write/save");

        // Toggle 60 FPS -> 30 FPS: live preview, unsavedChanges, SFX, HintText, Fog stays false, PlayerPrefs untouched!
        FogMirrorManager.fogEnabled = false;
        FogMirrorManager.trueFogTransitions = 0;
        optMgr.unsavedChanges = false;
        int prevSfx = optMgr.sfxCalls;
        int prevPrefSetInts = PlayerPrefs.setIntCalls;
        int prevPrefSaves = PlayerPrefs.saveCalls;
        Signalis.VitaControls.ToggleVitaFpsCap(optMgr);
        Assert(QualitySettings.vSyncCount == 2 && Application.targetFrameRate == -1 &&
               optMgr.Fog.text == "30 FPS" && optMgr.unsavedChanges && optMgr.sfxCalls == prevSfx + 1 &&
               !String.IsNullOrEmpty(optMgr.HintText.text) && !FogMirrorManager.fogEnabled &&
               PlayerPrefs.GetInt("VitaFpsCap", 0) == 0 &&
               PlayerPrefs.setIntCalls == prevPrefSetInts && PlayerPrefs.saveCalls == prevPrefSaves,
               "ToggleVitaFpsCap live-previews 30 FPS without mutating Fog or PlayerPrefs before Apply");

        // refreshLabels() postfix keeps "30 FPS" instead of stock "OFF".
        optMgr.refreshLabels();
        Assert(optMgr.Fog.text == "OFF", "stock refreshLabels writes OFF before postfix");
        Signalis.VitaControls.RefreshVitaGraphicsLabels(optMgr);
        Assert(optMgr.Fog.text == "30 FPS", "RefreshVitaGraphicsLabels restores 30 FPS after refreshLabels");

        // Back / OnDisable without Apply reverts live 30 FPS preview back to saved 60 FPS without touching PlayerPrefs!
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(QualitySettings.vSyncCount == 1 && Application.targetFrameRate == -1 &&
               PlayerPrefs.GetInt("VitaFpsCap", 0) == 0 &&
               PlayerPrefs.setIntCalls == prevPrefSetInts && PlayerPrefs.saveCalls == prevPrefSaves,
               "OnDisable reverts unsaved 30 FPS preview back to saved 60 FPS without flushing PlayerPrefs");

        // Toggling 60 -> 30 -> 60 and hitting Apply (net unchanged) skips PlayerPrefs write/save!
        Signalis.VitaControls.ToggleVitaFpsCap(optMgr);
        Signalis.VitaControls.ToggleVitaFpsCap(optMgr);
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(QualitySettings.vSyncCount == 1 && PlayerPrefs.setIntCalls == prevPrefSetInts &&
               PlayerPrefs.saveCalls == prevPrefSaves,
               "ApplyVitaOptions skips PlayerPrefs write/save when net FPS cap is unchanged");

        // Toggle to 30 FPS and Apply: persists to PlayerPrefs and survives OnDisable + OptionsMenu.Load()!
        Signalis.VitaControls.ToggleVitaFpsCap(optMgr);
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(QualitySettings.vSyncCount == 2 && Application.targetFrameRate == -1 &&
               PlayerPrefs.GetInt("VitaFpsCap", 0) == 1 &&
               PlayerPrefs.setIntCalls == prevPrefSetInts + 1 && PlayerPrefs.saveCalls == prevPrefSaves + 1 &&
               optMgr.Fog.text == "30 FPS",
               "ApplyVitaOptions persists changed 30 FPS cap to PlayerPrefs once");
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(PlayerPrefs.setIntCalls == prevPrefSetInts + 1 && PlayerPrefs.saveCalls == prevPrefSaves + 1,
               "repeated ApplyVitaOptions with unchanged 30 FPS skips redundant PlayerPrefs write/save");
        Signalis.VitaControls.SyncScalingFromSettings();
        Assert(QualitySettings.vSyncCount == 2, "OnDisable preserves saved 30 FPS cap after Apply");
        QualitySettings.vSyncCount = 1;
        optMgr.SimulateLoadWithVitaHook();
        Assert(QualitySettings.vSyncCount == 2 && optMgr.Fog.text == "30 FPS" &&
               PlayerPrefs.GetInt("VitaFpsCap", 0) == 1 &&
               PlayerPrefs.setIntCalls == prevPrefSetInts + 1 && PlayerPrefs.saveCalls == prevPrefSaves + 1,
               "OptionsMenu.Load preserves saved 30 FPS cap across ApplySettings() with 0 redundant PlayerPrefs writes");

        // Guard against stray game vSyncCount overwrites (ApplyQualitySettings + VitaCameraMonitor.Update).
        QualitySettings.vSyncCount = 0;
        runtime.GetMethod("ApplyQualitySettings", hidden | System.Reflection.BindingFlags.Static).Invoke(null, null);
        Assert(QualitySettings.vSyncCount == 2 && Application.targetFrameRate == -1,
               "ApplyQualitySettings re-enforces 30 FPS cap after external vSyncCount overwrite");

        // Defaults -> ApplySettings: stock Defaults calls FogMirrorManager.setFog(true) before ApplyVitaDefaults;
        // VitaOpt guard forces false so trueFogTransitions stays 0! Resets FPS Cap to 60 FPS and persists 0 once.
        FogMirrorManager.setFog(true);
        Signalis.VitaControls.ApplyVitaDefaults(optMgr);
        Assert(QualitySettings.vSyncCount == 1 && optMgr.Fog.text == "60 FPS" &&
               !FogMirrorManager.fogEnabled && FogMirrorManager.trueFogTransitions == 0,
               "Defaults never transitions fogEnabled to true on Vita and resets live FPS Cap to 60 FPS");
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(QualitySettings.vSyncCount == 1 && PlayerPrefs.GetInt("VitaFpsCap", -1) == 0 &&
               PlayerPrefs.setIntCalls == prevPrefSetInts + 2 && PlayerPrefs.saveCalls == prevPrefSaves + 2 &&
               optMgr.Fog.text == "60 FPS",
               "Defaults -> ApplySettings persists changed 60 FPS cap (0) to PlayerPrefs once");
        // Repeating Defaults -> ApplySettings when already 60 FPS skips redundant PlayerPrefs flush!
        FogMirrorManager.setFog(true);
        Signalis.VitaControls.ApplyVitaDefaults(optMgr);
        Signalis.VitaControls.ApplyVitaOptions(optMgr);
        Assert(PlayerPrefs.setIntCalls == prevPrefSetInts + 2 && PlayerPrefs.saveCalls == prevPrefSaves + 2 &&
               FogMirrorManager.trueFogTransitions == 0,
               "repeated Defaults -> ApplySettings skips unchanged PlayerPrefs write and keeps 0 true fog transitions");

        for (int copy = 0; copy < 3; copy++)
        {
            var manager = new GameObject("OptionsManager").AddComponent<OptionsMenu>();
            var root = new GameObject("MenuOptions");
            var nav = manager.tabController = root.AddComponent<TabbedNavigation>();
            var pivot = Child(Child(root, "Header"), "Pivot");
            var tab = Child(pivot, "TabGraphics");
            var next = Child(pivot, "TabAudio");
            next.transform.localPosition = new Vector3(20, 0, 0);
            var graphics = Child(root, "Graphics");
            var gfxNav = graphics.AddComponent<MenuNavigation>();
            var scaleRow = Child(graphics, "Scale");
            scaleRow.transform.localPosition = new Vector3(-20f, 10.9f, 0.1f);
            var scalePc = scaleRow.AddComponent<PcOnlyUiElement>();
            var scaleLoc = scaleRow.AddComponent<LocalizedTextMesh>();
            TMPro.TextMeshPro scaleLabel = (copy == 0) ? scaleRow.AddComponent<TMPro.TextMeshPro>() : null;
            if (scaleLabel != null) scaleLabel.text = "Options Pixel Scale";
            var scaleInter = Child(Child(scaleRow, "Border"), "ScaleControllerInter").AddComponent<Interaction>();
            var fitRow = Child(graphics, "Fitting");
            fitRow.transform.localPosition = new Vector3(-20f, 7.7f, 0.1f);
            var fitPc = fitRow.AddComponent<PcOnlyUiElement>();
            var fitInter = Child(Child(fitRow, "Border"), "FitControllerInter").AddComponent<Interaction>();
            var fogRow = Child(graphics, "Fog");
            fogRow.transform.localPosition = new Vector3(-20f, 4.51f, 0.1f);
            var fogPc = fogRow.AddComponent<PcOnlyUiElement>();
            var fogLoc = fogRow.AddComponent<LocalizedTextMesh>();
            TMPro.TextMeshPro fogLabel = (copy == 0) ? fogRow.AddComponent<TMPro.TextMeshPro>() : null;
            if (fogLabel != null) fogLabel.text = "Options Fog";
            var fogInter = Child(Child(fogRow, "Border"), "FogControllerInter").AddComponent<Interaction>();
            var reflRow = Child(graphics, "Reflections");
            reflRow.transform.localPosition = new Vector3(-20f, 1.3f, 0.1f);
            var reflPc = reflRow.AddComponent<PcOnlyUiElement>();
            var reflLoc = reflRow.AddComponent<LocalizedTextMesh>();
            TMPro.TextMeshPro reflLabel = (copy == 0) ? reflRow.AddComponent<TMPro.TextMeshPro>() : null;
            if (reflLabel != null) reflLabel.text = "Options Reflections";
            var reflInter = Child(Child(reflRow, "Border"), "ReflexControllerInter").AddComponent<Interaction>();
            var veilRow = Child(graphics, "Veil");
            var veilInter = Child(Child(veilRow, "Border"), "VeilControllerInter").AddComponent<Interaction>();
            var grainRow = Child(graphics, "Film Grain");
            var grainInter = Child(Child(grainRow, "Border"), "GrainControllerInter").AddComponent<Interaction>();
            var crtRow = Child(graphics, "CRT Mode");
            var crtInter = Child(Child(crtRow, "Border"), "CRTControllerInter").AddComponent<Interaction>();
            var tester = Child(graphics, "FittingTester");
            var lowerBar = Child(graphics, "LowerBar").AddComponent<Interaction>();
            var subNav = Child(lowerBar.gameObject, "SubNav").AddComponent<MenuNavigation>();
            var back = Child(lowerBar.gameObject, "BackCollider").AddComponent<Interaction>();
            subNav.back = back;
            gfxNav.back = Child(root, "InactiveGameplayBack").AddComponent<Interaction>();
            if (copy == 1) lowerBar.transform.name = "RenamedBar";
            var tabDummy = Child(root, "TabHeaderDummy").AddComponent<Interaction>();
            gfxNav.MenuObjects.Add(scaleInter);
            gfxNav.MenuObjects.Add(fitInter);
            gfxNav.MenuObjects.Add(fogInter);
            gfxNav.MenuObjects.Add(reflInter);
            gfxNav.MenuObjects.Add(veilInter);
            gfxNav.MenuObjects.Add(grainInter);
            gfxNav.MenuObjects.Add(crtInter);
            gfxNav.MenuObjects.Add(lowerBar);
            gfxNav.MenuObjects.Add(tabDummy);
            gfxNav.currentInt = (copy == 0) ? 4 : (copy == 1 ? 2 : 3);
            gfxNav.current = gfxNav.MenuObjects[gfxNav.currentInt];

            var audio = Child(root, "Audio");
            var rumble = Child(audio, "Rumble");
            var items = audio.AddComponent<MenuNavigation>().MenuObjects;
            items.Add(Child(rumble, "RumbleControllerInter").AddComponent<Component>());
            nav.tabs.Add(graphics);
            nav.tabs.Add(audio);
            nav.tabHighlight.Add(tab.transform);
            nav.tabHighlight.Add(next.transform);
            nav.tab = 1;
            Signalis.VitaControls.PatchOptionsMenu(manager);
            Signalis.VitaControls.PatchOptionsMenu(manager);
            Assert(tab.activeSelf && graphics.activeSelf, "Graphics tab stays visible for all four Vita settings");
            Assert(nav.tabs.Count == 2 && nav.tabs[0] == graphics && nav.tabs[1] == audio && nav.tab == 1,
                   "tab order and selection preserved");
            Assert(nav.tabHighlight.Count == 2 && nav.tabHighlight[0] == tab.transform && next.transform.localPosition.x == 20,
                   "tab highlights and header spacing preserved");
            Assert(fitRow.activeSelf && !fitPc.enabled && tester.activeSelf, "Fitting and FittingTester exposed");
            if (copy == 0)
            {
                Assert(scaleRow.activeSelf && !scalePc.enabled && !scaleLoc.enabled && scaleLabel.text == "3D Resolution",
                       "Scale row exposed and relabeled to 3D Resolution when TMP_Text resolves");
                Assert(fogRow.activeSelf && !fogPc.enabled && !fogLoc.enabled && fogLabel.text == "FPS Cap",
                       "Fog row exposed and relabeled to FPS Cap when TMP_Text resolves");
                Assert(reflRow.activeSelf && !reflPc.enabled && !reflLoc.enabled && reflLabel.text == "Fog Quality",
                       "Reflections row exposed and relabeled to Fog Quality when TMP_Text resolves");
            }
            else
            {
                Assert(scaleRow.activeSelf && !scalePc.enabled && scaleLoc.enabled,
                       "LocalizedTextMesh stays enabled on Scale if TMP_Text is missing");
                Assert(fogRow.activeSelf && !fogPc.enabled && fogLoc.enabled,
                       "LocalizedTextMesh stays enabled on FPS Cap if TMP_Text is missing");
                Assert(reflRow.activeSelf && !reflPc.enabled && reflLoc.enabled,
                       "LocalizedTextMesh stays enabled on Fog Quality if TMP_Text is missing");
            }
            Assert(Math.Abs(fitRow.transform.localPosition.y - 10.9f) < 0.001f &&
                   Math.Abs(scaleRow.transform.localPosition.y - 7.7f) < 0.001f &&
                   Math.Abs(fogRow.transform.localPosition.y - 4.51f) < 0.001f &&
                   Math.Abs(reflRow.transform.localPosition.y - 1.3f) < 0.001f,
                   "Fitting, 3D Resolution, FPS Cap and Fog Quality occupy four distinct rows");
            Assert(!veilRow.activeSelf && !grainRow.activeSelf && !crtRow.activeSelf,
                   "remaining PC-only and Vita-disabled Graphics rows hidden");
            Assert(gfxNav.MenuObjects.Count == 6 && gfxNav.MenuObjects[0] == fitInter &&
                   gfxNav.MenuObjects[1] == scaleInter && gfxNav.MenuObjects[2] == fogInter &&
                   gfxNav.MenuObjects[3] == reflInter && gfxNav.MenuObjects[4] == lowerBar &&
                   gfxNav.MenuObjects[5] == tabDummy,
                   "Graphics navigation contains Fit, Scale, FPS Cap, Fog Quality, LowerBar, TabHeaderDummy in order");
            if (copy == 0)
                Assert(gfxNav.current == fitInter && gfxNav.currentInt == 0, "pruned focus lands cleanly on Fit");
            else if (copy == 1)
                Assert(gfxNav.current == fogInter && gfxNav.currentInt == 2, "preserved FPS Cap focus tracks index 2");
            else
                Assert(gfxNav.current == reflInter && gfxNav.currentInt == 3, "preserved Fog Quality focus tracks index 3");
            Assert(manager.Fog.text == "60 FPS" && manager.Mirror.text == "Low",
                   "PatchOptionsMenu refreshes FPS Cap and Fog Quality value labels");
            Assert(gfxNav.back == back, "Circle targets the current Graphics Back interaction");
            // Start hides the tab root without disabling the sibling OptionsManager.
            var graphicsPreview = typeof(Signalis.VitaControls).GetNestedType("GraphicsPreview", System.Reflection.BindingFlags.NonPublic);
            var hide = graphicsPreview.GetMethod("OnDisable", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int savesBeforeHide = PlayerPrefs.saveCalls;
            Signalis.VitaControls.ToggleVitaFpsCap(manager);
            Signalis.VitaControls.CycleVitaFogQuality(manager, 1);
            Assert(manager.Fog.text == "30 FPS" && manager.Mirror.text == "High", "preview before Start");
            hide.Invoke(root.GetComponent(graphicsPreview), null);
            Assert(manager.Fog.text == "60 FPS" && manager.Mirror.text == "Low" &&
                   PlayerPrefs.saveCalls == savesBeforeHide && QualitySettings.vSyncCount == 1,
                   "hiding MenuOptions discards the pending cap and fog without writing");
            Assert(!rumble.activeSelf && items.Count == 0, "Audio Rumble still hidden");
        }

        Type bench = runtime.GetNestedType("BenchDriverBehaviour", hidden);
        object driver = Activator.CreateInstance(bench, true);
        var instance = hidden | System.Reflection.BindingFlags.Instance;
        bench.GetField("_loaded", instance).SetValue(driver, true);
        var update = bench.GetMethod("Update", instance);
        PlayerState.hp = 2;
        update.Invoke(driver, null);
        Assert(PlayerState.hp == 2 && PlayerState.inviTimer == 0, "no benchmark scene");
        bench.GetField("TargetScene").SetValue(driver, "TestRoom");
        bench.GetField("_positioned", instance).SetValue(driver, true);
        UnityEngine.SceneManagement.SceneManager.current.name = "TestRoom";
        for (int i = 0; i < 750; i++)
        {
            PlayerState.hp = 1;
            PlayerState.inviTimer = 0;
            update.Invoke(driver, null);
            Assert(PlayerState.hp == 100 && PlayerState.inviTimer > 0, "benchmark protection");
        }

        Type monitor = runtime.GetNestedType("VitaCameraMonitor", hidden);
        object watcher = Activator.CreateInstance(monitor, true);
        var active = new GameObject("Main Camera").AddComponent<Camera>();
        var idle = new GameObject("Enemy FX Camera").AddComponent<Camera>();
        idle.enabled = false;
        monitor.GetField("_worldCams", instance).SetValue(watcher, new Camera[] { active, idle });
        monitor.GetField("_suppressed", instance).SetValue(watcher, new bool[2]);
        var cover = monitor.GetMethod("SetWorldCovered", instance);
        var inventory = new GameObject("Inventory").AddComponent<InventoryBase>();
        var source = Child(inventory.gameObject, "Inventory Camera").AddComponent<Camera>();
        var fade = source.gameObject.AddComponent<ScreenOverlay>();
        inventory.InventoryCanvas = new GameObject("InventoryCanvas");
        var output = inventory.InventoryRenTexCam = new GameObject("RenTexCamInventory").AddComponent<Camera>();
        Action<string, object> set = (key, value) => monitor.GetField(key, instance).SetValue(watcher, value);
        set("_invCam", source);
        monitor.GetMethod("BindInventory", instance).Invoke(watcher, null);
        Func<bool> opaque = () => (bool)monitor.GetMethod("InventoryCoversWorld", instance).Invoke(watcher, null);
        Assert(!opaque(), "inventory closed");
        inventory.inventoryOpen = true;
        for (InventoryBase.Screen = 0; InventoryBase.Screen < 3; InventoryBase.Screen++)
        {
            fade.intensity = 0;
            Assert(opaque(), "full inventory screen");
            cover.Invoke(watcher, new object[] { opaque(), false });
            Assert(!active.enabled && !idle.enabled && !fade.enabled, "covered world");
            fade.intensity = 0.01f;
            Assert(!opaque(), "transition");
            cover.Invoke(watcher, new object[] { opaque(), false });
            Assert(active.enabled && !idle.enabled && fade.enabled, "exact camera restore");
        }
        fade.intensity = 0;
        Assert(!opaque(), "storage excluded");
        InventoryBase.Screen = 1;
        output.enabled = false;
        Assert(!opaque(), "inventory not composited");
        output.enabled = true;
        var decorative = new GameObject("CRT").AddComponent<Camera>();
        set("_initialSynced", true);
        set("_pcCams", new Camera[] { decorative });
        Time.frameCount = 1;
        foreach (string field in new string[] { "_currentRoom", "_screenField" })
        {
            cover.Invoke(watcher, new object[] { true, false });
            decorative.enabled = true;
            set("_roomCamera", active);
            // Reading an instance field as static simulates a stale binding.
            set(field, typeof(InventoryBase).GetField("inventoryOpen"));
            monitor.GetMethod("LateUpdate", instance).Invoke(watcher, null);
            Assert(active.enabled && !idle.enabled && fade.enabled && !decorative.enabled, "failed " + field);
            set(field, null);
        }
        // Verify VitaCameraMonitor.Update() periodic drift guard restores QualitySettings.vSyncCount.
        runtime.GetMethod("ApplyFpsCap", hidden | System.Reflection.BindingFlags.Static).Invoke(null, new object[] { 1 });
        QualitySettings.vSyncCount = 0;
        Time.frameCount = 32;
        monitor.GetMethod("Update", instance).Invoke(watcher, null);
        Assert(QualitySettings.vSyncCount == 2 && Application.targetFrameRate == -1,
               "VitaCameraMonitor.Update restores drifted vSyncCount to 30 FPS cap");
        runtime.GetMethod("ApplyFpsCap", hidden | System.Reflection.BindingFlags.Static).Invoke(null, new object[] { 0 });
        Time.frameCount = 1;

        TestPauseCover(monitor);
        TestDisplayModes(monitor);
        TestVitaControlsAndRemap();
        TestAtmosphere();
        TestHeightFog(vita);
        TestFogQuality(vita);
        vita.SetValue(null, false);
    }

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }

    static void TestCodeRoomPan(IntPtr studio)
    {
        // Both synthetic events carry the same legacy spatial metadata. Only
        // the stereo cutscene cue should survive a listener far from origin.
        var previousPosition = FmodRuntime.ListenerPosition;
        bool previousSet = FmodRuntime.ListenerSet;
        const string guid = "{00000004-0000-0000-0000-000000000000}";
        IntPtr desc, handle = IntPtr.Zero;
        bool is3D;
        var spatial = new FmodInstance();
        try
        {
            FmodRuntime.ListenerSet = true;
            FmodRuntime.ListenerPosition = new Vector3(3862f, 19f, 0f);
            Assert(FmodUnityBridge.TryGetEventDescription(studio, guid, out desc) &&
                   FmodNative.FMOD_Studio_EventDescription_Is3D(desc, out is3D) == 0 && !is3D,
                   "legacy stereo cue resolves by GUID as 2D");
            Assert(FmodUnityBridge.TryCreateInstance(studio, guid, out handle), "create Nachricht by GUID");
            FmodUnityBridge.SetVolumeAndStart(handle, 0.625f);
            FmodRuntime.LateTick();
            var playing = FmodRuntime.Events[1].Playing;
            Assert(playing.Count == 1 && playing[0].State == FmodInstance.PLAYING && !playing[0].PendingStart,
                   "unpositioned stereo cue started");
            var cue = playing[0];
            spatial.Reset(FmodRuntime.Events[2]);
            spatial.StartAt(0, 0);
            Assert(cue.ChildAudibleGain == 0.625f && cue.ChildPan == 0f,
                   "unpositioned Nachricht stereo cue stays centered and audible");
            Assert(spatial.Event.Data.is3D && spatial.ChildAudibleGain == 0f,
                   "unrelated out-of-range emitter still attenuates");
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                FmodNative.FMOD_Studio_EventInstance_Stop(handle, 1);
                FmodNative.FMOD_Studio_EventInstance_Release(handle);
            }
            spatial.Stop(true);
            FmodRuntime.ListenerPosition = previousPosition;
            FmodRuntime.ListenerSet = previousSet;
        }
    }

    static void TestIntroRelease()
    {
        var bus = new FmodBus { Data = new FmodBusData { path = "bus:/SFX/Cutscenes" } };
        FmodRuntime.ClassifyBus(bus);
        var drone = new FmodEvent { Bus = bus, IsPlayerFeedback = true, Gain = 0.28f,
            Data = new FmodEventData { path = "event:/Cutscenes/PEN/PEN_Intro_Drone", release = 30f } };
        var pod = new FmodEvent { Bus = bus, IsPlayerFeedback = true,
            Data = new FmodEventData { path = "event:/Cutscenes/PEN/PEN_Intro_Pod" } };
        var events = new[] { null, new FmodEvent(), new FmodEvent { Data = drone.Data }, pod, drone };
        var instance = new FmodInstance { Event = drone };
        var voice = new FmodVoice { Owner = instance };
        var buses = FmodRuntime.Buses;
        var tick = FmodRuntime.OnTick;
        int calls = 0;
        try
        {
            FmodRuntime.Buses = new[] { bus };
            FmodRuntime.OnTick = delegate { calls++; };
            drone.Playing.Add(instance);
            SignalisFmodSetup.PreserveIntroRelease(null, 6);
            SignalisFmodSetup.PreserveIntroRelease(events, 12);
            Assert(FmodRuntime.OnTick.GetInvocationList().Length == 1, "normal stream budget unchanged");
            SignalisFmodSetup.PreserveIntroRelease(events, 6);
            SignalisFmodSetup.PreserveIntroRelease(events, 6);
            Assert(FmodRuntime.OnTick.GetInvocationList().Length == 2, "one intro hook after reinit");
            instance.ApplyVoicePriority(voice, false);
            Assert(voice.StealTier == FmodRuntime.TierPlayerFeedbackActive, "active drone stays below music");

            typeof(FmodInstance).GetField("fading", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).SetValue(instance, true);
            FmodRuntime.LateTick();
            instance.ApplyVoicePriority(voice, instance.IsFadingOut);
            Assert(calls == 1 && voice.StealTier > FmodRuntime.TierMusicActive &&
                   voice.StealTier < FmodRuntime.TierPlayerFeedbackActive, "fade outranks radio but not music");
            bus.Fader = 0.25f;
            FmodRuntime.UpdateBuses();
            Assert(drone.Bus == bus && drone.Bus.Gain == 0.25f && drone.Gain == 0.28f && drone.Data.release == 30f,
                   "SFX fader, gain and release unchanged");
            Assert(!pod.IsMusic && pod.IsPlayerFeedback && bus.IsPlayerFeedback && !bus.IsMusic,
                   "other cutscene feedback unchanged");
            drone.Playing.Add(new FmodInstance { Event = drone });
            FmodRuntime.OnTick();
            Assert(!drone.IsMusic && drone.IsPlayerFeedback, "overlapping play keeps feedback priority");
            drone.Playing.RemoveAt(1);
            FmodRuntime.OnTick();
            Assert(drone.IsMusic, "release resumes");
            drone.Playing.Clear();
            FmodRuntime.OnTick();
            Assert(!drone.IsMusic && drone.IsPlayerFeedback, "restore after release");
        }
        finally
        {
            SignalisFmodSetup.PreserveIntroRelease(null, 0);
            FmodRuntime.OnTick = tick;
            FmodRuntime.Buses = buses;
        }
    }

    static void TestBusUpdates()
    {
        var target = typeof(FmodRuntime).GetField("isVita",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        bool vita = FmodRuntime.IsVita, lean = FmodRuntime.Lean, off = FmodRuntime.ReverbsOff;
        float busVol = FmodRuntime.Buses[0].Data.volume;
        try
        {
            Assert(FmodConfig.SkipCleanBusUpdates != null, "bus update policy");
            target.SetValue(null, false);
            FmodRuntime.Lean = FmodRuntime.ReverbsOff = true;
            Assert(!FmodConfig.SkipCleanBusUpdates(), "PC mixer unchanged");
            target.SetValue(null, true);
            FmodRuntime.ReverbsOff = false;
            Assert(!FmodConfig.SkipCleanBusUpdates(), "full reverb unchanged");
            FmodRuntime.ReverbsOff = true;
            FmodRuntime.Lean = false;
            Assert(!FmodConfig.SkipCleanBusUpdates(), "full mixer unchanged");
            FmodRuntime.Lean = true;

            // A single unmuted non-unity bus needs one dB conversion per rebuild
            // (non-zero dB exercises Decibels() even with a 0 dB fast path).
            FmodRuntime.Buses[0].Data.volume = -6f;
            int serial = FmodRuntime.TickSerial;
            Mathf.PowCalls = 0;
            Time.frameCount++;
            FmodRuntime.Update();
            FmodRuntime.LateTick();
            Assert(Mathf.PowCalls == 0 && FmodRuntime.TickSerial == serial + 1, "clean mixer still ticks");
            FmodRuntime.BusesDirty = true;
            Time.frameCount++;
            FmodRuntime.Update();
            Assert(Mathf.PowCalls == 1 && !FmodRuntime.BusesDirty, "dirty update");
            FmodRuntime.BusesDirty = true;
            FmodRuntime.LateTick();
            Assert(Mathf.PowCalls == 2 && !FmodRuntime.BusesDirty, "late invalidation");
            Assert(FmodRuntime.TickSerial == serial + 2, "one tick per frame");
        }
        finally
        {
            FmodRuntime.Buses[0].Data.volume = busVol;
            target.SetValue(null, vita);
            FmodRuntime.Lean = lean;
            FmodRuntime.ReverbsOff = off;
        }
    }

    static int Main()
    {
        TestVita();
        // Configure via SignalisFmodSetup and verify FmodConfig state.
        SignalisFmodSetup.EnsureConfigured();
        Assert(FmodConfig.AbiVersion == FmodAbiVersion.V201, "AbiVersion V201");
        Assert(FmodConfig.EnvPrefix == "SIGNALIS_FMOD_", "EnvPrefix");
        Assert(FmodConfig.LogTag == "SIGNALIS_FMOD", "LogTag");
        Assert(FmodConfig.ClassifyBus != null, "ClassifyBus assigned");
        Assert(FmodConfig.GetFsb5Key != null, "GetFsb5Key assigned");

        // Verify SIGNALIS 32-bus classification rules.
        Assert(SignalisFmodSetup.ClassifyBus("bus:/Music", FmodBusCategory.None) == FmodBusCategory.Music, "bus:/Music");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/Music/Ambience", FmodBusCategory.Music) == FmodBusCategory.Music, "bus:/Music/Ambience");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/Radio", FmodBusCategory.None) == FmodBusCategory.PlayerFeedback, "bus:/Radio");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/Radio/Stations/Distortion", FmodBusCategory.PlayerFeedback) == FmodBusCategory.PlayerFeedback, "bus:/Radio child");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/UI", FmodBusCategory.None) == FmodBusCategory.PlayerFeedback, "bus:/UI");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/SFX/Cutscenes", FmodBusCategory.None) == FmodBusCategory.PlayerFeedback, "bus:/SFX/Cutscenes");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/SFX/Environment", FmodBusCategory.None) == FmodBusCategory.Environment, "bus:/SFX/Environment");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/SFX/Combat/Elster", FmodBusCategory.None) == FmodBusCategory.None, "bus:/SFX/Combat/Elster");
        Assert(SignalisFmodSetup.ClassifyBus("bus:/EnemyPresence", FmodBusCategory.None) == FmodBusCategory.None, "bus:/EnemyPresence");

        // Exercise FmodUnityBridge against a synthetic in-memory events.json.
        string capturedKey = null;
        FmodRuntime.TestFsb5KeySink = delegate(string k) { capturedKey = k; };
        FmodConfig.LoadEventsJson = delegate
        {
            return "{\"banks\":[\"Master\"],\"buses\":[{\"path\":\"bus:/\",\"guid\":[1,0,0,0],\"parent\":-1,\"volume\":0,\"fader\":0,\"dynamics\":[],\"reverbs\":[],\"sends\":[],\"sidechainSender\":false}]," +
                   "\"vcas\":[],\"parameters\":[{\"name\":\"TestGlobal\",\"guid\":[2,0,0,0],\"minimum\":0,\"maximum\":10,\"defaultValue\":1,\"global\":true,\"discrete\":false,\"labeled\":false,\"distance\":false,\"labels\":[]}]," +
                   "\"snapshots\":[],\"instruments\":[],\"clips\":[]," +
                   "\"events\":[{\"path\":\"event:/UI/Click\",\"guid\":[3,0,0,0],\"banks\":[0],\"bus\":0,\"volume\":0,\"pitch\":0,\"volumeRandom\":0,\"pitchRandom\":0,\"attack\":0,\"release\":0,\"is3D\":false,\"rolloff\":0,\"minDistance\":1,\"maxDistance\":20,\"maxInstances\":0,\"cooldown\":0,\"priority\":0,\"oneshot\":true,\"length\":100,\"snapshot\":-1,\"parameters\":[],\"placements\":[],\"markers\":[],\"transitions\":[],\"tempos\":[],\"automation\":[],\"dynamics\":[],\"sends\":[],\"trackDynamics\":[]}," +
                   "{\"path\":\"event:/Cutscenes/PEN/PEN_Nachricht_Oddity\",\"guid\":[4,0,0,0],\"banks\":[0],\"bus\":0,\"is3D\":true,\"minDistance\":1,\"maxDistance\":20,\"length\":90000,\"snapshot\":-1}," +
                   "{\"path\":\"event:/Cutscenes/PEN/PEN_Nachricht_Oddity_Spatial\",\"guid\":[5,0,0,0],\"banks\":[0],\"bus\":0,\"is3D\":true,\"minDistance\":1,\"maxDistance\":20,\"length\":90000,\"snapshot\":-1}]}";
        };

        IntPtr studio, core;
        int rc = FmodUnityBridge.InitializeStudioSystem(out studio, out core, "SYNTHETIC-TEST-KEY");
        Assert(rc == 0, "InitializeStudioSystem OK");
        Assert(studio != IntPtr.Zero && core != IntPtr.Zero, "valid handles");
        Assert(capturedKey == "SYNTHETIC-TEST-KEY", "encryption key forwarded");
        TestCodeRoomPan(studio);
        TestBusUpdates();
        TestIntroRelease();

        IntPtr desc, inst;
        Assert(FmodUnityBridge.TryGetEventDescription(studio, "event:/UI/Click", out desc), "TryGetEventDescription found");
        Assert(FmodUnityBridge.TryCreateInstance(studio, "event:/UI/Click", out inst), "TryCreateInstance found");
        Assert(!FmodUnityBridge.TryGetEventDescription(studio, "event:/Missing", out desc), "missing event returns false");

        FmodUnityBridge.SetInstance3DAttributesPosition(inst, new Vector3(1f, 2f, 3f));
        FmodUnityBridge.SetInstance3DAttributes(inst, new Transform(), new Rigidbody());
        FmodUnityBridge.SetInstance3DAttributes2D(inst, new Transform(), new Rigidbody2D());
        FmodUnityBridge.SetInstanceParameter(inst, "TestGlobal", 0u, 0u, 5f);
        FmodUnityBridge.SetVolumeAndStart(inst, 0.8f);
        FmodUnityBridge.StartAndRelease(inst);
        FmodUnityBridge.PlayOneShotByPath(studio, "event:/UI/Click", Vector3.zero);
        FmodUnityBridge.PlayOneShotByGuid(studio, new Guid(3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), Vector3.zero);
        FmodUnityBridge.TriggerGlobalParameter(studio, "TestGlobal", 0u, 0u, 7f);
        FmodUnityBridge.DrawDebugOverlay(0);

        var loaded = new List<string>();
        var reqs = new List<string>();
        FmodUnityBridge.LoadBankList(new[] { "Master" }, true, reqs, delegate(string b, bool s) { loaded.Add(b); }, studio);
        Assert(loaded.Count == 1 && loaded[0] == "Master" && reqs.Count == 1, "LoadBankList");
        bool waited = false;
        FmodUnityBridge.LoadBanksFromLoader(new List<string> { "UI" }, true, delegate(string b, bool s) { loaded.Add(b); }, delegate { waited = true; });
        Assert(loaded.Count == 2 && waited, "LoadBanksFromLoader");

        GameObject host = FmodUnityBridge.CreateRuntimeManagerHost();
        Assert(host != null && host.hideFlags == HideFlags.HideAndDontSave, "CreateRuntimeManagerHost");

        TestDoorGcGating();

        Console.WriteLine("SIGNALIS_FMOD_COMPAT_OK");
        return 0;
    }

    static void TestDoorGcGating()
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        Type runtime = typeof(Signalis.VitaRuntime);
        var checkedField = runtime.GetField("s_TargetChecked", hidden);
        var isVitaField = runtime.GetField("s_IsVita", hidden);
        bool prevChecked = (bool)checkedField.GetValue(null);
        bool prevVita = (bool)isVitaField.GetValue(null);

        long fakeMem = 20L * 1024L * 1024L;
        int collects = 0;
        Signalis.VitaRuntime.SetDoorGcHooksForTest(
            delegate { return fakeMem; },
            delegate { collects++; fakeMem -= 12L * 1024L * 1024L; });
        string prevEnv = Environment.GetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB");
        try
        {
            checkedField.SetValue(null, true);
            // PC mode: !IsVita() collects unconditionally even when env=-1.
            isVitaField.SetValue(null, false);
            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "-1");
            Signalis.VitaRuntime.ResetDoorGcStateForTest();
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 1, "PC passthrough collects unconditionally");

            // Vita mode: gated by SIGNALIS_VITA_DOOR_GC_MB (default 16 MiB).
            isVitaField.SetValue(null, true);
            collects = 0;
            fakeMem = 20L * 1024L * 1024L;
            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", null);
            Signalis.VitaRuntime.ResetDoorGcStateForTest();
            Signalis.VitaRuntime.ResetDoorGcWatermark(); // 20 MiB

            fakeMem = 21L * 1024L * 1024L; // +1 MiB -> skip
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 0 && Signalis.VitaRuntime.DoorGcSkippedCount == 1, "door GC skips +1 MiB");

            fakeMem = 35L * 1024L * 1024L; // +15 MiB -> skip
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 0 && Signalis.VitaRuntime.DoorGcSkippedCount == 2, "door GC skips +15 MiB");

            fakeMem = 36L * 1024L * 1024L; // +16 MiB -> collect (drops to 24 MiB)
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 1 && Signalis.VitaRuntime.DoorGcTriggeredCount == 1, "door GC triggers at +16 MiB");

            fakeMem = 30L * 1024L * 1024L; // +6 MiB from post-GC 24 MiB -> skip
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 1 && Signalis.VitaRuntime.DoorGcSkippedCount == 3, "door GC skips +6 MiB after collect");

            fakeMem = 18L * 1024L * 1024L; // auto-GC shrink re-anchors floor to 18 MiB
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 1 && Signalis.VitaRuntime.DoorGcSkippedCount == 4, "door GC skips on shrink");

            fakeMem = 34L * 1024L * 1024L; // +16 MiB from 18 MiB -> collect
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 2 && Signalis.VitaRuntime.DoorGcTriggeredCount == 2, "door GC triggers +16 MiB from re-anchored floor");

            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "-1");
            fakeMem = 200L * 1024L * 1024L;
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 2, "SIGNALIS_VITA_DOOR_GC_MB=-1 never collects");

            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "0");
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 3, "SIGNALIS_VITA_DOOR_GC_MB=0 always collects");

            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "4");
            Signalis.VitaRuntime.ResetDoorGcWatermark();
            fakeMem += 3L * 1024L * 1024L;
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 3, "SIGNALIS_VITA_DOOR_GC_MB=4 skips +3 MiB");
            fakeMem += 1L * 1024L * 1024L;
            Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
            Assert(collects == 4, "SIGNALIS_VITA_DOOR_GC_MB=4 collects at +4 MiB");

            // Malformed and overflowing values fall back cleanly to default 16 MiB.
            foreach (string badVal in new[] { "abc", "99999999999999999999" })
            {
                Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", badVal);
                int before = collects;
                Signalis.VitaRuntime.ResetDoorGcWatermark();
                fakeMem += 15L * 1024L * 1024L;
                Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
                Assert(collects == before, "invalid env '" + badVal + "' skips +15 MiB via 16 MiB default");
                fakeMem += 1L * 1024L * 1024L;
                Signalis.VitaRuntime.MaybeCollectOnEnterRoom();
                Assert(collects == before + 1, "invalid env '" + badVal + "' collects at +16 MiB via 16 MiB default");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", prevEnv);
            Signalis.VitaRuntime.SetDoorGcHooksForTest(null, null);
            Signalis.VitaRuntime.ResetDoorGcStateForTest();
            checkedField.SetValue(null, prevChecked);
            isVitaField.SetValue(null, prevVita);
        }
    }
}
"""

PASS_DRY_RUN_CS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class PassDryRunDriver
{
    static int Main(string[] args)
    {
        string rawDir = args[0];
        string compatDll = args[1];
        string tmpDir = args[2];

        string stageDir = Path.Combine(tmpDir, "stage");
        string outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(outDir);
        File.Copy(compatDll, Path.Combine(outDir, "FmodCompat.dll"), true);

        string[] allSix = {
            "Rewired_Core.dll",
            "FMODUnity.dll",
            "Assembly-CSharp.dll",
            "AstarPathfindingProject.dll",
            "Assembly-CSharp-firstpass.dll",
            "ch.sycoforge.Decal.dll",
        };
        var present = new List<string>();
        foreach (string name in allSix)
        {
            string src = Path.Combine(rawDir, name);
            if (!File.Exists(src)) continue;
            File.Copy(src, Path.Combine(stageDir, name), true);
            present.Add(name);
        }

        var log = new List<string>();
        var errors = new List<string>();

        foreach (string name in present)
        {
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(rawDir);
            resolver.AddSearchDirectory(Path.GetDirectoryName(compatDll));
            var rp = new ReaderParameters { AssemblyResolver = resolver };
            using (var asm = AssemblyDefinition.ReadAssembly(Path.Combine(stageDir, name), rp))
            {
                if (name == "Rewired_Core.dll")
                {
                    RewiredStub.Run(asm.MainModule, log, errors);
                    VitaOpt.Run(asm.MainModule, log, errors);
                }
                else if (name == "FMODUnity.dll" || name == "Assembly-CSharp.dll")
                {
                    SignalisFmodPass.Run(asm.MainModule, log, errors);
                    VitaOpt.Run(asm.MainModule, log, errors);
                }
                else
                {
                    VitaOpt.Run(asm.MainModule, log, errors);
                }
                asm.Write(Path.Combine(outDir, name));
            }
        }

        var verifyResolver = new DefaultAssemblyResolver();
        verifyResolver.AddSearchDirectory(outDir);
        verifyResolver.AddSearchDirectory(rawDir);
        verifyResolver.AddSearchDirectory(Path.GetDirectoryName(compatDll));
        var verifyRp = new ReaderParameters { AssemblyResolver = verifyResolver };

        foreach (string name in present)
        {
            using (var verifyAsm = AssemblyDefinition.ReadAssembly(Path.Combine(outDir, name), verifyRp))
            {
                VerifyExternalMemberRefs(verifyAsm.MainModule, errors);
                if (name == "FMODUnity.dll")
                {
                    foreach (var mr in verifyAsm.MainModule.ModuleReferences)
                        if (mr.Name.StartsWith("fmodstudio", StringComparison.OrdinalIgnoreCase))
                            errors.Add("remaining fmodstudio ModuleReference: " + mr.Name);
                    foreach (var t in AllTypes(verifyAsm.MainModule.Types))
                        foreach (var m in t.Methods)
                        {
                            if (m.HasPInvokeInfo && m.PInvokeInfo.Module != null &&
                                m.PInvokeInfo.Module.Name.StartsWith("fmodstudio", StringComparison.OrdinalIgnoreCase))
                                errors.Add("remaining fmodstudio P/Invoke: " + m.FullName);
                            if (!m.HasBody) continue;
                            foreach (var ins in m.Body.Instructions)
                            {
                                var mr = ins.Operand as MethodReference;
                                if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind")
                                    errors.Add("remaining __Rewind in " + m.FullName);
                            }
                        }
                }
                else if (name == "Assembly-CSharp.dll")
                {
                    var cb = verifyAsm.MainModule.GetType("FMODUnity.StudioEventEmitterCallback");
                    var beat = cb.Methods.First(x => x.Name == "BeatEventCallback");
                    foreach (var ins in beat.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind")
                            errors.Add("BeatEventCallback still has __Rewind");
                    }

                    // Verify Fix #5: PlayerState::EnterRoom calls VitaRuntime.MaybeCollectOnEnterRoom() with zero GC.Collect().
                    var ps = verifyAsm.MainModule.GetType("PlayerState");
                    var enterRoom = ps == null ? null : ps.Methods.FirstOrDefault(x => x.Name == "EnterRoom" && x.Parameters.Count == 1 && x.HasBody);
                    if (enterRoom == null)
                        errors.Add("PlayerState::EnterRoom(Room) missing");
                    else
                    {
                        int gcCalls = 0, gatedCalls = 0;
                        foreach (var ins in enterRoom.Body.Instructions)
                        {
                            var mr = ins.Operand as MethodReference;
                            if (mr == null || mr.DeclaringType == null) continue;
                            if (mr.DeclaringType.FullName == "System.GC" && mr.Name == "Collect") gcCalls++;
                            if (mr.DeclaringType.FullName == "Signalis.VitaRuntime" && mr.Name == "MaybeCollectOnEnterRoom") gatedCalls++;
                        }
                        if (gcCalls != 0 || gatedCalls != 1)
                            errors.Add("PlayerState::EnterRoom GC gate mismatch: gcCalls=" + gcCalls + " gatedCalls=" + gatedCalls);
                    }

                    // Verify Fix #4a: FogVolume & ShadowCamera early-return on Vita.
                    string[][] guarded = {
                        new[] { "FogVolume", "OnEnable" },
                        new[] { "FogVolume", "Update" },
                        new[] { "FogVolume", "OnWillRenderObject" },
                        new[] { "ShadowCamera", "OnEnable" },
                        new[] { "ShadowCamera", "Update" },
                        new[] { "ShadowCamera", "OnDisable" },
                    };
                    foreach (var pair in guarded)
                    {
                        var gt = verifyAsm.MainModule.GetType(pair[0]);
                        var gm = gt == null ? null : gt.Methods.FirstOrDefault(x => x.Name == pair[1] && x.Parameters.Count == 0 && x.HasBody);
                        if (gm == null || gm.Body.Instructions.Count < 4)
                        {
                            errors.Add("missing guarded method " + pair[0] + "::" + pair[1]);
                            continue;
                        }
                        var i0 = gm.Body.Instructions[0];
                        var i1 = gm.Body.Instructions[1];
                        var i2 = gm.Body.Instructions[2];
                        var i3 = gm.Body.Instructions[3];
                        var mr0 = i0.Operand as MethodReference;
                        if (i0.OpCode != OpCodes.Call || mr0 == null ||
                            mr0.DeclaringType.FullName != "Signalis.VitaRuntime" || mr0.Name != "IsVita" ||
                            (i1.OpCode != OpCodes.Brfalse && i1.OpCode != OpCodes.Brfalse_S) ||
                            !object.ReferenceEquals(i1.Operand, i3) ||
                            i2.OpCode != OpCodes.Ret)
                        {
                            errors.Add("unexpected Vita guard prologue in " + pair[0] + "::" + pair[1]);
                        }
                    }
                }
            }
        }

        foreach (var e in errors) Console.Error.WriteLine("ERR: " + e);
        if (errors.Count == 0) Console.WriteLine("SIGNALIS_FMOD_PASS_OK verified=" + present.Count);
        return errors.Count == 0 ? 0 : 1;
    }

    static void VerifyExternalMemberRefs(ModuleDefinition mod, List<string> errors)
    {
        var seenMethods = new HashSet<string>();
        var seenFields = new HashSet<string>();
        AssemblyDefinition hostMscorlib = null;
        foreach (var t in AllTypes(mod.Types))
        {
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var ins in m.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null)
                    {
                        string scope = mr.DeclaringType.Scope != null ? mr.DeclaringType.Scope.Name : "";
                        if (scope != "__Rewind" && mr.DeclaringType.FullName != "__Rewind" &&
                            !(mr.DeclaringType is ArrayType) && seenMethods.Add(mr.FullName))
                        {
                            try
                            {
                                bool resolved = mr.Resolve() != null;
                                if (!resolved && scope == "mscorlib")
                                {
                                    if (hostMscorlib == null)
                                        hostMscorlib = AssemblyDefinition.ReadAssembly(typeof(object).Assembly.Location);
                                    var ht = hostMscorlib.MainModule.GetType(mr.DeclaringType.FullName);
                                    if (ht != null)
                                        resolved = ht.Methods.Any(hm => hm.Name == mr.Name && hm.Parameters.Count == mr.Parameters.Count);
                                }
                                if (!resolved)
                                    errors.Add("unresolved method ref in " + mod.Name + ": " + mr.FullName);
                            }
                            catch (Exception ex)
                            {
                                errors.Add("method ref resolve failed in " + mod.Name + ": " + mr.FullName + " (" + ex.Message + ")");
                            }
                        }
                    }
                    var fr = ins.Operand as FieldReference;
                    if (fr != null && fr.DeclaringType != null && seenFields.Add(fr.FullName))
                    {
                        try
                        {
                            if (fr.Resolve() == null)
                                errors.Add("unresolved field ref in " + mod.Name + ": " + fr.FullName);
                        }
                        catch (Exception ex)
                        {
                            errors.Add("field ref resolve failed in " + mod.Name + ": " + fr.FullName + " (" + ex.Message + ")");
                        }
                    }
                }
            }
        }
    }

    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var t in types)
        {
            yield return t;
            if (t.HasNestedTypes)
                foreach (var n in AllTypes(t.NestedTypes))
                    yield return n;
        }
    }
}
"""


class FmodCacheTests(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location("port", ROOT / "port.py")
        self.port = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.port)
        self.engine = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.tools = self.engine / "tools/fmod"
        self.tools.mkdir(parents=True)
        (self.tools / "fmod_bank.py").write_text("reader")
        (self.tools / "fmod_rules.py").write_text("rules")
        self.port.WORK = self.engine / "work"
        self.port.FMOD_EVENTS = self.port.WORK / "fmod/events.json"
        self.game = self.engine / "game"
        self.data = self.game / "SIGNALIS_Data"
        self.banks = self.data / "StreamingAssets"
        self.banks.mkdir(parents=True)
        self.bundle = self.data / "data.unity3d"
        self.bundle.write_bytes(b"bundle")
        self.bank = self.banks / "UI.bank"
        self.bank.write_bytes(b"A")
        self.export = self.enterContext(mock.patch.object(subprocess, "run", side_effect=self.fake_export))

    def fake_export(self, args, **kwargs):
        game = args[args.index("--game") + 1]
        output = args[args.index("--out") + 1]
        output.write_bytes((game / "SIGNALIS_Data/StreamingAssets/UI.bank").read_bytes())

    def ensure(self, **kwargs):
        return self.port.ensure_fmod_events(self.engine, self.game, **kwargs)

    def test_refresh_cached_events_when_converter_changes(self):
        events = self.ensure()
        (self.tools / "fmod_rules.py").write_text("new bus effects")
        self.ensure()
        (self.tools / "fmod_bank.py").write_text("new reader")
        self.ensure()
        events.unlink()
        self.ensure()
        self.assertEqual(self.export.call_count, 4)

    def test_stream_threshold_invalidates_launch_cache(self):
        with mock.patch.dict(os.environ, RADICAL_FMOD_STREAM_MIN="10"):
            self.ensure()
            os.environ["RADICAL_FMOD_STREAM_MIN"] = "20"
            self.ensure(launching=True)
        self.assertEqual(self.export.call_count, 2)

    def test_legacy_stamp_and_metadata_only_changes(self):
        events = self.ensure()
        stamp = events.with_suffix(".exporter.sha256")
        # The old two-line stamp attested only to inputs.
        stamp.write_text("\n".join(stamp.read_text().splitlines()[:2]))
        events.write_bytes(b"X")
        self.ensure(launching=True)
        self.assertEqual(events.read_bytes(), b"A")
        os.utime(self.bank, (1_700_000_000, 1_700_000_000))
        self.ensure(launching=True)
        with mock.patch.object(hashlib, "file_digest", side_effect=AssertionError):
            self.ensure(launching=True)
        self.assertEqual(self.export.call_count, 2)

    def test_replaced_output_invalidates_launch_and_stage_even_with_same_stat(self):
        events = self.ensure()
        for options in ({"launching": True}, {"bundle_sha": hashlib.sha256(self.bundle.read_bytes()).hexdigest()}):
            with self.subTest(options=options):
                stat = events.stat()
                events.write_bytes(b"X")
                os.utime(events, ns=(stat.st_atime_ns, stat.st_mtime_ns))
                self.assertEqual(self.ensure(**options).read_bytes(), b"A")
                self.ensure(**options)
        self.assertEqual(self.export.call_count, 3)

    def test_bank_inventory_content_and_install_identity(self):
        self.assertEqual(self.ensure().read_bytes(), b"A")
        (self.banks / "unrelated.txt").touch()
        self.ensure()
        self.assertEqual(self.export.call_count, 1)
        stat = self.bank.stat()
        self.bank.write_bytes(b"B")
        os.utime(self.bank, ns=(stat.st_atime_ns, stat.st_mtime_ns))
        self.assertEqual(self.ensure().read_bytes(), b"B")
        strings = self.banks / "Master.strings.bank"
        strings.touch()
        self.ensure()
        strings.unlink()
        self.ensure()
        self.assertEqual(self.export.call_count, 4)
        other = self.engine / "other"
        shutil.copytree(self.game, other)
        self.port.ensure_fmod_events(self.engine, other)
        self.assertEqual(self.export.call_count, 5)

    def test_stage_reuses_bundle_digest_and_tracks_loose_fallback(self):
        self.ensure()
        sha = hashlib.sha256(self.bundle.read_bytes()).hexdigest()
        with mock.patch.object(hashlib, "file_digest", wraps=hashlib.file_digest) as hashed:
            self.ensure(bundle_sha=sha)
            self.assertEqual([c.args[0].name for c in hashed.call_args_list], [str(self.bank)])
        self.assertEqual(self.export.call_count, 1)
        self.bundle.write_bytes(b"new bundle")
        self.ensure(bundle_sha=hashlib.sha256(self.bundle.read_bytes()).hexdigest())
        loose = self.data / "resources.assets"
        self.bundle.rename(loose)
        self.ensure()
        loose.write_bytes(b"new resources")
        self.ensure()
        self.assertEqual(self.export.call_count, 4)

    def test_failed_export_cannot_publish_partial_output_or_stamp(self):
        events = self.ensure()
        self.bank.write_bytes(b"A2")

        def fail(args, **kwargs):
            self.fake_export(args, **kwargs)
            raise subprocess.CalledProcessError(1, "export")

        self.export.side_effect = fail
        with self.assertRaises(subprocess.CalledProcessError):
            self.ensure()
        self.assertEqual(events.read_bytes(), b"A")
        self.export.side_effect = self.fake_export
        self.assertEqual(self.ensure().read_bytes(), b"A2")
        self.assertEqual(self.export.call_count, 3)

    def test_launch_rechecks_default_events_without_rehashing_unchanged_inputs(self):
        events = self.ensure()
        with (mock.patch.object(self.port, "run_harness"),
              mock.patch.object(self.port, "rewind_env"),
              mock.patch.object(subprocess, "call") as launch,
              mock.patch.dict(os.environ, SIGNALIS_FMOD_EVENTS=str(events))):
            with mock.patch.object(hashlib, "file_digest", side_effect=AssertionError):
                self.port.run(self.engine, self.game, 10)
            self.bank.write_bytes(b"A2")
            self.port.run(self.engine, self.game, 10, work=self.port.WORK,
                          env={"SIGNALIS_FMOD_EVENTS": "fmod/../fmod/events.json"})
            self.assertEqual(events.read_bytes(), b"A2")
            self.bank.write_bytes(b"A3!")
            self.port.run(self.engine, self.game, 10, env={"SIGNALIS_FMOD_EVENTS": "custom.json"})
            self.assertEqual(launch.call_args.kwargs["env"]["SIGNALIS_FMOD_EVENTS"], "custom.json")
            self.assertEqual(self.export.call_count, 2)
            self.port.play(self.engine, self.game, 10)
            self.assertEqual(events.read_bytes(), b"A3!")


class FmodExportAndGlueTests(unittest.TestCase):

    def test_export_fmod_structure_and_pins(self):
        mod = _load_export_fmod()
        self.assertEqual(
            mod.EXPECTED_COUNTS,
            {
                "banks": 14,
                "events": 500,
                "snapshots": 3,
                "buses": 32,
                "vcas": 4,
                "parameters": 41,
            },
        )
        self.assertEqual(mod.DEFAULT_OUT, WORK / "fmod" / "events.json")
        self.assertTrue(callable(mod.export_signalis_fmod))
        self.assertTrue(callable(mod.load_fmod_rules))
        self.assertTrue(callable(mod.main))

    def test_exported_events_json_if_present(self):
        out_json = WORK / "fmod" / "events.json"
        if not out_json.is_file():
            self.skipTest("work/fmod/events.json not generated yet")
        data = json.loads(out_json.read_text(encoding="utf-8"))
        named_events = [e for e in data["events"] if e["path"].startswith("event:/")]
        self.assertEqual(len(data["banks"]), 14)
        self.assertEqual(len(named_events), 500)
        self.assertEqual(len(data["snapshots"]), 3)
        self.assertEqual(len(data["buses"]), 32)
        self.assertEqual(len(data["vcas"]), 4)
        self.assertEqual(len(data["parameters"]), 41)
        bus_paths = {b["path"] for b in data["buses"]}
        for expected_bus in ("bus:/", "bus:/Music", "bus:/Radio", "bus:/UI", "bus:/SFX/Environment"):
            self.assertIn(expected_bus, bus_paths)

    def test_vita_canvas_rebind_uses_typed_uimodule(self):
        pack = json.loads((ROOT / "recovered" / "game-pack.json").read_text(encoding="utf-8"))
        fmod = next(a for a in pack["assemblies"] if a["name"] == "FmodCompat")
        self.assertIn("UnityEngine.UIModule.dll", fmod["replacement"]["references"])

        vita_src = (COMPAT_DIR / "VitaRuntime.cs").read_text(encoding="utf-8")
        self.assertIn("Resources.FindObjectsOfTypeAll<Canvas>()", vita_src)
        self.assertIn("canvas.worldCamera = diagCam;", vita_src)
        self.assertNotIn('FindUnityType("UnityEngine.Canvas")', vita_src)
        self.assertNotIn('GetProperty("worldCamera"', vita_src)

    def test_compat_csharp5_compile_and_runtime_smoke(self):
        csc = _find_csc()
        fmod_dir = _find_fmod_dir()
        if csc is None or fmod_dir is None:
            self.skipTest("csc or Radical tools/fmod not available (set RADICAL_ROOT)")
        compat = fmod_dir / "compat"
        core_sources = [compat / f"Fmod{n}.cs" for n in ("Config", "Json", "Runtime", "Instance", "Native")]
        signalis_sources = [
            COMPAT_DIR / "SignalisFmodSetup.cs",
            COMPAT_DIR / "FmodUnityBridge.cs",
            COMPAT_DIR / "VitaRuntime.cs",
            COMPAT_DIR / "VitaControls.cs",
            COMPAT_DIR / "VitaTrophies.cs",
        ]

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            stubs = t / "UnityStubs.cs"
            driver = t / "CompatSmokeDriver.cs"
            exe = t / "CompatSmoke.exe"
            stubs.write_text(UNITY_STUBS_CS, encoding="utf-8")
            driver.write_text(COMPAT_DRIVER_CS, encoding="utf-8")

            cmd = [
                str(csc), "-nologo", "-langversion:5", "-unsafe+", "-warnaserror+",
                f"-out:{exe}",
                str(stubs),
                *(str(s) for s in core_sources),
                *(str(s) for s in signalis_sources),
                str(driver),
            ]
            build = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(build.returncode, 0, f"csc failed:\n{build.stdout}\n{build.stderr}")

            run_cmd = [str(exe)] if os.name == "nt" else ["mono", str(exe)]
            res = subprocess.run(run_cmd, capture_output=True, text=True)
            self.assertEqual(res.returncode, 0, f"compat smoke failed:\n{res.stdout}\n{res.stderr}")
            self.assertIn("SIGNALIS_FMOD_COMPAT_OK", res.stdout)

    def test_signalis_fmod_pass_csharp5_compile_and_dry_run(self):
        csc = _find_csc()
        cecil = _find_cecil()
        fmod_dir = _find_fmod_dir()
        if csc is None or cecil is None or fmod_dir is None:
            self.skipTest("csc, Mono.Cecil.dll, or Radical tools/fmod not available")

        redirect_cs = fmod_dir / "passes" / "FmodRedirect.cs"
        signalis_pass_cs = PASSES_DIR / "SignalisFmodPass.cs"

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            # 1. Verify library compile of FmodRedirect.cs + SignalisFmodPass.cs under C# 5 -warnaserror+.
            pass_dll = t / "SignalisFmodPass.dll"
            build = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                    "-target:library", f"-out:{pass_dll}", f"-r:{cecil}",
                    str(redirect_cs), str(signalis_pass_cs),
                ],
                capture_output=True,
                text=True,
            )
            self.assertEqual(build.returncode, 0, f"pass csc failed:\n{build.stdout}\n{build.stderr}")

            # 2. If recovered Rewind assemblies are present locally, also dry-run on temp copies.
            rewind_asm = WORK / "recovered" / "rewind" / "assemblies"
            fmod_dll = rewind_asm / "FMODUnity.dll"
            acs_dll = rewind_asm / "Assembly-CSharp.dll"
            if not (fmod_dll.is_file() and acs_dll.is_file()):
                return

            compat = fmod_dir / "compat"
            stubs = t / "UnityStubs.cs"
            stubs.write_text(UNITY_STUBS_CS, encoding="utf-8")
            compat_dll = t / "FmodCompat.dll"
            build_compat = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-unsafe+", "-warnaserror+",
                    "-target:library", f"-out:{compat_dll}",
                    str(stubs),
                    *(str(compat / f"Fmod{n}.cs") for n in ("Config", "Json", "Runtime", "Instance", "Native")),
                    str(COMPAT_DIR / "SignalisFmodSetup.cs"),
                    str(COMPAT_DIR / "FmodUnityBridge.cs"),
                    str(COMPAT_DIR / "VitaRuntime.cs"),
                    str(COMPAT_DIR / "VitaControls.cs"),
                    str(COMPAT_DIR / "VitaTrophies.cs"),
                ],
                capture_output=True,
                text=True,
            )
            self.assertEqual(build_compat.returncode, 0, build_compat.stdout + build_compat.stderr)

            driver = t / "PassDryRunDriver.cs"
            driver.write_text(PASS_DRY_RUN_CS, encoding="utf-8")
            exe = t / "PassDryRun.exe"
            shutil.copy2(cecil, t / "Mono.Cecil.dll")
            rec_tools = fmod_dir.parent / "recovered"
            eng_cs = sorted(str(p) for p in (rec_tools / "engine").glob("*.cs"))
            rep_cs = sorted(
                str(p) for p in (rec_tools / "repairs").glob("*.cs")
                if p.name not in ("ILDump.cs", "RecoveredRepairs.cs")
            )
            build_driver = subprocess.run(
                [
                    str(csc), "-nologo", "-langversion:5", "-main:PassDryRunDriver",
                    f"-out:{exe}", f"-r:{t / 'Mono.Cecil.dll'}",
                    *eng_cs, *rep_cs,
                    str(redirect_cs), str(signalis_pass_cs),
                    str(PASSES_DIR / "RewiredStub.cs"), str(PASSES_DIR / "VitaOpt.cs"),
                    str(driver),
                ],
                capture_output=True,
                text=True,
            )
            self.assertEqual(build_driver.returncode, 0, build_driver.stdout + build_driver.stderr)

            out_dir = t / "out"
            out_dir.mkdir()
            run_cmd = [str(exe), str(rewind_asm), str(compat_dll), str(out_dir)]
            if os.name != "nt":
                run_cmd = ["mono"] + run_cmd
            res = subprocess.run(run_cmd, capture_output=True, text=True)
            self.assertEqual(res.returncode, 0, f"dry run failed:\n{res.stdout}\n{res.stderr}")
            self.assertIn("SIGNALIS_FMOD_PASS_OK verified=6", res.stdout)


if __name__ == "__main__":
    unittest.main()
