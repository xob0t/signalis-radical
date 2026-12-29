using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class PuzzleArrayFixes
{
    const string Tag = "PUZZLEARRAY";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        var changed = new HashSet<MethodDefinition>();
        var pond = module.GetType("LAB_PatternPond");
        var writer = module.GetType("MED_CardWriter");
        var methods = new[] {
            pond == null ? null : pond.Methods.FirstOrDefault(m => m.Name == "Update"),
            pond == null ? null : pond.Methods.FirstOrDefault(m => m.Name == "setLockState"),
            writer == null ? null : writer.Methods.FirstOrDefault(m => m.Name == "Update")
        };
        if (methods.Any(m => m == null || !m.HasBody))
        {
            errors.Add(Tag + ": missing pattern pond or card writer method");
            return 0;
        }
        foreach (var method in methods)
        {
            var body = method.Body;
            var code = body.Instructions;
            Repairs.Cleanup.LongBranches(body);
            if (code.Count < 3 || code[0].OpCode != OpCodes.Ldstr ||
                Convert.ToString(code[1].Operand) != "System.Void __Rewind::Note(System.String)" ||
                !(method.DeclaringType == pond ? RepairPond(method) : RepairWriter(body)))
            {
                errors.Add(Tag + ": unexpected recovery in " + method.FullName);
                continue;
            }
            Clear(code[0], code[2]);
            if (code.Any(i => i.Operand is MethodReference &&
                ((MethodReference)i.Operand).DeclaringType.Name == "__Rewind"))
                errors.Add(Tag + ": unhandled gap in " + method.FullName);
            changed.Add(method);
            log.Add(Tag + " restored " + method.FullName);
        }
        PlatformStubs.CheckStacks(changed, Tag, errors);
        return changed.Count;
    }

    // Restore the six tuned patterns and the blank transition. Each inlined
    // loop already passes the correct coordinates to setButtonState.
    static bool RepairPond(MethodDefinition method)
    {
        var code = method.Body.Instructions;
        var il = method.Body.GetILProcessor();
        bool update = method.Name == "Update";
        var tables = code.Where(i => i.OpCode == OpCodes.Ldfld &&
            ((FieldReference)i.Operand).FieldType.FullName == "System.Boolean[,]").ToArray();
        var reads = code.Where(i => Convert.ToString(i.Operand) == "T __Rewind::Opaque<System.Int64>(System.String)").ToArray();
        if (update ? (tables.Length != 7 || reads.Length != 7) :
            (method.Parameters.Count != 1 || method.Parameters[0].ParameterType.FullName != "System.Boolean[,]" ||
             reads.Length != 1)) return false;
        var module = method.Module;
        var type = update ? ((FieldReference)tables[0].Operand).FieldType : method.Parameters[0].ParameterType;
        var get = new MethodReference("Get", module.TypeSystem.Boolean, type) { HasThis = true };
        get.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        get.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        for (int k = 0; k < reads.Length; ++k)
        {
            var read = reads[k];
            int p = code.IndexOf(read);
            if (p < 1 || p + 7 >= code.Count || code[p - 1].OpCode != OpCodes.Ldstr ||
                !((string)code[p - 1].Operand).StartsWith("__native_0x1800C7C40(", StringComparison.Ordinal) ||
                code[p + 1].Operand != code[p + 5].Operand || code[p + 6].OpCode != OpCodes.Conv_U1 ||
                Convert.ToString(code[p + 7].Operand) !=
                    "System.Void LAB_PatternLock::setButtonState(System.Int32,System.Int32,System.Boolean)") return false;
            var table = update ? tables[k].Next.Operand as VariableDefinition : null;
            if (update && (table == null || table.VariableType.FullName != type.FullName ||
                tables[k].Offset >= read.Offset || (k + 1 < tables.Length && tables[k + 1].Offset < read.Offset)))
                return false;
            read.Previous.OpCode = update ? OpCodes.Ldloc : OpCodes.Ldarg_1;
            read.Previous.Operand = table;
            foreach (var index in new[] { code[p + 3], code[p + 4] })
            {
                if (!index.OpCode.Name.StartsWith("ldloc.", StringComparison.Ordinal) && index.OpCode != OpCodes.Ldloc)
                    return false;
                var load = il.Create(OpCodes.Nop);
                load.OpCode = index.OpCode;
                load.Operand = index.Operand;
                il.InsertBefore(read, load);
            }
            il.InsertBefore(read, il.Create(OpCodes.Call, get));
            read.OpCode = OpCodes.Conv_I8;
            read.Operand = null;
        }
        return true;
    }

    // On entering write mode Rewind interprets the third list enumerator as
    // a Vector3 and its finally continuation as an indexed stack lookup.
    // Keep the real foreach body and disposal. Entering this mode must return
    // after clearing the connections, before the idle cursor code can run.
    static bool RepairWriter(MethodBody body)
    {
        const string iterator = "System.Collections.Generic.List`1/Enumerator<MED_KeyNodeConnection>";
        var code = body.Instructions;
        var entries = code.Where(i => Convert.ToString(i.Operand) ==
            "System.Collections.Generic.List`1/Enumerator<!0> System.Collections.Generic.List`1<MED_KeyNodeConnection>::GetEnumerator()").ToArray();
        var version = code.FirstOrDefault(i => i.OpCode == OpCodes.Stfld &&
            ((FieldReference)i.Operand).DeclaringType.FullName == iterator &&
            ((FieldReference)i.Operand).Name.TrimStart('_') == "version");
        var move = code.LastOrDefault(i => Convert.ToString(i.Operand) == "System.Boolean " + iterator + "::MoveNext()");
        var reset = code.LastOrDefault(i => i.OpCode == OpCodes.Stfld &&
            Convert.ToString(i.Operand) == "System.Boolean MED_KeyNodeConnection::connected");
        var frame = code.LastOrDefault(i => Convert.ToString(i.Operand) == "T __Rewind::Opaque<System.Int32>(System.String)");
        if (entries.Length != 3 || body.ExceptionHandlers.Count != 3 || version == null ||
            version.Previous.OpCode != OpCodes.Ldc_I4_0 || version.Offset >= entries[0].Offset ||
            move == null || reset == null || frame == null || code.IndexOf(frame) + 4 >= code.Count) return false;
        var enter = entries[2];
        var region = body.ExceptionHandlers[2];
        var leave = region.HandlerStart.Previous;
        var local = move.Previous.Operand as VariableDefinition;
        var dispatch = leave.Operand as Instruction;
        var done = frame.Next.Next.Next;
        var exit = done.Operand as Instruction;
        if (region.HandlerType != ExceptionHandlerType.Finally || local == null ||
            local.VariableType.FullName != iterator || reset.Previous.OpCode != OpCodes.Ldc_I4_0 ||
            !(enter.Offset < region.TryStart.Offset && region.TryStart.Offset < move.Offset &&
              move.Offset < reset.Offset && reset.Offset < leave.Offset && region.HandlerEnd.Offset < frame.Offset) ||
            reset.Next.OpCode != OpCodes.Br || reset.Next.Operand != region.TryStart ||
            leave.OpCode != OpCodes.Leave || dispatch == null || dispatch.Next.Next.Next.Operand != region.HandlerEnd ||
            done.OpCode != OpCodes.Brtrue || exit == null || exit.Next.OpCode != OpCodes.Ret ||
            !object.Equals(frame.Next.Operand, 1927)) return false;

        Clear(version.Previous.Previous, version.Next);
        Clear(enter.Next, region.TryStart);
        enter.Next.OpCode = OpCodes.Stloc;
        enter.Next.Operand = local;
        Clear(reset.Next.Next, leave);
        leave.Operand = exit;
        Clear(dispatch, dispatch.Next.Next.Next.Next);
        Clear(region.HandlerEnd, done.Next);
        return true;
    }

    // Preserve branch and exception boundaries, including the resume label.
    static void Clear(Instruction start, Instruction end)
    {
        for (var i = start; i != end; i = i.Next)
        {
            i.OpCode = OpCodes.Nop;
            i.Operand = null;
        }
    }
}
