"""Inspect the repaired managed methods without launching the game."""

import os
from pathlib import Path
import re
import subprocess
import unittest


RECOVERED = Path(__file__).resolve().parents[1] / "work/recovered"
DUMP = RECOVERED / "bin/RecoveredRepairs/ILDump.exe"
DLL = RECOVERED / "il/Assembly-CSharp.dll"


@unittest.skipUnless(DUMP.is_file() and DLL.is_file(), "requires port.py build repair")
class BookRepairs(unittest.TestCase):
    def read(self, method):
        cmd = [str(DUMP), str(DLL), method + "()"]
        body = subprocess.check_output(cmd if os.name == "nt" else ["mono", *cmd], text=True)
        self.assertIn("== " + method + "()", body)
        for bad in ("__Rewind::", "__frame()", "cpblk", "localloc", "ldobj System.Byte"):
            self.assertNotIn(bad, body)
        self.ops = dict(re.findall(r"^\s*(IL_\w+): (.+)$", body, re.MULTILINE))
        return body

    def path(self, start, *branches):
        """Follow explicit taken/fall-through choices, stopping at the next decision or loop."""
        labels = list(self.ops)
        i = next(i for i, op in enumerate(self.ops.values()) if start in op)
        choices = iter(branches)
        seen = set()
        steps = []
        while i not in seen:
            seen.add(i)
            op = self.ops[labels[i]]
            steps.append(op)
            if op == "ret":
                break
            if op.startswith(("brtrue ", "brfalse ")):
                take = next(choices, None)
                if take is None:
                    break
            else:
                take = op.startswith(("br ", "leave "))
            i = labels.index(op.split()[-1]) if take else i + 1
        self.assertIsNone(next(choices, None))
        return " ".join(steps)

    def check_fade(self, path, target, tint=False):
        if tint:
            get = "BlendModes.BlendModeEffect::get_TintColor()"
            to = "call UnityEngine.Color UnityEngine.Color::get_" + target + "()"
            owner = "FadeUILayer"
            setter = "BlendModes.BlendModeEffect::set_TintColor"
        else:
            get = "UnityEngine.UI.Graphic::get_color()"
            to = "ldarg.0 ldfld UnityEngine.Color BookManager::" + target
            owner = "BookManager"
            setter = "UnityEngine.UI.Graphic::set_color"
        self.assertIn(
            f"dup callvirt UnityEngine.Color {get} {to} "
            "call System.Single UnityEngine.Time::get_unscaledDeltaTime() "
            f"ldarg.0 ldfld System.Single {owner}::fadeSpeed mul "
            "call UnityEngine.Color UnityEngine.Color::Lerp(UnityEngine.Color,UnityEngine.Color,System.Single) "
            f"callvirt System.Void {setter}(UnityEngine.Color)", path)
        self.assertEqual(path.count("::Lerp("), 1)

    def test_wrap_chooses_one_side_and_rejoins_backdrop_update(self):
        body = self.read("BookManager::Update")
        self.check_fade(self.path("ldfld System.Boolean BookManager::selected", False), "unselectedColor")
        self.assertIn("BookScreen::OpenBookMemory(Book)", body)
        self.assertIn("UnityEngine.Mathf::MoveTowards(", body)
        self.assertIn("handler Finally", body)
        self.assertNotIn("handler Catch", body)
        self.assertIn("System.IDisposable::Dispose()", body)
        self.assertIn("BookSlot::backdrop ldarg.0 ldfld UnityEngine.Color BookManager::darkColor "
                      "callvirt System.Void UnityEngine.UI.Graphic::set_color",
                      self.path("ldelem.any BookSlot"))
        for nonzero, side in ((False, "Bottom"), (True, "Top")):
            # Start on the loop's exit edge, then choose the wrap direction.
            end = self.path("BookManager::darkColor", True, nonzero, True)
            self.assertIn("BookManager::selection ldc.i4.0 ceq ldc.i4.0 ceq brtrue", end)
            self.assertEqual(end.count("DarkSlots"), 1)
            self.assertIn("BookManager::" + side + "DarkSlots", end)
            self.assertIn("BookManager::SetBackdrops()", end)
            item = self.path("BookManager::darkColor", True, nonzero, False)
            self.assertRegex(item, r"::GetEnumerator\(\) stloc (V\d+) (?:nop )*ldloca(?:\.s)? \1 call .*::MoveNext\(\)")
            self.assertIn("BookSlot::backdrop ldarg.0 ldfld UnityEngine.Color BookManager::unselectedColor "
                          "callvirt System.Void UnityEngine.UI.Graphic::set_color", item)

    def test_all_four_backdrop_paths_use_the_current_rgba(self):
        body = self.read("BookManager::SetBackdrops")
        self.assertEqual(body.count("handler Finally"), 2)
        for mismatch, target in ((False, "selectedColor"), (True, "unselectedColor")):
            path = self.path("BookManager::selection", mismatch)
            self.assertIn("BookManager::selection ceq ldc.i4.0 ceq brtrue", path)
            self.check_fade(path, target)
            self.assertIn("ldc.i4.1 add", path)
        top = self.path("::get_Count()", True, True)
        self.assertIn("BookManager::TopDarkSlots", top)
        self.check_fade(top, "darkColor")
        bottom = self.path("::get_Count()", True, False, True)
        self.assertIn("BookManager::BottomDarkSlots", bottom)
        self.check_fade(bottom, "darkColor")

    def test_ui_fades_keep_interaction_pause_and_alpha_gates(self):
        self.read("FadeUILayer::Update")
        current = "Interactor::currentInter"
        self.check_fade(self.path(current, False), "clear", tint=True)
        resume = self.path(current, True, False, False, True)
        self.assertIn("UnityEngine.Behaviour::set_enabled", resume)
        self.assertRegex(resume, r"Color::a ldc.r4 0[.,]99 clt brtrue")
        self.check_fade(resume, "white", tint=True)
        snap = self.path(current, True, False, True, False)
        self.assertIn("Color::get_white()", snap)
        self.assertIn("ldc.i4.0 stfld System.Boolean FadeUILayer::paused", snap)
        self.assertNotIn("::Lerp(", snap)
        self.assertIn("Color::get_white()", self.path(current, True, True))
        # Start at the first inventory-state check after the camera setup.
        paused = self.path("ldc.i4.3", True, False)
        self.assertIn("ldc.i4.1 stfld System.Boolean FadeUILayer::paused", paused)
        self.assertRegex(paused, r"ldc.r4 0[.,]1 .*Color::a clt")
        self.assertIn("Color::get_clear()", paused)
        self.assertIn("Renderer::set_enabled", self.path("ldc.i4.3", True, True))
