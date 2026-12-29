// Restore math calls lost by Rewind while keeping the original formatting,
// coroutine state transitions and mixer zero-volume guard.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

static class TimerFixes
{
    const string Timer = "OptionsMenu/<KeepSettingsTimer>d__174";
    const string Floor = "__native_0x180257770(";
    const string Undefined = "__undefined()";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        int count = 0;
        Action<string, string, Action<MethodDefinition>> repair = (owner, name, apply) =>
        {
            try
            {
                var type = module.GetType(owner);
                Require(type != null, "missing type");
                var m = type.Methods.Single(x => x.Name == name && x.HasBody);
                apply(m);
                Repairs.Cleanup.RemoveNotes(m);
                var error = Repairs.StackCheck.Check(m);
                Require(error == null, error);
                log.Add("TIMERS restored " + m.FullName);
                ++count;
            }
            catch (InvalidOperationException e)
            {
                errors.Add("TIMERS " + owner + "::" + name + ": " + e.Message);
            }
        };
        repair("Splits", "neatTime", Split);
        repair("Cutscene_Typo_Timer", "neatTime", Split);
        repair("MakeReport", "neatTime", Report);
        repair("Cheats", "LinearToDecibel", Volume);
        repair(Timer, "MoveNext", Countdown);
        return count;
    }

    static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    static IL MathCall(MethodDefinition m, string name)
    {
        var module = m.Module;
        var core = module.AssemblyReferences.Single(a => a.Name == "UnityEngine.CoreModule");
        var math = new TypeReference("UnityEngine", "Mathf", module, core);
        var call = new MethodReference(name, module.TypeSystem.Single, math);
        call.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        return IL.Create(OpCodes.Call, call);
    }

    // Validate every marker, including repeated reads for boxed format arguments,
    // before editing. The float bit cast may already have been folded by BclCompat.
    static IL[] Markers(MethodDefinition m, params string[] expected)
    {
        var markers = m.Body.Instructions.Where(i => {
            var call = i.Operand as MethodReference;
            return call != null && call.DeclaringType.FullName == "__Rewind" && call.Name != "Note";
        }).ToArray();
        Require(markers.Length == expected.Length, "unexpected marker count");
        for (int n = 0; n < expected.Length; n++)
        {
            var i = markers[n];
            var pattern = expected[n];
            bool result = pattern == Undefined;
            Require(i.OpCode == OpCodes.Call && i.Previous != null && i.Previous.OpCode == OpCodes.Ldstr &&
                    ((MethodReference)i.Operand).Name == (result ? "Opaque" : "Effect") &&
                    (string)i.Previous.Operand == pattern,
                    "expected " + pattern);
            if (!result) continue;
            Require(i.Next != null, "missing native result");
            if (m.DeclaringType.FullName == Timer)
            {
                Require(Convert.ToString(i.Operand) == "T __Rewind::Opaque<System.Int64>(System.String)" &&
                        Convert.ToString(i.Next.Operand) == "System.Double System.BitConverter::Int64BitsToDouble(System.Int64)",
                        "expected double fraction");
                continue;
            }
            var cast = i.Next;
            Require(cast.Next != null && cast.Next.Next != null && cast.Next.Next.Next != null &&
                    Convert.ToString(i.Operand) == "T __Rewind::Opaque<System.Int32>(System.String)",
                    "expected float bits");
            bool raw = Convert.ToString(cast.Operand) == "System.Byte[] System.BitConverter::GetBytes(System.Int32)" &&
                       cast.Next.OpCode == OpCodes.Ldc_I4_0 &&
                       Convert.ToString(cast.Next.Next.Operand) == "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)";
            bool folded = Convert.ToString(cast.Operand) == "System.Single System.BitConverter::Int32BitsToSingle(System.Int32)" &&
                          cast.Next.OpCode == OpCodes.Nop && cast.Next.Next.OpCode == OpCodes.Nop;
            Require(raw || folded, "expected float bit cast");
        }
        return markers;
    }

    static void Replace(MethodDefinition m, IL first, IL last, params IL[] replacement)
    {
        var code = m.Body.Instructions;
        Repairs.Edit.ReplaceRange(m.Body, code.IndexOf(first), code.IndexOf(last), replacement, m.FullName);
    }

    static void Read(MethodDefinition m, IL marker, VariableDefinition local)
    {
        Replace(m, marker.Previous, marker.Next.Next.Next, IL.Create(OpCodes.Ldloc, local));
    }

    static void CheckArgument(MethodDefinition m, bool isStatic, MetadataType result)
    {
        Require(m.IsStatic == isStatic && m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.MetadataType == MetadataType.Single &&
                m.ReturnType.MetadataType == result, "unexpected method signature");
    }

    static void Split(MethodDefinition m)
    {
        CheckArgument(m, true, MetadataType.String);
        var a = Markers(m, Floor + "(splitTime / 3600f), &" + m.DeclaringType.Name + ".neatTime)", Undefined,
                        Floor + "((splitTime - t0) / 60f))", Undefined, Undefined, Undefined);
        Require(m.Body.Variables.Count > 0 && m.Body.Variables[0].VariableType.MetadataType == MetadataType.Single &&
                a[2].Previous.Previous.OpCode == OpCodes.Stloc_0, "expected elapsed whole hours in seconds");
        var hours = new VariableDefinition(m.Module.TypeSystem.Single);
        var minutes = new VariableDefinition(m.Module.TypeSystem.Single);
        var floor = MathCall(m, "Floor");
        Repairs.Cleanup.LongBranches(m.Body);
        m.Body.Variables.Add(hours);
        m.Body.Variables.Add(minutes);
        // The native formatter reuses both unscaled floor results. V0 holds
        // hours * 3600, also used in the recovered seconds calculation.
        Replace(m, a[0].Previous, a[0], IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldc_R4, 3600f),
                IL.Create(OpCodes.Div), floor, IL.Create(OpCodes.Stloc, hours));
        Read(m, a[1], hours);
        Replace(m, a[2].Previous, a[2], IL.Create(OpCodes.Ldarg_0), IL.Create(OpCodes.Ldloc_0),
                IL.Create(OpCodes.Sub), IL.Create(OpCodes.Ldc_R4, 60f), IL.Create(OpCodes.Div),
                MathCall(m, "Floor"), IL.Create(OpCodes.Stloc, minutes));
        Read(m, a[3], minutes);
        Read(m, a[4], hours);
        Read(m, a[5], minutes);
    }

    static void Report(MethodDefinition m)
    {
        CheckArgument(m, false, MetadataType.String);
        var a = Markers(m, Floor + "this, time, &MakeReport.neatTime)", Undefined, Undefined);
        // Unlike the split clocks this one displays total minutes, even past an hour.
        var minutes = new VariableDefinition(m.Module.TypeSystem.Single);
        var floor = MathCall(m, "Floor");
        Repairs.Cleanup.LongBranches(m.Body);
        m.Body.Variables.Add(minutes);
        Replace(m, a[0].Previous, a[0], IL.Create(OpCodes.Ldarg_1), IL.Create(OpCodes.Ldc_R4, 60f),
                IL.Create(OpCodes.Div), floor, IL.Create(OpCodes.Stloc, minutes));
        Read(m, a[1], minutes);
        Read(m, a[2], minutes);
    }

    static void Volume(MethodDefinition m)
    {
        CheckArgument(m, false, MetadataType.Single);
        var a = Markers(m, "__native_0x180256730(this, linear, &Cheats.LinearToDecibel)", Undefined);
        Require(a[0].Next == a[1].Previous, "expected adjacent log10 result");
        Repairs.Cleanup.LongBranches(m.Body);
        Replace(m, a[0].Previous, a[1].Next.Next.Next, IL.Create(OpCodes.Ldarg_1), MathCall(m, "Log10"));
    }

    static void Countdown(MethodDefinition m)
    {
        const string bits = "BitConverter.Int64BitsToDouble((conv.u8(conv.u4(*&(t9 ";
        const string tail = " 0.5f))) | (0L << 32))), __frame())";
        var a = Markers(m, "__native_0x180257A38(t11, __frame())", Undefined, Floor + bits + "+" + tail,
                        Undefined, "__native_0x180254E18(" + bits + "-" + tail);
        var code = m.Body.Instructions;
        int start = code.IndexOf(a[0]) - 4, end = code.IndexOf(a[4]);
        Require(start >= 5 && end + 5 < code.Count && !m.IsStatic && !m.HasParameters &&
                m.ReturnType.MetadataType == MetadataType.Boolean &&
                Convert.ToString(code[start - 5].Operand) == "System.Single " + Timer + "::<t>5__3" &&
                code[start - 4].OpCode == OpCodes.Stloc_S && code[start - 4].Operand == code[start].Operand &&
                Convert.ToString(code[start - 2].Operand) == "TMPro.TextMeshPro OptionsMenu::bailoutTimer" &&
                code[start].OpCode == OpCodes.Ldloc_S && code[start + 1].OpCode == OpCodes.Conv_R8 &&
                object.Equals(a[1].Next.Next.Operand, 0.5) && object.Equals(a[3].Next.Next.Operand, -0.5) &&
                m.Body.Variables.Count > 1 && m.Body.Variables[1].VariableType.MetadataType == MetadataType.Single &&
                code[end + 1].OpCode == OpCodes.Nop && code[end + 2].OpCode == OpCodes.Ldloc_1 &&
                Convert.ToString(code[end + 5].Operand) == "{0:00}", "unexpected countdown display");
        // modf followed by parity tests at +/-0.5 implements ties-to-even.
        // Retain the load of the timer snapshot and the original boxed float.
        Repairs.Cleanup.LongBranches(m.Body);
        Replace(m, code[start + 1], code[end], MathCall(m, "Round"), IL.Create(OpCodes.Stloc_1));
        Repairs.Cleanup.RemoveUnreachable(m);
    }
}
