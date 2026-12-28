// Rewrites Mono-inlined BCL internals, Mono-vs-.NET11 private field names, and MSVC ICF aliases
// recovered by Rewind into standard .NET APIs compatible with .NET 11 CoreLib (dn2cpp).
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class BclCompat
{
    const string Tag = "BCLCOMPAT";

    // Mono-internal BCL types absent from .NET 11 CoreLib that only appear inside Rewind ICF gap markers.
    static readonly HashSet<string> MissingIcfTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.LocalDataStoreElement",
        "System.Threading.ExecutionContext/Reader",
        "System.Threading.ExecutionContext",
        "Mono.Security.Protocol.Ntlm.Type3Message",
        "Mono.Security.X509.PKCS12/DeriveBytes",
        "System.Xml.Serialization.XmlTypeMapMember",
        "System.Runtime.Remoting.Messaging.MethodResponse",
        "System.Xml.Schema.LeafNode",
    };

    static readonly HashSet<string> MissingIcfMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.Void System.Security.Claims.Claim::set_Subject(System.Security.Claims.ClaimsIdentity)",
    };

    // Mono BCL private field names -> .NET 11 System.Private.CoreLib field names.
    static readonly Dictionary<string, string> FieldRenames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "System.Collections.Generic.List`1/Enumerator::list", "_list" },
        { "System.Collections.Generic.List`1/Enumerator::version", "_version" },
        { "System.Collections.Generic.List`1/Enumerator::index", "_index" },
        { "System.Collections.Generic.List`1/Enumerator::current", "_current" },
        { "System.Collections.Generic.Dictionary`2/Enumerator::dictionary", "_dictionary" },
        { "System.Collections.Generic.Dictionary`2/Enumerator::version", "_version" },
        { "System.Collections.Generic.Dictionary`2/Enumerator::index", "_index" },
        { "System.Collections.Generic.Dictionary`2/Enumerator::current", "_current" },
        { "System.Collections.Generic.Dictionary`2/Enumerator::getEnumeratorRetType", "_getEnumeratorRetType" },
        { "System.Collections.Generic.Dictionary`2/KeyCollection/Enumerator::dictionary", "_dictionary" },
        { "System.Collections.Generic.Dictionary`2/KeyCollection/Enumerator::index", "_index" },
        { "System.Collections.Generic.Dictionary`2/KeyCollection/Enumerator::version", "_version" },
        { "System.Collections.Generic.Dictionary`2/KeyCollection/Enumerator::currentKey", "_currentKey" },
        { "System.Collections.Generic.Dictionary`2/ValueCollection/Enumerator::dictionary", "_dictionary" },
        { "System.Collections.Generic.Dictionary`2/ValueCollection/Enumerator::index", "_index" },
        { "System.Collections.Generic.Dictionary`2/ValueCollection/Enumerator::version", "_version" },
        { "System.Collections.Generic.Dictionary`2/ValueCollection/Enumerator::currentValue", "_currentValue" },
        { "System.Collections.Generic.HashSet`1/Enumerator::_set", "_hashSet" },
        { "System.Nullable`1::has_value", "hasValue" },
        { "System.Runtime.Serialization.StreamingContext::m_additionalContext", "_additionalContext" },
        { "System.Runtime.Serialization.StreamingContext::m_state", "_state" },
        { "System.String::m_firstChar", "_firstChar" },
        { "System.Delegate::m_target", "_target" },
        { "System.Delegate::method_ptr", "_methodPtr" },
        { "System.Delegate::method", "_methodPtrAux" },
    };

    static readonly HashSet<string> DropVoidCalls = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.Void System.Runtime.CompilerServices.RuntimeHelpers::PrepareConstrainedRegions()",
        "System.Void System.Threading.Thread::set_Priority(System.Threading.ThreadPriority)",
        "System.Void System.Threading.Thread::Abort()",
        "System.Void System.Console::SetOut(System.IO.TextWriter)",
    };

    static readonly HashSet<string> ReflectionBaseCtors = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.Void System.Reflection.FieldInfo::.ctor()",
        "System.Void System.Reflection.MethodInfo::.ctor()",
        "System.Void System.Reflection.PropertyInfo::.ctor()",
    };

    static readonly HashSet<string> StubReflectionGetters = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.RuntimeFieldHandle System.Reflection.FieldInfo::get_FieldHandle()",
        "System.Reflection.ICustomAttributeProvider System.Reflection.MethodInfo::get_ReturnTypeCustomAttributes()",
        "System.Reflection.PropertyAttributes System.Reflection.PropertyInfo::get_Attributes()",
    };

    static bool IsCoreLibReferenceType(TypeReference tr)
    {
        if (tr == null || tr.IsValueType || tr is GenericParameter || tr is TypeSpecification)
            return false;
        string scopeName = tr.Scope != null ? tr.Scope.Name : "";
        if (!string.Equals(scopeName, "mscorlib", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(scopeName, "netstandard", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(scopeName, "System", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(scopeName, "System.Core", StringComparison.OrdinalIgnoreCase))
            return false;
        Type clr = Type.GetType(tr.FullName, false);
        if (clr != null) return !clr.IsValueType;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            clr = asm.GetType(tr.FullName, false);
            if (clr != null) return !clr.IsValueType;
        }
        return false;
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;

        AssemblyNameReference sysCore = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "System.Core", StringComparison.OrdinalIgnoreCase));

        var objCtor = new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true };
        var arrayType = new TypeReference("System", "Array", module, module.TypeSystem.CoreLibrary);
        var arrayClone = new MethodReference("Clone", module.TypeSystem.Object, arrayType) { HasThis = true };

        var typeType = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
        var typeIsValueType = new MethodReference("get_IsValueType", module.TypeSystem.Boolean, typeType) { HasThis = true };
        var typeAttrsEnum = new TypeReference("System.Reflection", "TypeAttributes", module, module.TypeSystem.CoreLibrary) { IsValueType = true };
        var typeGetAttributes = new MethodReference("get_Attributes", typeAttrsEnum, typeType) { HasThis = true };

        // Repair x64 inlined delegate 3-store sequences BEFORE FieldRenames renames m_target/method_ptr/method.
        n += RepairInlinedDelegates(module, changed, log);
        // Replace Rewind's heap-allocating BitConverter.GetBytes + ToSingle/ToInt32/ToUInt32 with zero-alloc bit casts.
        n += OptimizeBitConverterReinterprets(module, changed, log);

        TypeDefinition lineInfoType = null;
        MethodDefinition lineInfoCtor = null;
        FieldDefinition lineInfoNo = null;
        FieldDefinition lineInfoPos = null;

        TypeDefinition xmlEventType = null;
        MethodDefinition xmlEventInit = null;
        MethodDefinition xmlEventGetType = null;

        Action ensureLineInfo = () =>
        {
            if (lineInfoType != null) return;
            var valueTypeRef = new TypeReference("System", "ValueType", module, module.TypeSystem.CoreLibrary);
            lineInfoType = new TypeDefinition("", "__RadicalLineInfo",
                TypeAttributes.NotPublic | TypeAttributes.SequentialLayout | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                valueTypeRef);
            lineInfoNo = new FieldDefinition("lineNo", FieldAttributes.Public, module.TypeSystem.Int32);
            lineInfoPos = new FieldDefinition("linePos", FieldAttributes.Public, module.TypeSystem.Int32);
            lineInfoType.Fields.Add(lineInfoNo);
            lineInfoType.Fields.Add(lineInfoPos);
            lineInfoCtor = new MethodDefinition(".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                module.TypeSystem.Void);
            lineInfoCtor.Parameters.Add(new ParameterDefinition("a", ParameterAttributes.None, module.TypeSystem.Int32));
            lineInfoCtor.Parameters.Add(new ParameterDefinition("b", ParameterAttributes.None, module.TypeSystem.Int32));
            ILProcessor il = lineInfoCtor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, lineInfoNo);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, lineInfoPos);
            il.Emit(OpCodes.Ret);
            lineInfoType.Methods.Add(lineInfoCtor);
            module.Types.Add(lineInfoType);
        };

        Action ensureXmlEvent = () =>
        {
            if (xmlEventType != null) return;
            var valueTypeRef = new TypeReference("System", "ValueType", module, module.TypeSystem.CoreLibrary);
            xmlEventType = new TypeDefinition("", "__RadicalXmlEvent",
                TypeAttributes.NotPublic | TypeAttributes.SequentialLayout | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                valueTypeRef);
            var evField = new FieldDefinition("eventType", FieldAttributes.Public, module.TypeSystem.Int32);
            xmlEventType.Fields.Add(evField);

            xmlEventInit = new MethodDefinition("InitEvent", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
            xmlEventInit.Parameters.Add(new ParameterDefinition("t", ParameterAttributes.None, module.TypeSystem.Int32));
            ILProcessor il1 = xmlEventInit.Body.GetILProcessor();
            il1.Emit(OpCodes.Ldarg_0);
            il1.Emit(OpCodes.Ldarg_1);
            il1.Emit(OpCodes.Stfld, evField);
            il1.Emit(OpCodes.Ret);
            xmlEventType.Methods.Add(xmlEventInit);

            xmlEventGetType = new MethodDefinition("get_EventType", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Int32);
            ILProcessor il2 = xmlEventGetType.Body.GetILProcessor();
            il2.Emit(OpCodes.Ldarg_0);
            il2.Emit(OpCodes.Ldfld, evField);
            il2.Emit(OpCodes.Ret);
            xmlEventType.Methods.Add(xmlEventGetType);

            module.Types.Add(xmlEventType);
        };

        Func<TypeReference, TypeReference> remapType = null;
        remapType = tr =>
        {
            if (tr == null) return null;
            if (tr.FullName == "System.ByteEnum") return module.TypeSystem.Byte;
            if (tr.FullName == "System.Xml.LineInfo") { ensureLineInfo(); return lineInfoType; }
            if (tr.FullName == "System.Xml.XmlEventCache/XmlEvent") { ensureXmlEvent(); return xmlEventType; }
            if (tr.FullName == "System.Xml.XmlEventCache/XmlEventType") return module.TypeSystem.Int32;
            var git = tr as GenericInstanceType;
            if (git != null)
            {
                bool any = false;
                for (int i = 0; i < git.GenericArguments.Count; i++)
                {
                    TypeReference r = remapType(git.GenericArguments[i]);
                    if (r != git.GenericArguments[i]) { git.GenericArguments[i] = r; any = true; }
                }
                return any ? git : tr;
            }
            var at = tr as ArrayType;
            if (at != null)
            {
                TypeReference e = remapType(at.ElementType);
                if (e != at.ElementType) return new ArrayType(e, at.Rank);
            }
            var br = tr as ByReferenceType;
            if (br != null)
            {
                TypeReference e = remapType(br.ElementType);
                if (e != br.ElementType) return new ByReferenceType(e);
            }
            return tr;
        };

        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types).ToArray())
        {
            if (type == lineInfoType || type == xmlEventType) continue;
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                MethodBody body = method.Body;
                bool touched = false;

                foreach (VariableDefinition v in body.Variables)
                {
                    TypeReference orig = v.VariableType;
                    TypeReference mapped = remapType(orig);
                    if (mapped != orig || orig.FullName.Contains("ByteEnum"))
                    {
                        v.VariableType = mapped;
                        touched = true;
                        n++;
                    }
                }

                foreach (Instruction ins in body.Instructions.ToArray())
                {
                    var trOp = ins.Operand as TypeReference;
                    if (trOp != null)
                    {
                        // Rewind emits ldobj/stobj/ldelem.any/stelem.any on concrete CoreLib reference types
                        // where Roslyn emits ldind.ref/stind.ref/ldelem.ref/stelem.ref; dn2cpp's ResolveTypeToken
                        // degrades non-struct CoreLib TypeRefs to External and rejects them in ldobj/ldelem.
                        if (IsCoreLibReferenceType(trOp))
                        {
                            if (ins.OpCode == OpCodes.Ldobj)
                            {
                                ins.OpCode = OpCodes.Ldind_Ref;
                                ins.Operand = null;
                                touched = true;
                                n++;
                                continue;
                            }
                            if (ins.OpCode == OpCodes.Stobj)
                            {
                                ins.OpCode = OpCodes.Stind_Ref;
                                ins.Operand = null;
                                touched = true;
                                n++;
                                continue;
                            }
                            if (ins.OpCode == OpCodes.Ldelem_Any)
                            {
                                ins.OpCode = OpCodes.Ldelem_Ref;
                                ins.Operand = null;
                                touched = true;
                                n++;
                                continue;
                            }
                            if (ins.OpCode == OpCodes.Stelem_Any)
                            {
                                ins.OpCode = OpCodes.Stelem_Ref;
                                ins.Operand = null;
                                touched = true;
                                n++;
                                continue;
                            }
                        }

                        TypeReference mapped = remapType(trOp);
                        if (mapped != trOp)
                        {
                            ins.Operand = mapped;
                            touched = true;
                            n++;
                            continue;
                        }
                    }

                    var fr = ins.Operand as FieldReference;
                    if (fr != null && fr.DeclaringType != null)
                    {
                        if (fr.DeclaringType.FullName == "System.Xml.LineInfo")
                        {
                            ensureLineInfo();
                            ins.Operand = fr.Name == "lineNo" ? (FieldReference)lineInfoNo : lineInfoPos;
                            touched = true;
                            n++;
                            continue;
                        }
                        if (ins.OpCode == OpCodes.Ldsfld && fr.Name == "Instance")
                        {
                            var git = fr.DeclaringType as GenericInstanceType;
                            if (git != null && git.ElementType.FullName == "System.Linq.EmptyEnumerable`1" && git.GenericArguments.Count == 1)
                            {
                                TypeReference elemArg = git.GenericArguments[0];
                                IMetadataScope linqScope = sysCore != null ? (IMetadataScope)sysCore : git.ElementType.Scope;
                                var enumerableType = new TypeReference("System.Linq", "Enumerable", module, linqScope);
                                var ienumDef = new TypeReference("System.Collections.Generic", "IEnumerable`1", module, module.TypeSystem.CoreLibrary);
                                var mref = new MethodReference("Empty", module.TypeSystem.Void, enumerableType) { HasThis = false };
                                var gp = new GenericParameter("TResult", mref);
                                mref.GenericParameters.Add(gp);
                                var retType = new GenericInstanceType(ienumDef);
                                retType.GenericArguments.Add(gp);
                                mref.ReturnType = retType;
                                var gim = new GenericInstanceMethod(mref);
                                gim.GenericArguments.Add(elemArg);

                                ins.OpCode = OpCodes.Call;
                                ins.Operand = gim;
                                touched = true;
                                log.Add(Tag + " " + Repairs.Engine.Name(method) + ": EmptyEnumerable<" + elemArg.FullName + ">.Instance -> Enumerable.Empty()");
                                n++;
                                continue;
                            }
                        }
                        // Drop Rewind-gap stfld to Mono RuntimeTypeHandle::value / RuntimeFieldHandle::value
                        if (ins.OpCode == OpCodes.Stfld && fr.Name == "value" &&
                            (fr.DeclaringType.FullName == "System.RuntimeTypeHandle" || fr.DeclaringType.FullName == "System.RuntimeFieldHandle"))
                        {
                            if (!touched) Repairs.Cleanup.LongBranches(body);
                            ILProcessor il = body.GetILProcessor();
                            ins.OpCode = OpCodes.Pop;
                            ins.Operand = null;
                            il.InsertAfter(ins, il.Create(OpCodes.Pop));
                            touched = true;
                            log.Add(Tag + " " + Repairs.Engine.Name(method) + ": drop gap stfld " + fr.FullName);
                            n++;
                            continue;
                        }
                        // Rename Mono private BCL fields -> .NET 11 CoreLib field names
                        TypeReference declElem = fr.DeclaringType is GenericInstanceType
                            ? ((GenericInstanceType)fr.DeclaringType).ElementType
                            : fr.DeclaringType;
                        string fkey = declElem.FullName + "::" + fr.Name;
                        string renamed;
                        if (FieldRenames.TryGetValue(fkey, out renamed))
                        {
                            fr.Name = renamed;
                            touched = true;
                            n++;
                        }
                        remapType(fr.DeclaringType);
                        fr.FieldType = remapType(fr.FieldType);
                    }

                    var mr = ins.Operand as MethodReference;
                    if (mr == null || mr.DeclaringType == null) continue;

                    if (mr.DeclaringType.FullName == "System.Xml.LineInfo" && mr.Name == ".ctor" && mr.Parameters.Count == 2)
                    {
                        ensureLineInfo();
                        ins.Operand = lineInfoCtor;
                        touched = true;
                        n++;
                        continue;
                    }

                    if (mr.DeclaringType.FullName == "System.Xml.XmlEventCache/XmlEvent")
                    {
                        ensureXmlEvent();
                        if (mr.Name == "InitEvent" && mr.Parameters.Count == 1)
                        {
                            ins.Operand = xmlEventInit;
                            touched = true;
                            n++;
                            continue;
                        }
                        if (mr.Name == "get_EventType" && mr.Parameters.Count == 0)
                        {
                            ins.Operand = xmlEventGetType;
                            touched = true;
                            n++;
                            continue;
                        }
                    }

                    remapType(mr.DeclaringType);
                    mr.ReturnType = remapType(mr.ReturnType);
                    foreach (var p in mr.Parameters) p.ParameterType = remapType(p.ParameterType);
                    var gimAny = mr as GenericInstanceMethod;
                    if (gimAny != null)
                    {
                        for (int i = 0; i < gimAny.GenericArguments.Count; i++)
                            gimAny.GenericArguments[i] = remapType(gimAny.GenericArguments[i]);
                    }

                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;

                    if (mr.FullName == "System.Object System.Array/ArrayEnumerator::Clone()")
                    {
                        ins.OpCode = OpCodes.Callvirt;
                        ins.Operand = arrayClone;
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": ArrayEnumerator::Clone -> Array::Clone");
                        n++;
                        continue;
                    }

                    if (mr.FullName == "System.Boolean System.Diagnostics.Tracing.Statics::IsValueType(System.Type)")
                    {
                        ins.OpCode = OpCodes.Callvirt;
                        ins.Operand = typeIsValueType;
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": Statics::IsValueType -> Type::get_IsValueType");
                        n++;
                        continue;
                    }

                    if (mr.FullName == "System.Boolean System.Type::get_IsSerializable()")
                    {
                        if (!touched) Repairs.Cleanup.LongBranches(body);
                        ILProcessor il = body.GetILProcessor();
                        ins.OpCode = OpCodes.Callvirt;
                        ins.Operand = typeGetAttributes;
                        Instruction c1 = il.Create(OpCodes.Ldc_I4, 0x2000); // TypeAttributes.Serializable
                        Instruction c2 = il.Create(OpCodes.And);
                        Instruction c3 = il.Create(OpCodes.Ldc_I4_0);
                        Instruction c4 = il.Create(OpCodes.Cgt_Un);
                        il.InsertAfter(ins, c1);
                        il.InsertAfter(c1, c2);
                        il.InsertAfter(c2, c3);
                        il.InsertAfter(c3, c4);
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": Type::get_IsSerializable -> (Attributes & Serializable) != 0");
                        n++;
                        continue;
                    }

                    if (ReflectionBaseCtors.Contains(mr.FullName))
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = objCtor;
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": " + mr.DeclaringType.Name + "::.ctor -> Object::.ctor");
                        n++;
                        continue;
                    }

                    if (DropVoidCalls.Contains(mr.FullName) || StubReflectionGetters.Contains(mr.FullName))
                    {
                        if (!touched) Repairs.Cleanup.LongBranches(body);
                        int pops = mr.Parameters.Count + (mr.HasThis ? 1 : 0);
                        ILProcessor il = body.GetILProcessor();
                        Instruction last = ins;
                        ins.OpCode = pops > 0 ? OpCodes.Pop : OpCodes.Nop;
                        ins.Operand = null;
                        for (int i = 1; i < pops; i++)
                        {
                            Instruction p = il.Create(OpCodes.Pop);
                            il.InsertAfter(last, p);
                            last = p;
                        }
                        if (mr.ReturnType.MetadataType != MetadataType.Void)
                        {
                            foreach (Instruction d in PlatformStubs.Default(body, mr.ReturnType))
                            {
                                il.InsertAfter(last, d);
                                last = d;
                            }
                        }
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": drop/stub " + mr.FullName);
                        n++;
                        continue;
                    }

                    if (gimAny != null && gimAny.DeclaringType.FullName == "__Rewind" &&
                        gimAny.GenericArguments.Count == 1 &&
                        MissingIcfTypes.Contains(gimAny.GenericArguments[0].FullName))
                    {
                        string oldName = gimAny.GenericArguments[0].FullName;
                        gimAny.GenericArguments[0] = module.TypeSystem.Object;
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": __Rewind::" + gimAny.Name + "<" + oldName + "> -> <object>");
                        n++;
                        continue;
                    }

                    if (MissingIcfTypes.Contains(mr.DeclaringType.FullName) || MissingIcfMethods.Contains(mr.FullName))
                    {
                        if (!touched) Repairs.Cleanup.LongBranches(body);
                        int pops = mr.Parameters.Count + (mr.HasThis ? 1 : 0);
                        ILProcessor il = body.GetILProcessor();
                        Instruction last = ins;
                        ins.OpCode = pops > 0 ? OpCodes.Pop : OpCodes.Nop;
                        ins.Operand = null;
                        for (int i = 1; i < pops; i++)
                        {
                            Instruction p = il.Create(OpCodes.Pop);
                            il.InsertAfter(last, p);
                            last = p;
                        }
                        if (mr.ReturnType.MetadataType != MetadataType.Void)
                        {
                            foreach (Instruction d in PlatformStubs.Default(body, mr.ReturnType))
                            {
                                il.InsertAfter(last, d);
                                last = d;
                            }
                        }
                        touched = true;
                        log.Add(Tag + " " + Repairs.Engine.Name(method) + ": drop missing ICF call " + mr.FullName);
                        n++;
                    }
                }

                if (touched) changed.Add(method);
            }
        }

        n += RepairDecimalUnboxes(module, changed, log);
        n += RepairDecimalLoMidStores(module, changed, log);
        n += RepairTargetedMethods(module, changed, log, errors);
        n += StructCoerce.Run(module, changed, log, errors);

        PlatformStubs.CheckStacks(changed, Tag, errors);
        return n;
    }

    static bool SameSimpleLoad(Instruction a, Instruction b)
    {
        if (a.OpCode != b.OpCode) return false;
        if (a.Operand == b.Operand) return true;
        return a.Operand != null && b.Operand != null && a.Operand.Equals(b.Operand);
    }

    // Coalesce Mono-style stfld Decimal::lo + stfld Decimal::mid pairs into .NET 11 stfld Decimal::_lo64
    // (dn2cpp maps _lo64 directly to Dn2CppDecimal::_lo64; _mono_lo32/_mono_mid32 are ldfld-only in dn2cpp).
    static int RepairDecimalLoMidStores(ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log)
    {
        int total = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                MethodBody body = method.Body;
                var insns = body.Instructions;
                bool touched = false;
                for (int i = 0; i < insns.Count; i++)
                {
                    if (!IsStfld(insns[i], "System.Decimal", "lo")) continue;
                    var loFr = (FieldReference)insns[i].Operand;
                    var lo64Fr = new FieldReference("_lo64", module.TypeSystem.UInt64, loFr.DeclaringType);

                    // Pattern B: <addr>; <ldloc V64>; conv.i4; stfld lo; <addr>; <ldloc V64>; ldc.i4.s 32; shr.un; conv.i4; stfld mid
                    if (i >= 3 && i + 6 < insns.Count &&
                        insns[i - 1].OpCode == OpCodes.Conv_I4 &&
                        SameSimpleLoad(insns[i - 3], insns[i + 1]) &&
                        SameSimpleLoad(insns[i - 2], insns[i + 2]) &&
                        insns[i + 4].OpCode == OpCodes.Shr_Un &&
                        insns[i + 5].OpCode == OpCodes.Conv_I4 &&
                        IsStfld(insns[i + 6], "System.Decimal", "mid"))
                    {
                        if (!touched) Repairs.Cleanup.LongBranches(body);
                        insns[i - 1].OpCode = OpCodes.Nop; insns[i - 1].Operand = null;
                        insns[i].OpCode = OpCodes.Stfld; insns[i].Operand = lo64Fr;
                        for (int k = 1; k <= 6; k++)
                        {
                            insns[i + k].OpCode = OpCodes.Nop;
                            insns[i + k].Operand = null;
                        }
                        touched = true;
                        total++;
                        i += 6;
                        continue;
                    }

                    // Pattern A: <addr>; <ldloc Vlo>; stfld lo; <addr>; <ldloc Vmid>; stfld mid
                    if (i >= 2 && i + 3 < insns.Count &&
                        SameSimpleLoad(insns[i - 2], insns[i + 1]) &&
                        IsStfld(insns[i + 3], "System.Decimal", "mid"))
                    {
                        if (!touched) Repairs.Cleanup.LongBranches(body);
                        ILProcessor il = body.GetILProcessor();
                        Instruction midLoad = insns[i + 2];
                        Instruction stLo = insns[i];
                        Instruction addr2 = insns[i + 1];
                        Instruction stMid = insns[i + 3];

                        // After <addr>; <ldloc Vlo>, insert: conv.u4; conv.u8; <ldloc Vmid>; conv.u4; conv.u8; ldc.i4.s 32; shl; or; stfld _lo64
                        stLo.OpCode = OpCodes.Conv_U4;
                        stLo.Operand = null;
                        Instruction prev = stLo;
                        Instruction[] seq = new[]
                        {
                            il.Create(OpCodes.Conv_U8),
                            midLoad.Operand != null
                                ? Instruction.Create(midLoad.OpCode, (VariableDefinition)midLoad.Operand)
                                : il.Create(midLoad.OpCode),
                            il.Create(OpCodes.Conv_U4),
                            il.Create(OpCodes.Conv_U8),
                            il.Create(OpCodes.Ldc_I4_S, (sbyte)32),
                            il.Create(OpCodes.Shl),
                            il.Create(OpCodes.Or),
                            il.Create(OpCodes.Stfld, lo64Fr),
                        };
                        // Replace addr2, midLoad, stMid with Nop before inserting so references stay clean.
                        addr2.OpCode = OpCodes.Nop; addr2.Operand = null;
                        midLoad.OpCode = OpCodes.Nop; midLoad.Operand = null;
                        stMid.OpCode = OpCodes.Nop; stMid.Operand = null;
                        foreach (Instruction ins in seq)
                        {
                            il.InsertAfter(prev, ins);
                            prev = ins;
                        }
                        touched = true;
                        total++;
                        i += seq.Length + 3;
                    }
                }
                if (touched)
                {
                    changed.Add(method);
                    log.Add(Tag + " " + Repairs.Engine.Name(method) + ": coalesced Decimal::lo/mid stores -> Decimal::_lo64");
                }
            }
        }
        return total;
    }

    static bool IsStfld(Instruction ins, string declaringType, string fieldName)
    {
        if (ins.OpCode != OpCodes.Stfld) return false;
        var fr = ins.Operand as FieldReference;
        return fr != null && fr.DeclaringType != null &&
               fr.DeclaringType.FullName == declaringType && fr.Name == fieldName;
    }

    // Rewind splits an unbox of System.Decimal (16 bytes) into unbox.any Int64 + __unbox_part
    // stored into Decimal::{flags,hi,lo,mid}. Restore the clean `unbox.any System.Decimal; stloc V_dec`.
    static int RepairDecimalUnboxes(ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log)
    {
        int total = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                MethodBody body = method.Body;
                var insns = body.Instructions;
                bool touched = false;
                for (int i = 0; i + 21 < insns.Count; i++)
                {
                    if ((insns[i].OpCode != OpCodes.Ldloca && insns[i].OpCode != OpCodes.Ldloca_S) ||
                        !IsStfld(insns[i + 4], "System.Decimal", "flags") ||
                        !IsStfld(insns[i + 11], "System.Decimal", "hi") ||
                        !IsStfld(insns[i + 15], "System.Decimal", "lo") ||
                        !IsStfld(insns[i + 21], "System.Decimal", "mid"))
                        continue;
                    var vDec = insns[i].Operand as VariableDefinition;
                    if (vDec == null || vDec.VariableType.FullName != "System.Decimal") continue;
                    var objLoad = insns[i + 1];
                    if (insns[i + 2].OpCode != OpCodes.Unbox_Any) continue;

                    if (!touched) Repairs.Cleanup.LongBranches(body);
                    // Keep insns[i] in place so any branch target stays valid.
                    insns[i].OpCode = objLoad.OpCode;
                    insns[i].Operand = objLoad.Operand;
                    insns[i + 1].OpCode = OpCodes.Unbox_Any;
                    insns[i + 1].Operand = vDec.VariableType;
                    insns[i + 2].OpCode = OpCodes.Stloc;
                    insns[i + 2].Operand = vDec;
                    for (int k = 3; k <= 21; k++)
                    {
                        insns[i + k].OpCode = OpCodes.Nop;
                        insns[i + k].Operand = null;
                    }
                    touched = true;
                    total++;
                    i += 21;
                }
                if (touched)
                {
                    changed.Add(method);
                    log.Add(Tag + " " + Repairs.Engine.Name(method) + ": repaired split Decimal unbox -> unbox.any System.Decimal");
                }
            }
        }
        return total;
    }

    static int RepairTargetedMethods(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        int n = 0;
        string asm = module.Assembly.Name.Name;

        if (asm == "AstarPathfindingProject")
            n += RepairStartEndModifierSnap(module, changed, log, errors);
        else if (asm == "UnityEngine.CoreModule")
        {
            n += RepairInvokableCallListRemoveListener(module, changed, log, errors);
            n += RepairRenderPipelineAssetInternalCreatePipeline(module, changed, log, errors);
        }
        else if (asm == "Pathfinding.Poly2Tri")
            n += RepairFixedArray3Enumerate(module, changed, log, errors);
        else if (asm == "Unity.RenderPipelines.Core.Runtime")
            n += StubRenderGraphResourcePoolLogResources(module, changed, log, errors);
        else if (asm == "Sirenix.Serialization")
        {
            // This assembly only runs BclCompat in the pack.
            n += BootFixes.RepairOdinBinary(module, changed, log, errors);
            n += RepairBaseFormatterCreateCallback(module, changed, log, errors);
            n += ThrowNotSupportedGetter(module, "Sirenix.Serialization.Utilities.MemberAliasFieldInfo", "get_FieldHandle", changed, log);
            n += DisambiguateSirenixIterators(module, log);
        }
        else if (asm == "Sirenix.Utilities")
        {
            n += ThrowNotSupportedGetter(module, "Sirenix.Utilities.MemberAliasFieldInfo", "get_FieldHandle", changed, log);
        }

        return n;
    }

    // Sirenix.Serialization.Utilities.TypeExtensions and Sirenix.Utilities.TypeExtensions both define
    // private compiler-generated nested iterators with identical names (<GetAllMembers>d__49`1 etc.);
    // dn2cpp mangles nested types without their outer namespace, colliding on rgctx_TypeExtensions__*.
    static int DisambiguateSirenixIterators(ModuleDefinition module, List<string> log)
    {
        TypeDefinition td = module.GetType("Sirenix.Serialization.Utilities.TypeExtensions");
        if (td == null) return 0;
        int n = 0;
        foreach (TypeDefinition nt in td.NestedTypes)
        {
            if (nt.Name.StartsWith("<", StringComparison.Ordinal) && !nt.Name.StartsWith("<Ser_", StringComparison.Ordinal))
            {
                string oldName = nt.Name;
                nt.Name = "<Ser_" + oldName.Substring(1);
                log.Add(Tag + " renamed Sirenix.Serialization.Utilities.TypeExtensions/" + oldName + " -> " + nt.Name);
                n++;
            }
        }
        return n;
    }

    static int ThrowNotSupportedGetter(ModuleDefinition module, string typeFullName, string methodName,
                                       ISet<MethodDefinition> changed, List<string> log)
    {
        TypeDefinition td = module.GetType(typeFullName);
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == methodName && x.HasBody);
        if (m == null) return 0;
        var nseType = new TypeReference("System", "NotSupportedException", module, module.TypeSystem.CoreLibrary);
        var nseCtor = new MethodReference(".ctor", module.TypeSystem.Void, nseType) { HasThis = true };
        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Newobj, nseCtor);
        il.Emit(OpCodes.Throw);
        changed.Add(m);
        log.Add(Tag + " " + Repairs.Engine.Name(m) + ": throw NotSupportedException (avoids initobj RuntimeFieldHandle)");
        return 1;
    }

    static VariableDefinition GetLdlocVar(MethodBody body, Instruction ins)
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

    // Rewind x64 inlines delegate construction as 3 raw Delegate field stores without extra_arg:
    //   ldloc Vd; ldstr "__methodcode()"; call __Rewind::Opaque<Int64>; conv.i; stfld Delegate::method_ptr
    //   ldloc Vd; <target>; stfld Delegate::m_target
    //   ldloc Vd; ldftn M; stfld Delegate::method
    // Replace those 3 stores in-place with: <target>; ldftn M; newobj D::.ctor(Object, IntPtr); stloc Vd.
    static int OptimizeBitConverterReinterprets(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log)
    {
        var bcType = new TypeReference("System", "BitConverter", module, module.TypeSystem.CoreLibrary);
        var i32ToF32 = new MethodReference("Int32BitsToSingle", module.TypeSystem.Single, bcType) { HasThis = false };
        i32ToF32.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var f32ToI32 = new MethodReference("SingleToInt32Bits", module.TypeSystem.Int32, bcType) { HasThis = false };
        f32ToI32.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        int total = 0;
        foreach (TypeDefinition t in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition m in t.Methods)
            {
                if (!m.HasBody) continue;
                var insns = m.Body.Instructions;
                if (insns.Count < 3) continue;
                bool touched = false;
                for (int i = 0; i + 2 < insns.Count; i++)
                {
                    if (insns[i].OpCode != OpCodes.Call) continue;
                    var mr1 = insns[i].Operand as MethodReference;
                    if (mr1 == null || mr1.Name != "GetBytes" || mr1.DeclaringType.FullName != "System.BitConverter" ||
                        mr1.Parameters.Count != 1) continue;

                    // Next instruction must push 0 (startIndex == 0) and not be a branch target.
                    Instruction idxIns = insns[i + 1];
                    bool isZero = idxIns.OpCode == OpCodes.Ldc_I4_0 ||
                                  (idxIns.OpCode == OpCodes.Ldc_I4_S && idxIns.Operand is sbyte && (sbyte)idxIns.Operand == 0) ||
                                  (idxIns.OpCode == OpCodes.Ldc_I4 && idxIns.Operand is int && (int)idxIns.Operand == 0);
                    if (!isZero) continue;

                    if (insns[i + 2].OpCode != OpCodes.Call) continue;
                    var mr2 = insns[i + 2].Operand as MethodReference;
                    if (mr2 == null || mr2.DeclaringType.FullName != "System.BitConverter" || mr2.Parameters.Count != 2) continue;

                    string p0 = mr1.Parameters[0].ParameterType.FullName;
                    MethodReference repl = null;
                    if ((p0 == "System.Int32" || p0 == "System.UInt32") && mr2.Name == "ToSingle")
                        repl = i32ToF32;
                    else if (p0 == "System.Single" && (mr2.Name == "ToInt32" || mr2.Name == "ToUInt32"))
                        repl = f32ToI32;
                    if (repl == null) continue;

                    // Rewrite in-place: replace GetBytes with zero-alloc bit-cast and NOP the two trailing instructions.
                    insns[i].Operand = repl;
                    insns[i + 1].OpCode = OpCodes.Nop;
                    insns[i + 1].Operand = null;
                    insns[i + 2].OpCode = OpCodes.Nop;
                    insns[i + 2].Operand = null;
                    touched = true;
                    total++;
                }
                if (touched) changed.Add(m);
            }
        }
        if (total > 0)
            log.Add(Tag + " replaced " + total + " BitConverter.GetBytes+To{Single,Int32,UInt32} alloc(s) with Int32BitsToSingle/SingleToInt32Bits");
        return total;
    }

    static int RepairInlinedDelegates(ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log)
    {
        int total = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                MethodBody body = method.Body;
                var insns = body.Instructions;
                bool touched = false;
                for (int i = 0; i + 10 < insns.Count; i++)
                {
                    VariableDefinition vd = GetLdlocVar(body, insns[i]);
                    if (vd == null) continue;
                    // Check stfld Delegate::method_ptr at i+4 (or i+3 if no conv.i)
                    int ptrIdx = -1;
                    if (IsStfld(insns[i + 4], "System.Delegate", "method_ptr")) ptrIdx = i + 4;
                    else if (IsStfld(insns[i + 3], "System.Delegate", "method_ptr")) ptrIdx = i + 3;
                    if (ptrIdx < 0) continue;

                    int tgtLoadIdx = ptrIdx + 2;
                    int tgtStIdx = ptrIdx + 3;
                    int ftnLoadIdx = ptrIdx + 5;
                    int ftnStIdx = ptrIdx + 6;
                    if (ftnStIdx >= insns.Count) continue;
                    if (GetLdlocVar(body, insns[ptrIdx + 1]) != vd ||
                        !IsStfld(insns[tgtStIdx], "System.Delegate", "m_target") ||
                        GetLdlocVar(body, insns[ptrIdx + 4]) != vd ||
                        insns[ftnLoadIdx].OpCode.Code != Code.Ldftn ||
                        !IsStfld(insns[ftnStIdx], "System.Delegate", "method"))
                        continue;

                    Instruction tgtLoad = insns[tgtLoadIdx];
                    if (!(tgtLoad.OpCode.Code == Code.Ldnull ||
                          tgtLoad.OpCode.Name.StartsWith("ldarg") ||
                          tgtLoad.OpCode.Name.StartsWith("ldloc")))
                        continue;

                    var ftnTarget = (MethodReference)insns[ftnLoadIdx].Operand;
                    var delCtor = new MethodReference(".ctor", module.TypeSystem.Void, vd.VariableType) { HasThis = true };
                    delCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
                    delCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));

                    if (!touched) Repairs.Cleanup.LongBranches(body);
                    // Keep insns[i] in place so any branch target landing at i stays valid.
                    OpCode tgtOp = tgtLoad.OpCode;
                    object tgtOperand = tgtLoad.Operand;
                    insns[i].OpCode = tgtOp;
                    insns[i].Operand = tgtOperand;
                    insns[i + 1].OpCode = OpCodes.Ldftn;
                    insns[i + 1].Operand = ftnTarget;
                    insns[i + 2].OpCode = OpCodes.Newobj;
                    insns[i + 2].Operand = delCtor;
                    insns[i + 3].OpCode = OpCodes.Stloc;
                    insns[i + 3].Operand = vd;
                    for (int k = i + 4; k <= ftnStIdx; k++)
                    {
                        insns[k].OpCode = OpCodes.Nop;
                        insns[k].Operand = null;
                    }
                    touched = true;
                    total++;
                    log.Add(Tag + " " + Repairs.Engine.Name(method) + ": repaired x64 inlined delegate -> new " + vd.VariableType.Name + "(" + ftnTarget.Name + ")");
                    i = ftnStIdx;
                }
                if (touched) changed.Add(method);
            }
        }
        return total;
    }

    static int RepairVtableDelegateFtn(MethodDefinition m, string delegateFullName,
                                       MethodReference targetMethod, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        MethodBody body = m.Body;
        var insns = body.Instructions;
        int hits = 0;
        for (int i = 2; i < insns.Count; i++)
        {
            if (insns[i].OpCode != OpCodes.Newobj) continue;
            var ctor = insns[i].Operand as MethodReference;
            if (ctor == null || ctor.DeclaringType == null || ctor.DeclaringType.FullName != delegateFullName) continue;
            var opaque = insns[i - 1].Operand as MethodReference;
            if (insns[i - 1].OpCode != OpCodes.Call || opaque == null ||
                opaque.DeclaringType == null || opaque.DeclaringType.FullName != "__Rewind" || opaque.Name != "Opaque") continue;
            if (insns[i - 2].OpCode != OpCodes.Ldstr) continue;

            Repairs.Cleanup.LongBranches(body);
            insns[i - 2].OpCode = OpCodes.Nop;
            insns[i - 2].Operand = null;
            insns[i - 1].OpCode = OpCodes.Ldftn;
            insns[i - 1].Operand = targetMethod;
            changed.Add(m);
            log.Add(Tag + " " + Repairs.Engine.Name(m) + ": restored ldftn " + targetMethod.FullName);
            hits++;
        }
        if (hits == 0) errors.Add(Tag + ": did not find __vtable() delegate gap in " + Repairs.Engine.Name(m));
        return hits;
    }

    static int RepairStartEndModifierSnap(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.StartEndModifier");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Snap" && x.HasBody);
        if (m == null) return 0;

        // Reuse List<GraphNode> type + its open !0 generic parameter from existing get_Item call.
        MethodReference listGetItem = null;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.Name == "get_Item" &&
                mr.DeclaringType.FullName == "System.Collections.Generic.List`1<Pathfinding.GraphNode>")
            {
                listGetItem = mr;
                break;
            }
        }
        if (listGetItem == null) { errors.Add(Tag + ": StartEndModifier::Snap missing List<GraphNode>::get_Item"); return 0; }
        var listAdd = new MethodReference("Add", module.TypeSystem.Void, listGetItem.DeclaringType) { HasThis = true };
        listAdd.Parameters.Add(new ParameterDefinition(listGetItem.ReturnType)); // !0
        return RepairVtableDelegateFtn(m, "System.Action`1<Pathfinding.GraphNode>", listAdd, changed, log, errors);
    }

    static int RepairInvokableCallListRemoveListener(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                     List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("UnityEngine.Events.InvokableCallList");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "RemoveListener" && x.HasBody);
        if (m == null) return 0;

        MethodReference listAdd = null;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.Name == "Add" && mr.Parameters.Count == 1 &&
                mr.DeclaringType.FullName == "System.Collections.Generic.List`1<UnityEngine.Events.BaseInvokableCall>")
            {
                listAdd = mr;
                break;
            }
        }
        if (listAdd == null) { errors.Add(Tag + ": InvokableCallList::RemoveListener missing List<BaseInvokableCall>::Add"); return 0; }
        var listContains = new MethodReference("Contains", module.TypeSystem.Boolean, listAdd.DeclaringType) { HasThis = true };
        listContains.Parameters.Add(new ParameterDefinition(listAdd.Parameters[0].ParameterType)); // !0
        return RepairVtableDelegateFtn(m, "System.Predicate`1<UnityEngine.Events.BaseInvokableCall>", listContains, changed, log, errors);
    }

    static int RepairRenderPipelineAssetInternalCreatePipeline(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                               List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("UnityEngine.Rendering.RenderPipelineAsset");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "InternalCreatePipeline" && x.HasBody);
        MethodDefinition createPipeline = td.Methods.FirstOrDefault(x => x.Name == "CreatePipeline");
        if (m == null || createPipeline == null) return 0;

        MethodReference logEx = null;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.FullName == "System.Void UnityEngine.Debug::LogException(System.Exception)")
            {
                logEx = mr;
                break;
            }
        }
        if (logEx == null) return 0;

        var exType = logEx.Parameters[0].ParameterType;
        m.Body = new MethodBody(m) { InitLocals = true };
        var vRes = new VariableDefinition(m.ReturnType);
        m.Body.Variables.Add(vRes);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction tryStart = il.Create(OpCodes.Ldarg_0);
        Instruction handlerStart = il.Create(OpCodes.Call, logEx);
        Instruction afterTry = il.Create(OpCodes.Ldloc, vRes);

        il.Append(tryStart);
        il.Emit(OpCodes.Callvirt, createPipeline);
        il.Emit(OpCodes.Stloc, vRes);
        il.Emit(OpCodes.Leave, afterTry);

        il.Append(handlerStart);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, vRes);
        il.Emit(OpCodes.Leave, afterTry);

        il.Append(afterTry);
        il.Emit(OpCodes.Ret);

        m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = exType,
            TryStart = tryStart,
            TryEnd = handlerStart,
            HandlerStart = handlerStart,
            HandlerEnd = afterTry,
        });
        changed.Add(m);
        log.Add(Tag + " repaired RenderPipelineAsset::InternalCreatePipeline (removed Exception.get_Data)");
        return 1;
    }

    static int RepairFixedArray3Enumerate(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Poly2Tri.FixedArray3`1");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Enumerate" && x.HasBody);
        TypeDefinition iterDef = td.NestedTypes.FirstOrDefault(x => x.Name == "<Enumerate>c__Iterator0");
        if (m == null || iterDef == null) return 0;

        FieldDefinition fThisDef = iterDef.Fields.FirstOrDefault(f => f.Name == "<>f__this");
        FieldDefinition fPcDef = iterDef.Fields.FirstOrDefault(f => f.Name == "$PC");
        if (fThisDef == null || fPcDef == null) return 0;

        GenericParameter tp = td.GenericParameters[0];
        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);
        var iterInst = new GenericInstanceType(iterDef);
        iterInst.GenericArguments.Add(tp);

        var iterCtor = new MethodReference(".ctor", module.TypeSystem.Void, iterInst) { HasThis = true };
        var fThis = new FieldReference(fThisDef.Name, fThisDef.FieldType, iterInst);
        var fPc = new FieldReference(fPcDef.Name, fPcDef.FieldType, iterInst);

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Newobj, iterCtor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldobj, selfInst);
        il.Emit(OpCodes.Stfld, fThis);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_S, (sbyte)-2);
        il.Emit(OpCodes.Stfld, fPc);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired FixedArray3`1::Enumerate (closed generic ldobj FixedArray3`1<T>)");
        return 1;
    }

    static int StubRenderGraphResourcePoolLogResources(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                       List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("UnityEngine.Experimental.Rendering.RenderGraphModule.RenderGraphResourcePool`1");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "LogResources" && x.HasBody);
        if (m == null) return 0;
        m.Body = new MethodBody(m) { InitLocals = true };
        m.Body.GetILProcessor().Emit(OpCodes.Ret);
        changed.Add(m);
        log.Add(Tag + " stubbed RenderGraphResourcePool`1::LogResources");
        return 1;
    }

    static int RepairBaseFormatterCreateCallback(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                 List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Sirenix.Serialization.BaseFormatter`1");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "CreateCallback" && x.HasBody);
        TypeDefinition dcDef = td.NestedTypes.FirstOrDefault(x => x.Name == "<>c__DisplayClass11_0");
        TypeDefinition cbDef = td.NestedTypes.FirstOrDefault(x => x.Name == "SerializationCallback");
        if (m == null || dcDef == null || cbDef == null) return 0;

        FieldDefinition fInfoDef = dcDef.Fields.FirstOrDefault(f => f.Name == "info");
        MethodDefinition b0Def = dcDef.Methods.FirstOrDefault(x => x.Name == "<CreateCallback>b__0");
        MethodDefinition b1Def = dcDef.Methods.FirstOrDefault(x => x.Name == "<CreateCallback>b__1");
        if (fInfoDef == null || b0Def == null || b1Def == null) return 0;

        MethodReference getParams = null, getParamType = null, getTypeFromHandle = null, getIsByRef = null;
        TypeReference streamingCtx = null;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null)
            {
                if (mr.Name == "GetParameters") getParams = mr;
                else if (mr.Name == "get_ParameterType") getParamType = mr;
                else if (mr.Name == "GetTypeFromHandle") getTypeFromHandle = mr;
                else if (mr.Name == "get_IsByRef") getIsByRef = mr;
            }
            var tr = ins.Operand as TypeReference;
            if (tr != null && tr.FullName == "System.Runtime.Serialization.StreamingContext")
                streamingCtx = tr;
        }
        if (getParams == null || getParamType == null || getTypeFromHandle == null ||
            getIsByRef == null || streamingCtx == null)
        {
            errors.Add(Tag + ": BaseFormatter`1::CreateCallback missing expected references");
            return 0;
        }

        GenericParameter tp = td.GenericParameters[0];
        var dcInst = new GenericInstanceType(dcDef);
        dcInst.GenericArguments.Add(tp);
        var cbInst = new GenericInstanceType(cbDef);
        cbInst.GenericArguments.Add(tp);

        var dcCtor = new MethodReference(".ctor", module.TypeSystem.Void, dcInst) { HasThis = true };
        var fInfo = new FieldReference(fInfoDef.Name, fInfoDef.FieldType, dcInst);
        var cbCtor = new MethodReference(".ctor", module.TypeSystem.Void, cbInst) { HasThis = true };
        cbCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        cbCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));

        Func<MethodDefinition, MethodReference> instDcMethod = def =>
        {
            var r = new MethodReference(def.Name, def.ReturnType, dcInst) { HasThis = true };
            foreach (ParameterDefinition p in def.Parameters)
                r.Parameters.Add(new ParameterDefinition(p.ParameterType));
            return r;
        };
        MethodReference b0Ref = instDcMethod(b0Def);
        MethodReference b1Ref = instDcMethod(b1Def);

        m.Body = new MethodBody(m) { InitLocals = true };
        var vDc = new VariableDefinition(dcInst);
        var vParams = new VariableDefinition(getParams.ReturnType);
        m.Body.Variables.Add(vDc);
        m.Body.Variables.Add(vParams);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction checkOne = il.Create(OpCodes.Ldloc, vParams);
        Instruction retNull = il.Create(OpCodes.Ldnull);

        // var dc = new <>c__DisplayClass11_0<T> { info = info };
        il.Emit(OpCodes.Newobj, dcCtor);
        il.Emit(OpCodes.Stloc, vDc);
        il.Emit(OpCodes.Ldloc, vDc);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stfld, fInfo);

        // ParameterInfo[] parameters = info.GetParameters();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getParams);
        il.Emit(OpCodes.Stloc, vParams);

        // if (parameters.Length == 0) return new SerializationCallback(dc, dc.<CreateCallback>b__0);
        il.Emit(OpCodes.Ldloc, vParams);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Brtrue, checkOne);
        il.Emit(OpCodes.Ldloc, vDc);
        il.Emit(OpCodes.Ldftn, b0Ref);
        il.Emit(OpCodes.Newobj, cbCtor);
        il.Emit(OpCodes.Ret);

        // if (parameters.Length == 1 && parameters[0].ParameterType == typeof(StreamingContext) && !parameters[0].ParameterType.IsByRef)
        //     return new SerializationCallback(dc, dc.<CreateCallback>b__1);
        il.Append(checkOne);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, retNull);
        il.Emit(OpCodes.Ldloc, vParams);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, getParamType);
        il.Emit(OpCodes.Ldtoken, streamingCtx);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, retNull);
        il.Emit(OpCodes.Ldloc, vParams);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, getParamType);
        il.Emit(OpCodes.Callvirt, getIsByRef);
        il.Emit(OpCodes.Brtrue, retNull);
        il.Emit(OpCodes.Ldloc, vDc);
        il.Emit(OpCodes.Ldftn, b1Ref);
        il.Emit(OpCodes.Newobj, cbCtor);
        il.Emit(OpCodes.Ret);

        il.Append(retNull);
        il.Emit(OpCodes.Ret);

        changed.Add(m);

        // Also repair b__0 and b__1 so they unbox/store back into `ref T value` instead of __Rewind::Opaque(0).
        MethodReference methodInvoke = null;
        foreach (Instruction ins in b0Def.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.Name == "Invoke" && mr.Parameters.Count == 2) { methodInvoke = mr; break; }
        }
        if (methodInvoke != null)
        {
            GenericParameter dtp = dcDef.GenericParameters[0];
            var dcSelf = new GenericInstanceType(dcDef);
            dcSelf.GenericArguments.Add(dtp);
            var fInfoSelf = new FieldReference(fInfoDef.Name, fInfoDef.FieldType, dcSelf);

            // b__0(ref T value, StreamingContext context):
            //   object obj = value; this.info.Invoke(obj, null); value = (T)obj;
            b0Def.Body = new MethodBody(b0Def) { InitLocals = true };
            var vObj0 = new VariableDefinition(module.TypeSystem.Object);
            b0Def.Body.Variables.Add(vObj0);
            ILProcessor il0 = b0Def.Body.GetILProcessor();
            il0.Emit(OpCodes.Ldarg_1);
            il0.Emit(OpCodes.Ldobj, dtp);
            il0.Emit(OpCodes.Box, dtp);
            il0.Emit(OpCodes.Stloc, vObj0);
            il0.Emit(OpCodes.Ldarg_0);
            il0.Emit(OpCodes.Ldfld, fInfoSelf);
            il0.Emit(OpCodes.Ldloc, vObj0);
            il0.Emit(OpCodes.Ldnull);
            il0.Emit(OpCodes.Callvirt, methodInvoke);
            il0.Emit(OpCodes.Pop);
            il0.Emit(OpCodes.Ldarg_1);
            il0.Emit(OpCodes.Ldloc, vObj0);
            il0.Emit(OpCodes.Unbox_Any, dtp);
            il0.Emit(OpCodes.Stobj, dtp);
            il0.Emit(OpCodes.Ret);
            changed.Add(b0Def);

            // b__1(ref T value, StreamingContext context):
            //   object obj = value; this.info.Invoke(obj, new object[] { context }); value = (T)obj;
            b1Def.Body = new MethodBody(b1Def) { InitLocals = true };
            var vObj1 = new VariableDefinition(module.TypeSystem.Object);
            var vArgs1 = new VariableDefinition(new ArrayType(module.TypeSystem.Object));
            b1Def.Body.Variables.Add(vObj1);
            b1Def.Body.Variables.Add(vArgs1);
            ILProcessor il1 = b1Def.Body.GetILProcessor();
            il1.Emit(OpCodes.Ldarg_1);
            il1.Emit(OpCodes.Ldobj, dtp);
            il1.Emit(OpCodes.Box, dtp);
            il1.Emit(OpCodes.Stloc, vObj1);
            il1.Emit(OpCodes.Ldc_I4_1);
            il1.Emit(OpCodes.Newarr, module.TypeSystem.Object);
            il1.Emit(OpCodes.Stloc, vArgs1);
            il1.Emit(OpCodes.Ldloc, vArgs1);
            il1.Emit(OpCodes.Ldc_I4_0);
            il1.Emit(OpCodes.Ldarg_2);
            il1.Emit(OpCodes.Box, streamingCtx);
            il1.Emit(OpCodes.Stelem_Ref);
            il1.Emit(OpCodes.Ldarg_0);
            il1.Emit(OpCodes.Ldfld, fInfoSelf);
            il1.Emit(OpCodes.Ldloc, vObj1);
            il1.Emit(OpCodes.Ldloc, vArgs1);
            il1.Emit(OpCodes.Callvirt, methodInvoke);
            il1.Emit(OpCodes.Pop);
            il1.Emit(OpCodes.Ldarg_1);
            il1.Emit(OpCodes.Ldloc, vObj1);
            il1.Emit(OpCodes.Unbox_Any, dtp);
            il1.Emit(OpCodes.Stobj, dtp);
            il1.Emit(OpCodes.Ret);
            changed.Add(b1Def);
        }

        log.Add(Tag + " repaired BaseFormatter`1::CreateCallback + b__0/b__1");
        return 1;
    }
}
