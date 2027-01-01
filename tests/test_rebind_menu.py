"""Controls remapping in the Vita Binds popup."""

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

from test_fmod_export import UNITY_STUBS_CS, _find_csc
from test_room_repairs import DUMP, RECOVERED, ROOT, WORK, dump


class RebindMenu(unittest.TestCase):
    def menu_methods(self, *names):
        if not DUMP.is_file() or not (RECOVERED / "il/Assembly-CSharp.dll").is_file():
            self.skipTest("requires port.py build repair")
        methods = dump("Assembly-CSharp", *names).split("== ")
        for name in names:
            matches = [m for m in methods if m.startswith(name)]
            self.assertEqual(len(matches), 1, name)
            yield matches[0]

    def test_recovered_menu_hooks(self):
        row, listen, enable, update = self.menu_methods(
            "RebindMenu::CreateUIRow(", "RebindMenu/<StartListeningDelayed>d__60::MoveNext(",
            "OptionsHintBox::OnEnable(", "OptionsHintBox::Update(")
        fix = row.index("VitaControls::RestoreRebindRowScale(UnityEngine.Transform)")
        self.assertLess(row.index("VitaControls::RebindActionKey("), row.index("Localizer::Get("))
        self.assertRegex(row, r'(?s)ldstr "PlaceholderText".*?op_Equality.*?brfalse .*?RebindHelpKey\('
                              r'.*?ldstr "en".*?Localizer::Get\(System.String,System.String\).*?TMP_Text::set_text')
        self.assertLess(row.index("Transform::SetParent("), fix)
        self.assertLess(fix, row.index("Transform::set_localPosition("))
        prompt = listen.index("VitaControls::FormatRebindPrompt(System.String)")
        self.assertLess(listen.index("Rebind AssignPrompt"), prompt)
        self.assertIn("TMP_Text::set_text(System.String)", listen[prompt:])
        for box in (enable, update):
            self.assertRegex(box, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?OptionsHintBox::text\s+"
                                  r"IL_\w+: brtrue .*?IL_\w+: ret\s+IL_")

    def test_repaired_defaults_replaces_serialized_back_action(self):
        init, footer, redraw, label = self.menu_methods(
            "RebindMenu::InitializeUI(", "RebindMenu::__VitaSetupFooter(",
            "RebindMenu::RedrawUI(", "LocalizedTextMesh::OnEnable(")
        self.assertLess(init.index("RebindMenu::__VitaSetupFooter()"), init.index("RebindMenu::BottomButtons"))
        # RemoveAllListeners alone would retain the persistent CloseOptions action.
        self.assertRegex(footer, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?VitaControls::RebindDefaults\("
                                 r".*?brfalse .*?RebindMenu::BottomButtons.*?::Clear\(\)"
                                 r".*?newobj System.Void UnityEngine.Events.UnityEvent::.ctor\(\)"
                                 r".*?stfld UnityEngine.Events.UnityEvent MenuButton::OnClicked"
                                 r".*?ldftn System.Void RebindMenu::setDefaults\(\).*?UnityEvent::AddListener\("
                                 r".*?RebindMenu::BottomButtons.*?List`1<Interaction>::Add\(")
        self.assertRegex(redraw, r'(?s)Controller::get_name\(\).*?VitaRuntime::IsVita\(\).*?brfalse '
                                 r'.*?ldstr "PS Vita".*?TMP_Text::set_text\(')
        self.assertRegex(label, r'(?s)VitaRuntime::IsVita\(\).*?brfalse .*?ldstr "Restore DEfaults"'
                                r'.*?op_Equality\(.*?brfalse .*?ldstr "Options Defaults"')

    def test_cancel_returns_to_controls_without_changing_tabs(self):
        tabs, nav = self.menu_methods("TabbedNavigation::Update(", "MenuNavigation::Update(")
        self.assertRegex(tabs, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?VitaControls::RebindOwnsTabs\("
                               r".*?brfalse .*?CharacterAction::Cancel.*?::WasPressed.*?brfalse "
                               r".*?VitaControls::BackFromRebind\(\).*?ret.*?CharacterAction::tabLeft")
        self.assertRegex(nav, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?VitaControls::BlockRebindNavigation\(\)"
                              r".*?brfalse .*?ret.*?MenuNavigation::currentInt")
        pause, = self.menu_methods("PauseMenu::Update(")
        self.assertRegex(pause, r"(?s)CharacterAction::Pause.*?::WasReleased.*?VitaControls::FilterRebindPause\("
                                r"System.Boolean\).*?PauseMenu::togglePause\(")

    def test_full_axis_picker_disallows_single_buttons_on_vita(self):
        enable, = self.menu_methods("RebindMenu::OnEnable(")
        self.assertRegex(enable, r"(?s)VitaRuntime::IsVita\(\).*?brfalse .*?ldc.i4.0\s+"
                                 r"IL_\w+: callvirt System.Void Rewired.InputMapper/Options::"
                                 r"set_allowButtonsOnFullAxisAssignment\(System.Boolean\)")

    def test_collapsed_template_and_polling_prompt(self):
        self.run_probe("vita", "win")

    def test_saved_movement_bindings(self):
        self.run_probe("movement")

    def run_probe(self, *targets):
        csc = _find_csc()
        if not csc or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires a C# compiler and runtime")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            (tmp / "UnityStubs.cs").write_text(UNITY_STUBS_CS, encoding="utf-8")
            (tmp / "Probe.cs").write_text(PROBE, encoding="utf-8")
            compat = ROOT / "recovered/compat"
            subprocess.run([str(csc), "-nologo", "-langversion:5", "-warnaserror+", "-out:Probe.exe",
                            "UnityStubs.cs", str(compat / "VitaRuntime.cs"), str(compat / "VitaControls.cs"),
                            "Probe.cs"], cwd=tmp, check=True, timeout=45)
            command = [str(tmp / "Probe.exe")]
            if os.name != "nt":
                command.insert(0, "mono")
            for target in targets:
                subprocess.run([*command, target], cwd=tmp, check=True, timeout=15)


PROBE = r"""
using System;
using System.IO;
using System.Linq;
using UnityEngine;
using Signalis;
namespace Radical {
    public static class Runtime {
        public static string Target() { return Environment.GetCommandLineArgs()[1] == "win" ? "win" : "vita"; }
    }
}
class Probe {
    static void CheckMovement(string[] saved, string[] expected, int category = 0) {
        const string path = "bindings.xml";
        VitaControls.SetControlsPathOverrideForTest(Path.GetFullPath(path));
        string xml = "<VitaControls version=\"1\">\n<Map categoryId=\"" + category + "\" layoutId=\"0\">\n";
        foreach (string row in saved) {
            xml += string.Format("<Bind action=\"{0}\" pole=\"{1}\" elem=\"{2}\" type=\"{3}\" range=\"{4}\" invert=\"{5}\" />\n",
                                 row.Split(':'));
        }
        xml += "</Map>\n</VitaControls>\n";
        File.WriteAllText(path, xml);
        int[] action, pole, element, type, range, invert;
        if (!VitaControls.TryLoadVitaMapBindings(category, 0, out action, out pole, out element, out type, out range, out invert))
            throw new Exception("failed to load controls");
        var actual = Enumerable.Range(0, action.Length).Select(i => string.Join(":",
            action[i], pole[i], element[i], type[i], range[i], invert[i])).OrderBy(s => s);
        if (!actual.SequenceEqual(expected.OrderBy(s => s)))
            throw new Exception("unexpected bindings " + string.Join(", ", actual));
        if (File.ReadAllText(path) != xml) throw new Exception("loading rewrote saved controls");
    }
    static void TestMovement() {
        // Repeated positive Circle input replaced the entire horizontal stick axis.
        const string circle = "0:0:7:1:1:0";
        var others = new[] { "1:0:1:0:0:0", "11:0:0:0:0:0", "12:0:1:0:0:0", "2:0:6:1:0:0",
                             "7:0:7:1:0:0", "3:0:6:1:0:0", "4:0:7:1:0:0", "27:0:2:0:0:0", "28:0:3:0:0:0" };
        var repaired = others.Concat(new[] { "0:0:0:0:0:0" }).ToArray();
        CheckMovement(new[] { circle }.Concat(others).Concat(new[] { circle }).ToArray(), repaired);
        CheckMovement(repaired, repaired);
        var extended = repaired.Concat(new[] { circle }).ToArray();
        CheckMovement(extended, extended);
        var inverted = others.Concat(new[] { "0:0:2:0:0:1" }).ToArray();
        CheckMovement(inverted, inverted);
        var split = others.Concat(new[] { circle, "0:1:6:1:2:0" }).ToArray();
        CheckMovement(split, split);
        var single = new[] { circle };
        CheckMovement(single, single);
        var duplicate = new[] { circle, circle };
        CheckMovement(duplicate, duplicate, 1);
        // The same mapping fault can affect vertical movement and both Peek axes.
        var broken = new[] { "1:1:6:1:2:0", "27:0:7:1:1:0", "28:1:6:1:2:0" };
        CheckMovement(broken.Concat(others.Skip(1).Take(6)).Concat(broken).ToArray(), others);
    }
    static Transform Child(Transform parent, string name) {
        var go = new GameObject(name);
        go.transform.name = name;
        go.transform.gameObject = go;
        go.transform.SetParent(parent, false);
        return go.transform;
    }
    static void Main(string[] args) {
        if (args[0] == "movement") { TestMovement(); return; }
        bool vita = args[0] == "vita";
        var options = Child(null, "MenuOptions");
        var controls = Child(options, "Controls");
        var root = Child(options, "Binds");
        var group = Child(root, "FieldGroup");
        group.localScale = new Vector3(1f, 0f, 1f);
        var row = Child(group, "Button(Clone)");
        row.localScale = group.localScale;
        VitaControls.RestoreRebindRowScale(row);
        group.localScale = new Vector3(1f, 1f, 1f);
        if (row.localScale.y != (vita ? 1f : 0f)) throw new Exception("row height");
        var overlay = Child(root, "PollingOverlay");
        var backing = Child(overlay, "PollingOverlay (1)");
        var label = new RectTransform { name = "Label", gameObject = new GameObject("Label") };
        label.SetParent(overlay, false);
        var menu = new Component { transform = root };
        if (VitaControls.RebindDefaults(menu) != null) throw new Exception("missing defaults");
        var defaults = Child(root, "Defaults");
        if (VitaControls.RebindDefaults(menu) != defaults.gameObject) throw new Exception("defaults");
        VitaControls.OnRebindMenuOpened(menu);
        var prompt = VitaControls.FormatRebindPrompt("localized");
        if (VitaControls.RebindActionKey("Ready Weapon") != (vita ? "Help Ready" : "Ready Weapon") ||
            VitaControls.RebindActionKey("Fire Weapon") != (vita ? "Help Fire" : "Fire Weapon") ||
            VitaControls.RebindActionKey("Reload") != "Reload") throw new Exception("weapon localization");
        if (VitaControls.RebindHelpKey("Tune Radio") != "Help Tune" ||
            VitaControls.RebindHelpKey("Move Horizontal") != null) throw new Exception("action fallback");
        if (vita) {
            VitaControls.OpenVitaRebindMenu(options);
            var tabs = new Component { transform = options };
            if (controls.gameObject.activeSelf || !VitaControls.RebindOwnsTabs(tabs) ||
                VitaControls.RebindOwnsTabs(menu)) throw new Exception("wrong tab owner");
            VitaRuntime.SetRebindListening(true);
            VitaControls.BackFromRebind();
            if (!root.gameObject.activeSelf) throw new Exception("back while assigning");
            Input.StubPressedKey = 357;
            if (!VitaControls.IsVitaRebindCancelInput(2, 0, "Square"))
                throw new Exception("simultaneous START must win");
            VitaRuntime.SetRebindListening(false);
            Time.frameCount++;
            VitaControls.BackFromRebind();
            if (!root.gameObject.activeSelf) throw new Exception("START still held");
            Input.StubPressedKey = 0;
            if (VitaControls.FilterRebindPause(true)) throw new Exception("START release unpaused gameplay");
            VitaRuntime.SetRebindListening(true);
            VitaRuntime.SetRebindListening(false);
            VitaControls.BackFromRebind();
            if (!root.gameObject.activeSelf) throw new Exception("reused mapper input");
            Time.frameCount++;
            VitaControls.BackFromRebind();
            if (root.gameObject.activeSelf) throw new Exception("Cancel did not hide Binds");
            VitaControls.OnRebindMenuClosed(menu);
            if (!controls.gameObject.activeSelf || VitaControls.RebindOwnsTabs(tabs) ||
                !VitaControls.BlockRebindNavigation()) throw new Exception("back to Controls");
            Time.frameCount++;
            if (VitaControls.BlockRebindNavigation() || !VitaControls.FilterRebindPause(true) ||
                VitaControls.FilterRebindPause(false)) throw new Exception("navigation still blocked");
            if (label.localPosition.y >= -10 || label.localPosition.y <= -14 || label.sizeDelta.x < 24)
                throw new Exception("prompt outside gap between bottom row and Defaults");
            if (!prompt.Contains("START") || !prompt.Contains("#FFFFFF") || backing.gameObject.activeSelf)
                throw new Exception("polling prompt");
        } else if (label.localPosition.y != 0 || !backing.gameObject.activeSelf || prompt != "localized")
            throw new Exception("changed PC menu");
    }
}
"""
