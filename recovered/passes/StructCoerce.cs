// Fixes Rewind x64 IL struct/scalar/struct-slot type mismatches that are invalid C++ under dn2cpp:
// 1. Removes spurious `box <GenericParam>` right after `ldnull` (Rewind's generic `== null` pattern).
// 2. Retypes Int64 locals that exclusively store/load a single concrete struct type (e.g. UnityTouch::GetTouch).
// 3. Inserts bit-exact IL coercions (`initobj` + `sizeof` + `Math.Min` + `cpblk`) wherever a struct value
//    meets a scalar or different struct type on the evaluation stack.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class StructCoerce
{
    const string Tag = "STRUCTCOERCE";

    static readonly Dictionary<string, bool> StructCache = new Dictionary<string, bool>(StringComparer.Ordinal);

    static TypeReference StripModifiers(TypeReference tr)
    {
        while (tr is RequiredModifierType || tr is OptionalModifierType || tr is PinnedType)
            tr = ((TypeSpecification)tr).ElementType;
        return tr;
    }

    static bool IsStruct(TypeReference tr)
    {
        tr = StripModifiers(tr);
        if (tr == null || tr is GenericParameter || tr is ArrayType || tr is ByReferenceType || tr is PointerType)
            return false;
        if (tr.IsPrimitive) return false;
        switch (tr.MetadataType)
        {
            case MetadataType.Void:
            case MetadataType.Boolean:
            case MetadataType.Char:
            case MetadataType.SByte:
            case MetadataType.Byte:
            case MetadataType.Int16:
            case MetadataType.UInt16:
            case MetadataType.Int32:
            case MetadataType.UInt32:
            case MetadataType.Int64:
            case MetadataType.UInt64:
            case MetadataType.Single:
            case MetadataType.Double:
            case MetadataType.String:
            case MetadataType.Object:
            case MetadataType.IntPtr:
            case MetadataType.UIntPtr:
            case MetadataType.TypedByReference:
                return false;
        }
        TypeReference baseTr = tr is GenericInstanceType ? ((GenericInstanceType)tr).ElementType : tr;
        string key = baseTr.FullName;
        if (key == "System.RuntimeTypeHandle" || key == "System.RuntimeFieldHandle" || key == "System.RuntimeMethodHandle")
            return false;
        bool cached;
        if (StructCache.TryGetValue(key, out cached)) return cached;

        bool result = baseTr.IsValueType;
        try
        {
            TypeDefinition td = baseTr.Resolve();
            if (td != null)
                result = td.IsValueType && !td.IsEnum;
        }
        catch
        {
            // Keep baseTr.IsValueType fallback if assembly cannot be resolved.
        }
        StructCache[key] = result;
        return result;
    }

    static bool IsEnum(TypeReference tr)
    {
        tr = StripModifiers(tr);
        if (tr == null || tr.IsPrimitive || !tr.IsValueType || tr is GenericParameter) return false;
        TypeReference baseTr = tr is GenericInstanceType ? ((GenericInstanceType)tr).ElementType : tr;
        try
        {
            TypeDefinition td = baseTr.Resolve();
            return td != null && td.IsEnum;
        }
        catch { return false; }
    }

    static bool IsRefType(TypeReference tr)
    {
        tr = StripModifiers(tr);
        if (tr == null) return false;
        if (tr is GenericParameter || tr is ByReferenceType || tr is PointerType) return false;
        if (tr is ArrayType) return true;
        if (tr.MetadataType == MetadataType.String || tr.MetadataType == MetadataType.Object) return true;
        if (tr.IsPrimitive || tr.IsValueType) return false;
        return !IsStruct(tr) && !IsEnum(tr);
    }

    static bool IsNarrowInt(TypeReference tr)
    {
        tr = StripModifiers(tr);
        if (tr == null) return false;
        switch (tr.MetadataType)
        {
            case MetadataType.Boolean:
            case MetadataType.Char:
            case MetadataType.SByte:
            case MetadataType.Byte:
            case MetadataType.Int16:
            case MetadataType.UInt16:
            case MetadataType.Int32:
            case MetadataType.UInt32:
                return true;
        }
        return IsEnum(tr);
    }

    static bool IsFloat(TypeReference tr)
    {
        tr = StripModifiers(tr);
        return tr != null && (tr.MetadataType == MetadataType.Single || tr.MetadataType == MetadataType.Double);
    }

    static bool NeedsBitCoerce(TypeReference src, TypeReference dst)
    {
        src = StripModifiers(src);
        dst = StripModifiers(dst);
        if (src == null || dst == null) return false;
        if (src.FullName == dst.FullName) return false;
        if (src is GenericParameter || dst is GenericParameter ||
            src is ByReferenceType || dst is ByReferenceType ||
            src is PointerType || dst is PointerType)
            return false;
        // Same open generic struct instantiated with equivalent args (e.g. !0 vs T): never coerce.
        var sg = src as GenericInstanceType;
        var dg = dst as GenericInstanceType;
        if (sg != null && dg != null && sg.ElementType.FullName == dg.ElementType.FullName)
            return false;
        bool ss = IsStruct(src);
        bool ds = IsStruct(dst);
        if (ss || ds) return true;
        // C++ forbids direct casts between float/double and pointer/reference types.
        if ((IsFloat(src) && IsRefType(dst)) || (IsRefType(src) && IsFloat(dst)))
            return true;
        return false;
    }

    static bool NeedsPtrToIntWiden(TypeReference src, TypeReference dst)
    {
        return IsRefType(src) && IsNarrowInt(dst);
    }

    static TypeReference Substitute(TypeReference tr, GenericInstanceType declGit, GenericInstanceMethod gim)
    {
        if (tr == null) return null;
        var gp = tr as GenericParameter;
        if (gp != null)
        {
            if (gp.Type == GenericParameterType.Type && declGit != null && gp.Position < declGit.GenericArguments.Count)
                return declGit.GenericArguments[gp.Position];
            if (gp.Type == GenericParameterType.Method && gim != null && gp.Position < gim.GenericArguments.Count)
                return gim.GenericArguments[gp.Position];
            return tr;
        }
        var git = tr as GenericInstanceType;
        if (git != null)
        {
            bool any = false;
            var args = new TypeReference[git.GenericArguments.Count];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = Substitute(git.GenericArguments[i], declGit, gim);
                if (args[i] != git.GenericArguments[i]) any = true;
            }
            if (!any) return tr;
            var copy = new GenericInstanceType(git.ElementType);
            foreach (var a in args) copy.GenericArguments.Add(a);
            return copy;
        }
        var at = tr as ArrayType;
        if (at != null)
        {
            TypeReference e = Substitute(at.ElementType, declGit, gim);
            return e == at.ElementType ? tr : new ArrayType(e, at.Rank);
        }
        var br = tr as ByReferenceType;
        if (br != null)
        {
            TypeReference e = Substitute(br.ElementType, declGit, gim);
            return e == br.ElementType ? tr : new ByReferenceType(e);
        }
        var pt = tr as PointerType;
        if (pt != null)
        {
            TypeReference e = Substitute(pt.ElementType, declGit, gim);
            return e == pt.ElementType ? tr : new PointerType(e);
        }
        return tr;
    }

    static VariableDefinition GetStloc(MethodBody body, Instruction ins)
    {
        switch (ins.OpCode.Code)
        {
            case Code.Stloc_0: return body.Variables[0];
            case Code.Stloc_1: return body.Variables[1];
            case Code.Stloc_2: return body.Variables[2];
            case Code.Stloc_3: return body.Variables[3];
            case Code.Stloc: case Code.Stloc_S: return (VariableDefinition)ins.Operand;
        }
        return null;
    }

    static VariableDefinition GetLdloc(MethodBody body, Instruction ins)
    {
        switch (ins.OpCode.Code)
        {
            case Code.Ldloc_0: return body.Variables[0];
            case Code.Ldloc_1: return body.Variables[1];
            case Code.Ldloc_2: return body.Variables[2];
            case Code.Ldloc_3: return body.Variables[3];
            case Code.Ldloc: case Code.Ldloc_S: return (VariableDefinition)ins.Operand;
        }
        return null;
    }

    static ParameterDefinition GetArg(MethodDefinition m, Instruction ins, out bool isThis)
    {
        isThis = false;
        int n;
        switch (ins.OpCode.Code)
        {
            case Code.Ldarg_0: n = 0; break;
            case Code.Ldarg_1: n = 1; break;
            case Code.Ldarg_2: n = 2; break;
            case Code.Ldarg_3: n = 3; break;
            case Code.Ldarg: case Code.Ldarg_S: case Code.Ldarga: case Code.Ldarga_S:
            case Code.Starg: case Code.Starg_S:
                var pd = ins.Operand as ParameterDefinition;
                if (pd == null) { isThis = true; return null; }
                return pd;
            default: return null;
        }
        if (m.HasThis)
        {
            if (n == 0) { isThis = true; return null; }
            n--;
        }
        return n >= 0 && n < m.Parameters.Count ? m.Parameters[n] : null;
    }

    static TypeReference ThisType(MethodDefinition m)
    {
        TypeDefinition dt = m.DeclaringType;
        TypeReference self = dt;
        if (dt.HasGenericParameters)
        {
            var git = new GenericInstanceType(dt);
            foreach (var gp in dt.GenericParameters) git.GenericArguments.Add(gp);
            self = git;
        }
        return dt.IsValueType ? (TypeReference)new ByReferenceType(self) : self;
    }

    static HashSet<Instruction> CollectTargets(MethodBody body)
    {
        var targets = new HashSet<Instruction>();
        foreach (Instruction ins in body.Instructions)
        {
            var t = ins.Operand as Instruction;
            if (t != null) targets.Add(t);
            var arr = ins.Operand as Instruction[];
            if (arr != null) foreach (var x in arr) if (x != null) targets.Add(x);
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart != null) targets.Add(eh.TryStart);
            if (eh.TryEnd != null) targets.Add(eh.TryEnd);
            if (eh.HandlerStart != null) targets.Add(eh.HandlerStart);
            if (eh.HandlerEnd != null) targets.Add(eh.HandlerEnd);
            if (eh.FilterStart != null) targets.Add(eh.FilterStart);
        }
        return targets;
    }

    static void RedirectTargets(MethodBody body, Instruction oldTarget, Instruction newTarget)
    {
        foreach (Instruction ins in body.Instructions)
        {
            if (ins.Operand == oldTarget) ins.Operand = newTarget;
            var arr = ins.Operand as Instruction[];
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                    if (arr[i] == oldTarget) arr[i] = newTarget;
            }
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart == oldTarget) eh.TryStart = newTarget;
            if (eh.TryEnd == oldTarget) eh.TryEnd = newTarget;
            if (eh.HandlerStart == oldTarget) eh.HandlerStart = newTarget;
            if (eh.HandlerEnd == oldTarget) eh.HandlerEnd = newTarget;
            if (eh.FilterStart == oldTarget) eh.FilterStart = newTarget;
        }
    }

    static bool IsBranchOrSwitch(OpCode op)
    {
        return op.FlowControl == FlowControl.Branch || op.FlowControl == FlowControl.Cond_Branch;
    }

    // Abstract stack simulation: returns entry stack types for each instruction index.
    static TypeReference[][] AnalyzeStacks(MethodDefinition method)
    {
        MethodBody body = method.Body;
        var insns = body.Instructions;
        int count = insns.Count;
        var idxOf = new Dictionary<Instruction, int>(count);
        for (int i = 0; i < count; i++) idxOf[insns[i]] = i;

        var entry = new TypeReference[count][];
        var work = new Queue<int>();

        Action<int, List<TypeReference>> enqueue = (idx, st) =>
        {
            if (idx < 0 || idx >= count) return;
            if (entry[idx] == null)
            {
                entry[idx] = st.ToArray();
                work.Enqueue(idx);
            }
        };

        enqueue(0, new List<TypeReference>());
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.HandlerStart != null && idxOf.ContainsKey(eh.HandlerStart))
            {
                var hs = new List<TypeReference>();
                if (eh.HandlerType == ExceptionHandlerType.Catch)
                    hs.Add(eh.CatchType ?? method.Module.TypeSystem.Object);
                else if (eh.HandlerType == ExceptionHandlerType.Filter)
                    hs.Add(method.Module.TypeSystem.Object);
                enqueue(idxOf[eh.HandlerStart], hs);
            }
            if (eh.FilterStart != null && idxOf.ContainsKey(eh.FilterStart))
            {
                var fs = new List<TypeReference> { method.Module.TypeSystem.Object };
                enqueue(idxOf[eh.FilterStart], fs);
            }
        }

        while (work.Count > 0)
        {
            int i = work.Dequeue();
            var st = new List<TypeReference>(entry[i]);
            Instruction ins = insns[i];
            StepStack(method, ins, st);

            FlowControl fc = ins.OpCode.FlowControl;
            if (fc == FlowControl.Branch)
            {
                var tgt = ins.Operand as Instruction;
                if (tgt != null && idxOf.ContainsKey(tgt))
                    enqueue(idxOf[tgt], ins.OpCode.Code == Code.Leave || ins.OpCode.Code == Code.Leave_S ? new List<TypeReference>() : st);
            }
            else if (fc == FlowControl.Cond_Branch)
            {
                if (ins.Operand is Instruction)
                {
                    int ti;
                    if (idxOf.TryGetValue((Instruction)ins.Operand, out ti)) enqueue(ti, st);
                }
                else if (ins.Operand is Instruction[])
                {
                    foreach (var tgt in (Instruction[])ins.Operand)
                    {
                        int ti;
                        if (tgt != null && idxOf.TryGetValue(tgt, out ti)) enqueue(ti, st);
                    }
                }
                if (i + 1 < count) enqueue(i + 1, st);
            }
            else if (fc == FlowControl.Next || fc == FlowControl.Call || fc == FlowControl.Meta || fc == FlowControl.Break)
            {
                if (i + 1 < count) enqueue(i + 1, st);
            }
        }
        return entry;
    }

    static void PopN(List<TypeReference> st, int n)
    {
        for (int k = 0; k < n && st.Count > 0; k++) st.RemoveAt(st.Count - 1);
    }

    static void StepStack(MethodDefinition method, Instruction ins, List<TypeReference> st)
    {
        ModuleDefinition mod = method.Module;
        Code code = ins.OpCode.Code;
        switch (code)
        {
            case Code.Nop: case Code.Break: case Code.Tail: case Code.Volatile:
            case Code.Unaligned: case Code.Readonly: case Code.Constrained:
                return;
            case Code.Dup:
                st.Add(st.Count > 0 ? st[st.Count - 1] : null);
                return;
            case Code.Pop:
                PopN(st, 1);
                return;
            case Code.Ldnull:
                st.Add(mod.TypeSystem.Object);
                return;
            case Code.Ldc_I4_M1: case Code.Ldc_I4_0: case Code.Ldc_I4_1: case Code.Ldc_I4_2:
            case Code.Ldc_I4_3: case Code.Ldc_I4_4: case Code.Ldc_I4_5: case Code.Ldc_I4_6:
            case Code.Ldc_I4_7: case Code.Ldc_I4_8: case Code.Ldc_I4_S: case Code.Ldc_I4:
                st.Add(mod.TypeSystem.Int32);
                return;
            case Code.Ldc_I8:
                st.Add(mod.TypeSystem.Int64);
                return;
            case Code.Ldc_R4:
                st.Add(mod.TypeSystem.Single);
                return;
            case Code.Ldc_R8:
                st.Add(mod.TypeSystem.Double);
                return;
            case Code.Ldstr:
                st.Add(mod.TypeSystem.String);
                return;
            case Code.Ldarg_0: case Code.Ldarg_1: case Code.Ldarg_2: case Code.Ldarg_3:
            case Code.Ldarg_S: case Code.Ldarg:
            {
                bool isThis;
                ParameterDefinition pd = GetArg(method, ins, out isThis);
                st.Add(isThis ? ThisType(method) : (pd != null ? pd.ParameterType : null));
                return;
            }
            case Code.Ldarga: case Code.Ldarga_S:
            {
                bool isThis;
                ParameterDefinition pd = GetArg(method, ins, out isThis);
                TypeReference t = isThis ? ThisType(method) : (pd != null ? pd.ParameterType : mod.TypeSystem.Object);
                st.Add(t is ByReferenceType ? t : new ByReferenceType(t));
                return;
            }
            case Code.Starg: case Code.Starg_S:
                PopN(st, 1);
                return;
            case Code.Ldloc_0: case Code.Ldloc_1: case Code.Ldloc_2: case Code.Ldloc_3:
            case Code.Ldloc_S: case Code.Ldloc:
                st.Add(GetLdloc(method.Body, ins).VariableType);
                return;
            case Code.Ldloca: case Code.Ldloca_S:
                st.Add(new ByReferenceType(((VariableDefinition)ins.Operand).VariableType));
                return;
            case Code.Stloc_0: case Code.Stloc_1: case Code.Stloc_2: case Code.Stloc_3:
            case Code.Stloc_S: case Code.Stloc:
                PopN(st, 1);
                return;
            case Code.Ldfld:
            {
                PopN(st, 1);
                var fr = (FieldReference)ins.Operand;
                st.Add(Substitute(fr.FieldType, fr.DeclaringType as GenericInstanceType, null));
                return;
            }
            case Code.Ldflda:
            {
                PopN(st, 1);
                var fr = (FieldReference)ins.Operand;
                st.Add(new ByReferenceType(Substitute(fr.FieldType, fr.DeclaringType as GenericInstanceType, null)));
                return;
            }
            case Code.Ldsfld:
            {
                var fr = (FieldReference)ins.Operand;
                st.Add(Substitute(fr.FieldType, fr.DeclaringType as GenericInstanceType, null));
                return;
            }
            case Code.Ldsflda:
            {
                var fr = (FieldReference)ins.Operand;
                st.Add(new ByReferenceType(Substitute(fr.FieldType, fr.DeclaringType as GenericInstanceType, null)));
                return;
            }
            case Code.Stfld:
                PopN(st, 2);
                return;
            case Code.Stsfld:
                PopN(st, 1);
                return;
            case Code.Ldobj:
                PopN(st, 1);
                st.Add((TypeReference)ins.Operand);
                return;
            case Code.Stobj:
                PopN(st, 2);
                return;
            case Code.Initobj:
                PopN(st, 1);
                return;
            case Code.Cpobj:
                PopN(st, 2);
                return;
            case Code.Cpblk: case Code.Initblk:
                PopN(st, 3);
                return;
            case Code.Ldind_I1: case Code.Ldind_U1: case Code.Ldind_I2: case Code.Ldind_U2:
            case Code.Ldind_I4: case Code.Ldind_U4:
                PopN(st, 1); st.Add(mod.TypeSystem.Int32); return;
            case Code.Ldind_I8:
                PopN(st, 1); st.Add(mod.TypeSystem.Int64); return;
            case Code.Ldind_I:
                PopN(st, 1); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Ldind_R4:
                PopN(st, 1); st.Add(mod.TypeSystem.Single); return;
            case Code.Ldind_R8:
                PopN(st, 1); st.Add(mod.TypeSystem.Double); return;
            case Code.Ldind_Ref:
            {
                TypeReference top = st.Count > 0 ? st[st.Count - 1] : null;
                PopN(st, 1);
                var br = top as ByReferenceType;
                st.Add(br != null ? br.ElementType : mod.TypeSystem.Object);
                return;
            }
            case Code.Stind_I1: case Code.Stind_I2: case Code.Stind_I4: case Code.Stind_I8:
            case Code.Stind_I: case Code.Stind_R4: case Code.Stind_R8: case Code.Stind_Ref:
                PopN(st, 2); return;
            case Code.Newarr:
                PopN(st, 1); st.Add(new ArrayType((TypeReference)ins.Operand)); return;
            case Code.Ldlen:
                PopN(st, 1); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Ldelema:
                PopN(st, 2); st.Add(new ByReferenceType((TypeReference)ins.Operand)); return;
            case Code.Ldelem_Any:
                PopN(st, 2); st.Add((TypeReference)ins.Operand); return;
            case Code.Ldelem_I1: case Code.Ldelem_U1: case Code.Ldelem_I2: case Code.Ldelem_U2:
            case Code.Ldelem_I4: case Code.Ldelem_U4:
                PopN(st, 2); st.Add(mod.TypeSystem.Int32); return;
            case Code.Ldelem_I8:
                PopN(st, 2); st.Add(mod.TypeSystem.Int64); return;
            case Code.Ldelem_I:
                PopN(st, 2); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Ldelem_R4:
                PopN(st, 2); st.Add(mod.TypeSystem.Single); return;
            case Code.Ldelem_R8:
                PopN(st, 2); st.Add(mod.TypeSystem.Double); return;
            case Code.Ldelem_Ref:
            {
                TypeReference arrT = st.Count >= 2 ? st[st.Count - 2] : null;
                PopN(st, 2);
                var at = arrT as ArrayType;
                st.Add(at != null ? at.ElementType : mod.TypeSystem.Object);
                return;
            }
            case Code.Stelem_Any: case Code.Stelem_I1: case Code.Stelem_I2: case Code.Stelem_I4:
            case Code.Stelem_I8: case Code.Stelem_I: case Code.Stelem_R4: case Code.Stelem_R8:
            case Code.Stelem_Ref:
                PopN(st, 3); return;
            case Code.Box:
                PopN(st, 1); st.Add(mod.TypeSystem.Object); return;
            case Code.Unbox:
                PopN(st, 1); st.Add(new ByReferenceType((TypeReference)ins.Operand)); return;
            case Code.Unbox_Any:
                PopN(st, 1); st.Add((TypeReference)ins.Operand); return;
            case Code.Castclass: case Code.Isinst:
            {
                var tr = (TypeReference)ins.Operand;
                PopN(st, 1);
                st.Add((tr != null && (tr.IsValueType || IsStruct(tr))) ? mod.TypeSystem.Object : tr);
                return;
            }
            case Code.Ldtoken:
            {
                string hName = ins.Operand is FieldReference ? "RuntimeFieldHandle"
                    : ins.Operand is MethodReference ? "RuntimeMethodHandle"
                    : "RuntimeTypeHandle";
                st.Add(new TypeReference("System", hName, mod, mod.TypeSystem.CoreLibrary) { IsValueType = true });
                return;
            }
            case Code.Ldftn:
                st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Ldvirtftn:
                PopN(st, 1); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Sizeof:
                st.Add(mod.TypeSystem.Int32); return;
            case Code.Localloc:
                PopN(st, 1); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Mkrefany:
                PopN(st, 1); st.Add(mod.TypeSystem.TypedReference); return;
            case Code.Refanyval:
                PopN(st, 1); st.Add(new ByReferenceType((TypeReference)ins.Operand)); return;
            case Code.Refanytype:
                PopN(st, 1); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Arglist:
                st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Conv_I1: case Code.Conv_U1: case Code.Conv_I2: case Code.Conv_U2:
            case Code.Conv_I4: case Code.Conv_U4:
            case Code.Conv_Ovf_I1: case Code.Conv_Ovf_U1: case Code.Conv_Ovf_I2: case Code.Conv_Ovf_U2:
            case Code.Conv_Ovf_I4: case Code.Conv_Ovf_U4:
            case Code.Conv_Ovf_I1_Un: case Code.Conv_Ovf_U1_Un: case Code.Conv_Ovf_I2_Un: case Code.Conv_Ovf_U2_Un:
            case Code.Conv_Ovf_I4_Un: case Code.Conv_Ovf_U4_Un:
                PopN(st, 1); st.Add(mod.TypeSystem.Int32); return;
            case Code.Conv_I8: case Code.Conv_U8:
            case Code.Conv_Ovf_I8: case Code.Conv_Ovf_U8:
            case Code.Conv_Ovf_I8_Un: case Code.Conv_Ovf_U8_Un:
                PopN(st, 1); st.Add(mod.TypeSystem.Int64); return;
            case Code.Conv_I: case Code.Conv_U:
            case Code.Conv_Ovf_I: case Code.Conv_Ovf_U:
            case Code.Conv_Ovf_I_Un: case Code.Conv_Ovf_U_Un:
                PopN(st, 1); st.Add(mod.TypeSystem.IntPtr); return;
            case Code.Conv_R4:
                PopN(st, 1); st.Add(mod.TypeSystem.Single); return;
            case Code.Conv_R8: case Code.Conv_R_Un:
                PopN(st, 1); st.Add(mod.TypeSystem.Double); return;
            case Code.Neg: case Code.Not:
            {
                TypeReference top = st.Count > 0 ? st[st.Count - 1] : mod.TypeSystem.Int32;
                PopN(st, 1); st.Add(top); return;
            }
            case Code.Add: case Code.Add_Ovf: case Code.Add_Ovf_Un:
            case Code.Sub: case Code.Sub_Ovf: case Code.Sub_Ovf_Un:
            case Code.Mul: case Code.Mul_Ovf: case Code.Mul_Ovf_Un:
            case Code.Div: case Code.Div_Un: case Code.Rem: case Code.Rem_Un:
            case Code.And: case Code.Or: case Code.Xor:
            {
                TypeReference rhs = st.Count >= 1 ? st[st.Count - 1] : null;
                TypeReference lhs = st.Count >= 2 ? st[st.Count - 2] : null;
                PopN(st, 2);
                if (lhs != null && (lhs.MetadataType == MetadataType.Int64 || lhs.MetadataType == MetadataType.UInt64 ||
                    lhs.MetadataType == MetadataType.Double || lhs.MetadataType == MetadataType.Single ||
                    lhs.MetadataType == MetadataType.IntPtr || lhs is ByReferenceType || lhs is PointerType))
                    st.Add(lhs);
                else if (rhs != null && (rhs.MetadataType == MetadataType.Int64 || rhs.MetadataType == MetadataType.UInt64 ||
                    rhs.MetadataType == MetadataType.Double || rhs.MetadataType == MetadataType.Single))
                    st.Add(rhs);
                else
                    st.Add(mod.TypeSystem.Int32);
                return;
            }
            case Code.Shl: case Code.Shr: case Code.Shr_Un:
            {
                TypeReference lhs = st.Count >= 2 ? st[st.Count - 2] : mod.TypeSystem.Int32;
                PopN(st, 2);
                if (lhs != null && (lhs.MetadataType == MetadataType.Int64 || lhs.MetadataType == MetadataType.UInt64))
                    st.Add(lhs);
                else
                    st.Add(mod.TypeSystem.Int32);
                return;
            }
            case Code.Ceq: case Code.Cgt: case Code.Cgt_Un: case Code.Clt: case Code.Clt_Un:
                PopN(st, 2); st.Add(mod.TypeSystem.Int32); return;
            case Code.Ckfinite:
                return;
            case Code.Br: case Code.Br_S: case Code.Leave: case Code.Leave_S:
            case Code.Endfinally: case Code.Rethrow:
                return;
            case Code.Brfalse: case Code.Brfalse_S: case Code.Brtrue: case Code.Brtrue_S:
            case Code.Switch: case Code.Throw: case Code.Endfilter:
                PopN(st, 1); return;
            case Code.Beq: case Code.Beq_S: case Code.Bne_Un: case Code.Bne_Un_S:
            case Code.Bge: case Code.Bge_S: case Code.Bge_Un: case Code.Bge_Un_S:
            case Code.Bgt: case Code.Bgt_S: case Code.Bgt_Un: case Code.Bgt_Un_S:
            case Code.Ble: case Code.Ble_S: case Code.Ble_Un: case Code.Ble_Un_S:
            case Code.Blt: case Code.Blt_S: case Code.Blt_Un: case Code.Blt_Un_S:
                PopN(st, 2); return;
            case Code.Ret:
                if (method.ReturnType.MetadataType != MetadataType.Void) PopN(st, 1);
                return;
            case Code.Call: case Code.Callvirt:
            {
                var mr = (MethodReference)ins.Operand;
                PopN(st, mr.Parameters.Count + (mr.HasThis ? 1 : 0));
                if (mr.ReturnType.MetadataType != MetadataType.Void)
                    st.Add(Substitute(mr.ReturnType, mr.DeclaringType as GenericInstanceType, mr as GenericInstanceMethod));
                return;
            }
            case Code.Newobj:
            {
                var mr = (MethodReference)ins.Operand;
                PopN(st, mr.Parameters.Count);
                st.Add(mr.DeclaringType);
                return;
            }
            case Code.Calli:
            {
                var cs = (CallSite)ins.Operand;
                PopN(st, cs.Parameters.Count + (cs.HasThis ? 1 : 0) + 1);
                if (cs.ReturnType.MetadataType != MetadataType.Void) st.Add(cs.ReturnType);
                return;
            }
        }
    }

    static bool IsScalarOp(Code c)
    {
        switch (c)
        {
            case Code.Add: case Code.Sub: case Code.Mul: case Code.Div: case Code.Div_Un:
            case Code.Rem: case Code.Rem_Un: case Code.And: case Code.Or: case Code.Xor:
            case Code.Shl: case Code.Shr: case Code.Shr_Un:
            case Code.Ceq: case Code.Cgt: case Code.Cgt_Un: case Code.Clt: case Code.Clt_Un:
            case Code.Conv_I1: case Code.Conv_U1: case Code.Conv_I2: case Code.Conv_U2:
            case Code.Conv_I4: case Code.Conv_U4: case Code.Conv_I8: case Code.Conv_U8:
            case Code.Conv_R4: case Code.Conv_R8: case Code.Conv_I: case Code.Conv_U:
            case Code.Brfalse: case Code.Brfalse_S: case Code.Brtrue: case Code.Brtrue_S:
            case Code.Beq: case Code.Beq_S: case Code.Bne_Un: case Code.Bne_Un_S:
                return true;
        }
        return false;
    }

    static int RetypeSingleStructInt64Locals(MethodDefinition method, TypeReference[][] stacks)
    {
        MethodBody body = method.Body;
        var insns = body.Instructions;
        int n = 0;

        for (int vi = 0; vi < body.Variables.Count; vi++)
        {
            VariableDefinition v = body.Variables[vi];
            if (v.VariableType.MetadataType != MetadataType.Int64) continue;

            TypeReference uniqueStruct = null;
            bool ok = true;
            bool anyStore = false;

            for (int i = 0; i < insns.Count && ok; i++)
            {
                Instruction ins = insns[i];
                if ((ins.OpCode.Code == Code.Ldloca || ins.OpCode.Code == Code.Ldloca_S) && ins.Operand == v)
                {
                    ok = false; break;
                }
                if (GetStloc(body, ins) == v)
                {
                    var st = stacks[i];
                    if (st == null || st.Length == 0) { ok = false; break; }
                    TypeReference pushed = st[st.Length - 1];
                    if (!IsStruct(pushed)) { ok = false; break; }
                    if (uniqueStruct == null) uniqueStruct = pushed;
                    else if (uniqueStruct.FullName != pushed.FullName) { ok = false; break; }
                    anyStore = true;
                }
                if (GetLdloc(body, ins) == v && i + 1 < insns.Count)
                {
                    if (IsScalarOp(insns[i + 1].OpCode.Code)) { ok = false; break; }
                }
            }

            if (ok && anyStore && uniqueStruct != null)
            {
                v.VariableType = uniqueStruct;
                n++;
            }
        }
        return n;
    }

    // Rewind sometimes reuses a 32-bit integer/enum/bool local slot to hold a 64-bit reference
    // pointer (e.g. caught Exception or reused register across paths). Emitting `conv.i` before
    // storing into a 32-bit local truncates the 64-bit pointer and causes 0xc0000005 crashes when
    // the local is later dereferenced. Widen such locals (when never addressed via ldloca) to
    // System.Object (if only ref types are stored) or System.IntPtr (64-bit, if mixed int + ref).
    static int WidenRefAliasedNarrowLocals(MethodDefinition method, TypeReference[][] stacks, List<string> log)
    {
        MethodBody body = method.Body;
        var insns = body.Instructions;
        int n = 0;

        for (int vi = 0; vi < body.Variables.Count; vi++)
        {
            VariableDefinition v = body.Variables[vi];
            if (!IsNarrowInt(v.VariableType)) continue;

            bool anyRefStore = false;
            bool anyNonRefStore = false;
            bool hasAddr = false;

            for (int i = 0; i < insns.Count; i++)
            {
                Instruction ins = insns[i];
                if ((ins.OpCode.Code == Code.Ldloca || ins.OpCode.Code == Code.Ldloca_S) && ins.Operand == v)
                {
                    hasAddr = true;
                    break;
                }
                if (GetStloc(body, ins) == v)
                {
                    var st = stacks[i];
                    if (st == null || st.Length == 0) { anyNonRefStore = true; continue; }
                    TypeReference pushed = st[st.Length - 1];
                    if (IsRefType(pushed)) anyRefStore = true;
                    else anyNonRefStore = true;
                }
            }

            if (!hasAddr && anyRefStore)
            {
                TypeReference orig = v.VariableType;
                v.VariableType = anyNonRefStore
                    ? method.Module.TypeSystem.IntPtr
                    : method.Module.TypeSystem.Object;
                log.Add(Tag + " " + Repairs.Engine.Name(method) + ": widened V" + vi + " (" + orig.FullName + " -> " + v.VariableType.FullName + ") to prevent 64-bit pointer truncation");
                n++;
            }
        }
        return n;
    }

    static int? PrecedingConstInt(Instruction ins)
    {
        Instruction p = ins.Previous;
        if (p == null) return null;
        switch (p.OpCode.Code)
        {
            case Code.Ldc_I4_0: return 0;
            case Code.Ldc_I4_1: return 1;
            case Code.Ldc_I4_2: return 2;
            case Code.Ldc_I4_3: return 3;
            case Code.Ldc_I4_4: return 4;
            case Code.Ldc_I4_5: return 5;
            case Code.Ldc_I4_6: return 6;
            case Code.Ldc_I4_7: return 7;
            case Code.Ldc_I4_8: return 8;
            case Code.Ldc_I4_S: return Convert.ToInt32(p.Operand);
            case Code.Ldc_I4: return (int)p.Operand;
        }
        return null;
    }

    struct CoerceSite
    {
        public Instruction Target;
        public TypeReference[] ActualArgs;   // ordered bottom-to-top for the consumed arguments (len = PopCount)
        public TypeReference[] WantArgs;     // null slot = no coercion needed
    }

    public static int Run(ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var mathType = new TypeReference("System", "Math", module, module.TypeSystem.CoreLibrary);
        var mathMin = new MethodReference("Min", module.TypeSystem.Int32, mathType) { HasThis = false };
        mathMin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        mathMin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        int total = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types).ToArray())
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                MethodBody body = method.Body;
                var insns = body.Instructions;
                bool touched = false;

                // Step A: strip spurious `box <GenericParam>` right after `ldnull`.
                HashSet<Instruction> branchTargets = null;
                for (int i = 0; i + 1 < insns.Count; i++)
                {
                    if (insns[i].OpCode.Code == Code.Ldnull &&
                        insns[i + 1].OpCode.Code == Code.Box &&
                        insns[i + 1].Operand is GenericParameter)
                    {
                        if (branchTargets == null) branchTargets = CollectTargets(body);
                        if (!branchTargets.Contains(insns[i + 1]))
                        {
                            insns[i + 1].OpCode = OpCodes.Nop;
                            insns[i + 1].Operand = null;
                            touched = true;
                            total++;
                        }
                    }
                }

                // Step B: retype single-struct Int64 locals losslessly (e.g. UnityTouch::GetTouch).
                TypeReference[][] stacks = AnalyzeStacks(method);
                int retyped = RetypeSingleStructInt64Locals(method, stacks);
                if (retyped > 0)
                {
                    touched = true;
                    total += retyped;
                    stacks = AnalyzeStacks(method);
                }

                // Step B2: widen narrow-int/enum/bool locals that receive 64-bit reference stores.
                int widened = WidenRefAliasedNarrowLocals(method, stacks, log);
                if (widened > 0)
                {
                    touched = true;
                    total += widened;
                    stacks = AnalyzeStacks(method);
                }

                // Step C: find all stack-slot struct/scalar/struct-A->struct-B mismatches.
                var sites = new List<CoerceSite>();
                for (int i = 0; i < insns.Count; i++)
                {
                    TypeReference[] st = stacks[i];
                    if (st == null || st.Length == 0) continue;
                    Instruction ins = insns[i];
                    Code code = ins.OpCode.Code;

                    if (code == Code.Stloc_0 || code == Code.Stloc_1 || code == Code.Stloc_2 ||
                        code == Code.Stloc_3 || code == Code.Stloc_S || code == Code.Stloc)
                    {
                        VariableDefinition v = GetStloc(body, ins);
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, v.VariableType) || NeedsPtrToIntWiden(actual, v.VariableType))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { v.VariableType } });
                    }
                    else if (code == Code.Ret && method.ReturnType.MetadataType != MetadataType.Void)
                    {
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, method.ReturnType) || NeedsPtrToIntWiden(actual, method.ReturnType))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { method.ReturnType } });
                    }
                    else if (code == Code.Throw)
                    {
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, module.TypeSystem.Object))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { module.TypeSystem.Object } });
                    }
                    else if (code == Code.Stfld && st.Length >= 2)
                    {
                        var fr = (FieldReference)ins.Operand;
                        TypeReference want = Substitute(fr.FieldType, fr.DeclaringType as GenericInstanceType, null);
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if (code == Code.Stsfld)
                    {
                        var fr = (FieldReference)ins.Operand;
                        TypeReference want = Substitute(fr.FieldType, fr.DeclaringType as GenericInstanceType, null);
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if (code == Code.Stobj && st.Length >= 2)
                    {
                        var want = (TypeReference)ins.Operand;
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if (code == Code.Stelem_Any && st.Length >= 3)
                    {
                        var want = (TypeReference)ins.Operand;
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if ((code == Code.Stind_I1 || code == Code.Stind_I2 || code == Code.Stind_I4 ||
                              code == Code.Stind_I8 || code == Code.Stind_I || code == Code.Stind_R4 || code == Code.Stind_R8) && st.Length >= 2)
                    {
                        TypeReference actual = st[st.Length - 1];
                        TypeReference want = code == Code.Stind_I8 ? module.TypeSystem.Int64
                            : code == Code.Stind_I ? module.TypeSystem.IntPtr
                            : code == Code.Stind_R4 ? module.TypeSystem.Single
                            : code == Code.Stind_R8 ? module.TypeSystem.Double
                            : module.TypeSystem.Int32;
                        if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if (code == Code.Conv_I1 || code == Code.Conv_U1 || code == Code.Conv_I2 || code == Code.Conv_U2 ||
                             code == Code.Conv_I4 || code == Code.Conv_U4 || code == Code.Conv_I8 || code == Code.Conv_U8 ||
                             code == Code.Conv_I || code == Code.Conv_U || code == Code.Conv_R4 || code == Code.Conv_R8)
                    {
                        TypeReference actual = st[st.Length - 1];
                        TypeReference want = (code == Code.Conv_I8 || code == Code.Conv_U8 || code == Code.Conv_I || code == Code.Conv_U)
                            ? module.TypeSystem.Int64
                            : (code == Code.Conv_R4 ? module.TypeSystem.Single
                                : (code == Code.Conv_R8 ? module.TypeSystem.Double : module.TypeSystem.Int32));
                        if (IsStruct(actual) || (IsRefType(actual) && IsNarrowInt(want)) || (IsRefType(actual) && IsFloat(want)))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if ((code == Code.Shr || code == Code.Shr_Un || code == Code.Shl ||
                              code == Code.And || code == Code.Or || code == Code.Xor ||
                              code == Code.Add || code == Code.Sub || code == Code.Mul ||
                              code == Code.Ceq || code == Code.Cgt || code == Code.Cgt_Un ||
                              code == Code.Clt || code == Code.Clt_Un) && st.Length >= 2)
                    {
                        TypeReference lhs = st[st.Length - 2];
                        TypeReference rhs = st[st.Length - 1];
                        bool isCmp = code == Code.Ceq || code == Code.Cgt || code == Code.Cgt_Un || code == Code.Clt || code == Code.Clt_Un;
                        bool ml = IsStruct(lhs) || (!isCmp && IsRefType(lhs));
                        bool mr = IsStruct(rhs) || (!isCmp && IsRefType(rhs));
                        if (ml || mr)
                        {
                            int? shift = (code == Code.Shr || code == Code.Shr_Un || code == Code.Shl) ? PrecedingConstInt(ins) : null;
                            bool wide = (shift.HasValue && shift.Value >= 32) ||
                                        (rhs != null && (rhs.MetadataType == MetadataType.Int64 || rhs.MetadataType == MetadataType.UInt64)) ||
                                        (lhs != null && (lhs.MetadataType == MetadataType.Int64 || lhs.MetadataType == MetadataType.UInt64));
                            TypeReference scalarT = wide ? module.TypeSystem.UInt64 : module.TypeSystem.UInt32;
                            sites.Add(new CoerceSite
                            {
                                Target = ins,
                                ActualArgs = new[] { lhs, rhs },
                                WantArgs = new[] { ml ? (IsRefType(lhs) ? module.TypeSystem.IntPtr : scalarT) : null,
                                                   mr ? (IsRefType(rhs) ? module.TypeSystem.IntPtr : scalarT) : null },
                            });
                        }
                    }
                    else if (code == Code.Box)
                    {
                        var want = (TypeReference)ins.Operand;
                        TypeReference actual = st[st.Length - 1];
                        if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = new[] { actual }, WantArgs = new[] { want } });
                    }
                    else if (code == Code.Call || code == Code.Callvirt || code == Code.Newobj)
                    {
                        var mr = (MethodReference)ins.Operand;
                        int nParams = mr.Parameters.Count;
                        if (nParams == 0 || st.Length < nParams) continue;
                        var declGit = mr.DeclaringType as GenericInstanceType;
                        var gim = mr as GenericInstanceMethod;

                        int firstBad = -1;
                        var wants = new TypeReference[nParams];
                        for (int p = 0; p < nParams; p++)
                        {
                            TypeReference actual = st[st.Length - nParams + p];
                            TypeReference want = Substitute(mr.Parameters[p].ParameterType, declGit, gim);
                            if (NeedsBitCoerce(actual, want) || NeedsPtrToIntWiden(actual, want))
                            {
                                wants[p] = want;
                                if (firstBad < 0) firstBad = p;
                            }
                        }
                        if (firstBad >= 0)
                        {
                            int tail = nParams - firstBad;
                            var aSlice = new TypeReference[tail];
                            var wSlice = new TypeReference[tail];
                            for (int k = 0; k < tail; k++)
                            {
                                aSlice[k] = st[st.Length - tail + k];
                                wSlice[k] = wants[firstBad + k];
                            }
                            sites.Add(new CoerceSite { Target = ins, ActualArgs = aSlice, WantArgs = wSlice });
                        }
                    }
                }

                if (sites.Count > 0)
                {
                    if (!touched) Repairs.Cleanup.LongBranches(body);
                    else Repairs.Cleanup.LongBranches(body);
                    ILProcessor il = body.GetILProcessor();

                    foreach (CoerceSite site in sites)
                    {
                        int nArgs = site.ActualArgs.Length;
                        var emitted = new List<Instruction>();

                        if (nArgs == 1)
                        {
                            EmitBitCoerce(module, body, il, mathMin, site.ActualArgs[0], site.WantArgs[0], emitted);
                        }
                        else
                        {
                            var tmps = new VariableDefinition[nArgs];
                            for (int k = nArgs - 1; k >= 0; k--)
                            {
                                TypeReference t = site.ActualArgs[k] ?? module.TypeSystem.Object;
                                tmps[k] = new VariableDefinition(t);
                                body.Variables.Add(tmps[k]);
                                emitted.Add(il.Create(OpCodes.Stloc, tmps[k]));
                            }
                            for (int k = 0; k < nArgs; k++)
                            {
                                emitted.Add(il.Create(OpCodes.Ldloc, tmps[k]));
                                if (site.WantArgs[k] != null)
                                    EmitBitCoerce(module, body, il, mathMin, tmps[k].VariableType, site.WantArgs[k], emitted);
                            }
                        }

                        Instruction first = emitted[0];
                        RedirectTargets(body, site.Target, first);
                        foreach (Instruction e in emitted)
                            il.InsertBefore(site.Target, e);
                        total++;
                    }
                    touched = true;
                    log.Add(Tag + " " + Repairs.Engine.Name(method) + ": coerced " + sites.Count + " struct/scalar site(s)");
                }

                if (touched) changed.Add(method);
            }
        }
        return total;
    }

    static void EmitBitCoerce(ModuleDefinition module, MethodBody body, ILProcessor il,
                              MethodReference mathMin, TypeReference srcType, TypeReference dstType,
                              List<Instruction> outList)
    {
        srcType = StripModifiers(srcType) ?? module.TypeSystem.Object;
        dstType = StripModifiers(dstType);

        // Fast path: 64-bit pointer/reference -> narrow integer or IntPtr: widen through intptr_t (conv.i)
        // so GCC never rejects `(int32_t)ptr` / `(uint32_t)ptr` / `(uint8_t)ptr` for losing precision.
        if (IsRefType(srcType) && (IsNarrowInt(dstType) || dstType.MetadataType == MetadataType.IntPtr || dstType.MetadataType == MetadataType.UIntPtr))
        {
            outList.Add(il.Create(OpCodes.Conv_I));
            return;
        }

        var vSrc = new VariableDefinition(srcType);
        var vDst = new VariableDefinition(dstType);
        body.Variables.Add(vSrc);
        body.Variables.Add(vDst);

        TypeReference szSrc = (srcType.IsValueType || srcType is GenericParameter) ? srcType : module.TypeSystem.IntPtr;
        TypeReference szDst = (dstType.IsValueType || dstType is GenericParameter) ? dstType : module.TypeSystem.IntPtr;

        outList.Add(il.Create(OpCodes.Stloc, vSrc));
        outList.Add(il.Create(OpCodes.Ldloca, vDst));
        outList.Add(il.Create(OpCodes.Initobj, dstType));
        outList.Add(il.Create(OpCodes.Ldloca, vDst));
        outList.Add(il.Create(OpCodes.Ldloca, vSrc));
        outList.Add(il.Create(OpCodes.Sizeof, szSrc));
        outList.Add(il.Create(OpCodes.Sizeof, szDst));
        outList.Add(il.Create(OpCodes.Call, mathMin));
        outList.Add(il.Create(OpCodes.Cpblk));
        outList.Add(il.Create(OpCodes.Ldloc, vDst));
    }
}
