using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Repair the typed producers before BclCompat tries to coerce the reused native slots.
static class GameplayReferenceFixes
{
    const string Tag = "GAMEPLAYREF";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        int changed = 0;
        Action<string, string, Func<MethodBody, bool>> repair = (owner, name, fix) =>
        {
            var type = module.GetType(owner);
            var method = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == name);
            if (method == null || !method.HasBody || !fix(method.Body))
            {
                errors.Add(Tag + ": unexpected recovery in " + owner + "::" + name);
                return;
            }
            Repairs.Cleanup.RemoveNotes(method);
            if (method.Body.Instructions.Any(i => i.Operand is MethodReference &&
                ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind"))
                errors.Add(Tag + ": remaining marker in " + method.FullName);
            string error = Repairs.StackCheck.Check(method);
            if (error != null) errors.Add(Tag + ": " + method.FullName + ": " + error);
            log.Add(Tag + " restored " + method.FullName);
            ++changed;
        };
        repair("PlayerAttack", "RaycastShot", Shot);
        repair("CombineRecipes", "combine", Combine);
        repair("RibbonScript", "Start", Ribbon);
        return changed;
    }

    static bool Uses(Instruction i, string type, string name)
    {
        var member = i == null ? null : i.Operand as MemberReference;
        return member != null && member.Name == name && member.DeclaringType != null &&
               member.DeclaringType.FullName == type;
    }

    static void Replace(MethodBody body, Instruction first, Instruction last, params Instruction[] replacement)
    {
        Repairs.Edit.ReplaceRange(body, body.Instructions.IndexOf(first), body.Instructions.IndexOf(last),
                                  replacement, body.Method.FullName);
    }

    static bool Shot(MethodBody body)
    {
        const string list = "System.Collections.Generic.List`1<UnityEngine.GameObject>";
        const string iterator = "System.Collections.Generic.List`1/Enumerator<UnityEngine.GameObject>";
        var code = body.Instructions;
        if (body.ExceptionHandlers.Count != 1) return false;
        var region = body.ExceptionHandlers[0];
        var get = code.FirstOrDefault(i => Uses(i, list, "GetEnumerator"));
        var move = code.FirstOrDefault(i => Uses(i, iterator, "MoveNext"));
        var item = code.FirstOrDefault(i => Uses(i, iterator, "get_Current"));
        var dispose = code.Where(i => Uses(i, iterator, "Dispose")).ToArray();
        var refs = code.Where(i => Uses(i, "__Rewind", "Reference")).ToArray();
        if (get == null || move == null || item == null || dispose.Length != 2 || refs.Length != 2 ||
            !Uses(get.Previous, "PlayerAttack", "shotgunTargets") ||
            region.HandlerType != ExceptionHandlerType.Catch || region.HandlerEnd == null ||
            region.TryEnd != region.HandlerStart || region.HandlerEnd.Previous.OpCode != OpCodes.Throw ||
            !(get.Offset < refs[0].Offset && refs[1].Offset < region.TryStart.Offset &&
              region.HandlerStart.Offset < dispose[0].Offset && dispose[0].Offset < region.HandlerEnd.Offset) ||
            Convert.ToString(refs[0].Operand) != "T __Rewind::Reference<" + list + ">(System.Int64)" ||
            Convert.ToString(refs[1].Operand) != "T __Rewind::Reference<UnityEngine.GameObject>(System.Int64)")
            return false;
        var cursor = move.Previous.Operand as VariableDefinition;
        if (cursor == null || cursor.VariableType.FullName != iterator || region.TryStart.Next != move.Previous ||
            item.Previous.Operand != cursor || dispose.Any(i => i.Previous.Operand != cursor) ||
            region.HandlerEnd.Next != dispose[1].Previous ||
            !code.Any(i => (i.OpCode == OpCodes.Leave || i.OpCode == OpCodes.Leave_S) &&
                           i.Operand == region.HandlerEnd)) return false;

        // The non-shotgun hit popup reuses the same Vector3 scratch space for
        // a Color. Pass the original position and all four color channels.
        var position = code.FirstOrDefault(i => Uses(i, "UnityEngine.Transform", "get_position") &&
                                               Uses(i.Previous, "PlayerAttack", "currentTarget"));
        var red = code.FirstOrDefault(i => Uses(i, "UnityEngine.Color", "get_red"));
        var popup = code.FirstOrDefault(i => Convert.ToString(i.Operand) ==
            "System.Void DebugPopup::Log(UnityEngine.Vector3,System.String,UnityEngine.Color)");
        if (position == null || red == null || popup == null ||
            !(position.Offset < red.Offset && red.Offset < popup.Offset)) return false;
        var args = code.SkipWhile(i => i != position).Skip(1).TakeWhile(i => i != popup).ToArray();
        var message = args.Where(i => i.OpCode == OpCodes.Ldstr).ToArray();
        if (message.Length != 1 || args.Any(i => i.OpCode.FlowControl == FlowControl.Call &&
            i != red && !Uses(i, "UnityEngine.Vector3", ".ctor") && !Uses(i, "System.Math", "Min"))) return false;

        // Preserve the complete enumerator, including the list version. The
        // native cleanup disposes it on both exits and propagates any exception.
        Repairs.Cleanup.LongBranches(body);
        Replace(body, get.Next, region.TryStart.Previous, Instruction.Create(OpCodes.Stloc, cursor));
        Replace(body, region.HandlerStart, region.HandlerEnd.Previous,
                Instruction.Create(OpCodes.Ldloca, cursor),
                Instruction.Create(OpCodes.Call, (MethodReference)dispose[0].Operand),
                Instruction.Create(OpCodes.Endfinally));
        region.HandlerType = ExceptionHandlerType.Finally;
        region.CatchType = null;
        Replace(body, dispose[1].Previous, dispose[1]);
        Replace(body, position.Next, popup.Previous,
                Instruction.Create(OpCodes.Ldstr, (string)message[0].Operand),
                Instruction.Create(OpCodes.Call, (MethodReference)red.Operand));
        return true;
    }

