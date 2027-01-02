// Synthetic puzzle and trail checks against the shared Unity test doubles.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Signalis;
using UnityEngine;

namespace Radical
{
    public static class Runtime { public static string Target() { return "vita"; } }
}

namespace UnityStandardAssets.ImageEffects
{
    public class ScreenOverlay : Behaviour { public float intensity; }
}

public class EnemyController : Behaviour { }
public static class EnemyFXOption { public static bool ComplexEnemyFX = true; }
public static class PlayerState { public static int hp; public static float inviTimer; }
namespace RootMotion.FinalIK
{
    public class AimIK : Behaviour { }
    public class LimbIK : Behaviour { }
}
namespace UnityEngine
{
    public partial class Canvas
    {
        public bool broken;
        public Camera target;
        public Camera worldCamera
        {
            get { if (broken) throw new InvalidOperationException(); return target; }
            set { target = value; }
        }
    }
}
public static class BlackSleekGuiSubs { public static bool itemView; }
public class InventoryBase : Component
{
    public static int Screen;
    public bool inventoryOpen;
    public Camera InventoryRenTexCam, ItemCamera;
    public Transform InspectObj;
    public GameObject InventoryCanvas;
}

class Check : UnityEngine.Object, IPuzzleData, IPuzzleFactory
{
    static GameObject Child(GameObject parent, string name)
    {
        var child = new GameObject(name);
        child.transform.parent = parent.transform;
        parent.transform.children.Add(child.transform);
        return child;
    }

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void TestSetup()
    {
        var enemy = new GameObject("Enemy");
        enemy.AddComponent<EnemyController>();
        var walker = Child(Child(enemy, "Model"), "Walker").AddComponent<Behaviour>();
        var player = new GameObject("Player").AddComponent<Behaviour>();
        var panel = player.transform;
        var next = new Vector3(0, 450, 0);
        var vita = typeof(VitaRuntime).GetField("s_IsVita",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert(VitaRuntime.IsVita(), "synthetic target");
        vita.SetValue(null, false);
        VitaRuntime.FinishVitaSetup(player, false);
        VitaRuntime.FinishVitaSetup(walker, true);
        VitaRuntime.SetSlidePosition(panel, next, next);
        Assert(player.enabled && walker.enabled && panel.writes == 1, "PC unchanged");
        vita.SetValue(null, true);
        VitaRuntime.SetSlidePosition(panel, next, next);
        VitaRuntime.SetSlidePosition(panel, Vector3.zero, next);
        Assert(panel.writes == 2 && panel.localPosition.y == 0, "settled and moving panels");
        VitaRuntime.FinishVitaSetup(player, true);
        Assert(player.enabled, "non-enemy rig");
        VitaRuntime.FinishVitaSetup(player, false);
        Assert(!player.enabled, "retire one-shot behaviour");
        const string option = "RADICAL_GAME_VITA_ENEMY_IK";
        Environment.SetEnvironmentVariable(option, "1");
        VitaRuntime.FinishVitaSetup(walker, true);
        Assert(walker.enabled, "enemy IK opt-in");
        Environment.SetEnvironmentVariable(option, null);
        VitaRuntime.FinishVitaSetup(walker, true);
        Assert(!walker.enabled && enemy.GetComponent<EnemyController>().enabled, "only enemy foot placement");
    }

    static void TestTessellationFallback()
    {
        var vita = typeof(VitaRuntime).GetField("s_IsVita",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        vita.SetValue(null, false);
        VitaRuntime.EnsureInitialized();
        var tess = new Shader { name = "Shader Forge/LabRoomTest" };
        var other = new Shader { name = "Shader Forge/LabRoomTestExtra" };
        var floor = new Material(tess);
        var slab = new Material(tess);
        var untouched = new Material(other);
        Resources.sceneObjects = new UnityEngine.Object[] { new Material((Shader)null), floor, slab, untouched };
        Shader.missing = true;
        UnityEngine.SceneManagement.SceneManager.RaiseLoaded();
        Assert(floor.shader == tess && slab.shader == tess, "unavailable fallback preserves materials");
        Shader.missing = false;
        UnityEngine.SceneManagement.SceneManager.RaiseLoaded();
        var fallback = floor.shader;
        Assert(fallback.name == "Shader Forge/LabRoomTestNoTess" && slab.shader == fallback &&
               untouched.shader == other, "only tessellated shared materials changed");
        var next = new Material(tess);
        Resources.sceneObjects = new UnityEngine.Object[] { floor, next };
        UnityEngine.SceneManagement.SceneManager.RaiseLoaded();
        Assert(floor.shader == fallback && next.shader.name == fallback.name, "next scene and idempotence");
        Resources.sceneObjects = new UnityEngine.Object[0];
        vita.SetValue(null, true);
    }

    static void TestScenePhases()
    {
        var root = new GameObject("UI");
        var map = Child(root, "Minimap Persistent");
        var camera = Child(Child(Child(map, "CameraPivot"), "Gimbal"), "Camera").AddComponent<Camera>();
        var preview = Child(Child(map, "Minimap Preview"), "Camera").AddComponent<Camera>();
        var unrelated = Child(root, "Camera").AddComponent<Camera>();
        var diag = Child(root, "Diag/Effects Camera").AddComponent<Camera>();
        var overlay = Child(diag.gameObject, "UI Overlay Camera").AddComponent<Camera>();
        var broken = Child(root, "Broken").AddComponent<Canvas>();
        broken.broken = true;
        var canvas = Child(root, "Canvas").AddComponent<Canvas>();
        canvas.target = overlay;
        var enemy = Child(root, "InactiveEnemy");
        enemy.activeInHierarchy = false;
        enemy.AddComponent<EnemyController>();
        var model = Child(Child(enemy, "Body"), "Bones");
        var aim = model.AddComponent<RootMotion.FinalIK.AimIK>();
        var limb = model.AddComponent<RootMotion.FinalIK.LimbIK>();
        var player = Child(root, "Player").AddComponent<RootMotion.FinalIK.AimIK>();
        var mask = Child(enemy, "KLBR_BodyMask").AddComponent<MeshRenderer>();
        var body = Child(enemy, "KLBR_BodyFX.1").AddComponent<MeshRenderer>();
        var shield = Child(enemy, "ShieldFX").AddComponent<MeshRenderer>();
        var real = Child(enemy, "KLBR_Body").AddComponent<MeshRenderer>();
        var point = Child(root, "Point").AddComponent<Light>();
        point.type = LightType.Point;
        var spot = Child(root, "Short").AddComponent<Light>();
        spot.range = 32;
        var far = Child(root, "Long").AddComponent<Light>();
        far.range = 33;
        point.shadows = spot.shadows = far.shadows = LightShadows.Hard;
        var rt = new RenderTexture { name = "Enemy FX" };
        var ui = new RenderTexture { name = "UI Overlay" };
        Resources.cameras = new Camera[] { camera, preview, unrelated, diag, overlay };
        foreach (var c in Resources.cameras) c.gameObject.scene.handle = 1;
        Resources.sceneObjects = new UnityEngine.Object[] {
            broken, canvas, aim, limb, player, mask, body, shield, real, point, spot, far, rt, ui
        };
        foreach (var obj in Resources.sceneObjects)
            if (obj is Component) ((Component)obj).gameObject.scene.handle = 1;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
                                                      System.Reflection.BindingFlags.NonPublic;
        var runtime = typeof(VitaRuntime);
        var scan = runtime.GetMethod("OptimizeScenePostFx", flags);
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_NO_POINT_SHADOWS", "1");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MERGE_VHS_UI", "1");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_ENEMY_IK", "1");
        runtime.GetMethod("ApplyLowSpecGameToggles", flags).Invoke(null, null);
        EnemyFXOption.ComplexEnemyFX = true;
        scan.Invoke(null, new object[] { "fixture" });
        Assert(Debug.warning.Contains("canvas rebind") && Debug.warning.Contains("InvalidOperationException"),
               "canvas getter warning");
        Assert(canvas.target == diag && canvas.gameObject.layer == 7, "next canvas still rebound");
        Assert(point.shadows == LightShadows.None && spot.shadows == LightShadows.None &&
               far.shadows == LightShadows.Hard && rt.released && ui.released, "later phases ran");
        Assert(aim.enabled && limb.enabled && player.enabled, "IK override honored");
        Assert(!mask.enabled && body.enabled && shield.enabled && real.enabled, "only distortion mask removed");
        int layers = 1 | (1 << 5) | (1 << 19) | (1 << 23);
        Assert(camera.cullingMask == layers && preview.cullingMask == layers && unrelated.cullingMask == -1,
               "scope map layers to persistent cameras");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_ENEMY_IK", null);
        EnemyFXOption.ComplexEnemyFX = false;
        scan.Invoke(null, new object[] { "fixture" });
        Assert(!aim.enabled && !limb.enabled && player.enabled, "inactive enemy walk preserves player");
        Assert(!body.enabled && !shield.enabled && real.enabled, "extra FX removed only in simple mode");
        // Healthy scene check: EventUICanvas (Layer 23 -> 7, worldCamera -> diag),
        // AttractModeReturner/Canvas (Layer 0 -> 7), RenderCam Canvas (Layer 0 -> 6),
        // BookCanvas (Layer 5 preserved), InventoryCanvas (untouched), and 0 warnings.
        var healthyRoot = new GameObject("UI");
        healthyRoot.scene.handle = 1;
        var hDiag = Child(healthyRoot, "Diag/Effects Camera").AddComponent<Camera>();
        var hOverlay = Child(hDiag.gameObject, "UI Overlay Camera").AddComponent<Camera>();
        var eventUi = Child(hDiag.gameObject, "Event UI");
        eventUi.layer = 23;
        var eventCanvasGo = Child(eventUi, "EventUICanvas");
        eventCanvasGo.layer = 23;
        var eventCanvas = eventCanvasGo.AddComponent<Canvas>();
        eventCanvas.target = hOverlay;
        var eventPivot = Child(eventCanvasGo, "Pivot");
        eventPivot.layer = 23;
        var eventIcon = Child(eventPivot, "Icon");
        eventIcon.layer = 23;
        var attract = Child(healthyRoot, "AttractModeReturner");
        var attractCanvasGo = Child(attract, "Canvas");
        var attractCanvas = attractCanvasGo.AddComponent<Canvas>();
        attractCanvas.target = hDiag;
        var attractBlack = Child(attractCanvasGo, "Black");
        var renderRoot = new GameObject("RenderCam");
        var renderCam = Child(renderRoot, "Camera").AddComponent<Camera>();
        var renderCanvasGo = new GameObject("RenderCanvas");
        var renderCanvas = renderCanvasGo.AddComponent<Canvas>();
        renderCanvas.target = renderCam;
        var bookCanvasGo = Child(healthyRoot, "BookCanvas");
        bookCanvasGo.layer = 5;
        var bookCanvas = bookCanvasGo.AddComponent<Canvas>();
        bookCanvas.target = hDiag;
        var invCam = new GameObject("Inventory Camera").AddComponent<Camera>();
        var invCanvasGo = new GameObject("InventoryCanvas");
        invCanvasGo.layer = 5;
        var invCanvas = invCanvasGo.AddComponent<Canvas>();
        invCanvas.renderMode = RenderMode.WorldSpace;
        invCanvas.target = invCam;
        var destroyedCanvasGo = Child(hDiag.gameObject, "DestroyedCanvas");
        destroyedCanvasGo.layer = 23;
        var destroyedCanvas = destroyedCanvasGo.AddComponent<Canvas>();
        destroyedCanvas.destroyed = true;
        destroyedCanvas.broken = true;
        destroyedCanvas.target = hOverlay;
        var deadOverlayCam = Child(hDiag.gameObject, "UI Overlay Camera").AddComponent<Camera>();
        deadOverlayCam.destroyed = true;
        var deadCamCanvasGo = new GameObject("DeadCamCanvas");
        deadCamCanvasGo.layer = 23;
        var deadCamCanvas = deadCamCanvasGo.AddComponent<Canvas>();
        deadCamCanvas.target = deadOverlayCam;
        Resources.cameras = new Camera[] { hDiag, hOverlay, renderCam, invCam };
        foreach (var c in Resources.cameras) c.gameObject.scene.handle = 1;
        Resources.sceneObjects = new UnityEngine.Object[] {
            destroyedCanvas, deadCamCanvas, eventCanvas, attractCanvas, renderCanvas, bookCanvas, invCanvas
        };
        foreach (var obj in Resources.sceneObjects)
            if (obj is Component) ((Component)obj).gameObject.scene.handle = 1;
        Canvas[] enumeratedCanvases = Resources.FindObjectsOfTypeAll<Canvas>();
        Assert(Array.Exists(enumeratedCanvases, c => ReferenceEquals(c, destroyedCanvas)),
               "destroyed Canvas wrapper reaches VitaRuntime enumeration");
        Debug.warning = null;
        scan.Invoke(null, new object[] { "ROT_Rotfront" });
        Assert(Debug.warning == null, "healthy typed Canvas rebind skips destroyed canvases with zero warnings");
        Assert(!hOverlay.enabled && hOverlay.cullingMask == 0, "UI Overlay Camera disabled");
        Assert(ReferenceEquals(destroyedCanvas.target, hOverlay),
               "destroyed Canvas skipped before worldCamera access");
        Assert(ReferenceEquals(deadCamCanvas.target, deadOverlayCam) && deadCamCanvasGo.layer == 23,
               "Canvas with destroyed worldCamera skipped without rebind");
        Assert(eventCanvas.target == hDiag && eventCanvasGo.layer == 7 && eventIcon.layer == 7,
               "EventUICanvas rebound to Diag/Effects Camera on Layer 7");
        Assert(attractCanvasGo.layer == 7 && attractBlack.layer == 7,
               "AttractModeReturner/Canvas moved to Layer 7");
        Assert(renderCanvasGo.layer == 6, "RenderCam Canvas moved to Layer 6");
        Assert(bookCanvasGo.layer == 5 && bookCanvas.target == hDiag, "BookCanvas stays on Layer 5");
        Assert(invCanvas.renderMode == RenderMode.WorldSpace && invCanvasGo.layer == 5 && invCanvas.target == invCam,
               "WorldSpace InventoryCanvas untouched");

        Resources.sceneObjects = new UnityEngine.Object[0];
        Resources.cameras = new Camera[0];
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_PIXEL_LIGHTS", null);
        runtime.GetMethod("ApplyQualitySettings", flags).Invoke(null, null);
        Assert(QualitySettings.pixelLightCount == 4, "default pixel light count raised to 4");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_PIXEL_LIGHTS", "12");
        runtime.GetMethod("ApplyQualitySettings", flags).Invoke(null, null);
        Assert(QualitySettings.pixelLightCount == 6, "high pixel light override clamped");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_PIXEL_LIGHTS", "1");
        runtime.GetMethod("ApplyQualitySettings", flags).Invoke(null, null);
        Assert(QualitySettings.pixelLightCount == 1, "lower override retained");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_PIXEL_LIGHTS", null);
    }

    static void TestHotUpdates()
    {
        bool visible;
        Time.frameCount = 8;
        Assert(!VitaRuntime.ShouldSkipPeriodic(2), "frame fallback");
        Assert(!VitaRuntime.TrySight(1, out visible), "cold sight");
        VitaRuntime.StoreSight(false, 1);
        VitaRuntime.StoreSight(true, 2);
        Time.frameCount = 9;
        Assert(VitaRuntime.TrySight(1, out visible) && !visible, "cached false");
        Time.frameCount = 10;
        Assert(VitaRuntime.TrySight(1, out visible) && !VitaRuntime.TrySight(2, out visible), "stagger");
        Time.frameCount = 11;
        Assert(!VitaRuntime.TrySight(1, out visible), "refresh slot");
        VitaRuntime.StoreSight(true, 1);
        Assert(VitaRuntime.TrySight(1, out visible) && visible, "same frame reuse");
        VitaRuntime.StoreSight(false, 129);
        Assert(!VitaRuntime.TrySight(1, out visible), "slot collision");
        VitaRuntime.ForgetSight(129);
        Assert(!VitaRuntime.TrySight(129, out visible), "disable invalidation");
        Time.frameCount = 14;
        Assert(!VitaRuntime.TrySight(2, out visible), "expired sight");
        var finder = new object();
        Assert(!VitaRuntime.ReuseWallCheck(finder, Vector3.zero) &&
               VitaRuntime.ReuseWallCheck(finder, new Vector3(0.05f, 0, 0)) &&
               !VitaRuntime.ReuseWallCheck(finder, new Vector3(0.11f, 0, 0)), "wall movement threshold");
        Time.frameCount += 12;
        Assert(!VitaRuntime.ReuseWallCheck(finder, new Vector3(0.11f, 0, 0)), "stationary refresh");
        var cam = new GameObject("map");
        var room = new GameObject("room");
        var floor = new GameObject("floor");
        Func<bool> idle = () => VitaRuntime.MapIdle(0, 3, false, cam, room, cam, floor, 0);
        Assert(!idle() && idle(), "idle map");
        cam.transform.position = Vector3.forward + new Vector3(1, 0, 0);
        Assert(!idle() && idle(), "map panning");
        room = new GameObject("other room");
        Assert(!idle() && idle(), "room change");
        Assert(!VitaRuntime.MapIdle(0, 3, false, cam, room, cam, floor, 1) && !idle(), "floor change");
        Assert(!VitaRuntime.MapIdle(1, 3, false, cam, room, cam, floor, 0) && !idle(), "map reopen");
        Assert(!VitaRuntime.MapIdle(0, 3, true, cam, room, cam, floor, 0) && !idle(), "no data invalidation");
        Assert(!VitaRuntime.CoordinatesUnchanged(cam, 0, 0) && VitaRuntime.CoordinatesUnchanged(cam, 0, 0) &&
               !VitaRuntime.CoordinatesUnchanged(cam, 0, -1) && !VitaRuntime.CoordinatesUnchanged(room, 0, -1),
               "coordinates and label identity");
        var ekg = new GameObject("EKGCam").AddComponent<Camera>();
        Assert(!VitaRuntime.TrailHidden(ekg), "visible EKG");
        ekg.enabled = false;
        Assert(VitaRuntime.TrailHidden(ekg), "hidden EKG");
        int tick = 0;
        float pending = 0, realPending = 0, dt = 0.01f, real = 0.02f;
        Time.frameCount = 27;
        Assert(VitaRuntime.HalfRate(ref tick, ref pending, ref realPending, ref dt, ref real), "skip odd");
        Time.frameCount++;
        dt = 0;
        real = 0.04f;
        Assert(!VitaRuntime.HalfRate(ref tick, ref pending, ref realPending, ref dt, ref real) &&
               dt == 0.01f && Math.Abs(real - 0.06f) < 0.0001f, "carry actual scaled and unscaled time");

        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
        var flags = hidden | System.Reflection.BindingFlags.Instance;
        Type monitor = typeof(VitaRuntime).GetNestedType("VitaCameraMonitor", hidden);
        var watcher = Activator.CreateInstance(monitor, true);
        Action frame = () => monitor.GetMethod("Update", flags).Invoke(watcher, null);
        frame();
        Time.frameCount++;
        Assert(!VitaRuntime.ShouldSkipPeriodic(2), "periodic checks use monitor frame");
        frame();
        Assert(VitaRuntime.ShouldSkipPeriodic(2), "frame advanced");
        Type bench = typeof(VitaRuntime).GetNestedType("BenchDriverBehaviour", hidden);
        var driver = Activator.CreateInstance(bench, true);
        Action protect = () => bench.GetMethod("ProtectBenchmarkPlayer", flags).Invoke(driver, null);
        protect();
        Assert(PlayerState.hp == 100 && PlayerState.inviTimer == 2f, "first protection immediate");
        PlayerState.inviTimer = 1f;
        Time.frameCount += 14;
        frame();
        protect();
        Assert(PlayerState.inviTimer == 1f, "skip redundant writes");
        Time.frameCount++;
        frame();
        protect();
        Assert(PlayerState.inviTimer == 2f, "refresh after fifteen frames");
        monitor.GetMethod("OnDisable", flags).Invoke(watcher, null);
    }

    static void TestPreviews()
    {
        var ui = new GameObject("UI");
        var root = Child(ui, "Inventory");
        var pivot = Child(Child(ui, "Minimap Persistent"), "CameraPivot");
        var map = Child(Child(pivot, "Gimbal"), "Camera").AddComponent<Camera>();
        map.targetTexture = new RenderTexture { name = "Minimap" };
        map.depth = 16.16f;
        var inv = root.AddComponent<InventoryBase>();
        var canvas = inv.InventoryCanvas = Child(root, "InventoryCanvas");
        var mask = Child(canvas, "Inv Mask").transform;
        var radio = Child(canvas, "Radio Diagnostics Mask").transform;
        var box = Child(canvas, "Box Mask").transform;
        var source = Child(root, "Inventory Camera").AddComponent<Camera>();
        var fade = source.gameObject.AddComponent<UnityStandardAssets.ImageEffects.ScreenOverlay>();
        var item = inv.ItemCamera = Child(root, "ItemCamera").AddComponent<Camera>();
        var ekg = Child(Child(root, "EKG"), "EKGCam").AddComponent<Camera>();
        item.targetTexture = new RenderTexture { name = "InventoryItem" };
        inv.InventoryRenTexCam = Child(root, "RenTexCamInventory").AddComponent<Camera>();
        inv.InventoryRenTexCam.depth = 4f;
        inv.InventoryRenTexCam.targetTexture = new RenderTexture { name = "MainScreen" };
        Resources.cameras = new Camera[] { source, ekg, item, inv.InventoryRenTexCam };
        foreach (var camera in Resources.cameras) camera.gameObject.scene.handle = 1;
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
        Type type = typeof(VitaRuntime).GetNestedType("VitaCameraMonitor", hidden);
        object watcher = Activator.CreateInstance(type, true);
        var flags = hidden | System.Reflection.BindingFlags.Instance;
        Action tick = () => type.GetMethod("LateUpdate", flags).Invoke(watcher, null);
        Action scan = () => type.GetMethod("Rescan").Invoke(watcher, null);
        scan();
        inv.inventoryOpen = true;
        var far = new Vector3(0, 444, 0);
        InventoryBase.Screen = 0;
        box.localPosition = radio.localPosition = far;
        tick();
        Assert(item.enabled && ekg.enabled, "outgoing inventory still visible");
        mask.localPosition = far;
        Time.frameCount = 6;
        tick();
        Assert(!item.enabled && !ekg.enabled, "map has no preview consumers on decorative tick");
        Assert(map.depth > source.depth && map.depth < inv.InventoryRenTexCam.depth, "contiguous MainScreen draws");
        radio.localPosition = Vector3.zero;
        tick();
        Assert(!item.enabled && ekg.enabled, "outgoing diagnostics");
        InventoryBase.Screen = 2;
        tick();
        Assert(!item.enabled && ekg.enabled && map.depth == 16.16f, "radio EKG and map order");
        BlackSleekGuiSubs.itemView = true;
        tick();
        Assert(item.enabled, "dialogue takes over preview");
        BlackSleekGuiSubs.itemView = false;
        tick();
        fade.intensity = 0.1f;
        tick();
        Assert(item.enabled && ekg.enabled, "restore on first fade frame");
        fade.intensity = 0;
        InventoryBase.Screen = 1;
        tick();
        Assert(item.enabled && ekg.enabled, "clear empty slot once");
        tick();
        Assert(!item.enabled && ekg.enabled, "reuse cleared target");
        item.targetTexture = new RenderTexture();
        tick();
        Assert(item.enabled, "clear replacement target");
        tick();
        inv.InspectObj = new GameObject("Model").transform;
        tick();
        Assert(item.enabled, "inspect model on first frame");
        InventoryBase.Screen = 0;
        radio.localPosition = far;
        tick();
        type.GetMethod("OnDisable", flags).Invoke(watcher, null);
        Assert(item.enabled && ekg.enabled && fade.enabled && map.depth == 16.16f, "restore before monitor teardown");
        tick();
        scan();
        Assert(item.enabled && ekg.enabled && map.depth == 16.16f, "release suppression on scene rescan");
        map.targetTexture.name = "Other";
        item.enabled = false;
        tick();
        Assert(map.depth == 16.16f, "unrelated render target untouched");
        map.targetTexture.name = "Minimap";
        InventoryBase.Screen = 3;
        tick();
        Assert(!item.enabled && ekg.enabled, "storage preserves game-disabled item camera");
        item.enabled = true;
        InventoryBase.Screen = 0;
        tick();
        map.depth = 5f;
        inv.inventoryOpen = source.enabled = false;
        tick();
        Assert(!item.enabled && !ekg.enabled && fade.enabled && map.depth == 5f, "do not undo game close or new depth");
    }

    class Item : IPuzzleData
    {
        public UnityEngine.Object link;
        public float size;
        public void ReadPuzzle(PuzzleReader reader)
        {
            link = reader.ReadReference("link");
            size = reader.ReadFloat("size");
        }
    }

    bool[,] grid;
    GameObject[,] lamps;
    List<Item> items;
    public IPuzzleData NewPuzzleItem() { return new Item(); }
    public void ReadPuzzle(PuzzleReader reader)
    {
        grid = reader.ReadBits("grid");
        lamps = reader.ReadLights("lamps");
        items = reader.ReadList<Item>("items");
    }

    class Point : ITrailPoint
    {
        readonly TrailSample sample;
        public Point(float x, bool end) { sample = new TrailSample(new Vector3(x, 0, 0), 0, end); }
        public TrailSample GetTrailSample() { return sample; }
    }

    static void TestVita54ManagedHelpers()
    {
        // 1. EulerDegToQuaternion: single-axis + general ZXY exactness (qY * qX * qZ)
        Quaternion qy = VitaRuntime.EulerDegToQuaternion(0f, 90f, 0f);
        float invSqrt2 = (float)(1.0 / Math.Sqrt(2.0));
        Assert(Math.Abs(qy.x) < 1e-5f && Math.Abs(qy.y - invSqrt2) < 1e-5f &&
               Math.Abs(qy.z) < 1e-5f && Math.Abs(qy.w - invSqrt2) < 1e-5f, "EulerDeg Y 90");
        Quaternion qx = VitaRuntime.EulerDegToQuaternion(30f, 0f, 0f);
        Quaternion qz = VitaRuntime.EulerDegToQuaternion(0f, 0f, 45f);
        Quaternion qy2 = VitaRuntime.EulerDegToQuaternion(0f, 60f, 0f);
        Quaternion qRef = qy2 * (qx * qz);
        Quaternion qGen = VitaRuntime.EulerDegToQuaternion(30f, 60f, 45f);
        Assert(Math.Abs(qGen.x - qRef.x) < 1e-5f && Math.Abs(qGen.y - qRef.y) < 1e-5f &&
               Math.Abs(qGen.z - qRef.z) < 1e-5f && Math.Abs(qGen.w - qRef.w) < 1e-5f, "EulerDeg ZXY match");

        // 2. AutoRotateUpdate: skips zero rotation, caches Transform, applies local & world
        Time.frameCount = 200;
        Time.deltaTime = 0.5f;
        var arGo = new GameObject("fan");
        var arComp = arGo.AddComponent<Behaviour>();
        Transform cachedTr = null;
        VitaRuntime.AutoRotateUpdate(ref cachedTr, arComp, Vector3.zero, false);
        Assert(cachedTr == null && arGo.transform.localRotation.w == 1f, "AutoRotate zero skips");
        VitaRuntime.AutoRotateUpdate(ref cachedTr, arComp, new Vector3(0f, 180f, 0f), false);
        Assert(ReferenceEquals(cachedTr, arGo.transform) && Math.Abs(arGo.transform.localRotation.y - invSqrt2) < 1e-5f,
               "AutoRotate local Y");
        VitaRuntime.AutoRotateUpdate(ref cachedTr, arComp, new Vector3(0f, 0f, 180f), true);
        Assert(Math.Abs(arGo.transform.rotation.z - invSqrt2) < 1e-5f, "AutoRotate world Z");

        // 3. ImprovedAnchorUpdate: only writes when locked axis differs (ignores unlocked axis diff)
        var iaGo = new GameObject("ia");
        var iaComp = iaGo.AddComponent<Behaviour>();
        iaGo.transform.localPosition = new Vector3(5f, 2f, 3f);
        int w0 = iaGo.transform.writes;
        Transform iaTr = null;
        VitaRuntime.ImprovedAnchorUpdate(ref iaTr, iaComp, new Vector3(0f, 2f, 0f), false, true, false);
        Assert(iaGo.transform.writes == w0 && ReferenceEquals(iaTr, iaGo.transform), "ImprovedAnchor clean skip");
        VitaRuntime.ImprovedAnchorUpdate(ref iaTr, iaComp, new Vector3(1f, 2f, 9f), true, false, true);
        Assert(iaGo.transform.writes == w0 + 1 && iaGo.transform.localPosition.x == 1f &&
               iaGo.transform.localPosition.y == 2f && iaGo.transform.localPosition.z == 9f, "ImprovedAnchor locked write");

        // 4. AnchorUpdate & SnapLocalYZero
        var anGo = new GameObject("an");
        var anComp = anGo.AddComponent<Behaviour>();
        anGo.transform.localPosition = new Vector3(3f, 4f, 5f);
        Transform anTr = null;
        Vector3 savedAnchor = Vector3.zero;
        VitaRuntime.AnchorUpdate(ref anTr, anComp, false, ref savedAnchor);
        Assert(savedAnchor.x == 3f && savedAnchor.y == 4f && savedAnchor.z == 5f, "Anchor record");
        int aw0 = anGo.transform.writes;
        VitaRuntime.AnchorUpdate(ref anTr, anComp, true, ref savedAnchor);
        Assert(anGo.transform.writes == aw0, "Anchor unchanged skip");
        anGo.transform.localPosition = new Vector3(1f, 4f, 5f);
        aw0 = anGo.transform.writes;
        VitaRuntime.AnchorUpdate(ref anTr, anComp, true, ref savedAnchor);
        Assert(anGo.transform.writes == aw0 + 1 && anGo.transform.localPosition.x == 3f, "Anchor restore");

        Transform snapTr = null;
        anGo.transform.localPosition = new Vector3(2f, 0f, 7f);
        int sw0 = anGo.transform.writes;
        VitaRuntime.SnapLocalYZero(ref snapTr, anComp);
        Assert(anGo.transform.writes == sw0, "SnapLocalYZero clean skip");
        anGo.transform.localPosition = new Vector3(2f, 0.5f, 7f);
        sw0 = anGo.transform.writes;
        VitaRuntime.SnapLocalYZero(ref snapTr, anComp);
        Assert(anGo.transform.writes == sw0 + 1 && anGo.transform.localPosition.y == 0f, "SnapLocalYZero snap");

        // 5. SetActiveCached & SetBoolCached
        var child = new GameObject("hurtbox");
        byte actState = 0;
        VitaRuntime.SetActiveCached(child, false, ref actState);
        Assert(!child.activeSelf && actState == 1, "SetActiveCached false");
        child.activeSelf = true; // sentinel to detect redundant call
        VitaRuntime.SetActiveCached(child, false, ref actState);
        Assert(child.activeSelf, "SetActiveCached skipped redundant false");
        VitaRuntime.SetActiveCached(child, true, ref actState);
        Assert(child.activeSelf && actState == 2, "SetActiveCached true");

        var anim = new GameObject("anim").AddComponent<Animator>();
        byte boolState = 0;
        VitaRuntime.SetBoolCached(anim, 42, true, ref boolState);
        VitaRuntime.SetBoolCached(anim, 42, true, ref boolState);
        Assert(anim.setBoolCalls == 1 && anim.lastBoolId == 42 && anim.lastBoolValue, "SetBoolCached dedup");
        VitaRuntime.SetBoolCached(anim, 42, false, ref boolState);
        Assert(anim.setBoolCalls == 2 && !anim.lastBoolValue, "SetBoolCached transition");

        // 6. IsLocalRotUnchanged, IsFloatUnchanged, SetAudioVolumeCached, ShouldSkipStaggered, GetCachedTransformPos
        byte rValid = 0;
        Quaternion lastRot = Quaternion.identity;
        var lidTr = new GameObject("lid").transform;
        lidTr.localRotation = new Quaternion(0.1f, 0f, 0f, 0.99f);
        Assert(!VitaRuntime.IsLocalRotUnchanged(ref rValid, ref lastRot, lidTr), "lid first miss");
        Assert(VitaRuntime.IsLocalRotUnchanged(ref rValid, ref lastRot, lidTr), "lid second hit");
        lidTr.localRotation = new Quaternion(0.2f, 0f, 0f, 0.98f);
        Assert(!VitaRuntime.IsLocalRotUnchanged(ref rValid, ref lastRot, lidTr), "lid changed miss");

        byte vSent = 0;
        float vLast = 0f;
        Assert(!VitaRuntime.IsFloatUnchanged(ref vSent, ref vLast, 0f), "float first miss");
        Assert(VitaRuntime.IsFloatUnchanged(ref vSent, ref vLast, 0.00005f), "float tol hit");
        Assert(!VitaRuntime.IsFloatUnchanged(ref vSent, ref vLast, 0.5f), "float changed miss");

        var src = new GameObject("as").AddComponent<AudioSource>();
        byte asSent = 0;
        float asLast = 0f;
        VitaRuntime.SetAudioVolumeCached(src, 0.4f, ref asSent, ref asLast);
        Assert(Math.Abs(src.volume - 0.4f) < 1e-6f, "SetAudioVolumeCached first");
        src.volume = 0.9f; // sentinel
        VitaRuntime.SetAudioVolumeCached(src, 0.4f, ref asSent, ref asLast);
        Assert(Math.Abs(src.volume - 0.9f) < 1e-6f, "SetAudioVolumeCached skip");

        int runs = 0;
        for (int f = 100; f < 106; f++)
        {
            Time.frameCount = f;
            if (!VitaRuntime.ShouldSkipStaggered(7, 6)) runs++;
        }
        Assert(runs == 1, "ShouldSkipStaggered runs exactly 1/6");

        var pTr = new GameObject("player").transform;
        Time.frameCount = 300;
        pTr.position = new Vector3(1f, 2f, 3f);
        Vector3 cp1 = VitaRuntime.GetCachedTransformPos(pTr);
        pTr.position = new Vector3(9f, 9f, 9f);
        Vector3 cp2 = VitaRuntime.GetCachedTransformPos(pTr);
        Assert(cp1.x == 1f && cp2.x == 1f, "GetCachedTransformPos same-frame cache");
        Time.frameCount = 301;
        Vector3 cp3 = VitaRuntime.GetCachedTransformPos(pTr);
        Assert(cp3.x == 9f, "GetCachedTransformPos next-frame refresh");

        // 7. UpdateDuplicateBars inactive skip + bar/ghost cache
        var b0 = new GameObject("b0");
        var g0 = new GameObject("g0");
        var s0 = new GameObject("s0");
        s0.transform.localScale = new Vector3(1f, 2f, 1f);
        b0.activeInHierarchy = false;
        VitaRuntime.UpdateDuplicateBars(new[] { b0.transform }, new[] { g0.transform }, new[] { s0.transform }, 0.5f, 1f);
        Assert(b0.transform.localScale.y == 0f, "DuplicateBars inactive skip");
        b0.activeInHierarchy = true;
        Time.unscaledDeltaTime = 0.1f;
        VitaRuntime.UpdateDuplicateBars(new[] { b0.transform }, new[] { g0.transform }, new[] { s0.transform }, 0.5f, 1f);
        Assert(Math.Abs(b0.transform.localScale.y - 1f) < 1e-5f && Math.Abs(g0.transform.localScale.y - 1f) < 1e-5f,
               "DuplicateBars active rise");
        s0.transform.localScale = new Vector3(1f, 0f, 1f);
        VitaRuntime.UpdateDuplicateBars(new[] { b0.transform }, new[] { g0.transform }, new[] { s0.transform }, 0.5f, 1f);
        Assert(Math.Abs(b0.transform.localScale.y) < 1e-5f && Math.Abs(g0.transform.localScale.y - 0.9f) < 1e-5f,
               "DuplicateBars ghost decay");

        // 8. IsAttachedPoseUnchanged
        byte pValid = 0;
        Vector3 lp = Vector3.zero, lv = Vector3.zero;
        Quaternion lr = Quaternion.identity;
        var eGo = new GameObject("emitter");
        var eRb = eGo.AddComponent<Rigidbody>();
        eGo.transform.position = new Vector3(1f, 2f, 3f);
        eRb.velocity = new Vector3(0f, 1f, 0f);
        Assert(!VitaRuntime.IsAttachedPoseUnchanged(ref pValid, ref lp, ref lr, ref lv, eGo.transform, eRb, null),
               "AttachedPose first miss");
        Assert(VitaRuntime.IsAttachedPoseUnchanged(ref pValid, ref lp, ref lr, ref lv, eGo.transform, eRb, null),
               "AttachedPose steady hit");
        eRb.velocity = new Vector3(0f, 2f, 0f);
        Assert(!VitaRuntime.IsAttachedPoseUnchanged(ref pValid, ref lp, ref lr, ref lv, eGo.transform, eRb, null),
               "AttachedPose vel change miss");

        // 9. GetCachedTransform & GetCachedGoTransform (including destroyed-wrapper refresh)
        Transform cTr = null;
        Transform got1 = VitaRuntime.GetCachedTransform(ref cTr, eRb);
        Transform got2 = VitaRuntime.GetCachedTransform(ref cTr, eRb);
        Assert(ReferenceEquals(got1, eGo.transform) && ReferenceEquals(got2, eGo.transform), "GetCachedTransform");
        Transform deadTr = new GameObject("dead").transform;
        deadTr.destroyed = true;
        cTr = deadTr;
        Transform gotRefreshed = VitaRuntime.GetCachedTransform(ref cTr, eRb);
        Assert(ReferenceEquals(gotRefreshed, eGo.transform) && ReferenceEquals(cTr, eGo.transform),
               "GetCachedTransform refreshes destroyed cached wrapper");
        Transform goTr1 = VitaRuntime.GetCachedGoTransform(eGo);
        Transform goTr2 = VitaRuntime.GetCachedGoTransform(eGo);
        Assert(ReferenceEquals(goTr1, eGo.transform) && ReferenceEquals(goTr2, eGo.transform), "GetCachedGoTransform");
        var ephemeralGo = new GameObject("ephemeral");
        Transform ephTr1 = VitaRuntime.GetCachedGoTransform(ephemeralGo);
        Assert(ReferenceEquals(ephTr1, ephemeralGo.transform), "GetCachedGoTransform initial");
        ephTr1.destroyed = true;
        Transform freshTr = new Transform();
        ephemeralGo.transform = freshTr;
        Transform ephTr2 = VitaRuntime.GetCachedGoTransform(ephemeralGo);
        Assert(ReferenceEquals(ephTr2, freshTr), "GetCachedGoTransform refreshes destroyed cached Transform");

        // 10. SetActiveIfChanged & SetLocalScaleIfChanged
        var toggleGo = new GameObject("toggle");
        VitaRuntime.SetActiveIfChanged(toggleGo, false);
        Assert(!toggleGo.activeSelf, "SetActiveIfChanged -> false");
        VitaRuntime.SetActiveIfChanged(toggleGo, false);
        Assert(!toggleGo.activeSelf, "SetActiveIfChanged steady false");
        VitaRuntime.SetActiveIfChanged(toggleGo, true);
        Assert(toggleGo.activeSelf, "SetActiveIfChanged -> true");
        VitaRuntime.SetLocalScaleIfChanged(toggleGo.transform, new Vector3(2f, 2f, 2f));
        Assert(toggleGo.transform.localScale.x == 2f, "SetLocalScaleIfChanged write");
        VitaRuntime.SetLocalScaleIfChanged(toggleGo.transform, new Vector3(2f, 2f, 2f));
        Assert(toggleGo.transform.localScale.x == 2f, "SetLocalScaleIfChanged steady");

        // 11. ShouldSkipStaggeredCached: bit-exact unchecked (Frame + id) % 6 parity for all int32 extremes
        int[] testIds = new int[] { 0, 1, 6, 13, -1, -6, -7, -12, -13, int.MinValue, int.MaxValue - 2, int.MaxValue };
        for (int ti = 0; ti < testIds.Length; ti++)
        {
            var idObj = new GameObject("id_" + ti);
            idObj.instanceId = testIds[ti];
            long cachedId = 0L;
            int ranStag = 0;
            for (int f = 0; f < 18; f++)
            {
                Time.frameCount = f;
                bool expected = VitaRuntime.ShouldSkipStaggered(testIds[ti], 6);
                bool actual = VitaRuntime.ShouldSkipStaggeredCached(ref cachedId, idObj, 6);
                Assert(actual == expected, "ShouldSkipStaggeredCached matches GetInstanceID schedule id=" + testIds[ti] + " f=" + f);
                if (!actual) ranStag++;
            }
            Assert(cachedId != 0L && ranStag >= 2 && ranStag <= 4 && idObj.instanceIdCalls == 1,
                   "ShouldSkipStaggeredCached caches 1 GetInstanceID call id=" + testIds[ti]);
        }

        // 12. TryGetCachedInteraction / StoreCachedInteraction
        Component hitOut;
        Assert(!VitaRuntime.TryGetCachedInteraction(eRb, out hitOut) && hitOut == null, "InterCache miss");
        VitaRuntime.StoreCachedInteraction(eRb, eRb);
        Assert(VitaRuntime.TryGetCachedInteraction(eRb, out hitOut) && ReferenceEquals(hitOut, eRb), "InterCache hit");

        // 13. PollVitaJoystickFast & CanSkipIdleRewiredCore (0-latency wake + 3-frame settle)
        VitaRuntime.ResetRewiredIdle();
        Input.StubAxisValue = 0f;
        Input.StubPressedKey = 0;
        float[] rawAxes = new float[29];
        bool[] calAxes = new bool[29];
        Time.frameCount = 100;
        int fl0 = VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes);
        Assert(fl0 == 3 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired first poll runs both + settle=3");
        Time.frameCount = 101;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired settle=2");
        Time.frameCount = 102;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired settle=1");
        Time.frameCount = 103;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired settled idle skips core");
        Assert(!VitaRuntime.CanSkipIdleRewiredCore(1), "Rewired skip only on updateLoop 0");
        // Zero-latency wake on button press (only button map flag set!)
        Input.StubPressedKey = 350;
        Time.frameCount = 104;
        int flBtn = VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes);
        Assert(flBtn == 2 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired button press wakes immediately with btn flag only");
        // Button held steady -> flags==0, still active so core MUST run
        Time.frameCount = 105;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired button held keeps core active");
        // Button released -> btn flag set, 3 settle frames before idle resumes
        Input.StubPressedKey = 0;
        Time.frameCount = 106;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 2 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired release runs btn map + settle=3");
        Time.frameCount = 107;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired post-release settle=2");
        Time.frameCount = 108;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired post-release settle=1");
        Time.frameCount = 109;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired returns to settled idle");
        // Axis move wakes with axis flag only
        Input.StubAxisValue = 0.75f;
        Time.frameCount = 110;
        int flAxis = VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes);
        Assert(flAxis == 1 && rawAxes[0] == 0.75f && !VitaRuntime.CanSkipIdleRewiredCore(0), "Rewired axis wakes with axis flag only");
        // Held input across a mapped-state reset (tBKrLfYPPsCTkwPzdLrcQWDVbK / SetUnityJoystickId)
        // with the exact same rawAxes array reference must force BOTH axis+button map refresh (flags==3).
        Input.StubPressedKey = 350;
        Time.frameCount = 111;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 2, "Rewired btn pressed while axis held");
        Time.frameCount = 112;
        Assert(VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes) == 0 && !VitaRuntime.CanSkipIdleRewiredCore(0),
               "Rewired steady held axis+btn has flags=0 while core stays active");
        VitaRuntime.ResetRewiredIdle();
        Time.frameCount = 113;
        int flAfterReset = VitaRuntime.PollVitaJoystickFast(1, rawAxes, calAxes);
        Assert(flAfterReset == 3 && !VitaRuntime.CanSkipIdleRewiredCore(0),
               "Rewired ResetRewiredIdle forces both axis+button map refresh with same rawAxes ref");
        Input.StubAxisValue = 0f;
        Input.StubPressedKey = 0;
        VitaRuntime.ResetRewiredIdle();
    }

    static void Main()
    {
        TestSetup();
        TestTessellationFallback();
        TestScenePhases();
        TestHotUpdates();
        TestPreviews();
        TestVita54ManagedHelpers();
        var puzzle = new Check();
        var bytes = File.ReadAllBytes("fixture.bin");
        var refs = new List<UnityEngine.Object>();
        for (int i = 0; i < 9; i++) refs.Add(new GameObject("lamp"));
        if (PuzzleReader.TryRead(refs[0], bytes, refs) || !PuzzleReader.TryRead(puzzle, bytes, refs) ||
            !puzzle.grid[1, 2] || puzzle.grid[2, 1] || puzzle.lamps[2, 1] != refs[7] || puzzle.items.Count != 1 ||
            puzzle.items[0].link != refs[0] || puzzle.items[0].size != 0.5f)
            throw new Exception("Puzzle grid, list or reference mismatch");
        try
        {
            PuzzleReader.TryRead(puzzle, bytes, new List<UnityEngine.Object>());
            throw new Exception("Missing reference was accepted");
        }
        catch (FormatException) { }

        var owner = new GameObject("trail");
        var filter = owner.AddComponent<MeshFilter>();
        Camera camera = new GameObject("camera").AddComponent<Camera>();
        camera.transform.position = Vector3.forward;
        Time.unscaledTime = 1;
        var points = new ArrayList { new Point(0, false), new Point(2, true), new Point(3, false) };
        TrailSample.Rebuild(owner, camera, points, 2, null, new float[] { 1, 3 }, 1, true);
        var mesh = filter.mesh;
        var vertices = mesh.vertices;
        TrailSample.Rebuild(null, camera, points, 2, null, null, 1, false);
        TrailSample.Rebuild(owner, null, points, 2, null, null, 1, false);
        TrailSample.Rebuild(owner, new Camera(), points, 2, null, null, 1, false);
        TrailSample.Rebuild(owner, camera, null, 2, null, null, 1, false);
        TrailSample.Rebuild(new GameObject("no filter"), camera, points, 2, null, null, 1, false);
        filter.mesh = null;
        TrailSample.Rebuild(owner, camera, points, 2, null, null, 1, false);
        filter.mesh = mesh;
        if (mesh.vertices != vertices) throw new Exception("Incomplete trail changed the live mesh");
        if (mesh.vertices.Length != 6 || mesh.vertices[0].y != 1 || mesh.vertices[1].y != -1 ||
            mesh.colors[0].a != 0.5f || mesh.uv[5].x != 2 || mesh.uv[5].y != 1 ||
            string.Join(",", mesh.triangles) != "0,1,2,3,2,1,0,0,0,0,0,0")
            throw new Exception("Trail width, UVs, fade or break mismatch");
        points.Clear();
        TrailSample.Rebuild(owner, camera, points, 2, null, null, 1, false);
        if (mesh.vertices != null) throw new Exception("Expired trail was retained");
    }
}
