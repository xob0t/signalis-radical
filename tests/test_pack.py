"""Basic validation tests for the SIGNALIS Radical game pack and locator."""

import os
import shutil
import struct
import tempfile
import subprocess
import sys
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
import locate  # noqa: E402

SKINNED_STAGES = {"toon-fwd.vert.cg", "standard-fwd.vert.cg", "forward-lit.vert.cg",
                  "forward-add.vert.cg", "skinned-unlit.vert.cg"}
INSTANCED_STAGES = SKINNED_STAGES | {"pos-only.vert.cg", "amplify-mask.vert.cg", "unlit-tex-vcolor.vert.cg"}
TEXT_STAGES = {"tmp-bitmap.vert.cg", "tmp-sdf.vert.cg"} | {
    f"tmp-bitmap-shadow{i}.vert.cg" for i in range(1, 5)
}


class PackTests(unittest.TestCase):
    def test_skinned_renderer_passes(self):
        cg = ROOT / "recovered/cg"
        programs = {(r[1], int(r[2])): r[4] for line in (cg / "cg-programs.txt").read_text().splitlines()
                    if (r := line.split("\t"))[0] == "program"}
        # Every pass of a skinned renderer needs the palette, even the zero-output backface add.
        for shader, count in (
            ("Standard", 2), ("Toon/Cutoff", 2), ("Toon/Cutoff with Emission", 2),
            ("Toon/Cutoff with Emission Backface", 4), ("EnemyShader_Ampli", 2),
            ("GradualBurn", 2), ("GradualBurnIsa", 2), ("Unlit/Color", 1),
            ("Unlit/Texture", 1), ("Unlit/Transparent", 1), ("Unlit/Transparent Modded", 1),
        ):
            for index in range(count):
                self.assertIn(programs[shader, index], SKINNED_STAGES, (shader, index))

        helpers = set()
        positions = set()
        for name in SKINNED_STAGES:
            source = (cg / name).read_text()
            self.assertIn("uniform float4 u_SkinBonesScaled[177] : BUFFER[0]", source)
            self.assertIn("float4 indices : BLENDINDICES", source)
            self.assertIn("float4 weights : BLENDWEIGHT", source)
            self.assertIn("wsum > 1e-6 ? weights / wsum : float4(1, 0, 0, 0)", source)
            main = source.split("void main(", 1)[1]
            self.assertLess(main.index("deform(position,"), main.index("unity_ObjectToWorld[0]"), name)
            deform = source.split("void deform(", 1)[1].split("\n}", 1)[0]
            # Base, additive and mask passes must compute identical depths.
            positions.add(tuple(line for line in deform.splitlines()[1:]
                                if "normal" not in line and "float nw" not in line
                                and "n = normalize" not in line and "//" not in line))
            if name != "skinned-unlit.vert.cg":
                helpers.add(source.split("float normal_weight(", 1)[1].split("void main(", 1)[0])
        self.assertEqual(len(helpers), 1, "keep lit skinning and normal correction in sync")
        self.assertEqual(len(positions), 1, "keep position deformation in sync across passes")

    def test_camera_and_instance_contracts(self):
        cg = ROOT / "recovered/cg"
        families = ("Standard", "UBER ", "Toon/", "Shader Forge/WallFloorTri", "Unlit/")
        for line in (cg / "cg-programs.txt").read_text().splitlines():
            row = line.split("\t")
            if row[0] == "program" and row[1].startswith(families):
                self.assertIn(row[4], INSTANCED_STAGES, row[1:3])

        for name in sorted(INSTANCED_STAGES | TEXT_STAGES):
            with self.subTest(shader=name):
                source = (cg / name).read_text()
                self.assertIn("uniform PerCamera u_PerCamera : BUFFER[1];", source)
                block = source.split("struct PerCamera {", 1)[1].split("};", 1)[0]
                fields = ["float4 unity_MatrixVP[4];", "float4 unity_FogParams;",
                          "float4 _ScreenParams;", "float4 _Time;"]
                if name in TEXT_STAGES:
                    fields.append("float4 glstate_matrix_projection[4];")
                self.assertEqual([s.strip() for s in block.splitlines() if s.strip() and not s.startswith("#")], fields)
                main = source.split("void main(", 1)[1]
                if name in TEXT_STAGES:
                    self.assertNotIn("inst_x", main)
                    continue
                if name == "unlit-tex-vcolor.vert.cg":
                    self.assertIn("bool instanced = any(inst_x.xyz) || any(inst_y.xyz) || any(inst_z.xyz);", main)
                else:
                    self.assertIn("bool instanced = dot(inst_x.xyz, inst_x.xyz) > 0.0;", main)
                for i, axis in enumerate("xyz", 4):
                    self.assertIn(f"float4 inst_{axis} : TEXCOORD{i}", main)
                    if name in SKINNED_STAGES or name == "unlit-tex-vcolor.vert.cg":
                        self.assertIn(f"inst_{axis}.w", main)
                    else:
                        self.assertIn(f"dot(inst_{axis}, v)", main)
                if name in SKINNED_STAGES:
                    self.assertRegex(main, r"(?:if \(!instanced\)\s*\{?\s*(?:#ifndef RADICAL_RIGID_VS\s*)?|#ifndef RADICAL_RIGID_VS\s*if \(!instanced\)\s*)deform\(position,")
                    # Paired Base/Add depth invariance: both non-instanced and instanced paths use
                    # identical column-FMA order (col3 -> +col2*z -> +col1*y -> +col0*x).
                    self.assertIn("w = unity_ObjectToWorld[3];", main)
                    self.assertIn("w = unity_ObjectToWorld[2] * position.z + w;", main)
                    self.assertIn("w = unity_ObjectToWorld[1] * position.y + w;", main)
                    self.assertIn("w = unity_ObjectToWorld[0] * position.x + w;", main)
                    self.assertIn("float4(inst_x.w, inst_y.w, inst_z.w, 1.0);", main)
                    self.assertIn("w = float4(inst_x.z, inst_y.z, inst_z.z, 0.0) * position.z + w;", main)
                    self.assertIn("w = float4(inst_x.y, inst_y.y, inst_z.y, 0.0) * position.y + w;", main)
                    self.assertIn("w = float4(inst_x.x, inst_y.x, inst_z.x, 0.0) * position.x + w;", main)
                    if name != "skinned-unlit.vert.cg":
                        for a, b in ("yz", "zx", "xy"):
                            self.assertIn(f"dot(cross(inst_{a}.xyz, inst_{b}.xyz), normal)", main)
                        self.assertIn("if (dot(wn, wn) > 0.0) wn = normalize(wn);", main)
                mvp = main.split("#ifdef HAS_glstate_matrix_mvp", 1)[1].split("#else", 1)[0]
                self.assertRegex(mvp, r"clip_input = (instanced \? w\.xyz : position|"
                                      r"\(float\)instanced \* w\.xyz \+ \(float\)\(!instanced\) \* position);")
                for i, axis in enumerate("xyz"):
                    self.assertIn(f"glstate_matrix_mvp[{i}] * clip_input.{axis}", mvp)
                if name == "unlit-tex-vcolor.vert.cg":
                    self.assertIn("float4 inst_color : TEXCOORD7", main)
                    self.assertNotIn("if (!any(inst_color))", main)
                    self.assertIn("if (instanced) color *= inst_color;", main)

    def gxp_parameters(self, blob):
        # GXP parameter table, as validated by Radical's precompile_shaders.py.
        self.assertEqual(blob[:4], b"GXP\0")
        count, relative = struct.unpack_from("<II", blob, 36)
        for i in range(count):
            offset = 40 + relative + 16 * i
            delta, kind, layout, semantic, index, size, resource = struct.unpack_from("<i4BII", blob, offset)
            name = blob[offset + delta:].split(b"\0", 1)[0]
            yield name, kind, layout, semantic, index, size, resource

    def assert_vertex_gxp(self, shader, flags, blob):
        buffers, members, inputs = {}, {0: [], 1: []}, set()
        roots = {}
        for name, kind, layout, semantic, index, size, resource in self.gxp_parameters(blob):
            category, scalar = kind & 15, kind >> 4
            width, slot = layout & 15, layout >> 4
            if category == 4:  # secondary buffer, size in bytes
                roots[resource] = name
                buffers[resource] = size
            elif category == 1 and slot in members:
                members[slot].append((name, scalar, width, size, resource))
            elif category == 0:
                inputs.add((semantic, index, width))
        self.assertLessEqual(len(inputs), 13)
        if shader in SKINNED_STAGES and "RADICAL_RIGID_VS" in flags.split():
            self.assertNotIn(0, buffers)
            self.assertNotIn((4, 0, 4), inputs)  # BLENDINDICES stripped
            self.assertNotIn((5, 0, 4), inputs)  # BLENDWEIGHT stripped
        elif shader in SKINNED_STAGES:
            self.assertEqual(buffers[0], 59 * 48)
            palette = b"u_SkinBonesScaled"
            self.assertEqual(roots[0] or members[0][0][0], palette)
            self.assertEqual(members[0], [(palette, 0, 4, 59 * 3, 0)])
            self.assertIn((4, 0, 4), inputs)  # BLENDINDICES
            self.assertIn((5, 0, 4), inputs)  # BLENDWEIGHT
        end = 8 if shader == "unlit-tex-vcolor.vert.cg" else 7
        expected = set() if shader in TEXT_STAGES else {(14, i, 4) for i in range(4, end)}
        self.assertEqual({a for a in inputs if a[0] == 14 and a[1] >= 4}, expected)
        # The compiler can strip a completely unused struct. Every retained field
        # must match the vertex layout by name, scalar type and word offset.
        defines = set(flags.split())
        fields = [("unity_MatrixVP", 4), ("unity_FogParams", 1), ("_ScreenParams", 1), ("_Time", 1)]
        if shader in TEXT_STAGES:
            fields.append(("glstate_matrix_projection", 4))
        if "HAS_glstate_matrix_mvp" in defines:
            defines.discard("HAS_unity_MatrixVP")
        camera = []
        word = 0
        for field, length in fields:
            if "HAS_" + field in defines:
                camera.append((b"u_PerCamera." + field.encode(), 0, 4, length, word))
                word += 4 * length
        if not camera:
            self.assertNotIn(1, buffers)
        if 1 in buffers or "HAS_unity_MatrixVP" in defines:
            self.assertEqual(members[1], camera)
            self.assertEqual(buffers[1], 4 * word)
        else:
            self.assertFalse(members[1])

    def test_vita_hooks_and_aot_lookups(self):
        hooks = (ROOT / "recovered/passes/VitaOpt.cs").read_text()
        self.assertIn('m.Name == "OnEnable"', hooks)
        self.assertIn('new MethodReference("PatchOptionsMenu"', hooks)
        self.assertIn('new MethodReference("SyncScalingFromSettings"', hooks)
        self.assertIn('new MethodReference("ApplyVitaDefaults"', hooks)
        self.assertIn('new MethodReference("UpdateVitaScale"', hooks)
        self.assertIn('new MethodReference("PromptBinding"', hooks)
        for name in ("VitaControls", "VitaRuntime", "VitaTrophies", "SignalisFmodSetup"):
            source = (ROOT / f"recovered/compat/{name}.cs").read_text()
            self.assertNotIn("GetAssemblies()", source)
        runtime = (ROOT / "recovered/compat/VitaRuntime.cs").read_text()
        install = runtime.split("static void TryInstallBenchDriver()", 1)[1].split("sealed class BenchDriverBehaviour")[0]
        self.assertLess(install.index("if (string.IsNullOrEmpty(benchScene)) return;"),
                        install.index("AddComponent<BenchDriverBehaviour>()"))
        self.assertEqual(runtime.count("ProtectBenchmarkPlayer();"), 1)
        # Never early-return ActionData::HcSucfwIrCvxYMiQJPHNbjVGaGW (traps state==2 / resets via EndUpdate,
        # eating first button presses on Vita).
        self.assertNotIn('x.Name == "HcSucfwIrCvxYMiQJPHNbjVGaGW"', hooks)
        import json
        pack = json.loads((ROOT / "recovered/game-pack.json").read_text(encoding="utf-8"))
        self.assertEqual(pack["vita"]["env"].get("RADICAL_GPU_SKIN_SCALED"), "1")

    def test_vita_native_fit_default_and_options_exposure(self):
        hooks = (ROOT / "recovered/passes/VitaOpt.cs").read_text()
        for needle in (
            "HookVitaScaling(",
            'module.GetType("SettingsFile")',
            'module.GetType("ScalingManager")',
            'module.GetType("ScalePPCamera")',
            'm.Name == "LoadSettings"',
            'm.Name == "OnDisable"',
            'm.Name == "UpdateScale"',
            'm.Name == "Defaults"',
            'm.Name == "UpdateResBox"',
            '"nextScale"',
            '"lastScale"',
            'mr.Name == "ApplySettings"',
            'new MethodReference("SyncScalingFromSettings"',
            'new MethodReference("OnSettingsLoaded"',
            'new MethodReference("EnsureVitaResolutions"',
            'new MethodReference("UpdateVitaScale"',
            'new MethodReference("ApplyVitaDefaults"',
            'new MethodReference("CycleVitaRenderMode"',
            'new MethodReference("OnOptionsLoaded"',
            'new MethodReference("ToggleVitaFpsCap"',
            'new MethodReference("CycleVitaFogQuality"',
            'new MethodReference("RefreshVitaGraphicsLabels"',
            'new MethodReference("ApplyScalePPCameraPost"',
            '"LlockhamIndustries.Misc.VSyncDisable"',
            'module.GetType("FogMirrorManager")',
            'module.GetType("PlatformSpecificSettings")',
            '"<SetFps>"',
            "expected 15 OptionsMenu hooks",
            "expected 2 fog/platform-fps guards",
            "expected 4 Vita scaling hooks",
        ):
            self.assertIn(needle, hooks)

        controls = (ROOT / "recovered/compat/VitaControls.cs").read_text()
        self.assertIn("const int DefaultVitaFitMode = 1;", controls)
        self.assertIn("const int DefaultVitaRenderMode = 0;", controls)
        self.assertIn("const int DefaultVitaFpsCap = 0;", controls)
        self.assertIn("static bool PatchGraphicsTab(", controls)
        self.assertIn("public static void EnsureVitaResolutions(", controls)
        self.assertIn("public static void OnSettingsLoaded(", controls)
        self.assertIn("public static void OnOptionsLoaded(", controls)
        self.assertIn("public static void CycleVitaRenderMode(", controls)
        self.assertIn("public static void ToggleVitaFpsCap(", controls)
        self.assertIn("public static void CycleVitaFogQuality(", controls)
        self.assertIn("public static void RefreshVitaGraphicsLabels(", controls)
        self.assertIn("public static void ApplyScalePPCameraPost(", controls)
        self.assertIn('FindGameType("TMPro.TMP_Text")', controls)
        self.assertIn("VitaRuntime.ApplyLowSpecGameToggles();", controls)
        self.assertIn("PatchGraphicsTab missing", controls)
        self.assertNotIn("HideGraphicsTab", controls)
        hidden_block = controls.split("HiddenGraphicsRows =", 1)[1].split("};", 1)[0]
        self.assertNotIn('"Scale"', hidden_block)
        self.assertNotIn('"Fog"', hidden_block)
        self.assertNotIn('"Reflections"', hidden_block)
        for row in ("Veil", "Decal Lasers", "Film Grain", "CRT Mode"):
            self.assertIn(f'"{row}"', hidden_block)
        self.assertIn('FindChild(graphicsTr, "Fitting")', controls)
        self.assertIn('FindChild(graphicsTr, "Scale")', controls)
        self.assertIn('FindChild(graphicsTr, "Fog")', controls)
        self.assertIn('FindChild(graphicsTr, "Reflections")', controls)
        self.assertIn("DisablePcOnlyElement(fittingTr);", controls)
        self.assertIn("DisablePcOnlyElement(scaleTr);", controls)
        self.assertIn("DisablePcOnlyElement(fpsCapTr);", controls)
        self.assertIn('"3D Resolution"', controls)
        self.assertNotIn('"480x272', controls)
        self.assertIn('"FPS Cap"', controls)
        self.assertIn('"Fog Quality"', controls)

        runtime = (ROOT / "recovered/compat/VitaRuntime.cs").read_text()
        for needle in (
            'FindGameType("DebugButton")',
            'db.GetField("grain"',
            'db.GetMethod("ToggleGrain"',
            'sf.GetField("jtac"',
            's_DebugGrainField.SetValue(null, false)',
            'Shader.Find("CRT/Blur")',
            'SetFloat("pixelSizeX", -sx)',
            'SetFloat("pixelSizeY", -sy)',
            'new Material(s_OrigSharedMat)',
            "RollbackSplitMutations(",
            '"VitaFpsCap"',
            '"VitaFogQuality"',
            "QualitySettings.vSyncCount =",
            "Application.targetFrameRate = -1;",
            "PlayerPrefs.GetInt(",
            "PlayerPrefs.SetInt(",
            "PlayerPrefs.Save();",
        ):
            self.assertIn(needle, runtime)
        self.assertNotIn('"VitaWorldRT"', runtime)
        for forbidden in ('GetProperty("vSyncCount"', 'GetProperty("targetFrameRate"', 'FindUnityType("UnityEngine.PlayerPrefs")'):
            self.assertNotIn(forbidden, runtime)
            self.assertNotIn(forbidden, controls)
        # Zero reflection on Camera/Canvas properties in VitaRuntime.
        for forbidden in (
            'GetProperty("depth"',
            'GetProperty("clearFlags"',
            'GetProperty("worldCamera"',
            'GetProperty("renderMode"',
            'GetProperty("isRootCanvas"',
            'FindUnityType("UnityEngine.Canvas")',
        ):
            self.assertNotIn(forbidden, runtime)
        self.assertIn("e.Canvas.scaleFactor =", runtime)

        frag_src = (ROOT / "recovered/cg/sharp-bilinear.frag.cg").read_text()
        self.assertIn("pixelSizeX < 0.0 && pixelSizeY < 0.0", frag_src)
        self.assertIn("float2 uv = raw_uv;", frag_src)

    def test_vita_controls_remap_and_touch_zones(self):
        hooks = (ROOT / "recovered/passes/VitaOpt.cs").read_text()
        for needle in (
            "HookVitaControlsAndRebind(",
            "InjectVitaApplyJoystickControls(",
            "HookRebindMenuVita(",
            "__VitaSetTmpText",
            "__VitaApplyJoystickControls",
            "__VitaSaveJoystickControls",
            "__VitaEndListening",
            "__VitaPruneNav",
            "__vitaStartCo",
            "__vitaCancelCo",
            "IsVitaRebindCancelInput",
            "TryLoadVitaMapBindings",
            "BeginVitaControlsSave",
            "StageVitaMapBindings",
            "CommitVitaControlsSave",
            'new FieldReference("id", module.TypeSystem.Int32, ctrlBaseRef)',
            "ScrollMouseSense",
            "SetMouseSense",
            "NextKBLayout",
            "LastKBLayout",
            "ToggleKBLayout",
            "SaveAllMaps",
            "LoadAllMaps",
            "setDefaults",
            "OnIsElementAllowed",
            "FormatVitaElementLabel",
            "WaitForSecondsRealtime",
        ):
            self.assertIn(needle, hooks)
        self.assertNotIn('new MethodReference("get_id", module.TypeSystem.Int32, ctrlBaseRef)', hooks)
        switch_block = hooks.split('m.Name == "SwitchLayoutController"', 1)[1].split("OptionsMenu Controls tab hooks", 1)[0]
        self.assertNotIn("DeleteVitaControlsXml", switch_block)

        rewired = (ROOT / "recovered/passes/RewiredStub.cs").read_text()
        for needle in (
            "FixInputMapperAndElementAssignmentGaps(",
            '"Rewired.Utils.SafePredicate`1"',
            '"Rewired.Utils.SafeFunc`2"',
            "RemoveDelegateOrAllDelegatesFromAnObject",
            "dSubCKSikOaufAaxCnPWeKqiPeHk",
            "TOsmIyUnDbrAkvGgiejZqZWsQla",
            "GiKHMSCiUGoKjASphAZMVOQMgNX",
            "XpkDENiZdHeccPVzUpKDpojLqzB",
            "IyYJJiFPAnZTNWPRiDefewTVuHy",
        ):
            self.assertIn(needle, rewired)

        controls = (ROOT / "recovered/compat/VitaControls.cs").read_text()
        for needle in (
            "PlanVitaDefaultRemovals(",
            "GetVitaControlsXmlPath(",
            "BeginVitaControlsSave(",
            "StageVitaMapBindings(",
            "CommitVitaControlsSave(",
            "TryLoadVitaMapBindings(",
            "DeleteVitaControlsXml(",
            "StepRearDeadzone(",
            "OpenVitaRebindMenu(",
            "OnRebindMenuOpened(",
            "OnRebindMenuClosed(",
            "IsVitaRebindCancelInput(",
            "FormatVitaElementLabel(",
            "PatchControlsTab(",
            '"Rear Deadzone"',
            '"Remap Controls"',
            '"Rear L"',
            '"Rear R"',
            '"Touch L"',
            '"Touch R"',
            'FindGameType("TMPro.TMP_Text")',
        ):
            self.assertIn(needle, controls)
        self.assertNotIn("Unity.TextMeshPro", controls)

        runtime = (ROOT / "recovered/compat/VitaRuntime.cs").read_text()
        for needle in (
            "UnityEngine.Input.simulateMouseWithTouches = false;",
            "RearDeadzonePrefKey",
            "PollFrontTouch()",
            "AreVitaTouchZonesNeutral()",
            "EffectiveRearL2()",
            "ushort s_VitaJoyBtnMask;",
            "!s_RebindListening",
            "UnityEngine.Input.touchCount",
            "UnityEngine.Input.GetTouch(",
        ):
            self.assertIn(needle, runtime)

    def test_vita57_shader_correctness_guards(self):
        cg = ROOT / "recovered/cg"
        fa = (cg / "forward-add.frag.cg").read_text()
        sf = (cg / "standard-fwd.frag.cg").read_text()
        crt = (cg / "post-crt.frag.cg").read_text()

        # Finding #2: FP32 lvec & bounded FP32 lcoord prevent FP16 overflow on range >= 256 lights.
        self.assertIn("float4 lcoord : TEXCOORD4,", fa)
        self.assertIn("float3 lvec : TEXCOORD5,", fa)
        self.assertNotIn("half3 lvec : TEXCOORD5", fa)
        self.assertIn("lvec * rsqrt(max(dot(lvec, lvec), 1e-12))", fa)
        self.assertIn("(half)min(dot(lcoord.xyz, lcoord.xyz), 1.0)", fa)

        # Finding #4: Fragment fog uses fragment unity_FogParams when declared on FS,
        # falling back unconditionally to vertex fog in wnormal.w otherwise.
        self.assertIn("half fog = wnormal.w;", fa)
        self.assertIn("ndl * atten * fog", fa)

        # Finding #5: Substitute safe denominator only for non-positive w (zero distortion for w > 0)
        # + inclusive positive-cone boundary.
        self.assertIn("float safe_w = (cookie_proj.w > 0.0) ? cookie_proj.w : 1.0;", fa)
        self.assertIn("(lcoord.w > 0.0) ? cookie : half(0.0)", fa)
        self.assertIn("(edge <= 0.5 * lcoord.w) ? in_w : half(0.0)", fa)

        # Finding #3 (manifest pass pairs): every shader pairing pass 0 and pass 1 (forward-add.vert.cg)
        # must share identical column-FMA world transform order and matching vertex displacement.
        rows = [line.split("\t") for line in (cg / "cg-programs.txt").read_text().splitlines()
                if line.startswith("program\t")]
        by_shader = {}
        for row in rows:
            by_shader.setdefault(row[1], {})[row[2]] = row[4]
        fa_vs = (cg / "forward-add.vert.cg").read_text()
        for shader, passes in sorted(by_shader.items()):
            if "0" in passes and "1" in passes and passes["1"] == "forward-add.vert.cg":
                p0_src = (cg / passes["0"]).read_text()
                with self.subTest(manifest_pair=shader, p0=passes["0"], p1=passes["1"]):
                    self.assertIn("unity_ObjectToWorld[3];", p0_src)
                    self.assertRegex(p0_src, r"w = unity_ObjectToWorld\[2\] \* (?:position|p)\.z \+ w;")
                    self.assertRegex(p0_src, r"w = unity_ObjectToWorld\[1\] \* (?:position|p)\.y \+ w;")
                    self.assertRegex(p0_src, r"w = unity_ObjectToWorld\[0\] \* (?:position|p)\.x \+ w;")
        self.assertIn("HAS__BreathingSpeed", fa_vs)
        self.assertIn("HAS__BreatingIntensity", fa_vs)
        self.assertIn("position = position + normal * lab_pulse;", fa_vs)
        self.assertIn("HAS__intensity", fa_vs)
        self.assertIn("position = float3(position.x + kelp_sway, position.y, position.z);", fa_vs)

        # Finding #6: Scale-invariant 45-degree WallFloorTri normal test & accurate comment.
        for src in (sf, fa):
            self.assertIn("float(normal.z) * float(normal.z) > dot((float2)normal.xy, (float2)normal.xy)", src)
            self.assertNotIn("abs(normal.z) > half(0.70710678)", src)
            self.assertNotIn("vertex program already applies _MainTex_ST", src)

        # Finding #10a: Keep post-crt UV border check in FP32.
        self.assertIn("float2 d = abs(cuv - float2(0.5, 0.5));", crt)
        self.assertIn("(max(d.x, d.y) <= 0.5)", crt)

    def test_room_light_passes(self):
        cg = ROOT / "recovered/cg"
        rows = [line.split("\t") for line in (cg / "cg-programs.txt").read_text().splitlines()
                if line.startswith("program\tHidden/VolumetricLightBeam2Pass\t")]
        self.assertEqual(sorted(row[2] for row in rows), ["0", "1"])
        for row in rows:
            self.assertEqual(row[3], "-")
            self.assertEqual(row[4:], ["cone-light.vert.cg", "cone-light.frag.cg"])
            self.assertTrue(all((cg / name).is_file() for name in row[4:]))
        vert = (cg / "cone-light.vert.cg").read_text()
        self.assertIn("VLB_COLOR_GRADIENT_MATRIX_HIGH", vert)
        self.assertIn("VLB_COLOR_GRADIENT_MATRIX_LOW", vert)
        self.assertIn("_ColorFlat", vert)

    def test_dish_east_gradient_fog(self):
        cg = ROOT / "recovered/cg"
        rows = [row[2:] for line in (cg / "cg-programs.txt").read_text().splitlines()
                if (row := line.split("\t"))[:2] == ["program", "Custom/ColouredFog"]]
        self.assertEqual(rows, [["0", "-", "blit.vert.cg", "post-radar-fog.frag.cg"]])
        fragment = cg / rows[0][3]
        self.assertTrue(fragment.is_file())
        compiler = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            out = Path(tmp) / "radar.gxp"
            subprocess.run([compiler, "-W1", "-profile", "sce_fp_psp2",
                            "-o", str(out), str(fragment)], check=True)
            params = list(self.gxp_parameters(out.read_bytes()))
        samplers = {name: slot for name, kind, *_, slot in params if kind & 15 == 2}
        self.assertEqual(samplers, {b"_MainTex": 0, b"_CameraDepthTexture": 1, b"_ColorRamp": 2})
        widths = {name: layout & 15 for name, kind, layout, *_ in params if kind == 1}
        self.assertEqual(widths, {b"_ZBufferParams": 4, b"_FogStart": 1,
                                  b"_FogEnd": 1, b"_FogIntensity": 1})

    def test_opaque_mirror_projection(self):
        cg = ROOT / "recovered/cg"
        rows = [row[1:] for line in (cg / "cg-programs.txt").read_text().splitlines()
                if (row := line.split("\t"))[0] == "program" and row[1].startswith("Custom/Mirror")]
        self.assertCountEqual(rows, [
            ["Custom/Mirror", "0", "-", "mirror-opaque.vert.cg", "mirror-opaque.frag.cg"],
            ["Custom/Mirror Transparent Test", "0", "-", "forward-lit.vert.cg", "mirror-surface.frag.cg"],
            *[[name, "1", "-", "forward-add.vert.cg", "forward-add.frag.cg"]
              for name in ("Custom/Mirror", "Custom/Mirror Transparent Test")],
        ])
        vertex = cg / "mirror-opaque.vert.cg"
        fragment = cg / "mirror-opaque.frag.cg"
        self.assertIn("float2(1.0, _ProjectionParams.x)", vertex.read_text())
        self.assertIn("tex2Dproj(_MainTex, reflectionUV)", fragment.read_text())
        self.assertIn("tex2D(_DetailTex, detailUV)", fragment.read_text())

        compiler = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            out = Path(tmp) / "mirror.gxp"
            for recursive in (False, True):
                flags = ["-DMIRROR_RECURSION"] if recursive else ["-DHAS__ProjectionParams"]
                subprocess.run([compiler, "-W1", "-profile", "sce_vp_psp2", "-DHAS_unity_WorldToObject",
                                *flags, "-o", str(out), str(vertex)], check=True)
                uniforms = {name for name, kind, *_ in self.gxp_parameters(out.read_bytes()) if kind == 1}
                self.assertIn(b"_DetailTex_ST", uniforms)
                self.assertEqual(b"_ProjectionParams" in uniforms, not recursive)
                subprocess.run([compiler, "-W1", "-profile", "sce_fp_psp2",
                                *flags, "-o", str(out), str(fragment)], check=True)
                params = list(self.gxp_parameters(out.read_bytes()))
                samplers = {name: slot for name, kind, *_, slot in params if kind & 15 == 2}
                self.assertEqual(samplers, {b"_DetailTex": 0, b"_MainTex": 1})
                uniforms = {name for name, kind, *_ in params if kind == 1}
                self.assertTrue({b"_Color", b"_ReflectionColor"} <= uniforms)

    def test_sprite_dissolve_pass(self):
        cg = ROOT / "recovered/cg"
        shader = "Sprites/Sprite Color FX/Sprite Color Dissolve Normal"
        rows = [row[3:] for line in (cg / "cg-programs.txt").read_text().splitlines()
                if (row := line.split("\t"))[:3] == ["program", shader, "0"]]
        self.assertEqual(rows, [["-", "unlit-tex-vcolor.vert.cg", "sprite-dissolve.frag.cg"]])
        fragment = cg / rows[0][2]
        self.assertTrue(fragment.is_file())
        compiler = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            out = Path(tmp) / "sprite.gxp"
            subprocess.run([compiler, "-W1", "-profile", "sce_fp_psp2", "-DDIRECTIONAL", "-DDUMMY",
                            "-DLIGHTPROBE_SH", "-o", str(out), str(fragment)], check=True)
            params = list(self.gxp_parameters(out.read_bytes()))
        samplers = {name: slot for name, kind, *_, slot in params if kind & 15 == 2}
        self.assertEqual(samplers, {b"_MainTex": 0, b"_DissolveTex": 1})
        floats = {name for name, kind, layout, _, _, count, _ in params
                  if kind == 1 and layout & 15 == 1 and count == 1}
        self.assertEqual(floats, {b"_DissolveAmount", b"_DissolveUVScale",
                                  b"_DissolveInverseOne", b"_DissolveInverseTwo"})

    def test_water_shader_passes(self):
        cg = ROOT / "recovered/cg"
        rows = [line.split("\t") for line in (cg / "cg-programs.txt").read_text().splitlines()
                if line.startswith("program\t")]
        by_key = {(r[1], r[2]): r[3:] for r in rows}

        # Every water shader used across SIGNALIS scenes must cover both ForwardBase and ForwardAdd.
        self.assertEqual(
            by_key["StylizedWater/Desktop", "1"],
            ["-", "forward-lit.vert.cg", "stylized-water.frag.cg",
             "blend=SrcAlpha:OneMinusSrcAlpha blend_alpha=Zero:One"],
        )
        self.assertEqual(
            by_key["StylizedWater/Desktop", "2"],
            ["-", "forward-add.vert.cg", "stylized-water-add.frag.cg",
             "blend=SrcAlpha:One blend_alpha=Zero:One"],
        )
        self.assertEqual(
            by_key["StylizedWater/Particle/Desktop", "0"],
            ["-", "toon-fwd.vert.cg", "toon-fwd.frag.cg"],
        )
        self.assertEqual(
            by_key["StylizedWater/Particle/Desktop", "1"],
            ["-", "forward-add.vert.cg", "forward-add.frag.cg"],
        )
        self.assertEqual(
            by_key["Legacy Shaders/Transparent/Diffuse", "0"],
            ["-", "standard-fwd.vert.cg", "transparent-diffuse-fwd.frag.cg",
             "blend=SrcAlpha:OneMinusSrcAlpha blend_alpha=Zero:One"],
        )
        self.assertEqual(
            by_key["Legacy Shaders/Transparent/Diffuse", "1"],
            ["-", "forward-add.vert.cg", "transparent-diffuse-add.frag.cg",
             "blend=SrcAlpha:One blend_alpha=Zero:One"],
        )

        # Depth-invariance: StylizedWater/Desktop pass 1 (forward-lit) and pass 2 (forward-add)
        # share identical column-FMA world transform order.
        for vs_name in ("forward-lit.vert.cg", "forward-add.vert.cg"):
            vs_src = (cg / vs_name).read_text()
            self.assertIn("w = unity_ObjectToWorld[3];", vs_src)
            self.assertIn("w = unity_ObjectToWorld[2] * position.z + w;", vs_src)
            self.assertIn("w = unity_ObjectToWorld[1] * position.y + w;", vs_src)
            self.assertIn("w = unity_ObjectToWorld[0] * position.x + w;", vs_src)

        # Safety guards on the additive water & transparent diffuse fragment shaders.
        for fs_name in ("stylized-water-add.frag.cg", "transparent-diffuse-add.frag.cg"):
            fs_src = (cg / fs_name).read_text()
            self.assertIn("float4 lcoord : TEXCOORD4,", fs_src)
            self.assertIn("float3 lvec : TEXCOORD5", fs_src)
            self.assertIn("lvec * rsqrt(max(dot(lvec, lvec), 1e-12))", fs_src)
            self.assertIn("(half)min(dot(lcoord.xyz, lcoord.xyz), 1.0)", fs_src)
            self.assertIn("float safe_w = (cookie_proj.w > 0.0) ? cookie_proj.w : 1.0;", fs_src)
            self.assertIn("(lcoord.w > 0.0) ? cookie : half(0.0)", fs_src)
            self.assertIn("(edge <= 0.5 * lcoord.w) ? in_w : half(0.0)", fs_src)
        water_add_src = (cg / "stylized-water-add.frag.cg").read_text()
        self.assertNotIn("sampler2D _MainTex", water_add_src)
        self.assertIn("uniform float4 unity_FogParams;", water_add_src)
        self.assertIn("float4 wpos : TEXCOORD3,", water_add_src)
        self.assertIn("ndl * atten * fog", water_add_src)
        self.assertIn("o_wpos = float4(w.xyz, c.w);", (cg / "forward-add.vert.cg").read_text())
        trans_add_src = (cg / "transparent-diffuse-add.frag.cg").read_text()
        self.assertNotIn(": COLOR0", trans_add_src)
        self.assertNotIn("color.rgb", trans_add_src)
        self.assertIn("ndl * atten * wnormal.w", trans_add_src)

        compiler = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        cpp = shutil.which("cpp")
        water_variants = [
            ("stylized-water-add.frag.cg", "SPOT _LIGHTING_ON HAS__WaterColor HAS__WaterShallowColor HAS__LightColor0"),
            ("stylized-water-add.frag.cg", "DIRECTIONAL_COOKIE _LIGHTING_ON HAS__WaterColor HAS__WaterShallowColor HAS__LightColor0"),
            ("stylized-water-add.frag.cg", "SPOT _LIGHTING_ON _MACRO_WAVES_ON _SECONDARY_WAVES_ON FOG_EXP2 HAS__WaterColor HAS__WaterShallowColor HAS__LightColor0 HAS_unity_FogParams"),
            ("stylized-water-add.frag.cg", "POINT _LIGHTING_ON FOG_EXP HAS__WaterColor HAS__WaterShallowColor HAS__LightColor0 HAS_unity_FogParams"),
            ("stylized-water-add.frag.cg", "DIRECTIONAL FOG_LINEAR HAS__LightColor0 HAS_unity_FogParams"),
            ("stylized-water-add.frag.cg", "POINT"),
            ("transparent-diffuse-fwd.frag.cg", "DIRECTIONAL HAS__Color HAS__LightColor0"),
            ("transparent-diffuse-fwd.frag.cg", "DIRECTIONAL LIGHTMAP_ON FOG_LINEAR HAS__Color HAS__LightColor0 HAS_unity_Lightmap_HDR HAS_unity_FogColor"),
            ("transparent-diffuse-fwd.frag.cg", "DIRECTIONAL"),
            ("transparent-diffuse-add.frag.cg", "SPOT HAS__Color HAS__LightColor0"),
            ("transparent-diffuse-add.frag.cg", "DIRECTIONAL_COOKIE HAS__Color HAS__LightColor0"),
            ("transparent-diffuse-add.frag.cg", "POINT HAS__Color HAS__LightColor0"),
            ("transparent-diffuse-add.frag.cg", "DIRECTIONAL"),
        ]
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            for name, flags in water_variants:
                arguments = ["-D" + flag for flag in flags.split()]
                if compiler:
                    cmd = [compiler, "-W1", "-profile", "sce_fp_psp2", *arguments,
                           "-o", str(Path(tmp) / "out.gxp"), str(cg / name)]
                elif cpp:
                    cmd = [cpp, "-P", *arguments, str(cg / name)]
                else:
                    continue
                result = subprocess.run(cmd, capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, name + " " + flags + result.stderr)
                if compiler:
                    self.assertNotRegex(result.stdout + result.stderr, r"(?i)\bwarning\b|D5202", name + " " + flags)
                    params = list(self.gxp_parameters((Path(tmp) / "out.gxp").read_bytes()))
                    samplers = {p for p, kind, *_ in params if kind & 15 == 2}
                    uniforms = {p for p, kind, *_ in params if kind & 15 == 1}
                    if name == "stylized-water-add.frag.cg":
                        self.assertNotIn(b"_MainTex", samplers)
                        expected_samplers = {b"_LightTexture0"} if ("SPOT" in flags.split() or "DIRECTIONAL_COOKIE" in flags.split()) else set()
                        self.assertEqual(samplers, expected_samplers, flags)
                        self.assertEqual(b"_WaterColor" in uniforms, "HAS__WaterColor" in flags and "HAS__LightColor0" in flags)
                        self.assertEqual(b"_WaterShallowColor" in uniforms, "HAS__WaterShallowColor" in flags and "HAS__LightColor0" in flags)
                        has_fog_mode = any(k in flags.split() for k in ("FOG_LINEAR", "FOG_EXP", "FOG_EXP2"))
                        self.assertEqual(b"unity_FogParams" in uniforms, has_fog_mode and "HAS_unity_FogParams" in flags and "HAS__LightColor0" in flags)
                    elif name == "transparent-diffuse-fwd.frag.cg":
                        expected_samplers = {b"_MainTex", b"unity_Lightmap"} if "LIGHTMAP_ON" in flags.split() else {b"_MainTex"}
                        self.assertEqual(samplers, expected_samplers, flags)
                    elif name == "transparent-diffuse-add.frag.cg":
                        expected_samplers = {b"_MainTex", b"_LightTexture0"} if ("SPOT" in flags.split() or "DIRECTIONAL_COOKIE" in flags.split()) else {b"_MainTex"}
                        self.assertEqual(samplers, expected_samplers, flags)

    def test_lower_deck_fog_uses_tint_opacity_in_both_light_passes(self):
        # WhitePixel01 has alpha 3/255. Sampling it again for opacity would
        # erase almost all of the lower deck fog in both light passes.
        for name in ("standard-fwd.frag.cg", "forward-add.frag.cg"):
            with self.subTest(shader=name):
                source = (ROOT / "recovered/cg" / name).read_text()
                self.assertRegex(source, r"#ifdef _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A\s+"
                                         r"half alpha = \(half\)_Color\.a;\s+#else\s+"
                                         r"half alpha = tex\.a;\s+#endif")

    def test_vita_shader_variants(self):
        cg = ROOT / "recovered/cg"
        rows = [line.split("\t") for line in (cg / "cg-programs.txt").read_text().splitlines()
                if line.startswith("program\t")]
        # The four offsets form the map labels' outline. The last pass draws the glyph.
        bitmap = [row[2:6] for row in rows if row[1] == "TextMeshPro/BitmapShadow"]
        stages = [f"tmp-bitmap-shadow{i}.vert.cg" for i in range(1, 5)] + ["tmp-bitmap.vert.cg"]
        self.assertCountEqual(bitmap, [[str(index), "-", name, "tmp-bitmap.frag.cg"]
                                      for index, name in enumerate(stages)])
        for shader, index, fragment in (
            ("CRT/Blur", "0", "sharp-bilinear.frag.cg"),
            ("DynamicFog/Image Effect/Basic", "0", "post-room-fog.frag.cg"),
            ("Hidden/BlendModesOverlay", "4", "post-blend-overlay.frag.cg"),
            ("Standard", "1", "forward-add.frag.cg"),
            ("EXCTriplanar", "0", "standard-fwd.frag.cg"),
            ("EXCTriplanar", "1", "forward-add.frag.cg"),
            ("EXCTriplanar_NoPara", "0", "standard-fwd.frag.cg"),
            ("EXCTriplanar_NoPara", "1", "forward-add.frag.cg"),
            ("Shader Forge/WallFloorTri", "0", "standard-fwd.frag.cg"),
            ("Shader Forge/WallFloorTri", "1", "forward-add.frag.cg"),
        ):
            self.assertTrue(any(row[1:3] == [shader, index] and row[5] == fragment for row in rows), shader)
        self.assertEqual((cg / "post-room-fog.frag.cg").read_text().count("tex2D("), 1)
        self.assertNotIn("HAS__Overlay", (cg / "post-blend-overlay.frag.cg").read_text())
        self.assertIn("tex2Dproj(_LightTexture0", (cg / "forward-add.frag.cg").read_text())
        # GXM packages standalone stages. Keep the two diffuse implementations in sync.
        for function in ("rockDiffuse", "tileDiffuse"):
            bodies = [(cg / (name + ".frag.cg")).read_text().split("half4 " + function + "(", 1)[1]
                      .split("\n}", 1)[0] for name in ("standard-fwd", "forward-add")]
            self.assertEqual(*bodies, function)

        compiler = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        cpp = shutil.which("cpp")
        variants = [
            ("sharp-bilinear.vert.cg", "HAS__MainTex_TexelSize HAS_unity_ObjectToWorld HAS_unity_MatrixVP"),
            ("sharp-bilinear.vert.cg", "HAS_glstate_matrix_mvp"),
            ("sharp-bilinear.frag.cg", "HAS_pixelSizeX HAS_pixelSizeY"),
            ("sharp-bilinear.frag.cg", ""),
            ("cone-light.vert.cg", "HAS__AlphaInside VLB_COLOR_GRADIENT_MATRIX_HIGH ALPHA_AS_BLACK"),
            ("cone-light.vert.cg", "HAS__AlphaOutside VLB_COLOR_GRADIENT_MATRIX_HIGH ALPHA_AS_BLACK VLB_NOISE_3D"),
            ("cone-light.vert.cg", "HAS__AlphaInside VLB_COLOR_GRADIENT_MATRIX_LOW ALPHA_AS_BLACK"),
            ("cone-light.vert.cg", "HAS__AlphaOutside VLB_COLOR_GRADIENT_MATRIX_LOW"),
            ("cone-light.vert.cg", "HAS__AlphaInside HAS__ColorFlat ALPHA_AS_BLACK"),
            ("cone-light.vert.cg", "HAS__AlphaOutside HAS__ColorFlat"),
            ("cone-light.frag.cg", ""),
            ("post-room-fog.frag.cg", "HAS__FogColor"),
            ("post-blend-overlay.frag.cg", "HAS__Intensity"),
            ("post-crt.frag.cg", "HAS__Distortion HAS__dotWeight"),
            ("standard-fwd.frag.cg", "DIRECTIONAL LIGHTPROBE_SH _SPECULARHIGHLIGHTS_OFF HAS__Color HAS__Glossiness HAS__Metallic HAS__LightColor0"),
            ("standard-fwd.vert.cg", "DIRECTIONAL LIGHTPROBE_SH _SPECULARHIGHLIGHTS_OFF HAS__MainTex_ST HAS_unity_WorldToObject"),
            ("lab-breathing.vert.cg", "DIRECTIONAL FOG_EXP2 HAS__BreathingSpeed HAS__BreatingIntensity HAS__Time HAS_unity_WorldToObject"),
            ("forward-add.vert.cg", "RADICAL_RIGID_VS POINT FOG_LINEAR HAS__BreathingSpeed HAS__BreatingIntensity HAS__Time HAS_unity_MatrixVP HAS_unity_WorldToObject"),
            ("kelp-wave.vert.cg", "DIRECTIONAL FOG_EXP HAS__intensity HAS__Time"),
            ("forward-add.vert.cg", "RADICAL_RIGID_VS POINT FOG_EXP HAS__intensity HAS_unity_MatrixVP HAS_unity_WorldToObject"),
            ("forward-add.frag.cg", "SPOT _ALPHATEST_ON _SPECULARHIGHLIGHTS_OFF HAS__Cutoff HAS__Color HAS__Glossiness HAS__Metallic HAS__LightColor0"),
            ("standard-fwd.frag.cg", "DIRECTIONAL _SPECULARHIGHLIGHTS_OFF HAS__SidesScale HAS__TopScale HAS__YScale HAS__Tint HAS_unity_WorldToObject HAS__LightColor0"),
            ("toon-fwd.vert.cg", "VERTEXLIGHT_ON HAS_unity_4LightPosX0"),
            ("forward-lit.vert.cg", "HAS_unity_WorldToObject HAS__MainTex_ST FOG_LINEAR HAS_unity_FogParams"),
            ("skinned-unlit.vert.cg", "HAS__MainTex_ST HAS__Color"),
            ("unlit-color.frag.cg", "HAS__Color"),
            ("unlit-color.frag.cg", ""),
        ]
        for name in sorted(INSTANCED_STAGES | TEXT_STAGES):
            variants.append((name, "HAS_glstate_matrix_mvp HAS_unity_MatrixVP"))
            variants.append((name, "HAS_unity_MatrixVP"))
            if name in SKINNED_STAGES:
                variants.append((name, "RADICAL_RIGID_VS HAS_glstate_matrix_mvp HAS_unity_MatrixVP"))
                variants.append((name, "RADICAL_RIGID_VS HAS_unity_MatrixVP"))
            variants.append((name, "HAS_unity_MatrixVP HAS_unity_FogParams HAS__ScreenParams HAS__Time "
                                   "HAS_glstate_matrix_projection FOG_LINEAR PIXELSNAP_ON"))
        for index, name in enumerate(stages[:4], 1):
            variants.append((name, "HAS_glstate_matrix_mvp HAS__ScreenParams HAS__ShadowColor "
                                   f"HAS__Shadow{index}X HAS__Shadow{index}Y"))
        rock = "HAS__SidesScale HAS__TopScale HAS__YScale HAS__Tint HAS_unity_WorldToObject"
        tile = ("HAS__MainTex_ST HAS__MainTexture_ST HAS__Mask_ST HAS__MainColor HAS__Color "
                "HAS__White HAS__TriIntensity HAS__Specularity HAS__Metallic")
        for material in (rock, rock + " HAS__ParallaxSide HAS__ParallaxTop", tile):
            variants.append(("standard-fwd.frag.cg", "DIRECTIONAL HAS__LightColor0 " + material))
            for light in ("SPOT", "POINT"):
                variants.append(("forward-add.frag.cg", light + " HAS__LightColor0 " + material))
        for stage in ("vert", "frag"):
            mirror = ("HAS__DetailTex_ST" if stage == "vert" else
                      "HAS__SpecularArea HAS__SpecularIntensity HAS__SpecColor HAS__Color HAS__LightColor0")
            for light in ("DIRECTIONAL", "POINT", "SPOT"):
                variants.append((f"forward-add.{stage}.cg", light + " " + mirror))
            for flags in ("SPOT HAS__Color HAS__Metallic", "POINT HAS__MainTexture_ST",
                          "POINT HAS__SidesScale HAS__TopScale",
                          "SPOT HAS__SidesScale HAS__TopScale HAS__Tint", "DIRECTIONAL _ALPHATEST_ON"):
                variants.append((f"forward-add.{stage}.cg", "HAS__LightColor0 " + flags))
            for flags in ("LIGHTMAP_ON", "HAS__SidesScale HAS__TopScale", "HAS__SidesScale HAS__TopScale HAS__Tint",
                          "VERTEXLIGHT_ON HAS_unity_4LightPosX0"):
                variants.append((f"standard-fwd.{stage}.cg", "DIRECTIONAL HAS__LightColor0 " + flags))
        for light in ("POINT", "SPOT"):
            for para in (" HAS__ParallaxSide", ""):
                for flags in ("", " _SPECULARHIGHLIGHTS_OFF"):
                    variants.append(("forward-add.frag.cg", light + " HAS__LightColor0 " + rock +
                                     para + " HAS__Smoothness HAS__WorldSpaceCameraPos" + flags))
        for mode in ("_ALPHABLEND_ON", "_ALPHABLEND_ON _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A",
                     "_ALPHAPREMULTIPLY_ON", "_ALPHAPREMULTIPLY_ON _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A"):
            variants.append(("forward-add.frag.cg", "SPOT HAS__LightColor0 HAS__Color " + mode))
            variants.append(("standard-fwd.frag.cg", "DIRECTIONAL HAS__LightColor0 HAS__Color " + mode))
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            for name, flags in variants:
                arguments = ["-D" + flag for flag in flags.split()]
                if compiler:
                    profile = "sce_vp_psp2" if ".vert." in name else "sce_fp_psp2"
                    cmd = [compiler, "-W1", "-profile", profile, *arguments, "-o", str(Path(tmp) / "out.gxp"), str(cg / name)]
                elif cpp:
                    cmd = [cpp, "-P", *arguments, str(cg / name)]
                else:
                    continue
                result = subprocess.run(cmd, capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, name + flags + result.stderr)
                if compiler:
                    self.assertNotRegex(result.stdout + result.stderr, r"(?i)\bwarning\b|D5202", name + flags)
                    if name in INSTANCED_STAGES or name in TEXT_STAGES:
                        with self.subTest(shader=name, flags=flags):
                            self.assert_vertex_gxp(name, flags, (Path(tmp) / "out.gxp").read_bytes())
                    if name == "sharp-bilinear.vert.cg" and "HAS__MainTex_TexelSize" in flags:
                        blob = (Path(tmp) / "out.gxp").read_bytes()
                        uniforms = {param for param, kind, *_ in self.gxp_parameters(blob) if kind & 15 == 1}
                        self.assertIn(b"_MainTex_TexelSize", uniforms)
                    if name == "sharp-bilinear.frag.cg":
                        blob = (Path(tmp) / "out.gxp").read_bytes()
                        params = list(self.gxp_parameters(blob))
                        samplers = {p: slot for p, kind, *_, slot in params if kind & 15 == 2}
                        uniforms = {p for p, kind, *_ in params if kind & 15 == 1}
                        self.assertEqual(samplers, {b"_MainTex": 0})
                        self.assertEqual(b"pixelSizeX" in uniforms, "HAS_pixelSizeX" in flags)
                        self.assertEqual(b"pixelSizeY" in uniforms, "HAS_pixelSizeY" in flags)
                    if name == "cone-light.vert.cg":
                        blob = (Path(tmp) / "out.gxp").read_bytes()
                        uniforms = {param: size for param, kind, _, _, _, size, _ in self.gxp_parameters(blob)
                                    if kind & 15 == 1}
                        if "VLB_COLOR_GRADIENT_MATRIX_HIGH" in flags or "VLB_COLOR_GRADIENT_MATRIX_LOW" in flags:
                            self.assertEqual(uniforms[b"_ColorGradientMatrix"], 4)
                            self.assertNotIn(b"_ColorFlat", uniforms)
                        else:
                            self.assertEqual(uniforms[b"_ColorFlat"], 1)
                            self.assertNotIn(b"_ColorGradientMatrix", uniforms)
                        for alpha in ("_AlphaInside", "_AlphaOutside"):
                            self.assertEqual(alpha.encode() in uniforms, "HAS_" + alpha in flags)
                    if name in stages[:4] and "HAS__ShadowColor" in flags:
                        index = stages.index(name) + 1
                        params = self.gxp_parameters((Path(tmp) / "out.gxp").read_bytes())
                        uniforms = {p for p, kind, *_ in params if kind & 15 == 1}
                        self.assertIn(b"_ShadowColor", uniforms)
                        for axis in "XY":
                            self.assertIn(f"_Shadow{index}{axis}".encode(), uniforms)
                    if name == "forward-add.vert.cg" and "HAS__DetailTex_ST" in flags:
                        params = self.gxp_parameters((Path(tmp) / "out.gxp").read_bytes())
                        self.assertIn(b"_DetailTex_ST", {p for p, kind, *_ in params if kind & 15 == 1})
                    if name == "forward-add.frag.cg" and "HAS__SpecularArea" in flags:
                        params = self.gxp_parameters((Path(tmp) / "out.gxp").read_bytes())
                        samplers = {p: slot for p, kind, *_, slot in params if kind & 15 == 2}
                        expected = {b"_DetailTex", b"_LightTexture0"} if "SPOT" in flags else {b"_DetailTex"}
                        self.assertEqual(set(samplers), expected)
                        self.assertEqual(len(set(samplers.values())), len(expected))
                    if name == "standard-fwd.vert.cg" and "_SPECULARHIGHLIGHTS_OFF" in flags:
                        with self.subTest(shader=name, flags=flags):
                            blob = (Path(tmp) / "out.gxp").read_bytes()
                            uniforms = {param for param, kind, *_ in self.gxp_parameters(blob) if kind & 15 == 1}
                            self.assertNotIn(b"_WorldSpaceCameraPos", uniforms)
                    if name == "standard-fwd.frag.cg" and "_SPECULARHIGHLIGHTS_OFF" in flags and "HAS__Glossiness" in flags:
                        with self.subTest(shader=name, flags=flags):
                            blob = (Path(tmp) / "out.gxp").read_bytes()
                            uniforms = {param for param, kind, *_ in self.gxp_parameters(blob) if kind & 15 == 1}
                            self.assertNotIn(b"_Glossiness", uniforms)
                    if name in ("standard-fwd.frag.cg", "forward-add.frag.cg") and "HAS__TriIntensity" in flags:
                        with self.subTest(shader=name, flags=flags):
                            blob = (Path(tmp) / "out.gxp").read_bytes()
                            params = list(self.gxp_parameters(blob))
                            uniforms = {param for param, kind, *_ in params if kind & 15 == 1}
                            samplers = {param for param, kind, *_ in params if kind & 15 == 2}
                            self.assertNotIn(b"_MainTex_ST", uniforms)
                            self.assertNotIn(b"_Mask_ST", uniforms)
                            self.assertIn(b"_MainTexture_ST", uniforms)
                            self.assertTrue({b"_MainTex", b"_Mask", b"_MainTexture"}.issubset(samplers))
                    if name == "forward-add.frag.cg" and "HAS__Smoothness" in flags:
                        with self.subTest(shader=name, flags=flags):
                            blob = (Path(tmp) / "out.gxp").read_bytes()
                            uniforms = {param for param, kind, *_ in self.gxp_parameters(blob) if kind & 15 == 1}
                            for uniform in (b"_Smoothness", b"_WorldSpaceCameraPos"):
                                self.assertEqual(uniform in uniforms, "_SPECULARHIGHLIGHTS_OFF" not in flags)
                else:
                    self.assertIn("main(", result.stdout)
                    for left, right in ("()", "{}", "[]"):
                        self.assertEqual(result.stdout.count(left), result.stdout.count(right), name)

    def test_eva_and_blizzard_shader_passes(self):
        cg = ROOT / "recovered/cg"
        rows = [line.split("\t") for line in (cg / "cg-programs.txt").read_text().splitlines()
                if line.startswith("program\t")]
        by_key = {(r[1], r[2]): r[3:] for r in rows}

        # Sprite Color Blend passes must bind pass 1 (not dead GrabPass pass 0) + pass 2.
        self.assertNotIn(("Sprites/Sprite Color FX/Sprite Color Blend Additive", "0"), by_key)
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Blend Additive", "1"],
            ["-", "unlit-tex-vcolor.vert.cg", "unlit-tex-vcolor.frag.cg",
             "blend=SrcAlpha:One blend_alpha=Zero:One"],
        )
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Blend Additive", "2"],
            ["-", "pos-only.vert.cg", "transparent-zero.frag.cg"],
        )
        self.assertNotIn(("Sprites/Sprite Color FX/Sprite Color Blend PinLight", "0"), by_key)
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Blend PinLight", "1"],
            ["-", "unlit-tex-vcolor.vert.cg", "sprite-pinlight.frag.cg",
             "blend=One:OneMinusSrcColor blend_alpha=Zero:One"],
        )
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Blend PinLight", "2"],
            ["-", "pos-only.vert.cg", "transparent-zero.frag.cg"],
        )
        self.assertNotIn(("Sprites/Sprite Color FX/Sprite Color Blend Dodge", "0"), by_key)
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Blend Dodge", "1"],
            ["-", "unlit-tex-vcolor.vert.cg", "sprites-dodge.frag.cg",
             "blend=One:OneMinusSrcColor blend_alpha=Zero:One"],
        )
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Blend Dodge", "2"],
            ["-", "pos-only.vert.cg", "transparent-zero.frag.cg"],
        )
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Shift Radial", "0"],
            ["-", "unlit-tex-vcolor.vert.cg", "sprite-shift-radial.frag.cg"],
        )
        self.assertEqual(
            by_key["Sprites/Sprite Color FX/Sprite Color Shift Radial", "1"],
            ["-", "pos-only.vert.cg", "transparent-zero.frag.cg"],
        )
        self.assertEqual(
            by_key["Particles/Priority Alpha Blended", "0"],
            ["-", "unlit-tex-vcolor.vert.cg", "particles-alpha-blended.frag.cg"],
        )
        self.assertEqual(
            by_key["Particles/Priority Additive (Soft)", "0"],
            ["-", "unlit-tex-vcolor.vert.cg", "sprites-dodge.frag.cg"],
        )
        self.assertEqual(
            by_key["Sprites/DodgeTest", "0"],
            ["-", "unlit-tex-vcolor.vert.cg", "sprites-dodge.frag.cg"],
        )

        # Toon/Cutoff* ForwardAdd (pass 1) must use dedicated toon-add.frag.cg (not Standard forward-add).
        for toon_shader in ("Toon/Cutoff", "Toon/Cutoff with Emission", "Toon/Cutoff with Emission Backface"):
            self.assertEqual(
                by_key[toon_shader, "1"],
                ["-", "forward-add.vert.cg", "toon-add.frag.cg"],
                toon_shader,
            )

        # Toon/Cutoff*, toon-add.frag.cg: DXBC-matched wrapped NdotL ramp, _ShadowColor.a, 0.20 scale, no clamp >= 1.0.
        for name in ("toon-fwd.frag.cg", "toon-emit-fwd.frag.cg", "toon-add.frag.cg"):
            src = (cg / name).read_text()
            self.assertNotIn("clamp((half)_ShadowSharpness, half(1.0)", src)
            self.assertIn("max((half)_ShadowSharpness, half(0.0))", src)
            self.assertIn("abs(s) * (half)_ShadowColor.a", src)
            self.assertIn("half(0.20)", src)
            self.assertIn("HAS_unity_FogParams", src)
        self.assertIn("(half3)_Color.rgb", (cg / "toon-emit-fwd.frag.cg").read_text())

        toon_add = (cg / "toon-add.frag.cg").read_text()
        self.assertIn("#ifdef HAS__Cutoff\n    clip(tex.a - (half)_Cutoff);", toon_add)
        self.assertLess(toon_add.index("tex2D(_LightTexture0, lcoord.xy).a"), toon_add.index("clip(tex.a - (half)_Cutoff)"))
        self.assertLess(toon_add.index("tex2Dproj(_LightTexture0, safe_cookie_proj).a"), toon_add.index("clip(tex.a - (half)_Cutoff)"))
        self.assertIn("dot(wnormal.xyz, (half3)ldir) * half(0.5) + half(0.5)", toon_add)
        self.assertNotIn("color.rgb", toon_add)

        # StylizedWater/Desktop base pass must support fragment-stage FOG_* via wpos.w (c.w) + unity_FogParams.
        sw_base = (cg / "stylized-water.frag.cg").read_text()
        self.assertIn("float4 wpos : TEXCOORD3,", sw_base)
        self.assertIn("HAS_unity_FogParams", sw_base)
        self.assertIn("HAS_unity_FogColor", sw_base)

        # Sprite Color Shift Radial DXBC parity: premultiply RGB by averaged channel alpha (no extra color.a).
        shift_src = (cg / "sprite-shift-radial.frag.cg").read_text()
        self.assertIn("* half(0.333)", shift_src)
        self.assertIn(") * alpha;", shift_src)
        self.assertNotIn("* color.a", shift_src)

        # FrostedGlass must stay low-contrast foggy condensation, not opaque alpha=1.0 or marbled white frost.
        frost_src = (cg / "frosted-glass.frag.cg").read_text()
        self.assertNotIn("_FrostIntensity * 1.5 * frost.a + 0.18", frost_src)
        self.assertNotIn("frost.rgb, half(0.5)", frost_src)

        # Reversed-Z linear eye-space depth (c.w, not c.z) across lit/toon vertex shaders.
        for vs_name in ("standard-fwd.vert.cg", "forward-add.vert.cg", "forward-lit.vert.cg", "toon-fwd.vert.cg"):
            vs_src = (cg / vs_name).read_text()
            self.assertNotIn("c.z * u_PerCamera.unity_FogParams", vs_src, vs_name)
            self.assertIn("c.w * u_PerCamera.unity_FogParams", vs_src, vs_name)

        # Premultiplied alpha on Sprites/DodgeTest & Priority Additive (Soft).
        self.assertIn("c.rgb *= c.a;", (cg / "sprites-dodge.frag.cg").read_text())
        self.assertIn("half(2.0)", (cg / "particles-alpha-blended.frag.cg").read_text())

        compiler = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        cpp = shutil.which("cpp")
        extra_variants = [
            ("forward-add.vert.cg", "DIRECTIONAL_COOKIE HAS_unity_MatrixVP HAS_unity_WorldToLight"),
            ("forward-add.vert.cg", "RADICAL_RIGID_VS DIRECTIONAL_COOKIE HAS_unity_MatrixVP HAS_unity_WorldToLight"),
            ("forward-add.frag.cg", "DIRECTIONAL_COOKIE HAS__LightColor0 HAS__Color"),
            ("forward-add.frag.cg", "DIRECTIONAL_COOKIE _ALPHATEST_ON FOG_EXP2 HAS__Cutoff HAS__LightColor0 HAS__Color HAS_unity_FogParams"),
            ("toon-add.frag.cg", "POINT HAS__Cutoff HAS__Color HAS__ShadowThreshold HAS__ShadowColor HAS__ShadowSharpness HAS__LightColor0"),
            ("toon-add.frag.cg", "SPOT HAS__Cutoff HAS__Color HAS__ShadowThreshold HAS__ShadowColor HAS__ShadowSharpness HAS__LightColor0"),
            ("toon-add.frag.cg", "DIRECTIONAL HAS__Cutoff HAS__Color HAS__ShadowThreshold HAS__ShadowColor HAS__ShadowSharpness HAS__LightColor0"),
            ("toon-add.frag.cg", "DIRECTIONAL_COOKIE FOG_EXP2 HAS__Cutoff HAS__Color HAS__ShadowThreshold HAS__ShadowColor HAS__ShadowSharpness HAS__LightColor0"),
            ("toon-add.frag.cg", "DIRECTIONAL_COOKIE FOG_EXP2 HAS__Cutoff HAS__Color HAS__ShadowThreshold HAS__ShadowColor HAS__ShadowSharpness HAS__LightColor0 HAS_unity_FogParams"),
            ("forward-lit.vert.cg", "DIRECTIONAL LIGHTPROBE_SH FOG_EXP2 HAS_unity_MatrixVP"),
            ("stylized-water.frag.cg", "DIRECTIONAL _LIGHTING_ON _SECONDARY_WAVES_ON FOG_EXP2 HAS__WaterColor HAS__WaterShallowColor HAS__LightColor0 HAS__WorldSpaceLightPos0 HAS_unity_FogColor HAS_unity_FogParams"),
            ("stylized-water.frag.cg", "DIRECTIONAL FOG_LINEAR HAS__WaterColor HAS__LightColor0 HAS_unity_FogColor HAS_unity_FogParams"),
            ("stylized-water.frag.cg", "DIRECTIONAL HAS__WaterColor HAS__LightColor0"),
            ("standard-fwd.vert.cg", "DIRECTIONAL FOG_EXP2 HAS_unity_MatrixVP HAS_unity_FogParams"),
            ("standard-fwd.frag.cg", "DIRECTIONAL FOG_EXP2 HAS__Color HAS__LightColor0 HAS_unity_FogParams HAS_unity_FogColor"),
            ("standard-fwd.frag.cg", "DIRECTIONAL LIGHTMAP_ON FOG_EXP2 HAS__Color HAS__LightColor0 HAS_unity_FogParams HAS_unity_FogColor HAS_unity_Lightmap_HDR"),
            ("toon-fwd.vert.cg", "DIRECTIONAL FOG_EXP2 HAS_unity_MatrixVP HAS_unity_FogParams"),
            ("toon-fwd.frag.cg", "DIRECTIONAL FOG_EXP2 HAS__Color HAS__LightColor0 HAS__ShadowColor HAS__ShadowThreshold HAS__ShadowSharpness HAS_unity_FogParams HAS_unity_FogColor"),
            ("toon-emit-fwd.frag.cg", "DIRECTIONAL FOG_EXP2 HAS__Color HAS__LightColor0 HAS__ShadowColor HAS__ShadowThreshold HAS__ShadowSharpness HAS__Emission HAS_unity_FogParams HAS_unity_FogColor"),
            ("frosted-glass.frag.cg", "HAS__FrostColor HAS__FrostIntensity"),
            ("sprites-dodge.frag.cg", "HAS__Strength"),
            ("sprites-dodge.frag.cg", "ETC1_EXTERNAL_ALPHA"),
            ("particles-alpha-blended.frag.cg", "HAS__TintColor"),
            ("particles-alpha-blended.frag.cg", ""),
            ("sprite-pinlight.frag.cg", "HAS__Strength"),
            ("sprite-shift-radial.frag.cg", "HAS__Strength HAS__NoiseAmount HAS__NoiseSpeed HAS__Time"),
            ("unlit-tex-vcolor.vert.cg", "HAS_unity_MatrixVP HAS__FrostTex_ST"),
        ]
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            for name, flags in extra_variants:
                arguments = ["-D" + flag for flag in flags.split()]
                if compiler:
                    profile = "sce_vp_psp2" if ".vert." in name else "sce_fp_psp2"
                    cmd = [compiler, "-W1", "-profile", profile, *arguments,
                           "-o", str(Path(tmp) / "out.gxp"), str(cg / name)]
                elif cpp:
                    cmd = [cpp, "-P", *arguments, str(cg / name)]
                else:
                    continue
                result = subprocess.run(cmd, capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, name + " " + flags + result.stderr)
                if compiler:
                    self.assertNotRegex(result.stdout + result.stderr, r"(?i)\bwarning\b|D5202", name + " " + flags)
                    blob = (Path(tmp) / "out.gxp").read_bytes()
                    params = list(self.gxp_parameters(blob))
                    samplers = {p for p, kind, *_ in params if kind & 15 == 2}
                    uniforms = {p for p, kind, *_ in params if kind & 15 == 1}
                    if name == "forward-add.vert.cg" and "DIRECTIONAL_COOKIE" in flags:
                        self.assertIn(b"unity_WorldToLight", uniforms)
                    elif name == "forward-add.frag.cg" and "DIRECTIONAL_COOKIE" in flags:
                        self.assertIn(b"_LightTexture0", samplers)
                    elif name == "toon-add.frag.cg":
                        expected_samplers = {b"_MainTex", b"_LightTexture0"} if ("SPOT" in flags.split() or "DIRECTIONAL_COOKIE" in flags.split()) else {b"_MainTex"}
                        self.assertEqual(samplers, expected_samplers, flags)
                        for u in (b"_Cutoff", b"_Color", b"_ShadowThreshold", b"_ShadowColor", b"_ShadowSharpness", b"_LightColor0"):
                            self.assertIn(u, uniforms, flags)
                        self.assertEqual(b"unity_FogParams" in uniforms, "HAS_unity_FogParams" in flags.split(), flags)
                    elif name == "stylized-water.frag.cg":
                        has_fog_mode = any(k in flags.split() for k in ("FOG_LINEAR", "FOG_EXP", "FOG_EXP2"))
                        self.assertEqual(b"unity_FogColor" in uniforms, has_fog_mode and "HAS_unity_FogColor" in flags.split(), flags)
                        self.assertEqual(b"unity_FogParams" in uniforms, has_fog_mode and "HAS_unity_FogParams" in flags.split() and "HAS_unity_FogColor" in flags.split(), flags)
                    elif name == "standard-fwd.frag.cg" and "HAS_unity_FogParams" in flags:
                        self.assertIn(b"unity_FogParams", uniforms)
                        self.assertIn(b"unity_FogColor", uniforms)
                    elif name == "toon-fwd.frag.cg":
                        for u in (b"_ShadowColor", b"_ShadowThreshold", b"_ShadowSharpness", b"unity_FogParams", b"unity_FogColor"):
                            self.assertIn(u, uniforms)
                    elif name == "particles-alpha-blended.frag.cg":
                        self.assertEqual(samplers, {b"_MainTex"})
                        self.assertEqual(b"_TintColor" in uniforms, "HAS__TintColor" in flags)
                    elif name == "sprite-shift-radial.frag.cg":
                        self.assertEqual(samplers, {b"_MainTex"})
                        for u in (b"_Strength", b"_NoiseAmount", b"_NoiseSpeed", b"_Time"):
                            self.assertIn(u, uniforms)

    def test_pack_validates(self):
        radical = locate.radical(needs=("pipeline", "vita_target"), exe=False)
        env = dict(os.environ, RADICAL_ROOT=str(radical))
        proc = subprocess.run(
            [sys.executable, "-I", str(radical / "tools/recovered/pack.py"), str(ROOT / "recovered")],
            capture_output=True,
            text=True,
            env=env,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, msg=proc.stdout + proc.stderr)
        self.assertIn("signalis:", proc.stdout)
        self.assertIn("Steam build 20243420", proc.stdout)
        self.assertIn("SGNL00001", proc.stdout)
        self.assertIn("cg-programs.txt", proc.stdout)
        self.assertIn("navmesh", proc.stdout)
        self.assertIn("FmodCompat:", proc.stdout)


if __name__ == "__main__":
    unittest.main()
