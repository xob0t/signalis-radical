"""Check the recovered timer displays and the cheat mixer conversion."""

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class TimerRepairs(unittest.TestCase):
    def code(self, method):
        body = dump("Assembly-CSharp", method)
        self.assertIn("== " + method, body)
        self.assertNotIn("__Rewind::", body)
        self.assertNotIn("BitConverter::", body)
        return re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")

    def test_split_clocks_reuse_hours_and_minutes_for_display(self):
        for owner, fmt in (("Splits", "{0}:{1:00}:{2:00}.{3:00}"),
                           ("Cutscene_Typo_Timer", "{0:00}:{1:00}:{2:00}:{3:00}")):
            with self.subTest(owner=owner):
                code = self.code(owner + "::neatTime(Single)")
                self.assertRegex(
                    code, r"ldarg.0 ldc.r4 3600 div call System.Single UnityEngine.Mathf::Floor\(System.Single\) "
                          r"stloc (V\d+) ldloc \1 ldc.r4 3600 mul stloc.0 "
                          r"ldarg.0 ldloc.0 sub ldc.r4 60 div call System.Single UnityEngine.Mathf::Floor\(System.Single\) "
                          r"stloc (V\d+) ldarg.0 ldloc \2 ldc.r4 60 mul ldloc.0 add sub "
                          r"call System.Int32 UnityEngine.Mathf::RoundToInt\(System.Single\) stloc.1 "
                          r"ldarg.0 ldc.r4 1 rem ldc.r4 100 mul call System.Int32 UnityEngine.Mathf::FloorToInt\(System.Single\) "
                          r"stloc.2 .*?ldloc \1 stloc (V\d+) ldloc.3 ldc.i4.0 ldloc \3 box System.Single stelem.(?:ref|any System.Object) "
                          r"ldloc \2 stloc (V\d+) ldloc.3 ldc.i4.1 ldloc \4 box System.Single stelem.(?:ref|any System.Object)")
                self.assertIn('ldstr "' + fmt + '" ldloc.3 call System.String System.String::Format(', code)
                self.assertEqual(code.count("box System.Single"), 4)

    def test_report_uses_total_minutes(self):
        code = self.code("MakeReport::neatTime(Single)")
        self.assertRegex(
            code, r"ldarg.1 ldc.r4 60 div call System.Single UnityEngine.Mathf::Floor\(System.Single\) "
                  r"stloc (V\d+) ldarg.1 ldloc \1 ldc.r4 60 mul sub "
                  r"call System.Int32 UnityEngine.Mathf::RoundToInt\(System.Single\) stloc.0 "
                  r"ldloc \1 stloc.1 ldloc.1 box System.Single stloc.2 ldloc.0 conv.r4 stloc.3 "
                  r'ldstr "\{0\}:\{1:00\}" ldloc.2 ldloc.3 box System.Single call System.String System.String::Format\(')

    def test_settings_countdown_rounds_snapshot_before_yield(self):
        timer = "OptionsMenu/<KeepSettingsTimer>d__174"
        code = self.code(timer + "::MoveNext()")
        self.assertIn("Time::get_unscaledDeltaTime() sub", code)
        self.assertRegex(
            code, r"ldfld System.Single " + timer + r"::<t>5__3 stloc (V\d+) ldloc V\d+ "
                  r"ldfld TMPro.TextMeshPro OptionsMenu::bailoutTimer stloc (V\d+) ldloc \1 "
                  r"call System.Single UnityEngine.Mathf::Round\(System.Single\) stloc.1 ldloc.1 stloc (V\d+) "
                  r'ldloc \2 ldstr "{0:00}" ldloc \3 box System.Single call System.String System.String::Format'
                  r"\(System.String,System.Object\) callvirt System.Void TMPro.TMP_Text::set_text\(System.String\) "
                  r"ldarg.0 ldnull stfld System.Object " + timer + r"::<>2__current")
        for token in ("Input::GetKeyDown(", "OptionsMenu::bailout", "OptionsMenu::accept",
                      "OptionsMenu::Load()", "OptionsMenu::SaveChanges()"):
            self.assertIn(token, code)

    def test_cheats_preserves_silence_and_converts_nonzero_volume(self):
        code = self.code("Cheats::LinearToDecibel(Single)")
        self.assertRegex(code, r"ldarg.1 ldc.r4 0 ceq ldc.i4.0 ceq brtrue IL_\w+ ldc.r4 -144 ret "
                               r"ldarg.1 call System.Single UnityEngine.Mathf::Log10\(System.Single\) ldc.r4 20 mul ret")
