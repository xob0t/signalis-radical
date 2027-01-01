"""Exercise the repaired preference paths with in-memory storage and a CLR JSON codec."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_fmod_export import WORK, _find_cecil, _find_csc


class PrefsRepairs(unittest.TestCase):
    def test_pack_repairs_json_and_prefs(self):
        pack = json.loads((WORK.parent / "recovered/game-pack.json").read_text())
        passes = {a["name"]: a.get("passes", []) for a in pack["assemblies"]}
        self.assertIn("PrefsFixes", passes["UnityEngine.JSONSerializeModule"])
        game = passes["Assembly-CSharp"]
        self.assertLess(game.index("BootFixes"), game.index("PrefsFixes"))
        self.assertLess(game.index("PrefsFixes"), game.index("GameplayAudit"))

    def test_calibration_survives_cold_read(self):
        il = WORK / "recovered/il"
        game = il / "Assembly-CSharp.dll"
        codec = il / "UnityEngine.JSONSerializeModule.dll"
        if not game.is_file() or not codec.is_file():
            self.skipTest("requires port.py build repair")
        csc = _find_csc()
        cecil = _find_cecil() or WORK / "recovered/bin/RecoveredRepairs/Mono.Cecil.dll"
        if not csc or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime and Mono.Cecil")
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            (tmp / "Probe.cs").write_text(PROBE)
            build = [str(csc), "-nologo", "-langversion:5", "-out:Probe.exe",
                     "-r:Mono.Cecil.dll", "-r:System.Runtime.Serialization.dll", "Probe.cs"]
            run = [str(tmp / "Probe.exe"), str(codec), str(game)]
            if os.name != "nt":
                run.insert(0, "mono")
            for cmd in (build, run):
                result = subprocess.run(cmd, cwd=tmp, capture_output=True, text=True, timeout=45)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


PROBE = r"""
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

public class Probe
{
    static string data;
    static int writes;
    public static Probe GetSaveSystemWorker() { return new Probe(); }
    public bool FileExists(string key) { return data != null; }
    public void FileWriteText(string key, string value) { ++writes; data = value; }
    public string FileReadText(string key) { return data; }
    public static string ToJson(object value)
    {
        using (var buffer = new MemoryStream())
        {
            new DataContractJsonSerializer(value.GetType()).WriteObject(buffer, value);
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
    public static object FromJson(string text, Type type)
    {
        if (String.IsNullOrEmpty(text)) return null;
        using (var buffer = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            return new DataContractJsonSerializer(type).ReadObject(buffer);
    }

    // Keep the recovered generic conversion, preference cache, field arrays,
    // scrambler and accessors. Substitute only platform I/O and the JSON codec.
    static Assembly Isolate(string path, params string[] types)
    {
        using (var module = ModuleDefinition.ReadModule(path))
        using (var image = new MemoryStream())
        {
            var json = module.GetType("UnityEngine.JsonUtility");
            if (json != null)
            {
                var generic = json.Methods.Single(m => m.Name == "FromJson" && m.HasGenericParameters);
                var call = generic.Body.Instructions.Single(i => i.Operand is MethodReference &&
                    ((MethodReference)i.Operand).FullName ==
                        "System.Object UnityEngine.JsonUtility::FromJson(System.String,System.Type)");
                call.Operand = module.ImportReference(typeof(Probe).GetMethod("FromJson"));
                foreach (var method in json.Methods.Where(m => m != generic).ToArray())
                    json.Methods.Remove(method);
            }
            else
            {
                var prefs = module.GetType("FileBasedPrefs");
                prefs.Properties.Clear();
                foreach (var m in prefs.Methods.ToArray())
                {
                    if (m.Name == "GetSaveFilePath")
                    {
                        m.Body = new Mono.Cecil.Cil.MethodBody(m);
                        var il = m.Body.GetILProcessor();
                        il.Emit(OpCodes.Ldstr, "memory");
                        il.Emit(OpCodes.Ret);
                    }
                    if (m.Name == "get_SaveSystemWorker") { prefs.Methods.Remove(m); continue; }
                    foreach (var v in m.Body.Variables)
                        if (v.VariableType.FullName == "PlatformManagement.ISaveSystemWorker")
                            v.VariableType = module.ImportReference(typeof(Probe));
                    foreach (var i in m.Body.Instructions)
                    {
                        var call = i.Operand as MethodReference;
                        if (call == null) continue;
                        if (call.DeclaringType.Namespace == "PlatformManagement" ||
                            (call.DeclaringType.FullName == "UnityEngine.JsonUtility" && call.Name == "ToJson"))
                            i.Operand = module.ImportReference(typeof(Probe).GetMethod(call.Name));
                    }
                }
            }
            foreach (var t in module.Types.Where(t => t.Name != "<Module>" && !types.Contains(t.FullName)).ToArray())
                module.Types.Remove(t);
            module.Assembly.CustomAttributes.Clear();
            module.CustomAttributes.Clear();
            module.Write(image);
            return Assembly.Load(image.ToArray());
        }
    }

    static void Main(string[] args)
    {
        var json = Isolate(args[0], "UnityEngine.JsonUtility");
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            new AssemblyName(e.Name).Name == json.GetName().Name ? json : null;
        var prefs = Isolate(args[1], "FileBasedPrefs", "FileBasedPrefsSaveFileModel")
            .GetType("FileBasedPrefs", true);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var cache = prefs.GetField("_latestData", flags);
        Func<string, string, object, object> call = (name, key, value) =>
            prefs.GetMethod(name, flags).Invoke(null, new object[] {key, value});
        call("SetBool", "Calibrated", true);
        call("SetInt", "quality", 2);
        call("SetFloat", "volume", 0.75f);
        call("SetString", "layout", "custom");
        cache.SetValue(null, null);
        int count = writes;
        if (!(bool)call("GetBool", "Calibrated", false) || (int)call("GetInt", "quality", 0) != 2 ||
            (float)call("GetFloat", "volume", 0f) != 0.75f ||
            (string)call("GetString", "layout", "") != "custom" || writes != count)
            throw new Exception("Cold preference load lost settings or wrote to storage");
        foreach (string damaged in new[] { "", "malformed" })
        {
            data = damaged;
            cache.SetValue(null, null);
            if ((bool)call("GetBool", "Calibrated", false) || writes != count || data != damaged)
                throw new Exception("Reading bad preferences must not reset storage");
        }
    }
}
"""
