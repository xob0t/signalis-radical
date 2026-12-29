# Structural checks on the offline puzzle repairs.

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


def normalized(body):
    code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "")
    return re.sub(r"\b(ldloc|stloc)\.([0-3])\b", r"\1 V\2", code.replace("loc.s ", "loc "))


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class PuzzleArrayRepairs(unittest.TestCase):
    def test_pattern_pond_reads_the_selected_grid_at_the_display_coordinates(self):
        for name, count in (("Update()", 7), ("setLockState(Boolean[,])", 1)):
            body = dump("Assembly-CSharp", "LAB_PatternPond::" + name)
            self.assertNotIn("__Rewind::", body)
            self.assertEqual(body.count("System.Boolean[,]::Get("), count)
            self.assertEqual(body.count("LAB_PatternLock::setButtonState("), count)
            code = normalized(body)
            calls = re.findall(
                r"(ldarg\.1|ldloc V\d+) (ldloc V\d+ ldloc V\d+) "
                r"call System.Boolean System.Boolean\[,\]::Get\(System.Int32,System.Int32\) "
                r"conv.i8 stloc (V\d+) ldloc V\d+ \2 ldloc \3 conv.u1 "
                r"callvirt System.Void LAB_PatternLock::setButtonState\(", code)
            self.assertEqual(len(calls), count)
            if count == 1:
                self.assertEqual(calls[0][0], "ldarg.1")
            else:
                grids = re.findall(r"ldfld System.Boolean\[,\] LAB_PatternPond::(\w+) stloc (V\d+)", code)
                self.assertEqual([field for field, _ in grids],
                                 ["one", "two", "three", "four", "five", "six", "empty"])
                self.assertEqual([call[0] for call in calls], ["ldloc " + local for _, local in grids])

    def test_write_mode_resets_connections_and_returns_through_dispose(self):
        body = dump("Assembly-CSharp", "MED_CardWriter::Update()")
        for invalid in ("__Rewind::", "cpblk", "ldc.i4 1927", "MED_KeyNodeConnection>::_"):
            self.assertNotIn(invalid, body)
        for call in ("::GetEnumerator()", "::MoveNext()", "::get_Current()", "IDisposable::Dispose()",
                     "handler Finally", "endfinally"):
            self.assertEqual(body.count(call), 3, call)
        tail = body.rsplit("::GetEnumerator()", 1)[1]
        self.assertRegex(normalized(tail),
                         r"stloc (V\d+) ldloca(?:\.s)? \1 call System.Boolean [^ ]+::MoveNext\(\) .*?"
                         r"ldloca(?:\.s)? \1 call !0 [^ ]+::get_Current\(\) ldc.i4.0 "
                         r"stfld System.Boolean MED_KeyNodeConnection::connected br(?:\.s)? IL_\w+ "
                         r"leave(?:\.s)? IL_\w+ ldloca(?:\.s)? \1 constrained\.")
        target = re.search(r"leave(?:\.s)? (IL_\w+)", tail).group(1)
        self.assertRegex(body, target + r": (?:nop\s+IL_\w+: )?ret\b")
        self.assertIn("SProgress::SetBool(", body)
        self.assertIn("MED_CardWriter::ejectCard()", body)
        self.assertIn("MED_Card_UI_Start", tail)
