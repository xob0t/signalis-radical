"""Check the recovered PNG save paths without opening a profile or running game code."""

import re
import unittest

from test_room_repairs import DUMP, RECOVERED, dump


def default_path(body):
    # Keep both sides of all other branches, including missing files and
    # alternate payload formats. Radical's Debug.get_isDebugBuild returns false.
    values = {"ldsfld System.Boolean SProgress::steganography": True,
              "call System.Boolean UnityEngine.Debug::get_isDebugBuild()": False}
    instructions = dict(re.findall(r"^\s*(IL_\w+): (.+)$", body, re.M))
    labels = list(instructions)
    code = list(instructions.values())
    reached = set()
    todo = [0]
    while todo:
        i = todo.pop()
        if i in reached:
            continue
        reached.add(i)
        op = code[i]
        if op in ("ret", "throw"):
            continue
        jump = re.fullmatch(r"(br|brtrue|brfalse)(?:\.s)? (IL_\w+)", op)
        if jump:
            target = labels.index(jump[2])
            if jump[1] == "br":
                todo.append(target)
                continue
            negated = code[i-2:i] == ["ldc.i4.0", "ceq"]
            condition = code[i-3 if negated else i-1]
            if condition in values:
                taken = (values[condition] != negated) == (jump[1] == "brtrue")
                todo.append(target if taken else i+1)
                continue
            todo.append(target)
        elif op.startswith(("b", "leave", "switch")) and not op.startswith("box "):
            raise AssertionError("Unexpected control flow " + op)
        todo.append(i+1)
    return "\n".join(code[i] for i in sorted(reached))


@unittest.skipUnless(DUMP.is_file() and (RECOVERED / "il/Assembly-CSharp.dll").is_file(),
                     "requires port.py build repair")
class SavePaths(unittest.TestCase):
    def test_normal_slot_io_skips_unresolved_text_dispatch(self):
        il = dump("Assembly-CSharp", "SProgress::", "Steganography::", "__Rewind::Note(")

        def method(name):
            return il.split("== " + name + "(", 1)[1].split("== ", 1)[0]

        field = "System.Boolean SProgress::steganography"
        self.assertEqual(il.count("stsfld " + field), 1)
        self.assertNotIn("ldsflda " + field, il)
        self.assertRegex(method("SProgress::.cctor"), r"ldc\.i4\.1\s+IL_\w+: stsfld " + re.escape(field))
        self.assertRegex(method("__Rewind::Note"), r"returns System.Void\s+IL_\w+: ret\s*$")

        save = default_path(method("SProgress::SaveSlotToFile"))
        load = default_path(method("SProgress::LoadSavedDataFile"))
        self.assertLess(save.index("Steganography::Encode("), save.index("Steganography::WriteToDisk("))
        self.assertIn("Steganography::ReadFromDisk(", load)
        self.assertIn("File::WriteAllBytes(", method("Steganography::WriteToDisk"))
        self.assertIn("File::ReadAllBytes(", method("Steganography::ReadFromDisk"))
        for body in (save, load):
            self.assertNotIn("FileWriteText(", body)
            self.assertNotIn("__undefined()", body)
            self.assertNotRegex(body, r"__Rewind::(?!Note\()")
