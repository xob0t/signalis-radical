"""Regression checks for FinalIK IKSolverLookAt offline repairs (LOV_Reeducation / Aula)."""

import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
import locate  # noqa: E402
from test_fmod_export import WORK, _find_cecil, _find_csc  # noqa: E402

RECOVERED = WORK / "recovered"
DUMP = RECOVERED / "bin/RecoveredRepairs/ILDump.exe"
FIRSTPASS = RECOVERED / "il/Assembly-CSharp-firstpass.dll"


class LookAtRepairContractTests(unittest.TestCase):
    def test_bootfixes_contains_lookat_repairs(self):
        src = (ROOT / "recovered/passes/BootFixes.cs").read_text(encoding="utf-8")
        for needle in (
            'module.GetType("RootMotion.FinalIK.IKSolverLookAt")',
            'm.Name == "OnInitiate"',
            '"__load8(__undefined())"',
            '"__load4((__undefined() + 8L))"',
            'fr.Name == "IKPosition"',
            'could not patch IKSolverLookAt::OnInitiate',
            'm.Name == "GetForwards"',
            '"__native_0x180256030"',
            'could not patch IKSolverLookAt::GetForwards',
        ):
            self.assertIn(needle, src)

    def test_synthetic_lookat_repair_compiles_and_executes_cleanly(self):
        csc = _find_csc()
        cecil = _find_cecil() or RECOVERED / "bin/RecoveredRepairs/Mono.Cecil.dll"
        if not csc or not cecil.is_file() or (os.name != "nt" and not shutil.which("mono")):
            self.skipTest("requires C# 5 compiler, runtime and Mono.Cecil")
        radical = locate.radical(needs=("pipeline",), exe=False)
        engine_dir = radical / "tools/recovered/engine"
        repairs_dir = radical / "tools/recovered/repairs"
        if not engine_dir.is_dir() or not repairs_dir.is_dir():
            self.skipTest("requires Radical repair engine sources")

        WORK.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=WORK) as folder:
            tmp = Path(folder)
            shutil.copy2(cecil, tmp / "Mono.Cecil.dll")
            # Build a tiny harness that synthesizes the exact Rewind-damaged IL shape of
            # IKSolverLookAt::OnInitiate and IKSolverLookAt::GetForwards, runs BootFixes.Run
            # on it, verifies zero errors & zero __Rewind calls, and executes both repaired methods!
            harness = tmp / "VerifyLookAt.cs"
            harness.write_text("""
                using System;
                using System.Collections.Generic;
                using System.IO;
                using System.Linq;
                using System.Reflection;
                using Mono.Cecil;
                using Mono.Cecil.Cil;

                static class VerifyLookAt
                {
                    static int Main(string[] args)
                    {
                        string tmpDir = args[0];
                        string rawDll = Path.Combine(tmpDir, "Assembly-CSharp-firstpass.dll");
                        string fixedDll = Path.Combine(tmpDir, "Assembly-CSharp-firstpass.fixed.dll");
                        string coreDll = Path.Combine(tmpDir, "UnityEngine.CoreModule.dll");

                        // 1. Load the compiled stub UnityEngine.CoreModule & synthetic Assembly-CSharp-firstpass.
                        var resolver = new DefaultAssemblyResolver();
                        resolver.AddSearchDirectory(tmpDir);
                        var asm = AssemblyDefinition.ReadAssembly(rawDll, new ReaderParameters { AssemblyResolver = resolver });
                        var mod = asm.MainModule;

                        // Inject exact Rewind-damaged IL into IKSolverLookAt::OnInitiate and GetForwards.
                        TypeDefinition td = mod.GetType("RootMotion.FinalIK.IKSolverLookAt");
                        TypeDefinition rewindTd = mod.GetType("__Rewind");
                        MethodDefinition mNote = rewindTd.Methods.First(m => m.Name == "Note");
                        MethodDefinition mEffect = rewindTd.Methods.First(m => m.Name == "Effect");
                        MethodDefinition mOpaque = rewindTd.Methods.First(m => m.Name == "Opaque");
                        var mOpaqueI64 = new GenericInstanceMethod(mOpaque);
                        mOpaqueI64.GenericArguments.Add(mod.TypeSystem.Int64);
                        var mOpaqueI32 = new GenericInstanceMethod(mOpaque);
                        mOpaqueI32.GenericArguments.Add(mod.TypeSystem.Int32);

                        AssemblyNameReference coreRef = mod.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule");
                        var coreAsm = AssemblyDefinition.ReadAssembly(coreDll);
                        TypeDefinition trDef = coreAsm.MainModule.GetType("UnityEngine.Transform");
                        TypeDefinition v3Def = coreAsm.MainModule.GetType("UnityEngine.Vector3");
                        MethodReference mGetPos = mod.ImportReference(trDef.Methods.First(m => m.Name == "get_position"));
                        MethodReference mGetFwd = mod.ImportReference(trDef.Methods.First(m => m.Name == "get_forward"));
                        MethodReference mV3Ctor = mod.ImportReference(v3Def.Methods.First(m => m.IsConstructor && m.Parameters.Count == 3));
                        FieldReference fV3X = mod.ImportReference(v3Def.Fields.First(f => f.Name == "x"));
                        FieldReference fV3Y = mod.ImportReference(v3Def.Fields.First(f => f.Name == "y"));
                        FieldReference fV3Z = mod.ImportReference(v3Def.Fields.First(f => f.Name == "z"));

                        TypeDefinition solverBase = mod.GetType("RootMotion.FinalIK.IKSolver");
                        FieldReference fRoot = solverBase.Fields.First(f => f.Name == "root");
                        FieldReference fIkPos = solverBase.Fields.First(f => f.Name == "IKPosition");
                        FieldReference fBoneTr = td.Fields.First(f => f.Name == "boneTr");
                        FieldReference fClampSmooth = td.Fields.First(f => f.Name == "clampSmoothing");

                        // 1a. Damage OnInitiate(): pop get_position(), call __load8(__undefined()) and __load4((__undefined() + 8L)).
                        MethodDefinition mInit = td.Methods.First(m => m.Name == "OnInitiate");
                        mInit.Body = new Mono.Cecil.Cil.MethodBody(mInit) { InitLocals = true };
                        var v0 = new VariableDefinition(mod.ImportReference(trDef));
                        var v1 = new VariableDefinition(mod.ImportReference(trDef));
                        var v8 = new VariableDefinition(mod.TypeSystem.Int64);
                        var v9 = new VariableDefinition(mod.TypeSystem.Int32);
                        var v10 = new VariableDefinition(mod.ImportReference(v3Def));
                        mInit.Body.Variables.Add(v0);
                        mInit.Body.Variables.Add(v1);
                        mInit.Body.Variables.Add(v8);
                        mInit.Body.Variables.Add(v9);
                        mInit.Body.Variables.Add(v10);
                        var il = mInit.Body.GetILProcessor();
                        il.Emit(OpCodes.Ldstr, "3 part(s) of this method were not recovered");
                        il.Emit(OpCodes.Call, mNote);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fBoneTr);
                        il.Emit(OpCodes.Stloc, v1);
                        il.Emit(OpCodes.Ldloc, v1);
                        il.Emit(OpCodes.Callvirt, mGetPos);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldstr, "__load8(__undefined())");
                        il.Emit(OpCodes.Call, mOpaqueI64);
                        il.Emit(OpCodes.Stloc, v8);
                        il.Emit(OpCodes.Ldstr, "__load4((__undefined() + 8L))");
                        il.Emit(OpCodes.Call, mOpaqueI32);
                        il.Emit(OpCodes.Stloc, v9);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fRoot);
                        il.Emit(OpCodes.Callvirt, mGetFwd);
                        il.Emit(OpCodes.Stloc, v10);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldloca, v10);
                        il.Emit(OpCodes.Ldfld, fV3X);
                        il.Emit(OpCodes.Ldloca, v10);
                        il.Emit(OpCodes.Ldfld, fV3Y);
                        il.Emit(OpCodes.Ldloca, v10);
                        il.Emit(OpCodes.Ldfld, fV3Z);
                        il.Emit(OpCodes.Newobj, mV3Ctor);
                        il.Emit(OpCodes.Stfld, fIkPos);
                        il.Emit(OpCodes.Ret);

                        // 1b. Damage GetForwards(): clampSmoothing loop calls __native_0x180256030 via __Rewind::Effect.
                        MethodDefinition mFwd = td.Methods.First(m => m.Name == "GetForwards");
                        mFwd.Body = new Mono.Cecil.Cil.MethodBody(mFwd) { InitLocals = true };
                        var fVars = new VariableDefinition[10];
                        for (int k = 0; k < 10; k++)
                            fVars[k] = new VariableDefinition((k == 2 || k == 9) ? mod.TypeSystem.Single : (k == 4 ? mod.TypeSystem.UInt64 : mod.TypeSystem.Int32));
                        foreach (var v in fVars) mFwd.Body.Variables.Add(v);
                        var vCnt = new VariableDefinition(mod.TypeSystem.Int32);
                        var vDec = new VariableDefinition(mod.TypeSystem.UInt64);
                        mFwd.Body.Variables.Add(vCnt);
                        mFwd.Body.Variables.Add(vDec);
                        var ilF = mFwd.Body.GetILProcessor();
                        Instruction lblSkip = ilF.Create(OpCodes.Nop);
                        Instruction lblDone = ilF.Create(OpCodes.Nop);
                        Instruction lblLoop = ilF.Create(OpCodes.Nop);
                        Instruction lblBack = ilF.Create(OpCodes.Nop);
                        ilF.Emit(OpCodes.Ldstr, "1 part(s) of this method were not recovered");
                        ilF.Emit(OpCodes.Call, mNote);
                        ilF.Emit(OpCodes.Ldarg_S, mFwd.Parameters[4]); // clamp -> V_2 as sinF input
                        ilF.Emit(OpCodes.Stloc_2);
                        ilF.Emit(OpCodes.Ldc_R4, 0f);
                        ilF.Emit(OpCodes.Stloc, fVars[9]);
                        ilF.Emit(OpCodes.Ldarg_0);
                        ilF.Emit(OpCodes.Ldfld, fClampSmooth);
                        ilF.Emit(OpCodes.Stloc, vCnt);
                        ilF.Emit(OpCodes.Ldloc, vCnt);
                        ilF.Emit(OpCodes.Ldc_I4_0);
                        ilF.Emit(OpCodes.Cgt);
                        ilF.Emit(OpCodes.Ldc_I4_0);
                        ilF.Emit(OpCodes.Ceq);
                        ilF.Emit(OpCodes.Brtrue, lblSkip);
                        ilF.Emit(OpCodes.Nop);
                        ilF.Emit(OpCodes.Ldloc, vCnt);
                        ilF.Emit(OpCodes.Conv_U8);
                        ilF.Emit(OpCodes.Stloc, fVars[4]);
                        ilF.Append(lblLoop);
                        ilF.Emit(OpCodes.Ldstr, "__native_0x180256030(conv.u8(m22))");
                        ilF.Emit(OpCodes.Call, mEffect);
                        ilF.Emit(OpCodes.Ldloc, fVars[4]);
                        ilF.Emit(OpCodes.Ldc_I8, -1L);
                        ilF.Emit(OpCodes.Add);
                        ilF.Emit(OpCodes.Stloc, vDec);
                        ilF.Emit(OpCodes.Ldloc, fVars[4]);
                        ilF.Emit(OpCodes.Ldc_I8, 1L);
                        ilF.Emit(OpCodes.Ceq);
                        ilF.Emit(OpCodes.Ldc_I4_0);
                        ilF.Emit(OpCodes.Ceq);
                        ilF.Emit(OpCodes.Brtrue, lblBack);
                        ilF.Append(lblDone);
                        ilF.Emit(OpCodes.Ldarg_1);
                        ilF.Emit(OpCodes.Ldobj, mod.ImportReference(new ArrayType(v3Def)));
                        ilF.Emit(OpCodes.Dup);
                        ilF.Emit(OpCodes.Ldc_I4_0);
                        ilF.Emit(OpCodes.Ldloc, fVars[9]);
                        ilF.Emit(OpCodes.Ldc_R4, 0f);
                        ilF.Emit(OpCodes.Ldc_R4, 0f);
                        ilF.Emit(OpCodes.Newobj, mV3Ctor);
                        ilF.Emit(OpCodes.Stelem_Any, mod.ImportReference(v3Def));
                        ilF.Emit(OpCodes.Ret);
                        ilF.Append(lblSkip);
                        ilF.Emit(OpCodes.Ldloc_2);
                        ilF.Emit(OpCodes.Stloc, fVars[9]);
                        ilF.Emit(OpCodes.Br, lblDone);
                        ilF.Append(lblBack);
                        ilF.Emit(OpCodes.Ldloc, vDec);
                        ilF.Emit(OpCodes.Stloc, fVars[4]);
                        ilF.Emit(OpCodes.Br, lblLoop);

                        // 2. Run BootFixes.Run on the synthetic Assembly-CSharp-firstpass module!
                        var log = new List<string>();
                        var errors = new List<string>();
                        int patched = BootFixes.Run(mod, log, errors);
                        var unexpectedErrors = errors.Where(
                            e => !e.Contains("TMPro.") && !e.Contains("VLB.Utils.PackToFloat")).ToList();
                        if (unexpectedErrors.Count > 0)
                        {
                            foreach (var e in unexpectedErrors) Console.Error.WriteLine("ERR: " + e);
                            return 2;
                        }
                        if (patched < 2)
                        {
                            Console.Error.WriteLine("Expected >= 2 LookAt patches, got " + patched);
                            return 3;
                        }
                        foreach (MethodDefinition m in new[] { mInit, mFwd })
                        {
                            foreach (Instruction ins in m.Body.Instructions)
                            {
                                var mr = ins.Operand as MethodReference;
                                if (mr != null && mr.DeclaringType.FullName == "__Rewind")
                                {
                                    Console.Error.WriteLine("Remaining __Rewind call in " + m.Name + ": " + mr);
                                    return 4;
                                }
                            }
                        }
                        asm.Write(fixedDll);

                        // 3. Load the repaired assembly and execute BOTH repaired methods!
                        Assembly.LoadFrom(coreDll);
                        Assembly loaded = Assembly.LoadFrom(fixedDll);
                        Type tSolver = loaded.GetType("RootMotion.FinalIK.IKSolverLookAt");
                        Type tCoreTr = Type.GetType("UnityEngine.Transform, UnityEngine.CoreModule");
                        Type tCoreV3 = Type.GetType("UnityEngine.Vector3, UnityEngine.CoreModule");

                        object solver = Activator.CreateInstance(tSolver);
                        object rootTr = Activator.CreateInstance(tCoreTr);
                        tCoreTr.GetField("pos").SetValue(rootTr, Activator.CreateInstance(tCoreV3, 0f, 0f, 0f));
                        tCoreTr.GetField("fwd").SetValue(rootTr, Activator.CreateInstance(tCoreV3, 0f, 0f, 1f));
                        object boneTr = Activator.CreateInstance(tCoreTr);
                        tCoreTr.GetField("pos").SetValue(boneTr, Activator.CreateInstance(tCoreV3, 1f, 2f, 3f));
                        tSolver.GetField("root").SetValue(solver, rootTr);
                        tSolver.GetField("boneTr").SetValue(solver, boneTr);

                        // OnInitiate must set IKPosition = boneTr.position + root.forward * 3f = (1, 2, 6).
                        tSolver.GetMethod("OnInitiate").Invoke(solver, null);
                        object ikPos = tSolver.GetField("IKPosition").GetValue(solver);
                        float ix = (float)tCoreV3.GetField("x").GetValue(ikPos);
                        float iy = (float)tCoreV3.GetField("y").GetValue(ikPos);
                        float iz = (float)tCoreV3.GetField("z").GetValue(ikPos);
                        if (Math.Abs(ix - 1f) > 1e-4f || Math.Abs(iy - 2f) > 1e-4f || Math.Abs(iz - 6f) > 1e-4f)
                        {
                            Console.Error.WriteLine("Wrong IKPosition: " + ix + "," + iy + "," + iz);
                            return 5;
                        }

                        // GetForwards native loop (RID 3436): each iteration computes clampF = Mathf.Sin(clampF * PI/2).
                        // For 0.3f: 1 iteration -> 0.453990f, 2 iterations -> 0.654202f.
                        float vIn = 0.3f;
                        float s1 = (float)Math.Sin(vIn * 1.57079637f);
                        float s2 = (float)Math.Sin(s1 * 1.57079637f);
                        foreach (var tc in new[] { Tuple.Create(0, vIn), Tuple.Create(1, s1), Tuple.Create(2, s2) })
                        {
                            tSolver.GetField("clampSmoothing").SetValue(solver, tc.Item1);
                            Array arr = Array.CreateInstance(tCoreV3, 1);
                            object zero = Activator.CreateInstance(tCoreV3, 0f, 0f, 0f);
                            object[] callArgs = new object[] { arr, zero, zero, 1, vIn };
                            Array ret = (Array)tSolver.GetMethod("GetForwards").Invoke(solver, callArgs);
                            float got = (float)tCoreV3.GetField("x").GetValue(ret.GetValue(0));
                            if (Math.Abs(got - tc.Item2) > 1e-4f)
                            {
                                Console.Error.WriteLine("GetForwards smoothing=" + tc.Item1 + " got=" + got + " want=" + tc.Item2);
                                return 6;
                            }
                        }
                        Console.WriteLine("LOOKAT_REPAIR_OK");
                        return 0;
                    }
                }
            """, encoding="utf-8")

            core_cs = tmp / "CoreStub.cs"
            core_cs.write_text("""
                using System;
                namespace UnityEngine {
                    public struct Vector3 {
                        public float x, y, z;
                        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
                    }
                    public class Transform {
                        public Vector3 pos;
                        public Vector3 fwd;
                        public Vector3 position { get { return pos; } }
                        public Vector3 forward { get { return fwd; } }
                    }
                    public static class Mathf {
                        public static float Sin(float f) { return (float)Math.Sin(f); }
                    }
                }
            """, encoding="utf-8")

            firstpass_cs = tmp / "FirstpassStub.cs"
            firstpass_cs.write_text("""
                using System;
                using UnityEngine;
                public static class __Rewind {
                    public static void Note(string s) {}
                    public static void Effect(string s) { throw new NotSupportedException(s); }
                    public static T Opaque<T>(string s) { throw new NotSupportedException(s); }
                }
                namespace RootMotion.FinalIK {
                    public class IKSolver {
                        public Transform root;
                        public Vector3 IKPosition;
                    }
                    public class IKSolverLookAt : IKSolver {
                        public Transform boneTr;
                        public int clampSmoothing;
                        public void OnInitiate() {}
                        public Vector3[] GetForwards(ref Vector3[] forwards, Vector3 baseForward, Vector3 targetForward, int bones, float clamp) { return forwards; }
                    }
                }
            """, encoding="utf-8")

            def run_cmd(cmd):
                r = subprocess.run(cmd, capture_output=True, text=True)
                self.assertEqual(r.returncode, 0, f"cmd={cmd}\nstdout={r.stdout}\nstderr={r.stderr}")
                return r.stdout

            run_cmd([csc, "/nologo", "/target:library", f"/out:{tmp / 'UnityEngine.CoreModule.dll'}", str(core_cs)])
            run_cmd([csc, "/nologo", "/target:library", f"/r:{tmp / 'UnityEngine.CoreModule.dll'}",
                     f"/out:{tmp / 'Assembly-CSharp-firstpass.dll'}", str(firstpass_cs)])

            engine_srcs = [str(p) for p in sorted(engine_dir.glob("*.cs"))]
            repair_srcs = [str(repairs_dir / name) for name in (
                "ArrayStores.cs", "AssemblyRefs.cs", "Bind.cs", "Delegates.cs",
                "NoRules.cs", "PlatformStubs.cs", "StructBits.cs", "Typing.cs",
            )]
            run_cmd([
                csc, "/nologo", f"/r:{tmp / 'Mono.Cecil.dll'}",
                f"/out:{tmp / 'VerifyLookAt.exe'}",
                str(harness),
                str(ROOT / "recovered/passes/BootFixes.cs"),
                str(ROOT / "recovered/passes/VitaOpt.cs"),
                *engine_srcs, *repair_srcs,
                "/main:VerifyLookAt",
            ])

            exe = [str(tmp / "VerifyLookAt.exe"), str(tmp)]
            out = run_cmd(exe if os.name == "nt" else ["mono", *exe])
            self.assertIn("LOOKAT_REPAIR_OK", out)


