"""Structural IL and behavioral checks for Rewind sweep repairs."""

import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import WORK, _find_cecil, _find_csc
from test_room_repairs import DUMP, RECOVERED, dump


ROOT = Path(__file__).resolve().parents[1]
HAVE_IL = (
    DUMP.is_file()
    and (RECOVERED / "il/Assembly-CSharp.dll").is_file()
    and (RECOVERED / "il/Assembly-CSharp-firstpass.dll").is_file()
)


def normalize(body):
    code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
    return re.sub(r"(?<=\d),(?=\d)", ".", code)


class RewindSweepPackWiringTests(unittest.TestCase):
    def test_game_pack_wires_sweep_passes_before_audit(self):
        pack = json.loads((ROOT / "recovered/game-pack.json").read_text(encoding="utf-8"))
        by_name = {a["name"]: a.get("passes", []) for a in pack["assemblies"]}

        ac = by_name["Assembly-CSharp"]
        self.assertIn("SaveDialogueFixes", ac)
        self.assertIn("SceneEffectsFixes", ac)
        self.assertLess(ac.index("SaveDialogueFixes"), ac.index("GameplayAudit"))
        self.assertLess(ac.index("SceneEffectsFixes"), ac.index("GameplayAudit"))

        fp = by_name["Assembly-CSharp-firstpass"]
        self.assertIn("SceneEffectsFixes", fp)
        self.assertIn("TmpTextFixes", fp)
        self.assertLess(fp.index("SceneEffectsFixes"), fp.index("GameplayAudit"))
        self.assertLess(fp.index("TmpTextFixes"), fp.index("GameplayAudit"))

    def test_gameplay_audit_protects_newly_repaired_types_and_methods(self):
        csc = _find_csc()
        cecil = _find_cecil() or WORK / "recovered/bin/RecoveredRepairs/Mono.Cecil.dll"
        if not csc or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime and Mono.Cecil")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            (tmp / "AuditSweepFixture.cs").write_text(AUDIT_FIXTURE, encoding="utf-8")
            build = [
                str(csc), "-nologo", "-langversion:5", "-r:Mono.Cecil.dll",
                "-out:AuditSweepFixture.exe",
                str(ROOT / "recovered/passes/GameplayAudit.cs"),
                "AuditSweepFixture.cs",
            ]
            run = [str(tmp / "AuditSweepFixture.exe")]
            if os.name != "nt":
                run.insert(0, "mono")
            for cmd in (build, run):
                result = subprocess.run(cmd, cwd=tmp, capture_output=True, text=True, timeout=45)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


