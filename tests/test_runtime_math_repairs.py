"""Structural checks for restored native math in the recovered game assemblies."""

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


@unittest.skipUnless(DUMP.is_file() and all((RECOVERED / "il" / (name + ".dll")).is_file()
                                          for name in ("Assembly-CSharp", "Assembly-CSharp-firstpass")),
                     "requires port.py build repair")
class RuntimeMathRepairs(unittest.TestCase):
    def instructions(self, method, assembly="Assembly-CSharp"):
        body = dump(assembly, method)
        self.assertIn("== " + method, body)
        self.assertNotIn("__Rewind::", body)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
        return re.sub(r"(?<=\d),(?=\d)", ".", code)

    def test_inventory_pulses_use_unscaled_time(self):
        code = self.instructions("InventoryThumbs::ItemViewHandling()")
        rates = re.findall(
            r"Time::get_unscaledTime\(\) ldc.r4 (\d+) mul call System.Single "
            r"UnityEngine.Mathf::Sin\(System.Single\) call UnityEngine.Color UnityEngine.Color::Lerp\(", code)
        self.assertEqual(rates, ["10", "5", "5"])

    def test_sidestep_lifts_each_foot_along_the_step_arc(self):
        code = self.instructions("ikSidestepFootPlacer::LateUpdate()")
        lifts = re.findall(
            r"ldfld UnityEngine.Transform ikSidestepFootPlacer::(Left|Right) stloc (V\d+) ldloca(?:\.s)? (V\d+) "
            r"ldarg.0 ldfld System.Single ikSidestepFootPlacer::t ldc.r4 3\.14159\d+ mul "
            r"call System.Single UnityEngine.Mathf::Sin\(System.Single\) ldloc V\d+ "
            r"ldarg.0 ldfld System.Single ikSidestepFootPlacer::stepHeight mul "
            r"ldarg.0 ldfld System.Single ikSidestepFootPlacer::predefinedStepLength mul neg mul "
            r"stfld System.Single UnityEngine.Vector3::z .*?ldloca(?:\.s)? \3 ldfld System.Single UnityEngine.Vector3::z "
            r"newobj System.Void UnityEngine.Vector3::.ctor\([^)]*\) stloc (V\d+) "
            r"ldloc \2 ldloc \4 callvirt System.Void UnityEngine.Transform::set_localPosition\(", code)
        self.assertEqual([lift[0] for lift in lifts], ["Left", "Right"])
        self.assertEqual(code.count("Mathf::Sin("), 2)

    def test_radio_quantizes_each_new_accumulator_before_adjusting_frequency(self):
        code = self.instructions("RadioUI::Update()")
        locals_ = re.findall(r"ldloc (V\d+) stfld System.Single RadioUI::accumulated", code)
        self.assertEqual(len(locals_), 2)
        steps = re.findall(
            r"ldloc (V\d+) ldc.r4 10 mul call System.Single UnityEngine.Mathf::Floor\(System.Single\) "
            r"ldc.r4 10 div ldarg.0 ldfld System.Single RadioUI::_frequencySteps mul "
            r"(?:ldloc V\d+ ldfld System.Single RadioManager::_frequency )?"
            r"(add|sub) stfld System.Single RadioManager::_frequency", code)
        self.assertEqual(steps, [(locals_[0], "sub"), (locals_[1], "add")])

    def test_cables_share_one_sag_factor_across_all_axes(self):
        for kind in ("Simple", "Static"):
            with self.subTest(kind=kind):
                code = self.instructions(f"Cable_Procedural_{kind}::Animate()", "Assembly-CSharp-firstpass")
                sag = re.search(
                    r"ldloc.1 conv.r4 ldloc.0 ldc.i4.m1 add conv.r4 div stloc (V\d+) .*?"
                    r"ldloc \1 ldc.r4 3\.14159\d+ mul call System.Single "
                    r"UnityEngine.Mathf::Sin\(System.Single\) stloc (V\d+)", code)
                self.assertIsNotNone(sag)
                self.assertEqual(code.count("ldloc " + sag[2] + " mul"), 3)
                self.assertEqual(code.count("Mathf::Sin("), 2 if kind == "Simple" else 1)
                self.assertIn("Vector3::ClampMagnitude(", code)
                self.assertIn("LineRenderer::SetPosition(", code)
                if kind == "Simple":
                    self.assertRegex(
                        code, r"::swayValue stloc (V\d+) ldarg.0 ldfld System.Single "
                              r"Cable_Procedural_Simple::swayXMultiplier stloc (V\d+) ldarg.0 ldfld System.Single "
                              r"Cable_Procedural_Simple::swayYMultiplier stloc (V\d+) ldloc \1 "
                              r"call System.Single UnityEngine.Mathf::Sin\(System.Single\) ldloc \2 mul "
                              r"ldloc \1 ldloc \1 add ldc.r4 3\.14159\d+ add call System.Single "
                              r"UnityEngine.Mathf::Cos\(System.Single\) ldc.r4 0\.5 mul ldloc \3 mul")

    def test_beam_uses_half_angle_and_absolute_sine(self):
        code = self.instructions("VLB.VolumetricLightBeam::GetInsideBeamFactorFromObjectSpacePos(",
                                 "Assembly-CSharp-firstpass")
        half = r"ldc.r4 0\.01745329\d* mul ldc.r4 0\.5 mul "
        tangent = r"::spotAngle " + half + r"call System.Single UnityEngine.Mathf::Tan\(System.Single\) "
        self.assertRegex(code, r"::fadeEnd stloc (V\d+) .*?::coneRadiusStart ldarg.0 ldfld System.Single "
                               r"VLB.VolumetricLightBeam" + tangent + r"ldloc \1 mul div")
        self.assertRegex(
            code, r"::fadeEnd stloc (V\d+) ldarg.0 ldfld System.Single VLB.VolumetricLightBeam" + tangent +
                  r"ldloc \1 mul ldarg.0 ldfld System.Single VLB.VolumetricLightBeam::coneRadiusStart sub "
                  r"ldloc \1 call System.Single UnityEngine.Mathf::Atan2\(System.Single,System.Single\) "
                  r"ldc.r4 57\.29578\d* mul stloc (V\d+) ldloc \2 ldloc \2 add " + half +
                  r"call System.Single UnityEngine.Mathf::Sin\(System.Single\) "
                  r"call System.Single System.Math::Abs\(System.Single\) ldloca(?:\.s)? V\d+ "
                  r"ldfld System.Single UnityEngine.Vector2::x call System.Single System.Math::Abs\(System.Single\) "
                  r"sub ldc.r4 0\.1 div ldc.r4 -1 ldc.r4 1 call System.Single UnityEngine.Mathf::Clamp\(")