    static bool Combine(MethodBody body)
    {
        var code = body.Instructions;
        var results = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldsfld && Uses(i, "CombineRecipes", "results"));
        var box = code.FirstOrDefault(i => i.OpCode == OpCodes.Box);
        var unbox = code.FirstOrDefault(i => i.OpCode == OpCodes.Unbox_Any);
        var read = code.FirstOrDefault(i => Convert.ToString(i.Operand) == "T __Rewind::Reference<System.String>(System.Int64)");
        if (results == null || box == null || unbox == null || read == null ||
            results.Next.OpCode != OpCodes.Conv_I8 || results.Next.Next.OpCode != OpCodes.Stloc_S ||
            read.Previous.OpCode != OpCodes.Ldloc_S || read.Previous.Operand != results.Next.Next.Operand ||
            !Uses(box.Previous, "AnItem", "_item") || Convert.ToString(box.Operand) != "Items/itemlist" ||
            box.Next.OpCode != OpCodes.Stloc_S || box.Next.Operand != unbox.Previous.Operand ||
            Convert.ToString(unbox.Operand) != "System.Int32" || unbox.Next.OpCode != OpCodes.Stfld ||
            unbox.Next.Operand != box.Previous.Operand || unbox.Next.Next != read.Previous ||
            !code.Any(i => Uses(i, "System.String", "Concat") && i.Next.Operand == results.Operand)) return false;
        var text = (VariableDefinition)read.Previous.Operand;
        if (text.VariableType.MetadataType != MetadataType.Int64 || code.Count(i => i.Operand == text) != 2)
            return false;

        // Save the prior text before localization for each result. The write
        // back after ToString unboxes the same enum that was boxed above.
        text.VariableType = body.Method.Module.TypeSystem.String;
        unbox.Operand = box.Operand;
        Replace(body, results.Next, results.Next);
        Replace(body, read, read);
        return true;
    }

    static bool Ribbon(MethodBody body)
    {
        // Each nested Transform loop disposes its iterator before testing and
        // throwing the pending exception. Track only the exception copies and
        // their null sentinels, leaving the unrelated Int64 locals alone.
        var code = body.Instructions;
        var handlers = body.ExceptionHandlers;
        var refs = code.Where(i => Uses(i, "__Rewind", "Reference")).ToArray();
        if (handlers.Count != 2 || handlers.Any(h => h.HandlerType != ExceptionHandlerType.Catch ||
            h.CatchType.FullName != "System.Exception") || refs.Length != 2 ||
            refs.Any(i => Convert.ToString(i.Operand) != "T __Rewind::Reference<System.Exception>(System.Int64)" ||
                          i.Previous.OpCode != OpCodes.Ldloc_S || i.Next.OpCode != OpCodes.Throw) ||
            code.Count(i => Uses(i, "System.IDisposable", "Dispose")) != 2) return false;

        var outer = (VariableDefinition)refs[0].Previous.Operand;
        var inner = (VariableDefinition)refs[1].Previous.Operand;
        var caught = handlers.Select(h => h.HandlerStart.Operand as VariableDefinition).ToArray();
        var copies = code.Where(i => i.OpCode == OpCodes.Ldloc_S && caught.Contains(i.Operand) &&
                                     i.Next.OpCode == OpCodes.Stloc_S).ToArray();
        if (caught.Contains(null) || copies.Length != 2 || copies[0].Next.Operand != copies[1].Next.Operand)
            return false;
        var pending = (VariableDefinition)copies[0].Next.Operand;
        var slots = new[] { body.Variables[3], pending, inner, outer };
        if (slots.Distinct().Count() != 4 || slots.Any(v => v.VariableType.MetadataType != MetadataType.Int64) ||
            !code.Any(i => i.OpCode == OpCodes.Ldloc_3 && i.Next.Operand == outer) ||
            !code.Any(i => i.Operand == pending && i.Next.OpCode == OpCodes.Stloc_3) ||
            !code.Any(i => i.Operand == pending && i.Next.Operand == inner) ||
            !code.Any(i => i.Operand == pending && i.Next.Operand == outer)) return false;

        var zeros = code.Where(i => i.OpCode == OpCodes.Ldc_I8 && (long)i.Operand == 0 &&
            (i.Next.OpCode == OpCodes.Stloc_3 || i.Next.Operand == pending ||
             i.Previous.Operand == inner || i.Previous.Operand == outer)).ToArray();
        if (zeros.Length != 5) return false;
        foreach (var slot in slots) slot.VariableType = handlers[0].CatchType;
        foreach (var zero in zeros)
        {
            zero.OpCode = OpCodes.Ldnull;
            zero.Operand = null;
        }
        foreach (var read in refs) Replace(body, read, read);
        return true;
    }
}
