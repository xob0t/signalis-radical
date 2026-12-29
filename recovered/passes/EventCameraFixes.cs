// Rewind mistook two edge-pan guard chains for reads of game state and
// reused one Quaternion local for three Vector3 results in the same method.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

static class EventCameraFixes
{
    const string Speed = "System.Single EventScreen3DCam::edgeDragSpeed";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        try
        {
            var type = module.GetType("EventScreen3DCam");
            Require(type != null, "missing camera type");
            var m = type.Methods.Single(x => x.Name == "Update" && x.HasBody && !x.HasParameters);
            var code = m.Body.Instructions;
            var markers = code.Where(i => i.OpCode == OpCodes.Ldstr &&
                                           (string)i.Operand == "__undefined()").ToArray();
            Require(markers.Length == 12, "expected six guard pairs");
            var loads = code.Where(i => i.OpCode == OpCodes.Ldfld && Convert.ToString(i.Operand) == Speed).ToArray();
            Require(loads.Length == 8, "expected two groups of four speed reads");
            var reloads = new List<IL>();
            for (int n = 0; n < 6; n++)
            {
                int first = n + n / 3;
                Guard(code, markers[2 * n], markers[2 * n + 1], loads[first], loads[first + 1]);
                reloads.Add(loads[first + 1].Previous);
            }

            var vectors = code.Where(i => {
                var call = i.Operand as MethodReference;
                return i.OpCode == OpCodes.Call && call != null && call.DeclaringType.FullName == "UnityEngine.Vector3" &&
                    (call.Name == "MoveTowards" || call.Name == "Lerp");
            }).ToArray();
            Require(vectors.Length == 3, "expected three vector results");
            for (int n = 0; n < vectors.Length; n++) CheckVector(vectors[n], n == 2);
            Require(code.Count(i => i.OpCode == OpCodes.Ldstr && Convert.ToString(i.Operand) ==
                "3 part(s) of this method were not recovered: a Vector3 stored where a Quaternion is") == 1,
                "unexpected recovery note");

            Repairs.Cleanup.LongBranches(m.Body);
            // Both branch exits copy the cached speed. The third reloads it from
            // this camera. No intervening write or call can change that field.
            for (int n = 0; n < markers.Length; n += 2)
            {
                var guard = markers[n];
                guard.OpCode = OpCodes.Br;
                guard.Operand = reloads[n / 2];
            }
            var vector = new VariableDefinition(((MethodReference)vectors[0].Operand).ReturnType);
            m.Body.Variables.Add(vector);
            foreach (var call in vectors)
            {
                var store = call.Next;
                store.OpCode = OpCodes.Stloc;
                store.Operand = vector;
                for (var addr = store.Next; addr.OpCode == OpCodes.Ldloca_S || addr.OpCode == OpCodes.Ldloca;
                     addr = addr.Next.Next)
                {
                    addr.OpCode = OpCodes.Ldloca;
                    addr.Operand = vector;
                }
            }
            Repairs.Cleanup.RemoveUnreachable(m);
            Repairs.Cleanup.RemoveNotes(m);
            Require(!code.Any(i => i.Operand is MethodReference &&
                ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind"), "remaining camera markers");
            var failure = Repairs.StackCheck.Check(m);
            Require(failure == null, failure);
            log.Add("EVENTCAMERA restored " + m.FullName + " cursor edge drag and vector results");
            return 1;
        }
        catch (InvalidOperationException e)
        {
            errors.Add("EVENTCAMERA EventScreen3DCam::Update: " + e.Message);
            return 0;
        }
    }

    static void Guard(IList<IL> code, IL flag, IL state, IL prior, IL reload)
    {
        int i = code.IndexOf(flag), j = code.IndexOf(prior);
        var pattern = new[] { OpCodes.Ldstr, OpCodes.Call, OpCodes.Ldc_I4_4, OpCodes.And, OpCodes.Conv_U1,
            OpCodes.Ldc_I4_0, OpCodes.Ceq, OpCodes.Brtrue, OpCodes.Nop, OpCodes.Ldstr, OpCodes.Call,
            OpCodes.Ldc_I4_0, OpCodes.Ceq, OpCodes.Ldc_I4_0, OpCodes.Ceq, OpCodes.Brtrue, OpCodes.Nop, OpCodes.Ldarg_0 };
        Require(j > 0 && j + 1 < i && i + 20 < code.Count && code[i + 9] == state && code[i + 18] == reload &&
            code.Skip(i).Take(pattern.Length).Select(op => op.OpCode).SequenceEqual(pattern) &&
            Convert.ToString(flag.Next.Operand) == "T __Rewind::Opaque<System.Byte>(System.String)" &&
            Convert.ToString(state.Next.Operand) == "T __Rewind::Opaque<System.Int32>(System.String)" &&
            prior.Previous.OpCode == OpCodes.Ldarg_0 && prior.Next.OpCode == OpCodes.Stloc_S &&
            reload.Next.OpCode == OpCodes.Stloc_S, "unexpected speed guard");
        for (int k = j + 2; k < i; k++)
            Require(code[k].OpCode.FlowControl != FlowControl.Call && code[k].OpCode != OpCodes.Stfld,
                    "speed may have changed");
        foreach (var branch in new[] { code[i + 7], code[i + 15] })
        {
            var exit = branch.Operand as IL;
            Require(exit != null && exit.OpCode == OpCodes.Nop && exit.Next.OpCode == OpCodes.Ldloc_S &&
                exit.Next.Operand == prior.Next.Operand && exit.Next.Next.OpCode == OpCodes.Stloc_S &&
                exit.Next.Next.Operand == reload.Next.Operand && exit.Next.Next.Next.OpCode == OpCodes.Br &&
                exit.Next.Next.Next.Operand == reload.Next.Next, "unexpected guard merge");
        }
    }

    static void CheckVector(IL call, bool position)
    {
        var method = (MethodReference)call.Operand;
        var store = call.Next;
        var old = store.Operand as VariableDefinition;
        Require(method.Name == (position ? "Lerp" : "MoveTowards") && method.ReturnType.FullName == "UnityEngine.Vector3" &&
            store.OpCode == OpCodes.Stloc_S && old != null && old.VariableType.FullName == "UnityEngine.Quaternion",
            "unexpected vector store");
        var addr = store.Next;
        foreach (char axis in position ? "xyz" : "xy")
        {
            Require(addr.OpCode == OpCodes.Ldloca_S && addr.Operand == old && addr.Next.OpCode == OpCodes.Ldfld &&
                Convert.ToString(addr.Next.Operand) == "System.Single UnityEngine.Vector3::" + axis,
                "unexpected vector read");
            addr = addr.Next.Next;
        }
        Require(addr.OpCode == OpCodes.Newobj && ((MethodReference)addr.Operand).DeclaringType.FullName ==
            (position ? "UnityEngine.Vector3" : "UnityEngine.Vector2"), "unexpected vector consumer");
    }

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
