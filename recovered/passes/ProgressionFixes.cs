// Steam 20243420. Rewind loses the scalar result of sinf (RVA 0x256030).
// Its diagnostic arguments can include unrelated register values. Use the
// XMM0 producers at these sites only, preserving the original consumers.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class ProgressionFixes
{
    const string Tag = "PROGRESSION";
    const string Lerp = "System.Single UnityEngine.Mathf::Lerp(System.Single,System.Single,System.Single)";
    enum Use { Scanner, Button, Buzzer, Reactor, Eject, Blink, Alpha, Burner }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        var core = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
        if (core == null) { errors.Add(Tag + ": missing UnityEngine.CoreModule"); return 0; }
        var single = module.TypeSystem.Single;
        var sin = new MethodReference("Sin", single, new TypeReference("UnityEngine", "Mathf", module, core));
        sin.Parameters.Add(new ParameterDefinition(single));
        var time = new MethodReference("get_time", single, new TypeReference("UnityEngine", "Time", module, core));
        var changed = new List<MethodDefinition>();

        Action<string, Use, string, float> repair = (name, use, timer, scale) =>
        {
            var type = module.GetType(name);
            string method = timer == null ? "Update" : "MoveNext";
            var body = type == null ? null : type.Methods.FirstOrDefault(m =>
                m.Name == method && m.HasThis && !m.HasParameters && m.HasBody &&
                m.ReturnType.MetadataType == (timer == null ? MetadataType.Void : MetadataType.Boolean));
            if (body == null || !Repair(body, use, timer, scale, sin, time))
                errors.Add(Tag + ": unexpected sine site in " + name + "::" + method);
            else
            {
                changed.Add(body);
                log.Add(Tag + " restored Mathf.Sin in " + name + "::" + method);
            }
        };

        // Both scanner directions use float(flickerSpeed) * t, including
        // close, where the separate mover position runs backwards.
        repair("PEN_Cryo/<open>d__39", Use.Scanner, "<t>5__2", 1f);
        repair("PEN_Cryo/<close>d__42", Use.Scanner, "<t>5__2", 1f);
        repair("PEN_Codepad/<UpdateDigitDiplay>d__13", Use.Button, "<t>5__4", 1f);
        repair("PEN_Codepad/<Buzz>d__16", Use.Buzzer, "<t>5__2", 1f);
        repair("PEN_Reaktor", Use.Reactor, null, 10f);
        repair("CentralElevatorControl", Use.Eject, null, 10f);
        repair("CentralElevatorControl/<readCard>d__69", Use.Blink, "<t>5__2", 100f);
        repair("ElevatorCallButton/<elevatorBroken>d__17", Use.Alpha, "<t>5__2", 30f);
        repair("DET_ServiceLock/<FlipButton>d__40", Use.Button, "<t>5__4", 1f);
        repair("MED_CardWriter/<burner>d__39", Use.Burner, "<t>5__3", 20f);
        repair("MED_MultiLock/<rejectKey>d__49", Use.Blink, "<t>5__3", 60f);
        var school = module.GetType("SchoolPotato");
        var update = school == null ? null : school.Methods.FirstOrDefault(m =>
            m.Name == "Update" && m.HasThis && !m.HasParameters && m.HasBody);
        if (update == null || !SchoolVisibility(update))
            errors.Add(Tag + ": unexpected SchoolPotato::Update continuations");
        else
        {
            changed.Add(update);
            log.Add(Tag + " restored school visibility loop exits in " + update.FullName);
        }
        PlatformStubs.CheckStacks(changed, Tag, errors);
        return changed.Count;
    }

    // The three successful foreach exits store 0x188 before Dispose and read
    // it back to return. Falling through can close the classroom door again
    // or immediately hide the library. Preserve the catches and all four loops.
    static bool SchoolVisibility(MethodDefinition method)
    {
        var code = method.Body.Instructions;
        var calls = code.Where(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind").ToArray();
        if (calls.Length != 6 || !Call(calls[0], "System.Void __Rewind::Note(System.String)") ||
            method.Body.ExceptionHandlers.Count != 4 ||
            code.Count(i => Convert.ToString(i.Operand) == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)") != 4)
            return false;

        Instruction exit = null;
        for (int n = 1; n < calls.Length; ++n)
        {
            int i = code.IndexOf(calls[n]);
            if (i < 1 || i + 3 >= code.Count || code[i - 1].OpCode != OpCodes.Ldstr) return false;
            string text = (string)code[i - 1].Operand;
            if (n % 2 == 0)
            {
                if (!Call(code[i], "System.Void __Rewind::Effect(System.String)") ||
                    !text.StartsWith("__store4(__address((__address((__frame()", StringComparison.Ordinal) ||
                    !text.EndsWith("+ 56L)), 392)", StringComparison.Ordinal)) return false;
                continue;
            }
            var branch = code[i + 3];
            var target = branch.Operand as Instruction;
            if (!Call(code[i], "T __Rewind::Opaque<System.Int32>(System.String)") ||
                !text.StartsWith("__load4(__address((__address((__frame()", StringComparison.Ordinal) ||
                code[i + 1].OpCode != OpCodes.Ldc_I4 || !Equals(code[i + 1].Operand, 0x188) ||
                code[i + 2].OpCode != OpCodes.Ceq ||
                (branch.OpCode != OpCodes.Brtrue && branch.OpCode != OpCodes.Brtrue_S) ||
                target == null || target.OpCode != OpCodes.Nop || target.Next == null ||
                target.Next.OpCode != OpCodes.Ret || (exit != null && exit != target)) return false;
            exit = target;
        }
        // Fold the native continuation tests to the shared return. Leave the
        // existing exception checks and enumerator disposal ahead of each test.
        Repairs.Cleanup.LongBranches(method.Body);
        for (int n = 1; n < calls.Length; ++n)
        {
            var arg = calls[n].Previous;
            if (n % 2 != 0) Set(arg, OpCodes.Br, exit);
            else
            {
                Set(arg, OpCodes.Nop);
                Set(calls[n], OpCodes.Nop);
            }
        }
        Repairs.Cleanup.RemoveUnreachable(method);
        Repairs.Cleanup.RemoveNotes(method);
        return !code.Any(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind");
    }

    static bool Call(Instruction i, string signature)
    {
        return i.OpCode == OpCodes.Call && Convert.ToString(i.Operand) == signature;
    }

    // BootFixes runs before BclCompat folds the three-instruction conversion.
    // Both forms occupy the same five slots including the marker and Opaque.
    static bool FloatBits(IList<Instruction> il, int i)
    {
        return (Call(il[i], "System.Byte[] System.BitConverter::GetBytes(System.Int32)") &&
                il[i + 1].OpCode == OpCodes.Ldc_I4_0 &&
                Call(il[i + 2], "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)")) ||
               (Call(il[i], "System.Single System.BitConverter::Int32BitsToSingle(System.Int32)") &&
                il[i + 1].OpCode == OpCodes.Nop && il[i + 2].OpCode == OpCodes.Nop);
    }

    static bool Consumer(IList<Instruction> il, int i, Use use)
    {
        switch (use)
        {
            case Use.Scanner:
                return il[i].OpCode == OpCodes.Stfld &&
                       Convert.ToString(il[i].Operand) == "System.Single PEN_Cryo::brightness";
            case Use.Button:
            case Use.Buzzer:
                return Call(il[i], Lerp);
            case Use.Blink:
                return il[i].OpCode == OpCodes.Clt && Equals(il[i - 6].Operand, 0f);
            case Use.Alpha:
                return Call(il[i], "System.Void UnityEngine.Color::.ctor(System.Single,System.Single,System.Single,System.Single)");
            case Use.Burner:
                return Equals(il[i].Operand, 0.2f) && il[i + 1].OpCode == OpCodes.Mul &&
                       il[i + 2].OpCode == OpCodes.Stfld && Convert.ToString(il[i + 2].Operand) == "System.Single UnityEngine.Vector3::x";
            case Use.Reactor:
                return Equals(il[i].Operand, 1.2f) && il[i + 1].OpCode == OpCodes.Add &&
                       Call(il[i + 2], "UnityEngine.Color UnityEngine.Color::Lerp(UnityEngine.Color,UnityEngine.Color,System.Single)");
            case Use.Eject:
                return Equals(il[i].Operand, (float)Math.PI) && il[i + 1].OpCode == OpCodes.Mul;
            default: return false;
        }
    }

    // The two button coroutines pack (Lerp(...), 0, 0) for Euler. Rewind
    // duplicates the X calculation and takes its zero high word for Y.
    static bool ButtonRotation(IList<Instruction> il, int x, int y)
    {
        return y == x + 12 && y + 16 < il.Count &&
               Equals(il[y - 6].Operand, 0f) && il[y - 5].OpCode == OpCodes.Ldarg_0 &&
               il[y - 4].OpCode == OpCodes.Ldfld && il[y - 4].Operand == il[x - 4].Operand &&
               ((FieldReference)il[y - 4].Operand).Name == "<up>5__2" &&
               il[y - 3].OpCode == OpCodes.Conv_R4 && Equals(il[y - 2].Operand, 15f) &&
               il[y - 1].OpCode == OpCodes.Mul && il[y + 6].OpCode == OpCodes.Stloc_S &&
               il[y + 7].OpCode == OpCodes.Ldloca_S && il[y + 7].Operand == il[y + 6].Operand &&
               il[y + 8].OpCode == OpCodes.Ldobj && Convert.ToString(il[y + 8].Operand) == "System.Int32" &&
               il[y + 9].OpCode == OpCodes.Conv_U8 && Equals(il[y + 10].Operand, (sbyte)32) &&
               il[y + 11].OpCode == OpCodes.Shr_Un && il[y + 12].OpCode == OpCodes.Conv_I4 &&
               FloatBits(il, y + 13) && il[y + 16].OpCode == OpCodes.Newobj &&
               Convert.ToString(il[y + 16].Operand) == "System.Void UnityEngine.Vector3::.ctor(System.Single,System.Single)";
    }

    static bool Repair(MethodDefinition method, Use use, string timer, float scale,
                       MethodReference sin, MethodReference time)
    {
        var type = method.DeclaringType;
        var t = type.Fields.FirstOrDefault(f => f.Name == timer && !f.IsStatic && f.FieldType.MetadataType == MetadataType.Single);
        if (timer != null && t == null) return false;
        var il = method.Body.Instructions;
        int count = use == Use.Button ? 2 : 1;
        if (il.Count < 2 || il[0].OpCode != OpCodes.Ldstr ||
            !Equals(il[0].Operand, count + " part(s) of this method were not recovered: call to unidentified native function 0x180256030") ||
            !Call(il[1], "System.Void __Rewind::Note(System.String)")) return false;

        var effects = new List<int>();
        var results = new List<int>();
        for (int i = 2; i < il.Count; ++i)
        {
            if (il[i].OpCode != OpCodes.Ldstr) continue;
            string marker = (string)il[i].Operand;
            if (marker.StartsWith("__native_0x180256030(", StringComparison.Ordinal))
            {
                if (i + 1 >= il.Count || !Call(il[i + 1], "System.Void __Rewind::Effect(System.String)")) return false;
                effects.Add(i);
            }
            if (marker == "__undefined()")
            {
                if (effects.Count == 0 || i + 7 >= il.Count ||
                    !Call(il[i + 1], "T __Rewind::Opaque<System.Int32>(System.String)") ||
                    !FloatBits(il, i + 2) || !Consumer(il, i + 5, use)) return false;
                results.Add(i);
            }
        }
        if (effects.Count != count || results.Count != (count == 2 ? 3 : 1)) return false;
        if (il.Count(i => i.Operand is MethodReference && ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind")
            != 1 + effects.Count + results.Count) return false;
        if (use == Use.Button && (effects[0] + 8 != results[0] || effects[1] + 4 != results[2] ||
            effects[1] <= results[1] + 16 || !ButtonRotation(il, results[0], results[1]))) return false;

        // Reuse instruction objects to retain branch targets and keep short
        // branches in range. The scanner also needs the two Effect slots.
        int first = effects[0];
        if (use == Use.Scanner)
        {
            var speed = type.DeclaringType.Fields.FirstOrDefault(f => f.Name == "flickerSpeed" &&
                !f.IsStatic && f.FieldType.MetadataType == MetadataType.Int32);
            var owner = il[first + 2].Operand as VariableDefinition;
            if (speed == null || results[0] != first + 3 || il[first + 2].OpCode != OpCodes.Ldloc_S ||
                owner == null || owner.VariableType.FullName != "PEN_Cryo") return false;
            Set(il[first], OpCodes.Ldloc_S, owner);
            Set(il[first + 1], OpCodes.Dup);
            Set(il[first + 2], OpCodes.Ldfld, speed);
            Set(il[first + 3], OpCodes.Conv_R4);
            Set(il[first + 4], OpCodes.Ldarg_0);
            Set(il[first + 5], OpCodes.Ldfld, t);
            Set(il[first + 6], OpCodes.Mul);
            Set(il[first + 7], OpCodes.Call, sin);
        }
        else
        {
            if (use == Use.Button)
            {
                // Keep the leading ldc.r4 0 as the second Vector3 argument.
                for (int i = results[1] - 5; i < results[1] + 16; ++i) Set(il[i], OpCodes.Nop);
                results.RemoveAt(1);
            }
            foreach (int i in effects)
            {
                Set(il[i], OpCodes.Nop);
                Set(il[i + 1], OpCodes.Nop);
            }
            foreach (int i in results)
            {
                if (t == null)
                {
                    Set(il[i], OpCodes.Call, time);
                    Set(il[i + 1], OpCodes.Nop);
                }
                else
                {
                    Set(il[i], OpCodes.Ldarg_0);
                    Set(il[i + 1], OpCodes.Ldfld, t);
                }
                if (scale == 1f)
                {
                    Set(il[i + 2], OpCodes.Nop);
                    Set(il[i + 3], OpCodes.Nop);
                }
                else
                {
                    Set(il[i + 2], OpCodes.Ldc_R4, scale);
                    Set(il[i + 3], OpCodes.Mul);
                }
                Set(il[i + 4], OpCodes.Call, sin);
            }
        }
        Set(il[0], OpCodes.Nop);
        Set(il[1], OpCodes.Nop);
        return true;
    }

    static void Set(Instruction instruction, OpCode code, object operand = null)
    {
        instruction.OpCode = code;
        instruction.Operand = operand;
    }
}