@unittest.skipUnless(HAVE_IL, "requires port.py build repair")
class RewindSweepILRepairs(unittest.TestCase):
    def clean_il(self, method, assembly="Assembly-CSharp"):
        body = dump(assembly, method)
        self.assertIn("== " + method, body)
        self.assertNotIn("__Rewind::", body)
        return normalize(body)

    def test_sprogress_save_load_delete_skip_dead_il2cpp_helpers(self):
        delete_il = self.clean_il("SProgress::DeleteSlot(")
        self.assertIn("callvirt System.Void PlatformManagement.ISaveSystemWorker::FileDelete(System.String)", delete_il)
        self.assertNotIn("__undefined()", delete_il)

        load_il = self.clean_il("SProgress::LoadSavedDataFile(")
        self.assertIn("callvirt System.String PlatformManagement.ISaveSystemWorker::FileReadText(System.String)", load_il)
        self.assertIn("Steganography::ReadFromDisk(", load_il)

        save_il = self.clean_il("SProgress::SaveSlotToFile(")
        self.assertIn("Steganography::Encode(", save_il)
        self.assertIn("Steganography::WriteToDisk(", save_il)
        self.assertIn("Debugs::Log(", save_il)

    def test_black_sleek_gui_subs_multiply_rich_text_uses_typed_match(self):
        code = self.clean_il("BlackSleekGuiSubs::multiplyRichText(")
        self.assertIn("castclass System.Text.RegularExpressions.Match", code)
        self.assertEqual(code.count("Match::get_Groups()"), 3)
        self.assertEqual(code.count("Capture::get_Index()"), 2)

    def test_dialoguer_itween_retrieve_args_and_conflict_check(self):
        args_il = self.clean_il("DialogueriTween::RetrieveArgs()")
        self.assertIn("DialogueriTween::GetEasingFunction()", args_il)
        self.assertNotIn("0x180250F0C", args_il)

        conflict_raw = dump("Assembly-CSharp", "DialogueriTween::ConflictCheck()")
        self.assertNotIn("__Rewind::", conflict_raw)
        self.assertIn("handler Finally", conflict_raw)
        self.assertIn("System.IDisposable::Dispose()", conflict_raw)
        self.assertIn("DialogueriTween::Dispose()", conflict_raw)

    def test_fog_volume_and_rewired_player_prefs_catch_guards_removed(self):
        for method in (
            "FogVolume::CreateMaterial()",
            "Rewired.Data.UserDataStore_PlayerPrefs::LoadControllerAssignmentsNow()",
            "Rewired.Data.UserDataStore_PlayerPrefs::LoadKeyboardAndMouseAssignmentsNow(",
            "Rewired.Data.UserDataStore_PlayerPrefs::LoadControllerAssignmentData()",
            "Rewired.Data.UserDataStore_PlayerPrefs::SaveControllerAssignments()",
        ):
            with self.subTest(method=method):
                code = self.clean_il(method)
                self.assertNotIn("0x180250F0C", code)

    def test_post_vhs_build_curves_uses_2d_array_and_writes_texture(self):
        code = self.clean_il("postVHSPro::buildCurves()")
        self.assertIn("System.Single[,]::Set(System.Int32,System.Int32,System.Single)", code)
        self.assertIn("System.Single[,]::Get(System.Int32,System.Int32)", code)
        self.assertEqual(code.count("AnimationCurve::Evaluate(System.Single)"), 3)
        self.assertEqual(code.count("System.Math::Abs(System.Single)"), 3)
        self.assertIn("Texture2D::SetPixel(System.Int32,System.Int32,UnityEngine.Color)", code)
        self.assertIn("Texture2D::Apply()", code)

    def test_post_processing_components_restored(self):
        for method in (
            "UnityEngine.PostProcessing.DepthOfFieldComponent::Prepare(",
            "UnityEngine.PostProcessing.DepthOfFieldComponent::CalculateFocalLength()",
        ):
            with self.subTest(method=method):
                code = self.clean_il(method)
                self.assertIn("Camera::get_fieldOfView()", code)
                self.assertEqual(code.count("UnityEngine.Mathf::Tan(System.Single)"), 1)

        ea_prep = self.clean_il("UnityEngine.PostProcessing.EyeAdaptationComponent::Prepare(")
        self.assertEqual(ea_prep.count("UnityEngine.Mathf::Floor(System.Single)"), 2)
        self.assertEqual(ea_prep.count("UnityEngine.Mathf::Exp(System.Single)"), 2)

        ea_res = self.clean_il("UnityEngine.PostProcessing.EyeAdaptationComponent::GetHistogramScaleOffsetRes()")
        self.assertEqual(ea_res.count("UnityEngine.Mathf::Floor(System.Single)"), 2)

        mb = self.clean_il("UnityEngine.PostProcessing.MotionBlurComponent/FrameBlendingFilter/Frame::CalculateWeight(")
        self.assertEqual(mb.count("UnityEngine.Mathf::Exp(System.Single)"), 1)

        taa = self.clean_il("UnityEngine.PostProcessing.TaaComponent::GetPerspectiveProjectionMatrix(")
        self.assertEqual(taa.count("UnityEngine.Mathf::Tan(System.Single)"), 1)
        m = re.search(r"UnityEngine.Mathf::Tan\(System.Single\) stloc (V\d+)", taa)
        self.assertIsNotNone(m)
        self.assertEqual(taa.count("ldloc " + m.group(1)), 4)

        ssr = self.clean_il("UnityEngine.PostProcessing.ScreenSpaceReflectionComponent::PopulateCommandBuffer(")
        self.assertEqual(ssr.count("UnityEngine.Mathf::Tan(System.Single)"), 1)
        self.assertIn("ScreenSpaceReflectionModel/ScreenEdgeMask::intensity", ssr)

        lut = self.clean_il("UnityEngine.PostProcessing.UserLutComponent::OnGUI()")
        self.assertIn("PostProcessingContext::get_viewport()", lut)
        self.assertIn("UnityEngine.Screen::get_width()", lut)
        self.assertIn("UnityEngine.GUI::DrawTexture(", lut)
        self.assertNotIn("Keyframe", lut)

    def test_final_ik_look_at_and_interp_restored(self):
        init_il = self.clean_il("RootMotion.FinalIK.IKSolverLookAt::OnInitiate()", "Assembly-CSharp-firstpass")
        self.assertIn("Transform::get_position()", init_il)
        self.assertIn("Transform::get_forward()", init_il)
        self.assertIn("stfld UnityEngine.Vector3 RootMotion.FinalIK.IKSolver::IKPosition", init_il)

        fwd_il = self.clean_il("RootMotion.FinalIK.IKSolverLookAt::GetForwards(", "Assembly-CSharp-firstpass")
        self.assertIn("ldloc.2 stloc V9", fwd_il)
        self.assertRegex(fwd_il, r"ldloc V9 ldc\.r4 1\.570796\d* mul call System\.Single UnityEngine\.Mathf::Sin\(System\.Single\) stloc V9")

        float_il = self.clean_il("RootMotion.Interp::Float(", "Assembly-CSharp-firstpass")
        self.assertEqual(float_il.count("UnityEngine.Mathf::Cos(System.Single)"), 2)
        self.assertEqual(float_il.count("UnityEngine.Mathf::Sin(System.Single)"), 1)

        for name, fn in (
            ("InSine", "Cos"),
            ("OutSine", "Sin"),
            ("InOutSine", "Cos"),
            ("InElastic", "Sin"),
            ("OutElastic", "Sin"),
        ):
            with self.subTest(method=name):
                code = self.clean_il(f"RootMotion.Interp::{name}(", "Assembly-CSharp-firstpass")
                self.assertEqual(code.count(f"UnityEngine.Mathf::{fn}(System.Single)"), 1)

    def test_color_suite_kino_fog_decals_and_water_restored(self):
        for name in ("UpdateLUT", "EncodeRGBM"):
            with self.subTest(method=name):
                code = self.clean_il(f"ColorSuite::{name}(", "Assembly-CSharp-firstpass")
                self.assertIn("UnityEngine.Mathf::Ceil(System.Single)", code)

        fog = self.clean_il("Kino.Fog::OnRenderImage(", "Assembly-CSharp-firstpass")
        self.assertEqual(fog.count("UnityEngine.Mathf::Tan(System.Single)"), 1)
        m = re.search(r"UnityEngine.Mathf::Tan\(System.Single\) stloc (V\d+)", fog)
        self.assertIsNotNone(m)
        self.assertEqual(fog.count("ldloc " + m.group(1)), 6)

        proj = self.clean_il("LlockhamIndustries.Decals.Projection::Apply(", "Assembly-CSharp-firstpass")
        self.assertEqual(proj.count("UnityEngine.Mathf::Cos(System.Single)"), 1)
        self.assertIn("initobj UnityEngine.Vector4", proj)
        self.assertNotIn("Rect::get_zero() stloc V18", proj)
        self.assertNotIn("1056964608", proj)
        self.assertNotIn("1065353216", proj)

        water = dump("Assembly-CSharp-firstpass", "StylizedWater.StylizedWater::DisableShadowRendering()")
        self.assertNotIn("__Rewind::", water)
        self.assertIn("handler Catch", water)
        self.assertIn("rethrow", water)

    def test_tmp_text_all_six_methods_restored(self):
        pref = self.clean_il("TMPro.TMP_Text::CalculatePreferredValues(", "Assembly-CSharp-firstpass")
        self.assertEqual(pref.count("initobj TMPro.WordWrapState"), 4)
        self.assertIn("ldfld TMPro.TMP_TextElement TMPro.TMP_Text::m_cached_TextElement", pref)
        self.assertIn("UnityEngine.Mathf::Ceil(System.Single)", pref)

        tag_raw = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::ValidateHtmlTag(")
        self.assertIn("== TMPro.TMP_Text::ValidateHtmlTag(", tag_raw)
        self.assertNotIn("__Rewind::", tag_raw)
        tag_locals = dict(re.findall(r"local (V\d+): (\S+)", tag_raw))
        tag = normalize(tag_raw)
        self.assertEqual(tag.count("ldelem.any TMPro.MaterialReference"), 4)
        self.assertIn("stfld System.Single TMPro.TMP_CharacterInfo::xAdvance", tag)
        self.assertEqual(tag.count("ldfld System.Single[] TMPro.TMP_Text::m_attributeParameterValues"), 3)
        self.assertIn("stfld System.Int32 TMPro.TMP_LinkInfo::linkTextLength", tag)
        self.assertIn("TMPro.TMP_LinkInfo::SetLinkID(", tag)
        close_link = re.search(
            r"ldloc (V\d+) ldloc (V\d+) ldfld System\.Int32 TMPro\.TMP_TextInfo::linkCount "
            r"ldelema TMPro\.TMP_LinkInfo dup ldfld System\.Int32 TMPro\.TMP_LinkInfo::linkTextfirstCharacterIndex "
            r"ldloc (V\d+) sub neg stfld System\.Int32 TMPro\.TMP_LinkInfo::linkTextLength",
            tag,
        )
        self.assertIsNotNone(close_link, "closing </link> ldelema pattern not found")
        self.assertEqual(tag_locals.get(close_link.group(1)), "TMPro.TMP_LinkInfo[]")
        self.assertEqual(tag_locals.get(close_link.group(2)), "TMPro.TMP_TextInfo")
        self.assertEqual(tag_locals.get(close_link.group(3)), "System.Int32")
        self.assertNotIn("Color32::rgba", tag)

        for sig in ("TMPro.TMP_Text::GetTextBounds()", "TMPro.TMP_Text::GetTextBounds(Boolean)"):
            with self.subTest(method=sig):
                code = self.clean_il(sig, "Assembly-CSharp-firstpass")
                self.assertNotIn("Hash128", code)
                self.assertIn("UnityEngine.Mathf::Min(System.Single,System.Single)", code)
                self.assertIn("UnityEngine.Mathf::Max(System.Single,System.Single)", code)
                self.assertIn("newobj System.Void UnityEngine.Bounds::.ctor(", code)

        sprite = self.clean_il("TMPro.TMP_Text::SaveSpriteVertexInfo(", "Assembly-CSharp-firstpass")
        self.assertNotIn("aspectRatio", sprite)
        self.assertNotIn("ldc.i4.m1", sprite)
        self.assertNotIn("Color32::rgba", sprite)
        self.assertRegex(
            sprite,
            r"ldloca(?:\.s)? V0 ldfld System\.Byte UnityEngine\.Color32::r "
            r"ldloca(?:\.s)? V0 ldfld System\.Byte UnityEngine\.Color32::g ldc\.i4\.8 shl or "
            r"ldloca(?:\.s)? V0 ldfld System\.Byte UnityEngine\.Color32::b ldc\.i4\.s 16 shl or "
            r"ldloca(?:\.s)? V0 ldfld System\.Byte UnityEngine\.Color32::a ldc\.i4\.s 24 shl or",
        )
        self.assertRegex(
            sprite,
            r"ldarg\.0 ldfld TMPro\.TMP_TextInfo TMPro\.TMP_Text::m_textInfo "
            r"ldfld TMPro\.TMP_CharacterInfo\[\] TMPro\.TMP_TextInfo::characterInfo "
            r"ldarg\.0 ldfld System\.Int32 TMPro\.TMP_Text::m_characterCount "
            r"ldelema TMPro\.TMP_CharacterInfo ldflda TMPro\.TMP_Vertex TMPro\.TMP_CharacterInfo::vertex_BR "
            r"ldloc V15 conv\.u1 .*newobj System\.Void UnityEngine\.Color32::\.ctor\(System\.Byte,System\.Byte,System\.Byte,System\.Byte\) "
            r"stfld UnityEngine\.Color32 TMPro\.TMP_Vertex::color",
        )

        hl = self.clean_il("TMPro.TMP_Text::DrawTextHighlight(", "Assembly-CSharp-firstpass")
        self.assertNotIn("Color32::rgba", hl)
        self.assertRegex(
            hl,
            r"ldarga(?:\.s)? highlightColor ldfld System\.Byte UnityEngine\.Color32::r "
            r"ldarga(?:\.s)? highlightColor ldfld System\.Byte UnityEngine\.Color32::g ldc\.i4\.8 shl or "
            r"ldarga(?:\.s)? highlightColor ldfld System\.Byte UnityEngine\.Color32::b ldc\.i4\.s 16 shl or "
            r"ldarga(?:\.s)? highlightColor ldfld System\.Byte UnityEngine\.Color32::a ldc\.i4\.s 24 shl or",
        )

    def test_repaired_assemblies_execute_key_methods_behaviorally(self):
        csc = _find_csc()
        if not csc or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and runtime")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "UnityEngine.CoreModule.cs").write_text(RUNTIME_UNITY_STUBS, encoding="utf-8")
            (tmp / "BehaviorHarness.cs").write_text(BEHAVIOR_HARNESS, encoding="utf-8")
            shutil.copy2(RECOVERED / "il/Assembly-CSharp.dll", tmp / "Assembly-CSharp.dll")
            shutil.copy2(RECOVERED / "il/Assembly-CSharp-firstpass.dll", tmp / "Assembly-CSharp-firstpass.dll")

            build_stub = [
                str(csc), "-nologo", "-langversion:5", "-target:library",
                "-out:UnityEngine.CoreModule.dll", "UnityEngine.CoreModule.cs",
            ]
            build_exe = [
                str(csc), "-nologo", "-langversion:5",
                "-r:UnityEngine.CoreModule.dll",
                "-out:BehaviorHarness.exe", "BehaviorHarness.cs",
            ]
            run_exe = [str(tmp / "BehaviorHarness.exe")]
            if os.name != "nt":
                run_exe.insert(0, "mono")
            for cmd in (build_stub, build_exe, run_exe):
                result = subprocess.run(cmd, cwd=tmp, capture_output=True, text=True, timeout=45)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn("BEHAVIOR_OK", result.stdout)


AUDIT_FIXTURE = r"""
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

static class __Rewind {
    public static void Effect(string error) {}
    public static T Opaque<T>(string expr) { return default(T); }
}

class SProgress { public void DeleteSlot(int slot) { __Rewind.Effect("__undefined()"); } }
class BlackSleekGuiSubs { public string multiplyRichText(string s) { return __Rewind.Opaque<string>("__load4(x)"); } }
class postVHSPro { public void buildCurves() { __Rewind.Effect("__native_0x1800DD6C0()"); } }
class FogVolume { public void CreateMaterial() { __Rewind.Effect("__native_0x180250F0C()"); } }
class DialogueriTween {
    public void RetrieveArgs() { __Rewind.Effect("__native_0x180250F0C()"); }
    public void ConflictCheck() { __Rewind.Effect("__store4(x)"); }
    public void GenerateColorTargets() { __Rewind.Effect("__native_0x1()"); }
}
namespace Rewired.Data {
    class UserDataStore_PlayerPrefs {
        public bool SaveControllerAssignments() { __Rewind.Effect("__native_0x180250F0C()"); return false; }
    }
}
namespace TMPro {
    class TMP_Text {
        public void ValidateHtmlTag() { __Rewind.Effect("__store4(x)"); }
        public void DrawTextHighlight() { __Rewind.Opaque<int>("__struct_bits(c)"); }
    }
}
namespace UnityEngine.PostProcessing {
    class DepthOfFieldComponent { public void Prepare() { __Rewind.Effect("__native_0x180257B20()"); } }
    class EyeAdaptationComponent { public void GetHistogramScaleOffsetRes() { __Rewind.Effect("__native_0x180257770()"); } }
    class MotionBlurComponent { public class Frame { public float CalculateWeight() { return __Rewind.Opaque<float>("__native_0x180254EB0()"); } } }
    class TaaComponent { public void GetPerspectiveProjectionMatrix() { __Rewind.Effect("__native_0x180257B20()"); } }
    class ScreenSpaceReflectionComponent { public void PopulateCommandBuffer() { __Rewind.Effect("__native_0x180257B20()"); } }
    class UserLutComponent { public void OnGUI() { __Rewind.Effect("__load8(x)"); } }
}
namespace RootMotion {
    class Interp { public static float InSine(float t, float b, float c) { __Rewind.Effect("__native_0x180257270()"); return 0f; } }
    namespace FinalIK {
        class IKSolverLookAt { public void GetForwards() { __Rewind.Effect("__native_0x180256030()"); } }
    }
}
class ColorSuite { public void UpdateLUT() { __Rewind.Effect("__native_0x180254E18()"); } }
namespace Kino { class Fog { public void OnRenderImage() { __Rewind.Effect("__native_0x180257B20()"); } } }
namespace LlockhamIndustries.Decals { class Projection { public void Apply() { __Rewind.Effect("__native_0x180257270()"); } } }
namespace StylizedWater { class StylizedWater { public void DisableShadowRendering() { __Rewind.Effect("__native_0x180250F0C()"); } } }

class AuditSweepFixture {
    static void Main() {
        var module = ModuleDefinition.ReadModule(typeof(AuditSweepFixture).Assembly.Location);
        var log = new List<string>();
        var errors = new List<string>();
        GameplayBefore.Run(module, log, errors);
        GameplayAudit.Run(module, log, errors);

        string[] expectedProtected = new[] {
            "SProgress::DeleteSlot(",
            "BlackSleekGuiSubs::multiplyRichText(",
            "postVHSPro::buildCurves(",
            "FogVolume::CreateMaterial(",
            "DialogueriTween::RetrieveArgs(",
            "DialogueriTween::ConflictCheck(",
            "UserDataStore_PlayerPrefs::SaveControllerAssignments(",
            "TMPro.TMP_Text::ValidateHtmlTag(",
            "TMPro.TMP_Text::DrawTextHighlight(",
            "DepthOfFieldComponent::Prepare(",
            "EyeAdaptationComponent::GetHistogramScaleOffsetRes(",
            "MotionBlurComponent/Frame::CalculateWeight(",
            "TaaComponent::GetPerspectiveProjectionMatrix(",
            "ScreenSpaceReflectionComponent::PopulateCommandBuffer(",
            "UserLutComponent::OnGUI(",
            "RootMotion.Interp::InSine(",
            "IKSolverLookAt::GetForwards(",
            "ColorSuite::UpdateLUT(",
            "Kino.Fog::OnRenderImage(",
            "Projection::Apply(",
            "StylizedWater::DisableShadowRendering(",
        };
        foreach (string sig in expectedProtected)
            if (!errors.Any(e => e.Contains(sig)))
                throw new Exception("Missing GameplayAudit error for protected method: " + sig);
        if (errors.Any(e => e.Contains("GenerateColorTargets")))
            throw new Exception("Unprotected method should not error: GenerateColorTargets");
        if (!log.Any(l => l.Contains("GenerateColorTargets")))
            throw new Exception("Unprotected method should still be logged: GenerateColorTargets");
    }
}
"""


RUNTIME_UNITY_STUBS = r"""
using System;

namespace UnityEngine {
    public class Object {
        public static bool operator ==(Object a, Object b) { return object.ReferenceEquals(a, b); }
        public static bool operator !=(Object a, Object b) { return !object.ReferenceEquals(a, b); }
        public override bool Equals(object o) { return object.ReferenceEquals(this, o); }
        public override int GetHashCode() { return base.GetHashCode(); }
    }
    public class Component : Object {}
    public class Behaviour : Component {}
    public class MonoBehaviour : Behaviour {}
    public enum TextureFormat { RGBA32 = 4 }
    public struct Vector2 { public float x, y; public Vector2(float x, float y) { this.x = x; this.y = y; } }
    public struct Vector3 {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }
    public struct Vector4 {
        public float x, y, z, w;
        public float this[int i] {
            get { return i == 0 ? x : i == 1 ? y : i == 2 ? z : w; }
            set { if (i == 0) x = value; else if (i == 1) y = value; else if (i == 2) z = value; else w = value; }
        }
    }
    public struct Color {
        public float r, g, b, a;
        public Color(float r, float g, float b) { this.r = r; this.g = g; this.b = b; this.a = 1f; }
        public Color(float r, float g, float b, float a) { this.r = r; this.g = g; this.b = b; this.a = a; }
    }
    public struct Color32 { public byte r, g, b, a; public int rgba; }
    public struct Bounds {
        public Vector3 center, size;
        public Bounds(Vector3 c, Vector3 s) { center = c; size = s; }
    }
    public class AnimationCurve {
        public Func<float, float> Fn;
        public float Evaluate(float t) { return Fn != null ? Fn(t) : t; }
    }
    public class Texture : Object { public virtual int width { get; set; } public virtual int height { get; set; } }
    public class Texture2D : Texture {
        public Color[] Pixels;
        public bool Applied;
        public Texture2D(int w, int h, TextureFormat fmt, bool mip) { width = w; height = h; Pixels = new Color[w]; }
        public void SetPixel(int x, int y, Color c) { if (x >= 0 && x < Pixels.Length) Pixels[x] = c; }
        public void Apply() { Applied = true; }
    }
    public static class Mathf {
        public static float Sin(float f) { return (float)Math.Sin(f); }
        public static float Cos(float f) { return (float)Math.Cos(f); }
        public static float Tan(float f) { return (float)Math.Tan(f); }
        public static float Exp(float f) { return (float)Math.Exp(f); }
        public static float Pow(float f, float p) { return (float)Math.Pow(f, p); }
        public static float Floor(float f) { return (float)Math.Floor(f); }
        public static float Ceil(float f) { return (float)Math.Ceiling(f); }
        public static float Max(float a, float b) { return a > b ? a : b; }
        public static float Min(float a, float b) { return a < b ? a : b; }
        public static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
    }
    public class HideInInspector : Attribute {}
    public class SerializeField : Attribute {}
    public class HeaderAttribute : Attribute { public HeaderAttribute(string h) {} }
    public class RangeAttribute : Attribute { public RangeAttribute(float a, float b) {} }
    public class TooltipAttribute : Attribute { public TooltipAttribute(string t) {} }
    public class ContextMenu : Attribute { public ContextMenu(string s) {} }
    public class AddComponentMenu : Attribute { public AddComponentMenu(string s) {} }
    public class RequireComponent : Attribute { public RequireComponent(Type t) {} public RequireComponent(Type a, Type b) {} }
    public class ExecuteInEditMode : Attribute {}
    public class DisallowMultipleComponent : Attribute {}
    public class HelpURLAttribute : Attribute { public HelpURLAttribute(string s) {} }
}
"""


BEHAVIOR_HARNESS = r"""
using System;
using System.Reflection;
using System.Runtime.Serialization;
using UnityEngine;

class BehaviorHarness {
    static void Assert(bool cond, string msg) {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }
    static void AssertNear(float actual, float expected, float eps, string msg) {
        if (float.IsNaN(actual) || float.IsNaN(expected) || Math.Abs(actual - expected) > eps)
            throw new Exception(msg + ": expected " + expected + " got " + actual);
    }

    static void Main() {
        var fp = Assembly.LoadFrom("Assembly-CSharp-firstpass.dll");
        var ac = Assembly.LoadFrom("Assembly-CSharp.dll");
        const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // 1. RootMotion.Interp trig & elastic functions (real repaired IL executed on CLR)
        Type interp = fp.GetType("RootMotion.Interp");
        Assert(interp != null, "RootMotion.Interp loaded");
        float inSine = (float)interp.GetMethod("InSine", AnyStatic).Invoke(null, new object[] { 0.5f, 0f, 1f });
        float outSine = (float)interp.GetMethod("OutSine", AnyStatic).Invoke(null, new object[] { 0.5f, 0f, 1f });
        float inOutSine = (float)interp.GetMethod("InOutSine", AnyStatic).Invoke(null, new object[] { 0.5f, 0f, 1f });
        float inElastic = (float)interp.GetMethod("InElastic", AnyStatic).Invoke(null, new object[] { 0.5f, 0f, 1f });
        float outElastic = (float)interp.GetMethod("OutElastic", AnyStatic).Invoke(null, new object[] { 0.5f, 0f, 1f });
        AssertNear(inSine, 1f - (float)Math.Cos(0.5 * Math.PI * 0.5), 1e-4f, "InSine(0.5)");
        AssertNear(outSine, (float)Math.Sin(0.5 * Math.PI * 0.5), 1e-4f, "OutSine(0.5)");
        AssertNear(inOutSine, 0.5f, 1e-4f, "InOutSine(0.5)");
        Assert(Math.Abs(inElastic) > 1e-3f && Math.Abs(outElastic) > 0.5f, "Elastic curves non-degenerate");

        Type modeEnum = fp.GetType("RootMotion.InterpolationMode");
        MethodInfo interpFloat = interp.GetMethod("Float", AnyStatic);
        float fInOutSine = (float)interpFloat.Invoke(null, new object[] { 0.25f, Enum.Parse(modeEnum, "InOutSine") });
        float fInSine = (float)interpFloat.Invoke(null, new object[] { 0.5f, Enum.Parse(modeEnum, "InSine") });
        float fOutSine = (float)interpFloat.Invoke(null, new object[] { 0.5f, Enum.Parse(modeEnum, "OutSine") });
        AssertNear(fInOutSine, -0.5f * ((float)Math.Cos(0.25 * Math.PI) - 1f), 1e-4f, "Interp.Float(InOutSine)");
        AssertNear(fInSine, inSine, 1e-4f, "Interp.Float(InSine)");
        AssertNear(fOutSine, outSine, 1e-4f, "Interp.Float(OutSine)");

        // 2. ColorSuite.EncodeRGBM (real repaired IL executed on CLR)
        Type colorSuite = fp.GetType("ColorSuite");
        Color rgbm = (Color)colorSuite.GetMethod("EncodeRGBM", AnyStatic).Invoke(null, new object[] { 0.5f, 0.25f, 0.1f });
        float expectedA = (float)Math.Ceiling(0.5f * 255f) / 255f;
        AssertNear(rgbm.a, expectedA, 1e-4f, "EncodeRGBM alpha");
        AssertNear(rgbm.r, 0.5f / expectedA, 1e-4f, "EncodeRGBM r");
        AssertNear(rgbm.g, 0.25f / expectedA, 1e-4f, "EncodeRGBM g");
        AssertNear(rgbm.b, 0.1f / expectedA, 1e-4f, "EncodeRGBM b");

        // 3. BlackSleekGuiSubs.multiplyRichText (real repaired IL executed on CLR)
        Type subsType = ac.GetType("BlackSleekGuiSubs");
        object subs = FormatterServices.GetUninitializedObject(subsType);
        MethodInfo mult = subsType.GetMethod("multiplyRichText", AnyInst);
        string tagged = (string)mult.Invoke(subs, new object[] { "<color=#fff>AB C</color>" });
        Assert(tagged == "<color=#fff>A</color><color=#fff>B </color><color=#fff>C</color>",
               "multiplyRichText output mismatch: " + tagged);
        string plain = (string)mult.Invoke(subs, new object[] { "hello" });
        Assert(plain == "hello", "multiplyRichText plain mismatch: " + plain);

        // 4. postVHSPro.buildCurves (real repaired IL executed on CLR)
        Type vhsType = ac.GetType("postVHSPro");
        object vhs = FormatterServices.GetUninitializedObject(vhsType);
        vhsType.GetField("max_curve_length", AnyInst).SetValue(vhs, 50);
        vhsType.GetField("bleedLength", AnyInst).SetValue(vhs, 6);
        vhsType.GetField("curvesData", AnyInst).SetValue(vhs, new float[50, 3]);
        vhsType.GetField("bleedCurveY", AnyInst).SetValue(vhs, new AnimationCurve { Fn = t => t - 0.25f });
        vhsType.GetField("bleedCurveI", AnyInst).SetValue(vhs, new AnimationCurve { Fn = t => 0.5f * t });
        vhsType.GetField("bleedCurveQ", AnyInst).SetValue(vhs, new AnimationCurve { Fn = t => 0.1f });
        vhsType.GetField("bleedCurveIQSyncOn", AnyInst).SetValue(vhs, true);
        vhsType.GetMethod("buildCurves", AnyInst).Invoke(vhs, null);

        var tex = (Texture2D)vhsType.GetField("texCurves", AnyInst).GetValue(vhs);
        var offsets = (Vector4)vhsType.GetField("curvesOffest", AnyInst).GetValue(vhs);
        var data = (float[,])vhsType.GetField("curvesData", AnyInst).GetValue(vhs);
        Assert(tex != null && tex.Applied, "postVHSPro created and applied texCurves");
        AssertNear(offsets[0], 0.25f, 1e-4f, "postVHSPro Y min offset shifted by abs");
        AssertNear(data[0, 0], 0f, 1e-4f, "postVHSPro shifted curvesData[0,0]");
        AssertNear(data[3, 2], data[3, 1], 1e-4f, "postVHSPro IQ sync copied I to Q");
        Assert(tex.Pixels[1].r > 0.1f && tex.Pixels[1].g > 0.1f && tex.Pixels[1].b > 0.1f,
               "postVHSPro wrote non-zero texCurves pixel");
        AssertNear(tex.Pixels[1].r, data[3, 0], 1e-4f, "postVHSPro wrote texCurves pixel r");
        AssertNear(tex.Pixels[1].g, data[3, 1], 1e-4f, "postVHSPro wrote texCurves pixel g");
        AssertNear(tex.Pixels[1].b, data[3, 2], 1e-4f, "postVHSPro wrote texCurves pixel b");

        Console.WriteLine("BEHAVIOR_OK");
    }
}
"""
