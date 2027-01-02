"""Opaque mirror camera policy and repaired playback path."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import UNITY_STUBS_CS, _find_csc
from test_room_repairs import DUMP, RECOVERED, dump

ROOT = Path(__file__).resolve().parents[1]


class VitaMirrors(unittest.TestCase):
    def test_runtime_camera_scope_and_ownership(self):
        csc = _find_csc()
        if not csc or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 and .NET or Mono")
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as folder:
            tmp = Path(folder)
            (tmp / "Unity.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "Check.cs").write_text(r"""
using System;
using Signalis;
using UnityEngine;
namespace Radical {
    public static class Runtime {
        public static string Target() { return Environment.GetCommandLineArgs()[1]; }
    }
}
static class Check {
    static void Require(bool condition, string why) {
        if (!condition) throw new Exception(why);
    }
    static void Main(string[] args) {
        bool vita = args[0] == "vita";
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRRORS", "1");
        foreach (string key in new[] { "MODE", "WIDTH", "DIVISOR" })
            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRROR_" + key, null);
        var surface = new GameObject("MirrorReflection");
        var renderer = surface.AddComponent<Renderer>();
        Require(VitaRuntime.MirrorEnabled(surface, true) == !vita, "no material");
        var mat = new Material(Shader.Find("Custom/Mirror Transparent Test"));
        renderer.sharedMaterial = mat;
        Require(VitaRuntime.MirrorEnabled(surface, true) == !vita, "transparent surface");
        mat.shader = Shader.Find("Custom/Mirror");
        Require(VitaRuntime.MirrorEnabled(surface, false) == vita, "opaque surface");
        Require(VitaRuntime.MirrorDimension(640) == (vita ? 320 : 640), "width");
        Require(VitaRuntime.MirrorDimension(360) == (vita ? 180 : 360), "height");
        Require(VitaRuntime.MirrorRecursion(true) == !vita, "recursive material keyword");
        QualitySettings.pixelLightCount = 2;
        Require(VitaRuntime.MirrorLightLimit(10) == (vita ? 0 : 10), "no additional lights at 60 FPS");
        VitaRuntime.ApplyFpsCap(1);
        Require(VitaRuntime.MirrorLightLimit(10) == (vita ? 2 : 10), "cap pixel lights");
        Require(VitaRuntime.MirrorLightLimit(1) == 1, "preserve lower authored light count");
        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRRORS", "0");
        Require(VitaRuntime.MirrorEnabled(surface, true) == !vita, "A/B switch");

        var main = new GameObject("Main Camera").AddComponent<Camera>();
        var mirror = new GameObject("MirrorCamera").AddComponent<Camera>();
        var target = new RenderTexture();
        mirror.enabled = false;
        Require(VitaRuntime.CanRenderMirror(main, mirror, target) == !vita, "no target");
        mirror.targetTexture = target;
        Require(VitaRuntime.CanRenderMirror(main, mirror, target), "main camera");
        Require(target.IsCreated() == vita, "allocate before rendering");
        mirror.transform.position = new Vector3(3, 4, 5);
        GL.invertCulling = true;
        Vector3 position;
        bool inverted;
        VitaRuntime.CaptureMirrorState(mirror, out position, out inverted);
        mirror.renderOverride = delegate {
            Require(renderer.enabled == !vita, "avoid sampling the active target");
            mirror.transform.position = new Vector3(7, 8, 9);
            GL.invertCulling = false;
            throw new InvalidOperationException();
        };
        try { VitaRuntime.DrawMirror(mirror, renderer); throw new Exception("missed render"); }
        catch (InvalidOperationException) { Require(renderer.enabled, "restore after exception"); }
        finally { VitaRuntime.RestoreMirrorState(mirror, position, inverted); }
        Require(mirror.transform.position.y == (vita ? 4 : 8), "restore reflection plane");
        Require(GL.invertCulling == vita, "restore original winding");
        if (vita) {
            const int actor = 1 << 17, props = 1 << 22;
            // Layer 18 is deliberately excluded by the authored mask.
            int authored = mirror.cullingMask = 1 | actor | props | (1 << 25);
            int expected = authored;
            mirror.renderOverride = delegate {
                Require(mirror.cullingMask == expected, "camera layers");
                Require(renderer.enabled == ((expected & 1) == 0), "surface exclusion");
            };
            VitaRuntime.DrawMirror(mirror, renderer);
            Require(renderer.enabled && mirror.cullingMask == authored, "authored at 30 FPS");
            VitaRuntime.ApplyFpsCap(0);
            expected = actor | props;
            VitaRuntime.DrawMirror(mirror, renderer);
            Require(mirror.cullingMask == authored, "restore layers after 60 FPS draw");
            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRRORS", "1");
            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRROR_MODE", "0");
            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRROR_WIDTH", "240");
            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRROR_DIVISOR", "3");
            Require(VitaRuntime.MirrorEnabled(surface, false), "diagnostic mode");
            Require(VitaRuntime.MirrorDimension(640) == 240 && VitaRuntime.MirrorDimension(360) == 135,
                    "smaller target retains aspect");
            expected = actor;
            VitaRuntime.DrawMirror(mirror, renderer);
            mirror.renderOverride = delegate { throw new InvalidOperationException(); };
            try { VitaRuntime.DrawMirror(mirror, renderer); }
            catch (InvalidOperationException) { Require(mirror.cullingMask == authored, "restore on throw"); }
            Time.frameCount = 10;
            Require(VitaRuntime.CanRenderMirror(main, mirror, target), "first visible");
            Time.frameCount = 11;
            Require(!VitaRuntime.CanRenderMirror(main, mirror, target), "rate limit");
            Time.frameCount = 12;
            Require(VitaRuntime.CanRenderMirror(main, mirror, target), "refresh");
            Require(!VitaRuntime.CanRenderMirror(main, mirror, target), "one draw per visible frame");
            Time.frameCount = 14;
            Require(VitaRuntime.CanRenderMirror(main, mirror, target), "fresh after visibility gap");
            // A same-frame rate limit would also reject every invalid camera below.
            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_MIRROR_DIVISOR", "1");
            Require(VitaRuntime.MirrorEnabled(surface, false), "reset refresh rate");
            Require(VitaRuntime.CanRenderMirror(main, mirror, target), "unguarded same-frame draw");
        }
        Require(VitaRuntime.CanRenderMirror(mirror, mirror, target) == !vita, "recursive render");
        main.name = "UI Camera";
        Require(VitaRuntime.CanRenderMirror(main, mirror, target) == !vita, "UI camera");
        main.name = "Main Camera";
        main.targetTexture = target;
        Require(VitaRuntime.CanRenderMirror(main, mirror, target) == !vita, "target alias");
        main.targetTexture = null;
        mirror.enabled = true;
        Require(VitaRuntime.CanRenderMirror(main, mirror, target) == !vita, "automatic rendering");
        mirror.enabled = false;
        Require(VitaRuntime.CanRenderMirror(main, mirror, target), "valid camera after guards");
        mat.SetTexture("_MainTex", target);
        VitaRuntime.UnbindMirror(mirror, mat, new RenderTexture());
        Require(mirror.targetTexture == target && mat.mainTexture == target, "other owner");
        VitaRuntime.UnbindMirror(mirror, mat, target);
        Require((mirror.targetTexture == null) == vita && (mat.mainTexture == null) == vita,
                "release only Vita-owned bindings");
    }
}
""", encoding="utf-8")
            exe = str(tmp / "Check.exe")
            result = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:" + exe,
                 "Unity.cs", str(ROOT / "recovered/compat/VitaRuntime.cs"), "Check.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            for target in ("win", "vita"):
                cmd = [exe, target]
                result = subprocess.run(cmd if os.name == "nt" else ["mono", *cmd],
                                        cwd=tmp, capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    @unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                         "requires repair output")
    def test_repaired_mirror_lifecycle(self):
        def method(name):
            return dump("Assembly-CSharp", name + "(")

        for method_name in ("FogMirrorManager::setMirrors", "MirrorCameraScript::Start"):
            self.assertIn("VitaRuntime::MirrorEnabled(", method(method_name))
        create = method("MirrorCameraScript::CreateRenderTexture")
        self.assertEqual(create.count("VitaRuntime::MirrorDimension("), 2)
        self.assertIn('ldstr "_MainTex"', create)
        self.assertIn("MirrorCameraScript::CreateRenderTexture(", method("MirrorCameraScript::LateUpdate"))
        callback = method("MirrorReflectionScript::OnWillRenderObject")
        self.assertNotIn("VitaRuntime::IsVita(", callback)
        self.assertIn("MirrorCameraScript::RenderMirror(", callback)
        render = method("MirrorCameraScript::RenderMirror")
        self.assertLess(render.index("VitaRuntime::CanRenderMirror("), render.index("VitaRuntime::DrawMirror("))
        self.assertEqual(render.count("VitaRuntime::DrawMirror("), 2)
        self.assertLess(render.index("VitaRuntime::MirrorRecursion("), render.index('ldstr "MIRROR_RECURSION"'))
        self.assertIn("MirrorScript::ReflectLayers", render)
        self.assertIn("Camera::CalculateObliqueMatrix(", render)
        self.assertLess(render.index("VitaRuntime::MirrorLightLimit("), render.index("QualitySettings::set_pixelLightCount("))
        self.assertLess(render.index("VitaRuntime::CaptureMirrorState("), render.index("Transform::set_position("))
        self.assertLess(render.rindex("VitaRuntime::DrawMirror("), render.index("VitaRuntime::RestoreMirrorState("))
        self.assertLess(render.index("VitaRuntime::RestoreMirrorState("), render.index("endfinally"))
        release = method("MirrorCameraScript::OnDisable")
        self.assertLess(release.index("VitaRuntime::UnbindMirror("), release.index("Object::DestroyImmediate("))