@unittest.skipUnless(DUMP.is_file() and FIRSTPASS.is_file(), "requires port.py build repair")
class RepairedLookAtILTests(unittest.TestCase):
    def dump(self, method):
        cmd = [str(DUMP), str(FIRSTPASS), method]
        return subprocess.check_output(cmd if os.name == "nt" else ["mono", *cmd], text=True)

    def test_lookat_on_initiate_and_get_forwards_repaired(self):
        init_il = self.dump("RootMotion.FinalIK.IKSolverLookAt::OnInitiate()")
        self.assertIn("== RootMotion.FinalIK.IKSolverLookAt::OnInitiate()", init_il)
        for bad in ("__Rewind::", "__load8", "__load4", "__undefined"):
            self.assertNotIn(bad, init_il)
        self.assertIn("UnityEngine.Transform::get_position()", init_il)
        self.assertIn("UnityEngine.Transform::get_forward()", init_il)
        self.assertIn("stfld UnityEngine.Vector3 RootMotion.FinalIK.IKSolver::IKPosition", init_il)

        fwd_il = self.dump("RootMotion.FinalIK.IKSolverLookAt::GetForwards(")
        self.assertIn("== RootMotion.FinalIK.IKSolverLookAt::GetForwards(", fwd_il)
        for bad in ("__Rewind::", "__native_0x180256030"):
            self.assertNotIn(bad, fwd_il)
        self.assertIn("UnityEngine.Mathf::Sin(System.Single)", fwd_il)


if __name__ == "__main__":
    unittest.main()
