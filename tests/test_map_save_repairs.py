"""Inspect the offline repair output without running the game or opening a save."""

import os
from pathlib import Path
import re
import subprocess
import unittest


RECOVERED = Path(__file__).resolve().parents[1] / "work/recovered"
DUMP = RECOVERED / "bin/RecoveredRepairs/ILDump.exe"
ASSEMBLY = RECOVERED / "il/Assembly-CSharp.dll"


def dump(method):
    args = [str(DUMP), str(ASSEMBLY), "PersistentMinimapManager::" + method]
    return subprocess.run(args if os.name == "nt" else ["mono", *args],
                          check=True, capture_output=True, text=True).stdout


@unittest.skipUnless(DUMP.is_file() and ASSEMBLY.is_file(), "requires port.py build repair")
class MapSaveRepairs(unittest.TestCase):
    def test_discovered_room_writes_the_accumulated_doors_then_advances(self):
        body = dump("Save()")
        self.assertNotIn("__Rewind::", body)
        self.assertNotIn("conv.i8", body)
        self.assertEqual(body.count("SProgress::SetString("), 2)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace(" nop", "").replace("loc.s ", "loc ")
        room, skip = re.search(
            r"ldloc (V\d+) ldfld System.Boolean PersistentMinimapRoom::discovered "
            r"ldc.i4.0 ceq brtrue (IL_\w+)", code
        ).groups()
        value = re.search(r'ldstr "" stloc (V\d+) ldloca', code).group(1)
        self.assertIn(f"ldloc {room} ldfld AbstractRoom PersistentMinimapRoom::RoomID", code)
        self.assertIn(f"ldloc {value} call System.Void SProgress::SetString(System.String,System.String) "
                      f"br {skip}", code)
        self.assertRegex(code, r'ldstr "MMSet" ldarg.0 ldfld .*?::currentSet .*?SProgress::SetString')
        for token in "XOLU":
            self.assertIn(f'ldloc {value} ldstr "{token}" call System.String System.String::Concat', code)

    def test_door_enumerator_is_disposed_even_if_iteration_throws(self):
        body = dump("Save()")
        self.assertRegex(body, r"handler Finally try \w+\.\.(\w+) handler \1")
        self.assertNotIn("handler Catch", body)
        self.assertEqual(body.count("Enumerator<MinimapDoor>::Dispose()"), 1)
        self.assertRegex(body, r"Enumerator<MinimapDoor>::Dispose\(\)\s+IL_\w+: endfinally")
        target = re.search(r"leave (IL_\w+)", body).group(1)
        self.assertRegex(body, target + r": ldloca(?:\.s)? V\d+\s+IL_\w+: call System.String System.Int32::ToString")

    def test_entered_round_trips_the_boxed_floor_enum(self):
        body = dump("Entered(Room)")
        self.assertNotIn("__Rewind::", body)
        code = re.sub(r"\s+IL_\w+: ", " ", body).replace("loc.s ", "loc ")
        self.assertRegex(code, r"box PersistentMinimapManager/floors stloc (V\d+) ldloc \1 "
                         r"callvirt System.String System.Object::ToString\(\).*?ldloc \1 "
                         r"unbox.any PersistentMinimapManager/floors "
                         r"stfld PersistentMinimapManager/floors PersistentMinimapFloor::FloorID")
