"""Exercise the build check without game data, scenes or a playthrough."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

from test_fmod_export import WORK, _find_cecil, _find_csc


ROOT = Path(__file__).resolve().parents[1]


class GameplayAuditTests(unittest.TestCase):
    def test_audit_brackets_both_script_pass_lists(self):
        pack = json.loads((ROOT / "recovered/game-pack.json").read_text())
        scripts = {a["name"]: a for a in pack["assemblies"]}
        for assembly in ("Assembly-CSharp", "Assembly-CSharp-firstpass"):
            passes = scripts[assembly]["passes"]
            self.assertEqual(passes[0], "GameplayBefore")
            self.assertEqual(passes[-1], "GameplayAudit")

    def test_persistent_event_reaches_iterator_and_lost_callback(self):
        csc = _find_csc()
        cecil = _find_cecil() or WORK / "recovered/bin/RecoveredRepairs/Mono.Cecil.dll"
        if not csc or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime and Mono.Cecil")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            for name in ("rewind/assemblies", "il", "bin/RecoveredRepairs"):
                (tmp / name).mkdir(parents=True)
            shutil.copy2(cecil, tmp / "bin/RecoveredRepairs/Mono.Cecil.dll")
            callbacks = [f"Select{i}" for i in range(272)]
            channels = [f"Channel{i}" for i in range(6)]
            fixture = tmp / "Switch.cs"
            fixture.write_text("""
                using System.Collections;
                class __Rewind { public static void Effect(string error) {} }
                class SteamManager {
                    public static bool Initialized { get {
                        #if ORIGINAL
                        System.Console.WriteLine(1);
                        #endif
                        return false;
                    } }
                }
                class OptionsMenu {
                    public void Setup() { System.Console.WriteLine(SteamManager.Initialized); }
                }
                class LAB_Switch {
                    public void Press() { Start(Delayed()); }
                    void Start(IEnumerator routine) {}
                    IEnumerator Delayed() { yield return null; __Rewind.Effect("__load8(cell)"); }
                    public void Reset() {
                        #if ORIGINAL
                        System.Console.WriteLine(1);
                        #endif
                    }
                }
            """ + "class SwitchBank { public int Selected;\n" +
                "".join(f"public void {name}() {{ Selected = {i}; }}\n"
                        for i, name in enumerate(callbacks)) + "}\n" +
                "".join(f"class {name} : System.IO.MemoryStream {{}}\n" for name in channels))
            for directory in ("rewind/assemblies", "il"):
                for assembly in ("Assembly-CSharp", "Assembly-CSharp-firstpass"):
                    output = tmp / directory / (assembly + ".dll")
                    cmd = [str(csc), "-nologo", "-optimize+", "-target:library", "-out:" + str(output)]
                    if directory != "il":
                        cmd.append("-define:ORIGINAL")
                    subprocess.run([*cmd, str(fixture)], cwd=tmp, check=True, timeout=45)
            events = tmp / "events.tsv"
            events.write_text("Assembly-CSharp\tLAB_Switch\tPress\tVoid\t\n"
                              "Assembly-CSharp\tLAB_Switch\tReset\tVoid\t\n")
            run = subprocess.run([sys.executable, "-I", ROOT / "tools/audit_gameplay.py",
                                  "--recovered", tmp, "--events", events],
                                 env=dict(os.environ, RADICAL_CSC=str(csc)),
                                 capture_output=True, text=True, timeout=60)
            self.assertEqual(run.returncode, 1, run.stdout + run.stderr)
            self.assertIn("[stub] LAB_Switch::Reset", run.stdout, run.stderr)
            self.assertRegex(run.stdout, r"\[unknown-read\] LAB_Switch::Press .*Delayed.*::MoveNext")
            with events.open("a") as out:
                out.write("Assembly-CSharp\tOptionsMenu\tSetup\tVoid\t\n")
            checked = subprocess.run([*run.args, "--check-vita"],
                                     env=dict(os.environ, RADICAL_CSC=str(csc)),
                                     capture_output=True, text=True, timeout=60)
            self.assertEqual(checked.returncode, 1, checked.stdout + checked.stderr)
            self.assertIn("0 reviewed, 3 unreviewed", checked.stdout)
            self.assertIn("Unexpected Vita event inventory", checked.stderr)

            # Keep the Vita inventory valid in both cases, so a finding alone must fail the check.
            rows = [f"Assembly-CSharp-firstpass\t{name}\tClose\tVoid\t\n" for name in channels]
            rows += [f"Assembly-CSharp\tSwitchBank\t{name}\tVoid\t\n" for name in callbacks]
            for expected in (0, 1):
                if expected:
                    rows[-1] = "Assembly-CSharp\tLAB_Switch\tReset\tVoid\t\n"
                events.write_text("".join(rows))
                result = subprocess.run(checked.args, env=dict(os.environ, RADICAL_CSC=str(csc)),
                                        capture_output=True, text=True, timeout=60)
                self.assertEqual(result.returncode, expected, result.stdout + result.stderr)
                self.assertIn("278 serialized script targets, 6 external bases, 272 methods reached", result.stdout)
                self.assertIn(f"0 reviewed, {expected} unreviewed", result.stdout)
                self.assertNotIn("Unexpected Vita event inventory", result.stderr)
                if expected:
                    self.assertIn("[stub] LAB_Switch::Reset", result.stdout)

    def test_uncalled_event_iterator_and_discarded_body(self):
        csc = _find_csc()
        cecil = _find_cecil() or WORK / "recovered/bin/RecoveredRepairs/Mono.Cecil.dll"
        if not csc or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime and Mono.Cecil")
        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            (tmp / "Fixture.cs").write_text(FIXTURE)
            compiler = [str(csc), "-nologo", "-langversion:5", "-r:Mono.Cecil.dll",
                        "-out:Fixture.exe", str(ROOT / "recovered/passes/GameplayAudit.cs"), "Fixture.cs"]
            run = [str(tmp / "Fixture.exe")]
            if os.name != "nt":
                run.insert(0, "mono")
            for command in (compiler, run):
                result = subprocess.run(command, cwd=tmp, capture_output=True, text=True, timeout=45)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


FIXTURE = r"""
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class __Rewind {
    public static void Note(string message) {}
    public static void Effect(string message) {}
    public static T Reference<T>(long value) { return default(T); }
}

