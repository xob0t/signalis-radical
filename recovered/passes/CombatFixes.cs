// Recover damage and death prompt pulses and the nested weapon/pickup search.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

static class CombatFixes
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        var count = 0;
        Action<string, string, Action<MethodDefinition>> repair = (owner, name, apply) =>
        {
            try
            {
                var type = module.GetType(owner);
                if (type == null) throw new InvalidOperationException("missing type");
                var method = type.Methods.Single(m => m.HasBody && m.Name == name);
                apply(method);
                Repairs.Cleanup.RemoveNotes(method);
                if (method.Body.Instructions.Any(i => IsCall(i, "__Rewind")))
                    throw new InvalidOperationException("unresolved marker after repair");
                var error = Repairs.StackCheck.Check(method);
                if (error != null) throw new InvalidOperationException(error);
                log.Add("COMBAT restored " + method.FullName);
                count++;
            }
            catch (InvalidOperationException e)
            {
                errors.Add("COMBAT " + owner + "::" + name + ": " + e.Message);
            }
        };
        repair("DamageCameraEffects", "Update", m => Pulses(m, false));
        repair("GameOverHandler/<GameOver>d__11", "MoveNext", m => Pulses(m, true));
        repair("DynamicResupplyPickup", "OnEnable", Resupply);
        return count;
    }

    static bool IsCall(IL i, string owner, string name = null)
    {
        var r = i.Operand as MethodReference;
        return r != null && r.DeclaringType.FullName == owner && (name == null || r.Name == name);
    }

    static void Pulses(MethodDefinition m, bool prompt)
    {
        var code = m.Body.Instructions;
        var input = prompt ? new[] { "(t14 + t14)" } :
            new[] { "t4, 0L", "(Time.get_unscaledTime() * 10f)", "(Time.get_unscaledTime() * 20f)" };
        var effects = code.Where(i => IsCall(i, "__Rewind", "Effect")).ToArray();
        if (effects.Length != input.Length) throw new InvalidOperationException("unexpected pulse count");
        var math = code.Select(i => i.Operand).OfType<MethodReference>()
            .First(r => r.DeclaringType.FullName == "UnityEngine.Mathf").DeclaringType;
        var f = m.Module.TypeSystem.Single;
        var sin = new MethodReference("Sin", f, math);
        sin.Parameters.Add(new ParameterDefinition(f));
        var lerp = new MethodReference("Lerp", f, math);
        for (int p = 0; p < 3; ++p) lerp.Parameters.Add(new ParameterDefinition(f));
        Repairs.Cleanup.LongBranches(m.Body);
        for (int n = effects.Length - 1; n >= 0; --n)
        {
            int start = code.IndexOf(effects[n]) - 1;
            int read = start + (prompt ? 4 : 2);
            int end = read + 4;
            if (start < 0 || end >= code.Count ||
                (string)code[start].Operand != "__native_0x180256030(" + input[n] + ")" ||
                (string)code[read].Operand != "__undefined()" ||
                !IsCall(code[read + 1], "__Rewind", "Opaque") ||
                !(IsCall(code[end], "System.BitConverter", "ToSingle") ||
                  IsCall(code[read + 2], "System.BitConverter", "Int32BitsToSingle")))
                throw new InvalidOperationException("unexpected sine recovery pattern");
            var replacement = new List<IL>();
            if (prompt)
            {
                // The original stores time * pi, then doubles it before taking the sine.
                var phase = code[start - 1].Operand as VariableDefinition;
                if (phase == null || phase.VariableType.MetadataType != MetadataType.Single ||
                    code[start - 2].OpCode != OpCodes.Mul || code[start + 3].OpCode != OpCodes.Ldc_R4)
                    throw new InvalidOperationException("unexpected prompt phase");
                replacement.Add(IL.Create(OpCodes.Ldloc, phase));
                replacement.Add(IL.Create(OpCodes.Dup));
                replacement.Add(IL.Create(OpCodes.Add));
            }
            else if (n == 0)
            {
                // Keep unscaledTime on the stack. The pulse speeds up as HP falls from 40 to 25.
                if (!IsCall(code[start - 5], "UnityEngine.Time", "get_unscaledTime") ||
                    code[start - 4].OpCode != OpCodes.Pop || code[start - 3].OpCode != OpCodes.Ldsfld)
                    throw new InvalidOperationException("unexpected HP pulse");
                var hp = (FieldReference)code[start - 3].Operand;
                var remap = code.Single(i => IsCall(i, "ExtensionMethods", "Remap"));
                start -= 4;
                replacement.Add(IL.Create(OpCodes.Ldc_R4, 5f));
                replacement.Add(IL.Create(OpCodes.Ldc_R4, 10f));
                replacement.Add(IL.Create(OpCodes.Ldsfld, hp));
                foreach (var value in new[] { 40f, 25f, 0f, 1f }) replacement.Add(IL.Create(OpCodes.Ldc_R4, value));
                replacement.Add(IL.Create(OpCodes.Call, (MethodReference)remap.Operand));
                replacement.Add(IL.Create(OpCodes.Call, lerp));
                replacement.Add(IL.Create(OpCodes.Mul));
            }
            else
            {
                var time = code.First(i => IsCall(i, "UnityEngine.Time", "get_unscaledTime"));
                replacement.Add(IL.Create(OpCodes.Call, (MethodReference)time.Operand));
                replacement.Add(IL.Create(OpCodes.Ldc_R4, n == 1 ? 10f : 20f));
                replacement.Add(IL.Create(OpCodes.Mul));
            }
            replacement.Add(IL.Create(OpCodes.Call, sin));
            Repairs.Edit.ReplaceRange(m.Body, prompt ? read : start, end, replacement.ToArray(), m.FullName);
            if (prompt) Repairs.Edit.ReplaceRange(m.Body, start, start + 1, new IL[0], m.FullName);
        }
    }

    // The recovered method aliases a dictionary enumerator with a list enumerator
    // and reads exception unwind state as gameplay data. Use separate typed locals.
    static void Resupply(MethodDefinition m)
    {
        var original = m.Body.Instructions;
        if (original.Count(i => IsCall(i, "__Rewind", "Reference")) != 2 ||
            original.Count(i => IsCall(i, "__Rewind", "Opaque")) != 4)
            throw new InvalidOperationException("unexpected pickup recovery pattern");
        var methods = original.Select(i => i.Operand).OfType<MethodReference>().ToArray();
        Func<string, MethodReference> call = name => methods.First(r => r.Name == name);
        Func<string, MethodReference> dict = name => methods.First(r => r.Name == name &&
            r.DeclaringType.FullName.StartsWith("System.Collections.Generic.Dictionary`2", StringComparison.Ordinal));
        Func<string, FieldReference> field = name => original.Select(i => i.Operand).OfType<FieldReference>().First(r => r.Name == name);
        var pickups = field("pickups");
        var fallback = field("fallback");
        var ammo = m.Module.GetType("AnWeapon").Fields.Single(x => x.Name == "ammoItem");
        var itemAt = new MethodReference("get_Item", call("IndexOf").Parameters[0].ParameterType, pickups.FieldType) { HasThis = true };
        itemAt.Parameters.Add(new ParameterDefinition(m.Module.TypeSystem.Int32));
        var b = new MethodBody(m) { InitLocals = true };
        Func<TypeReference, VariableDefinition> local = t => {
            var v = new VariableDefinition(t);
            b.Variables.Add(v);
            return v;
        };
        var saved = local(m.Module.TypeSystem.Int32);
        var index = local(m.Module.TypeSystem.Int32);
        var missing = local(m.Module.TypeSystem.Boolean);
        var pickup = local(m.Module.GetType("ItemPickup"));
        var weapons = local(dict("MoveNext").DeclaringType);
        var pair = local(call("get_Value").DeclaringType);
        var weapon = local(m.Module.GetType("AnWeapon"));
        var il = b.GetILProcessor();
        Action loadId = () => {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, call("GetComponent"));
            il.Emit(OpCodes.Ldfld, field("id"));
        };
        Action loadList = () => {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, pickups);
        };
        Action loadPickup = () => {
            loadList();
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Callvirt, itemAt);
            il.Emit(OpCodes.Stloc, pickup);
        };
        Action<IL> nextIndex = loop => {
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, index);
            il.Append(loop);
            il.Emit(OpCodes.Ldloc, index);
            loadList();
            il.Emit(OpCodes.Callvirt, call("get_Count"));
        };
        var useFallback = IL.Create(OpCodes.Ldarg_0);
        var done = IL.Create(OpCodes.Ret);
        loadId();
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Call, call("GetInt"));
        il.Emit(OpCodes.Stloc, saved);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fallback);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, call("SetActive"));
        il.Emit(OpCodes.Ldloc, saved);
        il.Emit(OpCodes.Ldc_I4, 1000);
        il.Emit(OpCodes.Beq, useFallback);

        // Restore a saved index, or disable all candidates before choosing a new one.
        var check = IL.Create(OpCodes.Nop);
        var visit = IL.Create(OpCodes.Nop);
        var valid = IL.Create(OpCodes.Ldloc, pickup);
        var advance = IL.Create(OpCodes.Nop);
        il.Emit(OpCodes.Br, check);
        il.Append(visit);
        loadPickup();
        il.Emit(OpCodes.Ldloc, pickup);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, call("op_Inequality"));
        il.Emit(OpCodes.Brtrue, valid);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, missing);
        il.Emit(OpCodes.Br, advance);
        il.Append(valid);
        il.Emit(OpCodes.Callvirt, call("get_gameObject"));
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, saved);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Callvirt, call("SetActive"));
        il.Append(advance);
        nextIndex(check);
        il.Emit(OpCodes.Blt, visit);
        il.Emit(OpCodes.Ldloc, saved);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Bne_Un, done);
        il.Emit(OpCodes.Ldloc, missing);
        il.Emit(OpCodes.Brtrue, done);

        var move = IL.Create(OpCodes.Ldloca, weapons);
        var exhausted = IL.Create(OpCodes.Ldloca, weapons);
        var search = IL.Create(OpCodes.Nop);
        var compare = IL.Create(OpCodes.Nop);
        var match = IL.Create(OpCodes.Ldloc, pickup);
        il.Emit(OpCodes.Ldsfld, field("allWeapons"));
        il.Emit(OpCodes.Callvirt, dict("GetEnumerator"));
        il.Emit(OpCodes.Stloc, weapons);
        il.Append(move);
        il.Emit(OpCodes.Call, dict("MoveNext"));
        il.Emit(OpCodes.Brfalse, exhausted);
        il.Emit(OpCodes.Ldloca, weapons);
        il.Emit(OpCodes.Call, dict("get_Current"));
        il.Emit(OpCodes.Stloc, pair);
        il.Emit(OpCodes.Ldloca, pair);
        il.Emit(OpCodes.Call, call("get_Value"));
        il.Emit(OpCodes.Stloc, weapon);
        il.Emit(OpCodes.Ldloc, weapon);
        il.Emit(OpCodes.Ldfld, field("parentItem"));
        il.Emit(OpCodes.Call, call("hasItem"));
        il.Emit(OpCodes.Brfalse, move);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, search);
        il.Append(compare);
        loadPickup();
        il.Emit(OpCodes.Ldloc, pickup);
        il.Emit(OpCodes.Ldfld, field("_item"));
        il.Emit(OpCodes.Ldloc, weapon);
        il.Emit(OpCodes.Ldfld, ammo);
        il.Emit(OpCodes.Call, call("op_Equality"));
        il.Emit(OpCodes.Brtrue, match);
        nextIndex(search);
        il.Emit(OpCodes.Blt, compare);
        il.Emit(OpCodes.Br, move);
        il.Append(match);
        il.Emit(OpCodes.Callvirt, call("get_gameObject"));
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, call("SetActive"));
        loadId();
        loadList();
        il.Emit(OpCodes.Ldloc, pickup);
        il.Emit(OpCodes.Callvirt, call("IndexOf"));
        il.Emit(OpCodes.Call, call("SetInt"));
        il.Emit(OpCodes.Ldloca, weapons);
        il.Emit(OpCodes.Call, dict("Dispose"));
        il.Emit(OpCodes.Br, done);
        il.Append(exhausted);
        il.Emit(OpCodes.Call, dict("Dispose"));
        loadId();
        il.Emit(OpCodes.Ldc_I4, 1000);
        il.Emit(OpCodes.Call, call("SetInt"));
        il.Append(useFallback);
        il.Emit(OpCodes.Ldfld, fallback);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, call("SetActive"));
        il.Append(done);
        m.Body = b;
    }
}
