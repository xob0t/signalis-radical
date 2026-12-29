using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class MapSaveFixes
{
    const string Manager = "PersistentMinimapManager";
    const string DoorEnumerator = "System.Collections.Generic.List`1/Enumerator<MinimapDoor>";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var type = module.GetType(Manager);
        int count = 0;
        foreach (string name in new[] { "Save", "Entered" })
        {
            var method = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == name && m.HasBody);
            string label = "MAPFIX " + Manager + "::" + name;
            bool repaired = method != null && (name == "Save" ? RepairSave(method) : RepairFloor(method));
            if (!repaired)
            {
                errors.Add(label + " unexpected recovered body");
                continue;
            }
            Repairs.Cleanup.RemoveNotes(method);
            string bad = Repairs.StackCheck.Check(method);
            if (bad != null) errors.Add(label + " " + bad);
            log.Add(label);
            count++;
        }
        return count;
    }

    static bool Uses(Instruction i, string type, string name)
    {
        var member = i.Operand as MemberReference;
        return member != null && member.Name == name && member.DeclaringType != null &&
               member.DeclaringType.FullName == type;
    }

    static bool RepairFloor(MethodDefinition method)
    {
        // The object formatted for the floor label is written back to the same enum field.
        var code = method.Body.Instructions;
        var unbox = code.FirstOrDefault(i => i.OpCode == OpCodes.Unbox_Any);
        if (unbox == null || ((TypeReference)unbox.Operand).FullName != "System.Int32" ||
            unbox.Previous.OpCode != OpCodes.Ldloc_S || unbox.Next.OpCode != OpCodes.Stfld ||
            !Uses(unbox.Next, "PersistentMinimapFloor", "FloorID"))
            return false;
        var field = (FieldReference)unbox.Next.Operand;
        if (field.FieldType.FullName != Manager + "/floors" ||
            !code.Any(i => i.OpCode == OpCodes.Box && i.Previous.Operand == field &&
                      i.Operand == field.FieldType && i.Next.OpCode == OpCodes.Stloc_S &&
                      i.Next.Operand == unbox.Previous.Operand))
            return false;
        unbox.Operand = field.FieldType;
        return true;
    }

    static bool RepairSave(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        if (body.ExceptionHandlers.Count != 1) return false;
        var handler = body.ExceptionHandlers[0];
        var exits = code.SkipWhile(i => i != handler.TryStart).TakeWhile(i => i != handler.TryEnd)
            .Where(i => i.OpCode == OpCodes.Leave || i.OpCode == OpCodes.Leave_S).ToArray();
        var doors = code.FirstOrDefault(i => Uses(i, "PersistentMinimapRoom", "Doors"));
        var discovered = code.FirstOrDefault(i => Uses(i, "PersistentMinimapRoom", "discovered"));
        var roomId = code.FirstOrDefault(i => Uses(i, "PersistentMinimapRoom", "RoomID"));
        var floor = code.FirstOrDefault(i => Uses(i, "System.Int32", "ToString"));
        var writes = code.Where(i => Uses(i, "SProgress", "SetString")).ToArray();
        var dispose = code.FirstOrDefault(i => Uses(i, DoorEnumerator, "Dispose"));
        var spills = code.Where(i => i.OpCode == OpCodes.Conv_I8).ToArray();
        if (handler.HandlerType != ExceptionHandlerType.Catch || exits.Length != 1 ||
            doors == null || discovered == null || roomId == null || floor == null ||
            writes.Length != 2 || dispose == null || spills.Length != 5 ||
            !code.Any(i => Uses(i, "__Rewind", "Effect") &&
                           (i.Previous.Operand as string ?? "").StartsWith("__store4(")) ||
            !code.Any(i => Uses(i, "__Rewind", "Opaque") &&
                           (i.Previous.Operand as string ?? "").StartsWith("__load4("))) return false;

        var branch = discovered.Next.Next.Next;
        var skip = branch.Operand as Instruction;
        var text = handler.TryStart.Previous;
        var cursor = dispose.Previous.Operand as VariableDefinition;
        if (discovered.Next.OpCode != OpCodes.Ldc_I4_0 || discovered.Next.Next.OpCode != OpCodes.Ceq ||
            (branch.OpCode != OpCodes.Brtrue && branch.OpCode != OpCodes.Brtrue_S) || skip == null ||
            skip.Next.OpCode != OpCodes.Ldloc_S || skip.Next.Next.Operand != writes[0].Next.Next.Operand ||
            doors.Previous.OpCode != OpCodes.Ldloc_S || doors.Previous.Operand != discovered.Previous.Operand ||
            text.OpCode != OpCodes.Stloc_S || (text.Previous.Operand as string) != "" ||
            floor.Previous.OpCode != OpCodes.Ldloca_S || roomId.Previous.OpCode != OpCodes.Ldloc_S ||
            writes[0].Previous.OpCode != OpCodes.Ldloc_S || writes[0].Next.OpCode != OpCodes.Ldloc_S ||
            cursor == null || cursor != handler.TryStart.Next.Operand ||
            !Uses(handler.TryStart.Next.Next, DoorEnumerator, "MoveNext") ||
            spills.Any(i => i.Next.OpCode != OpCodes.Stloc_S || i.Next.Operand != spills[0].Next.Operand ||
                            (i.Previous.OpCode != OpCodes.Ldloc_S && i.Previous.OpCode != OpCodes.Ldstr)))
            return false;

        // The indexed frame stores are an inlined finally continuation. Keep the
        // original door loop, key construction and writes. On success use its
        // room and string locals directly and rejoin the common room increment.
        Repairs.Cleanup.LongBranches(body);
        exits[0].Operand = floor.Previous;
        roomId.Previous.Operand = doors.Previous.Operand;
        writes[0].Previous.Operand = text.Operand;
        writes[0].Next.OpCode = OpCodes.Br;
        writes[0].Next.Operand = skip;

        // Dispose on both normal and exceptional exits. The old catch copied
        // managed references into integer slots before an opaque rethrow.
        handler.HandlerType = ExceptionHandlerType.Finally;
        handler.CatchType = null;
        int start = code.IndexOf(handler.HandlerStart);
        Repairs.Edit.ReplaceRange(body, start, start + 2, new[] {
            Instruction.Create(OpCodes.Ldloca, cursor),
            Instruction.Create(OpCodes.Call, (MethodReference)dispose.Operand),
            Instruction.Create(OpCodes.Endfinally)
        }, method.FullName);
        handler.HandlerEnd = code[start + 3];
        foreach (var spill in spills)
            Repairs.Edit.ReplaceRange(body, code.IndexOf(spill.Previous), code.IndexOf(spill.Next),
                                      new Instruction[0], method.FullName);
        Repairs.Cleanup.RemoveUnreachable(method);
        return !code.Any(i => Repairs.Markers.IsMarkerCall(i) || Uses(i, "__Rewind", "Reference"));
    }
}