class LAB_Test {
    public class Delayed {
        public bool MoveNext() { __Rewind.Effect("__store1(data)"); return true; }
    }
    public void Press() { __Rewind.Effect("__native_123()"); }
    public object Target() { return __Rewind.Reference<object>(42); }
    public void Broken() { throw new NotSupportedException(); }
    public void Missing() { __Rewind.Effect("__load8(data)"); }
    public void Lost() { Console.WriteLine(1); }
    public long LostLong() { return DateTime.UtcNow.Ticks; }
    public DateTime LostStruct() { return DateTime.UtcNow; }
    public void EmptyStart() {}
    public void History() { __Rewind.Note("previously incomplete"); }
}

class Fixture {
    static void Main() {
        var module = ModuleDefinition.ReadModule(typeof(Fixture).Assembly.Location);
        var log = new List<string>();
        var errors = new List<string>();
        GameplayBefore.Run(module, log, errors);
        // The event audit compares different module instances by signature.
        module = ModuleDefinition.ReadModule(typeof(Fixture).Assembly.Location);
        foreach (var lost in module.GetType("LAB_Test").Methods.Where(m => m.Name.StartsWith("Lost"))) {
            lost.Body.Instructions.Clear();
            var il = lost.Body.GetILProcessor();
            if (lost.Name == "LostLong") {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_I8);
            } else if (lost.Name == "LostStruct") {
                var local = new VariableDefinition(lost.ReturnType);
                lost.Body.Variables.Add(local);
                il.Emit(OpCodes.Ldloca, local);
                il.Emit(OpCodes.Initobj, lost.ReturnType);
                il.Emit(OpCodes.Ldloc, local);
            }
            il.Emit(OpCodes.Ret);
        }
        GameplayAudit.Run(module, log, errors);
        foreach (string e in errors) Console.WriteLine(e);
        foreach (string expected in new[] { "Delayed::MoveNext() [unknown-write]", "Press() [unknown-native]",
            "Target() [unknown-reference]", "Broken() [throw-only]", "Missing() [unknown-read]", "Lost() [stub]",
            "LostLong() [stub]", "LostStruct() [stub]" })
            if (!errors.Any(e => e.Contains(expected))) throw new Exception(expected);
        if (errors.Count != 8 || !log.Any(e => e.Contains("History() [note]")))
            throw new Exception("unexpected severity or count");
    }
}
"""
