"""Room-load regression checks for the offline pass and its C# 5 helpers."""

import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tempfile
import unittest

from test_fmod_export import UNITY_STUBS_CS, _find_csc

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"
RECOVERED = WORK / "recovered"
DUMP = RECOVERED / "bin/RecoveredRepairs/ILDump.exe"


def dump(assembly, *methods):
    command = [str(DUMP), str(RECOVERED / "il" / (assembly + ".dll")), *methods]
    return subprocess.run(
        command if os.name == "nt" else ["mono", *command],
        capture_output=True, text=True, check=True,
    ).stdout


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class RepairedMethods(unittest.TestCase):
    def test_dialogue_tween_retains_random_id_and_reads_typed_options(self):
        for name in ("GenerateID", "Launch"):
            body = dump("Assembly-CSharp", "DialogueriTween::" + name + "(")
            self.assertNotIn("__Rewind::", body)
            self.assertIn("UnityEngine.Random::Range(System.Int32,System.Int32)", body)
            self.assertIn("ldelema System.Char", body)
            self.assertIn("ldc.i4.s 15", body)
        self.assertIn("AddComponent<DialogueriTween>", body)
        args = dump("Assembly-CSharp", "DialogueriTween::RetrieveArgs()")
        self.assertNotIn("__Rewind::Opaque", args)
        for name, value in (("time", "Single"), ("delay", "Single"),
                            ("isLocal", "Boolean"), ("useRealTime", "Boolean")):
            self.assertIn(f"ldsfld System.{value} DialogueriTween/Defaults::{name}", args)
            self.assertIn(f"stfld System.{value} DialogueriTween::{name}", args)
        self.assertIn("DialogueriTween::GetEasingFunction()", args)

    def test_tile_rotation_replacement_uses_three_quarter_turns(self):
        # The browser leaves this body to BootFixes. Check the implementation
        # without relying on any instructions from the original declaration.
        body = dump("Assembly-CSharp", "Rotorz.Tile.OrientationUtility::HasRotationalSymmetry(")
        self.assertEqual(body.count("OrientationUtility::RotateClockwise("), 3)
        self.assertNotIn("__Rewind::", body)
        self.assertLess(len(body.splitlines()), 40)

    def test_interaction_icon_preserves_rgba_through_cursor_and_prompt_fades(self):
        body = dump("Assembly-CSharp", "InteractionTypeIcon::Update()")
        for invalid in ("__Rewind::", "UnityEngine.Rect::.ctor", "cpblk"):
            self.assertNotIn(invalid, body)
        for name, count in (("Graphic::set_color", 20), ("Color::Lerp", 11),
                            ("Mathf::MoveTowards", 3), ("Image::set_sprite", 3)):
            self.assertEqual(body.count(name + "("), count, name)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
        self.assertEqual(code.count("ldfld UnityEngine.Color InteractionTypeIcon::clear stloc V31"), 2)
        self.assertIn("ldloc V42 stloc V33", code)
        self.assertIn("ldloc V31 stloc V33 ldloc V32 ldloc V33 callvirt System.Void UnityEngine.UI.Graphic::set_color", code)
        fades = re.findall(r"Color::Lerp\([^)]+\) stloc V47 ldloc V\d+ ldloc V47 "
                           r"callvirt System.Void UnityEngine.UI.Graphic::set_color", code)
        self.assertEqual(len(fades), 6)

    def test_rvo_bias_uses_both_desired_velocity_components(self):
        body = dump("AstarPathfindingProject", "Pathfinding.RVO.Sampled.Agent::CalculateVelocity(")
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "")
        self.assertRegex(
            code, r"ldarg\.0 ldfld UnityEngine\.Vector2 Pathfinding\.RVO\.Sampled\.Agent::desiredVelocity "
                  r"stloc(?:\.s)? (V\d+) .*ldelema Pathfinding\.RVO\.Sampled\.Agent/VO "
                  r"ldloc(?:\.s)? \1 ldloca(?:\.s)? V\d+ call UnityEngine\.Vector2 "
                  r"Pathfinding\.RVO\.Sampled\.Agent/VO::Gradient\(",
        )

    def test_funnel_visits_every_edge_up_to_the_integer_end_index(self):
        body = dump("AstarPathfindingProject", "Pathfinding.Funnel::ConstructFunnelPortals(")
        self.assertNotIn("BitConverter::", body)
        self.assertIn("Pathfinding.GraphNode::GetPortal(", body)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "")
        self.assertRegex(
            code, r"ldc.i4.1 add stloc(?:\.s)? (V\d+) .*"
                  r"ldloc(?:\.s)? \1 ldarga(?:\.s)? part ldfld System.Int32 "
                  r"Pathfinding.Funnel/PathPart::endIndex clt brtrue(?:\.s)? IL_\w+",
        )

    def test_grading_keeps_lut_cache_and_converts_stops_to_linear_exposure(self):
        body = dump("Assembly-CSharp", "ColorGradingComponent::Prepare(")
        self.assertNotIn("__Rewind::", body)
        self.assertIn("ColorGradingModel::get_isDirty()", body)
        self.assertIn("ColorGradingComponent::GenerateLut()", body)
        self.assertIn('ldstr "COLOR_GRADING"', body)
        self.assertIn("Uniforms::_LogLut", body)
        self.assertIn("Material::SetTexture(", body)
        exposure = body.split("Uniforms::_ExposureEV")[-1]
        self.assertIn("Uniforms::_ExposureEV", body)
        self.assertRegex(re.sub(r"\s+IL_\w+: ", " ", exposure),
                         r"ldc.r4 2 ldloca(?:.s)? .*Settings::basic .*BasicSettings::postExposure "
                         r"call System.Single UnityEngine.Mathf::Pow\(System.Single,System.Single\) "
                         r"callvirt System.Void UnityEngine.Material::SetFloat\(System.Int32,System.Single\) ret")

    def test_mesh_channels_preserve_access_checks_and_cast_native_array(self):
        body = dump("UnityEngine.CoreModule", "UnityEngine.Mesh::GetAllocArrayFromChannel(VertexAttribute,")
        self.assertNotIn("__Rewind::", body)
        checks, result = body.split("::GetAllocArrayFromChannelImpl(")
        for op in ("::get_canAccess()", "::PrintErrorCantAccessChannel(", "::HasVertexAttribute(", "newarr T"):
            self.assertIn(op, checks)
        code = re.sub(r"\s+IL_\w+: ", " ", result).replace(" nop", "")
        self.assertIn("stloc.2 ldloc.2 ldnull ceq brtrue", code)
        self.assertIn("ldloc.2 isinst T[] stloc.0 ldloc.0 ret", code)

    def test_decal_set_keeps_collections_and_initialization(self):
        body = dump("ch.sycoforge.Decal", "ch.sycoforge.Decal.DecalSet::.ctor()")
        self.assertNotIn("__Rewind::", body)
        self.assertNotIn("__store2", body)
        setup, finish = body.split("DecalSet::Initialize()")
        self.assertIn("call System.Void System.Object::.ctor()", setup)
        self.assertEqual([line.split("::")[-1] for line in setup.splitlines() if "stfld " in line],
                         ["sceneDecals", "techGroupedDecals", "flagsGroupedDecals", "empty"])
        self.assertIn("ret", finish)

    def test_controller_template_ctor_and_special_element_mapping(self):
        body = dump("Rewired_Core",
                    "Rewired.ControllerTemplate::.ctor(iHjuSiZpHAsmKbJhaDVJbfWZWjt)",
                    "Rewired.Data.Mapping.HardwareJoystickTemplateMap/SpecialElementEntry::KlhgnhXplPACQcyFQECCfzOgSGLu")
        self.assertNotIn("__Rewind::", body)
        self.assertNotIn("TinyJson.JsonParser", body)
        self.assertIn("__RadicalParseJsonInt", body)
        ctor_body = body.split("== Rewired.Data.Mapping.HardwareJoystickTemplateMap/SpecialElementEntry::", 1)[0]
        self.assertIn("IControllerTemplateMapSpecialElement_Internal::GetMapping<", ctor_body)
        self.assertNotIn("SpecialElementEntry::KlhgnhXplPACQcyFQECCfzOgSGLu", ctor_body)
        for cls in ("ControllerTemplateThumbStickMapping", "ControllerTemplateDPadMapping",
                    "ControllerTemplateStickMapping", "ControllerTemplateThrottleMapping",
                    "ControllerTemplateHatMapping", "ControllerTemplateYokeMapping",
                    "ControllerTemplateStick6DMapping"):
            self.assertIn(cls, body)
        self.assertIn("IControllerTemplateElementIdentifier_Editor::get_scriptingName()", body)
        self.assertIn("IControllerTemplateElementIdentifier_Editor::get_alternateScriptingName()", body)

    def test_axis_calibration_no_float_bitcast(self):
        body = dump("Rewired_Core",
                    "Rewired.AxisCalibration::CreateDefaultHardwareCalibration(AxisCalibrationData)",
                    "Rewired.CalibrationMap::.ctor(AxisCalibrationData[])")
        self.assertNotIn("ldind.i4", body)
        self.assertNotIn("ldobj System.Int32", body)
        self.assertNotIn("conv.r4", body)
        self.assertNotIn("GetUninitializedObject", body)
        self.assertIn("AxisCalibrationInfo::set_deadZone(System.Single)", body)
        self.assertIn("AxisCalibrationInfo::set_max(System.Single)", body)
        self.assertIn("newobj System.Void Rewired.AxisCalibration::.ctor(Rewired.AxisCalibrationData)", body)

    def test_decal_render_targets_keep_enumerator_and_full_identifiers(self):
        body = dump("ch.sycoforge.Decal", "DecalBufferGroup::GetRenderTargets(")
        iterator = "System.Collections.Generic.List`1/Enumerator<UnityEngine.Rendering.BuiltinRenderTextureType>"
        self.assertIn("local V2: " + iterator, body)
        self.assertIn("handler Finally", body)
        self.assertIn("::Sort(", body)
        self.assertIn("System.IDisposable::Dispose()", body)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "")
        self.assertIn("::GetEnumerator() stloc.2 ldloca.s V2 call System.Boolean " + iterator + "::MoveNext()", code)
        self.assertIn("ldloc V4 ldloca V2 call !0 " + iterator + "::get_Current() "
                      "call UnityEngine.Rendering.RenderTargetIdentifier "
                      "UnityEngine.Rendering.RenderTargetIdentifier::op_Implicit(UnityEngine.Rendering.BuiltinRenderTextureType) "
                      "callvirt System.Void System.Collections.Generic.List`1<UnityEngine.Rendering.RenderTargetIdentifier>::Add(!0)", code)
        self.assertNotIn("::m_NameID", body)

    def test_tmp_case_styles_apply_before_glyph_measurement(self):
        assembly = "Assembly-CSharp-firstpass"
        for renderer in ("TextMeshPro", "TextMeshProUGUI"):
            body = dump(assembly, f"TMPro.{renderer}::GenerateTextMesh()")
            self.assertIn("TMP_Text::__RadicalGenerateMesh(", body)
        mesh = dump(assembly, "TMPro.TMP_Text::__RadicalGenerateMesh(")
        self.assertNotIn("stfld System.String TMPro.TMP_Text::m_text", mesh)
        chars = mesh.split("String::get_Chars(", 1)[1].split("stelem.i4", 1)[0]
        for flag, method in ((16, "ToUpperInvariant"), (8, "ToLowerInvariant")):
            self.assertRegex(chars, rf"::m_fontStyle\s+IL_\w+: ldc.i4 {flag}\s+IL_\w+: and"
                                    rf"\s+IL_\w+: brfalse IL_\w+\s+IL_\w+: ldloc (V\d+)"
                                    rf"\s+IL_\w+: call System.Char System.Char::{method}\(System.Char\)"
                                    rf"\s+IL_\w+: stloc \1\b")
        self.assertLess(mesh.index("stelem.i4"), mesh.index("TMP_Text::__RadicalResolveGlyph("))

    def test_tmp_spacing_used_in_wrap_measurement_and_placement(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        code = re.sub(r"\s+IL_\w+: ", " ", mesh)
        gap = re.search(r"::m_characterSpacing ldloc (V\d+) mul stloc (V\d+)", code)
        self.assertIsNotNone(gap)
        _, spacing = gap.groups()
        before, measure, placement = code.split("::xAdvance ")
        self.assertRegex(placement, rf"ldloc V\d+ mul ldloc {spacing} add add")
        carry = re.search(rf"ldloc {spacing} stloc (V\d+)", measure)
        self.assertIsNotNone(carry)
        # A new line has no leading gap, whether explicit or wrapped.
        self.assertIn(f"ldc.r4 0 stloc {carry[1]} ", before)
        self.assertIn(f"ldc.r4 0 stloc {carry[1]} ", measure)
        self.assertEqual(measure.count(f"ldloc {carry[1]} add "), 2)

    def test_tmp_typewriter_counts_hidden_lines_and_caps_mesh(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        code = re.sub(r"\s+IL_\w+: ", " ", mesh)
        # Both limits skip the same quad increment, without ending measurement.
        limits = re.search(r"ldloc (V\d+) ldarg.0 ldfld System.Int32 TMPro.TMP_Text::m_maxVisibleLines "
                           r"bge (IL_\w+) ldloc (V\d+) ldarg.0 ldfld System.Int32 "
                           r"TMPro.TMP_Text::m_maxVisibleCharacters bge \2 ", code)
        self.assertIsNotNone(limits)
        lines, skip, index = limits.groups()
        self.assertIn(f"{skip}: ldloc {index}", mesh)
        # Publishing after Clear covers zero visible quads and empty strings.
        counts = code.rsplit("UnityEngine.Mesh::Clear()", 1)[1]
        self.assertIn(f"TMP_TextInfo::characterCount ldloc {lines} stfld System.Int32 "
                      "TMPro.TMP_TextInfo::lineCount", counts)

    def test_tmp_page_selection_and_blank_cover_count(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        select = mesh.index("TmpMarkup::SelectPage(")
        self.assertIn("::m_pageToDisplay", mesh[:select])
        self.assertIn("::m_overflowMode", mesh[:select])
        self.assertLess(mesh.index("TmpMarkup::PageBreaks("), mesh.index("TmpMarkup::Tag("))
        self.assertLess(mesh.index("::m_enableWordWrapping"), select)
        self.assertLess(select, mesh.index("TmpMarkup::AlignmentAt("))
        self.assertIn("TmpMarkup::IsTagStart(", mesh)
        self.assertNotIn("stfld System.String TMPro.TMP_Text::m_text", mesh)
        self.assertLess(mesh.rindex("UnityEngine.Mesh::Clear()"), mesh.index("TMP_TextInfo::pageCount"))

    def test_tmp_wrap_restores_measurement_at_space(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        code = re.sub(r"\s+IL_\w+: ", " ", mesh)
        wrap = code.split("::m_enableWordWrapping ", 1)[1].split("::m_maxVisibleLines", 1)[0]
        snapshot = re.search(r"ldc.i4 32 bne.un IL_\w+ " + r"ldloc (V\d+) stloc (V\d+) " * 3, wrap)
        self.assertIsNotNone(snapshot)
        # The delimiter is valid only on this line. Restore the position, width
        # and quad count before remeasuring a word moved to the next line.
        index, at, width, saved_width, quads, saved_quads = snapshot.groups()
        self.assertRegex(wrap, rf"ldloc {at} ldloc V\d+ ldloc V\d+ ldelem.i4 ble IL_\w+ "
                               rf"ldloc {at} stloc {index} ldloc {saved_width} stloc {width} "
                               rf"ldloc {saved_quads} stloc {quads} br IL_\w+")

    def test_tmp_named_style_and_font_spacing(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        code = re.sub(r"\s+IL_\w+: ", " ", mesh)
        self.assertRegex(code, r"::m_lineSpacing add ldloc V\d+ mul stloc V\d+")
        gap = re.search(r"::m_wordSpacing ldloc V\d+ mul stloc (V\d+)", code)
        self.assertIsNotNone(gap)
        self.assertIn("FaceInfo::TabWidth", code)
        tags, rest = code.split("TMP_Text::__RadicalResolveGlyph(", 1)
        measure, place = rest.split("TmpMarkup::SelectPage(", 1)
        for operation in ("TmpMarkup::Tag(", "TMP_StyleSheet::GetStyle(", "TMP_Style::get_styleOpeningDefinition(",
                          "TmpMarkup::Style("):
            self.assertIn(operation, tags)
        self.assertIn("TmpMarkup::ColorAt(", place)
        for part in (measure, place):
            self.assertIn(f"ldloc {gap[1]} add stloc", part)
        self.assertEqual(code.count("TmpMarkup::NextTab("), 2)
        self.assertIn("TMP_FontAsset::tabSize", code)
        self.assertEqual(code.count("TmpMarkup::CellAt("), 2)

    def test_tmp_position_before_measurement_and_drawing(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        code = re.sub(r"\s+IL_\w+: ", " ", mesh)
        measure, draw = code.split("TmpMarkup::SelectPage(", 1)
        # Measurement drops pending letter spacing. Emission adds the aligned origin.
        call = r"TmpMarkup::TryPosition\([^)]*\) brfalse IL_\w+ ldloc V\d+ "
        self.assertRegex(measure, call + r"stloc V\d+ ldc.r4 0 stloc V\d+")
        self.assertRegex(draw, call + r"ldloc V\d+ add stloc V\d+")

    def test_tmp_multifont_fallback_and_update_material_guards(self):
        mesh = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalGenerateMesh(")
        for needle in (
            "TmpMarkup::FontAt(",
            "TMP_Text::__RadicalResolveGlyph(",
            "TmpMarkup::IsInvisibleGlyph(",
            "TmpMarkup::IsCjkBreak(",
            "TmpMarkup::BuildSubmeshTriangles(",
            "UnityEngine.Mesh::set_subMeshCount(",
            "UnityEngine.Mesh::SetTriangles(",
            "TMP_Text::__RadicalApplyMaterials(",
        ):
            self.assertIn(needle, mesh)
        resolve = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalResolveGlyph(")
        self.assertIn("TMP_Text::__RadicalLoadFont(", resolve)
        self.assertIn("TMP_Text::__RadicalSearchFallbacks(", resolve)
        self.assertIn("TMP_FontAsset::fallbackFontAssets", resolve)
        self.assertIn("TMP_Settings::get_fallbackFontAssets()", resolve)
        load_font = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalLoadFont(")
        self.assertIn("TMP_Settings::get_defaultFontAssetPath()", load_font)
        self.assertIn("UnityEngine.Resources::Load(", load_font)
        apply_mats = dump("Assembly-CSharp-firstpass", "TMPro.TMP_Text::__RadicalApplyMaterials(")
        self.assertIn("CanvasRenderer::SetTexture(", apply_mats)
        self.assertIn("CanvasRenderer::set_materialCount(", apply_mats)
        self.assertIn("CanvasRenderer::SetMaterial(UnityEngine.Material,System.Int32)", apply_mats)
        self.assertIn("Renderer::set_sharedMaterials(", apply_mats)
        for renderer in ("TextMeshProUGUI", "TextMeshPro"):
            um = dump("Assembly-CSharp-firstpass", f"TMPro.{renderer}::UpdateMaterial()")
            self.assertIn("TMP_Text::__radicalCustomMats", um)
            self.assertIn("TMP_Text::__RadicalApplyMaterials(", um)

    def branch_target(self, body, hook):
        branch = re.search(r"brtrue(?:\.s)? (IL_[0-9a-f]+)", body.split(hook, 1)[1])
        self.assertIsNotNone(branch)
        return body.split(branch[1] + ": ", 1)[1]

    def test_enemy_update_pause_and_sight_cache(self):
        update = dump("Assembly-CSharp", "EnemyController::Update()")
        self.assertRegex(update, r"IL_0000: call .*VitaRuntime::IsVita\(\)\s+IL_\w+: brfalse (IL_\w+)\s+"
                                 r"IL_\w+: call .*Time::get_timeScale\(\)\s+IL_\w+: ldc.r4 0\s+"
                                 r"IL_\w+: bne.un \1\s+IL_\w+: ret\s+\1:")
        sight = dump("Assembly-CSharp", "EnemyController::LOS()")
        self.assertIn("LOS()  returns System.Boolean", sight)
        self.assertEqual(sight.count("UnityEngine.Object::GetInstanceID()"), 1)
        self.assertLess(sight.index("VitaRuntime::IsVita"), sight.index("GetInstanceID"))
        cached, query = sight.split("Physics::Linecast(")
        self.assertRegex(cached, r"TrySight\(System.Int32,System.Boolean&\)\s+IL_\w+: brfalse IL_\w+"
                                 r"\s+IL_\w+: ldloc V\d+\s+IL_\w+: ret")
        self.assertEqual(query.count("VitaRuntime::StoreSight("), 1)
        disable = dump("Assembly-CSharp", "EnemyController::OnDisable()")
        self.assertLess(disable.index("VitaRuntime::ForgetSight"), disable.index("PlayerState::remove_FireGunEvent"))
        scene = dump("FmodCompat", "VitaRuntime::OnSceneLoaded(")
        self.assertIn("VitaRuntime::s_Sight", scene)
        self.assertIn("System.Array::Clear(", scene)

    def test_minimap_idle_keeps_tab_input_and_highlight(self):
        manager = dump("Assembly-CSharp", "PersistentMinimapManager::Update()")
        self.assertLess(manager.index("VitaRuntime::MapIdle"), manager.index("::setDoors("))
        target = self.branch_target(manager, "VitaRuntime::MapIdle")
        self.assertTrue(target.startswith("ldarg.0"))
        before_input, after_input = target.split("CharacterAction::tabRight", 1)
        self.assertIn("::discoveredFloorManagers", before_input)
        self.assertNotIn("Localizer::Get(", before_input)
        self.assertIn("CharacterAction::tabLeft", after_input)
        self.assertIn("SpriteRenderer::set_color", after_input)
        self.assertIn("::SetFloorIndicators()", manager[:-len(target)])
        camera = dump("Assembly-CSharp", "MinimapCamera::Update()")
        before, after = camera.split("VitaRuntime::CoordinatesUnchanged")
        self.assertEqual(before.count("Mathf::RoundToInt"), 2)
        self.assertIn("Transform::set_position", before)
        for operation in ("newarr System.Object", "String::Format", "TMP_Text::set_text", "TMP_Text::ForceMeshUpdate"):
            self.assertIn(operation, after)
        self.assertRegex(self.branch_target(camera, "CoordinatesUnchanged"), r"^nop\s+IL_\w+: ret")

    def test_radio_bars_and_wall_raycast_guards(self):
        bars = dump("Assembly-CSharp", "DuplicateBars::Update()").split("DuplicateBars::bars", 1)[0]
        self.assertIn("VitaRuntime::IsVita()", bars)
        self.assertRegex(bars, r"ldsfld System.Boolean RadioManager::tuner\s+IL_\w+: brtrue")
        self.assertRegex(bars, r"ldsfld System.Int32 InventoryBase::Screen\s+IL_\w+: ldc.i4.2\s+IL_\w+: beq")
        self.assertIn(": ret", bars)
        finder = dump("Assembly-CSharp", "ElsterFinder::Update()")
        self.assertLess(finder.index("VitaRuntime::ReuseWallCheck"), finder.index("Physics::Raycast("))
        target = self.branch_target(finder, "ReuseWallCheck")
        self.assertNotIn("Physics::Raycast", target)
        self.assertIn("ElsterFinder::assist", target)
        self.assertIn("ElsterFinder::flickerTimer", target)

    def test_half_rate_clocks_and_audio_pump(self):
        for owner in ("KolibriManager", "TimedTrailRenderer"):
            body = dump("Assembly-CSharp", owner + "::Update()")
            self.assertIn("VitaRuntime::IsVita()", body)
            self.assertEqual(body.count("VitaRuntime::HalfRate("), 1)
            self.assertIn(owner + "::__vitaTick", body)
            if owner == "KolibriManager":
                self.assertEqual(body.count("Time::get_deltaTime()"), 1)
                self.assertEqual(body.count("Time::get_unscaledDeltaTime()"), 1)
                self.assertIn("Time::get_unscaledTime()", body)
                self.assertIn("KolibriManager::damageTimer", body)
            else:
                self.assertLess(body.index("VitaRuntime::TrailHidden"), body.index("VitaRuntime::HalfRate"))
                self.assertIn("TimedTrailRenderer::Cameramain", body)
                self.assertIn("rTime::deltaTime", body)
        fmod = dump("FMODUnity", "RuntimeManager::Update()")
        self.assertRegex(fmod, r"ldc.i4.4\s+IL_\w+: call .*VitaRuntime::ShouldSkipPeriodic")
        self.assertRegex(fmod, r"ldc.i4.2\s+IL_\w+: call .*VitaRuntime::ShouldSkipPeriodic")
        em_tail = self.branch_target(fmod, "ShouldSkipPeriodic")
        self.assertRegex(em_tail, r"^ldc\.i4\.2\s+IL_\w+: call .*VitaRuntime::ShouldSkipPeriodic")
        self.assertIn("::UpdateActiveEmitter(", fmod[:fmod.index(em_tail)])
        self.assertIn("::set3DAttributes", em_tail)
        ov_tail = self.branch_target(em_tail, "ShouldSkipPeriodic")
        self.assertRegex(ov_tail, r"^call System\.Boolean Signalis\.VitaRuntime::IsVita\(\)\s+IL_\w+: brtrue(?:\.s)? ")
        self.assertNotIn("::set3DAttributes", ov_tail)
        upd_tail = self.branch_target(ov_tail, "VitaRuntime::IsVita")
        self.assertNotIn("overlayDrawer", upd_tail)
        self.assertEqual(upd_tail.count("FMOD.Studio.System::update()"), 1)
        self.assertGreater(ov_tail.count("FMOD.Studio.System::update()"), 0)
        self.assertEqual(ov_tail.count("FMOD.Studio.System::update()"), fmod.count("FMOD.Studio.System::update()"))

    def test_options_menu_load_restores_vita_scale_before_apply_settings(self):
        body = dump("Assembly-CSharp", "OptionsMenu::Load()")
        self.assertEqual(body.count("Signalis.VitaControls::OnOptionsLoaded("), 1)
        self.assertIn("OptionsMenu::ApplySettings()", body)
        self.assertLess(
            body.index("Signalis.VitaControls::OnOptionsLoaded("),
            body.index("OptionsMenu::ApplySettings()"),
        )

    def test_options_menu_fps_cap_and_vsync_hooks(self):
        toggle = dump("Assembly-CSharp", "OptionsMenu::ToggleFog()")
        self.assertIn("Signalis.VitaRuntime::IsVita()", toggle)
        self.assertIn("Signalis.VitaControls::ToggleVitaFpsCap(UnityEngine.Component)", toggle)
        self.assertLess(
            toggle.index("Signalis.VitaControls::ToggleVitaFpsCap("),
            toggle.index("FogMirrorManager::setFog("),
        )
        quality = dump("Assembly-CSharp", "OptionsMenu::ToggleMirrors()")
        self.assertIn("Signalis.VitaRuntime::IsVita()", quality)
        self.assertIn("Signalis.VitaControls::CycleVitaFogQuality(UnityEngine.Component,System.Int32)", quality)
        self.assertLess(
            quality.index("Signalis.VitaControls::CycleVitaFogQuality("),
            quality.index("FogMirrorManager::setMirrors("),
        )
        for method in ("OptionsHintBox::Update()", "OptionsHintBox::languageChanged("):
            hints = dump("Assembly-CSharp", method)
            self.assertEqual(hints.count("Localizer::Get(System.String)"), 2)
            self.assertEqual(hints.count("Signalis.VitaControls::FormatGraphicsHint(System.String,System.String)"), 2)
        refresh = dump("Assembly-CSharp", "OptionsMenu::refreshLabels()")
        self.assertIn("Signalis.VitaControls::RefreshVitaGraphicsLabels(UnityEngine.Component)", refresh)
        apply_il = dump("Assembly-CSharp", "OptionsMenu::ApplySettings()")
        self.assertIn("Signalis.VitaControls::ApplyVitaOptions(UnityEngine.Component)", apply_il)
        self.assertLess(
            apply_il.index("Signalis.VitaControls::ApplyVitaOptions("),
            apply_il.index("UnityEngine.QualitySettings::set_vSyncCount("),
        )
        set_fog = dump("Assembly-CSharp", "FogMirrorManager::setFog(")
        self.assertIn("Signalis.VitaRuntime::IsVita()", set_fog)
        hook = "Signalis.VitaRuntime::SetHeightFogActive(UnityEngine.GameObject,System.Boolean)"
        self.assertEqual(set_fog.count(hook), 1)
        self.assertLess(set_fog.index("FogMirrorManager::fogs"), set_fog.index(hook))
        self.assertLess(set_fog.index(hook), set_fog.index("FogMirrorManager::imposters"))
        fallback = "Signalis.VitaRuntime::SetFogImposterActive(UnityEngine.GameObject,System.Boolean)"
        self.assertEqual(set_fog.count(fallback), 1)
        self.assertLess(set_fog.index("FogMirrorManager::imposters"), set_fog.index(fallback))
        self.assertRegex(
            set_fog[:set_fog.index(fallback)],
            r"ldsfld System.Boolean FogMirrorManager::fogEnabled\s+IL_\w+: ldc\.i4\.0\s+"
            r"IL_\w+: ceq\s+IL_\w+: call System.Void $",
        )
        self.assertLess(
            set_fog.index("Signalis.VitaRuntime::IsVita()"),
            set_fog.index("stsfld System.Boolean FogMirrorManager::fogEnabled"),
        )
        self.assertRegex(
            set_fog[:set_fog.index("stsfld System.Boolean FogMirrorManager::fogEnabled")],
            r"ldc\.i4\.0\s+IL_\w+: starg",
        )
        set_fps = dump("Assembly-CSharp", "PlatformSpecificSettings/<SetFps>d__14::MoveNext()")
        self.assertIn("Signalis.VitaRuntime::IsVita()", set_fps)
        self.assertLess(
            set_fps.index("Signalis.VitaRuntime::IsVita()"),
            set_fps.index("UnityEngine.QualitySettings::set_vSyncCount("),
        )
        self.assertRegex(
            set_fps[:set_fps.index("UnityEngine.QualitySettings::set_vSyncCount(")],
            r"call System\.Boolean Signalis\.VitaRuntime::IsVita\(\)\s+IL_\w+: brfalse(?:\.s)? IL_\w+\s+IL_\w+: ldc\.i4\.0\s+IL_\w+: ret",
        )
        vsync_dis = dump("Assembly-CSharp-firstpass", "LlockhamIndustries.Misc.VSyncDisable::Start()")
        self.assertIn("Signalis.VitaRuntime::IsVita()", vsync_dis)
        self.assertLess(
            vsync_dis.index("Signalis.VitaRuntime::IsVita()"),
            vsync_dis.index("UnityEngine.QualitySettings::set_vSyncCount("),
        )
        for m in ("VitaRuntime::ApplyFpsCap(", "VitaRuntime::LoadAndApplyFpsCap(", "VitaRuntime::SaveAndApplyFpsCap("):
            il = dump("FmodCompat", m)
            for forbidden in ('ldstr "vSyncCount"', 'ldstr "targetFrameRate"', 'ldstr "PlayerPrefs"'):
                self.assertNotIn(forbidden, il)
        apply_fps = dump("FmodCompat", "VitaRuntime::ApplyFpsCap(")
        self.assertIn("UnityEngine.QualitySettings::set_vSyncCount(System.Int32)", apply_fps)
        self.assertIn("UnityEngine.Application::set_targetFrameRate(System.Int32)", apply_fps)

    def test_runtime_phase_isolation_and_unity_null_checks(self):
        body = dump("FmodCompat", "VitaRuntime::OptimizeScenePostFx(")
        for phase in ("behaviours", "cameras", "canvas rebind", "canvases", "shadows", "enemy IK",
                      "particles", "render textures", "enemy masks"):
            self.assertRegex(body, rf'ldstr "{phase}"\s+IL_\w+: ldloc[^\n]*\s+IL_\w+: call .*::WarnScenePhase')
        self.assertIn("::set_maxParticles", body)
        self.assertIn("CollisionModule::set_enabled", body)
        self.assertIn("RenderTexture::Release", body)
        self.assertNotIn("GetComponentInParent", dump("FmodCompat", "VitaRuntime::HasEnemyParent("))
        canvas_block = body.split("FindObjectsOfTypeAll<UnityEngine.Canvas>()")[1].split('ldstr "canvas rebind"')[0]
        self.assertIn("UnityEngine.Canvas::get_worldCamera()", canvas_block)
        self.assertIn("UnityEngine.Canvas::set_worldCamera(UnityEngine.Camera)", canvas_block)
        self.assertIn("UnityEngine.Object::op_Equality", canvas_block)
        self.assertIn("UnityEngine.Object::op_Inequality", canvas_block)
        self.assertNotIn('ldstr "worldCamera"', body)
        self.assertNotIn('ldstr "clearFlags"', dump("FmodCompat", "VitaRuntime::SetCameraClearFlagsDepth("))
        for mon_m in ("EnterSplitMode(", "RollbackSplitMutations(", "CollectUiCanvases(", "SyncMapOrder("):
            mon_il = dump("FmodCompat", "VitaRuntime/VitaCameraMonitor::" + mon_m)
            for prop in ("depth", "clearFlags", "worldCamera", "renderMode", "isRootCanvas", "scaleFactor"):
                self.assertNotIn(f'ldstr "{prop}"', mon_il)

    def test_enter_room_gates_door_gc_on_vita(self):
        enter = dump("Assembly-CSharp", "PlayerState::EnterRoom(")
        self.assertEqual(enter.count("Signalis.VitaRuntime::MaybeCollectOnEnterRoom()"), 1)
        self.assertNotIn("System.GC::Collect", enter)
        self.assertIn("PlayerState::currentRoom", enter)
        self.assertIn("PlayerState::EnteredRoomEvent", enter)
        self.assertIn("GlobalStats::Rtime", enter)
        helper = dump("FmodCompat", "VitaRuntime::MaybeCollectOnEnterRoom(")
        self.assertIn("Signalis.VitaRuntime::IsVita()", helper)
        self.assertIn('ldstr "SIGNALIS_VITA_DOOR_GC_MB"', helper)
        read_mem = dump("FmodCompat", "VitaRuntime::ReadManagedMemoryBytes(")
        self.assertIn("System.GC::GetTotalMemory(System.Boolean)", read_mem)
        invoke_gc = dump("FmodCompat", "VitaRuntime::InvokeGcCollect(")
        self.assertIn("System.GC::Collect()", invoke_gc)

    def test_fog_volume_and_shadow_camera_guarded_and_safe_on_vita(self):
        prologue = r"IL_0000: call System\.Boolean Signalis\.VitaRuntime::IsVita\(\)\s+IL_\w+: brfalse(?:\.s)? (IL_[0-9a-f]+)\s+IL_\w+: ret\s+\1:"
        for method in (
            "FogVolume::OnEnable()",
            "FogVolume::Update()",
            "FogVolume::OnWillRenderObject()",
            "ShadowCamera::OnEnable()",
            "ShadowCamera::Update()",
            "ShadowCamera::OnDisable()",
        ):
            with self.subTest(method=method):
                body = dump("Assembly-CSharp", method)
                self.assertRegex(body, prologue)
        # Verify unguarded FogVolume lifecycle hooks are null-safe when OnEnable returns early.
        fv_disable = dump("Assembly-CSharp", "FogVolume::OnDisable()")
        self.assertNotIn("call", fv_disable)
        self.assertIn("stfld FogVolumeLightManager FogVolume::m_lightManager", fv_disable)
        self.assertIn("stfld FogVolumePrimitiveManager FogVolume::m_primitiveManager", fv_disable)
        fv_late = dump("Assembly-CSharp", "FogVolume::LateUpdate()")
        self.assertNotIn("call", fv_late)
        self.assertIn("ret", fv_late)

    def test_optimize_scene_post_fx_avoids_behaviour_scan_and_duplicate_rt_query(self):
        opt = dump("FmodCompat", "VitaRuntime::OptimizeScenePostFx(")
        self.assertNotIn("FindObjectsOfTypeAll<UnityEngine.Behaviour>()", opt)
        self.assertIn("FindObjectsOfTypeAll<UnityEngine.MonoBehaviour>()", opt)
        self.assertLessEqual(opt.count("FindObjectsOfTypeAll<UnityEngine.RenderTexture>()"), 2)
        self.assertIn("VitaRuntime::ClassifyBehaviourType(", opt)
        rescan = dump("FmodCompat", "VitaRuntime/VitaCameraMonitor::Rescan(")
        self.assertNotIn("FindObjectsOfTypeAll<UnityEngine.Behaviour>()", rescan)
        self.assertIn("VitaRuntime::CollectAndDisablePixelPerfect(", rescan)

    def test_vita_setup_runs_after_game_initialization(self):
        methods = {"NoRotation": "Transform::set_rotation", "PixelPerfectRounding": "Transform::set_position",
                   "EnemyProceduralWalk": "IKSolver::IKPositionWeight"}
        bodies = dump("Assembly-CSharp", *(name + "::Start()" for name in methods))
        for name, operation in methods.items():
            with self.subTest(component=name):
                body = bodies.split("== " + name + "::Start()")[1].split("== ")[0]
                self.assertEqual(body.count("VitaRuntime::FinishVitaSetup"), 1)
                self.assertLess(body.rindex(operation), body.index("VitaRuntime::FinishVitaSetup"))
                flag = int(name == "EnemyProceduralWalk")
                self.assertRegex(body, rf"ldc\.i4\.{flag}\s+IL_\w+: call System.Void Signalis.VitaRuntime::FinishVitaSetup")

    def test_vita_footprints_guard_only_the_repeat(self):
        body = dump("Assembly-CSharp", "StepSoundClass::Update(")
        self.assertEqual(body.count("Signalis.VitaRuntime::IsVita()"), 1)
        self.assertEqual(body.count("Mathf::Repeat("), 5)
        first, repeat = body.split("Signalis.VitaRuntime::IsVita()")
        self.assertIn("StepSoundClass::createStepsOnGround", first)
        self.assertIn("ldlen", first)
        self.assertEqual(first.count("SpriteRenderer::set_color("), 6)
        branch = re.search(r"^\s+IL_\w+: brtrue (IL_\w+)\s+IL_\w+: br (IL_\w+)", repeat)
        self.assertIsNotNone(branch)
        self.assertIn(branch[1] + ": ret", repeat)
        self.assertRegex(first, branch[2] + r": (?:nop\s+IL_\w+: )?ldloc\.0\s+IL_\w+: ldlen")

    def test_vita_slides_reuse_position_reads(self):
        body = dump("Assembly-CSharp", "SlidingInventoryScreens::Update()")
        self.assertEqual(body.count("Transform::get_localPosition()"), 32)
        # The last mask shares interpolation and store blocks across tabs.
        self.assertEqual(body.count("Mathf::MoveTowards("), 30)
        self.assertEqual(body.count("VitaRuntime::SetSlidePosition("), 29)
        self.assertNotIn("Transform::set_localPosition(", body)
        self.assertEqual(len(re.findall(r"get_localPosition\(\)\s+IL_\w+: dup\s+IL_\w+: stloc", body)), 32)

    def test_base_input_module_lifecycle(self):
        for name in ("OnEnable", "OnDisable"):
            body = dump("UnityEngine.UI", "BaseInputModule::" + name + "()")
            self.assertNotIn("DeactivateModule", body)
            base = body.index("call System.Void UnityEngine.EventSystems.UIBehaviour::" + name)
            update = body.index("EventSystem::UpdateModules()")
            if name == "OnEnable":
                self.assertLess(base, body.index("GetComponent<UnityEngine.EventSystems.EventSystem>"))
                self.assertLess(body.index("stfld UnityEngine.EventSystems.EventSystem"), update)
            else:
                self.assertLess(update, base)

    def test_pattern_lock_press_and_release(self):
        body = dump("Assembly-CSharp", "LAB_PatternLock/<delayed>d__16::MoveNext()")
        self.assertNotIn("__Rewind::", body)
        self.assertEqual(body.count("UnityEngine.WaitForSeconds::.ctor("), 2)
        self.assertEqual(body.count("System.Boolean[,]::Set("), 2)
        self.assertEqual(body.count("System.Boolean[,]::Get("), 2)
        indices = re.findall(r"ldfld System.Int32 [^\s]+::(<(?:column|row)>5__\d)", body)
        self.assertEqual(indices, ["<column>5__3", "<row>5__2"] * 5)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "")
        # State 2 releases the same button before firing any solved event.
        release, rest = code.split("UnityEvent::Invoke()", 1)
        self.assertRegex(release, r"::busy .*?ldc.i4.0 call System.Void System.Boolean\[,\]::Set\(.*?::solved ")
        # State 1 plays a click, flips the current bit, updates the display, then checks the grid.
        click, press = rest.split("WaitForSeconds::.ctor", 1)
        self.assertRegex(click, r"::PlayOneShot\(.*?::states .*?Boolean\[,\]::Get\(.*?ldc.i4.0 ceq "
                                r"callvirt System.Void LAB_PatternLock::setButtonState\(.*?::checkSolution\(")
        self.assertRegex(press, r"::busy .*?Boolean\[,\]::Get\(.*?brtrue(?:\.s)? IL_\w+ .*?::busy .*?"
                                r"ldc.i4.1 call System.Void System.Boolean\[,\]::Set\(.*?WaitForSeconds::.ctor")

    def test_pattern_lock_display_and_solution(self):
        body = dump("Assembly-CSharp", "LAB_PatternLock::setButtonState(")
        self.assertNotIn("__Rewind::", body)
        self.assertIn("System.Boolean[,]::Set(System.Int32,System.Int32,System.Boolean)", body)
        self.assertIn("UnityEngine.MeshRenderer[,]::Get(System.Int32,System.Int32)", body)
        self.assertIn("UnityEngine.GameObject[,]::Get(System.Int32,System.Int32)", body)
        for name in ("::On", "::Off", "Renderer::set_material(", "GameObject::SetActive("):
            self.assertIn(name, body)
        check = dump("Assembly-CSharp", "LAB_PatternLock::checkSolution()")
        self.assertNotIn("__Rewind::", check)
        self.assertEqual(check.count("System.Boolean[,]::Get("), 2)
        self.assertEqual(re.findall(r"LAB_PatternLock::(states|solution|solved)\b", check),
                         ["states", "solution", "solved"])

    def test_odin_dispatch_and_typed_records(self):
        body = dump("Sirenix.Serialization",
                    "UnitySerializationUtility::DeserializeUnityObject(Object,SerializationData&,DeserializationContext,Boolean,")
        self.assertNotIn("__undefined()", body)
        dispatch = body.split("PuzzleReader::TryRead", 1)[1]
        jump = re.search(r"brtrue(?:\.s)? (IL_[0-9a-f]+)", dispatch)
        self.assertIsNotNone(jump)
        continuation = dispatch.split(jump[1] + ": ", 1)[1]
        self.assertIn("::ApplyPrefabModifications", "\n".join(continuation.splitlines()[:6]))
        records = dump("Assembly-CSharp", "::ReadPuzzle(")
        for owner, names in {
            "LAB_PatternLock": ("Buttons", "Lights", "states", "solution"),
            "LAB_PatternPond": ("one", "two", "three", "four", "five", "six"),
            "LAB_Waage": ("sets",),
            "LAB_Waage/WeightSet": ("item", "weight", "pickup", "tiny"),
            "ROT_Mural": ("moons",),
            "ROT_Mural/Moon": ("Name", "Pos", "DesiredPos", "State", "Rot", "moon", "tiny", "Ring"),
        }.items():
            block = records.split("== " + owner + "::ReadPuzzle(")[1].split("== ")[0]
            self.assertEqual([line.split("::")[-1] for line in block.splitlines() if "stfld " in line], list(names))
        factories = dump("Assembly-CSharp", "::NewPuzzleItem(")
        for item in ("LAB_Waage/WeightSet", "ROT_Mural/Moon"):
            self.assertIn("newobj System.Void " + item + "::.ctor()", factories)

    def test_directional_keyboard_prompts_select_the_paired_button(self):
        body = dump("Assembly-CSharp", "LayoutSwitcher::GetBinding(Boolean,Int32,Boolean)")
        lookup = body.split("::GetButtonMapsWithAction(", 1)[1].split("::get_Item(", 1)[0]
        # Joystick, positive direction, ordinary buttons and short lists must
        # all take the same first-binding path.
        first = re.search(r"ldarg\.0\s+IL_\w+: brfalse (IL_\w+)", lookup).group(1)
        self.assertRegex(lookup, rf"ldarg\.2\s+IL_\w+: brtrue {first}")
        axes = re.findall(r"ldarg\.1\s+IL_\w+: ldc\.i4 (\d+)\s+IL_\w+: beq (IL_\w+)", lookup)
        self.assertEqual({int(action) for action, _ in axes}, {0, 1, 22, 27, 28})
        self.assertEqual(len({target for _, target in axes}), 1)
        pair = lookup.split(axes[0][1] + ": ", 1)[1]
        self.assertRegex(pair, rf"::get_Count\(\)\s+IL_\w+: ldc\.i4\.1\s+IL_\w+: ble {first}"
                               rf"\s+IL_\w+: ldc\.i4\.1\s+IL_\w+: br (IL_\w+)"
                               rf"\s+{first}: ldc\.i4\.0\s+\1: callvirt")
        self.assertIn("::get_elementIdentifierName()", body)
        self.assertIn("VitaControls::PromptBinding(", body)

    def test_trail_keeps_emission_and_expiry(self):
        body = dump("Assembly-CSharp", "TimedTrailRenderer::Update()")
        self.assertNotIn("__Rewind", body)
        self.assertLess(body.index("ArrayList::Add("), body.index("ArrayList::Remove("))
        self.assertLess(body.index("ArrayList::Remove("), body.index("TrailSample::Rebuild("))
        self.assertEqual(body.count("handler Finally"), 2)
        point = dump("Assembly-CSharp", "TimedTrailRenderer/Point::GetTrailSample()")
        for field in ("position", "timeCreated", "lineBreak"):
            self.assertIn("Point::" + field, point)

    def test_trail_checks_destroyed_unity_objects_before_use(self):
        # The synthetic Unity doubles exercise actual nulls. Destroyed objects also
        # need Unity's overloaded comparisons in the compiled compatibility code.
        body = dump("FmodCompat", "TrailSample::Rebuild(")
        before_transform, rest = body.split("Component::get_transform()", 1)
        before_filter, rest = rest.split("GetComponent<UnityEngine.MeshFilter>()", 1)
        before_mesh, rest = rest.split("MeshFilter::get_mesh()", 1)
        before_clear = rest.split("Mesh::Clear(", 1)[0]
        self.assertEqual(before_transform.count("UnityEngine.Object::op_Equality("), 2)
        self.assertEqual(before_filter.count("UnityEngine.Object::op_Equality("), 1)
        self.assertIn("UnityEngine.Object::op_Inequality(", before_mesh)
        self.assertIn("UnityEngine.Object::op_Equality(", before_clear)

    def test_preconnected_controller_loads_active_gameplay_map_before_title(self):
        # The default layout may never trigger a controller connection or layout
        # switch. Loading on menu open alone leaves the first trip to the PC broken.
        startup = dump("Assembly-CSharp", "StartupInitializer/<Start>d__5::MoveNext(")
        self.assertRegex(startup, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?"
                                  r"LayoutSwitcher::__vitaGameplayMapApplied.*?brtrue .*?"
                                  r"Rewired.ReInput::get_isReady\(\).*?brfalse .*?"
                                  r"ldc.i4.1\s+IL_\w+: call System.Void "
                                  r"LayoutSwitcher::__VitaApplyAllJoysticks\(System.Boolean\)"
                                  r'.*?ldstr "OpeningCard"')
        apply = dump("Assembly-CSharp", "LayoutSwitcher::__VitaApplyJoystickControls(")
        self.assertRegex(apply, r"(?s)Rewired.ControllerMap::get_categoryId\(\).*?"
                                r"LayoutSwitcher::c\s+IL_\w+: bne.un .*?ldc.i4.1\s+"
                                r"IL_\w+: stsfld System.Boolean LayoutSwitcher::__vitaGameplayMapApplied")

    def test_rebind_and_input_mapper_il_contracts(self):
        # Verify 0 __Rewind calls remain across repaired Rewired SafeDelegate/SafePredicate/
        # ElementAssignment/InputMapper/ControllerMap/ControllerMapSaveData/LoadDefaultMaps/LayoutManager methods.
        rewired_methods = (
            "Rewired.Utils.SafeDelegate`1::.ctor(SafeDelegate`1)",
            "Rewired.Utils.SafeDelegate`1::RemoveDelegateOrAllDelegatesFromAnObject(",
            "Rewired.Utils.SafePredicate`1::",
            "Rewired.Utils.SafeDelegate`1::Invoke(",
            "Rewired.ControllerMap::CreateElementMap(ElementAssignment,",
            "Rewired.ControllerMap::ReplaceElementMap(ElementAssignment,",
            "Rewired.ControllerMap::ToXmlString(",
            "Rewired.ControllerMap::CreateFromXml(",
            "Rewired.ControllerMap::LJSVieGXGzMQkSLEWjnQAmDBDUsH(",
            "Rewired.ControllerMapSaveData::dSubCKSikOaufAaxCnPWeKqiPeHk(",
            "Rewired.Utils.UnityTools::fFsVjOCtwCULbBWoNfXZscOksZf(",
            "Rewired.Utils.StringTools::ToGuid(",
            "Rewired.Data.Mapping.HardwareJoystickTemplateMap/Entry::get_JoystickGuid(",
            "Rewired.InputMapper::qeDEyDaZsAupdNZCUOgsfUHyXvg(",
            "Rewired.InputMapper/SztVohOGHJfxAZjDLxgsTkhJblNG::TOsmIyUnDbrAkvGgiejZqZWsQla(",
            "Rewired.InputMapper/SztVohOGHJfxAZjDLxgsTkhJblNG::XpkDENiZdHeccPVzUpKDpojLqzB(",
            "Rewired.InputMapper/SztVohOGHJfxAZjDLxgsTkhJblNG::pcsdTuLQXKzsYLGvQvqSbFfmZmG(",
            "Rewired.InputMapper/SztVohOGHJfxAZjDLxgsTkhJblNG::EWNjBrFmSMAERAwZjigpJxZFcsL(",
            "Rewired.InputMapper/Options::GiKHMSCiUGoKjASphAZMVOQMgNX(",
            "Rewired.Player/ControllerHelper/MapHelper::IyYJJiFPAnZTNWPRiDefewTVuHy(",
            "Rewired.ControllerMapLayoutManager::Apply(",
        )
        rc_dump = dump("Rewired_Core", *rewired_methods)
        self.assertNotIn("__Rewind::", rc_dump)
        self.assertIn("_radicalDelegate", rc_dump)
        self.assertIn("Rewired.ControllerMap::CreateElementMap(System.Int32,Rewired.Pole,System.Int32,Rewired.ControllerElementType,", rc_dump)
        self.assertIn("Rewired.ControllerMap::ReplaceElementMap(System.Int32,System.Int32,Rewired.Pole,System.Int32,Rewired.ControllerElementType,", rc_dump)
        self.assertIn("Rewired.Utils.SafeAction`1<T>::Invoke(", rc_dump)

        # Verify Assembly-CSharp Vita controls/rebind IL contracts.
        all_joys = dump("Assembly-CSharp", "LayoutSwitcher::__VitaApplyAllJoysticks(")
        self.assertIn("ldfld System.Int32 Rewired.Controller::id", all_joys)
        self.assertNotIn("Rewired.Controller::get_id", all_joys)

        apply_joy = dump("Assembly-CSharp", "LayoutSwitcher::__VitaApplyJoystickControls(")
        self.assertIn("ldsfld System.Int32 LayoutSwitcher::c", apply_joy)
        self.assertIn("Rewired.ControllerMap::get_categoryId()", apply_joy)
        self.assertIn("Rewired.ControllerMap::get_layoutId()", apply_joy)
        self.assertIn("VitaControls::TryLoadVitaMapBindings(", apply_joy)
        self.assertGreaterEqual(apply_joy.count("Rewired.ControllerMap::ClearElementMaps()"), 2)
        # Restore, rollback and default cleanup all check the Rewired result.
        for method, count in (("CreateElementMap", 2), ("DeleteElementMap", 1)):
            calls = apply_joy.split(f"Rewired.ControllerMap::{method}(")[1:]
            self.assertEqual(len(calls), count, method)
            for call in calls:
                self.assertRegex(call.splitlines()[1], r"br(?:true|false)")
        self.assertEqual(apply_joy.count("VitaControls::LogBindingApplyFailure("), 2)
        self.assertIn("VitaControls::PlanVitaDefaultRemovals(", apply_joy)
        self.assertNotIn("AddMapFromXml", apply_joy)

        uds_load = dump("Assembly-CSharp", "Rewired.Data.UserDataStore_PlayerPrefs::LoadControllerMap(Int32,")
        self.assertIn("VitaRuntime::IsVita()", uds_load)

        save_joy = dump("Assembly-CSharp", "LayoutSwitcher::__VitaSaveJoystickControls(")
        self.assertIn("ldsfld System.Int32 LayoutSwitcher::c", save_joy)
        self.assertIn("VitaControls::BeginVitaControlsSave()", save_joy)
        self.assertIn("VitaControls::StageVitaMapBindings(", save_joy)
        self.assertIn("VitaControls::CommitVitaControlsSave()", save_joy)
        self.assertNotIn("ToXmlString", save_joy)
        self.assertNotIn("GetSaveData", save_joy)

        sw = dump("Assembly-CSharp", "LayoutSwitcher::SwitchLayoutController(")
        self.assertNotIn("DeleteVitaControlsXml", sw)
        self.assertIn("LayoutSwitcher::__VitaApplyAllJoysticks(", sw)

        defs = dump("Assembly-CSharp", "RebindMenu::setDefaults(")
        # Rebuild the active layout before saving. Saving layout zero here loses
        # a later remap made with the Alternate or East layout still selected.
        self.assertRegex(defs, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?VitaControls::DeleteVitaControlsXml\(\)"
                               r".*?ldsfld System.Int32 LayoutSwitcher::c\s+"
                               r"IL_\w+: call System.Void LayoutSwitcher::SwitchLayoutController\(System.Int32\)"
                               r".*?RebindMenu::SaveAllMaps\(\).*?RebindMenu::RedrawUI\(")

        get_map = dump("Assembly-CSharp", "RebindMenu::get_controllerMap(")
        self.assertIn("ldsfld System.Int32 LayoutSwitcher::c", get_map)
        self.assertIn("ldfld System.Int32 Rewired.Controller::id", get_map)

        redraw = dump("Assembly-CSharp", "RebindMenu::RedrawUI(")
        self.assertIn("RebindMenu::get_controllerMap()", redraw)
        self.assertIn("VitaControls::FormatVitaElementLabel(", redraw)
        self.assertIn("RebindMenu::__VitaPruneNav()", redraw)

        init_ui = dump("Assembly-CSharp", "RebindMenu::InitializeUI(")
        self.assertIn("RebindMenu::__VitaPruneNav()", init_ui)

        clicked = dump("Assembly-CSharp", "RebindMenu::OnInputFieldClicked(")
        self.assertIn("RebindMenu::get_controllerMap()", clicked)
        self.assertIn("RebindMenu::__VitaEndListening()", clicked)
        self.assertIn("stfld UnityEngine.Coroutine RebindMenu::__vitaStartCo", clicked)

        start_mv = dump("Assembly-CSharp", "RebindMenu/<StartListeningDelayed>d__60::MoveNext(")
        self.assertNotIn("UnityEngine.WaitForSeconds::", start_mv)
        self.assertIn("UnityEngine.WaitForSecondsRealtime::.ctor(", start_mv)
        self.assertNotIn("VitaRuntime::AreVitaTouchZonesNeutral()", start_mv)
        self.assertLess(start_mv.index("Rewired.InputMapper::Start("), start_mv.index("VitaRuntime::SetRebindListening("))
        self.assertLess(start_mv.index("Rewired.InputMapper::Start("), start_mv.index('ldstr "UI"'))
        self.assertIn("stfld UnityEngine.Coroutine RebindMenu::__vitaCancelCo", start_mv)

        for name in ("OnInputMapped", "OnStopped", "OnDisable"):
            body = dump("Assembly-CSharp", f"RebindMenu::{name}(")
            self.assertIn("RebindMenu::__VitaEndListening()", body)

    def test_rebind_cancel_rejects_followup_candidates_and_skips_save(self):
        names = ("OnIsElementAllowed", "OnInputMapped", "OnInputFieldClicked")
        methods = dump("Assembly-CSharp", *(f"RebindMenu::{n}(" for n in names)).split("== ")
        for name, operation in zip(names, ("VitaControls::IsVitaRebindCancelInput",
                                           "RebindMenu::SaveAllMaps", "RebindMenu::StartListeningDelayed")):
            body = next(m for m in methods if m.startswith(f"RebindMenu::{name}("))
            guard = re.search(r"ldfld System.Boolean RebindMenu::cancel\s+IL_\w+: brtrue(?:\.s)? (IL_\w+)", body)
            self.assertIsNotNone(guard, name)
            self.assertLess(guard.start(), body.index(operation))
            self.assertGreater(body.index(guard[1] + ":"), body.index(operation))
            if name == "OnIsElementAllowed":
                self.assertRegex(body, rf"stfld System.Boolean RebindMenu::cancel\s+{guard[1]}: ldc.i4.0\s+IL_\w+: ret")
            else:
                self.assertLess(guard.start(), body.index("RebindMenu::__VitaEndListening()"))
                self.assertIn(guard[1] + ": ret", body)

    def test_rebind_reachable_call_graph_has_zero_rewind_and_valid_refs(self):
        csc = _find_csc()
        cecil = WORK / "Mono.Cecil.dll"
        if csc is None or not cecil.is_file():
            self.skipTest("requires C# 5 compiler and Mono.Cecil.dll")
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            (tmp / "Audit.cs").write_text("""
                using System;
                using System.Collections.Generic;
                using System.IO;
                using System.Linq;
                using Mono.Cecil;
                using Mono.Cecil.Cil;

                class Audit {
                    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> ts) {
                        foreach (var t in ts) {
                            yield return t;
                            if (t.HasNestedTypes) foreach (var n in AllTypes(t.NestedTypes)) yield return n;
                        }
                    }

                    static bool InheritsOrImplements(TypeDefinition sub, TypeDefinition target) {
                        if (sub == null || target == null) return false;
                        if (sub.FullName == target.FullName) return true;
                        var cur = sub;
                        int guard = 0;
                        while (cur != null && guard++ < 16) {
                            if (cur.FullName == target.FullName) return true;
                            foreach (var iface in cur.Interfaces)
                                if (iface.InterfaceType.GetElementType().FullName == target.FullName) return true;
                            if (cur.BaseType == null) break;
                            try { cur = cur.BaseType.Resolve(); } catch { break; }
                        }
                        return false;
                    }

                    static bool[] ComputeVitaReachable(MethodDefinition cur) {
                        var code = cur.Body.Instructions;
                        int nIns = code.Count;
                        var idxMap = new Dictionary<Instruction, int>(nIns);
                        for (int idx = 0; idx < nIns; idx++) idxMap[code[idx]] = idx;
                        var reach = new bool[nIns];
                        var work = new Queue<int>();
                        Action<int> mark = idx => {
                            if (idx >= 0 && idx < nIns && !reach[idx]) { reach[idx] = true; work.Enqueue(idx); }
                        };
                        mark(0);
                        while (work.Count > 0) {
                            int i = work.Dequeue();
                            var ins = code[i];
                            if (cur.Body.HasExceptionHandlers) {
                                foreach (var eh in cur.Body.ExceptionHandlers) {
                                    int ts = eh.TryStart != null && idxMap.ContainsKey(eh.TryStart) ? idxMap[eh.TryStart] : -1;
                                    int te = eh.TryEnd != null && idxMap.ContainsKey(eh.TryEnd) ? idxMap[eh.TryEnd] : nIns;
                                    if (ts >= 0 && i >= ts && i < te) {
                                        if (eh.HandlerStart != null && idxMap.ContainsKey(eh.HandlerStart))
                                            mark(idxMap[eh.HandlerStart]);
                                        if (eh.FilterStart != null && idxMap.ContainsKey(eh.FilterStart))
                                            mark(idxMap[eh.FilterStart]);
                                    }
                                }
                            }
                            // Fold ONLY `call VitaRuntime::IsVita()` followed by brfalse/brtrue without
                            // marking `i + 1` visited, so independent jumps to `i + 1` still visit both edges.
                            if (ins.OpCode == OpCodes.Call && i + 1 < nIns) {
                                var mr0 = ins.Operand as MethodReference;
                                if (mr0 != null && mr0.FullName == "System.Boolean Signalis.VitaRuntime::IsVita()") {
                                    var next = code[i + 1];
                                    if (next.OpCode == OpCodes.Brfalse || next.OpCode == OpCodes.Brfalse_S) {
                                        mark(i + 2);
                                        continue;
                                    }
                                    if ((next.OpCode == OpCodes.Brtrue || next.OpCode == OpCodes.Brtrue_S) && next.Operand is Instruction) {
                                        int tIdx;
                                        if (idxMap.TryGetValue((Instruction)next.Operand, out tIdx)) mark(tIdx);
                                        continue;
                                    }
                                }
                            }
                            var fc = ins.OpCode.FlowControl;
                            if (fc == FlowControl.Return || fc == FlowControl.Throw) {
                                continue;
                            } else if (fc == FlowControl.Branch) {
                                var tgt = ins.Operand as Instruction;
                                int tIdx;
                                if (tgt != null && idxMap.TryGetValue(tgt, out tIdx)) mark(tIdx);
                            } else if (fc == FlowControl.Cond_Branch) {
                                mark(i + 1);
                                if (ins.Operand is Instruction) {
                                    int tIdx;
                                    if (idxMap.TryGetValue((Instruction)ins.Operand, out tIdx)) mark(tIdx);
                                } else if (ins.Operand is Instruction[]) {
                                    foreach (var tgt in (Instruction[])ins.Operand) {
                                        int tIdx;
                                        if (tgt != null && idxMap.TryGetValue(tgt, out tIdx)) mark(tIdx);
                                    }
                                }
                            } else {
                                mark(i + 1);
                            }
                        }
                        return reach;
                    }

                    static void SelfTestFoldedSharedBranch(ModuleDefinition mod, List<string> errors) {
                        var m = new MethodDefinition("__CfgSelfTest", MethodAttributes.Static, mod.TypeSystem.Void);
                        var il = m.Body.GetILProcessor();
                        var isVita = new MethodReference("IsVita", mod.TypeSystem.Boolean, new TypeReference("Signalis", "VitaRuntime", mod, mod));
                        var rewind = new MethodReference("Gap", mod.TypeSystem.Void, new TypeReference("", "__Rewind", mod, mod));
                        var lblOther = il.Create(OpCodes.Ldc_I4_0);
                        var lblSharedBr = il.Create(OpCodes.Brfalse, il.Create(OpCodes.Nop));
                        var lblRewind = il.Create(OpCodes.Call, rewind);
                        lblSharedBr.Operand = lblRewind;
                        var lblRet = il.Create(OpCodes.Ret);
                        // Path A: call IsVita(); brfalse lblRewind (folded -> fallthrough)
                        // Path B: ldarg/unknown -> ldc.i4.0; br lblSharedBr (independent jump into shared brfalse -> MUST reach lblRewind!)
                        il.Append(il.Create(OpCodes.Ldc_I4_1));
                        il.Append(il.Create(OpCodes.Brtrue, lblOther));
                        il.Append(il.Create(OpCodes.Call, isVita));
                        il.Append(lblSharedBr);
                        il.Append(il.Create(OpCodes.Br, lblRet));
                        il.Append(lblOther);
                        il.Append(il.Create(OpCodes.Br, lblSharedBr));
                        il.Append(lblRewind);
                        il.Append(lblRet);
                        var r = ComputeVitaReachable(m);
                        int rwIdx = m.Body.Instructions.IndexOf(lblRewind);
                        if (!r[rwIdx]) errors.Add("CFG self-test failed: shared brfalse after IsVita missed reachable target");
                    }

                    static int StackDelta(Instruction ins, out int popCount) {
                        popCount = 0;
                        int pushCount = 0;
                        var op = ins.OpCode;
                        if (op == OpCodes.Call || op == OpCodes.Callvirt) {
                            var mr = (MethodReference)ins.Operand;
                            popCount = mr.Parameters.Count + (mr.HasThis ? 1 : 0);
                            pushCount = mr.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
                            return pushCount - popCount;
                        }
                        if (op == OpCodes.Newobj) {
                            var mr = (MethodReference)ins.Operand;
                            popCount = mr.Parameters.Count;
                            pushCount = 1;
                            return pushCount - popCount;
                        }
                        switch (op.StackBehaviourPop) {
                            case StackBehaviour.Pop0: popCount = 0; break;
                            case StackBehaviour.Pop1:
                            case StackBehaviour.Popi:
                            case StackBehaviour.Popref: popCount = 1; break;
                            case StackBehaviour.Pop1_pop1:
                            case StackBehaviour.Popi_pop1:
                            case StackBehaviour.Popi_popi:
                            case StackBehaviour.Popi_popi8:
                            case StackBehaviour.Popi_popr4:
                            case StackBehaviour.Popi_popr8:
                            case StackBehaviour.Popref_pop1:
                            case StackBehaviour.Popref_popi: popCount = 2; break;
                            case StackBehaviour.Popi_popi_popi:
                            case StackBehaviour.Popref_popi_popi:
                            case StackBehaviour.Popref_popi_popi8:
                            case StackBehaviour.Popref_popi_popr4:
                            case StackBehaviour.Popref_popi_popr8:
                            case StackBehaviour.Popref_popi_popref: popCount = 3; break;
                            case StackBehaviour.Varpop:
                                popCount = (op == OpCodes.Ret) ? 0 : 0;
                                break;
                            default:
                                throw new Exception("Unhandled pop behaviour: " + op + " / " + op.StackBehaviourPop);
                        }
                        switch (op.StackBehaviourPush) {
                            case StackBehaviour.Push0: pushCount = 0; break;
                            case StackBehaviour.Push1:
                            case StackBehaviour.Pushi:
                            case StackBehaviour.Pushi8:
                            case StackBehaviour.Pushr4:
                            case StackBehaviour.Pushr8:
                            case StackBehaviour.Pushref: pushCount = 1; break;
                            case StackBehaviour.Push1_push1: pushCount = 2; break;
                            default:
                                throw new Exception("Unhandled push behaviour: " + op + " / " + op.StackBehaviourPush);
                        }
                        return pushCount - popCount;
                    }

                    static int GetLdlocIndex(Instruction ins) {
                        var op = ins.OpCode;
                        if (op == OpCodes.Ldloc_0) return 0;
                        if (op == OpCodes.Ldloc_1) return 1;
                        if (op == OpCodes.Ldloc_2) return 2;
                        if (op == OpCodes.Ldloc_3) return 3;
                        if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S) {
                            var v = ins.Operand as VariableDefinition;
                            return v != null ? v.Index : -1;
                        }
                        return -1;
                    }

                    static int GetStlocIndex(Instruction ins) {
                        var op = ins.OpCode;
                        if (op == OpCodes.Stloc_0) return 0;
                        if (op == OpCodes.Stloc_1) return 1;
                        if (op == OpCodes.Stloc_2) return 2;
                        if (op == OpCodes.Stloc_3) return 3;
                        if (op == OpCodes.Stloc || op == OpCodes.Stloc_S) {
                            var v = ins.Operand as VariableDefinition;
                            return v != null ? v.Index : -1;
                        }
                        return -1;
                    }

                    static int SkipNops(Mono.Collections.Generic.Collection<Instruction> code, int idx) {
                        while (idx < code.Count && code[idx].OpCode == OpCodes.Nop) idx++;
                        return idx;
                    }

                    static void VerifyApplyJoystickIl(MethodDefinition m, List<string> errors) {
                        var code = m.Body.Instructions;
                        int n = code.Count;
                        var idxMap = new Dictionary<Instruction, int>(n);
                        for (int i = 0; i < n; i++) idxMap[code[i]] = i;
                        var depth = new int[n];
                        for (int i = 0; i < n; i++) depth[i] = -1;
                        var work = new Queue<int>();
                        Action<int, int, string> edge = (target, d, ctx) => {
                            if (target < 0 || target >= n) { errors.Add("OOB branch in " + m.Name + " at " + ctx); return; }
                            if (d < 0) { errors.Add("Negative stack depth in " + m.Name + " at " + ctx); return; }
                            if (depth[target] == -1) { depth[target] = d; work.Enqueue(target); }
                            else if (depth[target] != d) errors.Add("Stack mismatch in " + m.Name + " at idx " + target + ": " + depth[target] + " vs " + d + " (" + ctx + ")");
                        };
                        edge(0, 0, "entry");
                        while (work.Count > 0) {
                            int i = work.Dequeue();
                            var ins = code[i];
                            int d = depth[i];
                            if (ins.OpCode == OpCodes.Ret) {
                                int expected = m.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
                                if (d != expected) errors.Add("Non-zero ret stack in " + m.Name + " at idx " + i + ": " + d);
                                continue;
                            }
                            int pop;
                            int delta = StackDelta(ins, out pop);
                            if (d < pop) { errors.Add("Stack underflow in " + m.Name + " at idx " + i + " (" + ins.OpCode + ")"); continue; }
                            int nextD = d + delta;
                            var fc = ins.OpCode.FlowControl;
                            if (fc == FlowControl.Throw) continue;
                            if (fc == FlowControl.Branch) {
                                edge(idxMap[(Instruction)ins.Operand], nextD, "br@" + i);
                            } else if (fc == FlowControl.Cond_Branch) {
                                edge(i + 1, nextD, "cond-fall@" + i);
                                edge(idxMap[(Instruction)ins.Operand], nextD, "cond-tgt@" + i);
                            } else {
                                edge(i + 1, nextD, "next@" + i);
                            }
                        }

                        // Validate restore, rollback and default removal in execution order.
                        var sites = new List<int>();
                        var operations = new[] { "CreateElementMap", "CreateElementMap", "DeleteElementMap" };
                        for (int i = 0; i < n; i++) {
                            var mr = code[i].Operand as MethodReference;
                            if (mr == null || mr.DeclaringType.FullName != "Rewired.ControllerMap" ||
                                (mr.Name != "CreateElementMap" && mr.Name != "DeleteElementMap")) continue;
                            if (sites.Count >= operations.Length || operations[sites.Count] != mr.Name)
                                errors.Add("Unexpected map operation at " + i + ": " + mr.Name);
                            sites.Add(i);
                        }
                        if (sites.Count != 3) { errors.Add("Expected 3 map mutation sites, found " + sites.Count); return; }

                        // Sites 1 (rollback) and 2 (default removal): brtrue skips the 4-ins 'vFailN = vFailN + 1' block
                        // and lands on the loop-index increment (`vK = vK + 1`), verifying exact vFailN and vK local
                        // identities against the loop condition and LogBindingApplyFailure(vCat, vLay, vFailN, isRollback).
                        int[] expectedFlag = { 1, 0 };
                        int sharedFailLocal = -1;
                        int sharedKLocal = -1;
                        int rollbackMapLocal = -1;
                        int rollbackOCntLocal = -1;
                        for (int k = 0; k < 2; k++) {
                            int s = sites[k + 1];
                            var br = code[s + 1];
                            if (br.OpCode != OpCodes.Brtrue && br.OpCode != OpCodes.Brtrue_S) {
                                errors.Add("Site " + (k + 1) + " expected brtrue, got " + br.OpCode);
                                continue;
                            }
                            int rawT = idxMap[(Instruction)br.Operand];
                            int t = SkipNops(code, rawT);
                            if (rawT != s + 6)
                                errors.Add("Site " + (k + 1) + " brtrue expected target s+6 (" + (s + 6) + "), got " + rawT);
                            int failLd = GetLdlocIndex(code[s + 2]);
                            int failSt = GetStlocIndex(code[s + 5]);
                            if (failLd < 0 || failLd != failSt || code[s + 3].OpCode != OpCodes.Ldc_I4_1 || code[s + 4].OpCode != OpCodes.Add)
                                errors.Add("Site " + (k + 1) + " fallthrough is not matching vFailN++ increment");
                            int kLd = (t < n) ? GetLdlocIndex(code[t]) : -1;
                            int kSt = (t + 3 < n) ? GetStlocIndex(code[t + 3]) : -1;
                            if (kLd < 0 || kLd != kSt || kLd == failLd ||
                                t + 3 >= n || code[t + 1].OpCode != OpCodes.Ldc_I4_1 || code[t + 2].OpCode != OpCodes.Add)
                                errors.Add("Site " + (k + 1) + " brtrue target is not matching vK++ increment distinct from vFailN");
                            int chkIdx = SkipNops(code, t + 4);
                            if (chkIdx + 2 >= n || GetLdlocIndex(code[chkIdx]) != kLd ||
                                (code[chkIdx + 2].OpCode != OpCodes.Blt && code[chkIdx + 2].OpCode != OpCodes.Blt_S))
                                errors.Add("Site " + (k + 1) + " loop check does not compare same vK local");
                            else if (k == 0) {
                                rollbackOCntLocal = GetLdlocIndex(code[chkIdx + 1]);
                                int rbLoopStart = SkipNops(code, idxMap[(Instruction)code[chkIdx + 2].Operand]);
                                if (rbLoopStart < n) rollbackMapLocal = GetLdlocIndex(code[rbLoopStart]);
                            }
                            if (sharedFailLocal == -1) sharedFailLocal = failLd;
                            else if (sharedFailLocal != failLd) errors.Add("Site " + (k + 1) + " vFailN local mismatch across rollback/fallback");
                            if (sharedKLocal == -1) sharedKLocal = kLd;
                            else if (sharedKLocal != kLd) errors.Add("Site " + (k + 1) + " vK local mismatch across rollback/fallback");
                            bool foundLog = false;
                            for (int j = chkIdx + 3; j < Math.Min(n, chkIdx + 20); j++) {
                                var mr = code[j].Operand as MethodReference;
                                if (mr != null && mr.Name == "LogBindingApplyFailure") {
                                    var flagOp = code[j - 1].OpCode;
                                    bool okFlag = (expectedFlag[k] == 1) ? (flagOp == OpCodes.Ldc_I4_1) : (flagOp == OpCodes.Ldc_I4_0);
                                    if (!okFlag) errors.Add("Site " + (k + 1) + " LogBindingApplyFailure has wrong isRollback flag: " + flagOp);
                                    if (j < 2 || GetLdlocIndex(code[j - 2]) != failLd)
                                        errors.Add("Site " + (k + 1) + " LogBindingApplyFailure does not pass same vFailN local");
                                    foundLog = true;
                                    break;
                                }
                            }
                            if (!foundLog) errors.Add("Site " + (k + 1) + " missing LogBindingApplyFailure after loop");
                        }

                        // Site 0 (restore): brfalse must jump forward to lblRestoreFail (between site 0 and site 1),
                        // starting `ldloc vMap; callvirt Rewired.ControllerMap::ClearElementMaps(); ldloc vOCnt; ldc.i4.0; ble`
                        // with exact vMap and vOCnt local identities matching the rollback loop (and vOCnt != vCreated).
                        int s0 = sites[0];
                        int vCreatedLocal = (s0 + 2 < n) ? GetLdlocIndex(code[s0 + 2]) : -1;
                        var br0 = code[s0 + 1];
                        if (br0.OpCode != OpCodes.Brfalse && br0.OpCode != OpCodes.Brfalse_S)
                            errors.Add("Restore site 0 expected brfalse, got " + br0.OpCode);
                        else {
                            int t0 = SkipNops(code, idxMap[(Instruction)br0.Operand]);
                            var t0NextMr = (t0 + 1 < n) ? (code[t0 + 1].Operand as MethodReference) : null;
                            bool isRollbackHdr = (t0 > s0 && t0 < sites[1] && t0 + 4 < n &&
                                rollbackMapLocal >= 0 && rollbackOCntLocal >= 0 && rollbackOCntLocal != vCreatedLocal &&
                                GetLdlocIndex(code[t0]) == rollbackMapLocal &&
                                code[t0 + 1].OpCode == OpCodes.Callvirt &&
                                t0NextMr != null && t0NextMr.DeclaringType != null &&
                                t0NextMr.DeclaringType.FullName == "Rewired.ControllerMap" &&
                                t0NextMr.Name == "ClearElementMaps" &&
                                GetLdlocIndex(code[t0 + 2]) == rollbackOCntLocal &&
                                code[t0 + 3].OpCode == OpCodes.Ldc_I4_0 &&
                                (code[t0 + 4].OpCode == OpCodes.Ble || code[t0 + 4].OpCode == OpCodes.Ble_S));
                            if (!isRollbackHdr)
                                errors.Add("Restore site 0 brfalse target does not land on forward rollback block with matching vMap/vOCnt locals");
                        }
                    }

                    static int Main(string[] args) {
                        string ilDir = args[0];
                        var res = new DefaultAssemblyResolver();
                        res.AddSearchDirectory(ilDir);
                        var rp = new ReaderParameters { AssemblyResolver = res, ReadSymbols = false };
                        var rc = AssemblyDefinition.ReadAssembly(Path.Combine(ilDir, "Rewired_Core.dll"), rp);
                        var acs = AssemblyDefinition.ReadAssembly(Path.Combine(ilDir, "Assembly-CSharp.dll"), rp);

                        var allTypes = AllTypes(rc.MainModule.Types).Concat(AllTypes(acs.MainModule.Types)).ToList();
                        Func<MethodReference, string> sigKey = mr => {
                            var parts = new string[mr.Parameters.Count];
                            for (int i = 0; i < mr.Parameters.Count; i++)
                                parts[i] = mr.Parameters[i].ParameterType.FullName;
                            return mr.Name + "(" + string.Join(",", parts) + ")";
                        };
                        var bySig = new Dictionary<string, List<MethodDefinition>>();
                        foreach (var t in allTypes)
                            foreach (var m in t.Methods) {
                                if (!m.HasBody || m.IsStatic) continue;
                                string key = sigKey(m);
                                List<MethodDefinition> list;
                                if (!bySig.TryGetValue(key, out list)) { list = new List<MethodDefinition>(); bySig[key] = list; }
                                list.Add(m);
                            }

                        var visited = new HashSet<string>();
                        var queue = new Queue<MethodDefinition>();
                        Action<MethodDefinition> enq = m => {
                            if (m != null && m.HasBody && visited.Add(m.FullName)) queue.Enqueue(m);
                        };
                        var rm = acs.MainModule.GetType("RebindMenu");
                        var ls = acs.MainModule.GetType("LayoutSwitcher");
                        var im = rc.MainModule.GetType("Rewired.InputMapper");
                        var cmsd = rc.MainModule.GetType("Rewired.ControllerMapSaveData");
                        foreach (var t in new[] { rm }.Concat(rm.NestedTypes))
                            foreach (var m in t.Methods) enq(m);
                        foreach (var m in ls.Methods.Where(x => x.Name.StartsWith("__Vita") || x.Name == "SetupCurrentLayoutOnJoystick" || x.Name == "SwitchLayoutController"))
                            enq(m);
                        foreach (var t in new[] { im }.Concat(im.NestedTypes))
                            foreach (var m in t.Methods) enq(m);
                        foreach (var m in cmsd.Methods.Where(x => x.Name == "dSubCKSikOaufAaxCnPWeKqiPeHk"))
                            enq(m);

                        var errors = new List<string>();
                        SelfTestFoldedSharedBranch(acs.MainModule, errors);
                        var applyJoyM = ls.Methods.FirstOrDefault(x => x.Name == "__VitaApplyJoystickControls");
                        if (applyJoyM == null) errors.Add("Missing LayoutSwitcher::__VitaApplyJoystickControls");
                        else VerifyApplyJoystickIl(applyJoyM, errors);
                        while (queue.Count > 0) {
                            var cur = queue.Dequeue();
                            var code = cur.Body.Instructions;
                            int nIns = code.Count;
                            if (nIns == 0) continue;

                            // True intra-method CFG reachability assuming VitaRuntime.IsVita() == true:
                            // folds ONLY `call VitaRuntime::IsVita(); brfalse/brtrue` edges while keeping
                            // folded-edge traversal separate from `reach[i + 1]` so any independent branch
                            // jumping directly to `i + 1` with another boolean still explores both edges.
                            var reach = ComputeVitaReachable(cur);

                            for (int i = 0; i < nIns; i++) {
                                if (!reach[i]) continue;
                                var ins = code[i];
                                var mr = ins.Operand as MethodReference;
                                if (mr != null && mr.DeclaringType != null) {
                                    if (mr.DeclaringType.FullName == "__Rewind") {
                                        errors.Add("Rewind call in " + cur.FullName + " -> " + mr.Name);
                                        continue;
                                    }
                                    if (!(mr.DeclaringType is ArrayType)) {
                                        MethodDefinition md = null;
                                        try { md = mr.Resolve(); } catch {}
                                        if (md == null) {
                                            errors.Add("Unresolved method in " + cur.FullName + " -> " + mr.FullName);
                                        } else if (md.Module.Name == "Rewired_Core.dll" || md.Module.Name == "Assembly-CSharp.dll") {
                                            if (md.HasBody) enq(md);
                                            if (md.IsVirtual || md.IsAbstract || md.DeclaringType.IsInterface) {
                                                string key = sigKey(md);
                                                List<MethodDefinition> cands;
                                                if (bySig.TryGetValue(key, out cands))
                                                    foreach (var cand in cands)
                                                        if (cand != md && InheritsOrImplements(cand.DeclaringType, md.DeclaringType))
                                                            enq(cand);
                                            }
                                        }
                                    }
                                }
                                var fr = ins.Operand as FieldReference;
                                if (fr != null && fr.DeclaringType != null && fr.Resolve() == null)
                                    errors.Add("Unresolved field in " + cur.FullName + " -> " + fr.FullName);
                            }
                        }
                        foreach (var e in errors) Console.Error.WriteLine(e);
                        return errors.Count == 0 ? 0 : 1;
                    }
                }
            """, encoding="utf-8")
            build = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-out:Audit.exe", "-r:Mono.Cecil.dll", "Audit.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "Audit.exe"), str(RECOVERED / "il")]
            run = subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)

    def test_rebind_live_rewired_options_copy_and_joystick_map_roundtrip(self):
        csc = _find_csc()
        rc_dll = RECOVERED / "il/Rewired_Core.dll"
        compat_dll = RECOVERED / "il/FmodCompat.dll"
        core_dll = RECOVERED / "il/UnityEngine.CoreModule.dll"
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and runtime")
        if not (rc_dll.is_file() and compat_dll.is_file() and core_dll.is_file()):
            self.skipTest("requires repaired Rewired_Core.dll, FmodCompat.dll, and UnityEngine.CoreModule.dll")
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            for dll in (rc_dll, compat_dll, core_dll):
                shutil.copy2(dll, tmp / dll.name)
            (tmp / "LiveRewired.cs").write_text(r"""
                using System;
                using System.Collections;
                using System.Collections.Generic;
                using System.IO;
                using System.Reflection;
                using System.Runtime.Serialization;
                using Rewired;
                using Signalis;

                class ListenerOwner {
                    public int Count;
                    public void OnStopped(InputMapper.StoppedEventData data) { Count++; }
                }

                class LiveRewired {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }

                    static Joystick InitMinimalReInput() {
                        var bfS = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                        var bfI = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                        // Enable Vita mode in VitaRuntime for production VitaControls save/load APIs.
                        typeof(VitaRuntime).GetField("s_TargetChecked", bfS).SetValue(null, true);
                        typeof(VitaRuntime).GetField("s_IsVita", bfS).SetValue(null, true);

                        var coreType = typeof(ReInput).Assembly.GetType("rPqDGiaNrBrSNDKPFWLaHekLakh");
                        object core = FormatterServices.GetUninitializedObject(coreType);
                        var joy = (Joystick)FormatterServices.GetUninitializedObject(typeof(Joystick));
                        typeof(Controller).GetField("id", bfI).SetValue(joy, 0);
                        typeof(Controller).GetField("_type", bfI).SetValue(joy, ControllerType.Joystick);
                        typeof(Controller).GetField("SBmxkshsppDFZPZvftqYxbMuemu", bfI).SetValue(
                            joy, typeof(ReInput).GetField("_id", bfS).GetValue(null));
                        coreType.GetField("IUrGFsLeUvSbVUDZwsINLTulqWT", bfI).SetValue(core, new List<Joystick> { joy });
                        coreType.GetField("vaBNYVJynPzYQwozJFgOAgTczaI", bfI).SetValue(core, new List<Joystick>());
                        typeof(ReInput).GetField("cyyBkkdxKBBsyXCzMlRPgcvSIBjT", bfS).SetValue(null, true);
                        typeof(ReInput).GetField("CKwjGHRniEsmyUtqNkXLxNEtFAl", bfS).SetValue(
                            null, FormatterServices.GetUninitializedObject(typeof(ReInput.ControllerHelper)));
                        typeof(ReInput).GetField("LOhXLGwGQQbLPBznXCWhXjNpOnKh", bfS).SetValue(null, core);
                        return joy;
                    }

                    static JoystickMap MakeRealJoystickMap(int categoryId, int layoutId) {
                        var bfI = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                        var map = new JoystickMap();
                        typeof(ControllerMap).GetField("_controllerType", bfI).SetValue(map, ControllerType.Joystick);
                        typeof(ControllerMap).GetField("_controllerId", bfI).SetValue(map, 0);
                        typeof(ControllerMap).GetField("_categoryId", bfI).SetValue(map, categoryId);
                        typeof(ControllerMap).GetField("_layoutId", bfI).SetValue(map, layoutId);
                        return map;
                    }

                    static void Extract(ControllerMap map, out int[] acts, out int[] poles, out int[] elems,
                                        out int[] types, out int[] ranges, out int[] invs) {
                        var all = map.AllMaps;
                        int n = all.Count;
                        acts = new int[n]; poles = new int[n]; elems = new int[n];
                        types = new int[n]; ranges = new int[n]; invs = new int[n];
                        for (int i = 0; i < n; i++) {
                            var a = all[i];
                            acts[i] = a.actionId; poles[i] = (int)a.axisContribution;
                            elems[i] = a.elementIdentifierId; types[i] = (int)a.elementType;
                            ranges[i] = (int)a.axisRange; invs[i] = a.invert ? 1 : 0;
                        }
                    }

                    static void ApplyDefaultsOnMap(ControllerMap map) {
                        var all = map.AllMaps;
                        int n = all.Count;
                        var ids = new int[n]; var acts = new int[n]; var eids = new int[n];
                        for (int i = 0; i < n; i++) {
                            ids[i] = all[i].id; acts[i] = all[i].actionId;
                            eids[i] = all[i].elementIdentifierId;
                        }
                        var delIds = new int[n];
                        int count = VitaControls.PlanVitaDefaultRemovals(ids, acts, eids, delIds);
                        for (int i = 0; i < count; i++) Assert(map.DeleteElementMap(delIds[i]), "delete " + i);
                    }

                    static int Main() {
                        Joystick joy = InitMinimalReInput();

                        // 1. Options.Copy() -> MiscTools.Clone() preserves SafePredicate._radicalDelegate.
                        var srcOpts = new InputMapper.Options();
                        srcOpts.isElementAllowedCallback = delegate(ControllerPollingInfo info) { return info.elementIdentifierId != 7; };
                        var dstOpts = new InputMapper.Options();
                        InputMapper.Options.Copy(srcOpts, dstOpts);
                        srcOpts.isElementAllowedCallback = null;
                        Assert(dstOpts.isElementAllowedCallback != null, "cloned callback non-null");
                        var fDict = typeof(InputMapper.Options).GetField("ECMOFvQBpoMhjGrdgIWKnWiXLNu", BindingFlags.Instance | BindingFlags.NonPublic);
                        var dict = (IDictionary)fDict.GetValue(dstOpts);
                        object safePred = null;
                        foreach (DictionaryEntry de in dict) { safePred = de.Value; break; }
                        Assert(safePred != null, "Options dict holds cloned SafePredicate");
                        var cpiCtor = typeof(ControllerPollingInfo).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)[0];
                        var ps = cpiCtor.GetParameters();
                        var aOk = new object[ps.Length]; var aNo = new object[ps.Length];
                        for (int i = 0; i < ps.Length; i++) {
                            aOk[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
                            aNo[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
                            if (ps[i].Name == "elementIdentifierId") { aOk[i] = 4; aNo[i] = 7; }
                        }
                        var cpiOk = (ControllerPollingInfo)cpiCtor.Invoke(aOk);
                        var cpiNo = (ControllerPollingInfo)cpiCtor.Invoke(aNo);
                        var invM = safePred.GetType().GetMethod("Invoke");
                        Assert((bool)invM.Invoke(safePred, new object[] { cpiOk }) && !(bool)invM.Invoke(safePred, new object[] { cpiNo }),
                               "cloned SafePredicate.Invoke matches original");

                        // 2. InputMapper.RemoveEventListeners exercises repaired SafeDelegate.RemoveDelegateOrAllDelegatesFromAnObject.
                        var mapper = new InputMapper();
                        var ownerA = new ListenerOwner(); var ownerB = new ListenerOwner();
                        mapper.StoppedEvent += ownerA.OnStopped;
                        mapper.StoppedEvent += ownerB.OnStopped;
                        mapper.RemoveEventListeners(ownerA);
                        FieldInfo fInner = null;
                        foreach (var f in typeof(InputMapper).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
                            if (f.FieldType.Name == "SztVohOGHJfxAZjDLxgsTkhJblNG") { fInner = f; break; }
                        object inner = fInner.GetValue(mapper);
                        var dispM = inner.GetType().GetMethod("TOsmIyUnDbrAkvGgiejZqZWsQla", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        var stoppedData = (InputMapper.StoppedEventData)FormatterServices.GetUninitializedObject(typeof(InputMapper.StoppedEventData));
                        var dispStopped = dispM.MakeGenericMethod(typeof(InputMapper.StoppedEventData));
                        foreach (object evVal in Enum.GetValues(dispM.GetParameters()[0].ParameterType))
                            dispStopped.Invoke(inner, new object[] { evVal, stoppedData });
                        Assert(ownerA.Count == 0 && ownerB.Count == 1, "RemoveEventListeners removed only ownerA");

                        // 3. Real sealed ControllerType.Joystick JoystickMap save/reload round-trip via production
                        //    VitaControls persistence API + real Alternate (layoutId=1) defaults & isolation.
                        string tmpDir = Path.Combine(Path.GetTempPath(), "vita_live_ctrl_" + System.Diagnostics.Process.GetCurrentProcess().Id);
                        string xmlPath = Path.Combine(Path.Combine(tmpDir, "save"), "controls.xml");
                        VitaControls.SetControlsPathOverrideForTest(xmlPath);
                        try {
                            VitaControls.DeleteVitaControlsXml();
                            var map0 = MakeRealJoystickMap(0, 0);
                            Assert(map0.CreateElementMap(5, Pole.Positive, 4, ControllerElementType.Button, AxisRange.Full, false), "Aim");
                            Assert(map0.CreateElementMap(9, Pole.Positive, 5, ControllerElementType.Button, AxisRange.Full, false), "Attack");
                            Assert(map0.CreateElementMap(29, Pole.Positive, 8, ControllerElementType.Axis, AxisRange.Positive, false), "Tool");
                            Assert(map0.CreateElementMap(10, Pole.Positive, 9, ControllerElementType.Axis, AxisRange.Positive, true), "Reload");
                            Assert(map0.CreateElementMap(6, Pole.Positive, 8, ControllerElementType.Button, AxisRange.Full, false), "Touch L");
                            Assert(map0.CreateElementMap(14, Pole.Positive, 9, ControllerElementType.Button, AxisRange.Full, false), "Touch R");
                            int[] sActs, sPoles, sElems, sTypes, sRanges, sInvs;
                            Extract(map0, out sActs, out sPoles, out sElems, out sTypes, out sRanges, out sInvs);

                            VitaControls.BeginVitaControlsSave();
                            VitaControls.StageVitaMapBindings(0, 0, sActs, sPoles, sElems, sTypes, sRanges, sInvs);
                            VitaControls.CommitVitaControlsSave();
                            Assert(VitaControls.LastSaveSucceeded, "production atomic CommitVitaControlsSave succeeded");
                            Assert(File.Exists(xmlPath) && !File.Exists(xmlPath + ".tmp"), "controls.xml written atomically with no leftover .tmp");

                            // Reload Default (layoutId=0) via production TryLoadVitaMapBindings into a fresh JoystickMap.
                            int[] pActs, pPoles, pElems, pTypes, pRanges, pInvs;
                            Assert(VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "TryLoadVitaMapBindings loads saved Default (0)");
                            var reloaded = MakeRealJoystickMap(0, 0);
                            reloaded.CreateElementMap(99, Pole.Positive, 1, ControllerElementType.Button, AxisRange.Full, false);
                            reloaded.ClearElementMaps();
                            for (int i = 0; i < pActs.Length; i++)
                                Assert(reloaded.CreateElementMap(pActs[i], (Pole)pPoles[i], pElems[i],
                                    (ControllerElementType)pTypes[i], (AxisRange)pRanges[i], pInvs[i] != 0), "restore " + i);
                            int[] rActs, rPoles, rElems, rTypes, rRanges, rInvs;
                            Extract(reloaded, out rActs, out rPoles, out rElems, out rTypes, out rRanges, out rInvs);
                            var sSet = new HashSet<string>(); var rSet = new HashSet<string>();
                            for (int i = 0; i < sActs.Length; i++) {
                                sSet.Add(string.Format("{0}:{1}:{2}:{3}:{4}:{5}", sActs[i], sPoles[i], sElems[i], sTypes[i], sRanges[i], sInvs[i]));
                                rSet.Add(string.Format("{0}:{1}:{2}:{3}:{4}:{5}", rActs[i], rPoles[i], rElems[i], rTypes[i], rRanges[i], rInvs[i]));
                            }
                            Assert(sSet.SetEquals(rSet), "real ControllerType.Joystick JoystickMap round-tripped identically");

                            // Real Alternate (layoutId=1) JoystickMap: no saved map -> gets Vita defaults without leaking Default's Touch L bind.
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 1, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "Alternate (1) has no saved entry");
                            var altMap = MakeRealJoystickMap(0, 1);
                            altMap.CreateElementMap(17, Pole.Positive, 4, ControllerElementType.Button, AxisRange.Full, false);
                            altMap.CreateElementMap(16, Pole.Positive, 5, ControllerElementType.Button, AxisRange.Full, false);
                            altMap.CreateElementMap(29, Pole.Positive, 4, ControllerElementType.Button, AxisRange.Full, false);
                            altMap.CreateElementMap(10, Pole.Positive, 5, ControllerElementType.Button, AxisRange.Full, false);
                            altMap.CreateElementMap(5, Pole.Positive, 8, ControllerElementType.Axis, AxisRange.Positive, false);
                            altMap.CreateElementMap(9, Pole.Positive, 9, ControllerElementType.Axis, AxisRange.Positive, false);
                            altMap.CreateElementMap(7, Pole.Positive, 9, ControllerElementType.Axis, AxisRange.Positive, false);
                            altMap.CreateElementMap(3, Pole.Positive, 0, ControllerElementType.Button, AxisRange.Full, false);
                            altMap.CreateElementMap(10, Pole.Positive, 9, ControllerElementType.Button, AxisRange.Full, false);
                            altMap.CreateElementMap(7, Pole.Positive, 1, ControllerElementType.Button, AxisRange.Full, false);
                            ApplyDefaultsOnMap(altMap);
                            Assert(altMap.AllMaps.Count == 8, "only duplicate Sprint and Reload removed");
                            bool altAim = false, altAtk = false, altTool = false, altRel = false, altTouchL = false;
                            foreach (var a in altMap.AllMaps) {
                                if (a.actionId == 5 && a.elementIdentifierId == 8 && a.elementType == ControllerElementType.Axis && a.axisRange == AxisRange.Positive) altAim = true;
                                if (a.actionId == 9 && a.elementIdentifierId == 9 && a.elementType == ControllerElementType.Axis && a.axisRange == AxisRange.Positive) altAtk = true;
                                if (a.actionId == 29 && a.elementIdentifierId == 4 && a.elementType == ControllerElementType.Button) altTool = true;
                                if (a.actionId == 10 && a.elementIdentifierId == 5 && a.elementType == ControllerElementType.Button) altRel = true;
                                if (a.actionId == 6 && a.elementIdentifierId == 8) altTouchL = true;
                            }
                            Assert(altAim && altAtk && altTool && altRel && !altTouchL,
                                   "real Alternate JoystickMap retained stock shoulder and rear assignments without leaking Default custom binds");
                            Assert(VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs) && pActs.Length == 6,
                                   "Default (0) custom binds still intact after applying Alternate defaults");

                            // 4. Strict full-document validation & merge abort on corrupt/truncated XML and read lock.
                            string validBytes = File.ReadAllText(xmlPath);
                            // 4a. Truncated XML (missing </VitaControls>) rejected on load AND aborts merge without overwriting file.
                            string trunc = validBytes.Replace("</VitaControls>", "");
                            File.WriteAllText(xmlPath, trunc);
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "truncated XML rejected cleanly");
                            VitaControls.BeginVitaControlsSave();
                            VitaControls.StageVitaMapBindings(0, 1, new[] { 5 }, new[] { 0 }, new[] { 4 }, new[] { 1 }, new[] { 0 }, new[] { 0 });
                            VitaControls.CommitVitaControlsSave();
                            Assert(!VitaControls.LastSaveSucceeded && File.ReadAllText(xmlPath) == trunc,
                                   "BeginVitaControlsSave aborts merge on corrupt/truncated file without clobbering");

                            // 4b. Trailing garbage after </VitaControls> rejected cleanly.
                            File.WriteAllText(xmlPath, validBytes + "GARBAGE\n");
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "trailing garbage rejects entire document");

                            // 4c. Malformed second map invalidates entire document (no partial acceptance of Map 0).
                            string badSecond = validBytes.Replace("</VitaControls>",
                                "<Map categoryId=\"0\" layoutId=\"1\">\n<Bind action=\"-5\" pole=\"0\" elem=\"4\" type=\"1\" range=\"0\" invert=\"0\" />\n</Map>\n</VitaControls>");
                            File.WriteAllText(xmlPath, badSecond);
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "malformed second map invalidates entire document");

                            // 4d. Strict tokenizer negatives: extra garbage attr in header, single/mixed-quote duplicate attrs.
                            File.WriteAllText(xmlPath, validBytes.Replace("<VitaControls version=\"1\">", "<VitaControls version=\"1\" garbage>"));
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "header with garbage token rejected");
                            File.WriteAllText(xmlPath, validBytes.Replace("version=\"1\"", "version=\"1\" version='1'"));
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                   "duplicate mixed-quote attribute rejected");

                            // 4e. Orphaned valid .bak recovery on both load and save merge; orphaned corrupt .bak aborts merge.
                            string bakPath = xmlPath + ".bak";
                            File.Delete(xmlPath);
                            File.WriteAllText(bakPath, validBytes);
                            Assert(VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs) && pActs.Length == 6,
                                   "orphaned valid .bak recovered on load");
                            Assert(File.Exists(xmlPath) && !File.Exists(bakPath), "orphaned valid .bak moved back to controls.xml");

                            File.Delete(xmlPath);
                            File.WriteAllText(bakPath, validBytes);
                            VitaControls.BeginVitaControlsSave();
                            VitaControls.StageVitaMapBindings(0, 2, new[] { 5 }, new[] { 0 }, new[] { 4 }, new[] { 1 }, new[] { 0 }, new[] { 0 });
                            VitaControls.CommitVitaControlsSave();
                            Assert(VitaControls.LastSaveSucceeded, "save merge recovered orphaned valid .bak");
                            Assert(VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs) && pActs.Length == 6 &&
                                   VitaControls.TryLoadVitaMapBindings(0, 2, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs) && pActs.Length == 1,
                                   "merged save kept Default (0) from orphaned .bak AND added East (2)");

                            File.Delete(xmlPath);
                            File.WriteAllText(bakPath, "<VitaControls version=\"1\" corrupt>\n");
                            VitaControls.BeginVitaControlsSave();
                            VitaControls.StageVitaMapBindings(0, 1, new[] { 5 }, new[] { 0 }, new[] { 4 }, new[] { 1 }, new[] { 0 }, new[] { 0 });
                            VitaControls.CommitVitaControlsSave();
                            Assert(!VitaControls.LastSaveSucceeded && !File.Exists(xmlPath) && File.Exists(bakPath),
                                   "orphaned corrupt .bak aborts merge and preserves .bak");
                            File.Delete(bakPath);

                            // 4f. Restore valid file, hold exclusive lock to simulate read failure -> merge aborts & preserves valid file.
                            File.WriteAllText(xmlPath, validBytes);
                            using (var fs = new FileStream(xmlPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                                VitaControls.BeginVitaControlsSave();
                                VitaControls.StageVitaMapBindings(0, 1, new[] { 5 }, new[] { 0 }, new[] { 4 }, new[] { 1 }, new[] { 0 }, new[] { 0 });
                                VitaControls.CommitVitaControlsSave();
                                Assert(!VitaControls.LastSaveSucceeded, "read-error merge aborts cleanly");
                            }
                            Assert(File.ReadAllText(xmlPath) == validBytes, "read-error abort preserved original valid controls.xml");

                            // 4g. Orphaned unreadable .bak (controls.xml absent, controls.xml.bak locked) -> load fails cleanly
                            //     and save merge aborts without creating controls.xml or deleting/corrupting .bak.
                            File.Delete(xmlPath);
                            File.WriteAllText(bakPath, validBytes);
                            using (var fs = new FileStream(bakPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                                Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out pActs, out pPoles, out pElems, out pTypes, out pRanges, out pInvs),
                                       "orphaned unreadable .bak fails load cleanly");
                                VitaControls.BeginVitaControlsSave();
                                VitaControls.StageVitaMapBindings(0, 1, new[] { 5 }, new[] { 0 }, new[] { 4 }, new[] { 1 }, new[] { 0 }, new[] { 0 });
                                VitaControls.CommitVitaControlsSave();
                                Assert(!VitaControls.LastSaveSucceeded, "orphaned unreadable .bak aborts save merge cleanly");
                            }
                            Assert(!File.Exists(xmlPath) && File.Exists(bakPath) && File.ReadAllText(bakPath) == validBytes,
                                   "orphaned unreadable .bak abort preserved .bak and did not write controls.xml");
                            File.Delete(bakPath);

                            // 5. ControllerMapSaveData generic helper works without __Rewind.
                            MethodInfo cmsdGen = null;
                            foreach (var m in typeof(ControllerMapSaveData).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                                if (m.Name == "dSubCKSikOaufAaxCnPWeKqiPeHk" && m.IsGenericMethodDefinition) { cmsdGen = m; break; }
                            object sd = cmsdGen.MakeGenericMethod(typeof(JoystickMapSaveData)).Invoke(null, new object[] { joy, map0 });
                            Assert(sd is JoystickMapSaveData && ((JoystickMapSaveData)sd).map == map0, "ControllerMapSaveData generic helper works");
                        } finally {
                            VitaControls.SetControlsPathOverrideForTest(null);
                            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                        }
                        return 0;
                    }
                }
            """, encoding="utf-8")
            build = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-out:LiveRewired.exe",
                 "-r:Rewired_Core.dll", "-r:FmodCompat.dll", "-r:UnityEngine.CoreModule.dll", "LiveRewired.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "LiveRewired.exe")]
            run = subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)


def text(value):
    return struct.pack("<Bi", 1, len(value)) + value.encode("utf-16-le")


def array(name, count, content):
    node = b"\x2f" + struct.pack("<i", 0) + text("Fixture") + struct.pack("<i", 0)
    return b"\x01" + text(name) + node + b"\x06" + struct.pack("<q", count) + content + b"\x07\x05"


class RoomHelpers(unittest.TestCase):
    def test_tmp_markup_colors_and_tabs(self):
        csc = _find_csc()
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires a C# compiler and runtime")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "Fixture.cs").write_text("""
                using Signalis;
                using UnityEngine;
                namespace UnityEngine {
                    public struct Color32 {
                        public byte r,g,b,a;
                        public Color32(byte r, byte g, byte b, byte a) {
                            this.r=r; this.g=g; this.b=b; this.a=a;
                        }
                    }
                }
                class Fixture {
                    static int Main() {
                        var m = new TmpMarkup(12, new Color32(255,255,255,128), 20f, 4);
                        if (m.Tag("<style=ab>",1,9,1) != ('a'*33 ^ 'b')) return 1;
                        m.Style("<b><color=#c06040FF>");
                        m.Tag("<#0099aa20>",1,10,3);
                        m.Tag("</color>",1,7,4);
                        m.Tag("</style>",1,7,5);
                        if (m.ColorAt(0).r != 255 || m.ColorAt(2).r != 192 || m.ColorAt(2).a != 128 ||
                            m.ColorAt(3).g != 153 || m.ColorAt(3).a != 32 || m.ColorAt(4).b != 64 ||
                            m.ColorAt(5).r != 255) return 2;
                        m.Tag("<color=#badhex>",1,14,6);
                        if (m.ColorAt(6).r != 255) return 3;
                        if (TmpMarkup.NextTab(3,4) != 4 || TmpMarkup.NextTab(4,4) != 8 ||
                            TmpMarkup.NextTab(2,0) != 2) return 4;
                        float x;
                        m.Tag("<pos=70%>",1,8,7);
                        m.Tag("<color=#ff0000>",1,14,7);
                        m.Tag("<POS=12.5%>",1,10,8);
                        m.Tag("<pos=0%>",1,7,9);
                        m.Tag("<pos=bad%>",1,9,10);
                        if (m.TryPosition(6,200,out x) || !m.TryPosition(7,200,out x) || x != 140 ||
                            !m.TryPosition(8,200,out x) || x != 25 ||
                            !m.TryPosition(9,200,out x) || x != 0 || m.TryPosition(10,200,out x)) return 5;
                        if (!m.TryPosition(7,120,out x) || x != 84 || m.ColorAt(7).g != 0) return 6;
                        var layout = new TmpMarkup(20, new Color32(), 20f, 4);
                        layout.Tag("<mspace=1.2em>",1,13,2);
                        layout.Tag("<#123456>",1,8,4);
                        layout.Tag("</mspace>",1,8,6);
                        layout.Tag("<mspace=0.6>",1,11,9);
                        if (layout.CellAt(1) != 0 || layout.CellAt(2) != 6 || layout.CellAt(5) != 6 ||
                            layout.CellAt(6) != 0 || layout.CellAt(10) != 0.6f) return 7;
                        string book = TmpMarkup.PageBreaks("<page>a\\na\\nb\\n<page>d<PAGE>");
                        if (book != "\\fa\\na\\nb\\n\\fd\\f") return 8;
                        int[] chars = new int[book.Length];
                        bool[] draw = new bool[book.Length];
                        for (int i = 0; i < book.Length; ++i) {
                            chars[i] = book[i];
                            draw[i] = book[i] > 32;
                        }
                        // A cover, a three-line section flowing onto a second page,
                        // another section, and an intentional blank final page.
                        foreach (int request in new[] { 1,2,3,4,5,8,4,3,2,1,0 }) {
                            int[] starts = { 0,1,3,5,7,8,10 };
                            int[] ends = { 0,2,4,6,7,9,10 };
                            float[] widths = { 0,1,2,3,0,4,0 };
                            int count = chars.Length, lines = starts.Length, quads;
                            int pages = TmpMarkup.SelectPage(chars, starts, ends, widths, draw,
                                request, 40, 20, 1, 2, ref count, ref lines, out quads);
                            if (pages != 5) return 9;
                            if (request <= 1 || request >= 5) {
                                if (quads != 0 || count != 0 || lines != 0) return 10;
                            } else {
                                int first = request == 2 ? 1 : request == 3 ? 5 : 8;
                                if (starts[0] != first || quads != 1 || widths[0] != (request == 2 ? 1 : request))
                                    return 11;
                            }
                        }
                        var heading = new TmpMarkup(20, new Color32(), 16f, 4);
                        heading.Tag("<align=center>",1,13,2);
                        heading.Tag("</align>",1,7,12);
                        if (heading.AlignmentAt(0,1) != 1 || heading.AlignmentAt(2,1) != 2 ||
                            heading.AlignmentAt(10,1) != 2 || heading.AlignmentAt(12,1) != 1) return 12;
                        if (TmpMarkup.IsTagStart("< 01 / 03 >",0) || TmpMarkup.IsTagStart("<",0) ||
                            TmpMarkup.IsTagStart("<2nm average <style=red>",0) ||
                            !TmpMarkup.IsTagStart("</style>",0) || !TmpMarkup.IsTagStart("<#123456>",0) ||
                            !TmpMarkup.IsTagStart("<alpha=#00>",0)) return 14;
                        var footer = new TmpMarkup(24, new Color32(250,240,230,128), 20f, 4);
                        footer.Tag("<alpha=#00>",1,10,0);
                        footer.Tag("</color>",1,7,2);
                        if (footer.ColorAt(0).a != 0 || footer.ColorAt(2).a != 128 || footer.ColorAt(1).r != 250) return 15;
                        const string cover = "<alpha=#00><alpha=#00>< </color><alpha=#00>00 / 00</color> >";
                        int printed = 0;
                        for (int i = 0; i < cover.Length; ++i) {
                            if (cover[i] == '<' && TmpMarkup.IsTagStart(cover, i)) {
                                int close = cover.IndexOf('>', i);
                                footer.Tag(cover, i+1, close, printed);
                                i = close;
                            } else ++printed;
                        }
                        if (footer.ColorAt(8).a != 0 || footer.ColorAt(10).a != 128) return 16;
                        return 0;
                    }
                }
            """, encoding="utf-8")
            subprocess.run([str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:Check.exe",
                            "Fixture.cs", str(ROOT / "recovered/compat/TmpMarkup.cs")], cwd=tmp, check=True)
            cmd = [str(tmp / "Check.exe")]
            subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, check=True)

    def test_vita_pass_csharp5(self):
        csc = _find_csc()
        cecil = WORK / "Mono.Cecil.dll"
        if csc is None or not cecil.is_file():
            self.skipTest("requires C# 5 compiler and Cecil")
        # Test language compatibility in isolation. The repair stage exercises
        # the real pass host, including branch expansion and stack checks.
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "Host.cs").write_text("""
                using System.Collections.Generic;
                using Mono.Cecil;
                using Mono.Cecil.Cil;
                static class PlatformStubs {
                    public static void CheckStacks(ISet<MethodDefinition> methods, string tag, List<string> errors) {}
                }
                static class AssemblyRefs {
                    public static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types) { return types; }
                }
                namespace Repairs { static class Cleanup { public static void LongBranches(MethodBody body) {} } }
            """, encoding="utf-8")
            result = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-target:library", "-out:VitaOpt.dll",
                 "-r:" + str(cecil), "Host.cs", str(ROOT / "recovered/passes/VitaOpt.cs")],
                cwd=tmp, text=True, capture_output=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

            # Synthetic AstarPathfindingProject.dll patched by real VitaOpt.Run() and executed under CLR:
            # verifies (a) 5 promoted private fields cause 0 FieldAccessException, (b) empty->nonempty queue
            # transitions & terminate wake TickNonMultithreaded, (c) HandleOnEnableCallback sets __vitaSawClipper.
            (tmp / "FmodCompat.cs").write_text("""
                namespace Signalis {
                    public static class VitaRuntime { public static bool IsVita() { return true; } }
                }
            """, encoding="utf-8")
            r_fc = subprocess.run([str(csc), "-nologo", "-langversion:5", "-target:library",
                "-out:FmodCompat.dll", "FmodCompat.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_fc.returncode, 0, r_fc.stdout + r_fc.stderr)
            (tmp / "AstarSynth.cs").write_text("""
                using System; using System.Collections; using System.Collections.Generic;
                namespace UnityEngine { public static class Application { public static bool isPlaying { get { return true; } } } }
                namespace Pathfinding {
                    public class Path {}
                    public class NavmeshClipper {
                        static List<NavmeshClipper> _all = new List<NavmeshClipper>();
                        public static List<NavmeshClipper> allEnabled { get { return _all; } }
                    }
                    public class NavmeshUpdates {
                        public int updateCalls;
                        public void HandleOnEnableCallback(NavmeshClipper c) {}
                        public void Update() { updateCalls++; }
                    }
                    public class PathReturnQueue {
                        public Queue<Path> pathReturnQueue = new Queue<Path>();
                        public int returnCalls;
                        public void ReturnPaths(bool timeSlice) { returnCalls++; }
                    }
                    public class ThreadControlQueue {
                        private Path head;
                        private bool starving;
                        private bool terminate;
                        public void SetState(Path h, bool s, bool t) { head = h; starving = s; terminate = t; }
                    }
                    public class PathProcessor {
                        public ThreadControlQueue queue = new ThreadControlQueue();
                        public IEnumerator threadCoroutine;
                        public int moveNextCalls;
                        public class FakeCoro : IEnumerator {
                            private int state_val;
                            private bool blocked_val;
                            public PathProcessor owner;
                            public object Current { get { return null; } }
                            public void Reset() {}
                            public void SetCoro(int st, bool blk) { state_val = st; blocked_val = blk; }
                            public bool MoveNext() { owner.moveNextCalls++; return true; }
                        }
                        public void TickNonMultithreaded() { if (threadCoroutine != null) threadCoroutine.MoveNext(); }
                    }
                }
                public class AstarPath { public int upd; public void Update() { if (UnityEngine.Application.isPlaying) upd++; } }
            """, encoding="utf-8")
            r_as = subprocess.run([str(csc), "-nologo", "-langversion:5", "-target:library",
                "-out:AstarPathfindingProject.dll", "AstarSynth.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_as.returncode, 0, r_as.stdout + r_as.stderr)
            (tmp / "PatchAstar.cs").write_text("""
                using System; using System.Collections.Generic; using System.Linq; using Mono.Cecil;
                class PatchAstar {
                    static int Main() {
                        var rp = new ReaderParameters();
                        var res = new DefaultAssemblyResolver(); res.AddSearchDirectory("."); rp.AssemblyResolver = res;
                        var asm = AssemblyDefinition.ReadAssembly("AstarPathfindingProject.dll", rp);
                        // Rename FakeCoro + its private fields to compiler-generated names matching A*.
                        var pp = asm.MainModule.GetType("Pathfinding.PathProcessor");
                        var coro = pp.NestedTypes.First(t => t.Name == "FakeCoro");
                        coro.Name = "<CalculatePaths>d__36";
                        coro.Fields.First(f => f.Name == "state_val").Name = "<>1__state";
                        coro.Fields.First(f => f.Name == "blocked_val").Name = "<blockedBefore>5__5";
                        var log = new List<string>(); var errs = new List<string>();
                        int n = VitaOpt.Run(asm.MainModule, log, errs);
                        if (errs.Count > 0 || n < 3) { Console.Error.WriteLine(string.Join("; ", errs)); return 2; }
                        var tcq = asm.MainModule.GetType("Pathfinding.ThreadControlQueue");
                        foreach (var f in new[] {
                            coro.Fields.First(x => x.Name == "<>1__state"),
                            coro.Fields.First(x => x.Name == "<blockedBefore>5__5"),
                            tcq.Fields.First(x => x.Name == "head"),
                            tcq.Fields.First(x => x.Name == "starving"),
                            tcq.Fields.First(x => x.Name == "terminate")
                        }) {
                            if ((f.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Assembly) return 3;
                        }
                        asm.Write("AstarPatched.dll");
                        asm.Dispose();
                        System.IO.File.Delete("AstarPathfindingProject.dll");
                        System.IO.File.Move("AstarPatched.dll", "AstarPathfindingProject.dll");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            r_pa = subprocess.run([str(csc), "-nologo", "-langversion:5", "-out:PatchAstar.exe",
                "-r:" + str(cecil), "Host.cs", str(ROOT / "recovered/passes/VitaOpt.cs"), "PatchAstar.cs"],
                cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_pa.returncode, 0, r_pa.stdout + r_pa.stderr)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            cmd_pa = [str(tmp / "PatchAstar.exe")]
            run_pa = subprocess.run(cmd_pa if os.name == "nt" else ["mono", *cmd_pa], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(run_pa.returncode, 0, run_pa.stdout + run_pa.stderr)
            (tmp / "RunAstar.cs").write_text("""
                using System; using System.Reflection; using Pathfinding;
                class RunAstar {
                    static void Check(bool ok, string msg) { if (!ok) throw new Exception("FAIL: " + msg); }
                    static int Main() {
                        var pp = new PathProcessor();
                        var coroT = typeof(PathProcessor).GetNestedType("<CalculatePaths>d__36", BindingFlags.Public | BindingFlags.NonPublic);
                        var coro = Activator.CreateInstance(coroT);
                        coroT.GetField("owner").SetValue(coro, pp);
                        var setCoro = coroT.GetMethod("SetCoro");
                        pp.threadCoroutine = (System.Collections.IEnumerator)coro;
                        // 1. Empty idle queue (state=1, blockedBefore=true, head=null, starving=true, !terminate) -> skips MoveNext!
                        setCoro.Invoke(coro, new object[] { 1, true });
                        pp.queue.SetState(null, true, false);
                        pp.TickNonMultithreaded();
                        Check(pp.moveNextCalls == 0, "idle empty queue skips MoveNext without FieldAccessException");
                        // 2. Empty -> non-empty queue transition wakes immediately!
                        pp.queue.SetState(new Path(), true, false);
                        pp.TickNonMultithreaded();
                        Check(pp.moveNextCalls == 1, "non-empty queue wakes MoveNext");
                        // 3. Return to empty idle skips again, terminate=true wakes immediately!
                        pp.queue.SetState(null, true, false);
                        pp.TickNonMultithreaded();
                        Check(pp.moveNextCalls == 1, "returns to idle skip when queue empties");
                        pp.queue.SetState(null, true, true);
                        pp.TickNonMultithreaded();
                        Check(pp.moveNextCalls == 2, "terminate=true wakes MoveNext");
                        // 4. NavmeshUpdates: skips Update() when 0 clippers; HandleOnEnableCallback enables Update() even if allEnabled is empty!
                        var nu = new NavmeshUpdates();
                        NavmeshClipper.allEnabled.Clear();
                        nu.Update();
                        Check(nu.updateCalls == 0, "NavmeshUpdates skips when 0 clippers");
                        nu.HandleOnEnableCallback(new NavmeshClipper());
                        nu.Update();
                        Check(nu.updateCalls == 1, "HandleOnEnableCallback sets __vitaSawClipper so Update runs even with empty allEnabled");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            r_ra = subprocess.run([str(csc), "-nologo", "-langversion:5", "-out:RunAstar.exe",
                "-r:AstarPathfindingProject.dll", "-r:FmodCompat.dll", "RunAstar.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_ra.returncode, 0, r_ra.stdout + r_ra.stderr)
            cmd_ra = [str(tmp / "RunAstar.exe")]
            run_ra = subprocess.run(cmd_ra if os.name == "nt" else ["mono", *cmd_ra], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(run_ra.returncode, 0, run_ra.stdout + run_ra.stderr)

            # Synthetic Rewired_Core.dll patched by real VitaOpt.Run() and executed under CLR:
            # models ActionData (GPleNSRyMITftFHQfeXocMLFaCN) exact state/prevState/lastUpdateFrame/EndUpdate
            # state machine and verifies: (a) boot state=2 settles 2->1 (frame 1) and prevState 2->1 (frame 2),
            # (b) after CanSkipIdleRewiredCore skips idle frames, the VERY FIRST press fires GetButtonDown()==true
            # without clearDown eating it, (c) during active frames untouched buttons keep lastUpdateFrame fresh
            # so EndUpdate does NOT reset state=2 and their VERY FIRST press also fires GetButtonDown()==true.
            (tmp / "FmodCompatRew.cs").write_text("""
                namespace Signalis {
                    public static class VitaRuntime {
                        public static bool IdleSkip;
                        public static int ResetCalls;
                        public static bool IsVita() { return true; }
                        public static bool TryGetAxis(int j, int a, out float v) { v = 0f; return true; }
                        public static bool TryGetButton(int j, int b, out bool v) { v = false; return true; }
                        public static int PollVitaJoystickFast(int j, float[] raw, bool[] cal) { return 0; }
                        public static void ResetRewiredIdle() { ResetCalls++; }
                        public static bool CanSkipIdleRewiredCore(int loop) { return IdleSkip && loop == 0; }
                        public static string[] GetJoystickNames() { return new string[0]; }
                    }
                }
            """, encoding="utf-8")
            r_fcr = subprocess.run([str(csc), "-nologo", "-langversion:5", "-target:library",
                "-out:FmodCompat.dll", "FmodCompatRew.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_fcr.returncode, 0, r_fcr.stdout + r_fcr.stderr)
            (tmp / "RewiredSynth.cs").write_text("""
                namespace UnityEngine {
                    public static class Input { public static string[] GetJoystickNames() { return new string[0]; } }
                }
                namespace Rewired.Data {
                    public class ConfigVars { public bool GetPlatformVar_disableKeyboard() { return false; } }
                }
                namespace Rewired {
                    public class UnityUnifiedMouseSource { public void UpdateInputData(int a) {} }
                    public class InputManager_Base {
                        public void FixedUpdate() { UnityEngine.Input.GetJoystickNames(); }
                        public void LateUpdate() {}
                    }
                    public class ThreadSafeUnityInput {
                        public void Update() {}
                        public class Mouse { public void Update() {} }
                        public class Keyboard { public void Update() {} }
                    }
                    public class Controller {
                        public int _type;
                        public bool enabled { get { return true; } }
                    }
                    public static class UnityInputHelper {
                        public static float GetJoystickAxisValueByJoystickId(int id, int ax) { return 0f; }
                        public static float GetJoystickAxisRawValueByJoystickId(int id, int ax) { return 0f; }
                        public static float GetJoystickAxisValueByJoystickIndex(int ix, int ax) { return 0f; }
                        public static float GetJoystickAxisRawValueByJoystickIndex(int ix, int ax) { return 0f; }
                        public static bool GetJoystickButtonValueByJoystickId(int id, int b) { return false; }
                        public static bool GetJoystickButtonValueByJoystickIndex(int ix, int b) { return false; }
                    }
                    public class Player {
                        public class ControllerHelper {
                            public void INeSoLUJWFDoTUtbhkwwNjvgNuB(int a) {}
                        }
                    }
                }
                public class ZpmijvYLlfoeyrwRFxAigEqvAXD {
                    public void SetUnityJoystickId(int a, int b) {}
                    public class SLKbGxbefIoyxmTrdMqskCIkfAEg {
                        public int pqTtSCngKtHengXqufyfMylPsXx;
                        public float[] rWiAWVoJTMblSocoQCxNUicQsuo;
                        public bool[] QiTJClSjNxhpvsohfEtfXmPbhMjA;
                        public int unityId { set {} }
                        public void zxqRxkJsyHvgUlYXlmVgsyIPGmZ() {}
                        public void QLZdJmwnUkddZisUnLmixtMACSh() {}
                        public void tBKrLfYPPsCTkwPzdLrcQWDVbK() {}
                        public void Update() { zxqRxkJsyHvgUlYXlmVgsyIPGmZ(); QLZdJmwnUkddZisUnLmixtMACSh(); }
                    }
                }
                public class AYsdKyoSdUZuLebsxarNdnEZZsG {
                    public void xozDTcGUrsCTUDmjINWIvPSceAOJ(int a, int b, int c) {}
                }
                public class GPleNSRyMITftFHQfeXocMLFaCN {
                    public static uint QlnELcaCjSiiXMPKNBpQuwrGIxTQ;
                    public int muEZuQHRwTjXoLSVQBhIFRNPRcR;
                    public int XnEqnXoBZchkOBsZxwDntoKWdQy;
                    public bool LrDEkGFBOYrozNjxDDQriLcOTFpr;
                    public uint YDrfRKTTbcQcrkLbMTMOPSXjgnI;
                    public uint cBOeKhAmtMUMusvZaYFHPqVcDrGQ;
                    public bool myygFGUYwVkbYoENzzrjKAvpIsE;
                    public int buttonFlags;
                    public GPleNSRyMITftFHQfeXocMLFaCN() { muEZuQHRwTjXoLSVQBhIFRNPRcR = 2; }
                    public static void HjRlhUiliGBbcJVqdBFyOCpEbevt(int updateLoop) {
                        QlnELcaCjSiiXMPKNBpQuwrGIxTQ++;
                    }
                    public void HcSucfwIrCvxYMiQJPHNbjVGaGW(bool hasInput) {
                        if (YDrfRKTTbcQcrkLbMTMOPSXjgnI != QlnELcaCjSiiXMPKNBpQuwrGIxTQ) {
                            int prev = muEZuQHRwTjXoLSVQBhIFRNPRcR;
                            YDrfRKTTbcQcrkLbMTMOPSXjgnI = QlnELcaCjSiiXMPKNBpQuwrGIxTQ;
                            if (XnEqnXoBZchkOBsZxwDntoKWdQy != prev) XnEqnXoBZchkOBsZxwDntoKWdQy = prev;
                            if (!LrDEkGFBOYrozNjxDDQriLcOTFpr) {
                                if (prev == 2) muEZuQHRwTjXoLSVQBhIFRNPRcR = 1;
                            } else {
                                buttonFlags &= ~2;
                            }
                        }
                        if (!hasInput) return;
                        if (cBOeKhAmtMUMusvZaYFHPqVcDrGQ != QlnELcaCjSiiXMPKNBpQuwrGIxTQ) {
                            cBOeKhAmtMUMusvZaYFHPqVcDrGQ = QlnELcaCjSiiXMPKNBpQuwrGIxTQ;
                            if (!LrDEkGFBOYrozNjxDDQriLcOTFpr) {
                                if (XnEqnXoBZchkOBsZxwDntoKWdQy == 2) myygFGUYwVkbYoENzzrjKAvpIsE = true;
                                muEZuQHRwTjXoLSVQBhIFRNPRcR = 0;
                                LrDEkGFBOYrozNjxDDQriLcOTFpr = true;
                                buttonFlags = 3; // down (2) | held (1)
                            } else {
                                buttonFlags = 1; // held only
                            }
                        }
                    }
                    public void KHYtcbnfbLxgndXEchlCczVBUTK() {
                        if (YDrfRKTTbcQcrkLbMTMOPSXjgnI != QlnELcaCjSiiXMPKNBpQuwrGIxTQ) {
                            // roAugCmsv...(false): stale update resets state to 2 (dormant)!
                            muEZuQHRwTjXoLSVQBhIFRNPRcR = 2;
                            LrDEkGFBOYrozNjxDDQriLcOTFpr = false;
                            buttonFlags = 0;
                            return;
                        }
                        if (muEZuQHRwTjXoLSVQBhIFRNPRcR == 1) return;
                        if (myygFGUYwVkbYoENzzrjKAvpIsE) {
                            buttonFlags &= ~2; // ClearButtonDownBits!
                            myygFGUYwVkbYoENzzrjKAvpIsE = false;
                        }
                        if (cBOeKhAmtMUMusvZaYFHPqVcDrGQ != QlnELcaCjSiiXMPKNBpQuwrGIxTQ) {
                            // roAugCmsv...(true): released -> state = 1, active = false
                            muEZuQHRwTjXoLSVQBhIFRNPRcR = 1;
                            LrDEkGFBOYrozNjxDDQriLcOTFpr = false;
                            buttonFlags = 0;
                        }
                    }
                    public bool GetButtonDown() { return (buttonFlags & 2) != 0; }
                }
                public class rPqDGiaNrBrSNDKPFWLaHekLakh {
                    public GPleNSRyMITftFHQfeXocMLFaCN[] actions;
                    public bool[] nextInput;
                    public int fullUpdates;
                    public void xozDTcGUrsCTUDmjINWIvPSceAOJ(int updateLoop) {
                        fullUpdates++;
                        GPleNSRyMITftFHQfeXocMLFaCN.HjRlhUiliGBbcJVqdBFyOCpEbevt(updateLoop);
                        for (int i = 0; i < actions.Length; i++)
                            actions[i].HcSucfwIrCvxYMiQJPHNbjVGaGW(nextInput[i]);
                        for (int i = 0; i < actions.Length; i++)
                            if (actions[i].muEZuQHRwTjXoLSVQBhIFRNPRcR != 2)
                                actions[i].KHYtcbnfbLxgndXEchlCczVBUTK();
                    }
                }
            """, encoding="utf-8")
            r_rs = subprocess.run([str(csc), "-nologo", "-langversion:5", "-target:library",
                "-out:Rewired_Core.dll", "RewiredSynth.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_rs.returncode, 0, r_rs.stdout + r_rs.stderr)
            (tmp / "PatchRewired.cs").write_text("""
                using System; using System.Collections.Generic; using Mono.Cecil;
                class PatchRewired {
                    static int Main() {
                        var rp = new ReaderParameters();
                        var res = new DefaultAssemblyResolver(); res.AddSearchDirectory("."); rp.AssemblyResolver = res;
                        var asm = AssemblyDefinition.ReadAssembly("Rewired_Core.dll", rp);
                        var log = new List<string>(); var errs = new List<string>();
                        int n = VitaOpt.Run(asm.MainModule, log, errs);
                        if (errs.Count > 0 || n < 15) { Console.Error.WriteLine("n=" + n + " errs=" + string.Join("; ", errs)); return 2; }
                        asm.Write("RewiredPatched.dll");
                        asm.Dispose();
                        System.IO.File.Delete("Rewired_Core.dll");
                        System.IO.File.Move("RewiredPatched.dll", "Rewired_Core.dll");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            r_pr = subprocess.run([str(csc), "-nologo", "-langversion:5", "-out:PatchRewired.exe",
                "-r:" + str(cecil), "Host.cs", str(ROOT / "recovered/passes/VitaOpt.cs"), "PatchRewired.cs"],
                cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_pr.returncode, 0, r_pr.stdout + r_pr.stderr)
            cmd_pr = [str(tmp / "PatchRewired.exe")]
            run_pr = subprocess.run(cmd_pr if os.name == "nt" else ["mono", *cmd_pr], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(run_pr.returncode, 0, run_pr.stdout + run_pr.stderr)
            (tmp / "RunRewired.cs").write_text("""
                using System; using Signalis;
                class RunRewired {
                    static void Check(bool ok, string msg) { if (!ok) throw new Exception("FAIL: " + msg); }
                    static int Main() {
                        var btnR = new GPleNSRyMITftFHQfeXocMLFaCN();
                        var btnCross = new GPleNSRyMITftFHQfeXocMLFaCN();
                        var core = new rPqDGiaNrBrSNDKPFWLaHekLakh();
                        core.actions = new[] { btnR, btnCross };
                        core.nextInput = new[] { false, false };
                        // Settle frame 1: state transitions 2 -> 1, prevState -> 2.
                        VitaRuntime.IdleSkip = false;
                        core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        Check(btnR.muEZuQHRwTjXoLSVQBhIFRNPRcR == 1 && btnR.XnEqnXoBZchkOBsZxwDntoKWdQy == 2, "frame 1 wakes state 2->1");
                        // Settle frame 2: prevState transitions 2 -> 1, state stays 1.
                        core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        Check(btnR.muEZuQHRwTjXoLSVQBhIFRNPRcR == 1 && btnR.XnEqnXoBZchkOBsZxwDntoKWdQy == 1, "frame 2 settles prevState 2->1");
                        // Settle frame 3: stays settled (lastUpdateFrame updated so EndUpdate does NOT reset state=2).
                        core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        Check(btnR.muEZuQHRwTjXoLSVQBhIFRNPRcR == 1 && btnR.XnEqnXoBZchkOBsZxwDntoKWdQy == 1, "frame 3 stays settled");
                        // Simulated settled-idle skip (frames 4..8): CoreInputManager skips body while advancing frame counter.
                        VitaRuntime.IdleSkip = true;
                        int before = core.fullUpdates;
                        uint frameBefore = GPleNSRyMITftFHQfeXocMLFaCN.QlnELcaCjSiiXMPKNBpQuwrGIxTQ;
                        for (int i = 0; i < 5; i++) core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        Check(core.fullUpdates == before && GPleNSRyMITftFHQfeXocMLFaCN.QlnELcaCjSiiXMPKNBpQuwrGIxTQ == frameBefore + 5u
                              && btnR.YDrfRKTTbcQcrkLbMTMOPSXjgnI == frameBefore && btnCross.YDrfRKTTbcQcrkLbMTMOPSXjgnI == frameBefore,
                              "CanSkipIdleRewiredCore advances static frame by 5 without touching action timestamps");
                        // Frame 9: VERY FIRST PRESS of R (while Cross remains unpressed)!
                        VitaRuntime.IdleSkip = false;
                        core.nextInput[0] = true; core.nextInput[1] = false;
                        core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        uint wakeFrame = GPleNSRyMITftFHQfeXocMLFaCN.QlnELcaCjSiiXMPKNBpQuwrGIxTQ;
                        Check(wakeFrame == frameBefore + 6u && btnR.YDrfRKTTbcQcrkLbMTMOPSXjgnI == wakeFrame && btnCross.YDrfRKTTbcQcrkLbMTMOPSXjgnI == wakeFrame,
                              "both action timestamps match static current frame on wakeup");
                        Check(btnR.GetButtonDown() && btnR.LrDEkGFBOYrozNjxDDQriLcOTFpr && btnR.muEZuQHRwTjXoLSVQBhIFRNPRcR == 0,
                              "first press of R fires GetButtonDown immediately (NOT eaten)");
                        Check(btnCross.muEZuQHRwTjXoLSVQBhIFRNPRcR == 1 && btnCross.XnEqnXoBZchkOBsZxwDntoKWdQy == 1,
                              "untouched Cross stays state=1 during active frame (EndUpdate did NOT reset state=2)");
                        // Frame 10: release R, VERY FIRST PRESS of Cross!
                        core.nextInput[0] = false; core.nextInput[1] = true;
                        core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        Check(!btnR.LrDEkGFBOYrozNjxDDQriLcOTFpr && btnR.muEZuQHRwTjXoLSVQBhIFRNPRcR == 1, "R released cleanly to state=1");
                        Check(btnCross.GetButtonDown() && btnCross.LrDEkGFBOYrozNjxDDQriLcOTFpr && btnCross.muEZuQHRwTjXoLSVQBhIFRNPRcR == 0,
                              "first press of Cross after active frame fires GetButtonDown immediately (NOT eaten)");
                        // Frame 11: release Cross, second press of R fires GetButtonDown immediately.
                        core.nextInput[0] = true; core.nextInput[1] = false;
                        core.xozDTcGUrsCTUDmjINWIvPSceAOJ(0);
                        Check(btnR.GetButtonDown(), "subsequent press of R fires GetButtonDown immediately");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            r_rr = subprocess.run([str(csc), "-nologo", "-langversion:5", "-out:RunRewired.exe",
                "-r:Rewired_Core.dll", "-r:FmodCompat.dll", "RunRewired.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_rr.returncode, 0, r_rr.stdout + r_rr.stderr)
            cmd_rr = [str(tmp / "RunRewired.exe")]
            run_rr = subprocess.run(cmd_rr if os.name == "nt" else ["mono", *cmd_rr], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(run_rr.returncode, 0, run_rr.stdout + run_rr.stderr)

    def test_rewired_controller_template_ctor_csharp5_and_behavior(self):
        csc = _find_csc()
        cecil = WORK / "Mono.Cecil.dll"
        if not cecil.is_file():
            env_cecil = os.environ.get("MONO_CECIL", "")
            if env_cecil and Path(env_cecil).is_file():
                cecil = Path(env_cecil)
        if csc is None or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime, and Cecil")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "Host.cs").write_text("""
                using System.Collections.Generic;
                using Mono.Cecil;
                using Mono.Cecil.Cil;
                static class PlatformStubs {
                    public static void CheckStacks(ISet<MethodDefinition> methods, string tag, List<string> errors) {}
                    public static IEnumerable<Instruction> Default(MethodBody body, TypeReference type) { yield break; }
                    public static int Drop(ModuleDefinition module, string[] a, string[] b, string tag, List<string> log, List<string> errors) { return 0; }
                }
                static class AssemblyRefs {
                    public static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types) { return types; }
                }
                namespace Repairs {
                    static class Cleanup { public static void LongBranches(MethodBody body) {} }
                    static class Engine { public static string Name(MethodDefinition m) { return m.FullName; } }
                }
            """, encoding="utf-8")
            r_comp = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-target:library", "-out:RewiredStubPass.dll",
                 "-r:" + str(cecil), "Host.cs", str(ROOT / "recovered/passes/RewiredStub.cs")],
                cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_comp.returncode, 0, r_comp.stdout + r_comp.stderr)

            (tmp / "SynthRewiredTemplate.cs").write_text("""
                using System;
                using System.Collections.Generic;
                using System.Collections.ObjectModel;
                public static class __Rewind {
                    public static void Note(string s) {}
                    public static T Opaque<T>(string s) { throw new NotSupportedException(s); }
                }
                public class FTRbVIakQDtduAElaDZqEnVrNpq : Rewired.IControllerTemplateAxisSource, Rewired.IControllerTemplateButtonSource {
                    public Rewired.ControllerTemplateElementType kind;
                    public Rewired.IControllerElementTarget target { get { return null; } }
                    public static FTRbVIakQDtduAElaDZqEnVrNpq vlHkkxaKIMBHKYWpINVenaDBhUm(Rewired.ControllerTemplateElementType t) {
                        return new FTRbVIakQDtduAElaDZqEnVrNpq { kind = t };
                    }
                }
                namespace Rewired {
                    public enum ControllerTemplateElementType { Axis = 0, Button = 1, ThumbStick = 2, DPad = 4, Stick = 5, Throttle = 6, Hat = 7, Yoke = 8, Stick6D = 9 }
                    public interface IControllerElementTarget {}
                    public interface IControllerTemplate {}
                    public interface IControllerTemplateElement { int id { get; } }
                    public interface IControllerTemplateAxis : IControllerTemplateElement {}
                    public interface IControllerTemplateButton : IControllerTemplateElement {}
                    public interface IControllerTemplateAxisSource {}
                    public interface IControllerTemplateButtonSource { IControllerElementTarget target { get; } }
                    public class Controller {}
                    public static class ReInput { public static int id { get { return 42; } } }
                    public static class Logger {
                        public static readonly List<string> Errors = new List<string>();
                        public static void LogError(object o) { Errors.Add(o != null ? o.ToString() : ""); }
                    }
                    namespace Utils {
                        public static class InputTools {
                            public static bool IsMappableType(ControllerTemplateElementType t) {
                                return t == ControllerTemplateElementType.Axis || t == ControllerTemplateElementType.Button;
                            }
                        }
                        namespace Classes.Data {
                            public class ADictionary<TK, TV> {
                                public readonly Dictionary<TK, TV> inner = new Dictionary<TK, TV>();
                                public void Add(TK k, TV v) { inner.Add(k, v); }
                            }
                        }
                    }
                    namespace Interfaces {
                        public interface IControllerElementIdentifierCommon_Internal {
                            int id { get; }
                            string name { get; }
                            string positiveName { get; }
                            string negativeName { get; }
                        }
                        public interface IControllerTemplateElementIdentifier : IControllerElementIdentifierCommon_Internal {
                            ControllerTemplateElementType elementType { get; }
                        }
                        public interface IControllerTemplateElementIdentifier_Editor : IControllerTemplateElementIdentifier {
                            string scriptingName { get; }
                            string alternateScriptingName { get; }
                        }
                    }
                    namespace Data.Mapping {
                        public interface IControllerTemplateMapSpecialElement_Internal { T GetMapping<T>(); }
                        public class ControllerTemplateSpecialElementMapping {}
                        public class ControllerTemplateThumbStickMapping : ControllerTemplateSpecialElementMapping { public int eid_axisX = -1, eid_axisY = -1, eid_button = -1; }
                        public class ControllerTemplateDPadMapping : ControllerTemplateSpecialElementMapping { public int eid_up = -1, eid_right = -1, eid_down = -1, eid_left = -1, eid_press = -1; }
                        public class ControllerTemplateStickMapping : ControllerTemplateSpecialElementMapping { public int eid_axisX = -1, eid_axisY = -1, eid_axisZ = -1; }
                        public class ControllerTemplateThrottleMapping : ControllerTemplateSpecialElementMapping { public int eid_axis = -1, eid_minDetent = -1; }
                        public class ControllerTemplateHatMapping : ControllerTemplateSpecialElementMapping { public int eid_up = -1, eid_upRight = -1, eid_right = -1, eid_downRight = -1, eid_down = -1, eid_downLeft = -1, eid_left = -1, eid_upLeft = -1; }
                        public class ControllerTemplateYokeMapping : ControllerTemplateSpecialElementMapping { public int eid_axisX = -1, eid_axisZ = -1; }
                        public class ControllerTemplateStick6DMapping : ControllerTemplateSpecialElementMapping { public int eid_positionX = -1, eid_positionY = -1, eid_positionZ = -1, eid_rotationX = -1, eid_rotationY = -1, eid_rotationZ = -1; }
                        public interface IHardwareControllerTemplateMap_Internal {
                            string name { get; }
                            Guid typeGuid { get; }
                            int GetElementIdentifierCount();
                            Interfaces.IControllerTemplateElementIdentifier GetTemplateElementIdentifier(int index);
                            Interfaces.IControllerTemplateElementIdentifier GetTemplateElementIdentifierById(int id);
                            IControllerTemplateMapSpecialElement_Internal GetSpecialTemplateElementByElementIdentifierId(int id);
                            FTRbVIakQDtduAElaDZqEnVrNpq GetAxisTarget(Controller c, int id);
                            FTRbVIakQDtduAElaDZqEnVrNpq GetButtonTarget(Controller c, int id);
                        }
                        public class HardwareJoystickTemplateMap {
                            public class SpecialElementEntry : IControllerTemplateMapSpecialElement_Internal {
                                public int elementIdentifierId = -1;
                                public string data;
                                T IControllerTemplateMapSpecialElement_Internal.GetMapping<T>() { return KlhgnhXplPACQcyFQECCfzOgSGLu<T>(); }
                                // Match real Rewired_Core private visibility so CLR visibility checks fail on direct calls.
                                private T KlhgnhXplPACQcyFQECCfzOgSGLu<T>() { throw new NotSupportedException("broken TinyJson"); }
                            }
                        }
                    }
                    public class ControllerTemplate : IControllerTemplate {
                        public class iHjuSiZpHAsmKbJhaDVJbfWZWjt {
                            public Controller QKvAbvGQCqsWmgnxkoolhIHttGup;
                            public Data.Mapping.IHardwareControllerTemplateMap_Internal ZKBvyRyczTghHfmeomFemJvhBiS;
                        }
                        public class YaxBHmiEXToVwhxMaTvPbcyzTpz {}
                        public class xrqwjVCopyODingacGCyftGDqkL : IControllerTemplateElement {
                            public int _id; public string _name, _pos, _neg; public FTRbVIakQDtduAElaDZqEnVrNpq _src;
                            public int id { get { return _id; } }
                        }
                        public class OPawqylOUKSSoTKmBZLjUVcWkAU : xrqwjVCopyODingacGCyftGDqkL, IControllerTemplateAxis {
                            public OPawqylOUKSSoTKmBZLjUVcWkAU(IControllerTemplate p, int id, string n, string pos, string neg, FTRbVIakQDtduAElaDZqEnVrNpq s, IList<YaxBHmiEXToVwhxMaTvPbcyzTpz> t) { _id = id; _name = n; _pos = pos; _neg = neg; _src = s; }
                            public static OPawqylOUKSSoTKmBZLjUVcWkAU vlHkkxaKIMBHKYWpINVenaDBhUm(IControllerTemplate p) { return new OPawqylOUKSSoTKmBZLjUVcWkAU(p, -1, "", "", "", null, null); }
                        }
                        public class paGpvlkMlOuzpAceKiNBtpmHPfR : xrqwjVCopyODingacGCyftGDqkL, IControllerTemplateButton {
                            public paGpvlkMlOuzpAceKiNBtpmHPfR(IControllerTemplate p, int id, string n, string pos, string neg, FTRbVIakQDtduAElaDZqEnVrNpq s, IList<YaxBHmiEXToVwhxMaTvPbcyzTpz> t) { _id = id; _name = n; _pos = pos; _neg = neg; _src = s; }
                            public static paGpvlkMlOuzpAceKiNBtpmHPfR vlHkkxaKIMBHKYWpINVenaDBhUm(IControllerTemplate p) { return new paGpvlkMlOuzpAceKiNBtpmHPfR(p, -1, "", "", "", null, null); }
                        }
                        public class TeEFfeUuavQUqWQcSiuCNHaZfHR : IControllerTemplateElement {
                            public int _id; public string _name; public xrqwjVCopyODingacGCyftGDqkL[] _children;
                            public int id { get { return _id; } }
                        }
                        public class GHeAjLuWyJEzSCsVKOKDFkNNsec : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public GHeAjLuWyJEzSCsVKOKDFkNNsec(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b, xrqwjVCopyODingacGCyftGDqkL c) { _id = id; _name = n; _children = new[] { a, b, c }; }
                        }
                        public class kcNpfODNLCunrUTacfqYCoPuCYy : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public kcNpfODNLCunrUTacfqYCoPuCYy(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b, xrqwjVCopyODingacGCyftGDqkL c, xrqwjVCopyODingacGCyftGDqkL d, xrqwjVCopyODingacGCyftGDqkL e) { _id = id; _name = n; _children = new[] { a, b, c, d, e }; }
                        }
                        public class BYNbKrBGRqNXeXfwnFpAwYwWEdTD : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public BYNbKrBGRqNXeXfwnFpAwYwWEdTD(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b, xrqwjVCopyODingacGCyftGDqkL c) { _id = id; _name = n; _children = new[] { a, b, c }; }
                        }
                        public class tFxXgkEotEDZKwRMGmBJNYUychC : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public tFxXgkEotEDZKwRMGmBJNYUychC(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b) { _id = id; _name = n; _children = new[] { a, b }; }
                        }
                        public class WfDnastyfqOYBLSmHgygvsAtNBc : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public WfDnastyfqOYBLSmHgygvsAtNBc(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b, xrqwjVCopyODingacGCyftGDqkL c, xrqwjVCopyODingacGCyftGDqkL d, xrqwjVCopyODingacGCyftGDqkL e, xrqwjVCopyODingacGCyftGDqkL f, xrqwjVCopyODingacGCyftGDqkL g, xrqwjVCopyODingacGCyftGDqkL h) { _id = id; _name = n; _children = new[] { a, b, c, d, e, f, g, h }; }
                        }
                        public class UpOjLFxDYzPNCdjqoTOeHPZvBsP : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public UpOjLFxDYzPNCdjqoTOeHPZvBsP(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b) { _id = id; _name = n; _children = new[] { a, b }; }
                        }
                        public class kJRDLEVsZQBiAiTFoMQjFPxHEgS : TeEFfeUuavQUqWQcSiuCNHaZfHR {
                            public kJRDLEVsZQBiAiTFoMQjFPxHEgS(IControllerTemplate p, int id, string n, xrqwjVCopyODingacGCyftGDqkL a, xrqwjVCopyODingacGCyftGDqkL b, xrqwjVCopyODingacGCyftGDqkL c, xrqwjVCopyODingacGCyftGDqkL d, xrqwjVCopyODingacGCyftGDqkL e, xrqwjVCopyODingacGCyftGDqkL f) { _id = id; _name = n; _children = new[] { a, b, c, d, e, f }; }
                        }
                        public string dBMfgEzHekDWhMsmrRiTWJogtDs;
                        public Guid OLFKjEIqnepYWyxUudnDkNAahWp;
                        public Controller egOPTGwnsPnUJWHsXfaRAFkRlvOu;
                        public Utils.Classes.Data.ADictionary<int, IControllerTemplateElement> PVQnoXxoKXnqhOHteCGYWHARGGj;
                        public Utils.Classes.Data.ADictionary<string, IControllerTemplateElement> hQnIoIGfywMJRYRoZeQbBBHCKOJ;
                        public IControllerTemplateElement[] xQkGABJRsmzTPSmeXgqJmJTMBma;
                        public ReadOnlyCollection<IControllerTemplateElement> FaxDYKiOiLbKbaDgSKQsyfLUaPD;
                        public int SBmxkshsppDFZPZvftqYxbMuemu;
                        static IList<YaxBHmiEXToVwhxMaTvPbcyzTpz> KIwfMGfwpQEhwKuPqIJJIiSjvkj(Controller c, IControllerTemplateAxisSource s) { return null; }
                        static IList<YaxBHmiEXToVwhxMaTvPbcyzTpz> KIwfMGfwpQEhwKuPqIJJIiSjvkj(Controller c, IControllerElementTarget t) { return null; }
                        static xrqwjVCopyODingacGCyftGDqkL TzOkqqWElptSLBBTPvoGuKdtCpQ(IControllerTemplate p, Utils.Classes.Data.ADictionary<int, IControllerTemplateElement> d, int id) {
                            IControllerTemplateElement e; return d.inner.TryGetValue(id, out e) ? (xrqwjVCopyODingacGCyftGDqkL)e : OPawqylOUKSSoTKmBZLjUVcWkAU.vlHkkxaKIMBHKYWpINVenaDBhUm(p);
                        }
                        static xrqwjVCopyODingacGCyftGDqkL yONouhJwoewHiSNrbCTShpaekFzb(IControllerTemplate p, Utils.Classes.Data.ADictionary<int, IControllerTemplateElement> d, int id) {
                            IControllerTemplateElement e; return d.inner.TryGetValue(id, out e) ? (xrqwjVCopyODingacGCyftGDqkL)e : paGpvlkMlOuzpAceKiNBtpmHPfR.vlHkkxaKIMBHKYWpINVenaDBhUm(p);
                        }
                        public ControllerTemplate(iHjuSiZpHAsmKbJhaDVJbfWZWjt init) {
                            // Reference every token the repair pass extracts, plus a __Rewind::Opaque placeholder.
                            __Rewind.Note("unrecovered");
                            if (init == null) throw new ArgumentNullException("initializer");
                            if (init.QKvAbvGQCqsWmgnxkoolhIHttGup == null) throw new NotImplementedException();
                            if (init.ZKBvyRyczTghHfmeomFemJvhBiS == null) throw new NullReferenceException();
                            SBmxkshsppDFZPZvftqYxbMuemu = ReInput.id;
                            var d1 = new Utils.Classes.Data.ADictionary<int, IControllerTemplateElement>();
                            var d2 = new Utils.Classes.Data.ADictionary<string, IControllerTemplateElement>();
                            var lAll = new List<IControllerTemplateElement>();
                            var lAx = new List<IControllerTemplateAxis>();
                            var lBt = new List<IControllerTemplateButton>();
                            if (Utils.InputTools.IsMappableType(ControllerTemplateElementType.Axis)) {
                                var s = FTRbVIakQDtduAElaDZqEnVrNpq.vlHkkxaKIMBHKYWpINVenaDBhUm(ControllerTemplateElementType.Axis);
                                var ax = new OPawqylOUKSSoTKmBZLjUVcWkAU(this, 0, "a", string.Concat("a", " +"), "", s, KIwfMGfwpQEhwKuPqIJJIiSjvkj(init.QKvAbvGQCqsWmgnxkoolhIHttGup, (IControllerTemplateAxisSource)s));
                                var bt = new paGpvlkMlOuzpAceKiNBtpmHPfR(this, 1, "b", "b", "b -", s, KIwfMGfwpQEhwKuPqIJJIiSjvkj(init.QKvAbvGQCqsWmgnxkoolhIHttGup, ((IControllerTemplateButtonSource)s).target));
                                lAx.Add(ax); lBt.Add(bt); lAll.Add(ax); d1.Add(lAll[0].id, lAll[0]);
                                if (lAx.Count < 0 && lBt.Count < 0 && lAll.Count < 0) {
                                    var x = TzOkqqWElptSLBBTPvoGuKdtCpQ(this, d1, 0);
                                    var y = yONouhJwoewHiSNrbCTShpaekFzb(this, d1, 1);
                                    var ba = OPawqylOUKSSoTKmBZLjUVcWkAU.vlHkkxaKIMBHKYWpINVenaDBhUm(this);
                                    var bb = paGpvlkMlOuzpAceKiNBtpmHPfR.vlHkkxaKIMBHKYWpINVenaDBhUm(this);
                                    lAll.Add(new GHeAjLuWyJEzSCsVKOKDFkNNsec(this, 0, "", x, ba, y));
                                    lAll.Add(new kcNpfODNLCunrUTacfqYCoPuCYy(this, 0, "", y, y, y, y, bb));
                                    lAll.Add(new BYNbKrBGRqNXeXfwnFpAwYwWEdTD(this, 0, "", x, x, x));
                                    lAll.Add(new tFxXgkEotEDZKwRMGmBJNYUychC(this, 0, "", x, y));
                                    lAll.Add(new WfDnastyfqOYBLSmHgygvsAtNBc(this, 0, "", y, y, y, y, y, y, y, y));
                                    lAll.Add(new UpOjLFxDYzPNCdjqoTOeHPZvBsP(this, 0, "", x, x));
                                    lAll.Add(new kJRDLEVsZQBiAiTFoMQjFPxHEgS(this, 0, "", x, x, x, x, x, x));
                                    d2.Add("s", lAll[0]);
                                    Logger.LogError(string.Concat((object)0, (object)"", (object)1));
                                    Logger.LogError(string.Concat(new[] { "a", "b" }));
                                }
                            }
                            xQkGABJRsmzTPSmeXgqJmJTMBma = lAll.ToArray();
                            FaxDYKiOiLbKbaDgSKQsyfLUaPD = new ReadOnlyCollection<IControllerTemplateElement>(xQkGABJRsmzTPSmeXgqJmJTMBma);
                            __Rewind.Opaque<long>("unrecovered");
                        }
                    }
                    public class FakeCurve {
                        public int tag;
                        public FakeCurve Clone() { return new FakeCurve { tag = tag }; }
                    }
                    public struct AxisCalibrationData {
                        public bool enabled;
                        public float deadZone, zero, min, max;
                        public bool invert;
                        public int sensitivityType;
                        public float sensitivity;
                        public FakeCurve sensitivityCurve;
                        public bool applyRangeCalibration;
                        public Dictionary<int, Data.Mapping.AxisCalibrationInfo> calibrations;
                    }
                    namespace Data.Mapping {
                        public class AxisCalibrationInfo {
                            public float deadZone { get; set; }
                            public float zero { get; set; }
                            public float min { get; set; }
                            public float max { get; set; }
                            public bool invert { get; set; }
                            public bool applyRangeCalibration { get; set; }
                            public float sensitivity { get; set; }
                            public int sensitivityType { get; set; }
                            public FakeCurve sensitivityCurve { get; set; }
                            public AxisCalibrationInfo DeepClone() {
                                return new AxisCalibrationInfo {
                                    deadZone = deadZone, zero = zero, min = min, max = max,
                                    invert = invert, applyRangeCalibration = applyRangeCalibration,
                                    sensitivity = sensitivity, sensitivityType = sensitivityType,
                                    sensitivityCurve = sensitivityCurve != null ? sensitivityCurve.Clone() : null
                                };
                            }
                        }
                    }
                    public class AxisCalibration {
                        public Dictionary<int, Data.Mapping.AxisCalibrationInfo> _hardwareCalibrations = new Dictionary<int, Data.Mapping.AxisCalibrationInfo>();
                        public bool _enabled;
                        public float _deadZone, _calibratedZero, _calibratedMin, _calibratedMax;
                        public bool _invert, _applyRangeCalibration;
                        public int _sensitivityType;
                        public float _sensitivity;
                        public FakeCurve _sensitivityCurve;
                        public AxisCalibration(AxisCalibrationData data) {
                            _enabled = data.enabled;
                            InitHardwareCalibrations(data.calibrations, data);
                            Reset();
                        }
                        public void InitHardwareCalibrations(Dictionary<int, Data.Mapping.AxisCalibrationInfo> calibrations, AxisCalibrationData data) {
                            _hardwareCalibrations.Clear();
                            if (calibrations != null) {
                                foreach (var kv in calibrations) _hardwareCalibrations[kv.Key] = kv.Value != null ? kv.Value.DeepClone() : null;
                            }
                            CreateDefaultHardwareCalibration(data);
                        }
                        public void Reset() {
                            // Real Rewired AxisCalibration.Reset() unconditionally enables the axis and copies curve from hardware default [0].
                            _enabled = true;
                            var info = _hardwareCalibrations[0];
                            _deadZone = info.deadZone; _calibratedZero = info.zero;
                            _calibratedMin = info.min; _calibratedMax = info.max;
                            _invert = info.invert; _applyRangeCalibration = info.applyRangeCalibration;
                            _sensitivityType = info.sensitivityType; _sensitivity = info.sensitivity;
                            _sensitivityCurve = info.sensitivityCurve != null ? info.sensitivityCurve.Clone() : null;
                        }
                        public void CreateDefaultHardwareCalibration(AxisCalibrationData data) {
                            if (_hardwareCalibrations.ContainsKey(0)) return;
                            var info = new Data.Mapping.AxisCalibrationInfo();
                            // Simulate Rewind bitcast corruption before patching:
                            info.deadZone = 1048576000f;
                            info.zero = 0f; info.min = -1f; info.max = 1065353216f;
                            info.invert = data.invert; info.applyRangeCalibration = data.applyRangeCalibration;
                            info.sensitivity = data.sensitivity; info.sensitivityType = data.sensitivityType;
                            info.sensitivityCurve = data.sensitivityCurve;
                            _hardwareCalibrations[0] = info;
                        }
                    }
                    public class CalibrationMap {
                        public AxisCalibration[] yPmaEVkiAXCCzJsPBnVnFFukdZK;
                        public IList<AxisCalibration> SpKhRxcbUmWgLtjDyGbxjuPAtfGR;
                        public CalibrationMap() {}
                        public CalibrationMap(AxisCalibrationData[] calibrationData) : this() {
                            yPmaEVkiAXCCzJsPBnVnFFukdZK = new AxisCalibration[0];
                            SpKhRxcbUmWgLtjDyGbxjuPAtfGR = new ReadOnlyCollection<AxisCalibration>(yPmaEVkiAXCCzJsPBnVnFFukdZK);
                        }
                    }
                }
            """, encoding="utf-8")
            r_syn = subprocess.run([str(csc), "-nologo", "-langversion:5", "-target:library",
                "-out:Rewired_Core.dll", "SynthRewiredTemplate.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_syn.returncode, 0, r_syn.stdout + r_syn.stderr)

            (tmp / "PatchTemplate.cs").write_text("""
                using System; using System.Collections.Generic; using System.Linq; using System.Reflection; using Mono.Cecil;
                class PatchTemplate {
                    static int Main() {
                        var asm = AssemblyDefinition.ReadAssembly("Rewired_Core.dll");
                        var changed = new HashSet<MethodDefinition>();
                        var log = new List<string>(); var errs = new List<string>();
                        var m = typeof(RewiredStub).GetMethod("FixControllerTemplateCtor", BindingFlags.NonPublic | BindingFlags.Static);
                        int n = (int)m.Invoke(null, new object[] { asm.MainModule, changed, log, errs });
                        var m2 = typeof(RewiredStub).GetMethod("FixAxisCalibrationFloatBitcast", BindingFlags.NonPublic | BindingFlags.Static);
                        int n2 = (int)m2.Invoke(null, new object[] { asm.MainModule, changed, log, errs });
                        if (errs.Count > 0 || n != 2 || n2 != 2) { Console.Error.WriteLine("n=" + n + " n2=" + n2 + " errs=" + string.Join("; ", errs)); return 2; }
                        var ct = asm.MainModule.GetType("Rewired.ControllerTemplate");
                        var ctor = ct.Methods.First(x => x.IsConstructor && !x.IsStatic && x.Parameters.Count == 1);
                        int ifaceCalls = 0;
                        foreach (var ins in ctor.Body.Instructions) {
                            var mr = ins.Operand as MethodReference;
                            if (mr == null) continue;
                            if (mr.DeclaringType.FullName == "__Rewind") {
                                Console.Error.WriteLine("Leftover __Rewind in ControllerTemplate::.ctor: " + mr.FullName);
                                return 3;
                            }
                            if (mr.Name == "KlhgnhXplPACQcyFQECCfzOgSGLu") {
                                Console.Error.WriteLine("Illegal direct call to private SpecialElementEntry method: " + mr.FullName);
                                return 4;
                            }
                            if (mr.Name == "GetMapping" && mr.DeclaringType.Name == "IControllerTemplateMapSpecialElement_Internal")
                                ifaceCalls++;
                        }
                        if (ifaceCalls != 7) { Console.Error.WriteLine("Expected 7 interface GetMapping calls, got " + ifaceCalls); return 5; }
                        asm.Write("RewiredPatched.dll");
                        asm.Dispose();
                        System.IO.File.Delete("Rewired_Core.dll");
                        System.IO.File.Move("RewiredPatched.dll", "Rewired_Core.dll");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            r_pt = subprocess.run([str(csc), "-nologo", "-langversion:5", "-out:PatchTemplate.exe",
                "-r:" + str(cecil), "Host.cs", str(ROOT / "recovered/passes/RewiredStub.cs"), "PatchTemplate.cs"],
                cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_pt.returncode, 0, r_pt.stdout + r_pt.stderr)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            cmd_pt = [str(tmp / "PatchTemplate.exe")]
            run_pt = subprocess.run(cmd_pt if os.name == "nt" else ["mono", *cmd_pt], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(run_pt.returncode, 0, run_pt.stdout + run_pt.stderr)

            (tmp / "RunTemplate.cs").write_text("""
                using System; using System.Collections.Generic; using Rewired; using Rewired.Interfaces; using Rewired.Data.Mapping;
                class FakeId : IControllerTemplateElementIdentifier_Editor {
                    public int id { get; set; }
                    public string name { get; set; }
                    public string positiveName { get; set; }
                    public string negativeName { get; set; }
                    public ControllerTemplateElementType elementType { get; set; }
                    public string scriptingName { get; set; }
                    public string alternateScriptingName { get; set; }
                }
                class FakeMap : IHardwareControllerTemplateMap_Internal {
                    public List<FakeId> ids = new List<FakeId>();
                    public Dictionary<int, IControllerTemplateMapSpecialElement_Internal> specs = new Dictionary<int, IControllerTemplateMapSpecialElement_Internal>();
                    public string name { get { return "Gamepad"; } }
                    public Guid typeGuid { get { return new Guid("83b427e4-086f-47f3-bb06-be266abd1ca5"); } }
                    public int GetElementIdentifierCount() { return ids.Count; }
                    public IControllerTemplateElementIdentifier GetTemplateElementIdentifier(int i) { return ids[i]; }
                    public IControllerTemplateElementIdentifier GetTemplateElementIdentifierById(int id) { return ids.Find(x => x.id == id); }
                    public IControllerTemplateMapSpecialElement_Internal GetSpecialTemplateElementByElementIdentifierId(int id) {
                        IControllerTemplateMapSpecialElement_Internal s; return specs.TryGetValue(id, out s) ? s : null;
                    }
                    public FTRbVIakQDtduAElaDZqEnVrNpq GetAxisTarget(Controller c, int id) { return FTRbVIakQDtduAElaDZqEnVrNpq.vlHkkxaKIMBHKYWpINVenaDBhUm(ControllerTemplateElementType.Axis); }
                    public FTRbVIakQDtduAElaDZqEnVrNpq GetButtonTarget(Controller c, int id) { return FTRbVIakQDtduAElaDZqEnVrNpq.vlHkkxaKIMBHKYWpINVenaDBhUm(ControllerTemplateElementType.Button); }
                }
                class RunTemplate {
                    static void Check(bool ok, string msg) { if (!ok) throw new Exception("FAIL: " + msg); }
                    static T GetMap<T>(HardwareJoystickTemplateMap.SpecialElementEntry e) {
                        return ((IControllerTemplateMapSpecialElement_Internal)e).GetMapping<T>();
                    }
                    static int Main() {
                        // 1. Interface-dispatched JSON parsing across ALL 7 mapping types + case-insensitivity + omitted defaults + strict validation.
                        var eThumb = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_axisX\\":0,\\"eid_axisY\\":1,\\"eid_button\\":17}" };
                        var mThumb = GetMap<ControllerTemplateThumbStickMapping>(eThumb);
                        Check(mThumb != null && mThumb.eid_axisX == 0 && mThumb.eid_axisY == 1 && mThumb.eid_button == 17, "ThumbStick JSON");

                        var eDpad = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_up\\":19,\\"eid_right\\":20,\\"eid_down\\":21,\\"eid_left\\":22}" };
                        var mDpad = GetMap<ControllerTemplateDPadMapping>(eDpad);
                        Check(mDpad != null && mDpad.eid_up == 19 && mDpad.eid_right == 20 && mDpad.eid_down == 21 && mDpad.eid_left == 22 && mDpad.eid_press == -1, "DPad JSON omitted eid_press=-1");

                        var eStick = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_axisX\\":0,\\"eid_axisY\\":1,\\"eid_axisZ\\":2}" };
                        var mStick = GetMap<ControllerTemplateStickMapping>(eStick);
                        Check(mStick != null && mStick.eid_axisX == 0 && mStick.eid_axisY == 1 && mStick.eid_axisZ == 2, "Stick JSON");

                        var eThr = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{ \\"eid_axis\\" : 2 , \\"eid_MinDetent\\" : 64 }" };
                        var mThr = GetMap<ControllerTemplateThrottleMapping>(eThr);
                        Check(mThr != null && mThr.eid_axis == 2 && mThr.eid_minDetent == 64, "Throttle case-insensitive + whitespace");

                        var eHat = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_up\\":27,\\"eid_upRight\\":28,\\"eid_right\\":29,\\"eid_downRight\\":30,\\"eid_down\\":31,\\"eid_downLeft\\":32,\\"eid_left\\":33,\\"eid_upLeft\\":34}" };
                        var mHat = GetMap<ControllerTemplateHatMapping>(eHat);
                        Check(mHat != null && mHat.eid_up == 27 && mHat.eid_upRight == 28 && mHat.eid_upLeft == 34, "Hat 8-dir exact key boundaries");

                        var eYoke = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_axisX\\":0,\\"eid_axisZ\\":2}" };
                        var mYoke = GetMap<ControllerTemplateYokeMapping>(eYoke);
                        Check(mYoke != null && mYoke.eid_axisX == 0 && mYoke.eid_axisZ == 2, "Yoke JSON");

                        var e6D = new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_positionX\\":0,\\"eid_positionY\\":1,\\"eid_positionZ\\":2,\\"eid_rotationX\\":3,\\"eid_rotationY\\":5,\\"eid_rotationZ\\":-1}" };
                        var m6D = GetMap<ControllerTemplateStick6DMapping>(e6D);
                        Check(m6D != null && m6D.eid_positionX == 0 && m6D.eid_rotationY == 5 && m6D.eid_rotationZ == -1, "Stick6D negative value");

                        // Valid boundary & escape cases: Int32.MaxValue, Int32.MinValue, 0/-0, all RFC 8259 escapes (quote, backslash, slash, b, f, n, r, t, uXXXX) in keys & values, empty object "{}".
                        var mBounds = GetMap<ControllerTemplateThumbStickMapping>(new HardwareJoystickTemplateMap.SpecialElementEntry {
                            data = "{\\"note\\":\\"a\\\\\\"b\\\\\\\\c\\\\/d\\\\be\\\\ff\\\\ng\\\\rh\\\\ti\\\\u0041\\\\u00aF\\",\\"k\\\\\\"\\\\\\\\\\\\/\\\\b\\\\f\\\\n\\\\r\\\\t\\\\u0042q\\":-0,\\"eid_axisX\\":2147483647,\\"eid_axisY\\":-2147483648}"
                        });
                        Check(mBounds != null && mBounds.eid_axisX == int.MaxValue && mBounds.eid_axisY == int.MinValue && mBounds.eid_button == -1, "Int32 bounds + all RFC 8259 escapes in keys/values + -0 + omitted field");
                        var mZero = GetMap<ControllerTemplateThumbStickMapping>(new HardwareJoystickTemplateMap.SpecialElementEntry { data = "{\\"eid_axisX\\":0,\\"eid_axisY\\":-0}" });
                        Check(mZero != null && mZero.eid_axisX == 0 && mZero.eid_axisY == 0, "valid 0 and -0");
                        var mEmptyObj = GetMap<ControllerTemplateThumbStickMapping>(new HardwareJoystickTemplateMap.SpecialElementEntry { data = " { } " });
                        Check(mEmptyObj != null && mEmptyObj.eid_axisX == -1 && mEmptyObj.eid_axisY == -1 && mEmptyObj.eid_button == -1, "empty JSON object -> valid -1 defaults");

                        // Malformed JSON, leading zeros, invalid escapes (keys & values), and signed Int32 overflow must return null (default(T)).
                        string[] badPayloads = new[] {
                            null, "", "{", "{\\"eid_axisX\\":1", "{\\"eid_axisX\\":12junk}",
                            "{\\"eid_axisX\\":01}", "{\\"eid_axisX\\":-01}", "{\\"eid_axisX\\":00}",
                            "{\\"note\\":\\"\\\\q\\",\\"eid_axisX\\":7}", "{\\"k\\\\q\\":1,\\"eid_axisX\\":7}",
                            "{\\"note\\":\\"\\\\u004g\\",\\"eid_axisX\\":7}", "{\\"note\\":\\"\\\\u004\\",\\"eid_axisX\\":7}",
                            "{\\"k\\\\u004g\\":1,\\"eid_axisX\\":7}", "{\\"k\\\\u004\\":1,\\"eid_axisX\\":7}",
                            "{\\"eid_axisX\\":4294967296}", "{\\"eid_axisX\\":-2147483649}",
                            "{\\"nested\\":{\\"eid_axisX\\":7}}", "{\\"eid_axisX\\":1}extra",
                            "{\\"eid_axisX\\":\\"7\\"}", "{\\"eid_axisX\\":1,}"
                        };
                        for (int bi = 0; bi < badPayloads.Length; bi++) {
                            var bad = GetMap<ControllerTemplateThumbStickMapping>(new HardwareJoystickTemplateMap.SpecialElementEntry { data = badPayloads[bi] });
                            Check(bad == null, "malformed JSON rejected idx=" + bi + " payload=" + (badPayloads[bi] ?? "<null>"));
                        }

                        // 2. Full ControllerTemplate::.ctor construction covering ALL 7 compound elements + scripting names + duplicate catch.
                        var fm = new FakeMap();
                        fm.ids.Add(new FakeId { id = 0, name = "Axis 0", elementType = ControllerTemplateElementType.Axis, scriptingName = "leftStickX", alternateScriptingName = "lsX" });
                        fm.ids.Add(new FakeId { id = 1, name = "Axis 1", elementType = ControllerTemplateElementType.Axis, positiveName = "Up", negativeName = "Down", scriptingName = "leftStickY" });
                        fm.ids.Add(new FakeId { id = 2, name = "Axis 2", elementType = ControllerTemplateElementType.Axis, scriptingName = "axisZ" });
                        fm.ids.Add(new FakeId { id = 3, name = "Axis 3", elementType = ControllerTemplateElementType.Axis, scriptingName = "rotX" });
                        fm.ids.Add(new FakeId { id = 5, name = "Axis 5", elementType = ControllerTemplateElementType.Axis, scriptingName = "rotY" });
                        fm.ids.Add(new FakeId { id = 17, name = "Left Stick Button", elementType = ControllerTemplateElementType.Button, scriptingName = "leftStickBtn" });
                        fm.ids.Add(new FakeId { id = 19, name = "DPad Up", elementType = ControllerTemplateElementType.Button, scriptingName = "dpadUp" });
                        fm.ids.Add(new FakeId { id = 20, name = "DPad Right", elementType = ControllerTemplateElementType.Button, scriptingName = "dpadRight" });
                        fm.ids.Add(new FakeId { id = 21, name = "DPad Down", elementType = ControllerTemplateElementType.Button, scriptingName = "dpadDown" });
                        fm.ids.Add(new FakeId { id = 22, name = "DPad Left", elementType = ControllerTemplateElementType.Button, scriptingName = "dpadLeft" });
                        for (int h = 27; h <= 34; h++)
                            fm.ids.Add(new FakeId { id = h, name = "Hat" + h, elementType = ControllerTemplateElementType.Button, scriptingName = "hatBtn" + h });
                        fm.ids.Add(new FakeId { id = 64, name = "Min Detent", elementType = ControllerTemplateElementType.Button, scriptingName = "minDetent" });
                        fm.ids.Add(new FakeId { id = 100, name = "Left Stick", elementType = ControllerTemplateElementType.ThumbStick, scriptingName = "leftStick", alternateScriptingName = "leftStickX" }); // intentional dup alt name
                        fm.ids.Add(new FakeId { id = 101, name = "D-Pad", elementType = ControllerTemplateElementType.DPad, scriptingName = "dPad" });
                        fm.ids.Add(new FakeId { id = 102, name = "Flight Stick", elementType = ControllerTemplateElementType.Stick, scriptingName = "stick" });
                        fm.ids.Add(new FakeId { id = 103, name = "Throttle", elementType = ControllerTemplateElementType.Throttle, scriptingName = "throttle" });
                        fm.ids.Add(new FakeId { id = 104, name = "Hat Switch", elementType = ControllerTemplateElementType.Hat, scriptingName = "hat" });
                        fm.ids.Add(new FakeId { id = 105, name = "Yoke", elementType = ControllerTemplateElementType.Yoke, scriptingName = "yoke" });
                        fm.ids.Add(new FakeId { id = 106, name = "6DOF Stick", elementType = ControllerTemplateElementType.Stick6D, scriptingName = "stick6D" });
                        fm.specs[100] = eThumb;
                        fm.specs[101] = eDpad;
                        fm.specs[102] = eStick;
                        fm.specs[103] = eThr;
                        fm.specs[104] = eHat;
                        fm.specs[105] = eYoke;
                        fm.specs[106] = e6D;

                        Logger.Errors.Clear();
                        var payload = new ControllerTemplate.iHjuSiZpHAsmKbJhaDVJbfWZWjt { QKvAbvGQCqsWmgnxkoolhIHttGup = new Controller(), ZKBvyRyczTghHfmeomFemJvhBiS = fm };
                        var ct = new ControllerTemplate(payload);
                        Check(ct.SBmxkshsppDFZPZvftqYxbMuemu == 42, "ReInput.id copied");
                        Check(ct.dBMfgEzHekDWhMsmrRiTWJogtDs == "Gamepad", "name copied");
                        Check(ct.xQkGABJRsmzTPSmeXgqJmJTMBma.Length == 26 && ct.FaxDYKiOiLbKbaDgSKQsyfLUaPD.Count == 26, "all 26 elements constructed");
                        var thumb = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[100] as ControllerTemplate.GHeAjLuWyJEzSCsVKOKDFkNNsec;
                        Check(thumb != null && thumb._children[0].id == 0 && thumb._children[1].id == 1 && thumb._children[2].id == 17, "ThumbStick children wired (0,1,17)");
                        var dpad = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[101] as ControllerTemplate.kcNpfODNLCunrUTacfqYCoPuCYy;
                        Check(dpad != null && dpad._children[0].id == 19 && dpad._children[3].id == 22 && dpad._children[4].id == -1, "DPad children wired (19..22, blank press=-1)");
                        var stick = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[102] as ControllerTemplate.BYNbKrBGRqNXeXfwnFpAwYwWEdTD;
                        Check(stick != null && stick._children[0].id == 0 && stick._children[1].id == 1 && stick._children[2].id == 2, "Stick children wired (0,1,2)");
                        var thr = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[103] as ControllerTemplate.tFxXgkEotEDZKwRMGmBJNYUychC;
                        Check(thr != null && thr._children[0].id == 2 && thr._children[1].id == 64, "Throttle children wired (2,64)");
                        var hat = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[104] as ControllerTemplate.WfDnastyfqOYBLSmHgygvsAtNBc;
                        Check(hat != null && hat._children[0].id == 27 && hat._children[7].id == 34, "Hat children wired (27..34)");
                        var yoke = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[105] as ControllerTemplate.UpOjLFxDYzPNCdjqoTOeHPZvBsP;
                        Check(yoke != null && yoke._children[0].id == 0 && yoke._children[1].id == 2, "Yoke children wired (0,2)");
                        var s6d = ct.PVQnoXxoKXnqhOHteCGYWHARGGj.inner[106] as ControllerTemplate.kJRDLEVsZQBiAiTFoMQjFPxHEgS;
                        Check(s6d != null && s6d._children[0].id == 0 && s6d._children[4].id == 5 && s6d._children[5].id == -1, "Stick6D children wired (0,1,2,3,5,blank=-1)");
                        Check(ct.hQnIoIGfywMJRYRoZeQbBBHCKOJ.inner["leftStickX"].id == 0 && ct.hQnIoIGfywMJRYRoZeQbBBHCKOJ.inner["lsX"].id == 0, "scriptingName + alternateScriptingName registered");
                        Check(ct.hQnIoIGfywMJRYRoZeQbBBHCKOJ.inner["leftStick"].id == 100 && ct.hQnIoIGfywMJRYRoZeQbBBHCKOJ.inner["stick6D"].id == 106, "all special elements registered by scriptingName");
                        Check(Logger.Errors.Count == 1 && Logger.Errors[0].Contains("leftStickX"), "duplicate scripting name caught and logged without aborting ctor");

                        // 3. AxisCalibration + CalibrationMap float calibration parity (fractional zero/min/max, deep-cloned entries & curve ownership).
                        var curve = new FakeCurve { tag = 7 };
                        var preExistingZero = new AxisCalibrationInfo { deadZone = 0.125f, zero = 0.0625f, min = -0.5f, max = 0.5f, invert = true, applyRangeCalibration = false, sensitivity = 2.0f, sensitivityType = 1, sensitivityCurve = curve };
                        var altHwCal = new AxisCalibrationInfo { deadZone = 0.3f, zero = 0f, min = -1f, max = 1f, sensitivity = 1f, sensitivityCurve = new FakeCurve { tag = 9 } };
                        var preDictZero = new Dictionary<int, AxisCalibrationInfo> { { 0, preExistingZero }, { 1, altHwCal } };
                        var preDictAltOnly = new Dictionary<int, AxisCalibrationInfo> { { 1, altHwCal } };
                        var cdata = new[] {
                            new AxisCalibrationData { enabled = false, deadZone = 0.25f, zero = 0.125f, min = -0.75f, max = 0.875f, invert = true, applyRangeCalibration = true, sensitivityType = 2, sensitivity = 1.5f, sensitivityCurve = curve, calibrations = preDictAltOnly },
                            new AxisCalibrationData { enabled = true, deadZone = 0.05f, zero = 0f, min = -1f, max = 1f, invert = false, applyRangeCalibration = true, sensitivityType = 0, sensitivity = 1f, calibrations = preDictZero },
                        };
                        var cmap = new CalibrationMap(cdata);
                        Check(cmap.yPmaEVkiAXCCzJsPBnVnFFukdZK.Length == 2 && cmap.SpKhRxcbUmWgLtjDyGbxjuPAtfGR.Count == 2, "CalibrationMap built 2 axes");
                        var a0 = cmap.yPmaEVkiAXCCzJsPBnVnFFukdZK[0];
                        Check(a0._enabled, "Reset() unconditionally sets _enabled = true");
                        Check(a0._deadZone == 0.25f && a0._calibratedZero == 0.125f && a0._calibratedMin == -0.75f && a0._calibratedMax == 0.875f, "fractional float calibration preserved without int32 bitcast/truncation");
                        Check(a0._invert && a0._applyRangeCalibration && a0._sensitivityType == 2 && a0._sensitivity == 1.5f, "invert/range/sensitivity preserved");
                        Check(a0._sensitivityCurve != null && a0._sensitivityCurve.tag == 7 && !object.ReferenceEquals(a0._sensitivityCurve, curve), "Reset() copies sensitivityCurve with independent ownership");
                        Check(a0._hardwareCalibrations.ContainsKey(0) && a0._hardwareCalibrations.ContainsKey(1), "default key 0 created alongside deep-cloned alt key 1");
                        Check(!object.ReferenceEquals(a0._hardwareCalibrations[1], altHwCal) && a0._hardwareCalibrations[1].deadZone == 0.3f && !object.ReferenceEquals(a0._hardwareCalibrations[1].sensitivityCurve, altHwCal.sensitivityCurve) && a0._hardwareCalibrations[1].sensitivityCurve.tag == 9, "alt key 1 deep-cloned with independent ownership");
                        var a1 = cmap.yPmaEVkiAXCCzJsPBnVnFFukdZK[1];
                        Check(!object.ReferenceEquals(a1._hardwareCalibrations[0], preExistingZero) && a1._deadZone == 0.125f && a1._calibratedZero == 0.0625f && a1._calibratedMax == 0.5f && a1._sensitivityCurve != null && a1._sensitivityCurve.tag == 7 && !object.ReferenceEquals(a1._sensitivityCurve, curve), "preexisting key 0 deep-cloned and not overwritten");
                        var cmapNull = new CalibrationMap(null);
                        Check(cmapNull.yPmaEVkiAXCCzJsPBnVnFFukdZK.Length == 0 && cmapNull.SpKhRxcbUmWgLtjDyGbxjuPAtfGR.Count == 0, "null CalibrationMap safe");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            r_rt = subprocess.run([str(csc), "-nologo", "-langversion:5", "-out:RunTemplate.exe",
                "-r:Rewired_Core.dll", "RunTemplate.cs"], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(r_rt.returncode, 0, r_rt.stdout + r_rt.stderr)
            cmd_rt = [str(tmp / "RunTemplate.exe")]
            run_rt = subprocess.run(cmd_rt if os.name == "nt" else ["mono", *cmd_rt], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(run_rt.returncode, 0, run_rt.stdout + run_rt.stderr)

    def test_runtime_previews_setup_puzzle_and_trail(self):
        csc = _find_csc()
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and runtime")
        ranks = b"\x27" + text("ranks") + text("3|3")
        bits = array("grid", 9, ranks + b"".join(bytes((44, i == 5)) for i in range(9)))
        entry = b"\x02\x30" + struct.pack("<ii", 0, 1)
        entry += b"\x0b" + text("link") + struct.pack("<i", 0)
        entry += b"\x1f" + text("size") + struct.pack("<f", 0.5) + b"\x05"
        links = ranks + b"".join(struct.pack("<Bi", 12, i) for i in range(9))
        data = bits + array("lamps", 9, links) + array("items", 1, entry)
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "fixture.bin").write_bytes(data)
            # Count transform writes, including identical assignments, in the synthetic rig.
            stubs = UNITY_STUBS_CS.replace("position, localPosition, localScale;", """
                position, localScale;
                Vector3 local;
                public int writes;
                public Vector3 localPosition { get { return local; } set { local = value; writes++; } }
            """)
            stubs = stubs.replace("public class Canvas :", "public partial class Canvas :").replace("public Camera worldCamera;", "")
            stubs = stubs.replace("public static void LogWarning(object msg) { }", """
                public static string warning;
                public static void LogWarning(object msg) { warning = msg.ToString(); }
            """)
            stubs = stubs.replace(
                "return Array.FindAll(sceneObjects, obj => obj != null && type.IsInstanceOfType(obj));",
                "return Array.FindAll(sceneObjects, obj => !ReferenceEquals(obj, null) && type.IsInstanceOfType(obj));",
            )
            (tmp / "UnityStubs.cs").write_text(stubs, encoding="utf-8")
            compile_result = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:Check.exe", "UnityStubs.cs",
                 str(ROOT / "recovered/compat/VitaRuntime.cs"),
                 str(ROOT / "tests/RoomHelpers.cs")], cwd=tmp, text=True, capture_output=True,
            )
            self.assertEqual(compile_result.returncode, 0, compile_result.stdout + compile_result.stderr)
            cmd = [str(tmp / "Check.exe")]
            result = subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, text=True, capture_output=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_rebind_lifecycle_layout_xml_and_nav_contracts(self):
        csc = _find_csc()
        if csc is None or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler and runtime")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "CheckRebind.cs").write_text(r"""
                using System;
                using System.Collections.Generic;
                using Signalis;
                using UnityEngine;
                namespace Radical { static class Runtime { public static string Target() { return "vita"; } } }

                class FakeMap {
                    public int layoutId;
                }

                class FakeRebindHost {
                    public bool cancel;
                    public bool checking;
                    public bool uiMapsEnabled = true;
                    public bool overlayActive;
                    public int startCoHandle;
                    public int cancelCoHandle;
                    public int stoppedHandles;
                    public bool startReturn = true;
                    public FakeMap activeMap;
                    public bool inputMapperRunning;
                    public List<string> navItems = new List<string>();
                    public string navCurrent;
                    public int navCurrentInt;

                    public void EndListening() {
                        cancel = false;
                        checking = false;
                        VitaRuntime.SetRebindListening(false);
                        if (cancelCoHandle != 0) { cancelCoHandle = 0; stoppedHandles++; }
                        if (startCoHandle != 0) { startCoHandle = 0; stoppedHandles++; }
                        uiMapsEnabled = true;
                        overlayActive = false;
                    }

                    public bool TryStartListening(int nextStartHandle, int nextCancelHandle) {
                        if (activeMap == null) return false;
                        EndListening();
                        startCoHandle = nextStartHandle;
                        if (!startReturn) {
                            EndListening();
                            return false;
                        }
                        VitaRuntime.SetRebindListening(true);
                        inputMapperRunning = true;
                        uiMapsEnabled = false;
                        overlayActive = true;
                        cancelCoHandle = nextCancelHandle;
                        startCoHandle = 0;
                        return true;
                    }

                    public void PruneNav() {
                        navItems.Remove("keyButton");
                        navItems.Remove("iconToggle");
                        navItems.Remove("lastPort");
                        navItems.Remove("nextPort");
                        if (navItems.Count > 0 && (navCurrent == null || !navItems.Contains(navCurrent) ||
                            navCurrentInt < 0 || navCurrentInt >= navItems.Count)) {
                            int idx = navCurrentInt;
                            if (idx < 0) idx = 0;
                            if (idx >= navItems.Count) idx = navItems.Count - 1;
                            navCurrentInt = idx;
                            navCurrent = navItems[idx];
                        }
                    }
                }

                class CheckRebind {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }

                    static void AssertTouch(bool active, string message) {
                        for (int i = 8; i <= 9; i++) {
                            float rear;
                            bool front;
                            Assert(VitaRuntime.TryGetAxis(0, i, out rear) && rear == (active ? 1f : 0f),
                                   message + " rear " + i);
                            Assert(VitaRuntime.TryGetButton(0, i, out front) && front == active,
                                   message + " front " + i);
                        }
                    }

                    static FakeMap ResolveActiveMap(Dictionary<int, FakeMap> maps, int layoutC) {
                        FakeMap m;
                        if (maps.TryGetValue(layoutC, out m)) return m;
                        if (maps.TryGetValue(0, out m)) return m;
                        foreach (var kv in maps) return kv.Value;
                        return null;
                    }

                    static bool ApplyControlsForLayout(int cat, int lay, int activeLayout, Action<int[], int[]> restore, Action applyDefaults, bool allowSaved) {
                        if (allowSaved) {
                            if (cat == 0 && lay != activeLayout) return false;
                            int[] a, p, e, t, r, inv;
                            if (VitaControls.TryLoadVitaMapBindings(cat, lay, out a, out p, out e, out t, out r, out inv)) {
                                restore(a, e);
                                return true;
                            }
                        }
                        if (cat == 0) applyDefaults();
                        return false;
                    }

                    static int Main() {
                        Assert(VitaRuntime.IsVita(), "VitaRuntime.IsVita() true via Radical.Runtime.Target()");

                        // 1. Alternate (c=1) & East (c=2) layout resolution + fallback when map missing.
                        var maps = new Dictionary<int, FakeMap>();
                        maps[1] = new FakeMap { layoutId = 1 };
                        Assert(ResolveActiveMap(maps, 1) == maps[1], "Alternate layout resolved");
                        Assert(ResolveActiveMap(maps, 2) == maps[1], "fallback to first loaded joystick map");
                        maps[2] = new FakeMap { layoutId = 2 };
                        Assert(ResolveActiveMap(maps, 2) == maps[2], "East layout resolved");

                        // 2. Start() failure leaves UI maps enabled, listening false, overlay hidden, cancelCo unstarted.
                        var host = new FakeRebindHost { activeMap = maps[1], startReturn = false };
                        Time.frameCount = 50;
                        VitaRuntime.SetTouchStateForTest(false, false, false, false);
                        Assert(!host.TryStartListening(1, 2), "Start() failure returns false");
                        Assert(host.uiMapsEnabled && !host.overlayActive && !VitaRuntime.IsRebindListening() &&
                               host.cancelCoHandle == 0 && !host.cancel, "Start() failure cleanly restores all state");

                        // 3. Held touches must not delay the prompt or create a release binding.
                        host.startReturn = true;
                        Time.frameCount = 51;
                        VitaRuntime.SetRebindMenuOpen(true);
                        VitaRuntime.SetTouchStateForTest(true, true, true, true);
                        AssertTouch(false, "neutral baseline while browsing");
                        Assert(host.TryStartListening(3, 4), "arms even with front and rear touches held");
                        Assert(!host.uiMapsEnabled && host.overlayActive && VitaRuntime.IsRebindListening() &&
                               host.cancelCoHandle == 4, "armed state disables UI, shows overlay, stores cancel handle");
                        AssertTouch(false, "held touches remain suppressed");
                        Input.StubPressedKey = 357;
                        Assert(VitaControls.IsVitaRebindCancelInput(2, 0, "A"),
                               "physical START vetoes another button polled first");
                        Input.StubPressedKey = 0;
                        Assert(!VitaControls.IsVitaRebindCancelInput(2, 0, "A"), "other buttons remain bindable");
                        Time.frameCount = 52;
                        VitaRuntime.SetTouchStateForTest(false, false, false, false);
                        AssertTouch(false, "release creates no transition");
                        Time.frameCount = 53;
                        VitaRuntime.SetTouchStateForTest(true, true, true, true);
                        AssertTouch(true, "fresh touch presses register");

                        // 4. Start-cancel -> cleanup stops stored handle, resets cancel, allows repeated remap.
                        host.cancel = true;
                        host.EndListening();
                        Assert(!host.cancel && host.uiMapsEnabled && !host.overlayActive &&
                               !VitaRuntime.IsRebindListening() && host.cancelCoHandle == 0,
                               "Start-cancel / timeout / OnDisable cleanup resets everything");
                        Assert(host.TryStartListening(5, 6), "repeated remap succeeds after cancel");
                        AssertTouch(false, "held zones are suppressed again in the new session");
                        host.EndListening();
                        VitaRuntime.SetRebindMenuOpen(false);
                        AssertTouch(true, "touches work outside the menu");

                        // 5. Per-layout isolation: saved Default (0) -> switch to Alternate (1) gets Vita defaults
                        //    (does NOT import Default) -> switch back to Default (0) restores Default's custom binds;
                        //    corrupt/legacy XML falls back; explicit setDefaults deletes controls.xml.
                        string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vita_rebind_ut_" + System.Diagnostics.Process.GetCurrentProcess().Id);
                        Application.persistentDataPath = tmpDir;
                        try {
                            VitaControls.DeleteVitaControlsXml();
                            VitaControls.BeginVitaControlsSave();
                            VitaControls.StageVitaMapBindings(
                                0, 0,
                                new[] { 5, 9, 29, 10, 6, 14 },
                                new[] { 0, 0, 0, 0, 0, 0 },
                                new[] { 4, 5, 8, 9, 8, 9 },
                                new[] { 1, 1, 0, 0, 1, 1 },
                                new[] { 0, 0, 1, 1, 0, 0 },
                                new[] { 0, 0, 0, 1, 0, 0 });
                            VitaControls.CommitVitaControlsSave();

                            int defaultCount = 0, alternateCount = 0;
                            int restoredCount = 0;
                            // Changing layouts must never import the saved Default map.
                            foreach (int layout in new int[] { 1, 2 }) {
                                Assert(!ApplyControlsForLayout(0, layout, layout, (a, e) => restoredCount += a.Length, () => alternateCount++, true),
                                       "switching to layout " + layout + " does not import Default (0)");
                            }
                            Assert(alternateCount == 2 && restoredCount == 0, "Alternate and East received Vita defaults");
                            // Inactive layout (0) skipped while Alternate (1) is active
                            Assert(!ApplyControlsForLayout(0, 0, 1, (a, e) => restoredCount += a.Length, () => defaultCount++, true),
                                   "inactive Default (0) map ignored while Alternate (1) is active");
                            Assert(defaultCount == 0 && restoredCount == 0, "inactive layout untouched");
                            // Switch back to Default (0): restores Default's 6 custom bindings without applying defaults
                            Assert(ApplyControlsForLayout(0, 0, 0, (a, e) => restoredCount = a.Length, () => defaultCount++, true),
                                   "switching back to Default (0) restores saved Default map");
                            Assert(restoredCount == 6 && defaultCount == 0, "all 6 custom Default bindings restored");

                            // Corrupt/legacy XML falls back cleanly to Vita defaults
                            System.IO.File.WriteAllText(VitaControls.GetVitaControlsXmlPath(), "<JoystickMap id='1'/>");
                            Assert(!ApplyControlsForLayout(0, 0, 0, (a, e) => restoredCount = -1, () => defaultCount++, true),
                                   "legacy/corrupt XML rejected cleanly");
                            Assert(defaultCount == 1, "Vita defaults ran after rejected XML");

                            VitaControls.DeleteVitaControlsXml();
                            int[] oa, op, oe, ot, orng, oinv;
                            Assert(!VitaControls.TryLoadVitaMapBindings(0, 0, out oa, out op, out oe, out ot, out orng, out oinv),
                                   "explicit setDefaults deletes controls.xml");
                        } finally {
                            Application.persistentDataPath = "";
                            try { if (System.IO.Directory.Exists(tmpDir)) System.IO.Directory.Delete(tmpDir, true); } catch { }
                        }

                        // 6. Hidden keyButton/iconToggle/lastPort/nextPort stripped after InitializeUI & RedrawUI, selection repaired.
                        host.navItems = new List<string> { "padButton", "keyButton", "iconToggle", "row0", "lastPort", "nextPort" };
                        host.navCurrent = "keyButton";
                        host.navCurrentInt = 1;
                        host.PruneNav();
                        Assert(host.navItems.Count == 2 && host.navItems[0] == "padButton" && host.navItems[1] == "row0",
                               "hidden nav items pruned cleanly");
                        Assert(host.navCurrent == "row0" && host.navCurrentInt == 1, "selection repaired onto valid row");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            build = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:CheckRebind.exe",
                 "UnityStubs.cs",
                 str(ROOT / "recovered/compat/VitaRuntime.cs"),
                 str(ROOT / "recovered/compat/VitaControls.cs"),
                 "CheckRebind.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            cmd = [str(tmp / "CheckRebind.exe")]
            run = subprocess.run(cmd if os.name == "nt" else ["mono", *cmd], cwd=tmp, capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)

    def test_door_gc_pc_passthrough_and_vita_thresholds(self):
        csc = _find_csc()
        if not csc:
            self.skipTest("requires csc")
        with tempfile.TemporaryDirectory() as tmp_name:
            tmp = Path(tmp_name)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            # 1) PC mode: !IsVita() must always pass through to GC.Collect(), even with SIGNALIS_VITA_DOOR_GC_MB=-1.
            (tmp / "CheckDoorGcPc.cs").write_text("""
                using System;
                using Signalis;
                namespace Radical { public static class Runtime { public static string Target() { return "pc"; } } }
                class CheckDoorGcPc {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }
                    static int Main() {
                        int collects = 0;
                        long mem = 10L * 1024L * 1024L;
                        VitaRuntime.SetDoorGcHooksForTest(delegate { return mem; }, delegate { collects++; });
                        string prev = Environment.GetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB");
                        try {
                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "-1");
                            Assert(!VitaRuntime.IsVita(), "PC target reports !IsVita()");
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 2, "PC passthrough collects unconditionally on every door");
                            Assert(VitaRuntime.DoorGcSkippedCount == 0 && VitaRuntime.DoorGcTriggeredCount == 0,
                                   "PC passthrough does not mutate Vita door GC counters");
                        } finally {
                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", prev);
                            VitaRuntime.SetDoorGcHooksForTest(null, null);
                        }
                        return 0;
                    }
                }
            """, encoding="utf-8")
            build_pc = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:CheckDoorGcPc.exe",
                 "UnityStubs.cs", str(ROOT / "recovered/compat/VitaRuntime.cs"), "CheckDoorGcPc.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build_pc.returncode, 0, build_pc.stdout + build_pc.stderr)
            run_pc = subprocess.run(
                [str(tmp / "CheckDoorGcPc.exe")] if os.name == "nt" else ["mono", str(tmp / "CheckDoorGcPc.exe")],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run_pc.returncode, 0, run_pc.stdout + run_pc.stderr)

            # 2) Vita mode: verify default 16 MiB gate, scene-load watermark reset, shrink re-anchor, and env overrides.
            (tmp / "CheckDoorGcVita.cs").write_text("""
                using System;
                using Signalis;
                using UnityEngine.SceneManagement;
                namespace Radical { public static class Runtime { public static string Target() { return "vita"; } } }
                class CheckDoorGcVita {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }
                    static int Main() {
                        int collects = 0;
                        long mem = 40L * 1024L * 1024L;
                        VitaRuntime.SetDoorGcHooksForTest(
                            delegate { return mem; },
                            delegate { collects++; mem -= 10L * 1024L * 1024L; });
                        string prev = Environment.GetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB");
                        try {
                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", null);
                            VitaRuntime.EnsureInitialized();
                            Assert(VitaRuntime.IsVita(), "Vita target reports IsVita()");
                            VitaRuntime.ResetDoorGcStateForTest();

                            // Scene load anchors watermark at 40 MiB.
                            SceneManager.RaiseLoaded();
                            mem = 55L * 1024L * 1024L; // +15 MiB -> skip
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 0 && VitaRuntime.DoorGcSkippedCount == 1, "skip under 16 MiB");

                            mem = 56L * 1024L * 1024L; // +16 MiB -> collect (mem drops to 46 MiB)
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 1 && VitaRuntime.DoorGcTriggeredCount == 1, "collect at 16 MiB");

                            // Scene load at 70 MiB resets watermark to 70 MiB so +10 MiB skips.
                            mem = 70L * 1024L * 1024L;
                            SceneManager.RaiseLoaded();
                            mem = 80L * 1024L * 1024L;
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 1 && VitaRuntime.DoorGcSkippedCount == 2, "OnSceneLoaded resets watermark");

                            // Auto-GC heap shrink re-anchors low watermark.
                            mem = 30L * 1024L * 1024L;
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 1, "heap shrink skips");
                            mem = 46L * 1024L * 1024L; // +16 MiB from 30 MiB
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 2 && VitaRuntime.DoorGcTriggeredCount == 2, "collect after shrink + 16 MiB");

                            // Env overrides: 0 = always, -1 = never, 8 = 8 MiB.
                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "0");
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 3, "env=0 always collects");

                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "-1");
                            mem = 256L * 1024L * 1024L;
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 3, "env=-1 never collects");

                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", "8");
                            VitaRuntime.ResetDoorGcWatermark();
                            mem += 7L * 1024L * 1024L;
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 3, "env=8 skips +7 MiB");
                            mem += 1L * 1024L * 1024L;
                            VitaRuntime.MaybeCollectOnEnterRoom();
                            Assert(collects == 4, "env=8 collects +8 MiB");

                            // Malformed and overflowing values fall back cleanly to default 16 MiB.
                            foreach (string badVal in new[] { "abc", "99999999999999999999" }) {
                                Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", badVal);
                                int before = collects;
                                VitaRuntime.ResetDoorGcWatermark();
                                mem += 15L * 1024L * 1024L;
                                VitaRuntime.MaybeCollectOnEnterRoom();
                                Assert(collects == before, "invalid env '" + badVal + "' skips +15 MiB via 16 MiB default");
                                mem += 1L * 1024L * 1024L;
                                VitaRuntime.MaybeCollectOnEnterRoom();
                                Assert(collects == before + 1, "invalid env '" + badVal + "' collects at +16 MiB via 16 MiB default");
                            }
                        } finally {
                            Environment.SetEnvironmentVariable("SIGNALIS_VITA_DOOR_GC_MB", prev);
                            VitaRuntime.SetDoorGcHooksForTest(null, null);
                            VitaRuntime.ResetDoorGcStateForTest();
                        }
                        return 0;
                    }
                }
            """, encoding="utf-8")
            build_vita = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:CheckDoorGcVita.exe",
                 "UnityStubs.cs", str(ROOT / "recovered/compat/VitaRuntime.cs"), "CheckDoorGcVita.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build_vita.returncode, 0, build_vita.stdout + build_vita.stderr)
            run_vita = subprocess.run(
                [str(tmp / "CheckDoorGcVita.exe")] if os.name == "nt" else ["mono", str(tmp / "CheckDoorGcVita.exe")],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run_vita.returncode, 0, run_vita.stdout + run_vita.stderr)

    def test_optimize_scene_post_fx_parity_and_icall_budget(self):
        csc = _find_csc()
        if not csc:
            self.skipTest("requires csc")
        with tempfile.TemporaryDirectory() as tmp_name:
            tmp = Path(tmp_name)
            # Instrument Component.gameObject, Scene.IsValid, and Resources.FindObjectsOfTypeAll in stubs.
            instrumented_stubs = UNITY_STUBS_CS.replace(
                "public GameObject gameObject;",
                "public static int GameObjectGets;\n        public bool throwOnGameObject;\n        GameObject _gameObject;\n        public GameObject gameObject { get { GameObjectGets++; if (throwOnGameObject) throw new InvalidOperationException(\"simulated behaviour phase failure\"); return _gameObject; } set { _gameObject = value; } }",
            ).replace(
                "public static void LogWarning(object msg) { }",
                "public static readonly System.Collections.Generic.List<string> Warnings = new System.Collections.Generic.List<string>();\n        public static void LogWarning(object msg) { Warnings.Add(msg == null ? \"\" : msg.ToString()); }",
            ).replace(
                "public bool IsValid() { return handle != 0; }",
                "public static int IsValidCalls;\n        public bool IsValid() { IsValidCalls++; return handle != 0; }",
            ).replace(
                "public static T[] FindObjectsOfTypeAll<T>() where T : Object\n        {",
                "public static readonly System.Collections.Generic.Dictionary<Type, int> FindAllCounts = new System.Collections.Generic.Dictionary<Type, int>();\n"
                "        public static T[] FindObjectsOfTypeAll<T>() where T : Object\n        {\n"
                "            int prevC; FindAllCounts.TryGetValue(typeof(T), out prevC); FindAllCounts[typeof(T)] = prevC + 1;",
            ).replace(
                "public struct MainModule { public int maxParticles { get; set; } }",
                "public class MainState { public int maxParticles; }\n        public class CollState { public bool enabled; }\n"
                "        public readonly MainState mainState = new MainState();\n        public readonly CollState collState = new CollState();\n"
                "        public struct MainModule { internal MainState s; public int maxParticles { get { return s.maxParticles; } set { s.maxParticles = value; } } }",
            ).replace(
                "public struct CollisionModule { public bool enabled { get; set; } }\n        public MainModule main { get { return new MainModule(); } }\n        public CollisionModule collision { get { return new CollisionModule(); } }",
                "public struct CollisionModule { internal CollState s; public bool enabled { get { return s.enabled; } set { s.enabled = value; } } }\n"
                "        public MainModule main { get { return new MainModule { s = mainState }; } }\n"
                "        public CollisionModule collision { get { return new CollisionModule { s = collState }; } }",
            )
            (tmp / "UnityStubs.cs").write_text(instrumented_stubs, encoding="utf-8")
            (tmp / "CheckOptimizePostFx.cs").write_text("""
                using System;
                using System.Collections.Generic;
                using Signalis;
                using UnityEngine;
                using UnityEngine.SceneManagement;

                namespace Radical { public static class Runtime { public static string Target() { return "vita"; } } }
                namespace StylizedWater {
                    public class StylizedWater : MonoBehaviour {
                        public bool useReflection = true, useRefractionCam = true, showReflection = true, enableMaskRendering = true, enableShadows = true;
                    }
                }
                namespace UnityStandardAssets.ImageEffects {
                    public class ScreenOverlay : MonoBehaviour { public float intensity; }
                }
                namespace ch.sycoforge.Decal {
                    public class EasyDecal : MonoBehaviour { public bool baked; }
                }
                namespace VLB {
                    public class VolumetricLightBeam : MonoBehaviour { public float depthBlendDistance = 2.5f; }
                }
                namespace Pathfinding {
                    public class AIBase : MonoBehaviour {
                        float _repathRate = 0.25f;
                        public float repathRate { get { return _repathRate; } set { _repathRate = value; } }
                    }
                    public class AIPath : AIBase { }
                    namespace RVO { public class RVOSimulator : MonoBehaviour { public int desiredSimulationFPS = 60; } }
                }
                public class PixelPerfectCamera : MonoBehaviour {
                    public int adjustCalls;
                    public void AdjustSize() { adjustCalls++; }
                }
                public class PixelPerfectCameraLocal : MonoBehaviour {
                    public int adjustCalls;
                    public void AdjustSize() { adjustCalls++; }
                }
                namespace RootMotion.FinalIK {
                    public class AimIK : MonoBehaviour { }
                    public class LimbIK : MonoBehaviour { }
                }
                public class FogVolume : MonoBehaviour { }
                public class NonCriticalLight : MonoBehaviour { }
                public class EnemyNodeTagger : MonoBehaviour { public float updateCycle = 0.1f; }
                public class CustomImageEffect : MonoBehaviour { }
                public class EnemyController : MonoBehaviour { }
                public class EnemyFXOption { public static bool ComplexEnemyFX = false; }
                public class GradientFog : MonoBehaviour { }
                public class IrrelevantScript : MonoBehaviour { }

                class CheckOptimizePostFx {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }

                    static GameObject MakeGo(string name, int sceneHandle) {
                        var go = new GameObject(name);
                        go.scene = new Scene { handle = sceneHandle, name = sceneHandle == 2 ? "DontDestroyOnLoad" : "ROT_Rotfront" };
                        return go;
                    }

                    static int Main() {
                        var objs = new List<UnityEngine.Object>();
                        var cams = new List<Camera>();

                        // Bulk background scene clutter (~5,300 objects) mirroring ROT_Rotfront density.
                        for (int i = 0; i < 2000; i++) {
                            var go = MakeGo("Prop_" + i, 1);
                            objs.Add(go.AddComponent<IrrelevantScript>());
                            objs.Add(go.AddComponent<MeshRenderer>());
                        }
                        for (int i = 0; i < 1000; i++) {
                            var go = MakeGo("Native_" + i, 1);
                            objs.Add(go.AddComponent<Animator>());
                        }
                        for (int i = 0; i < 200; i++) {
                            var go = MakeGo("NoShadowLight_" + i, 1);
                            var l = go.AddComponent<Light>();
                            l.type = LightType.Point;
                            l.shadows = LightShadows.None;
                            objs.Add(l);
                        }
                        for (int i = 0; i < 100; i++) {
                            var go = MakeGo("SmallPs_" + i, 1);
                            var ps = go.AddComponent<ParticleSystem>();
                            ps.mainState.maxParticles = 40;
                            objs.Add(ps);
                        }

                        // Target components in active scene (handle=1), DontDestroyOnLoad (handle=2), and prefab (handle=0).
                        var fogActive = MakeGo("FogVol_1", 1).AddComponent<FogVolume>();
                        var fogDdol = MakeGo("FogVol_DDOL", 2).AddComponent<FogVolume>();
                        var fogPrefab = MakeGo("FogVol_Prefab", 0).AddComponent<FogVolume>();
                        objs.Add(fogActive); objs.Add(fogDdol); objs.Add(fogPrefab);

                        var nclGo = MakeGo("NclLight", 1);
                        var ncl = nclGo.AddComponent<NonCriticalLight>();
                        var nclLight = nclGo.AddComponent<Light>();
                        nclLight.enabled = true;
                        objs.Add(ncl); objs.Add(nclLight);

                        var water = MakeGo("Water", 1).AddComponent<StylizedWater.StylizedWater>();
                        objs.Add(water);

                        var soIdle = MakeGo("FadeIdle", 1).AddComponent<UnityStandardAssets.ImageEffects.ScreenOverlay>();
                        soIdle.intensity = 0f;
                        var soActive = MakeGo("FadeActive", 1).AddComponent<UnityStandardAssets.ImageEffects.ScreenOverlay>();
                        soActive.intensity = 0.5f;
                        var soInv = MakeGo("Inventory Camera", 1).AddComponent<UnityStandardAssets.ImageEffects.ScreenOverlay>();
                        soInv.intensity = 0f;
                        objs.Add(soIdle); objs.Add(soActive); objs.Add(soInv);

                        var decalBaked = MakeGo("DecalBaked", 1).AddComponent<ch.sycoforge.Decal.EasyDecal>();
                        decalBaked.baked = true;
                        var decalLive = MakeGo("DecalLive", 1).AddComponent<ch.sycoforge.Decal.EasyDecal>();
                        decalLive.baked = false;
                        objs.Add(decalBaked); objs.Add(decalLive);

                        var tagger = MakeGo("Tagger", 1).AddComponent<EnemyNodeTagger>();
                        var vlb = MakeGo("Beam", 1).AddComponent<VLB.VolumetricLightBeam>();
                        var ciePc = MakeGo("PC Camera", 1).AddComponent<CustomImageEffect>();
                        var cieOther = MakeGo("OtherCam", 1).AddComponent<CustomImageEffect>();
                        var aiLow = MakeGo("EnemyAI", 1).AddComponent<Pathfinding.AIPath>();
                        var aiHigh = MakeGo("EnemyAI2", 1).AddComponent<Pathfinding.AIPath>();
                        aiHigh.repathRate = 1.2f;
                        var rvo = MakeGo("RVO", 1).AddComponent<Pathfinding.RVO.RVOSimulator>();
                        objs.Add(tagger); objs.Add(vlb); objs.Add(ciePc); objs.Add(cieOther);
                        objs.Add(aiLow); objs.Add(aiHigh); objs.Add(rvo);

                        // Enemy IK under EnemyController vs non-enemy.
                        var enemyRoot = MakeGo("EnemyRoot", 1);
                        enemyRoot.AddComponent<EnemyController>();
                        var ikChild = MakeGo("IKChild", 1);
                        ikChild.transform.parent = enemyRoot.transform;
                        var aimIk = ikChild.AddComponent<RootMotion.FinalIK.AimIK>();
                        var limbIk = ikChild.AddComponent<RootMotion.FinalIK.LimbIK>();
                        var playerIk = MakeGo("PlayerIK", 1).AddComponent<RootMotion.FinalIK.AimIK>();
                        objs.Add(aimIk); objs.Add(limbIk); objs.Add(playerIk);

                        // Lights with shadows.
                        var ptLight = MakeGo("PtShadow", 1).AddComponent<Light>();
                        ptLight.type = LightType.Point; ptLight.shadows = LightShadows.Hard;
                        var shortSpot = MakeGo("SpotShort", 1).AddComponent<Light>();
                        shortSpot.type = LightType.Spot; shortSpot.shadows = LightShadows.Soft; shortSpot.range = 20f;
                        var longSpot = MakeGo("SpotLong", 1).AddComponent<Light>();
                        longSpot.type = LightType.Spot; longSpot.shadows = LightShadows.Hard; longSpot.range = 48f;
                        var dirLight = MakeGo("DirLight", 1).AddComponent<Light>();
                        dirLight.type = LightType.Directional; dirLight.shadows = LightShadows.Hard;
                        var prefabPtLight = MakeGo("PrefabPt", 0).AddComponent<Light>();
                        prefabPtLight.type = LightType.Point; prefabPtLight.shadows = LightShadows.Hard;
                        objs.Add(ptLight); objs.Add(shortSpot); objs.Add(longSpot); objs.Add(dirLight); objs.Add(prefabPtLight);

                        // ParticleSystems needing cap / collision off.
                        var bigPs = MakeGo("BigPs", 1).AddComponent<ParticleSystem>();
                        bigPs.mainState.maxParticles = 1000; bigPs.collState.enabled = true;
                        var prefabPs = MakeGo("PrefabPs", 0).AddComponent<ParticleSystem>();
                        prefabPs.mainState.maxParticles = 1000; prefabPs.collState.enabled = true;
                        objs.Add(bigPs); objs.Add(prefabPs);

                        // RenderTextures.
                        var rtMain = new RenderTexture { name = "MainScreen", antiAliasing = 1 };
                        var rtEnemy = new RenderTexture { name = "Enemy FX", antiAliasing = 1, created = true };
                        var rtUiOv = new RenderTexture { name = "UI Overlay", antiAliasing = 1, created = true };
                        var rtMsaa = new RenderTexture { name = "AuxRT", antiAliasing = 4, created = true };
                        objs.Add(rtMain); objs.Add(rtEnemy); objs.Add(rtUiOv); objs.Add(rtMsaa);

                        // Cameras + Canvas rebind.
                        var diagCamGo = MakeGo("Diag/Effects Camera", 2);
                        var diagCam = diagCamGo.AddComponent<Camera>();
                        var uiOvCamGo = MakeGo("UI Overlay Camera", 2);
                        uiOvCamGo.transform.parent = diagCamGo.transform;
                        var uiOvCam = uiOvCamGo.AddComponent<Camera>();
                        var mainCam = MakeGo("Main Camera", 1).AddComponent<Camera>();
                        mainCam.cullingMask = 1 | (1 << 23);
                        mainCam.targetTexture = rtMain;
                        mainCam.depth = 0f;
                        mainCam.depthTextureMode = DepthTextureMode.Depth;
                        var dish = MakeGo("Dish East", 1);
                        dish.SetActive(false);
                        var radar = MakeGo("Camera", 1).AddComponent<Camera>();
                        radar.transform.parent = dish.transform;
                        radar.targetTexture = new RenderTexture { name = "RadioStationSmall" };
                        var radarFog = radar.gameObject.AddComponent<GradientFog>();
                        var off = MakeGo("Camera", 1).AddComponent<Camera>();
                        off.transform.parent = dish.transform;
                        off.targetTexture = radar.targetTexture;
                        var offFog = off.gameObject.AddComponent<GradientFog>();
                        offFog.enabled = false;
                        var other = MakeGo("Camera", 1).AddComponent<Camera>();
                        other.transform.parent = dish.transform;
                        other.targetTexture = new RenderTexture { name = "Other" };
                        var otherFog = other.gameObject.AddComponent<GradientFog>();
                        objs.Add(radarFog); objs.Add(offFog); objs.Add(otherFog);
                        cams.Add(radar); cams.Add(off); cams.Add(other);
                        var vhsCam = MakeGo("VHS UI", 2).AddComponent<Camera>();
                        cams.Add(diagCam); cams.Add(uiOvCam); cams.Add(mainCam); cams.Add(vhsCam);

                        var canvasGo = MakeGo("HudCanvas", 1);
                        canvasGo.layer = 23;
                        var canvas = canvasGo.AddComponent<Canvas>();
                        canvas.worldCamera = uiOvCam;
                        objs.Add(canvas);

                        // Enemy masks (Renderers).
                        var klbrMask = MakeGo("KLBR_BodyMask", 1).AddComponent<MeshRenderer>();
                        var bodyFx = MakeGo("Enemy_BodyFX", 1).AddComponent<MeshRenderer>();
                        var shieldFx = MakeGo("Boss_ShieldFX", 1).AddComponent<MeshRenderer>();
                        var prefabMask = MakeGo("KLBR_BodyMask", 0).AddComponent<MeshRenderer>();
                        objs.Add(klbrMask); objs.Add(bodyFx); objs.Add(shieldFx); objs.Add(prefabMask);

                        Resources.sceneObjects = objs.ToArray();
                        Resources.cameras = cams.ToArray();

                        // Initialize s_ComplexEnemyFxField once so simple==true mirrors live Vita runtime.
                        VitaRuntime.ApplyLowSpecGameToggles();

                        // Reset counters right before OptimizeScenePostFx!
                        Component.GameObjectGets = 0;
                        Scene.IsValidCalls = 0;
                        Resources.FindAllCounts.Clear();

                        VitaRuntime.OptimizeScenePostFx("ROT_Rotfront");

                        // 1. Exact functional parity assertions across every phase:
                        Assert(!fogActive.enabled, "active FogVolume disabled");
                        Assert(!fogDdol.enabled, "DontDestroyOnLoad FogVolume disabled");
                        Assert(fogPrefab.enabled, "prefab FogVolume untouched");
                        Assert(!nclLight.enabled, "NonCriticalLight disabled");
                        Assert(!water.useReflection && !water.useRefractionCam && !water.showReflection &&
                               !water.enableMaskRendering && !water.enableShadows, "StylizedWater extra passes disabled");
                        Assert(!soIdle.enabled && soActive.enabled && soInv.enabled, "ScreenOverlay idle/active/Inventory parity");
                        Assert(!decalBaked.enabled && decalLive.enabled, "EasyDecal baked/live parity");
                        Assert(Math.Abs(tagger.updateCycle - 0.5f) < 0.001f, "EnemyNodeTagger tuned");
                        Assert(vlb.depthBlendDistance == 0f, "VolumetricLightBeam depthBlendDistance cleared");
                        Assert(!ciePc.enabled && cieOther.enabled, "CustomImageEffect PC Camera only");
                        // Pathfinding.AIBase.repathRate is an inherited property (not a field), so FindInstanceField is a baseline no-op.
                        Assert(Math.Abs(aiLow.repathRate - 0.25f) < 0.001f && Math.Abs(aiHigh.repathRate - 1.2f) < 0.001f, "AIPath inherited AIBase.repathRate property preserves baseline no-op parity");
                        Assert(rvo.desiredSimulationFPS == 15, "RVOSimulator capped to 15");
                        Assert(!aimIk.enabled && !limbIk.enabled && playerIk.enabled, "Enemy IK parity");
                        Assert(ptLight.shadows == LightShadows.None && shortSpot.shadows == LightShadows.None, "Point & short Spot shadows off");
                        Assert(longSpot.shadows == LightShadows.Hard && dirLight.shadows == LightShadows.Hard && prefabPtLight.shadows == LightShadows.Hard,
                               "Long Spot, Directional, and prefab lights preserved");
                        Assert(bigPs.mainState.maxParticles == 200 && !bigPs.collState.enabled, "Big ParticleSystem capped & collision off");
                        Assert(prefabPs.mainState.maxParticles == 1000 && prefabPs.collState.enabled, "Prefab ParticleSystem untouched");
                        Assert(rtEnemy.released && rtUiOv.released && rtMsaa.released && rtMsaa.antiAliasing == 1 && !rtMain.released,
                               "RenderTextures trimmed cleanly");
                        Assert(mainCam.depthTextureMode == DepthTextureMode.None && (mainCam.cullingMask & (1 << 23)) == 0,
                               "Main Camera tightened with Layer 23 excluded so door icons never depth-clip walls");
                        Assert(radarFog.enabled && radar.depthTextureMode == DepthTextureMode.Depth && !dish.activeSelf,
                               "Dish East gets depth without activating the antenna display");
                        Assert(!offFog.enabled && off.depthTextureMode == DepthTextureMode.None, "Disabled radar fog stays off");
                        Assert(!otherFog.enabled && other.depthTextureMode == DepthTextureMode.None, "Other camera targets stay depth-free");
                        Assert(!uiOvCam.enabled && vhsCam.enabled && vhsCam.cullingMask == (1 << 23) &&
                               vhsCam.clearFlags == CameraClearFlags.Depth && vhsCam.targetTexture == rtMain &&
                               Math.Abs(vhsCam.depth - 0.01f) < 0.001f &&
                               canvas.worldCamera == diagCam && canvasGo.layer == 7,
                               "VHS UI preserved as Depth-clear Layer 23 overlay on MainScreen while UI Overlay Camera stays disabled");
                        Assert(!klbrMask.enabled && !bodyFx.enabled && !shieldFx.enabled && prefabMask.enabled, "Enemy mask Renderers parity");

                        // 2. Massive icall reduction assertions (>97% reduction vs unoptimized 12,000+ get_gameObject / 5,300+ IsValid):
                        int behFinds = 0, rtFinds = 0;
                        Resources.FindAllCounts.TryGetValue(typeof(Behaviour), out behFinds);
                        Resources.FindAllCounts.TryGetValue(typeof(RenderTexture), out rtFinds);
                        Assert(behFinds == 0, "zero FindObjectsOfTypeAll<Behaviour>() calls, got " + behFinds);
                        Assert(rtFinds == 1, "single shared FindObjectsOfTypeAll<RenderTexture>() call, got " + rtFinds);
                        Assert(Component.GameObjectGets < 120,
                               "expected <120 get_gameObject icalls across 5,300+ objects, got " + Component.GameObjectGets);
                        Assert(Scene.IsValidCalls < 120,
                               "expected <120 Scene.IsValid icalls across 5,300+ objects, got " + Scene.IsValidCalls);
                        Console.WriteLine("OPTIMIZE_POSTFX_OK goGets=" + Component.GameObjectGets +
                                          " isValid=" + Scene.IsValidCalls + " rtFinds=" + rtFinds);

                        // 3. Regression test: exception mid-behaviours scan after collecting 1st enemy IK solver
                        //    must clear partial ikSolvers so Phase 5 fallback disables BOTH solvers!
                        var enemyMid = MakeGo("EnemyMid", 1);
                        enemyMid.AddComponent<EnemyController>();
                        var ikChild1 = MakeGo("IKChild1", 1);
                        ikChild1.transform.parent = enemyMid.transform;
                        var ikChild2 = MakeGo("IKChild2", 1);
                        ikChild2.transform.parent = enemyMid.transform;
                        var aimBefore = ikChild1.AddComponent<RootMotion.FinalIK.AimIK>();
                        var thrower = MakeGo("BrokenFog", 1).AddComponent<FogVolume>();
                        thrower.throwOnGameObject = true;
                        var limbAfter = ikChild2.AddComponent<RootMotion.FinalIK.LimbIK>();
                        Resources.sceneObjects = new UnityEngine.Object[] { aimBefore, thrower, limbAfter };
                        Resources.cameras = new Camera[0];
                        Debug.Warnings.Clear();
                        VitaRuntime.OptimizeScenePostFx("ROT_Rotfront");
                        Assert(Debug.Warnings.Exists(w => w.Contains("behaviours")), "mid-scan exception warned behaviours phase");
                        Assert(!aimBefore.enabled && !limbAfter.enabled,
                               "mid-scan exception clears partial ikSolvers and disables BOTH enemy IK solvers via fallback");

                        // 4. VitaCameraMonitor.Rescan() targeted PixelPerfectCamera & PixelPerfectCameraLocal coverage:
                        var ppcActive = MakeGo("PPC_Active", 1).AddComponent<PixelPerfectCamera>();
                        var ppcLocal = MakeGo("PPC_Local", 1).AddComponent<PixelPerfectCameraLocal>();
                        var ppcPrefab = MakeGo("PPC_Prefab", 0).AddComponent<PixelPerfectCamera>();
                        var ppcLocalPrefab = MakeGo("PPC_LocalPrefab", 0).AddComponent<PixelPerfectCameraLocal>();
                        Resources.sceneObjects = new UnityEngine.Object[] { ppcActive, ppcLocal, ppcPrefab, ppcLocalPrefab };
                        Resources.cameras = new Camera[0];
                        Resources.FindAllCounts.Clear();
                        const System.Reflection.BindingFlags anyInst = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                        Type monType = typeof(VitaRuntime).GetNestedType("VitaCameraMonitor", System.Reflection.BindingFlags.NonPublic);
                        object mon = Activator.CreateInstance(monType, true);
                        monType.GetMethod("Rescan", anyInst).Invoke(mon, null);
                        int rescanBehFinds = 0;
                        Resources.FindAllCounts.TryGetValue(typeof(Behaviour), out rescanBehFinds);
                        Assert(rescanBehFinds == 0, "Rescan performs zero FindObjectsOfTypeAll<Behaviour>() calls");
                        Assert(ppcActive.adjustCalls == 1 && !ppcActive.enabled, "PixelPerfectCamera adjusted and disabled");
                        Assert(ppcLocal.adjustCalls == 1 && !ppcLocal.enabled, "PixelPerfectCameraLocal adjusted and disabled");
                        Assert(ppcPrefab.adjustCalls == 0 && ppcPrefab.enabled, "Prefab PixelPerfectCamera untouched");
                        Assert(ppcLocalPrefab.adjustCalls == 0 && ppcLocalPrefab.enabled, "Prefab PixelPerfectCameraLocal untouched");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            build = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:CheckOptimizePostFx.exe",
                 "UnityStubs.cs", str(ROOT / "recovered/compat/VitaRuntime.cs"), "CheckOptimizePostFx.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            run = subprocess.run(
                [str(tmp / "CheckOptimizePostFx.exe")] if os.name == "nt" else ["mono", str(tmp / "CheckOptimizePostFx.exe")],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertIn("OPTIMIZE_POSTFX_OK", run.stdout)

    def test_vita_playtest_fixes_vhs_ui_savepoint_and_shadow_casters(self):
        csc = _find_csc()
        if not csc:
            self.skipTest("requires csc")
        with tempfile.TemporaryDirectory() as tmp_name:
            tmp = Path(tmp_name)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "CheckPlaytestFixes.cs").write_text("""
                using System;
                using System.Collections.Generic;
                using System.Reflection;
                using Signalis;
                using UnityEngine;
                using UnityEngine.Rendering;
                using UnityEngine.SceneManagement;

                namespace Radical { public static class Runtime { public static string Target() { return "vita"; } } }
                public class SavePoint : MonoBehaviour { }

                class CheckPlaytestFixes {
                    static void Assert(bool c, string m) { if (!c) throw new Exception("FAIL: " + m); }
                    static GameObject MakeGo(string name, int sceneHandle) {
                        var go = new GameObject(name);
                        go.scene = new Scene { handle = sceneHandle, name = "SUR_Surface" };
                        return go;
                    }

                    static int Main() {
                        var objs = new List<UnityEngine.Object>();
                        var cams = new List<Camera>();

                        // 1. SavePoint TV: empty solid-color red camera targeting TinyPCScreen + Spotlight/PointLight ForcePixel.
                        var tinyPcRt = new RenderTexture { name = "TinyPCScreen", width = 64, height = 64 };
                        var spGo = MakeGo("SavePoint", 1);
                        var sp = spGo.AddComponent<SavePoint>();
                        objs.Add(sp);
                        var spCamGo = MakeGo("Camera", 1);
                        spCamGo.transform.SetParent(spGo.transform, false);
                        var spCam = spCamGo.AddComponent<Camera>();
                        spCam.cullingMask = 0;
                        spCam.clearFlags = CameraClearFlags.SolidColor;
                        spCam.backgroundColor = new Color(1f, 0f, 0f, 0f);
                        spCam.targetTexture = tinyPcRt;
                        cams.Add(spCam);

                        var spModel = MakeGo("Model", 1);
                        spModel.transform.SetParent(spGo.transform, false);
                        var spSpot = MakeGo("Spotlight", 1).AddComponent<Light>();
                        spSpot.gameObject.transform.SetParent(spModel.transform, false);
                        spSpot.type = LightType.Spot;
                        spSpot.range = 10f;
                        spSpot.renderMode = LightRenderMode.Auto;
                        var spPoint = MakeGo("PointLight", 1).AddComponent<Light>();
                        spPoint.gameObject.transform.SetParent(spModel.transform, false);
                        spPoint.type = LightType.Point;
                        spPoint.range = 6f;
                        spPoint.renderMode = LightRenderMode.Auto;
                        var otherLight = MakeGo("AmbientLamp", 1).AddComponent<Light>();
                        otherLight.type = LightType.Point;
                        otherLight.renderMode = LightRenderMode.Auto;
                        objs.Add(spSpot); objs.Add(spPoint); objs.Add(otherLight);

                        // 2. Selective shadow caster pruning.
                        var elsterSkinned = MakeGo("ElsterBody", 1).AddComponent<SkinnedMeshRenderer>();
                        elsterSkinned.shadowCastingMode = ShadowCastingMode.On;
                        elsterSkinned.bounds = new Bounds(Vector3.zero, new Vector3(0.6f, 1.7f, 0.5f));
                        var doorGrate = MakeGo("EXC_DoorN", 1).AddComponent<MeshRenderer>();
                        doorGrate.gameObject.layer = 24; // Doors
                        doorGrate.shadowCastingMode = ShadowCastingMode.On;
                        doorGrate.bounds = new Bounds(Vector3.zero, new Vector3(2f, 2.5f, 0.2f));
                        var interactable = MakeGo("Terminal", 1).AddComponent<MeshRenderer>();
                        interactable.gameObject.layer = 19; // Interactables
                        interactable.shadowCastingMode = ShadowCastingMode.On;
                        interactable.bounds = new Bounds(Vector3.zero, new Vector3(0.5f, 0.5f, 0.5f));
                        var pillar = MakeGo("SupportPillar", 1).AddComponent<MeshRenderer>();
                        pillar.shadowCastingMode = ShadowCastingMode.On;
                        pillar.bounds = new Bounds(Vector3.zero, new Vector3(0.8f, 3.2f, 0.8f));
                        var flatFloor = MakeGo("HallFloorTile", 1).AddComponent<MeshRenderer>();
                        flatFloor.shadowCastingMode = ShadowCastingMode.On;
                        flatFloor.bounds = new Bounds(Vector3.zero, new Vector3(4f, 0.1f, 4f));
                        var rotorzChunk = MakeGo("chunk_0_0", 1).AddComponent<MeshRenderer>();
                        rotorzChunk.shadowCastingMode = ShadowCastingMode.On;
                        rotorzChunk.bounds = new Bounds(Vector3.zero, new Vector3(12f, 3.5f, 12f));
                        var tinyMug = MakeGo("CoffeeMug", 1).AddComponent<MeshRenderer>();
                        tinyMug.shadowCastingMode = ShadowCastingMode.On;
                        tinyMug.bounds = new Bounds(Vector3.zero, new Vector3(0.2f, 0.25f, 0.2f));
                        var bigBatch = MakeGo("RoomShell", 1).AddComponent<MeshRenderer>();
                        bigBatch.isPartOfStaticBatch = true;
                        bigBatch.shadowCastingMode = ShadowCastingMode.On;
                        bigBatch.bounds = new Bounds(Vector3.zero, new Vector3(24f, 4f, 24f));
                        var shadowBlocker = MakeGo("Cube (1)", 1).AddComponent<MeshRenderer>();
                        shadowBlocker.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                        shadowBlocker.bounds = new Bounds(Vector3.zero, new Vector3(0.3f, 0.2f, 0.3f));
                        objs.Add(elsterSkinned); objs.Add(doorGrate); objs.Add(interactable);
                        objs.Add(pillar); objs.Add(flatFloor); objs.Add(rotorzChunk);
                        objs.Add(tinyMug); objs.Add(bigBatch); objs.Add(shadowBlocker);

                        // 3. Main Camera + VHS UI + Diag/Effects Camera + RenderCam for Native Split Mode sync.
                        var mainScreenRt = new RenderTexture { name = "MainScreen", width = 640, height = 360 };
                        var uiOvRt = new RenderTexture { name = "UI Overlay", width = 640, height = 360 };
                        objs.Add(mainScreenRt); objs.Add(uiOvRt);

                        var rig = MakeGo("Angled Camera Rig", 1);
                        var localSpace = MakeGo("LocalSpace", 1);
                        localSpace.transform.SetParent(rig.transform, false);
                        var mainCamGo = MakeGo("Main Camera", 1);
                        mainCamGo.transform.SetParent(localSpace.transform, false);
                        var mainCam = mainCamGo.AddComponent<Camera>();
                        mainCam.targetTexture = mainScreenRt;
                        mainCam.cullingMask = -1;
                        mainCam.depth = 0f;

                        var vhsCamGo = MakeGo("VHS UI", 1);
                        vhsCamGo.transform.SetParent(mainCamGo.transform, false);
                        var vhsCam = vhsCamGo.AddComponent<Camera>();
                        vhsCam.targetTexture = uiOvRt;
                        vhsCam.cullingMask = 1 << 23;
                        vhsCam.clearFlags = CameraClearFlags.SolidColor;
                        vhsCam.depth = 10f;

                        var uiRoot = MakeGo("UI", 2);
                        var diagCamGo = MakeGo("Diag/Effects Camera", 2);
                        diagCamGo.transform.SetParent(uiRoot.transform, false);
                        var diagCam = diagCamGo.AddComponent<Camera>();
                        diagCam.targetTexture = mainScreenRt;
                        diagCam.depth = 50f;

                        var renderRoot = MakeGo("RenderCam", 2);
                        var renderCamGo = MakeGo("Camera", 2);
                        renderCamGo.transform.SetParent(renderRoot.transform, false);
                        var renderCam = renderCamGo.AddComponent<Camera>();

                        cams.Add(mainCam); cams.Add(vhsCam); cams.Add(diagCam); cams.Add(renderCam);
                        Camera.liveCameras = cams.ToArray();
                        Resources.sceneObjects = objs.ToArray();
                        Resources.cameras = cams.ToArray();

                        GL.clearCalls = 0;
                        GL.lastClearTarget = null;
                        VitaRuntime.OptimizeScenePostFx("SUR_Surface");

                        // Verify Fix 3: SavePoint TV cleared to red & lights forced per-pixel.
                        Assert(!spCam.enabled, "SavePoint/Camera disabled after one-shot red clear");
                        Assert(GL.clearCalls == 1 && GL.lastClearTarget == tinyPcRt &&
                               Math.Abs(GL.lastClearColor.r - 1f) < 0.001f &&
                               Math.Abs(GL.lastClearColor.g) < 0.001f &&
                               Math.Abs(GL.lastClearColor.b) < 0.001f &&
                               Math.Abs(GL.lastClearColor.a - 1f) < 0.001f,
                               "TinyPCScreen cleared once to solid red (1,0,0,1)");
                        Assert(spSpot.renderMode == LightRenderMode.ForcePixel &&
                               spPoint.renderMode == LightRenderMode.ForcePixel,
                               "SavePoint Spotlight and PointLight forced to LightRenderMode.ForcePixel");
                        Assert(otherLight.renderMode == LightRenderMode.Auto, "Unrelated lights keep Auto renderMode");

                        // Verify Fix 4: HeightFogScatter calibration & selective shadow caster pruning.
                        Assert(Math.Abs(VitaRuntime.HeightFogScatter(1) - 0.32f) < 1e-6f &&
                               Math.Abs(VitaRuntime.HeightFogScatter(3) - 0.24f) < 1e-6f &&
                               VitaRuntime.HeightFogScatter(1) > VitaRuntime.HeightFogScatter(3),
                               "HeightFogScatter calibrated (Low=0.32 > High=0.24)");
                        Assert(elsterSkinned.shadowCastingMode == ShadowCastingMode.On, "SkinnedMeshRenderer kept");
                        Assert(doorGrate.shadowCastingMode == ShadowCastingMode.On, "Doors layer kept");
                        Assert(interactable.shadowCastingMode == ShadowCastingMode.On, "Interactables layer kept");
                        Assert(pillar.shadowCastingMode == ShadowCastingMode.On, "Tall architectural pillar kept");
                        Assert(flatFloor.shadowCastingMode == ShadowCastingMode.Off, "Flat floor pruned");
                        Assert(rotorzChunk.shadowCastingMode == ShadowCastingMode.Off, "Rotorz tile chunk pruned");
                        Assert(tinyMug.shadowCastingMode == ShadowCastingMode.Off, "Tiny decorative prop pruned");
                        Assert(bigBatch.shadowCastingMode == ShadowCastingMode.Off, "Giant static room batch pruned");
                        Assert(shadowBlocker.shadowCastingMode == ShadowCastingMode.ShadowsOnly && shadowBlocker.enabled,
                               "ShadowsOnly invisible shadow-blocker cube NEVER turned into visible ShadowCastingMode.Off");

                        // Even under aggressive casterMode=2, ShadowsOnly must NEVER become Off (disables enabled instead).
                        Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_SHADOW_CASTERS", "2");
                        try {
                            VitaRuntime.OptimizeScenePostFx("SUR_Surface");
                            Assert(shadowBlocker.shadowCastingMode == ShadowCastingMode.ShadowsOnly && !shadowBlocker.enabled,
                                   "casterMode=2 disables ShadowsOnly renderer without exposing it via ShadowCastingMode.Off");
                        } finally {
                            Environment.SetEnvironmentVariable("RADICAL_GAME_VITA_SHADOW_CASTERS", null);
                        }

                        // Verify Fix 2: Main Camera excludes Layer 23; VHS UI stays enabled on MainScreen with Depth clear,
                        // AND Native Split Mode syncs VHS UI to backbuffer and restores it cleanly on rollback!
                        Assert((mainCam.cullingMask & (1 << 23)) == 0, "Main Camera excludes Layer 23");
                        Assert(vhsCam.enabled && vhsCam.targetTexture == mainScreenRt &&
                               vhsCam.cullingMask == (1 << 23) &&
                               vhsCam.clearFlags == CameraClearFlags.Depth &&
                               Math.Abs(vhsCam.depth - 0.01f) < 0.001f,
                               "VHS UI renders Layer 23 directly to MainScreen with Depth clear");

                        Type monType = typeof(VitaRuntime).GetNestedType("VitaCameraMonitor", BindingFlags.NonPublic);
                        object mon = Activator.CreateInstance(monType, true);
                        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                        monType.GetMethod("Rescan", anyInst).Invoke(mon, null);
                        // Ensure VHS UI targeting MainScreen does NOT block Native Split Mode!
                        bool canSplit = (bool)monType.GetMethod("ShouldUseSplitMode", anyInst).Invoke(mon, new object[] { VitaRuntime.NativeRenderMode, false });
                        Assert(canSplit, "VHS UI on MainScreen must not block Native Split Mode");
                        monType.GetMethod("EnterSplitMode", anyInst).Invoke(mon, null);
                        Assert(mainCam.targetTexture == null && vhsCam.targetTexture == null &&
                               vhsCam.clearFlags == CameraClearFlags.Depth &&
                               Math.Abs(vhsCam.depth - (mainCam.depth + 0.01f)) < 0.001f,
                               "EnterSplitMode retargets both Main Camera and VHS UI to backbuffer");
                        monType.GetMethod("RollbackSplitMutations", anyInst).Invoke(mon, null);
                        Assert(mainCam.targetTexture == mainScreenRt && vhsCam.targetTexture == mainScreenRt,
                               "RollbackSplitMutations restores both Main Camera and VHS UI to MainScreen");

                        Console.WriteLine("PLAYTEST_FIXES_OK");
                        return 0;
                    }
                }
            """, encoding="utf-8")
            build = subprocess.run(
                [str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:CheckPlaytestFixes.exe",
                 "UnityStubs.cs", str(ROOT / "recovered/compat/VitaRuntime.cs"), "CheckPlaytestFixes.cs"],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
            run = subprocess.run(
                [str(tmp / "CheckPlaytestFixes.exe")] if os.name == "nt" else ["mono", str(tmp / "CheckPlaytestFixes.exe")],
                cwd=tmp, capture_output=True, text=True,
            )
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            self.assertIn("PLAYTEST_FIXES_OK", run.stdout)
