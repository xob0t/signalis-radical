// Initial SDL2 P/Invoke stub pass for Rewired_Core.dll.
//
// With Rewired_Windows dropped by Platform.cs, Rewired_Core falls back to Unity legacy Input.
// Stubs its 110 Linux/Windows SDL2 P/Invokes so no native SDL2 dependency remains.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class RewiredStub
{
    const string Tag = "REWIREDSTUB";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;

        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasPInvokeInfo || method.PInvokeInfo.Module == null) continue;
                string modName = method.PInvokeInfo.Module.Name;
                if (!modName.StartsWith("SDL2", StringComparison.OrdinalIgnoreCase) &&
                    !modName.StartsWith("libSDL2", StringComparison.OrdinalIgnoreCase)) continue;

                method.PInvokeInfo = null;
                method.Attributes &= ~MethodAttributes.PInvokeImpl;
                method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
                method.Body = new MethodBody(method) { InitLocals = true };
                ILProcessor il = method.Body.GetILProcessor();

                foreach (ParameterDefinition p in method.Parameters)
                {
                    if (!p.IsOut || !p.ParameterType.IsByReference) continue;
                    TypeReference elem = ((ByReferenceType)p.ParameterType).ElementType;
                    il.Emit(OpCodes.Ldarg, p);
                    if (elem.IsValueType)
                    {
                        il.Emit(OpCodes.Initobj, elem);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Stind_Ref);
                    }
                }

                foreach (Instruction def in PlatformStubs.Default(method.Body, method.ReturnType))
                    il.Append(def);
                il.Emit(OpCodes.Ret);

                changed.Add(method);
                n++;
            }
        }

        // Stub PS4-only joystick constructor (contains unrecovered __Rewind::Opaque<Int64> delegate pointers).
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            if (type.FullName != "Rewired.Platforms.PS4.PS4InputSource/LyCIqIDJtLWQqrFEYaPMYMsNSIg") continue;
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.IsConstructor || method.IsStatic || !method.HasBody) continue;
                MethodReference baseCtor = null;
                foreach (Instruction ins in method.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == ".ctor" &&
                        mr.DeclaringType.FullName == "Rewired.Platforms.Custom.CustomInputSource/Joystick")
                    {
                        baseCtor = mr;
                        break;
                    }
                }
                if (baseCtor == null) continue;
                method.Body = new MethodBody(method) { InitLocals = true };
                ILProcessor il = method.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                foreach (ParameterDefinition bp in baseCtor.Parameters)
                    foreach (Instruction def in PlatformStubs.Default(method.Body, bp.ParameterType))
                        il.Append(def);
                il.Emit(OpCodes.Call, baseCtor);
                il.Emit(OpCodes.Ret);
                changed.Add(method);
                log.Add(Tag + " stubbed PS4 controller ctor " + Repairs.Engine.Name(method));
                n++;
            }
        }

        n += FixInputManagerCatch(module, changed, log, errors);
        n += FixReInputInitCatch(module, changed, log, errors);
        n += FixValueWatcher(module, changed, log, errors);
        n += FixSafeDelegates(module, changed, log, errors);
        n += FixRewiredInitHelpers(module, changed, log, errors);
        n += FixADictionaryInsert(module, changed, log, errors);
        n += FixEnumHelpers(module, changed, log, errors);
        n += FixUnityToolsAndCloning(module, changed, log, errors);
        n += FixCoreInputManager2DArrays(module, changed, log, errors);
        n += FixPlayerControllerAndMaps(module, changed, log, errors);
        n += FixMiscRewiredGaps(module, changed, log, errors);
        n += FixJoystickAndHardwareMapGaps(module, changed, log, errors);
        n += FixSerializedMethodOverrides(module, changed, log, errors);
        n += FixUnityJoystickAxisPoller(module, changed, log, errors);
        n += FixJoystickDeviceInstanceGuid(module, changed, log, errors);
        n += FixCompoundElementGenericGetters(module, changed, log, errors);
        n += FixControllerTemplateCtor(module, changed, log, errors);
        n += FixAxisCalibrationFloatBitcast(module, changed, log, errors);
        n += FixInputMapperAndElementAssignmentGaps(module, changed, log, errors);

        PlatformStubs.CheckStacks(changed, Tag, errors);
        if (errors.Count > 0) return n;

        n += PlatformStubs.Drop(module, new string[0], new[] { "SDL2", "libSDL2" }, Tag, log, errors);
        log.Add(Tag + " stubbed " + changed.Count + " SDL2 P/Invokes & Rewired fixes");
        return n;
    }

    // InputManager_Base::dwHOFmApnpWkXreTmwZYsRXRrow() catch (Exception) block reused V13
    // (Rewired.Platforms.Platform, 32-bit int) to pass the caught Exception (V4), truncating
    // the 64-bit Exception* to 32 bits and crashing with 0xc0000005. Load V4 directly and drop
    // the dead __native_0x180250F0C / V13 store.
    static int FixInputManagerCatch(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Rewired.InputManager_Base");
        if (td == null) { errors.Add(Tag + ": no Rewired.InputManager_Base"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "dwHOFmApnpWkXreTmwZYsRXRrow" && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no InputManager_Base::dwHOFmApnpWkXreTmwZYsRXRrow"); return 0; }

        MethodBody body = m.Body;
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(
            h => h.HandlerType == ExceptionHandlerType.Catch && h.HandlerStart != null);
        if (eh == null) { errors.Add(Tag + ": no catch handler in InputManager_Base::dwHOFmApnpWkXreTmwZYsRXRrow"); return 0; }

        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        if (startIdx < 0 || endIdx <= startIdx) { errors.Add(Tag + ": invalid catch range"); return 0; }

        // HandlerStart is `stloc.s V4` (the caught Exception).
        VariableDefinition exVar = null;
        Instruction first = insns[startIdx];
        if (first.OpCode == OpCodes.Stloc || first.OpCode == OpCodes.Stloc_S)
            exVar = first.Operand as VariableDefinition;
        if (exVar == null) { errors.Add(Tag + ": unexpected catch start opcode in InputManager_Base"); return 0; }

        // Find the `callvirt ...wiikQiEpjWuMqfGsBlXDmiJaFBs` and its `leave` inside the handler.
        int callIdx = -1;
        Instruction leaveTarget = null;
        for (int i = startIdx + 1; i < endIdx; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (mr != null && mr.Name == "wiikQiEpjWuMqfGsBlXDmiJaFBs")
            {
                callIdx = i;
                if (i + 1 < endIdx && (insns[i + 1].OpCode == OpCodes.Leave || insns[i + 1].OpCode == OpCodes.Leave_S))
                    leaveTarget = insns[i + 1].Operand as Instruction;
                break;
            }
        }
        if (callIdx < startIdx + 5 || leaveTarget == null)
        {
            errors.Add(Tag + ": could not locate error handler call/leave in InputManager_Base::dwHOFmApnpWkXreTmwZYsRXRrow");
            return 0;
        }

        // Replace the catch handler body after `stloc exVar` with:
        //   ldarg.0; ldc.i4.0; ldstr "initialization"; ldloc exVar; callvirt wiikQiEpjWuMqfGsBlXDmiJaFBs; leave leaveTarget
        Repairs.Cleanup.LongBranches(body);
        Instruction callIns = insns[callIdx];
        var errCall = (MethodReference)callIns.Operand;

        // Nop everything after stloc exVar up to endIdx, then emit clean sequence right after stloc exVar.
        for (int i = startIdx + 1; i < endIdx; i++)
        {
            insns[i].OpCode = OpCodes.Nop;
            insns[i].Operand = null;
        }
        ILProcessor il = body.GetILProcessor();
        Instruction cur = first;
        Instruction[] seq = new[]
        {
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Ldstr, "initialization"),
            il.Create(OpCodes.Ldloc, exVar),
            il.Create(OpCodes.Callvirt, errCall),
            il.Create(OpCodes.Leave, leaveTarget),
        };
        foreach (Instruction ins in seq)
        {
            il.InsertAfter(cur, ins);
            cur = ins;
        }

        // Strip stale __Rewind::Note if present at IL_0000
        if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
        {
            var noteMr = insns[1].Operand as MethodReference;
            if (noteMr != null && noteMr.DeclaringType.FullName == "__Rewind" && noteMr.Name == "Note")
            {
                insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
            }
        }

        changed.Add(m);
        log.Add(Tag + " fixed InputManager_Base::dwHOFmApnpWkXreTmwZYsRXRrow catch handler (direct Exception V4)");
        return 1;
    }

    // Rewired.ReInput::dwHOFmApnpWkXreTmwZYsRXRrow() catch (Exception) block had unrecovered
    // __ExceptionStackPush / __ExceptionStackTop / __native_0x180250F0C instead of a plain rethrow.
    static int FixReInputInitCatch(ModuleDefinition module, ISet<MethodDefinition> changed,
                                   List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Rewired.ReInput");
        if (td == null) { errors.Add(Tag + ": no Rewired.ReInput"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "dwHOFmApnpWkXreTmwZYsRXRrow" && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no ReInput::dwHOFmApnpWkXreTmwZYsRXRrow"); return 0; }

        MethodBody body = m.Body;
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(
            h => h.HandlerType == ExceptionHandlerType.Catch && h.HandlerStart != null);
        if (eh == null) { errors.Add(Tag + ": no catch handler in ReInput::dwHOFmApnpWkXreTmwZYsRXRrow"); return 0; }

        var insns = body.Instructions;
        int startIdx = insns.IndexOf(eh.HandlerStart);
        int endIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        if (startIdx < 0 || endIdx <= startIdx) { errors.Add(Tag + ": invalid catch range in ReInput"); return 0; }

        Instruction first = insns[startIdx];
        VariableDefinition exVar = null;
        if (first.OpCode == OpCodes.Stloc_0) exVar = body.Variables[0];
        else if (first.OpCode == OpCodes.Stloc_1) exVar = body.Variables[1];
        else if (first.OpCode == OpCodes.Stloc_2) exVar = body.Variables[2];
        else if (first.OpCode == OpCodes.Stloc_3) exVar = body.Variables[3];
        else if (first.OpCode == OpCodes.Stloc || first.OpCode == OpCodes.Stloc_S) exVar = first.Operand as VariableDefinition;
        if (exVar == null) { errors.Add(Tag + ": unexpected catch start in ReInput"); return 0; }

        FieldDefinition fInit1 = td.Fields.FirstOrDefault(f => f.Name == "cyyBkkdxKBBsyXCzMlRPgcvSIBjT");
        FieldDefinition fInit2 = td.Fields.FirstOrDefault(f => f.Name == "tZbiVXQgsxcrAJcjdvpazoGbHzo");
        if (fInit1 == null || fInit2 == null) { errors.Add(Tag + ": ReInput missing init flag fields"); return 0; }

        Repairs.Cleanup.LongBranches(body);
        for (int i = startIdx + 1; i < endIdx; i++)
        {
            insns[i].OpCode = OpCodes.Nop;
            insns[i].Operand = null;
        }
        ILProcessor il = body.GetILProcessor();
        Instruction cur = first;
        Instruction[] seq = new[]
        {
            il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Stsfld, fInit1),
            il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Stsfld, fInit2),
            il.Create(OpCodes.Rethrow),
        };
        foreach (Instruction ins in seq)
        {
            il.InsertAfter(cur, ins);
            cur = ins;
        }
        if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
        {
            var noteMr = insns[1].Operand as MethodReference;
            if (noteMr != null && noteMr.DeclaringType.FullName == "__Rewind" && noteMr.Name == "Note")
            {
                insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
            }
        }
        changed.Add(m);
        log.Add(Tag + " fixed ReInput::dwHOFmApnpWkXreTmwZYsRXRrow catch handler (clean rethrow)");
        return 1;
    }

    // Rewired's SafeDelegate<T> and SafeAction / SafeAction<T> / SafeAction<T,T2> had unrecovered
    // __undefined() / __call_indirect gaps. Back SafeDelegate<T> with a clean System.Delegate field
    // and repair all add/remove/clear/count/invoke/operator methods.
    static int FixSafeDelegates(ModuleDefinition module, ISet<MethodDefinition> changed,
                                List<string> log, List<string> errors)
    {
        TypeDefinition sd = module.GetType("Rewired.Utils.SafeDelegate`1");
        if (sd == null) { errors.Add(Tag + ": no SafeDelegate`1"); return 0; }
        GenericParameter sdTp = sd.GenericParameters[0];
        var sdSelf = new GenericInstanceType(sd);
        sdSelf.GenericArguments.Add(sdTp);

        var delType = new TypeReference("System", "Delegate", module, module.TypeSystem.CoreLibrary);
        var delCombine = new MethodReference("Combine", delType, delType) { HasThis = false };
        delCombine.Parameters.Add(new ParameterDefinition(delType));
        delCombine.Parameters.Add(new ParameterDefinition(delType));
        var delRemove = new MethodReference("Remove", delType, delType) { HasThis = false };
        delRemove.Parameters.Add(new ParameterDefinition(delType));
        delRemove.Parameters.Add(new ParameterDefinition(delType));
        var delGetInvList = new MethodReference("GetInvocationList", new ArrayType(delType), delType) { HasThis = true };
        var delGetTarget = new MethodReference("get_Target", module.TypeSystem.Object, delType) { HasThis = true };

        var fComb = new FieldDefinition("_radicalDelegate", FieldAttributes.Family, delType);
        sd.Fields.Add(fComb);
        var fCombRef = new FieldReference(fComb.Name, fComb.FieldType, sdSelf);

        int count = 0;

        // Repair SafeDelegate`1 copy constructor so Options.Copy() / MiscTools.Clone() preserves
        // _radicalDelegate across SafeAction / SafePredicate`1 / SafeFunc`2 clones.
        MethodDefinition mCopyCtor = sd.Methods.FirstOrDefault(m =>
            m.IsConstructor && !m.IsStatic && m.HasBody && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType.GetElementType().FullName == sd.FullName);
        FieldDefinition fErrHCopy = sd.Fields.FirstOrDefault(f => f.Name == "YQmFurxPQGCzcbiDCAoJoXFxRCn");
        if (mCopyCtor != null && fErrHCopy != null)
        {
            var defCtorRef = new MethodReference(".ctor", module.TypeSystem.Void, sdSelf) { HasThis = true };
            var errHCopyRef = new FieldReference(fErrHCopy.Name, fErrHCopy.FieldType, sdSelf);
            var aneCopyType = new TypeReference("System", "ArgumentNullException", module, module.TypeSystem.CoreLibrary);
            var aneCopyCtor = new MethodReference(".ctor", module.TypeSystem.Void, aneCopyType) { HasThis = true };
            aneCopyCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

            mCopyCtor.Body = new MethodBody(mCopyCtor) { InitLocals = true };
            var vEh = new VariableDefinition(fErrHCopy.FieldType);
            mCopyCtor.Body.Variables.Add(vEh);
            ILProcessor il = mCopyCtor.Body.GetILProcessor();
            Instruction srcOk = il.Create(OpCodes.Ldarg_1);
            Instruction copyDel = il.Create(OpCodes.Ldarg_0);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, defCtorRef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, srcOk);
            il.Emit(OpCodes.Ldstr, "source");
            il.Emit(OpCodes.Newobj, aneCopyCtor);
            il.Emit(OpCodes.Throw);

            il.Append(srcOk);
            il.Emit(OpCodes.Ldfld, errHCopyRef);
            il.Emit(OpCodes.Stloc, vEh);
            il.Emit(OpCodes.Ldloc, vEh);
            il.Emit(OpCodes.Brfalse, copyDel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vEh);
            il.Emit(OpCodes.Stfld, errHCopyRef);

            il.Append(copyDel);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Stfld, fCombRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mCopyCtor);
            count++;
        }
        else errors.Add(Tag + ": SafeDelegate`1 copy constructor missing");

        // Repair SafeDelegate`1::RemoveDelegateOrAllDelegatesFromAnObject(object) to filter
        // _radicalDelegate directly (eliminates __Rewind gaps reachable from InputMapper::RemoveEventListeners).
        MethodDefinition mRemObj = sd.Methods.FirstOrDefault(m =>
            m.Name == "RemoveDelegateOrAllDelegatesFromAnObject" && m.HasBody && m.Parameters.Count == 1);
        if (mRemObj != null)
        {
            mRemObj.Body = new MethodBody(mRemObj) { InitLocals = true };
            var vCur = new VariableDefinition(delType);
            var vList = new VariableDefinition(new ArrayType(delType));
            var vKept = new VariableDefinition(delType);
            var vIdx = new VariableDefinition(module.TypeSystem.Int32);
            var vItem = new VariableDefinition(delType);
            mRemObj.Body.Variables.Add(vCur);
            mRemObj.Body.Variables.Add(vList);
            mRemObj.Body.Variables.Add(vKept);
            mRemObj.Body.Variables.Add(vIdx);
            mRemObj.Body.Variables.Add(vItem);

            ILProcessor il = mRemObj.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            Instruction loopCond = il.Create(OpCodes.Ldloc, vIdx);
            Instruction loopBody = il.Create(OpCodes.Ldloc, vList);
            Instruction nextIter = il.Create(OpCodes.Ldloc, vIdx);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Stloc, vCur);
            il.Emit(OpCodes.Ldloc, vCur);
            il.Emit(OpCodes.Brfalse, done);

            il.Emit(OpCodes.Ldloc, vCur);
            il.Emit(OpCodes.Callvirt, delGetInvList);
            il.Emit(OpCodes.Stloc, vList);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stloc, vKept);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vIdx);
            il.Emit(OpCodes.Br, loopCond);

            il.Append(loopBody);
            il.Emit(OpCodes.Ldloc, vIdx);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, vItem);
            il.Emit(OpCodes.Ldloc, vItem);
            il.Emit(OpCodes.Brfalse, nextIter);
            il.Emit(OpCodes.Ldloc, vItem);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Beq, nextIter);
            il.Emit(OpCodes.Ldloc, vItem);
            il.Emit(OpCodes.Callvirt, delGetTarget);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Beq, nextIter);
            il.Emit(OpCodes.Ldloc, vKept);
            il.Emit(OpCodes.Ldloc, vItem);
            il.Emit(OpCodes.Call, delCombine);
            il.Emit(OpCodes.Stloc, vKept);

            il.Append(nextIter);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vIdx);

            il.Append(loopCond);
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Blt, loopBody);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vKept);
            il.Emit(OpCodes.Stfld, fCombRef);
            il.Append(done);
            changed.Add(mRemObj);
            count++;
        }
        else errors.Add(Tag + ": SafeDelegate`1::RemoveDelegateOrAllDelegatesFromAnObject missing");

        MethodDefinition mAdd = sd.Methods.FirstOrDefault(m => m.Name == "AddDelegate" && m.HasBody);
        if (mAdd != null)
        {
            mAdd.Body = new MethodBody(mAdd) { InitLocals = true };
            ILProcessor il = mAdd.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Box, sdTp);
            il.Emit(OpCodes.Isinst, delType);
            il.Emit(OpCodes.Call, delCombine);
            il.Emit(OpCodes.Stfld, fCombRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mAdd);
            count++;
        }

        MethodDefinition mRem = sd.Methods.FirstOrDefault(m => m.Name == "RemoveDelegate" && m.HasBody);
        if (mRem != null)
        {
            mRem.Body = new MethodBody(mRem) { InitLocals = true };
            ILProcessor il = mRem.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Box, sdTp);
            il.Emit(OpCodes.Isinst, delType);
            il.Emit(OpCodes.Call, delRemove);
            il.Emit(OpCodes.Stfld, fCombRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mRem);
            count++;
        }

        MethodDefinition mClear = sd.Methods.FirstOrDefault(m => m.Name == "Clear" && m.HasBody);
        if (mClear != null)
        {
            mClear.Body = new MethodBody(mClear) { InitLocals = true };
            ILProcessor il = mClear.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stfld, fCombRef);
            il.Emit(OpCodes.Ret);
            changed.Add(mClear);
            count++;
        }

        MethodDefinition mGetComb = sd.Methods.FirstOrDefault(m => m.Name == "GetCombinedDelegate" && m.HasBody);
        if (mGetComb != null)
        {
            mGetComb.Body = new MethodBody(mGetComb) { InitLocals = true };
            ILProcessor il = mGetComb.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Isinst, sdTp);
            il.Emit(OpCodes.Unbox_Any, sdTp);
            il.Emit(OpCodes.Ret);
            changed.Add(mGetComb);
            count++;
        }

        MethodDefinition mCount = sd.Methods.FirstOrDefault(m => m.Name == "get_Count" && m.HasBody);
        if (mCount != null)
        {
            mCount.Body = new MethodBody(mCount) { InitLocals = true };
            ILProcessor il = mCount.Body.GetILProcessor();
            Instruction notNull = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Brtrue, notNull);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.Append(notNull);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Callvirt, delGetInvList);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ret);
            changed.Add(mCount);
            count++;
        }

        // Helper for SafeAction / SafeAction`1 / SafeAction`2
        Action<string> fixSafeAction = typeName =>
        {
            TypeDefinition sa = module.GetType(typeName);
            if (sa == null) return;
            TypeReference saType = sa;
            if (sa.HasGenericParameters)
            {
                var git = new GenericInstanceType(sa);
                foreach (var gp in sa.GenericParameters) git.GenericArguments.Add(gp);
                saType = git;
            }
            var baseGit = sa.BaseType as GenericInstanceType;
            if (baseGit == null || baseGit.GenericArguments.Count != 1) return;
            TypeReference actionType = baseGit.GenericArguments[0];

            var fCombBase = new FieldReference(fComb.Name, fComb.FieldType, baseGit);
            var addDelRef = new MethodReference("AddDelegate", module.TypeSystem.Void, baseGit) { HasThis = true };
            addDelRef.Parameters.Add(new ParameterDefinition(sdTp));
            var remDelRef = new MethodReference("RemoveDelegate", module.TypeSystem.Void, baseGit) { HasThis = true };
            remDelRef.Parameters.Add(new ParameterDefinition(sdTp));
            var saCtorDef = sa.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
            if (saCtorDef == null) return;
            MethodReference saCtor = sa.HasGenericParameters
                ? new MethodReference(".ctor", module.TypeSystem.Void, saType) { HasThis = true }
                : (MethodReference)saCtorDef;

            // Invoke(...)
            MethodDefinition invM = sa.Methods.FirstOrDefault(m => m.Name == "Invoke" && m.HasBody);
            if (invM != null)
            {
                var actionInv = new MethodReference("Invoke", module.TypeSystem.Void, actionType) { HasThis = true };
                var actionGit = actionType as GenericInstanceType;
                if (actionGit != null)
                {
                    for (int k = 0; k < actionGit.GenericArguments.Count; k++)
                    {
                        var agp = new GenericParameter("T" + k, actionGit.ElementType);
                        if (actionGit.ElementType.GenericParameters.Count <= k)
                            actionGit.ElementType.GenericParameters.Add(agp);
                        actionInv.Parameters.Add(new ParameterDefinition(actionGit.ElementType.GenericParameters[k]));
                    }
                }
                invM.Body = new MethodBody(invM) { InitLocals = true };
                var vAct = new VariableDefinition(actionType);
                invM.Body.Variables.Add(vAct);
                ILProcessor il = invM.Body.GetILProcessor();
                Instruction done = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCombBase);
                il.Emit(OpCodes.Isinst, actionType);
                il.Emit(OpCodes.Stloc, vAct);
                il.Emit(OpCodes.Ldloc, vAct);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldloc, vAct);
                for (int p = 0; p < invM.Parameters.Count; p++)
                    il.Emit(OpCodes.Ldarg, invM.Parameters[p]);
                il.Emit(OpCodes.Callvirt, actionInv);
                il.Append(done);
                changed.Add(invM);
                count++;
            }

            // op_Addition(SafeAction eventList, Action listener)
            MethodDefinition opAdd = sa.Methods.FirstOrDefault(m => m.Name == "op_Addition" && m.HasBody);
            if (opAdd != null)
            {
                opAdd.Body = new MethodBody(opAdd) { InitLocals = true };
                var vList = new VariableDefinition(saType);
                opAdd.Body.Variables.Add(vList);
                ILProcessor il = opAdd.Body.GetILProcessor();
                Instruction haveList = il.Create(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Stloc, vList);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Brtrue, haveList);
                il.Emit(OpCodes.Newobj, saCtor);
                il.Emit(OpCodes.Stloc, vList);
                il.Append(haveList);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, addDelRef);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Ret);
                changed.Add(opAdd);
                count++;
            }

            // op_Subtraction(SafeAction eventList, Action listener)
            MethodDefinition opSub = sa.Methods.FirstOrDefault(m => m.Name == "op_Subtraction" && m.HasBody);
            if (opSub != null)
            {
                opSub.Body = new MethodBody(opSub) { InitLocals = true };
                ILProcessor il = opSub.Body.GetILProcessor();
                Instruction notNull = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brtrue, notNull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                il.Append(notNull);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, remDelRef);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ret);
                changed.Add(opSub);
                count++;
            }

            // op_Implicit (both directions)
            foreach (MethodDefinition opImp in sa.Methods.Where(m => m.Name == "op_Implicit" && m.HasBody))
            {
                opImp.Body = new MethodBody(opImp) { InitLocals = true };
                ILProcessor il = opImp.Body.GetILProcessor();
                Instruction notNull = il.Create(OpCodes.Nop);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brtrue, notNull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                il.Append(notNull);
                if (opImp.ReturnType.FullName == actionType.FullName)
                {
                    // SafeAction -> Action
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fCombBase);
                    il.Emit(OpCodes.Isinst, actionType);
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    // Action -> SafeAction
                    var vSa = new VariableDefinition(saType);
                    opImp.Body.Variables.Add(vSa);
                    il.Emit(OpCodes.Newobj, saCtor);
                    il.Emit(OpCodes.Stloc, vSa);
                    il.Emit(OpCodes.Ldloc, vSa);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Callvirt, addDelRef);
                    il.Emit(OpCodes.Ldloc, vSa);
                    il.Emit(OpCodes.Ret);
                }
                changed.Add(opImp);
                count++;
            }
        };

        fixSafeAction("Rewired.Utils.SafeAction");
        fixSafeAction("Rewired.Utils.SafeAction`1");
        fixSafeAction("Rewired.Utils.SafeAction`2");

        // Repair SafeDelegate`1::Invoke(Action<object, T>) to iterate _radicalDelegate without __Rewind gaps.
        MethodDefinition mSdInvoke = sd.Methods.FirstOrDefault(
            m => m.Name == "Invoke" && m.Parameters.Count == 1 && m.HasBody);
        FieldDefinition fErrH = sd.Fields.FirstOrDefault(f => f.Name == "YQmFurxPQGCzcbiDCAoJoXFxRCn");
        TypeDefinition loggerTd = module.GetType("Rewired.Logger");
        MethodDefinition logErr2 = loggerTd == null ? null : loggerTd.Methods.FirstOrDefault(
            m => m.Name == "LogError" && m.Parameters.Count == 2);
        if (mSdInvoke != null && fErrH != null && logErr2 != null)
        {
            var errHRef = new FieldReference(fErrH.Name, fErrH.FieldType, sdSelf);
            var actObjT = (GenericInstanceType)mSdInvoke.Parameters[0].ParameterType;
            var actObjTInv = new MethodReference("Invoke", module.TypeSystem.Void, actObjT) { HasThis = true };
            if (actObjT.ElementType.GenericParameters.Count < 2)
            {
                actObjT.ElementType.GenericParameters.Clear();
                actObjT.ElementType.GenericParameters.Add(new GenericParameter("T1", actObjT.ElementType));
                actObjT.ElementType.GenericParameters.Add(new GenericParameter("T2", actObjT.ElementType));
            }
            actObjTInv.Parameters.Add(new ParameterDefinition(actObjT.ElementType.GenericParameters[0]));
            actObjTInv.Parameters.Add(new ParameterDefinition(actObjT.ElementType.GenericParameters[1]));

            var exType = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary);
            var errHGit = (GenericInstanceType)fErrH.FieldType;
            if (errHGit.ElementType.GenericParameters.Count < 1)
                errHGit.ElementType.GenericParameters.Add(new GenericParameter("T", errHGit.ElementType));
            var errHInv = new MethodReference("Invoke", module.TypeSystem.Void, errHGit) { HasThis = true };
            errHInv.Parameters.Add(new ParameterDefinition(errHGit.ElementType.GenericParameters[0]));

            var aneType = new TypeReference("System", "ArgumentNullException", module, module.TypeSystem.CoreLibrary);
            var aneCtor = new MethodReference(".ctor", module.TypeSystem.Void, aneType) { HasThis = true };
            aneCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

            mSdInvoke.Body = new MethodBody(mSdInvoke) { InitLocals = true };
            var vDel = new VariableDefinition(delType);
            var vList = new VariableDefinition(new ArrayType(delType));
            var vIdx = new VariableDefinition(module.TypeSystem.Int32);
            var vEx = new VariableDefinition(exType);
            var vEh = new VariableDefinition(fErrH.FieldType);
            mSdInvoke.Body.Variables.Add(vDel);
            mSdInvoke.Body.Variables.Add(vList);
            mSdInvoke.Body.Variables.Add(vIdx);
            mSdInvoke.Body.Variables.Add(vEx);
            mSdInvoke.Body.Variables.Add(vEh);

            ILProcessor il = mSdInvoke.Body.GetILProcessor();
            Instruction cbOk = il.Create(OpCodes.Ldarg_0);
            Instruction done = il.Create(OpCodes.Ret);
            Instruction loopCond = il.Create(OpCodes.Ldloc, vIdx);
            Instruction tryStart = il.Create(OpCodes.Ldarg_1);
            Instruction catchStart = il.Create(OpCodes.Stloc, vEx);
            Instruction logDirect = il.Create(OpCodes.Ldloc, vEx);
            Instruction nextIter = il.Create(OpCodes.Ldloc, vIdx);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, cbOk);
            il.Emit(OpCodes.Ldstr, "invokeCallback");
            il.Emit(OpCodes.Newobj, aneCtor);
            il.Emit(OpCodes.Throw);

            il.Append(cbOk);
            il.Emit(OpCodes.Ldfld, fCombRef);
            il.Emit(OpCodes.Stloc, vDel);
            il.Emit(OpCodes.Ldloc, vDel);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldloc, vDel);
            il.Emit(OpCodes.Callvirt, delGetInvList);
            il.Emit(OpCodes.Stloc, vList);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vIdx);
            il.Emit(OpCodes.Br, loopCond);

            il.Append(tryStart);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Ldloc, vIdx);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Unbox_Any, sdTp);
            il.Emit(OpCodes.Callvirt, actObjTInv);
            il.Emit(OpCodes.Leave, nextIter);

            il.Append(catchStart);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, errHRef);
            il.Emit(OpCodes.Stloc, vEh);
            il.Emit(OpCodes.Ldloc, vEh);
            il.Emit(OpCodes.Brfalse, logDirect);
            il.Emit(OpCodes.Ldloc, vEh);
            il.Emit(OpCodes.Ldloc, vEx);
            il.Emit(OpCodes.Callvirt, errHInv);
            il.Emit(OpCodes.Leave, nextIter);

            il.Append(logDirect);
            il.Emit(OpCodes.Ldloc, vEx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, logErr2);
            il.Emit(OpCodes.Leave, nextIter);

            il.Append(nextIter);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vIdx);

            il.Append(loopCond);
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Blt, tryStart);
            il.Append(done);

            mSdInvoke.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                CatchType = exType,
                TryStart = tryStart,
                TryEnd = catchStart,
                HandlerStart = catchStart,
                HandlerEnd = nextIter,
            });
            changed.Add(mSdInvoke);
            count++;
        }

        // Repair SafePredicate`1 and SafeFunc`2 (same _radicalDelegate backing as SafeAction).
        Action<string> fixSafeReturnDelegate = typeName =>
        {
            TypeDefinition sr = module.GetType(typeName);
            if (sr == null) return;
            var srType = new GenericInstanceType(sr);
            foreach (var gp in sr.GenericParameters) srType.GenericArguments.Add(gp);
            var baseGit = sr.BaseType as GenericInstanceType;
            if (baseGit == null || baseGit.GenericArguments.Count != 1) return;
            TypeReference delArgType = baseGit.GenericArguments[0];

            var fCombBase = new FieldReference(fComb.Name, fComb.FieldType, baseGit);
            var addDelRef = new MethodReference("AddDelegate", module.TypeSystem.Void, baseGit) { HasThis = true };
            addDelRef.Parameters.Add(new ParameterDefinition(sdTp));
            var remDelRef = new MethodReference("RemoveDelegate", module.TypeSystem.Void, baseGit) { HasThis = true };
            remDelRef.Parameters.Add(new ParameterDefinition(sdTp));
            var srCtorDef = sr.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
            if (srCtorDef == null) return;
            var srCtor = new MethodReference(".ctor", module.TypeSystem.Void, srType) { HasThis = true };

            var delGit = delArgType as GenericInstanceType;
            if (delGit == null) return;
            for (int k = 0; k < delGit.GenericArguments.Count; k++)
            {
                if (delGit.ElementType.GenericParameters.Count <= k)
                    delGit.ElementType.GenericParameters.Add(new GenericParameter("T" + k, delGit.ElementType));
            }
            bool isPred = typeName == "Rewired.Utils.SafePredicate`1";
            TypeReference invRet = isPred
                ? module.TypeSystem.Boolean
                : (TypeReference)delGit.ElementType.GenericParameters[1];
            var delInv = new MethodReference("Invoke", invRet, delGit) { HasThis = true };
            delInv.Parameters.Add(new ParameterDefinition(delGit.ElementType.GenericParameters[0]));

            // Invoke(T arg)
            MethodDefinition invM = sr.Methods.FirstOrDefault(m => m.Name == "Invoke" && m.HasBody);
            if (invM != null)
            {
                invM.Body = new MethodBody(invM) { InitLocals = true };
                var vDel = new VariableDefinition(delArgType);
                invM.Body.Variables.Add(vDel);
                ILProcessor il = invM.Body.GetILProcessor();
                Instruction callDel = il.Create(OpCodes.Ldloc, vDel);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCombBase);
                il.Emit(OpCodes.Isinst, delArgType);
                il.Emit(OpCodes.Stloc, vDel);
                il.Emit(OpCodes.Ldloc, vDel);
                il.Emit(OpCodes.Brtrue, callDel);
                if (isPred)
                {
                    il.Emit(OpCodes.Ldc_I4_0);
                }
                else
                {
                    var vDef = new VariableDefinition(invM.ReturnType);
                    invM.Body.Variables.Add(vDef);
                    il.Emit(OpCodes.Ldloca, vDef);
                    il.Emit(OpCodes.Initobj, invM.ReturnType);
                    il.Emit(OpCodes.Ldloc, vDef);
                }
                il.Emit(OpCodes.Ret);
                il.Append(callDel);
                for (int p = 0; p < invM.Parameters.Count; p++)
                    il.Emit(OpCodes.Ldarg, invM.Parameters[p]);
                il.Emit(OpCodes.Callvirt, delInv);
                il.Emit(OpCodes.Ret);
                changed.Add(invM);
                count++;
            }

            // op_Addition
            MethodDefinition opAdd = sr.Methods.FirstOrDefault(m => m.Name == "op_Addition" && m.HasBody);
            if (opAdd != null)
            {
                opAdd.Body = new MethodBody(opAdd) { InitLocals = true };
                var vList = new VariableDefinition(srType);
                opAdd.Body.Variables.Add(vList);
                ILProcessor il = opAdd.Body.GetILProcessor();
                Instruction haveList = il.Create(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Stloc, vList);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Brtrue, haveList);
                il.Emit(OpCodes.Newobj, srCtor);
                il.Emit(OpCodes.Stloc, vList);
                il.Append(haveList);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, addDelRef);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Ret);
                changed.Add(opAdd);
                count++;
            }

            // op_Subtraction
            MethodDefinition opSub = sr.Methods.FirstOrDefault(m => m.Name == "op_Subtraction" && m.HasBody);
            if (opSub != null)
            {
                opSub.Body = new MethodBody(opSub) { InitLocals = true };
                ILProcessor il = opSub.Body.GetILProcessor();
                Instruction notNull = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brtrue, notNull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                il.Append(notNull);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, remDelRef);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ret);
                changed.Add(opSub);
                count++;
            }

            // op_Implicit (both directions)
            foreach (MethodDefinition opImp in sr.Methods.Where(m => m.Name == "op_Implicit" && m.HasBody))
            {
                opImp.Body = new MethodBody(opImp) { InitLocals = true };
                ILProcessor il = opImp.Body.GetILProcessor();
                Instruction notNull = il.Create(OpCodes.Nop);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brtrue, notNull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                il.Append(notNull);
                if (opImp.ReturnType.FullName == delArgType.FullName)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fCombBase);
                    il.Emit(OpCodes.Isinst, delArgType);
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    var vSr = new VariableDefinition(srType);
                    opImp.Body.Variables.Add(vSr);
                    il.Emit(OpCodes.Newobj, srCtor);
                    il.Emit(OpCodes.Stloc, vSr);
                    il.Emit(OpCodes.Ldloc, vSr);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Callvirt, addDelRef);
                    il.Emit(OpCodes.Ldloc, vSr);
                    il.Emit(OpCodes.Ret);
                }
                changed.Add(opImp);
                count++;
            }

            // Clean up dead internal invokeDelegate helpers so 0 __Rewind calls remain on SafePredicate/SafeFunc.
            MethodDefinition getInvDel = sr.Methods.FirstOrDefault(m => m.Name == "get_invokeDelegate" && m.HasBody);
            if (getInvDel != null)
            {
                getInvDel.Body = new MethodBody(getInvDel) { InitLocals = true };
                ILProcessor il = getInvDel.Body.GetILProcessor();
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                changed.Add(getInvDel);
                count++;
            }
            MethodDefinition helperInv = sr.Methods.FirstOrDefault(
                m => m.Name == "IeDiRNoROqgJggMJIWRwJAkyOMlt" && m.HasBody && m.Parameters.Count == 2);
            if (helperInv != null)
            {
                FieldDefinition fArg = sr.Fields.FirstOrDefault(f => f.FieldType.FullName == sr.GenericParameters[0].FullName);
                FieldDefinition fRes = sr.Fields.FirstOrDefault(f =>
                    isPred ? f.FieldType.FullName == "System.Boolean"
                           : f.FieldType.FullName == sr.GenericParameters[1].FullName);
                helperInv.Body = new MethodBody(helperInv) { InitLocals = true };
                ILProcessor il = helperInv.Body.GetILProcessor();
                if (fArg != null && fRes != null)
                {
                    var fArgRef = new FieldReference(fArg.Name, fArg.FieldType, srType);
                    var fResRef = new FieldReference(fRes.Name, fRes.FieldType, srType);
                    var vSelf = new VariableDefinition(srType);
                    helperInv.Body.Variables.Add(vSelf);
                    Instruction done = il.Create(OpCodes.Ret);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Brfalse, done);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, srType);
                    il.Emit(OpCodes.Stloc, vSelf);
                    il.Emit(OpCodes.Ldloc, vSelf);
                    il.Emit(OpCodes.Brfalse, done);
                    il.Emit(OpCodes.Ldloc, vSelf);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloc, vSelf);
                    il.Emit(OpCodes.Ldfld, fArgRef);
                    il.Emit(OpCodes.Callvirt, delInv);
                    il.Emit(OpCodes.Stfld, fResRef);
                    il.Append(done);
                }
                else
                {
                    il.Emit(OpCodes.Ret);
                }
                changed.Add(helperInv);
                count++;
            }
        };

        fixSafeReturnDelegate("Rewired.Utils.SafePredicate`1");
        fixSafeReturnDelegate("Rewired.Utils.SafeFunc`2");

        log.Add(Tag + " repaired SafeDelegate`1 / SafeAction{,`1,`2} / SafePredicate`1 / SafeFunc`2 (" + count + " methods)");
        return count;
    }

    // Repair Rewired.Utils.Classes.Data.ADictionary`2::BDGEvnlkxFdzRvpCaLETcmnAdFxE(TKey, TValue, bool)
    // (standard Dictionary<TKey, TValue>.Insert) which had unrecovered __load1/__call_indirect/__InterfaceInvoker gaps.
    static int FixADictionaryInsert(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        TypeDefinition ad = module.GetType("Rewired.Utils.Classes.Data.ADictionary`2");
        if (ad == null) { errors.Add(Tag + ": no ADictionary`2"); return 0; }
        MethodDefinition insM = ad.Methods.FirstOrDefault(m => m.Name == "BDGEvnlkxFdzRvpCaLETcmnAdFxE" && m.HasBody && m.Parameters.Count == 3);
        MethodDefinition initM = ad.Methods.FirstOrDefault(m => m.Name == "dwHOFmApnpWkXreTmwZYsRXRrow" && m.Parameters.Count == 1);
        MethodDefinition resizeM = ad.Methods.FirstOrDefault(m => m.Name == "hGJbZFhhwTpggGktXrktItfiveIl" && m.Parameters.Count == 0);
        TypeDefinition entryTd = ad.NestedTypes.FirstOrDefault(t => t.Name == "Entry");
        if (insM == null || initM == null || resizeM == null || entryTd == null)
        {
            errors.Add(Tag + ": ADictionary`2 missing Insert/Initialize/Resize/Entry");
            return 0;
        }

        FieldDefinition fBuckets = ad.Fields.FirstOrDefault(f => f.Name == "BVNdMpJjcbNFmhsZHfMOfausfASr");
        FieldDefinition fEntries = ad.Fields.FirstOrDefault(f => f.Name == "_entries");
        FieldDefinition fCount = ad.Fields.FirstOrDefault(f => f.Name == "_count");
        FieldDefinition fVer1 = ad.Fields.FirstOrDefault(f => f.Name == "HjjnxSNoowqRBXlgFxQnyOTSKdg");
        FieldDefinition fVer2 = ad.Fields.FirstOrDefault(f => f.Name == "NfShnqBdbeGMTSPwAvyurbvaiUA");
        FieldDefinition fFreeList = ad.Fields.FirstOrDefault(f => f.Name == "qNaQysaUHwugrnJRvaprHpAqSRQf");
        FieldDefinition fFreeCnt = ad.Fields.FirstOrDefault(f => f.Name == "uRfpYfDYIXQvTmLzlsRueNPvpUb");
        FieldDefinition fComp = ad.Fields.FirstOrDefault(f => f.Name == "rKWSwKmIhNDTzhLhIevaHwnfvwbJ");
        FieldDefinition fKeyVal = ad.Fields.FirstOrDefault(f => f.Name == "hVRYlvkeMegeilrvqzjMTEgLgtIf");

        FieldDefinition eHash = entryTd.Fields.FirstOrDefault(f => f.Name == "hashCode");
        FieldDefinition eNext = entryTd.Fields.FirstOrDefault(f => f.Name == "next");
        FieldDefinition eKey = entryTd.Fields.FirstOrDefault(f => f.Name == "key");
        FieldDefinition eVal = entryTd.Fields.FirstOrDefault(f => f.Name == "value");

        if (fBuckets == null || fEntries == null || fCount == null || fVer1 == null || fVer2 == null ||
            fFreeList == null || fFreeCnt == null || fComp == null || fKeyVal == null ||
            eHash == null || eNext == null || eKey == null || eVal == null)
        {
            errors.Add(Tag + ": ADictionary`2 missing expected fields");
            return 0;
        }

        GenericParameter tKey = ad.GenericParameters[0];
        GenericParameter tVal = ad.GenericParameters[1];
        var selfInst = new GenericInstanceType(ad);
        selfInst.GenericArguments.Add(tKey);
        selfInst.GenericArguments.Add(tVal);
        var entryInst = new GenericInstanceType(entryTd);
        entryInst.GenericArguments.Add(tKey);
        entryInst.GenericArguments.Add(tVal);

        var bucketsRef = new FieldReference(fBuckets.Name, fBuckets.FieldType, selfInst);
        var entriesRef = new FieldReference(fEntries.Name, fEntries.FieldType, selfInst);
        var countRef = new FieldReference(fCount.Name, fCount.FieldType, selfInst);
        var ver1Ref = new FieldReference(fVer1.Name, fVer1.FieldType, selfInst);
        var ver2Ref = new FieldReference(fVer2.Name, fVer2.FieldType, selfInst);
        var freeListRef = new FieldReference(fFreeList.Name, fFreeList.FieldType, selfInst);
        var freeCntRef = new FieldReference(fFreeCnt.Name, fFreeCnt.FieldType, selfInst);
        var compRef = new FieldReference(fComp.Name, fComp.FieldType, selfInst);
        var keyValRef = new FieldReference(fKeyVal.Name, fKeyVal.FieldType, selfInst);

        var eHashRef = new FieldReference(eHash.Name, eHash.FieldType, entryInst);
        var eNextRef = new FieldReference(eNext.Name, eNext.FieldType, entryInst);
        var eKeyRef = new FieldReference(eKey.Name, eKey.FieldType, entryInst);
        var eValRef = new FieldReference(eVal.Name, eVal.FieldType, entryInst);

        var initRef = new MethodReference(initM.Name, module.TypeSystem.Void, selfInst) { HasThis = true };
        initRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var resizeRef = new MethodReference(resizeM.Name, module.TypeSystem.Void, selfInst) { HasThis = true };

        var compGit = (GenericInstanceType)fComp.FieldType;
        if (!compGit.ElementType.HasGenericParameters)
            compGit.ElementType.GenericParameters.Add(new GenericParameter("T", compGit.ElementType));
        var compTp = compGit.ElementType.GenericParameters[0];
        var compGetHash = new MethodReference("GetHashCode", module.TypeSystem.Int32, compGit) { HasThis = true };
        compGetHash.Parameters.Add(new ParameterDefinition(compTp));
        var compEquals = new MethodReference("Equals", module.TypeSystem.Boolean, compGit) { HasThis = true };
        compEquals.Parameters.Add(new ParameterDefinition(compTp));
        compEquals.Parameters.Add(new ParameterDefinition(compTp));

        var aneType = new TypeReference("System", "ArgumentNullException", module, module.TypeSystem.CoreLibrary);
        var aneCtor = new MethodReference(".ctor", module.TypeSystem.Void, aneType) { HasThis = true };
        aneCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var argExType = new TypeReference("System", "ArgumentException", module, module.TypeSystem.CoreLibrary);
        var argExCtor = new MethodReference(".ctor", module.TypeSystem.Void, argExType) { HasThis = true };
        argExCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        insM.Body = new MethodBody(insM) { InitLocals = true };
        var vHash = new VariableDefinition(module.TypeSystem.Int32);
        var vBucket = new VariableDefinition(module.TypeSystem.Int32);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vIndex = new VariableDefinition(module.TypeSystem.Int32);
        insM.Body.Variables.Add(vHash);
        insM.Body.Variables.Add(vBucket);
        insM.Body.Variables.Add(vI);
        insM.Body.Variables.Add(vIndex);

        ILProcessor il = insM.Body.GetILProcessor();
        Instruction keyOk = il.Create(OpCodes.Ldarg_0);
        Instruction haveBuckets = il.Create(OpCodes.Ldarg_0);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
        Instruction loopBody = il.Create(OpCodes.Ldarg_0);
        Instruction loopNext = il.Create(OpCodes.Ldarg_0);
        Instruction overwrite = il.Create(OpCodes.Ldarg_0);
        Instruction afterLoop = il.Create(OpCodes.Ldarg_0);
        Instruction noFree = il.Create(OpCodes.Ldarg_0);
        Instruction afterResize = il.Create(OpCodes.Ldarg_0);
        Instruction storeEntry = il.Create(OpCodes.Ldarg_0);

        // if (!s_keyIsValueType && (object)key == null) throw new ArgumentNullException("key");
        il.Emit(OpCodes.Ldsfld, keyValRef);
        il.Emit(OpCodes.Brtrue, keyOk);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Box, tKey);
        il.Emit(OpCodes.Brtrue, keyOk);
        il.Emit(OpCodes.Ldstr, "key");
        il.Emit(OpCodes.Newobj, aneCtor);
        il.Emit(OpCodes.Throw);

        // if (_buckets == null) Initialize(0);
        il.Append(keyOk);
        il.Emit(OpCodes.Ldfld, bucketsRef);
        il.Emit(OpCodes.Brtrue, haveBuckets);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, initRef);

        // hashCode = _keyComparer.GetHashCode(key) & 0x7FFFFFFF; targetBucket = hashCode % _buckets.Length;
        il.Append(haveBuckets);
        il.Emit(OpCodes.Ldfld, compRef);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, compGetHash);
        il.Emit(OpCodes.Ldc_I4, 0x7FFFFFFF);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Stloc, vHash);

        il.Emit(OpCodes.Ldloc, vHash);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bucketsRef);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Rem);
        il.Emit(OpCodes.Stloc, vBucket);

        // for (int i = _buckets[targetBucket]; i >= 0; i = _entries[i].next)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bucketsRef);
        il.Emit(OpCodes.Ldloc, vBucket);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loopCond);

        il.Append(loopBody);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldfld, eHashRef);
        il.Emit(OpCodes.Ldloc, vHash);
        il.Emit(OpCodes.Bne_Un, loopNext);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, compRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldfld, eKeyRef);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, compEquals);
        il.Emit(OpCodes.Brfalse, loopNext);

        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, overwrite);
        il.Emit(OpCodes.Ldstr, "An item with the same key has already been added.");
        il.Emit(OpCodes.Newobj, argExCtor);
        il.Emit(OpCodes.Throw);

        il.Append(overwrite);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, eValRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, ver1Ref);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, ver1Ref);
        il.Emit(OpCodes.Ret);

        il.Append(loopNext);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldfld, eNextRef);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bge, loopBody);

        // if (_freeCount > 0) { index = _freeList; _freeList = _entries[index].next; _freeCount--; }
        il.Append(afterLoop);
        il.Emit(OpCodes.Ldfld, freeCntRef);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, noFree);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, freeListRef);
        il.Emit(OpCodes.Stloc, vIndex);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldfld, eNextRef);
        il.Emit(OpCodes.Stfld, freeListRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, freeCntRef);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stfld, freeCntRef);
        il.Emit(OpCodes.Br, storeEntry);

        // else { if (_count == _entries.Length) { Resize(); targetBucket = hashCode % _buckets.Length; } index = _count++; }
        il.Append(noFree);
        il.Emit(OpCodes.Ldfld, countRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bne_Un, afterResize);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, resizeRef);
        il.Emit(OpCodes.Ldloc, vHash);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bucketsRef);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Rem);
        il.Emit(OpCodes.Stloc, vBucket);

        il.Append(afterResize);
        il.Emit(OpCodes.Ldfld, countRef);
        il.Emit(OpCodes.Stloc, vIndex);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, countRef);

        // _entries[index].{hashCode, next, key, value} = ...; _buckets[targetBucket] = index; _version++; _version2++;
        il.Append(storeEntry);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldloc, vHash);
        il.Emit(OpCodes.Stfld, eHashRef);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bucketsRef);
        il.Emit(OpCodes.Ldloc, vBucket);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Stfld, eNextRef);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, eKeyRef);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, entriesRef);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Ldelema, entryInst);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, eValRef);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, bucketsRef);
        il.Emit(OpCodes.Ldloc, vBucket);
        il.Emit(OpCodes.Ldloc, vIndex);
        il.Emit(OpCodes.Stelem_I4);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, ver1Ref);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, ver1Ref);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, ver2Ref);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, ver2Ref);

        il.Emit(OpCodes.Ret);

        changed.Add(insM);
        log.Add(Tag + " repaired ADictionary`2::BDGEvnlkxFdzRvpCaLETcmnAdFxE (Insert)");
        return 1;
    }

    // Repair generic helpers hit during ReInput initialization that had Rewind __undefined() gaps:
    // - EqualityComparerNoAlloc<T>.get_Default() -> EqualityComparer<T>.Default
    // - EmptyObjects<T>.get_EmptyReadOnlyIListT() -> new T[0]
    // - TempListPool/TList<T>.Create() -> new TList<T>()
    // - ExpandableArray_DataContainer<T>.Clear() -> drop __undefined() valuetype check branch
    static int FixRewiredInitHelpers(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        int count = 0;

        // 1. EqualityComparerNoAlloc`1::get_Default()
        TypeDefinition eqNa = module.GetType("Rewired.Utils.EqualityComparerNoAlloc`1");
        if (eqNa != null)
        {
            MethodDefinition getDef = eqNa.Methods.FirstOrDefault(m => m.Name == "get_Default" && m.HasBody);
            if (getDef != null)
            {
                GenericParameter tp = eqNa.GenericParameters[0];
                var eqCompOpen = new TypeReference("System.Collections.Generic", "EqualityComparer`1", module, module.TypeSystem.CoreLibrary);
                var eqGp = new GenericParameter("T", eqCompOpen);
                eqCompOpen.GenericParameters.Add(eqGp);
                var eqCompInst = new GenericInstanceType(eqCompOpen);
                eqCompInst.GenericArguments.Add(tp);
                var eqCompRetOpen = new GenericInstanceType(eqCompOpen);
                eqCompRetOpen.GenericArguments.Add(eqGp);
                var bclGetDefault = new MethodReference("get_Default", eqCompRetOpen, eqCompInst) { HasThis = false };

                getDef.Body = new MethodBody(getDef) { InitLocals = true };
                ILProcessor il = getDef.Body.GetILProcessor();
                il.Emit(OpCodes.Call, bclGetDefault);
                il.Emit(OpCodes.Ret);
                changed.Add(getDef);
                log.Add(Tag + " repaired EqualityComparerNoAlloc`1::get_Default()");
                count++;
            }
        }

        // 2. EmptyObjects`1::get_EmptyReadOnlyIListT()
        TypeDefinition eo = module.GetType("Rewired.Utils.EmptyObjects`1");
        if (eo != null)
        {
            MethodDefinition getEmpty = eo.Methods.FirstOrDefault(m => m.Name == "get_EmptyReadOnlyIListT" && m.HasBody);
            if (getEmpty != null)
            {
                GenericParameter tp = eo.GenericParameters[0];
                getEmpty.Body = new MethodBody(getEmpty) { InitLocals = true };
                ILProcessor il = getEmpty.Body.GetILProcessor();
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Newarr, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(getEmpty);
                log.Add(Tag + " repaired EmptyObjects`1::get_EmptyReadOnlyIListT()");
                count++;
            }
        }

        // 3. TempListPool/TList`1::Create()
        TypeDefinition tlp = module.GetType("Rewired.Utils.TempListPool");
        TypeDefinition tlist = tlp != null ? tlp.NestedTypes.FirstOrDefault(t => t.Name == "TList`1") : null;
        if (tlist != null)
        {
            MethodDefinition createM = tlist.Methods.FirstOrDefault(m => m.Name == "Create" && m.HasBody);
            MethodDefinition ctorDef = tlist.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
            if (createM != null && ctorDef != null)
            {
                var selfInst = new GenericInstanceType(tlist);
                selfInst.GenericArguments.Add(tlist.GenericParameters[0]);
                var ctorRef = new MethodReference(".ctor", module.TypeSystem.Void, selfInst) { HasThis = true };

                createM.Body = new MethodBody(createM) { InitLocals = true };
                ILProcessor il = createM.Body.GetILProcessor();
                il.Emit(OpCodes.Newobj, ctorRef);
                il.Emit(OpCodes.Ret);
                changed.Add(createM);
                log.Add(Tag + " repaired TempListPool/TList`1::Create()");
                count++;
            }

            MethodDefinition opImp = tlist.Methods.FirstOrDefault(m => m.Name == "op_Implicit" && m.HasBody);
            FieldDefinition fList = tlist.Fields.FirstOrDefault(f => f.Name == "fxPATlMlJgrpdQJpyRPxIJKzOGb");
            if (opImp != null && fList != null)
            {
                var selfInst = new GenericInstanceType(tlist);
                selfInst.GenericArguments.Add(tlist.GenericParameters[0]);
                var fListRef = new FieldReference(fList.Name, fList.FieldType, selfInst);

                opImp.Body = new MethodBody(opImp) { InitLocals = true };
                ILProcessor il = opImp.Body.GetILProcessor();
                Instruction notNull = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brtrue, notNull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                il.Append(notNull);
                il.Emit(OpCodes.Ldfld, fListRef);
                il.Emit(OpCodes.Ret);
                changed.Add(opImp);
                log.Add(Tag + " repaired TempListPool/TList`1::op_Implicit");
                count++;
            }
        }

        // 4. ExpandableArray_DataContainer`1: remove all __undefined() valuetype-check branches across all methods
        TypeDefinition ea = module.GetType("Rewired.Utils.Classes.Data.ExpandableArray_DataContainer`1");
        if (ea != null)
        {
            int eaCount = 0;
            foreach (MethodDefinition em in ea.Methods.Where(m => m.HasBody))
            {
                MethodBody body = em.Body;
                var insns = body.Instructions;
                int patched = 0;
                for (int i = 0; i + 9 < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()" &&
                        (insns[i + 9].OpCode == OpCodes.Brtrue || insns[i + 9].OpCode == OpCodes.Brtrue_S))
                    {
                        Instruction target = (Instruction)insns[i + 9].Operand;
                        Repairs.Cleanup.LongBranches(body);
                        insns[i].OpCode = OpCodes.Br;
                        insns[i].Operand = target;
                        for (int k = 1; k <= 9; k++)
                        {
                            insns[i + k].OpCode = OpCodes.Nop;
                            insns[i + k].Operand = null;
                        }
                        patched++;
                    }
                    else if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()" &&
                             (insns[i + 8].OpCode == OpCodes.Brtrue || insns[i + 8].OpCode == OpCodes.Brtrue_S))
                    {
                        Instruction target = (Instruction)insns[i + 8].Operand;
                        Repairs.Cleanup.LongBranches(body);
                        insns[i].OpCode = OpCodes.Br;
                        insns[i].Operand = target;
                        for (int k = 1; k <= 8; k++)
                        {
                            insns[i + k].OpCode = OpCodes.Nop;
                            insns[i + k].Operand = null;
                        }
                        patched++;
                    }
                }
                if (patched > 0)
                {
                    if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
                    {
                        var noteMr = insns[1].Operand as MethodReference;
                        if (noteMr != null && noteMr.DeclaringType.FullName == "__Rewind" && noteMr.Name == "Note")
                        {
                            insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                            insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                        }
                    }
                    changed.Add(em);
                    eaCount++;
                    count++;
                }
            }
            if (eaCount > 0)
                log.Add(Tag + " repaired ExpandableArray_DataContainer`1 (" + eaCount + " methods)");
        }

        return count;
    }

    // Repair Rewired.Utils.Classes.Utility.ValueWatcher<T>:
    // - .cctor(): swPhiFspKTFFmXiaFiXFbbjtzUt = EqualityComparer<T>.Default
    // - add_ChangedEvent / remove_ChangedEvent / AddEventListener / RemoveEventListener: fix __IsInst gaps
    static int FixValueWatcher(ModuleDefinition module, ISet<MethodDefinition> changed,
                               List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Rewired.Utils.Classes.Utility.ValueWatcher`1");
        if (td == null) { errors.Add(Tag + ": no ValueWatcher`1"); return 0; }
        GenericParameter tp = td.GenericParameters[0];
        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);

        int count = 0;

        // 1. .cctor(): swPhiFspKTFFmXiaFiXFbbjtzUt = EqualityComparer<T>.Default;
        FieldDefinition fComp = td.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "swPhiFspKTFFmXiaFiXFbbjtzUt");
        MethodDefinition cctor = td.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic && m.HasBody);
        if (fComp == null || cctor == null)
        {
            errors.Add(Tag + ": ValueWatcher`1 missing comparer field or .cctor");
            return 0;
        }
        var eqCompOpen = new TypeReference("System.Collections.Generic", "EqualityComparer`1", module, module.TypeSystem.CoreLibrary);
        var eqGp = new GenericParameter("T", eqCompOpen);
        eqCompOpen.GenericParameters.Add(eqGp);
        var eqCompInst = new GenericInstanceType(eqCompOpen);
        eqCompInst.GenericArguments.Add(tp);
        var eqCompRetOpen = new GenericInstanceType(eqCompOpen);
        eqCompRetOpen.GenericArguments.Add(eqGp);
        var getDefault = new MethodReference("get_Default", eqCompRetOpen, eqCompInst) { HasThis = false };
        var compFieldRef = new FieldReference(fComp.Name, fComp.FieldType, selfInst);

        cctor.Body = new MethodBody(cctor) { InitLocals = true };
        {
            ILProcessor il = cctor.Body.GetILProcessor();
            il.Emit(OpCodes.Call, getDefault);
            il.Emit(OpCodes.Stsfld, compFieldRef);
            il.Emit(OpCodes.Ret);
        }
        changed.Add(cctor);
        log.Add(Tag + " repaired ValueWatcher`1::.cctor() -> EqualityComparer<T>.Default");
        count++;

        // 2. add_ChangedEvent / remove_ChangedEvent (replace __IsInst Opaque with castclass Action<T>)
        FieldDefinition fEvent = td.Fields.FirstOrDefault(f => f.Name == "JIAHmXVZrcdeAWOJhZqYNHvtsqp");
        MethodDefinition addEv = td.Methods.FirstOrDefault(m => m.Name == "add_ChangedEvent" && m.HasBody);
        MethodDefinition remEv = td.Methods.FirstOrDefault(m => m.Name == "remove_ChangedEvent" && m.HasBody);
        if (fEvent != null && addEv != null && remEv != null)
        {
            var delType = new TypeReference("System", "Delegate", module, module.TypeSystem.CoreLibrary);
            var delCombine = new MethodReference("Combine", delType, delType) { HasThis = false };
            delCombine.Parameters.Add(new ParameterDefinition(delType));
            delCombine.Parameters.Add(new ParameterDefinition(delType));
            var delRemove = new MethodReference("Remove", delType, delType) { HasThis = false };
            delRemove.Parameters.Add(new ParameterDefinition(delType));
            delRemove.Parameters.Add(new ParameterDefinition(delType));
            var evFieldRef = new FieldReference(fEvent.Name, fEvent.FieldType, selfInst);

            Action<MethodDefinition, MethodReference> fixEv = (m, delOp) =>
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, evFieldRef);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, delOp);
                il.Emit(OpCodes.Castclass, fEvent.FieldType);
                il.Emit(OpCodes.Stfld, evFieldRef);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
            };
            fixEv(addEv, delCombine);
            fixEv(remEv, delRemove);
            log.Add(Tag + " repaired ValueWatcher`1::{add,remove}_ChangedEvent");
            count += 2;

            // 3. AddEventListener / RemoveEventListener
            MethodDefinition addL = td.Methods.FirstOrDefault(m => m.Name == "AddEventListener" && m.HasBody);
            MethodDefinition remL = td.Methods.FirstOrDefault(m => m.Name == "RemoveEventListener" && m.HasBody);
            var addEvRef = new MethodReference(addEv.Name, module.TypeSystem.Void, selfInst) { HasThis = true };
            addEvRef.Parameters.Add(new ParameterDefinition(fEvent.FieldType));
            var remEvRef = new MethodReference(remEv.Name, module.TypeSystem.Void, selfInst) { HasThis = true };
            remEvRef.Parameters.Add(new ParameterDefinition(fEvent.FieldType));
            var nieType = new TypeReference("System", "NotImplementedException", module, module.TypeSystem.CoreLibrary);
            var nieCtor = new MethodReference(".ctor", module.TypeSystem.Void, nieType) { HasThis = true };
            var argExType = new TypeReference("System", "ArgumentException", module, module.TypeSystem.CoreLibrary);
            var argExCtor = new MethodReference(".ctor", module.TypeSystem.Void, argExType) { HasThis = true };
            argExCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

            Action<MethodDefinition, MethodReference> fixListener = (m, targetEv) =>
            {
                if (m == null) return;
                m.Body = new MethodBody(m) { InitLocals = true };
                var vAct = new VariableDefinition(fEvent.FieldType);
                m.Body.Variables.Add(vAct);
                ILProcessor il = m.Body.GetILProcessor();
                Instruction badType = il.Create(OpCodes.Ldstr, "Invalid listener delegate type");
                Instruction notImpl = il.Create(OpCodes.Newobj, nieCtor);

                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Brtrue, notImpl);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Isinst, fEvent.FieldType);
                il.Emit(OpCodes.Stloc, vAct);
                il.Emit(OpCodes.Ldloc, vAct);
                il.Emit(OpCodes.Brfalse, badType);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vAct);
                il.Emit(OpCodes.Callvirt, targetEv);
                il.Emit(OpCodes.Ret);

                il.Append(badType);
                il.Emit(OpCodes.Newobj, argExCtor);
                il.Emit(OpCodes.Throw);

                il.Append(notImpl);
                il.Emit(OpCodes.Throw);
                changed.Add(m);
            };
            fixListener(addL, addEvRef);
            fixListener(remL, remEvRef);
            log.Add(Tag + " repaired ValueWatcher`1::{Add,Remove}EventListener");
            count += 2;
        }
        return count;
    }

    // Rewired.EnumConverter::ToUpdateLoopTypes calls EnumNameValueCache<TEnum> (which Rewind emitted as ldnull; throw).
    // Implement ToUpdateLoopTypes directly via bitmask (Update=1->0, FixedUpdate=2->1, OnGUI=4->2)
    // and implement EnumTools::GetName<TEnum>(TEnum) via ToString().
    static int FixEnumHelpers(ModuleDefinition module, ISet<MethodDefinition> changed,
                              List<string> log, List<string> errors)
    {
        int count = 0;

        TypeDefinition ec = module.GetType("Rewired.EnumConverter");
        if (ec != null)
        {
            MethodDefinition m = ec.Methods.FirstOrDefault(x => x.Name == "ToUpdateLoopTypes" && x.HasBody);
            if (m != null && m.Parameters.Count == 2)
            {
                var listInst = m.Parameters[1].ParameterType as GenericInstanceType;
                if (listInst != null)
                {
                    MethodReference listClear = null, listAdd = null, listCount = null;
                    foreach (Instruction ins in m.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (mr == null) continue;
                        if (mr.Name == "Clear" && mr.DeclaringType.FullName == listInst.FullName) listClear = mr;
                        else if (mr.Name == "Add" && mr.DeclaringType.FullName == listInst.FullName) listAdd = mr;
                        else if (mr.Name == "get_Count" && mr.DeclaringType.FullName == listInst.FullName) listCount = mr;
                    }
                    if (listClear == null || listAdd == null || listCount == null)
                    {
                        errors.Add(Tag + ": ToUpdateLoopTypes missing List<UpdateLoopType> method refs");
                        return count;
                    }
                    var aneType = new TypeReference("System", "ArgumentNullException", module, module.TypeSystem.CoreLibrary);
                    var aneCtor = new MethodReference(".ctor", module.TypeSystem.Void, aneType) { HasThis = true };
                    aneCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

                    m.Body = new MethodBody(m) { InitLocals = true };
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction notNull = il.Create(OpCodes.Ldarg_1);
                    Instruction chkFixed = il.Create(OpCodes.Ldarg_0);
                    Instruction chkOnGui = il.Create(OpCodes.Ldarg_0);
                    Instruction done = il.Create(OpCodes.Ldarg_1);

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Brtrue, notNull);
                    il.Emit(OpCodes.Ldstr, "results");
                    il.Emit(OpCodes.Newobj, aneCtor);
                    il.Emit(OpCodes.Throw);

                    il.Append(notNull);
                    il.Emit(OpCodes.Callvirt, listClear);

                    // if ((setting & 1) != 0) results.Add(Update=0);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Brfalse, chkFixed);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Callvirt, listAdd);

                    // if ((setting & 2) != 0) results.Add(FixedUpdate=1);
                    il.Append(chkFixed);
                    il.Emit(OpCodes.Ldc_I4_2);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Brfalse, chkOnGui);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Callvirt, listAdd);

                    // if ((setting & 4) != 0) results.Add(OnGUI=2);
                    il.Append(chkOnGui);
                    il.Emit(OpCodes.Ldc_I4_4);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Brfalse, done);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4_2);
                    il.Emit(OpCodes.Callvirt, listAdd);

                    il.Append(done);
                    il.Emit(OpCodes.Callvirt, listCount);
                    il.Emit(OpCodes.Ret);

                    changed.Add(m);
                    log.Add(Tag + " implemented Rewired.EnumConverter::ToUpdateLoopTypes");
                    count++;
                }
            }
        }

        TypeDefinition et = module.GetType("Rewired.Utils.EnumTools");
        if (et != null)
        {
            MethodDefinition getName = et.Methods.FirstOrDefault(
                x => x.Name == "GetName" && x.HasBody && x.HasGenericParameters && x.Parameters.Count == 1);
            if (getName != null)
            {
                var toStr = new MethodReference("ToString", module.TypeSystem.String, module.TypeSystem.Object) { HasThis = true };
                getName.Body = new MethodBody(getName) { InitLocals = true };
                ILProcessor il = getName.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Box, getName.GenericParameters[0]);
                il.Emit(OpCodes.Callvirt, toStr);
                il.Emit(OpCodes.Ret);
                changed.Add(getName);
                log.Add(Tag + " implemented Rewired.Utils.EnumTools::GetName<TEnum>");
                count++;
            }
        }

        return count;
    }

    // Repair Rewired.Utils.UnityTools, MiscTools, and ArrayTools generic helpers that had
    // unrecovered __load1 / __IsInst / __undefined() gaps (called during ReInput.Initialize).
    static int FixUnityToolsAndCloning(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        int count = 0;

        // Resolve UnityEngine.CoreModule metadata scope from existing assembly references.
        AssemblyNameReference coreAsm = module.AssemblyReferences.FirstOrDefault(r => r.Name == "UnityEngine.CoreModule");
        if (coreAsm == null) { errors.Add(Tag + ": Rewired_Core missing UnityEngine.CoreModule ref"); return 0; }

        var uObjType = new TypeReference("UnityEngine", "Object", module, coreAsm);
        var uCompType = new TypeReference("UnityEngine", "Component", module, coreAsm);
        var uGoType = new TypeReference("UnityEngine", "GameObject", module, coreAsm);
        var uTrType = new TypeReference("UnityEngine", "Transform", module, coreAsm);
        var uObjEq = new MethodReference("op_Equality", module.TypeSystem.Boolean, uObjType) { HasThis = false };
        uObjEq.Parameters.Add(new ParameterDefinition(uObjType));
        uObjEq.Parameters.Add(new ParameterDefinition(uObjType));

        var goActiveInHier = new MethodReference("get_activeInHierarchy", module.TypeSystem.Boolean, uGoType) { HasThis = true };
        var trGetGo = new MethodReference("get_gameObject", uGoType, uCompType) { HasThis = true };
        var trGetParent = new MethodReference("get_parent", uTrType, uTrType) { HasThis = true };

        // Generic GameObject method templates
        var goGetCompOpen = new MethodReference("GetComponent", module.TypeSystem.Object, uGoType) { HasThis = true };
        var goGetCompTp = new GenericParameter("T", goGetCompOpen);
        goGetCompOpen.GenericParameters.Add(goGetCompTp);
        goGetCompOpen.ReturnType = goGetCompTp;

        var goGetCompsOpen = new MethodReference("GetComponents", module.TypeSystem.Object, uGoType) { HasThis = true };
        var goGetCompsTp = new GenericParameter("T", goGetCompsOpen);
        goGetCompsOpen.GenericParameters.Add(goGetCompsTp);
        goGetCompsOpen.ReturnType = new ArrayType(goGetCompsTp);

        var goGetCompsInChildOpen = new MethodReference("GetComponentsInChildren", module.TypeSystem.Object, uGoType) { HasThis = true };
        var goGetCompsInChildTp = new GenericParameter("T", goGetCompsInChildOpen);
        goGetCompsInChildOpen.GenericParameters.Add(goGetCompsInChildTp);
        goGetCompsInChildOpen.ReturnType = new ArrayType(goGetCompsInChildTp);
        goGetCompsInChildOpen.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

        var listOpen = new TypeReference("System.Collections.Generic", "List`1", module, module.TypeSystem.CoreLibrary);
        var listOpenTp = new GenericParameter("T", listOpen);
        listOpen.GenericParameters.Add(listOpenTp);

        // 1. Rewired.Utils.UnityTools
        TypeDefinition ut = module.GetType("Rewired.Utils.UnityTools");
        if (ut != null)
        {
            foreach (MethodDefinition m in ut.Methods)
            {
                if (!m.HasBody || !m.HasGenericParameters || m.GenericParameters.Count != 1) continue;
                GenericParameter tp = m.GenericParameters[0];

                // T GetComponent<T>(GameObject)
                if (m.Name == "GetComponent" && m.Parameters.Count == 1 &&
                    m.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject")
                {
                    var callM = new GenericInstanceMethod(goGetCompOpen);
                    callM.GenericArguments.Add(tp);
                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vDef = new VariableDefinition(tp);
                    m.Body.Variables.Add(vDef);
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction ok = il.Create(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brfalse, ok);
                    il.Emit(OpCodes.Ldloca, vDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);
                    il.Append(ok);
                    il.Emit(OpCodes.Callvirt, callM);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
                // T GetComponent<T>(GameObject, bool includeInactive)
                else if (m.Name == "GetComponent" && m.Parameters.Count == 2 &&
                         m.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject" &&
                         m.Parameters[1].ParameterType.MetadataType == MetadataType.Boolean)
                {
                    var callM = new GenericInstanceMethod(goGetCompOpen);
                    callM.GenericArguments.Add(tp);
                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vDef = new VariableDefinition(tp);
                    m.Body.Variables.Add(vDef);
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction doGet = il.Create(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brtrue, retDef);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Brtrue, doGet);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Callvirt, goActiveInHier);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Append(doGet);
                    il.Emit(OpCodes.Callvirt, callM);
                    il.Emit(OpCodes.Ret);
                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
                // T GetComponentInParents<T>(Transform) & GetComponentInSelfOrParents<T>(Transform)
                else if ((m.Name == "GetComponentInParents" || m.Name == "GetComponentInSelfOrParents") &&
                         m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "UnityEngine.Transform")
                {
                    var callM = new GenericInstanceMethod(goGetCompOpen);
                    callM.GenericArguments.Add(tp);
                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vTr = new VariableDefinition(uTrType);
                    var vRes = new VariableDefinition(tp);
                    m.Body.Variables.Add(vTr);
                    m.Body.Variables.Add(vRes);
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vTr);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vTr);
                    Instruction retDef = il.Create(OpCodes.Ldloca, vRes);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brtrue, retDef);
                    il.Emit(OpCodes.Ldarg_0);
                    if (m.Name == "GetComponentInParents")
                        il.Emit(OpCodes.Callvirt, trGetParent);
                    il.Emit(OpCodes.Stloc, vTr);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Callvirt, trGetGo);
                    il.Emit(OpCodes.Callvirt, callM);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Isinst, uObjType);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    Instruction nextParent = il.Create(OpCodes.Ldloc, vTr);
                    il.Emit(OpCodes.Brtrue, nextParent);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Ret);

                    il.Append(nextParent);
                    il.Emit(OpCodes.Callvirt, trGetParent);
                    il.Emit(OpCodes.Stloc, vTr);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brfalse, loopBody);

                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
                // List<T> GetComponents<T>(GameObject) / (GameObject, bool) / GetComponentsInSelfAndChildren<T>(GameObject)
                else if ((m.Name == "GetComponents" || m.Name == "GetComponentsInSelfAndChildren") &&
                         m.ReturnType.FullName.StartsWith("System.Collections.Generic.List`1") &&
                         m.Parameters.Count >= 1 && m.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject")
                {
                    bool includeChildren = (m.Name == "GetComponentsInSelfAndChildren");
                    bool hasIncArg = (m.Parameters.Count == 2 && m.Parameters[1].ParameterType.MetadataType == MetadataType.Boolean);
                    var listInst = new GenericInstanceType(listOpen);
                    listInst.GenericArguments.Add(tp);
                    var listCtor = new MethodReference(".ctor", module.TypeSystem.Void, listInst) { HasThis = true };
                    var listAdd = new MethodReference("Add", module.TypeSystem.Void, listInst) { HasThis = true };
                    listAdd.Parameters.Add(new ParameterDefinition(listOpenTp));

                    var getArr = new GenericInstanceMethod(includeChildren ? goGetCompsInChildOpen : goGetCompsOpen);
                    getArr.GenericArguments.Add(tp);

                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vList = new VariableDefinition(listInst);
                    var vArr = new VariableDefinition(new ArrayType(tp));
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    m.Body.Variables.Add(vList);
                    m.Body.Variables.Add(vArr);
                    m.Body.Variables.Add(vI);
                    ILProcessor il = m.Body.GetILProcessor();

                    Instruction done = il.Create(OpCodes.Ldloc, vList);
                    Instruction doFetch = il.Create(OpCodes.Ldarg_0);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vList);

                    il.Emit(OpCodes.Newobj, listCtor);
                    il.Emit(OpCodes.Stloc, vList);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brtrue, done);
                    if (!includeChildren && hasIncArg)
                    {
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Brtrue, doFetch);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Callvirt, goActiveInHier);
                        il.Emit(OpCodes.Brfalse, done);
                    }
                    il.Append(doFetch);
                    if (includeChildren)
                    {
                        if (hasIncArg) il.Emit(OpCodes.Ldarg_1);
                        else il.Emit(OpCodes.Ldc_I4_1);
                    }
                    il.Emit(OpCodes.Callvirt, getArr);
                    il.Emit(OpCodes.Stloc, vArr);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Brfalse, done);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldelem_Any, tp);
                    il.Emit(OpCodes.Callvirt, listAdd);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Append(done);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
                // int GetComponents<T>(GameObject, [bool includeInactive,] List<T> results, bool append)
                // int GetComponentsInSelfAndChildren<T>(Transform, [bool includeInactive,] List<T> results, bool append)
                else if ((m.Name == "GetComponents" || m.Name == "GetComponentsInSelfAndChildren") &&
                         m.ReturnType.MetadataType == MetadataType.Int32 &&
                         (m.Parameters.Count == 3 || m.Parameters.Count == 4))
                {
                    bool fromTr = (m.Parameters[0].ParameterType.FullName == "UnityEngine.Transform");
                    bool includeChildren = (m.Name == "GetComponentsInSelfAndChildren");
                    bool hasIncArg = (m.Parameters.Count == 4);
                    int pResults = hasIncArg ? 2 : 1;
                    int pAppend = hasIncArg ? 3 : 2;
                    if (!m.Parameters[pResults].ParameterType.FullName.StartsWith("System.Collections.Generic.List`1"))
                        continue;

                    var listInst = new GenericInstanceType(listOpen);
                    listInst.GenericArguments.Add(tp);
                    var listClear = new MethodReference("Clear", module.TypeSystem.Void, listInst) { HasThis = true };
                    var listAdd = new MethodReference("Add", module.TypeSystem.Void, listInst) { HasThis = true };
                    listAdd.Parameters.Add(new ParameterDefinition(listOpenTp));
                    var getArr = new GenericInstanceMethod(includeChildren ? goGetCompsInChildOpen : goGetCompsOpen);
                    getArr.GenericArguments.Add(tp);

                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vGo = new VariableDefinition(uGoType);
                    var vArr = new VariableDefinition(new ArrayType(tp));
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    m.Body.Variables.Add(vGo);
                    m.Body.Variables.Add(vArr);
                    m.Body.Variables.Add(vI);
                    ILProcessor il = m.Body.GetILProcessor();

                    Instruction retZero = il.Create(OpCodes.Ldc_I4_0);
                    Instruction skipClear = il.Create(OpCodes.Ldarg_0);
                    Instruction doFetch = il.Create(OpCodes.Ldloc, vGo);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldarg, m.Parameters[pResults]);

                    il.Emit(OpCodes.Ldarg, m.Parameters[pResults]);
                    il.Emit(OpCodes.Brfalse, retZero);
                    il.Emit(OpCodes.Ldarg, m.Parameters[pAppend]);
                    il.Emit(OpCodes.Brtrue, skipClear);
                    il.Emit(OpCodes.Ldarg, m.Parameters[pResults]);
                    il.Emit(OpCodes.Callvirt, listClear);

                    il.Append(skipClear);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brtrue, retZero);

                    il.Emit(OpCodes.Ldarg_0);
                    if (fromTr) il.Emit(OpCodes.Callvirt, trGetGo);
                    il.Emit(OpCodes.Stloc, vGo);
                    il.Emit(OpCodes.Ldloc, vGo);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, uObjEq);
                    il.Emit(OpCodes.Brtrue, retZero);

                    if (!includeChildren && hasIncArg)
                    {
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Brtrue, doFetch);
                        il.Emit(OpCodes.Ldloc, vGo);
                        il.Emit(OpCodes.Callvirt, goActiveInHier);
                        il.Emit(OpCodes.Brfalse, retZero);
                    }

                    il.Append(doFetch);
                    if (includeChildren)
                    {
                        if (hasIncArg) il.Emit(OpCodes.Ldarg_1);
                        else il.Emit(OpCodes.Ldc_I4_1);
                    }
                    il.Emit(OpCodes.Callvirt, getArr);
                    il.Emit(OpCodes.Stloc, vArr);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Brfalse, retZero);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldelem_Any, tp);
                    il.Emit(OpCodes.Callvirt, listAdd);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Ret);

                    il.Append(retZero);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
            }
        }

        // 2. Rewired.Utils.MiscTools::DeepClone<T>(T), DeepClone<T>(T, bool), Clone<T>(T)
        TypeDefinition idcTd = module.GetType("Rewired.Utils.Interfaces.IDeepCloneable");
        MethodDefinition idcDeepClone = idcTd != null ? idcTd.Methods.FirstOrDefault(m => m.Name == "DeepClone") : null;
        var icloneType = new TypeReference("System", "ICloneable", module, module.TypeSystem.CoreLibrary);
        var icloneClone = new MethodReference("Clone", module.TypeSystem.Object, icloneType) { HasThis = true };
        var actType = new TypeReference("System", "Activator", module, module.TypeSystem.CoreLibrary);
        var actCreateOpen = new MethodReference("CreateInstance", module.TypeSystem.Object, actType) { HasThis = false };
        var actCreateTp = new GenericParameter("T", actCreateOpen);
        actCreateOpen.GenericParameters.Add(actCreateTp);
        actCreateOpen.ReturnType = actCreateTp;

        TypeDefinition mt = module.GetType("Rewired.Utils.MiscTools");
        if (mt != null && idcTd != null && idcDeepClone != null)
        {
            foreach (MethodDefinition m in mt.Methods)
            {
                if (!m.HasBody || !m.HasGenericParameters || m.GenericParameters.Count != 1) continue;
                GenericParameter tp = m.GenericParameters[0];

                if (m.Name == "DeepClone" && m.Parameters.Count == 1)
                {
                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vBox = new VariableDefinition(module.TypeSystem.Object);
                    var vRes = new VariableDefinition(module.TypeSystem.Object);
                    var vDef = new VariableDefinition(tp);
                    m.Body.Variables.Add(vBox);
                    m.Body.Variables.Add(vRes);
                    m.Body.Variables.Add(vDef);
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction notDc = il.Create(OpCodes.Ldarg_0);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Stloc, vBox);
                    il.Emit(OpCodes.Ldloc, vBox);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vBox);
                    il.Emit(OpCodes.Isinst, idcTd);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Brfalse, notDc);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Callvirt, idcDeepClone);
                    il.Emit(OpCodes.Isinst, tp);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Unbox_Any, tp);
                    il.Emit(OpCodes.Ret);

                    il.Append(notDc);
                    il.Emit(OpCodes.Ret);

                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
                else if (m.Name == "DeepClone" && m.Parameters.Count == 2 &&
                         m.Parameters[1].ParameterType.MetadataType == MetadataType.Boolean)
                {
                    var actCreate = new GenericInstanceMethod(actCreateOpen);
                    actCreate.GenericArguments.Add(tp);
                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vBox = new VariableDefinition(module.TypeSystem.Object);
                    var vRes = new VariableDefinition(module.TypeSystem.Object);
                    var vDef = new VariableDefinition(tp);
                    m.Body.Variables.Add(vBox);
                    m.Body.Variables.Add(vRes);
                    m.Body.Variables.Add(vDef);
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction isNull = il.Create(OpCodes.Ldarg_1);
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction notDc = il.Create(OpCodes.Ldarg_0);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Stloc, vBox);
                    il.Emit(OpCodes.Ldloc, vBox);
                    il.Emit(OpCodes.Brfalse, isNull);
                    il.Emit(OpCodes.Ldloc, vBox);
                    il.Emit(OpCodes.Isinst, idcTd);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Brfalse, notDc);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Callvirt, idcDeepClone);
                    il.Emit(OpCodes.Isinst, tp);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Unbox_Any, tp);
                    il.Emit(OpCodes.Ret);

                    il.Append(notDc);
                    il.Emit(OpCodes.Ret);

                    il.Append(isNull);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Call, actCreate);
                    il.Emit(OpCodes.Ret);

                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
                else if (m.Name == "Clone" && m.Parameters.Count == 1)
                {
                    m.Body = new MethodBody(m) { InitLocals = true };
                    var vBox = new VariableDefinition(module.TypeSystem.Object);
                    var vRes = new VariableDefinition(module.TypeSystem.Object);
                    var vDef = new VariableDefinition(tp);
                    m.Body.Variables.Add(vBox);
                    m.Body.Variables.Add(vRes);
                    m.Body.Variables.Add(vDef);
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction notCl = il.Create(OpCodes.Ldarg_0);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Stloc, vBox);
                    il.Emit(OpCodes.Ldloc, vBox);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vBox);
                    il.Emit(OpCodes.Isinst, icloneType);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Brfalse, notCl);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Callvirt, icloneClone);
                    il.Emit(OpCodes.Isinst, tp);
                    il.Emit(OpCodes.Stloc, vRes);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vRes);
                    il.Emit(OpCodes.Unbox_Any, tp);
                    il.Emit(OpCodes.Ret);

                    il.Append(notCl);
                    il.Emit(OpCodes.Ret);

                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                }
            }
        }

        // 3. Rewired.Utils.ArrayTools::DeepClone<T>(T[])
        TypeDefinition at = module.GetType("Rewired.Utils.ArrayTools");
        if (at != null && idcTd != null && idcDeepClone != null)
        {
            MethodDefinition dcArr = at.Methods.FirstOrDefault(
                m => m.Name == "DeepClone" && m.HasBody && m.HasGenericParameters && m.Parameters.Count == 1);
            if (dcArr != null)
            {
                GenericParameter tp = dcArr.GenericParameters[0];
                dcArr.Body = new MethodBody(dcArr) { InitLocals = true };
                var vArr = new VariableDefinition(new ArrayType(tp));
                var vI = new VariableDefinition(module.TypeSystem.Int32);
                var vBox = new VariableDefinition(module.TypeSystem.Object);
                var vCloned = new VariableDefinition(module.TypeSystem.Object);
                dcArr.Body.Variables.Add(vArr);
                dcArr.Body.Variables.Add(vI);
                dcArr.Body.Variables.Add(vBox);
                dcArr.Body.Variables.Add(vCloned);
                ILProcessor il = dcArr.Body.GetILProcessor();

                Instruction notNull = il.Create(OpCodes.Ldarg_0);
                Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                Instruction loopBody = il.Create(OpCodes.Ldarg_0);
                Instruction nextItem = il.Create(OpCodes.Ldloc, vI);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brtrue, notNull);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);

                il.Append(notNull);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Newarr, tp);
                il.Emit(OpCodes.Stloc, vArr);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vI);
                il.Emit(OpCodes.Br, loopCond);

                il.Append(loopBody);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldelem_Any, tp);
                il.Emit(OpCodes.Box, tp);
                il.Emit(OpCodes.Stloc, vBox);
                il.Emit(OpCodes.Ldloc, vBox);
                il.Emit(OpCodes.Brfalse, nextItem);
                il.Emit(OpCodes.Ldloc, vBox);
                il.Emit(OpCodes.Isinst, idcTd);
                il.Emit(OpCodes.Stloc, vCloned);
                il.Emit(OpCodes.Ldloc, vCloned);
                il.Emit(OpCodes.Brfalse, nextItem);
                il.Emit(OpCodes.Ldloc, vCloned);
                il.Emit(OpCodes.Callvirt, idcDeepClone);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Stloc, vCloned);
                il.Emit(OpCodes.Ldloc, vCloned);
                il.Emit(OpCodes.Brfalse, nextItem);
                il.Emit(OpCodes.Ldloc, vArr);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldloc, vCloned);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Stelem_Any, tp);

                il.Append(nextItem);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vI);

                il.Append(loopCond);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Blt, loopBody);

                il.Emit(OpCodes.Ldloc, vArr);
                il.Emit(OpCodes.Ret);
                changed.Add(dcArr);
                count++;
            }
        }

        log.Add(Tag + " repaired UnityTools / MiscTools / ArrayTools (" + count + " methods)");
        return count;
    }

    // Repair all 13 methods in rPqDGiaNrBrSNDKPFWLaHekLakh that access the 2D action table
    // GPleNSRyMITftFHQfeXocMLFaCN[,] OYFlOqzFvLvpAxzyxzEsvKWGxDL (init, update, queries, setters).
    static int FixCoreInputManager2DArrays(ModuleDefinition module, ISet<MethodDefinition> changed,
                                           List<string> log, List<string> errors)
    {
        TypeDefinition rt = module.GetType("rPqDGiaNrBrSNDKPFWLaHekLakh");
        TypeDefinition actTd = module.GetType("GPleNSRyMITftFHQfeXocMLFaCN");
        if (rt == null || actTd == null) { errors.Add(Tag + ": missing Rewired core InputManager or ActionData type"); return 0; }

        FieldDefinition fArr2d = rt.Fields.FirstOrDefault(f => f.Name == "OYFlOqzFvLvpAxzyxzEsvKWGxDL");
        FieldDefinition fPlayers = rt.Fields.FirstOrDefault(f => f.Name == "SSZmPucUUuIncDHfXBUOGbsTnyj");
        FieldDefinition fActions = rt.Fields.FirstOrDefault(f => f.Name == "oqQDREHaydjXSRDBNNfiSARNOky");
        FieldDefinition fActState = actTd.Fields.FirstOrDefault(f => f.Name == "muEZuQHRwTjXoLSVQBhIFRNPRcR");
        if (fArr2d == null || fPlayers == null || fActions == null || fActState == null)
        {
            errors.Add(Tag + ": missing expected 2D array fields in rPqDGiaNrBrSNDKPFWLaHekLakh");
            return 0;
        }

        var arr2dType = (ArrayType)fArr2d.FieldType;
        var arr2dCtor = new MethodReference(".ctor", module.TypeSystem.Void, arr2dType) { HasThis = true };
        arr2dCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        arr2dCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var arr2dGet = new MethodReference("Get", actTd, arr2dType) { HasThis = true };
        arr2dGet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        arr2dGet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var arr2dSet = new MethodReference("Set", module.TypeSystem.Void, arr2dType) { HasThis = true };
        arr2dSet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        arr2dSet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        arr2dSet.Parameters.Add(new ParameterDefinition(actTd));

        Action<MethodBody> stripNote = body =>
        {
            var insns = body.Instructions;
            if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
            {
                var mr = insns[1].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Note")
                {
                    insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                    insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                }
            }
        };

        int count = 0;

        // 1. dwHOFmApnpWkXreTmwZYsRXRrow(List<InputBehavior>): allocate 2D array + Set(V_6, V_8, V_44)
        MethodDefinition initM = rt.Methods.FirstOrDefault(
            m => m.Name == "dwHOFmApnpWkXreTmwZYsRXRrow" && m.HasBody && m.Parameters.Count == 1);
        if (initM != null)
        {
            MethodBody body = initM.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            bool fixedAlloc = false, fixedSet = false;

            for (int i = 0; i < insns.Count; i++)
            {
                if (!fixedAlloc && insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("0x1802390D0"))
                {
                    int stIdx = -1;
                    for (int j = i + 1; j < Math.Min(insns.Count, i + 10); j++)
                    {
                        if (insns[j].OpCode == OpCodes.Stfld && insns[j].Operand == fArr2d) { stIdx = j; break; }
                    }
                    if (stIdx > i)
                    {
                        Instruction stIns = insns[stIdx];
                        for (int j = i; j < stIdx; j++) { insns[j].OpCode = OpCodes.Nop; insns[j].Operand = null; }
                        il.InsertBefore(stIns, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(stIns, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(stIns, il.Create(OpCodes.Ldfld, fPlayers));
                        il.InsertBefore(stIns, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(stIns, il.Create(OpCodes.Ldfld, fActions));
                        il.InsertBefore(stIns, il.Create(OpCodes.Newobj, arr2dCtor));
                        fixedAlloc = true;
                    }
                }
                else if (!fixedSet && insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__ArraySetAt("))
                {
                    Instruction anchor = insns[i];
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fArr2d),
                        il.Create(OpCodes.Ldloc, body.Variables[6]),
                        il.Create(OpCodes.Ldloc, body.Variables[8]),
                        il.Create(OpCodes.Ldloc, body.Variables[44]),
                        il.Create(OpCodes.Call, arr2dSet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    fixedSet = true;
                }
            }
            if (fixedAlloc && fixedSet) { stripNote(body); changed.Add(initM); count++; }
            else errors.Add(Tag + ": failed to patch rPqDGiaNrBrSNDKPFWLaHekLakh::dwHOFmApnpWkXreTmwZYsRXRrow 2D array");
        }

        // 2. oFygpEfPbddrDLbmlbLgBhBIavqi(bool, int, int): V_0 = V_6[arg2, V_4]
        MethodDefinition setEnM = rt.Methods.FirstOrDefault(
            m => m.Name == "oFygpEfPbddrDLbmlbLgBhBIavqi" && m.HasBody && m.Parameters.Count == 3);
        if (setEnM != null)
        {
            MethodBody body = setEnM.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__reference_arithmetic"))
                {
                    Instruction anchor = insns[i];
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, body.Variables[6]),
                        il.Create(OpCodes.Ldarg_2),
                        il.Create(OpCodes.Ldloc, body.Variables[4]),
                        il.Create(OpCodes.Call, arr2dGet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    stripNote(body);
                    changed.Add(setEnM);
                    count++;
                    break;
                }
            }
        }

        // 3. IWQsIzDKHryDxfTRfgylUCiwwSw(int, int, bool): return V_5[arg1, V_3]
        MethodDefinition getById = rt.Methods.FirstOrDefault(
            m => m.Name == "IWQsIzDKHryDxfTRfgylUCiwwSw" && m.HasBody && m.Parameters.Count == 3 &&
                 m.Parameters[1].ParameterType.MetadataType == MetadataType.Int32);
        if (getById != null)
        {
            MethodBody body = getById.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__reference_arithmetic"))
                {
                    Instruction anchor = insns[i];
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, body.Variables[5]),
                        il.Create(OpCodes.Ldarg_1),
                        il.Create(OpCodes.Ldloc, body.Variables[3]),
                        il.Create(OpCodes.Call, arr2dGet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    stripNote(body);
                    changed.Add(getById);
                    count++;
                    break;
                }
            }
        }

        // 4. IWQsIzDKHryDxfTRfgylUCiwwSw(int, string, bool): V_0 = this.OYFlOqzFvLvpAxzyxzEsvKWGxDL[arg1, V_3]
        MethodDefinition getByName = rt.Methods.FirstOrDefault(
            m => m.Name == "IWQsIzDKHryDxfTRfgylUCiwwSw" && m.HasBody && m.Parameters.Count == 3 &&
                 m.Parameters[1].ParameterType.MetadataType == MetadataType.String);
        if (getByName != null)
        {
            MethodBody body = getByName.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 4 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__ArrayGetAt("))
                {
                    // Nop: ldstr; call Opaque; stloc V_4; ldloc V_4; call Reference
                    Instruction anchor = insns[i];
                    for (int k = 0; k <= 4; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fArr2d),
                        il.Create(OpCodes.Ldarg_1),
                        il.Create(OpCodes.Ldloc, body.Variables[3]),
                        il.Create(OpCodes.Call, arr2dGet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    stripNote(body);
                    changed.Add(getByName);
                    count++;
                    break;
                }
            }
        }

        // 5. All 8 bool query methods: V_6[arg1, V_0].<method>()
        var boolQueryNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "EMRNnmduWFqZEACnfyxmoDyxuih", "SrwaCqtpvzkFPUMmskIKIQwwXGH",
            "VlvKVunMWZMRAlhHBqIbTLpsxdX", "YOOTtCFjwHFenhUzkqQruatgbrN",
            "yyILGJrtyOIbJlUXJaMMzLpnDay", "uhTdNpfqmDiAJfSRgwfAqpvLaDCF",
            "TaSZgKOgSIKsZvrVIKYINHYznbM", "FeWTsPsZUksVasQhewjLYQDvGzS",
        };
        foreach (MethodDefinition bm in rt.Methods.Where(m => m.HasBody && boolQueryNames.Contains(m.Name)))
        {
            MethodBody body = bm.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__receiver("))
                {
                    Instruction anchor = insns[i];
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, body.Variables[6]),
                        il.Create(OpCodes.Ldarg_1),
                        il.Create(OpCodes.Ldloc_0),
                        il.Create(OpCodes.Call, arr2dGet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    stripNote(body);
                    changed.Add(bm);
                    count++;
                    break;
                }
            }
        }

        // 6. AomGaYDbzaqtaFDGdtIkjPdoPNCD(UpdateLoopType): per-frame Update loop
        MethodDefinition updM = rt.Methods.FirstOrDefault(
            m => m.Name == "AomGaYDbzaqtaFDGdtIkjPdoPNCD" && m.HasBody);
        if (updM != null)
        {
            MethodBody body = updM.Body;
            Repairs.Cleanup.LongBranches(body);
            var vAct = new VariableDefinition(actTd);
            body.Variables.Add(vAct);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            int getIdx = -1, loadIdx = -1, refIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__ArrayGetAt(")) getIdx = i;
                else if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__load4(")) loadIdx = i;
                else if (insns[i].Operand is MethodReference &&
                         ((MethodReference)insns[i].Operand).DeclaringType.FullName == "__Rewind" &&
                         ((MethodReference)insns[i].Operand).Name == "Reference") refIdx = i;
            }
            if (getIdx > 0 && loadIdx > getIdx && refIdx > loadIdx)
            {
                // Replace `ldstr __ArrayGetAt; call Opaque; stloc V_25` with `vAct = this.OYFlOqzFvLvpAxzyxzEsvKWGxDL[V_7, V_8]`
                Instruction getAnchor = insns[getIdx];
                for (int k = 0; k <= 2; k++) { insns[getIdx + k].OpCode = OpCodes.Nop; insns[getIdx + k].Operand = null; }
                // Replace `ldstr __load4; call Opaque` with `vAct.muEZuQHRwTjXoLSVQBhIFRNPRcR`
                Instruction loadAnchor = insns[loadIdx];
                insns[loadIdx].OpCode = OpCodes.Nop; insns[loadIdx].Operand = null;
                insns[loadIdx + 1].OpCode = OpCodes.Nop; insns[loadIdx + 1].Operand = null;
                // Replace `ldloc V_25; call Reference` with `ldloc vAct`
                insns[refIdx - 1].OpCode = OpCodes.Ldloc;
                insns[refIdx - 1].Operand = vAct;
                insns[refIdx].OpCode = OpCodes.Nop;
                insns[refIdx].Operand = null;

                Instruction cur = getAnchor;
                foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fArr2d),
                    il.Create(OpCodes.Ldloc, body.Variables[7]),
                    il.Create(OpCodes.Ldloc, body.Variables[8]),
                    il.Create(OpCodes.Call, arr2dGet),
                    il.Create(OpCodes.Stloc, vAct),
                })
                {
                    il.InsertAfter(cur, ins);
                    cur = ins;
                }

                cur = loadAnchor;
                foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Ldloc, vAct),
                    il.Create(OpCodes.Ldfld, fActState),
                })
                {
                    il.InsertAfter(cur, ins);
                    cur = ins;
                }

                stripNote(body);
                changed.Add(updM);
                count++;
            }
        }

        log.Add(Tag + " repaired rPqDGiaNrBrSNDKPFWLaHekLakh 2D array accesses (" + count + " methods)");
        return count;
    }

    // Repair Rewired.Player/ControllerHelper, XkXxMRApggSxGiysaHWSHQDXKfc<TController,TMap>,
    // lqUxvTqUDCEunUFzebBQHAJUPxL<T> (ControllerMapSet<T>), and MapHelper generic casts/wrappers.
    static int FixPlayerControllerAndMaps(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        int count = 0;
        Action<MethodBody> stripNote = body =>
        {
            var insns = body.Instructions;
            if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
            {
                var mr = insns[1].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Note")
                {
                    insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                    insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                }
            }
        };

        TypeDefinition playerTd = module.GetType("Rewired.Player");
        TypeDefinition chTd = playerTd != null ? playerTd.NestedTypes.FirstOrDefault(t => t.Name == "ControllerHelper") : null;
        TypeDefinition xkTd = chTd != null ? chTd.NestedTypes.FirstOrDefault(t => t.Name == "XkXxMRApggSxGiysaHWSHQDXKfc") : null;
        TypeDefinition mhTd = chTd != null ? chTd.NestedTypes.FirstOrDefault(t => t.Name == "MapHelper") : null;

        // 1. XkXxMRApggSxGiysaHWSHQDXKfc<TController, TMap> (5 explicit interface cast wrappers)
        if (xkTd != null && xkTd.GenericParameters.Count == 2)
        {
            GenericParameter tCtrl = xkTd.GenericParameters[0];
            GenericParameter tMap = xkTd.GenericParameters[1];
            var xkSelf = new GenericInstanceType(xkTd);
            xkSelf.GenericArguments.Add(tCtrl);
            xkSelf.GenericArguments.Add(tMap);
            TypeDefinition itemTd = xkTd.NestedTypes.FirstOrDefault(t => t.Name == "afqNjLcIwPNvjMZgaPnNdsEypQP");
            GenericInstanceType itemSelf = null;
            if (itemTd != null)
            {
                itemSelf = new GenericInstanceType(itemTd);
                itemSelf.GenericArguments.Add(tCtrl);
                itemSelf.GenericArguments.Add(tMap);
            }

            // Helper: replace method body with `return this.<target>(arg1 as TCast);`
            Action<string, string, string, TypeReference, bool> fixCastWrapper = (mName, paramTypeFullName, targetName, castType, retNullIfNotCast) =>
            {
                MethodDefinition m = xkTd.Methods.FirstOrDefault(x => x.Name == mName && x.HasBody && x.Parameters.Count == 1 &&
                    x.Parameters[0].ParameterType.FullName == paramTypeFullName);
                MethodDefinition targetDef = xkTd.Methods.FirstOrDefault(x => x.Name == targetName && x.Parameters.Count == 1 &&
                    x.Parameters[0].ParameterType.FullName == castType.FullName);
                if (m == null || targetDef == null) return;
                var targetRef = new MethodReference(targetDef.Name, targetDef.ReturnType, xkSelf) { HasThis = true };
                targetRef.Parameters.Add(new ParameterDefinition(targetDef.Parameters[0].ParameterType));

                m.Body = new MethodBody(m) { InitLocals = true };
                var vCast = new VariableDefinition(module.TypeSystem.Object);
                m.Body.Variables.Add(vCast);
                ILProcessor il = m.Body.GetILProcessor();
                if (retNullIfNotCast)
                {
                    Instruction notNull = il.Create(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Isinst, castType);
                    il.Emit(OpCodes.Stloc, vCast);
                    il.Emit(OpCodes.Ldloc, vCast);
                    il.Emit(OpCodes.Brtrue, notNull);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ret);
                    il.Append(notNull);
                    il.Emit(OpCodes.Ldloc, vCast);
                    if (castType is GenericParameter) il.Emit(OpCodes.Unbox_Any, castType);
                    else il.Emit(OpCodes.Castclass, castType);
                    il.Emit(OpCodes.Callvirt, targetRef);
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Isinst, castType);
                    if (castType is GenericParameter)
                    {
                        var vDef = new VariableDefinition(castType);
                        m.Body.Variables.Add(vDef);
                        Instruction isNull = il.Create(OpCodes.Ldloca, vDef);
                        Instruction doCall = il.Create(OpCodes.Callvirt, targetRef);
                        il.Emit(OpCodes.Stloc, vCast);
                        il.Emit(OpCodes.Ldloc, vCast);
                        il.Emit(OpCodes.Brfalse, isNull);
                        il.Emit(OpCodes.Ldloc, vCast);
                        il.Emit(OpCodes.Unbox_Any, castType);
                        il.Emit(OpCodes.Br, doCall);
                        il.Append(isNull);
                        il.Emit(OpCodes.Initobj, castType);
                        il.Emit(OpCodes.Ldloc, vDef);
                        il.Append(doCall);
                    }
                    else
                    {
                        il.Emit(OpCodes.Callvirt, targetRef);
                    }
                    il.Emit(OpCodes.Ret);
                }
                changed.Add(m);
                count++;
            };

            fixCastWrapper("RFKUfyGhsBhvkRwZknuliaikBDBB", "Rewired.Controller", "RxkiVRWQqbkLiUtbKleEwYnMcQz", tCtrl, true);
            if (itemSelf != null)
                fixCastWrapper("DWIYZwWoseFiRUoNfMNrsTDhxGJ", "Rewired.Player/ControllerHelper/WQWbJCElJYMFHmDPJJzrCSpAhMk", "JygcmTOiwweFPfyMvTRxJirFffS", itemSelf, false);
            fixCastWrapper("yydIDgAIuiOYZSoErAXaAKklMSa", "Rewired.Controller", "qqzQLlowGqAxIsGQagdnuPpJAPQI", tCtrl, false);
            fixCastWrapper("BQMJODrnqYHAKbZtIesKypzBbrH", "Rewired.Controller", "pqUmJgCiRbkfcUyrXIMmpKcRSDB", tCtrl, false);
            fixCastWrapper("dDTGZDjHvcWCnoKXPRIRYyCEhlr", "Rewired.Controller", "toLEPoWuMDQZlYmjvpYldRbMVym", tCtrl, false);
        }

        // 2. lqUxvTqUDCEunUFzebBQHAJUPxL<T> (ControllerMapSet<T>: 5 methods)
        TypeDefinition lqTd = module.Types.FirstOrDefault(t => t.Name == "lqUxvTqUDCEunUFzebBQHAJUPxL");
        if (lqTd != null && lqTd.GenericParameters.Count == 1)
        {
            GenericParameter tMap = lqTd.GenericParameters[0];
            var lqSelf = new GenericInstanceType(lqTd);
            lqSelf.GenericArguments.Add(tMap);

            // nOSxxfwnXkBbPFJGmBPBHogAEItI(ControllerMap, BoolOption) -> ZaIbvOLqHgbWWGQIyVPgPlrIlCk(map as T, opt)
            MethodDefinition mAdd = lqTd.Methods.FirstOrDefault(m => m.Name == "nOSxxfwnXkBbPFJGmBPBHogAEItI" && m.HasBody && m.Parameters.Count == 2);
            MethodDefinition tAdd = lqTd.Methods.FirstOrDefault(m => m.Name == "ZaIbvOLqHgbWWGQIyVPgPlrIlCk" && m.Parameters.Count == 2);
            if (mAdd != null && tAdd != null)
            {
                var tAddRef = new MethodReference(tAdd.Name, module.TypeSystem.Void, lqSelf) { HasThis = true };
                tAddRef.Parameters.Add(new ParameterDefinition(tMap));
                tAddRef.Parameters.Add(new ParameterDefinition(tAdd.Parameters[1].ParameterType));

                mAdd.Body = new MethodBody(mAdd) { InitLocals = true };
                var vObj = new VariableDefinition(module.TypeSystem.Object);
                var vDef = new VariableDefinition(tMap);
                mAdd.Body.Variables.Add(vObj);
                mAdd.Body.Variables.Add(vDef);
                ILProcessor il = mAdd.Body.GetILProcessor();
                Instruction isNull = il.Create(OpCodes.Ldloca, vDef);
                Instruction pushOpt = il.Create(OpCodes.Ldarg_2);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Isinst, tMap);
                il.Emit(OpCodes.Stloc, vObj);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Brfalse, isNull);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Unbox_Any, tMap);
                il.Emit(OpCodes.Br, pushOpt);
                il.Append(isNull);
                il.Emit(OpCodes.Initobj, tMap);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Append(pushOpt);
                il.Emit(OpCodes.Callvirt, tAddRef);
                il.Emit(OpCodes.Ret);
                changed.Add(mAdd);
                count++;
            }

            // YVQbhlhdzBKbHBECtaAtYZSsbOZh(ControllerMap) -> oyeGQWImzJyjsTgxoPmhbCDaoGqg(map as T)
            MethodDefinition mRem = lqTd.Methods.FirstOrDefault(m => m.Name == "YVQbhlhdzBKbHBECtaAtYZSsbOZh" && m.HasBody && m.Parameters.Count == 1);
            MethodDefinition tRem = lqTd.Methods.FirstOrDefault(m => m.Name == "oyeGQWImzJyjsTgxoPmhbCDaoGqg" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType == tMap);
            if (mRem != null && tRem != null)
            {
                var tRemRef = new MethodReference(tRem.Name, module.TypeSystem.Void, lqSelf) { HasThis = true };
                tRemRef.Parameters.Add(new ParameterDefinition(tMap));

                mRem.Body = new MethodBody(mRem) { InitLocals = true };
                var vObj = new VariableDefinition(module.TypeSystem.Object);
                var vDef = new VariableDefinition(tMap);
                mRem.Body.Variables.Add(vObj);
                mRem.Body.Variables.Add(vDef);
                ILProcessor il = mRem.Body.GetILProcessor();
                Instruction isNull = il.Create(OpCodes.Ldloca, vDef);
                Instruction doCall = il.Create(OpCodes.Callvirt, tRemRef);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Isinst, tMap);
                il.Emit(OpCodes.Stloc, vObj);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Brfalse, isNull);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Unbox_Any, tMap);
                il.Emit(OpCodes.Br, doCall);
                il.Append(isNull);
                il.Emit(OpCodes.Initobj, tMap);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Append(doCall);
                il.Emit(OpCodes.Ret);
                changed.Add(mRem);
                count++;
            }

            // QldWpqhKfJCXeckqbohmBMvHoQOU<TOut>() -> return this.BoomrbDcEjGlTpAnqwHAYWIxLSl as IList<TOut>;
            FieldDefinition fRo = lqTd.Fields.FirstOrDefault(f => f.Name == "BoomrbDcEjGlTpAnqwHAYWIxLSl");
            FieldDefinition fList = lqTd.Fields.FirstOrDefault(f => f.Name == "ThwakqNODOdjkeiwYIDsGZwfDmaL");
            MethodDefinition mGetIList = lqTd.Methods.FirstOrDefault(
                m => m.Name == "QldWpqhKfJCXeckqbohmBMvHoQOU" && m.HasBody && m.HasGenericParameters && m.Parameters.Count == 0);
            if (mGetIList != null && fRo != null)
            {
                var fRoRef = new FieldReference(fRo.Name, fRo.FieldType, lqSelf);
                mGetIList.Body = new MethodBody(mGetIList) { InitLocals = true };
                ILProcessor il = mGetIList.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fRoRef);
                il.Emit(OpCodes.Isinst, mGetIList.ReturnType);
                il.Emit(OpCodes.Ret);
                changed.Add(mGetIList);
                count++;
            }

            // QldWpqhKfJCXeckqbohmBMvHoQOU<TOut>(List<TOut>, bool) & DZWKnAbmWEzBDZIiAwbJeHudDZQ<TOut>(int, List<TOut>, bool)
            TypeDefinition cmTd = module.GetType("Rewired.ControllerMap");
            MethodDefinition cmGetCat = cmTd != null ? cmTd.Methods.FirstOrDefault(m => m.Name == "get_categoryId") : null;
            if (fList != null && cmGetCat != null)
            {
                var fListRef = new FieldReference(fList.Name, fList.FieldType, lqSelf);
                var listGit = (GenericInstanceType)fList.FieldType;
                if (!listGit.ElementType.HasGenericParameters)
                    listGit.ElementType.GenericParameters.Add(new GenericParameter("T", listGit.ElementType));
                var listTp = listGit.ElementType.GenericParameters[0];
                var srcCount = new MethodReference("get_Count", module.TypeSystem.Int32, listGit) { HasThis = true };
                var srcItem = new MethodReference("get_Item", listTp, listGit) { HasThis = true };
                srcItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                foreach (MethodDefinition gm in lqTd.Methods.Where(
                    m => m.HasBody && m.HasGenericParameters &&
                         ((m.Name == "QldWpqhKfJCXeckqbohmBMvHoQOU" && m.Parameters.Count == 2) ||
                          (m.Name == "DZWKnAbmWEzBDZIiAwbJeHudDZQ" && m.Parameters.Count == 3))))
                {
                    bool filterCat = (gm.Parameters.Count == 3);
                    int pList = filterCat ? 1 : 0;
                    int pAppend = filterCat ? 2 : 1;
                    GenericParameter tOut = gm.GenericParameters[0];
                    var dstListGit = (GenericInstanceType)gm.Parameters[pList].ParameterType;
                    var dstClear = new MethodReference("Clear", module.TypeSystem.Void, dstListGit) { HasThis = true };
                    var dstAdd = new MethodReference("Add", module.TypeSystem.Void, dstListGit) { HasThis = true };
                    dstAdd.Parameters.Add(new ParameterDefinition(listTp));

                    gm.Body = new MethodBody(gm) { InitLocals = true };
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    var vAdded = new VariableDefinition(module.TypeSystem.Int32);
                    var vCur = new VariableDefinition(tMap);
                    var vCast = new VariableDefinition(module.TypeSystem.Object);
                    gm.Body.Variables.Add(vI);
                    gm.Body.Variables.Add(vAdded);
                    gm.Body.Variables.Add(vCur);
                    gm.Body.Variables.Add(vCast);
                    ILProcessor il = gm.Body.GetILProcessor();

                    Instruction retZero = il.Create(OpCodes.Ldc_I4_0);
                    Instruction skipClear = il.Create(OpCodes.Ldc_I4_0);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldarg_0);
                    Instruction loopNext = il.Create(OpCodes.Ldloc, vI);

                    il.Emit(OpCodes.Ldarg, gm.Parameters[pList]);
                    il.Emit(OpCodes.Brfalse, retZero);
                    il.Emit(OpCodes.Ldarg, gm.Parameters[pAppend]);
                    il.Emit(OpCodes.Brtrue, skipClear);
                    il.Emit(OpCodes.Ldarg, gm.Parameters[pList]);
                    il.Emit(OpCodes.Callvirt, dstClear);

                    il.Append(skipClear);
                    il.Emit(OpCodes.Stloc, vAdded);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldfld, fListRef);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Callvirt, srcItem);
                    il.Emit(OpCodes.Stloc, vCur);
                    if (filterCat)
                    {
                        il.Emit(OpCodes.Ldloc, vCur);
                        il.Emit(OpCodes.Box, tMap);
                        il.Emit(OpCodes.Isinst, cmTd);
                        il.Emit(OpCodes.Brfalse, loopNext);
                        il.Emit(OpCodes.Ldloc, vCur);
                        il.Emit(OpCodes.Box, tMap);
                        il.Emit(OpCodes.Castclass, cmTd);
                        il.Emit(OpCodes.Callvirt, cmGetCat);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Bne_Un, loopNext);
                    }
                    il.Emit(OpCodes.Ldloc, vCur);
                    il.Emit(OpCodes.Box, tMap);
                    il.Emit(OpCodes.Isinst, tOut);
                    il.Emit(OpCodes.Stloc, vCast);
                    il.Emit(OpCodes.Ldloc, vCast);
                    il.Emit(OpCodes.Brfalse, loopNext);
                    il.Emit(OpCodes.Ldarg, gm.Parameters[pList]);
                    il.Emit(OpCodes.Ldloc, vCast);
                    il.Emit(OpCodes.Unbox_Any, tOut);
                    il.Emit(OpCodes.Callvirt, dstAdd);
                    il.Emit(OpCodes.Ldloc, vAdded);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vAdded);

                    il.Append(loopNext);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fListRef);
                    il.Emit(OpCodes.Callvirt, srcCount);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Emit(OpCodes.Ldloc, vAdded);
                    il.Emit(OpCodes.Ret);

                    il.Append(retZero);
                    il.Emit(OpCodes.Ret);
                    changed.Add(gm);
                    count++;
                }
            }
        }

        // 3. Rewired.Player/ControllerHelper: XwBqXAMJVksxYQmjCzDMPIiuzjT, GetController(2 + generic), GetControllerWithTag(2 + generic)
        if (chTd != null)
        {
            // 3a. XwBqXAMJVksxYQmjCzDMPIiuzjT<T, TMap>: replace __IsInst + Reference with clean `isinst XkXx<T, TMap>`
            MethodDefinition mxw = chTd.Methods.FirstOrDefault(m => m.Name == "XwBqXAMJVksxYQmjCzDMPIiuzjT" && m.HasBody);
            if (mxw != null && xkTd != null && mxw.GenericParameters.Count == 2)
            {
                var xkInst = new GenericInstanceType(xkTd);
                xkInst.GenericArguments.Add(mxw.GenericParameters[0]);
                xkInst.GenericArguments.Add(mxw.GenericParameters[1]);

                MethodBody body = mxw.Body;
                Repairs.Cleanup.LongBranches(body);
                var vSet = new VariableDefinition(xkInst);
                body.Variables.Add(vSet);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();

                int st38Idx = -1, ldsIdx = -1;
                for (int i = 0; i < insns.Count; i++)
                {
                    if (st38Idx < 0 && (insns[i].OpCode == OpCodes.Stloc || insns[i].OpCode == OpCodes.Stloc_S) &&
                        insns[i].Operand == body.Variables[38])
                        st38Idx = i;
                    if (ldsIdx < 0 && insns[i].OpCode == OpCodes.Ldsfld)
                        ldsIdx = i;
                }
                if (st38Idx > 0 && ldsIdx > st38Idx)
                {
                    // Replace [st38Idx+1 .. ldsIdx-1] with `vSet = V_38 as XkXx<T, TMap>`
                    for (int i = st38Idx + 1; i < ldsIdx; i++) { insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null; }
                    Instruction cur = insns[st38Idx];
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, body.Variables[38]),
                        il.Create(OpCodes.Isinst, xkInst),
                        il.Create(OpCodes.Stloc, vSet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    // Replace `ldloc.0; call Reference` and `ldloc.1; call Reference` with `ldloc vSet`
                    for (int i = 1; i < insns.Count; i++)
                    {
                        var mr = insns[i].Operand as MethodReference;
                        if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Reference")
                        {
                            insns[i - 1].OpCode = OpCodes.Ldloc;
                            insns[i - 1].Operand = vSet;
                            insns[i].OpCode = OpCodes.Nop;
                            insns[i].Operand = null;
                        }
                    }
                    // Also nop `ldloc.0; stloc.1` at IL_009d (since vSet is used directly)
                    for (int i = ldsIdx; i + 1 < insns.Count; i++)
                    {
                        if (insns[i].OpCode == OpCodes.Ldloc_0 && insns[i + 1].OpCode == OpCodes.Stloc_1)
                        {
                            insns[i].OpCode = OpCodes.Nop;
                            insns[i + 1].OpCode = OpCodes.Nop;
                            break;
                        }
                    }
                    stripNote(body);
                    changed.Add(mxw);
                    count++;
                }
            }

            // 3b. ControllerHelper::GetController(ControllerType, int) & GetControllerWithTag(ControllerType, string)
            TypeDefinition reInputTd = module.GetType("Rewired.ReInput");
            FieldDefinition fReId = reInputTd != null ? reInputTd.Fields.FirstOrDefault(f => f.Name == "_id") : null;
            MethodDefinition mChkInit = reInputTd != null ? reInputTd.Methods.FirstOrDefault(m => m.Name == "CheckInitialized" && m.Parameters.Count == 1) : null;
            FieldDefinition fChId = chTd.Fields.FirstOrDefault(f => f.Name == "SBmxkshsppDFZPZvftqYxbMuemu");
            FieldDefinition fChSets = chTd.Fields.FirstOrDefault(f => f.Name == "NbWWBWbCwpSgCZuWARHkPAmvoSB");
            TypeDefinition setsTd = chTd.NestedTypes.FirstOrDefault(t => t.Name == "DabrhlyoiDbtsfPBpOtxhBLAiZo");
            MethodDefinition mGetSet = setsTd != null ? setsTd.Methods.FirstOrDefault(m => m.Name == "mdLOjyAvNFPFgndzhOdZJuFBWRe") : null;
            TypeDefinition isetTd = chTd.NestedTypes.FirstOrDefault(t => t.Name == "TcgwZMrluiiHTYCMfiipoqBfDbze");
            MethodDefinition mById = isetTd != null ? isetTd.Methods.FirstOrDefault(m => m.Name == "UwxXdESqIHeWaHXuJVuBGruAFPGi") : null;
            MethodDefinition mByTag = isetTd != null ? isetTd.Methods.FirstOrDefault(m => m.Name == "oPIDRUWpGmmAwYAbYCcCbyWVWYT") : null;

            if (fReId != null && mChkInit != null && fChId != null && fChSets != null && mGetSet != null && mById != null && mByTag != null)
            {
                Action<MethodDefinition, MethodDefinition> fixChLookup = (m, ifaceCall) =>
                {
                    if (m == null) return;
                    m.Body = new MethodBody(m) { InitLocals = true };
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction ok = il.Create(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldsfld, fReId);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fChId);
                    il.Emit(OpCodes.Beq, ok);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fChId);
                    il.Emit(OpCodes.Call, mChkInit);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ret);

                    il.Append(ok);
                    il.Emit(OpCodes.Ldfld, fChSets);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Callvirt, mGetSet);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Callvirt, ifaceCall);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    count++;
                };

                MethodDefinition gc2 = chTd.Methods.FirstOrDefault(m => m.Name == "GetController" && !m.HasGenericParameters && m.Parameters.Count == 2 && m.HasBody);
                MethodDefinition gt2 = chTd.Methods.FirstOrDefault(m => m.Name == "GetControllerWithTag" && !m.HasGenericParameters && m.Parameters.Count == 2 && m.HasBody);
                fixChLookup(gc2, mById);
                fixChLookup(gt2, mByTag);

                // Generic GetController<T>(int) & GetControllerWithTag<T>(string)
                TypeDefinition kwmTd = module.Types.FirstOrDefault(t => t.Name == "KwmYhtfYYeGiObzzBDCqcdIyOjt");
                MethodDefinition mCtrlType = kwmTd != null ? kwmTd.Methods.FirstOrDefault(m => m.Name == "TJjlDvKlnrfWGbBCMBiepuCZloG" && m.HasGenericParameters) : null;
                if (mCtrlType != null && gc2 != null && gt2 != null)
                {
                    Action<MethodDefinition, MethodDefinition> fixChGen = (gm, nonGen) =>
                    {
                        if (gm == null) return;
                        GenericParameter tp = gm.GenericParameters[0];
                        var getTypeM = new GenericInstanceMethod(mCtrlType);
                        getTypeM.GenericArguments.Add(tp);

                        gm.Body = new MethodBody(gm) { InitLocals = true };
                        var vObj = new VariableDefinition(module.TypeSystem.Object);
                        var vDef = new VariableDefinition(tp);
                        gm.Body.Variables.Add(vObj);
                        gm.Body.Variables.Add(vDef);
                        ILProcessor il = gm.Body.GetILProcessor();
                        Instruction retDef = il.Create(OpCodes.Ldloca, vDef);

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, getTypeM);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Call, nonGen);
                        il.Emit(OpCodes.Isinst, tp);
                        il.Emit(OpCodes.Stloc, vObj);
                        il.Emit(OpCodes.Ldloc, vObj);
                        il.Emit(OpCodes.Brfalse, retDef);
                        il.Emit(OpCodes.Ldloc, vObj);
                        il.Emit(OpCodes.Unbox_Any, tp);
                        il.Emit(OpCodes.Ret);

                        il.Append(retDef);
                        il.Emit(OpCodes.Initobj, tp);
                        il.Emit(OpCodes.Ldloc, vDef);
                        il.Emit(OpCodes.Ret);
                        changed.Add(gm);
                        count++;
                    };
                    fixChGen(chTd.Methods.FirstOrDefault(m => m.Name == "GetController" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody), gc2);
                    fixChGen(chTd.Methods.FirstOrDefault(m => m.Name == "GetControllerWithTag" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody), gt2);
                }
            }
        }

        // 4. Rewired.Player/ControllerHelper/MapHelper
        if (mhTd != null)
        {
            TypeDefinition ljTd = module.Types.FirstOrDefault(t => t.Name == "LjRrIlrXFxtzXVheOVfGqEbjFxq");
            MethodDefinition ljGetMapsGen = ljTd != null
                ? ljTd.Methods.FirstOrDefault(m => m.Name == "nOHMORdGQpxlCjooTBszdADcPPr" && m.HasGenericParameters && m.Parameters.Count == 0)
                : null;
            TypeDefinition isetTd = chTd.NestedTypes.FirstOrDefault(t => t.Name == "TcgwZMrluiiHTYCMfiipoqBfDbze");
            MethodDefinition isetItem = isetTd != null ? isetTd.Methods.FirstOrDefault(m => m.Name == "get_Item") : null;
            TypeDefinition iwTd = chTd.NestedTypes.FirstOrDefault(t => t.Name == "WQWbJCElJYMFHmDPJJzrCSpAhMk");
            MethodDefinition iwMapSet = iwTd != null ? iwTd.Methods.FirstOrDefault(m => m.Name == "get_mapSet") : null;

            // 4a. RnzidekCpKaWxFPAhFaQSJujcrNd<T>(int) & (Controller): replace 0x1800C9A60 with mapSet.nOHMORdGQpxlCjooTBszdADcPPr<T>()
            if (ljGetMapsGen != null && isetItem != null && iwMapSet != null)
            {
                foreach (MethodDefinition rm in mhTd.Methods.Where(m => m.Name == "RnzidekCpKaWxFPAhFaQSJujcrNd" && m.HasBody && m.HasGenericParameters))
                {
                    var callGen = new GenericInstanceMethod(ljGetMapsGen);
                    callGen.GenericArguments.Add(rm.GenericParameters[0]);
                    MethodBody body = rm.Body;
                    Repairs.Cleanup.LongBranches(body);
                    var insns = body.Instructions;
                    ILProcessor il = body.GetILProcessor();
                    for (int i = 0; i + 1 < insns.Count; i++)
                    {
                        if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__native_0x1800C9A60"))
                        {
                            bool byIdx = (rm.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
                            Instruction anchor = insns[i];
                            insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                            insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                            Instruction cur = anchor;
                            Instruction[] seq = byIdx
                                ? new[]
                                {
                                    il.Create(OpCodes.Ldloc_0),
                                    il.Create(OpCodes.Ldloc_1),
                                    il.Create(OpCodes.Callvirt, isetItem),
                                    il.Create(OpCodes.Callvirt, iwMapSet),
                                    il.Create(OpCodes.Callvirt, callGen),
                                }
                                : new[]
                                {
                                    il.Create(OpCodes.Ldloc_1),
                                    il.Create(OpCodes.Callvirt, iwMapSet),
                                    il.Create(OpCodes.Callvirt, callGen),
                                };
                            foreach (Instruction ins in seq) { il.InsertAfter(cur, ins); cur = ins; }
                            stripNote(body);
                            changed.Add(rm);
                            count++;
                            break;
                        }
                    }
                }
            }

            // 4b. MapHelper::GetMap<T>(...) (3 overloads) & GetFirstMapInCategory<T>(int, int):
            // Replace the `__IsInst` + `Reference<T>` tail with clean `V_3 as T`
            foreach (MethodDefinition gm in mhTd.Methods.Where(
                m => m.HasBody && m.HasGenericParameters &&
                     (m.Name == "GetMap" || (m.Name == "GetFirstMapInCategory" && m.Parameters.Count == 2 && m.Parameters[1].ParameterType.MetadataType == MetadataType.Int32))))
            {
                MethodBody body = gm.Body;
                var insns = body.Instructions;
                int isInstIdx = -1;
                for (int i = 0; i < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__IsInst("))
                    {
                        isInstIdx = i;
                        break;
                    }
                }
                if (isInstIdx < 0) continue;

                // Rewrite cleanly from the existing non-generic call in the method
                MethodReference innerCall = null, mapTypeCall = null, chkInitCall = null;
                FieldReference fIdRef = null, fReIdRef = null;
                foreach (Instruction ins in insns)
                {
                    var mr = ins.Operand as MethodReference;
                    var fr = ins.Operand as FieldReference;
                    if (mr != null && (mr.Name == "STuWcKwRCeblQVcWQxdXuxqxQpZ" || mr.Name == "BIPHEjYJlbRyERZGjsivGFYaNvU")) innerCall = mr;
                    if (mr != null && mr.Name == "jIZwNeVkvJwFOxZjugqkkMCfUek") mapTypeCall = mr;
                    if (mr != null && mr.Name == "CheckInitialized") chkInitCall = mr;
                    if (fr != null && fr.Name == "SBmxkshsppDFZPZvftqYxbMuemu") fIdRef = fr;
                    if (fr != null && fr.Name == "_id") fReIdRef = fr;
                }
                if (innerCall == null || mapTypeCall == null || chkInitCall == null || fIdRef == null || fReIdRef == null) continue;

                GenericParameter tp = gm.GenericParameters[0];
                gm.Body = new MethodBody(gm) { InitLocals = true };
                var vObj = new VariableDefinition(module.TypeSystem.Object);
                var vDef = new VariableDefinition(tp);
                gm.Body.Variables.Add(vObj);
                gm.Body.Variables.Add(vDef);
                ILProcessor il = gm.Body.GetILProcessor();
                Instruction ok = il.Create(OpCodes.Ldarg_0);
                Instruction retDef = il.Create(OpCodes.Ldloca, vDef);

                il.Emit(OpCodes.Ldsfld, fReIdRef);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fIdRef);
                il.Emit(OpCodes.Beq, ok);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fIdRef);
                il.Emit(OpCodes.Call, chkInitCall);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Br, retDef);

                il.Append(ok);
                il.Emit(OpCodes.Call, mapTypeCall);
                foreach (ParameterDefinition p in gm.Parameters)
                    il.Emit(OpCodes.Ldarg, p);
                il.Emit(OpCodes.Callvirt, innerCall);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Stloc, vObj);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Brfalse, retDef);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Ret);

                il.Append(retDef);
                il.Emit(OpCodes.Initobj, tp);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Emit(OpCodes.Ret);
                changed.Add(gm);
                count++;
            }

            // 4c. MapHelper::Get{Element,Button,Axis}MapsWithAction(ControllerType, int, int, bool, List<ActionElementMap>)
            foreach (string mName in new[] { "GetElementMapsWithAction", "GetButtonMapsWithAction", "GetAxisMapsWithAction" })
            {
                MethodDefinition m5 = mhTd.Methods.FirstOrDefault(
                    m => m.Name == mName && m.HasBody && m.Parameters.Count == 5 &&
                         m.Parameters[0].ParameterType.Name == "ControllerType" &&
                         m.Parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                         m.Parameters[2].ParameterType.MetadataType == MetadataType.Int32);
                MethodDefinition m4 = mhTd.Methods.FirstOrDefault(
                    m => m.Name == mName && m.Parameters.Count == 4 &&
                         m.Parameters[0].ParameterType.FullName == "Rewired.Controller" &&
                         m.Parameters[1].ParameterType.MetadataType == MetadataType.Int32);
                if (m5 == null || m4 == null) continue;
                MethodReference getCtrls = null, getCtrl = null;
                foreach (Instruction ins in m5.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == "get_controllers") getCtrls = mr;
                    if (mr != null && mr.Name == "GetController") getCtrl = mr;
                }
                if (getCtrls == null || getCtrl == null) continue;

                m5.Body = new MethodBody(m5) { InitLocals = true };
                ILProcessor il = m5.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getCtrls);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, getCtrl);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg, m5.Parameters[3]);
                il.Emit(OpCodes.Ldarg, m5.Parameters[4]);
                il.Emit(OpCodes.Callvirt, m4);
                il.Emit(OpCodes.Ret);
                changed.Add(m5);
                count++;
            }
        }

        log.Add(Tag + " repaired Player/ControllerHelper/MapHelper/MapSet (" + count + " methods)");
        return count;
    }

    // Repair ReInput platform-error string literal (__MetadataInitInline) and ControllerWithAxes::.ctor (__ArraySetAt).
    static int FixMiscRewiredGaps(ModuleDefinition module, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        int count = 0;

        // 1. Rewired.ReInput::IljfnJUmKydrECUmwNwYpVmhWly: replace __MetadataInitInline at IL_0657 with "Windows"
        TypeDefinition ri = module.GetType("Rewired.ReInput");
        MethodDefinition riInit = ri != null ? ri.Methods.FirstOrDefault(m => m.Name == "IljfnJUmKydrECUmwNwYpVmhWly" && m.HasBody) : null;
        if (riInit != null)
        {
            MethodBody body = riInit.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            bool fixedMeta = false;
            for (int i = 0; i + 6 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__MetadataInitInline"))
                {
                    // Nop `ldstr; call Opaque; stloc V55` and replace both `ldloc V55; call Reference<string>` with `ldstr "Windows"`
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    insns[i + 2].OpCode = OpCodes.Nop; insns[i + 2].Operand = null;
                    for (int j = i + 3; j < Math.Min(insns.Count, i + 12); j++)
                    {
                        var mr = insns[j].Operand as MethodReference;
                        if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Reference")
                        {
                            insns[j - 1].OpCode = OpCodes.Ldstr;
                            insns[j - 1].Operand = "Windows";
                            insns[j].OpCode = OpCodes.Nop;
                            insns[j].Operand = null;
                        }
                    }
                    fixedMeta = true;
                    break;
                }
            }
            if (fixedMeta)
            {
                if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
                {
                    var noteMr = insns[1].Operand as MethodReference;
                    if (noteMr != null && noteMr.DeclaringType.FullName == "__Rewind" && noteMr.Name == "Note")
                    {
                        insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                        insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                    }
                }
                changed.Add(riInit);
                log.Add(Tag + " repaired ReInput::IljfnJUmKydrECUmwNwYpVmhWly (__MetadataInitInline)");
                count++;
            }
        }

        // 2. Rewired.ControllerWithAxes::.ctor: replace __ArraySetAt with axes2D[V_1] = V_28, drop dead 0x180250F0C
        TypeDefinition cwa = module.GetType("Rewired.ControllerWithAxes");
        if (cwa != null)
        {
            TypeDefinition ctrl = module.GetType("Rewired.Controller");
            TypeDefinition axis2d = ctrl != null ? ctrl.NestedTypes.FirstOrDefault(t => t.Name == "Axis2D") : null;
            foreach (MethodDefinition ctor in cwa.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody))
            {
                var insns = ctor.Body.Instructions;
                bool touched = false;
                Repairs.Cleanup.LongBranches(ctor.Body);
                ILProcessor il = ctor.Body.GetILProcessor();
                for (int i = 0; i + 1 < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__ArraySetAt(") && axis2d != null)
                    {
                        Instruction anchor = insns[i];
                        insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                        insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                        Instruction cur = anchor;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Ldloc_2),
                            il.Create(OpCodes.Ldloc_1),
                            il.Create(OpCodes.Ldloc, ctor.Body.Variables[28]),
                            il.Create(OpCodes.Stelem_Any, axis2d),
                        })
                        {
                            il.InsertAfter(cur, ins);
                            cur = ins;
                        }
                        touched = true;
                    }
                    else if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("0x180250F0C"))
                    {
                        insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                        insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                        touched = true;
                    }
                }
                if (touched)
                {
                    if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
                    {
                        var noteMr = insns[1].Operand as MethodReference;
                        if (noteMr != null && noteMr.DeclaringType.FullName == "__Rewind" && noteMr.Name == "Note")
                        {
                            insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                            insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                        }
                    }
                    changed.Add(ctor);
                    log.Add(Tag + " repaired ControllerWithAxes::.ctor (__ArraySetAt)");
                    count++;
                }
            }
        }

        return count;
    }

    // Repair Rewired joystick-attachment Rewind gaps hit when a physical gamepad ("PS Vita" etc.) connects:
    //  1. Rewired.Joystick::.ctor(BridgedController)
    //  2. Rewired.Data.Mapping.HardwareJoystickMap::{GetUniversalDefaultMapRoot,GetUniversalDefaultMap,TryGetFirstValidMap,TryGetFirstMatchingMap}<T>
    //  3. Rewired.Data.Mapping.HardwareJoystickMap/Platform_Fallback_Base::IsElementIdentifierMapped(int)
    //  4. Rewired.Controller::{GetExtension,GetTemplate}<T> and Rewired.ControllerTemplate::GetElement<T>
    static int FixJoystickAndHardwareMapGaps(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        int count = 0;

        // 1. Rewired.Joystick::.ctor(BridgedController)
        TypeDefinition joyTd = module.GetType("Rewired.Joystick");
        TypeDefinition bcTd = module.GetType("Rewired.BridgedController");
        TypeDefinition bhwTd = module.GetType("Rewired.BridgedControllerHWInfo");
        TypeDefinition ctrlTd = module.GetType("Rewired.Controller");
        if (joyTd != null && bcTd != null && bhwTd != null && ctrlTd != null)
        {
            MethodDefinition ctor1 = joyTd.Methods.FirstOrDefault(
                m => m.IsConstructor && !m.IsStatic && m.HasBody && m.Parameters.Count == 1 &&
                     m.Parameters[0].ParameterType.FullName == "Rewired.BridgedController");
            MethodDefinition ctor12 = joyTd.Methods.FirstOrDefault(
                m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 12);
            if (ctor1 != null && ctor12 != null)
            {
                // Extract exact call/field references from the existing recovered body so all generic/obfuscated tokens match.
                MethodReference getRewiredId = null, getJsName = null, strIsNullOrEmpty = null,
                    cduCtor = null, arrPopulate = null, guidOpNeq = null, getTemplatesForGuid = null,
                    icollCount = null, ilistItem = null, objEq = null, listCtor = null, listAdd = null,
                    listToArray = null, setTemplates = null, onInit = null, getExtTools = null,
                    getTemplateTypeGuid = null, tmplPayloadCtor = null, createTemplate = null;
                TypeReference iVibType = null, timerAbsType = null, listTmplType = null;
                FieldReference fGuidEmpty = null;

                foreach (Instruction ins in ctor1.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    var fr = ins.Operand as FieldReference;
                    var tr = ins.Operand as TypeReference;
                    if (mr != null)
                    {
                        if (mr.Name == "get_rewiredId") getRewiredId = mr;
                        else if (mr.Name == "get_name" && mr.DeclaringType.Name == "IInputManagerJoystickPublic") getJsName = mr;
                        else if (mr.Name == "IsNullOrEmpty") strIsNullOrEmpty = mr;
                        else if (mr.Name == ".ctor" && mr.DeclaringType.Name == "ControllerDataUpdater") cduCtor = mr;
                        else if (mr.Name == "Populate" && mr.DeclaringType.Name == "ArrayTools") arrPopulate = mr;
                        else if (mr.Name == "op_Inequality" && mr.DeclaringType.Name == "Guid") guidOpNeq = mr;
                        else if (mr.Name == "NwLMzWBoVInqXhRAvUJxwlwLgry") getTemplatesForGuid = mr;
                        else if (mr.Name == "get_Count" && mr.DeclaringType.FullName.Contains("HardwareJoystickTemplateMap")) icollCount = mr;
                        else if (mr.Name == "get_Item" && mr.DeclaringType.FullName.Contains("HardwareJoystickTemplateMap")) ilistItem = mr;
                        else if (mr.Name == "op_Equality" && mr.DeclaringType.FullName == "UnityEngine.Object") objEq = mr;
                        else if (mr.Name == ".ctor" && mr.DeclaringType.FullName.Contains("IControllerTemplate")) { listCtor = mr; listTmplType = mr.DeclaringType; }
                        else if (mr.Name == "Add" && mr.DeclaringType.FullName.Contains("IControllerTemplate")) listAdd = mr;
                        else if (mr.Name == "ToArray" && mr.DeclaringType.FullName.Contains("IControllerTemplate")) listToArray = mr;
                        else if (mr.Name == "WgmUOrDLGlmvZYpcMBtxBtqkohh") setTemplates = mr;
                        else if (mr.Name == "VBMAdMfUBOwERgwdflafhltpBVWY") onInit = mr;
                        else if (mr.Name == "get_externalTools") getExtTools = mr;
                        else if (mr.Name == ".ctor" && mr.DeclaringType.Name == "iHjuSiZpHAsmKbJhaDVJbfWZWjt") tmplPayloadCtor = mr;
                        else if (mr.DeclaringType.Name == "HardwareControllerTemplateMap" && mr.ReturnType.FullName == "System.Guid") getTemplateTypeGuid = mr;
                        else if (mr.DeclaringType.Name == "IExternalTools" && mr.Parameters.Count == 2 && mr.Parameters[0].ParameterType.FullName == "System.Guid") createTemplate = mr;
                    }
                    if (fr != null && fr.Name == "Empty" && fr.DeclaringType.FullName == "System.Guid") fGuidEmpty = fr;
                    if (tr != null && tr.Name == "IControllerVibrator") iVibType = tr;
                    if (tr != null && tr.Name == "TimerAbs") timerAbsType = tr;
                }

                FieldDefinition fSrcJs = bcTd.Fields.FirstOrDefault(f => f.Name == "sourceJoystick");
                FieldDefinition fInputSrc = bhwTd.Fields.FirstOrDefault(f => f.Name == "inputSource");
                FieldDefinition fInputMgrSrc = bhwTd.Fields.FirstOrDefault(f => f.Name == "inputManagerSource");
                FieldDefinition fIsBt = bhwTd.Fields.FirstOrDefault(f => f.Name == "hw_isBluetoothDevice");
                FieldDefinition fBtName = bhwTd.Fields.FirstOrDefault(f => f.Name == "hw_bluetoothDeviceName");
                FieldDefinition fProdName = bcTd.Fields.FirstOrDefault(f => f.Name == "productName");
                FieldDefinition fHwId = bhwTd.Fields.FirstOrDefault(f => f.Name == "hardwareIdentifier");
                FieldDefinition fTypeGuid = bcTd.Fields.FirstOrDefault(f => f.Name == "controllerTypeGuid");
                FieldDefinition fAxisCnt = bcTd.Fields.FirstOrDefault(f => f.Name == "axisCount");
                FieldDefinition fBtnCnt = bcTd.Fields.FirstOrDefault(f => f.Name == "buttonCount");
                FieldDefinition fPressure = bcTd.Fields.FirstOrDefault(f => f.Name == "isButtonPressureSensitive");
                FieldDefinition fGameMap = bcTd.Fields.FirstOrDefault(f => f.Name == "gameHardwareMap");
                FieldDefinition fExt = bcTd.Fields.FirstOrDefault(f => f.Name == "controllerExtension");
                FieldDefinition fHats = bcTd.Fields.FirstOrDefault(f => f.Name == "unknownControllerHats");
                FieldDefinition fSuppVib = bhwTd.Fields.FirstOrDefault(f => f.Name == "hw_supportsVibration");
                FieldDefinition fSuppVoice = bhwTd.Fields.FirstOrDefault(f => f.Name == "hw_supportsVoice");
                FieldDefinition fMotorCnt = bhwTd.Fields.FirstOrDefault(f => f.Name == "hw_localVibrationMotorCount");

                FieldDefinition jSrcJs = joyTd.Fields.FirstOrDefault(f => f.Name == "SCcpHGmKkKHrhjNArxMwLrKriajd");
                FieldDefinition jSuppVib = joyTd.Fields.FirstOrDefault(f => f.Name == "GpmFnBAxUAdXwLkqaXOSEemYXrFI");
                FieldDefinition jSuppVoice = joyTd.Fields.FirstOrDefault(f => f.Name == "tLLssZQnFqTggAZWaCSOsEdqnLi");
                FieldDefinition jMotorCnt = joyTd.Fields.FirstOrDefault(f => f.Name == "VVhgLAeFmigjNmGXNcHtgCjEiapm");
                FieldDefinition jVibLevels = joyTd.Fields.FirstOrDefault(f => f.Name == "cLLBlpsDXvfsYCchjcUtbZigMYS");
                FieldDefinition jVibTimers = joyTd.Fields.FirstOrDefault(f => f.Name == "gHIVPONHlarbrgDHNByMDTYKqarF");
                FieldDefinition jCanVib = joyTd.Fields.FirstOrDefault(f => f.Name == "cUrKEUZCFlKCrmVTkHgbrJZEKZA");
                FieldDefinition cHwTypeGuid = ctrlTd.Fields.FirstOrDefault(f => f.Name == "fIcXfqCOzQsnxIOcRigOBZXpXnvF");

                if (getRewiredId != null && getJsName != null && strIsNullOrEmpty != null && cduCtor != null &&
                    arrPopulate != null && guidOpNeq != null && getTemplatesForGuid != null && icollCount != null &&
                    ilistItem != null && objEq != null && listCtor != null && listAdd != null && listToArray != null &&
                    setTemplates != null && onInit != null && getExtTools != null && getTemplateTypeGuid != null &&
                    tmplPayloadCtor != null && createTemplate != null && iVibType != null && timerAbsType != null &&
                    fGuidEmpty != null && fSrcJs != null && jSrcJs != null && cHwTypeGuid != null)
                {
                    ctor1.Body = new MethodBody(ctor1) { InitLocals = true };
                    var vName = new VariableDefinition(module.TypeSystem.String);
                    var vUpdater = new VariableDefinition(cduCtor.DeclaringType);
                    var vMotors = new VariableDefinition(module.TypeSystem.Int32);
                    var vMaps = new VariableDefinition(getTemplatesForGuid.ReturnType);
                    var vList = new VariableDefinition(listTmplType);
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    var vMap = new VariableDefinition(getTemplateTypeGuid.DeclaringType);
                    var vTmpl = new VariableDefinition(createTemplate.ReturnType);
                    ctor1.Body.Variables.Add(vName);
                    ctor1.Body.Variables.Add(vUpdater);
                    ctor1.Body.Variables.Add(vMotors);
                    ctor1.Body.Variables.Add(vMaps);
                    ctor1.Body.Variables.Add(vList);
                    ctor1.Body.Variables.Add(vI);
                    ctor1.Body.Variables.Add(vMap);
                    ctor1.Body.Variables.Add(vTmpl);

                    ILProcessor il = ctor1.Body.GetILProcessor();
                    Instruction useProdName = il.Create(OpCodes.Ldarg_1);
                    Instruction haveName = il.Create(OpCodes.Stloc, vName);
                    Instruction vibZero = il.Create(OpCodes.Ldc_I4_0);
                    Instruction storeMotors = il.Create(OpCodes.Stloc, vMotors);
                    Instruction afterVib = il.Create(OpCodes.Ldarg_0);
                    Instruction afterTemplates = il.Create(OpCodes.Ldarg_0);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vMaps);
                    Instruction loopNext = il.Create(OpCodes.Ldloc, vI);
                    Instruction haveList = il.Create(OpCodes.Ldloc, vList);
                    Instruction tryStart = il.Create(OpCodes.Call, getExtTools);
                    Instruction catchStart = il.Create(OpCodes.Pop);
                    Instruction afterLoop = il.Create(OpCodes.Ldloc, vList);

                    // name = (bc.hw_isBluetoothDevice && !IsNullOrEmpty(bc.hw_bluetoothDeviceName)) ? bc.hw_bluetoothDeviceName : bc.productName
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fIsBt);
                    il.Emit(OpCodes.Brfalse, useProdName);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fBtName);
                    il.Emit(OpCodes.Call, strIsNullOrEmpty);
                    il.Emit(OpCodes.Brtrue, useProdName);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fBtName);
                    il.Emit(OpCodes.Br, haveName);
                    il.Append(useProdName);
                    il.Emit(OpCodes.Ldfld, fProdName);
                    il.Append(haveName);

                    // updater = new ControllerDataUpdater(bc.inputManagerSource, bc.axisCount, bc.buttonCount, bc.unknownControllerHats)
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fInputMgrSrc);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fAxisCnt);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fBtnCnt);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fHats);
                    il.Emit(OpCodes.Newobj, cduCtor);
                    il.Emit(OpCodes.Stloc, vUpdater);

                    // this..ctor(bc.sourceJoystick.rewiredId, bc.inputSource, bc.sourceJoystick.name, name,
                    //            bc.hardwareIdentifier, bc.controllerTypeGuid, bc.axisCount, bc.buttonCount,
                    //            bc.isButtonPressureSensitive, bc.gameHardwareMap, bc.controllerExtension, updater)
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fSrcJs);
                    il.Emit(OpCodes.Callvirt, getRewiredId);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fInputSrc);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fSrcJs);
                    il.Emit(OpCodes.Callvirt, getJsName);
                    il.Emit(OpCodes.Ldloc, vName);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fHwId);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fTypeGuid);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fAxisCnt);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fBtnCnt);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fPressure);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fGameMap);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fExt);
                    il.Emit(OpCodes.Ldloc, vUpdater);
                    il.Emit(OpCodes.Call, ctor12);

                    // Copy joystick hardware flags
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fSrcJs);
                    il.Emit(OpCodes.Stfld, jSrcJs);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fSuppVib);
                    il.Emit(OpCodes.Stfld, jSuppVib);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fSuppVoice);
                    il.Emit(OpCodes.Stfld, jSuppVoice);

                    // motors = (bc.controllerExtension is IControllerVibrator) ? 0 : bc.hw_localVibrationMotorCount
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fExt);
                    il.Emit(OpCodes.Isinst, iVibType);
                    il.Emit(OpCodes.Brtrue, vibZero);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, fMotorCnt);
                    il.Emit(OpCodes.Br, storeMotors);
                    il.Append(vibZero);
                    il.Append(storeMotors);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, vMotors);
                    il.Emit(OpCodes.Stfld, jMotorCnt);

                    // if (supportsVibration && motors > 0) init vibration arrays
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, jSuppVib);
                    il.Emit(OpCodes.Brfalse, afterVib);
                    il.Emit(OpCodes.Ldloc, vMotors);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ble, afterVib);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, vMotors);
                    il.Emit(OpCodes.Newarr, module.TypeSystem.Single);
                    il.Emit(OpCodes.Stfld, jVibLevels);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, vMotors);
                    il.Emit(OpCodes.Newarr, timerAbsType);
                    il.Emit(OpCodes.Stfld, jVibTimers);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, jVibTimers);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ldloc, vMotors);
                    il.Emit(OpCodes.Call, arrPopulate);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Stfld, jCanVib);

                    // Templates: if (hardwareTypeGuid != Guid.Empty) { ... }
                    il.Append(afterVib);
                    il.Emit(OpCodes.Ldfld, cHwTypeGuid);
                    il.Emit(OpCodes.Ldsfld, fGuidEmpty);
                    il.Emit(OpCodes.Call, guidOpNeq);
                    il.Emit(OpCodes.Brfalse, afterTemplates);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, cHwTypeGuid);
                    il.Emit(OpCodes.Call, getTemplatesForGuid);
                    il.Emit(OpCodes.Stloc, vMaps);
                    il.Emit(OpCodes.Ldloc, vMaps);
                    il.Emit(OpCodes.Brfalse, afterTemplates);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Callvirt, ilistItem);
                    il.Emit(OpCodes.Stloc, vMap);
                    il.Emit(OpCodes.Ldloc, vMap);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, objEq);
                    il.Emit(OpCodes.Brtrue, loopNext);

                    // try { tmpl = externalTools.CreateControllerTemplate(map.typeGuid, new Payload(this, map)); if (tmpl != null) list.Add(tmpl); } catch (Exception) {}
                    il.Append(tryStart);
                    il.Emit(OpCodes.Ldloc, vMap);
                    il.Emit(OpCodes.Callvirt, getTemplateTypeGuid);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, vMap);
                    il.Emit(OpCodes.Newobj, tmplPayloadCtor);
                    il.Emit(OpCodes.Callvirt, createTemplate);
                    il.Emit(OpCodes.Stloc, vTmpl);
                    il.Emit(OpCodes.Ldloc, vTmpl);
                    il.Emit(OpCodes.Brfalse, catchStart); // wait: leave out of try!
                    // Patch branch above: let's emit leave cleanly inside try
                    Instruction leaveTry = il.Create(OpCodes.Leave, loopNext);
                    ctor1.Body.Instructions[ctor1.Body.Instructions.Count - 1].Operand = leaveTry;
                    il.Emit(OpCodes.Ldloc, vList);
                    il.Emit(OpCodes.Brtrue, haveList);
                    il.Emit(OpCodes.Newobj, listCtor);
                    il.Emit(OpCodes.Stloc, vList);
                    il.Append(haveList);
                    il.Emit(OpCodes.Ldloc, vTmpl);
                    il.Emit(OpCodes.Callvirt, listAdd);
                    il.Append(leaveTry);

                    il.Append(catchStart);
                    il.Emit(OpCodes.Leave, loopNext);

                    il.Append(loopNext);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vMaps);
                    il.Emit(OpCodes.Callvirt, icollCount);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Append(afterLoop);
                    il.Emit(OpCodes.Brfalse, afterTemplates);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, vList);
                    il.Emit(OpCodes.Callvirt, listToArray);
                    il.Emit(OpCodes.Callvirt, setTemplates);

                    il.Append(afterTemplates);
                    il.Emit(OpCodes.Callvirt, onInit);
                    il.Emit(OpCodes.Ret);

                    ctor1.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
                    {
                        CatchType = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary),
                        TryStart = tryStart,
                        TryEnd = catchStart,
                        HandlerStart = catchStart,
                        HandlerEnd = loopNext,
                    });

                    changed.Add(ctor1);
                    log.Add(Tag + " repaired Rewired.Joystick::.ctor(BridgedController)");
                    count++;
                }
                else
                {
                    errors.Add(Tag + ": Rewired.Joystick::.ctor(BridgedController) missing expected refs");
                }
            }
        }

        // 2. Rewired.Data.Mapping.HardwareJoystickMap generic map lookup methods
        TypeDefinition hjmTd = module.GetType("Rewired.Data.Mapping.HardwareJoystickMap");
        if (hjmTd != null)
        {
            TypeDefinition platTd = hjmTd.NestedTypes.FirstOrDefault(t => t.Name == "Platform");
            TypeDefinition fbBaseTd = hjmTd.NestedTypes.FirstOrDefault(t => t.Name == "Platform_Fallback_Base");
            TypeDefinition sdlBaseTd = hjmTd.NestedTypes.FirstOrDefault(t => t.Name == "Platform_SDL2_Base");
            FieldDefinition fFbWin = hjmTd.Fields.FirstOrDefault(f => f.Name == "fallback_Windows");
            FieldDefinition fSdlWin = hjmTd.Fields.FirstOrDefault(f => f.Name == "sdl2_Windows");

            var typeType = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
            var getTypeFromHandle = new MethodReference("GetTypeFromHandle", typeType, typeType) { HasThis = false };
            getTypeFromHandle.Parameters.Add(new ParameterDefinition(
                new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary) { IsValueType = true }));
            var nieType = new TypeReference("System", "NotImplementedException", module, module.TypeSystem.CoreLibrary);
            var nieCtor = new MethodReference(".ctor", module.TypeSystem.Void, nieType) { HasThis = true };

            // Helper to emit: (obj is T) ? (T)(object)obj : default(T) and ret
            Action<ILProcessor, VariableDefinition, GenericParameter> emitReturnCastOrDefault = (il, vDef, tp) =>
            {
                Instruction notMatch = il.Create(OpCodes.Pop);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse, notMatch);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Ret);
                il.Append(notMatch);
                il.Emit(OpCodes.Ldloca, vDef);
                il.Emit(OpCodes.Initobj, tp);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Emit(OpCodes.Ret);
            };

            // 2a. GetUniversalDefaultMapRoot<T>(Type mapType, out int platformId)
            MethodDefinition mRoot = hjmTd.Methods.FirstOrDefault(
                m => m.Name == "GetUniversalDefaultMapRoot" && m.HasGenericParameters && m.Parameters.Count == 2 && m.HasBody);
            if (mRoot != null && fbBaseTd != null && sdlBaseTd != null && fFbWin != null && fSdlWin != null)
            {
                GenericParameter tp = mRoot.GenericParameters[0];
                mRoot.Body = new MethodBody(mRoot) { InitLocals = true };
                var vDef = new VariableDefinition(tp);
                mRoot.Body.Variables.Add(vDef);
                ILProcessor il = mRoot.Body.GetILProcessor();
                Instruction chkSdl = il.Create(OpCodes.Ldarg_1);
                Instruction notImpl = il.Create(OpCodes.Newobj, nieCtor);

                // if (mapType == typeof(Platform_Fallback_Base)) { platformId = 4; return fallback_Windows as T; }
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldtoken, fbBaseTd);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, chkSdl);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Stind_I4);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fFbWin);
                emitReturnCastOrDefault(il, vDef, tp);

                // if (mapType == typeof(Platform_SDL2_Base)) { platformId = 38; return sdl2_Windows as T; }
                il.Append(chkSdl);
                il.Emit(OpCodes.Ldtoken, sdlBaseTd);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, notImpl);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)38);
                il.Emit(OpCodes.Stind_I4);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSdlWin);
                emitReturnCastOrDefault(il, vDef, tp);

                il.Append(notImpl);
                il.Emit(OpCodes.Throw);
                changed.Add(mRoot);
                count++;
            }

            // 2b. GetUniversalDefaultMap<T>(out int platformId, out int variantIndex)
            MethodDefinition mUdm = hjmTd.Methods.FirstOrDefault(
                m => m.Name == "GetUniversalDefaultMap" && m.HasGenericParameters && m.Parameters.Count == 2 && m.HasBody);
            if (mUdm != null && mRoot != null && platTd != null)
            {
                MethodDefinition mSelfOrVarAllowed = platTd.Methods.FirstOrDefault(x => x.Name == "get_selfOrVariantIsAllowed");
                MethodDefinition mIsAllowed = platTd.Methods.FirstOrDefault(x => x.Name == "get_isAllowed");
                MethodDefinition mVarsBase = platTd.Methods.FirstOrDefault(x => x.Name == "get_variants_base");
                MethodReference icollCount = null, ilistItem = null;
                foreach (Instruction ins in mUdm.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == "get_Count") icollCount = mr;
                    if (mr != null && mr.Name == "get_Item") ilistItem = mr;
                }
                if (mSelfOrVarAllowed != null && mIsAllowed != null && mVarsBase != null && icollCount != null && ilistItem != null)
                {
                    GenericParameter tp = mUdm.GenericParameters[0];
                    var rootInst = new GenericInstanceMethod(mRoot);
                    rootInst.GenericArguments.Add(tp);

                    mUdm.Body = new MethodBody(mUdm) { InitLocals = true };
                    var vRoot = new VariableDefinition(tp);
                    var vPlat = new VariableDefinition(platTd);
                    var vVars = new VariableDefinition(mVarsBase.ReturnType);
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    var vVar = new VariableDefinition(platTd);
                    var vDef = new VariableDefinition(tp);
                    mUdm.Body.Variables.Add(vRoot);
                    mUdm.Body.Variables.Add(vPlat);
                    mUdm.Body.Variables.Add(vVars);
                    mUdm.Body.Variables.Add(vI);
                    mUdm.Body.Variables.Add(vVar);
                    mUdm.Body.Variables.Add(vDef);

                    ILProcessor il = mUdm.Body.GetILProcessor();
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction retRoot = il.Create(OpCodes.Ldloc, vRoot);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vVars);
                    Instruction loopNext = il.Create(OpCodes.Ldloc, vI);

                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Stind_I4);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldtoken, tp);
                    il.Emit(OpCodes.Call, getTypeFromHandle);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Call, rootInst);
                    il.Emit(OpCodes.Stloc, vRoot);

                    il.Emit(OpCodes.Ldloc, vRoot);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Isinst, platTd);
                    il.Emit(OpCodes.Stloc, vPlat);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Callvirt, mSelfOrVarAllowed);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Callvirt, mIsAllowed);
                    il.Emit(OpCodes.Brtrue, retRoot);

                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Callvirt, mVarsBase);
                    il.Emit(OpCodes.Stloc, vVars);
                    il.Emit(OpCodes.Ldloc, vVars);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Callvirt, ilistItem);
                    il.Emit(OpCodes.Stloc, vVar);
                    il.Emit(OpCodes.Ldloc, vVar);
                    il.Emit(OpCodes.Brfalse, loopNext);
                    il.Emit(OpCodes.Ldloc, vVar);
                    il.Emit(OpCodes.Callvirt, mIsAllowed);
                    il.Emit(OpCodes.Brfalse, loopNext);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldloc, vVar);
                    emitReturnCastOrDefault(il, vDef, tp);

                    il.Append(loopNext);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vVars);
                    il.Emit(OpCodes.Callvirt, icollCount);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);

                    il.Append(retRoot);
                    il.Emit(OpCodes.Ret);

                    changed.Add(mUdm);
                    count++;
                }
            }

            // 2c. TryGetFirstValidMap<T>(T platformMap, bool allowUniversalDefault, out int platformId, out int variantIndex)
            MethodDefinition mValid = hjmTd.Methods.FirstOrDefault(
                m => m.Name == "TryGetFirstValidMap" && m.HasGenericParameters && m.Parameters.Count == 4 && m.HasBody);
            if (mValid != null && mUdm != null && platTd != null)
            {
                MethodDefinition mSelfValid = platTd.Methods.FirstOrDefault(x => x.Name == "get_selfOrVariantIsValid");
                MethodDefinition mFirstValid = platTd.Methods.FirstOrDefault(x => x.Name == "GetFirstValidPlatformMap");
                MethodDefinition mSelfAllowed = platTd.Methods.FirstOrDefault(x => x.Name == "get_selfOrVariantIsAllowed");
                MethodDefinition mIsAllowed = platTd.Methods.FirstOrDefault(x => x.Name == "get_isAllowed");
                MethodDefinition mVarsBase = platTd.Methods.FirstOrDefault(x => x.Name == "get_variants_base");
                MethodReference icollCount = null, ilistItem = null;
                foreach (Instruction ins in mValid.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == "get_Count") icollCount = mr;
                    if (mr != null && mr.Name == "get_Item") ilistItem = mr;
                }
                if (mSelfValid != null && mFirstValid != null && mSelfAllowed != null &&
                    mIsAllowed != null && mVarsBase != null && icollCount != null && ilistItem != null)
                {
                    GenericParameter tp = mValid.GenericParameters[0];
                    var udmInst = new GenericInstanceMethod(mUdm);
                    udmInst.GenericArguments.Add(tp);

                    mValid.Body = new MethodBody(mValid) { InitLocals = true };
                    var vPlat = new VariableDefinition(platTd);
                    var vVars = new VariableDefinition(mVarsBase.ReturnType);
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    var vVar = new VariableDefinition(platTd);
                    var vDef = new VariableDefinition(tp);
                    mValid.Body.Variables.Add(vPlat);
                    mValid.Body.Variables.Add(vVars);
                    mValid.Body.Variables.Add(vI);
                    mValid.Body.Variables.Add(vVar);
                    mValid.Body.Variables.Add(vDef);

                    ILProcessor il = mValid.Body.GetILProcessor();
                    Instruction allowUniv = il.Create(OpCodes.Ldloc, vPlat);
                    Instruction fallbackUniv = il.Create(OpCodes.Ldarg_0);
                    Instruction retDefNeg = il.Create(OpCodes.Ldarg, mValid.Parameters[3]);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vVars);
                    Instruction loopNext = il.Create(OpCodes.Ldloc, vI);

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Isinst, platTd);
                    il.Emit(OpCodes.Stloc, vPlat);

                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Brtrue, allowUniv);

                    // !allowUniversalDefault
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Brfalse, retDefNeg);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Callvirt, mSelfValid);
                    il.Emit(OpCodes.Brfalse, retDefNeg);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Ldarg, mValid.Parameters[3]);
                    il.Emit(OpCodes.Callvirt, mFirstValid);
                    emitReturnCastOrDefault(il, vDef, tp);

                    il.Append(retDefNeg);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldloca, vDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);

                    // allowUniversalDefault
                    il.Append(allowUniv);
                    il.Emit(OpCodes.Brfalse, fallbackUniv);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Callvirt, mSelfAllowed);
                    il.Emit(OpCodes.Brfalse, fallbackUniv);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Callvirt, mIsAllowed);
                    Instruction notSelf = il.Create(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Brfalse, notSelf);
                    il.Emit(OpCodes.Ldarg, mValid.Parameters[3]);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ret);

                    il.Append(notSelf);
                    il.Emit(OpCodes.Callvirt, mVarsBase);
                    il.Emit(OpCodes.Stloc, vVars);
                    il.Emit(OpCodes.Ldloc, vVars);
                    il.Emit(OpCodes.Brfalse, fallbackUniv);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Callvirt, ilistItem);
                    il.Emit(OpCodes.Stloc, vVar);
                    il.Emit(OpCodes.Ldloc, vVar);
                    il.Emit(OpCodes.Brfalse, loopNext);
                    il.Emit(OpCodes.Ldloc, vVar);
                    il.Emit(OpCodes.Callvirt, mIsAllowed);
                    il.Emit(OpCodes.Brfalse, loopNext);
                    il.Emit(OpCodes.Ldarg, mValid.Parameters[3]);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldloc, vVar);
                    emitReturnCastOrDefault(il, vDef, tp);

                    il.Append(loopNext);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vVars);
                    il.Emit(OpCodes.Callvirt, icollCount);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Append(fallbackUniv);
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldarg, mValid.Parameters[3]);
                    il.Emit(OpCodes.Call, udmInst);
                    il.Emit(OpCodes.Ret);

                    changed.Add(mValid);
                    count++;
                }
            }

            // 2d. TryGetFirstMatchingMap<T>(T platformMap, BridgedControllerHWInfo hwInfo, bool allowDefault, bool allowUniversalDefault, out int platformId, out int variantIndex)
            MethodDefinition mMatch = hjmTd.Methods.FirstOrDefault(
                m => m.Name == "TryGetFirstMatchingMap" && m.HasGenericParameters && m.Parameters.Count == 6 && m.HasBody);
            if (mMatch != null && mUdm != null && platTd != null)
            {
                MethodDefinition mMatches = platTd.Methods.FirstOrDefault(x => x.Name == "Matches" && x.Parameters.Count == 4);
                if (mMatches != null)
                {
                    GenericParameter tp = mMatch.GenericParameters[0];
                    var udmInst = new GenericInstanceMethod(mUdm);
                    udmInst.GenericArguments.Add(tp);

                    mMatch.Body = new MethodBody(mMatch) { InitLocals = true };
                    var vPlat = new VariableDefinition(platTd);
                    var vMatched = new VariableDefinition(platTd);
                    var vDef = new VariableDefinition(tp);
                    mMatch.Body.Variables.Add(vPlat);
                    mMatch.Body.Variables.Add(vMatched);
                    mMatch.Body.Variables.Add(vDef);

                    ILProcessor il = mMatch.Body.GetILProcessor();
                    Instruction noMatch = il.Create(OpCodes.Ldarg, mMatch.Parameters[3]);
                    Instruction retDefNeg = il.Create(OpCodes.Ldarg, mMatch.Parameters[5]);

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Box, tp);
                    il.Emit(OpCodes.Isinst, platTd);
                    il.Emit(OpCodes.Stloc, vPlat);
                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Brfalse, noMatch);

                    il.Emit(OpCodes.Ldloc, vPlat);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldarg, mMatch.Parameters[5]);
                    il.Emit(OpCodes.Ldloca, vMatched);
                    il.Emit(OpCodes.Callvirt, mMatches);
                    il.Emit(OpCodes.Brfalse, noMatch);

                    il.Emit(OpCodes.Ldloc, vMatched);
                    emitReturnCastOrDefault(il, vDef, tp);

                    il.Append(noMatch);
                    il.Emit(OpCodes.Brfalse, retDefNeg);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg, mMatch.Parameters[4]);
                    il.Emit(OpCodes.Ldarg, mMatch.Parameters[5]);
                    il.Emit(OpCodes.Call, udmInst);
                    il.Emit(OpCodes.Ret);

                    il.Append(retDefNeg);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldloca, vDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);

                    changed.Add(mMatch);
                    count++;
                }
            }

            // 3. Platform_Fallback_Base::IsElementIdentifierMapped(int)
            if (fbBaseTd != null)
            {
                MethodDefinition mMapped = fbBaseTd.Methods.FirstOrDefault(
                    x => x.Name == "IsElementIdentifierMapped" && x.Parameters.Count == 1 && x.HasBody);
                MethodDefinition mIterAxes = fbBaseTd.Methods.FirstOrDefault(x => x.Name == "IterateAxes" && x.Parameters.Count == 0);
                MethodDefinition mIterBtns = fbBaseTd.Methods.FirstOrDefault(x => x.Name == "IterateButtons" && x.Parameters.Count == 0);
                TypeDefinition elemTd = fbBaseTd.NestedTypes.FirstOrDefault(t => t.Name == "Element");
                FieldDefinition fElemId = elemTd != null ? elemTd.Fields.FirstOrDefault(f => f.Name == "elementIdentifier") : null;

                if (mMapped != null && mIterAxes != null && mIterBtns != null && fElemId != null)
                {
                    MethodReference axGetEnum = null, axCur = null, btnGetEnum = null, btnCur = null, moveNext = null, dispose = null;
                    foreach (Instruction ins in mMapped.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (mr == null) continue;
                        if (mr.Name == "GetEnumerator" && mr.DeclaringType.FullName.Contains("Axis")) axGetEnum = mr;
                        else if (mr.Name == "get_Current" && mr.DeclaringType.FullName.Contains("Axis")) axCur = mr;
                        else if (mr.Name == "GetEnumerator" && mr.DeclaringType.FullName.Contains("Button")) btnGetEnum = mr;
                        else if (mr.Name == "get_Current" && mr.DeclaringType.FullName.Contains("Button")) btnCur = mr;
                        else if (mr.Name == "MoveNext") moveNext = mr;
                        else if (mr.Name == "Dispose") dispose = mr;
                    }
                    if (axGetEnum != null && axCur != null && btnGetEnum != null && btnCur != null && moveNext != null && dispose != null)
                    {
                        mMapped.Body = new MethodBody(mMapped) { InitLocals = true };
                        var vAxEnum = new VariableDefinition(axGetEnum.ReturnType);
                        var vBtnEnum = new VariableDefinition(btnGetEnum.ReturnType);
                        var vElem = new VariableDefinition(elemTd);
                        mMapped.Body.Variables.Add(vAxEnum);
                        mMapped.Body.Variables.Add(vBtnEnum);
                        mMapped.Body.Variables.Add(vElem);
                        ILProcessor il = mMapped.Body.GetILProcessor();

                        Action<MethodDefinition, MethodReference, MethodReference, VariableDefinition, Instruction> emitLoop =
                            (iterM, getEnumM, getCurM, vEn, nextLabel) =>
                            {
                                Instruction loopCond = il.Create(OpCodes.Ldloc, vEn);
                                Instruction doneEnum = il.Create(OpCodes.Ldloc, vEn);
                                il.Emit(OpCodes.Ldarg_0);
                                il.Emit(OpCodes.Call, iterM);
                                il.Emit(OpCodes.Callvirt, getEnumM);
                                il.Emit(OpCodes.Stloc, vEn);
                                il.Emit(OpCodes.Ldloc, vEn);
                                il.Emit(OpCodes.Brfalse, nextLabel);

                                il.Append(loopCond);
                                il.Emit(OpCodes.Callvirt, moveNext);
                                il.Emit(OpCodes.Brfalse, doneEnum);
                                il.Emit(OpCodes.Ldloc, vEn);
                                il.Emit(OpCodes.Callvirt, getCurM);
                                il.Emit(OpCodes.Stloc, vElem);
                                il.Emit(OpCodes.Ldloc, vElem);
                                il.Emit(OpCodes.Brfalse, loopCond);
                                il.Emit(OpCodes.Ldloc, vElem);
                                il.Emit(OpCodes.Ldfld, fElemId);
                                il.Emit(OpCodes.Ldarg_1);
                                il.Emit(OpCodes.Bne_Un, loopCond);
                                il.Emit(OpCodes.Ldloc, vEn);
                                il.Emit(OpCodes.Callvirt, dispose);
                                il.Emit(OpCodes.Ldc_I4_1);
                                il.Emit(OpCodes.Ret);

                                il.Append(doneEnum);
                                il.Emit(OpCodes.Callvirt, dispose);
                            };

                        Instruction doBtns = il.Create(OpCodes.Nop);
                        Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);
                        emitLoop(mIterAxes, axGetEnum, axCur, vAxEnum, doBtns);
                        il.Append(doBtns);
                        emitLoop(mIterBtns, btnGetEnum, btnCur, vBtnEnum, retFalse);
                        il.Append(retFalse);
                        il.Emit(OpCodes.Ret);

                        changed.Add(mMapped);
                        count++;
                    }
                }
            }
        }

        // 4. Rewired.Controller::GetExtension<T>(), GetTemplate<T>() and ControllerTemplate::GetElement<T>(int)
        if (ctrlTd != null)
        {
            FieldDefinition fId = ctrlTd.Fields.FirstOrDefault(f => f.Name == "SBmxkshsppDFZPZvftqYxbMuemu");
            FieldDefinition fExt = ctrlTd.Fields.FirstOrDefault(f => f.Name == "sZKOvZaohDAzdPVObwABOvwFgQN");
            FieldDefinition fTmpls = ctrlTd.Fields.FirstOrDefault(f => f.Name == "LtIuQBqpAvXVONgNUhAiNnjilPJ");

            MethodDefinition mGetExt = ctrlTd.Methods.FirstOrDefault(
                m => m.Name == "GetExtension" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (mGetExt != null && fId != null && fExt != null)
            {
                FieldReference fReId = null;
                MethodReference mChkInit = null;
                foreach (Instruction ins in mGetExt.Body.Instructions)
                {
                    var fr = ins.Operand as FieldReference;
                    var mr = ins.Operand as MethodReference;
                    if (fr != null && fr.Name == "_id") fReId = fr;
                    if (mr != null && mr.Name == "CheckInitialized") mChkInit = mr;
                }
                if (fReId != null && mChkInit != null)
                {
                    GenericParameter tp = mGetExt.GenericParameters[0];
                    mGetExt.Body = new MethodBody(mGetExt) { InitLocals = true };
                    var vDef = new VariableDefinition(tp);
                    mGetExt.Body.Variables.Add(vDef);
                    ILProcessor il = mGetExt.Body.GetILProcessor();
                    Instruction ok = il.Create(OpCodes.Ldarg_0);
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction popRetDef = il.Create(OpCodes.Pop);

                    il.Emit(OpCodes.Ldsfld, fReId);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fId);
                    il.Emit(OpCodes.Beq, ok);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fId);
                    il.Emit(OpCodes.Call, mChkInit);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Br, retDef);

                    il.Append(ok);
                    il.Emit(OpCodes.Ldfld, fExt);
                    il.Emit(OpCodes.Isinst, tp);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse, popRetDef);
                    il.Emit(OpCodes.Unbox_Any, tp);
                    il.Emit(OpCodes.Ret);

                    il.Append(popRetDef);
                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);

                    changed.Add(mGetExt);
                    count++;
                }
            }

            MethodDefinition mGetTmpl = ctrlTd.Methods.FirstOrDefault(
                m => m.Name == "GetTemplate" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (mGetTmpl != null && fId != null && fTmpls != null)
            {
                FieldReference fReId = null;
                MethodReference mChkInit = null;
                foreach (Instruction ins in mGetTmpl.Body.Instructions)
                {
                    var fr = ins.Operand as FieldReference;
                    var mr = ins.Operand as MethodReference;
                    if (fr != null && fr.Name == "_id") fReId = fr;
                    if (mr != null && mr.Name == "CheckInitialized") mChkInit = mr;
                }
                if (fReId != null && mChkInit != null)
                {
                    GenericParameter tp = mGetTmpl.GenericParameters[0];
                    mGetTmpl.Body = new MethodBody(mGetTmpl) { InitLocals = true };
                    var vArr = new VariableDefinition(fTmpls.FieldType);
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    var vDef = new VariableDefinition(tp);
                    mGetTmpl.Body.Variables.Add(vArr);
                    mGetTmpl.Body.Variables.Add(vI);
                    mGetTmpl.Body.Variables.Add(vDef);
                    ILProcessor il = mGetTmpl.Body.GetILProcessor();
                    Instruction ok = il.Create(OpCodes.Ldarg_0);
                    Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vArr);
                    Instruction loopNext = il.Create(OpCodes.Pop);

                    il.Emit(OpCodes.Ldsfld, fReId);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fId);
                    il.Emit(OpCodes.Beq, ok);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fId);
                    il.Emit(OpCodes.Call, mChkInit);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Br, retDef);

                    il.Append(ok);
                    il.Emit(OpCodes.Ldfld, fTmpls);
                    il.Emit(OpCodes.Stloc, vArr);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Br, loopCond);

                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldelem_Ref);
                    il.Emit(OpCodes.Isinst, tp);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse, loopNext);
                    il.Emit(OpCodes.Unbox_Any, tp);
                    il.Emit(OpCodes.Ret);

                    il.Append(loopNext);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vArr);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Blt, loopBody);

                    il.Append(retDef);
                    il.Emit(OpCodes.Initobj, tp);
                    il.Emit(OpCodes.Ldloc, vDef);
                    il.Emit(OpCodes.Ret);

                    changed.Add(mGetTmpl);
                    count++;
                }
            }
        }

        TypeDefinition ctTd = module.GetType("Rewired.ControllerTemplate");
        if (ctTd != null)
        {
            MethodDefinition mGetElGen = ctTd.Methods.FirstOrDefault(
                m => m.Name == "GetElement" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody);
            MethodDefinition mGetElNonGen = ctTd.Methods.FirstOrDefault(
                m => m.Name == "GetElement" && !m.HasGenericParameters && m.Parameters.Count == 1 &&
                     m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
            if (mGetElGen != null && mGetElNonGen != null)
            {
                GenericParameter tp = mGetElGen.GenericParameters[0];
                mGetElGen.Body = new MethodBody(mGetElGen) { InitLocals = true };
                var vDef = new VariableDefinition(tp);
                mGetElGen.Body.Variables.Add(vDef);
                ILProcessor il = mGetElGen.Body.GetILProcessor();
                Instruction notMatch = il.Create(OpCodes.Pop);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mGetElNonGen);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse, notMatch);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Ret);

                il.Append(notMatch);
                il.Emit(OpCodes.Ldloca, vDef);
                il.Emit(OpCodes.Initobj, tp);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Emit(OpCodes.Ret);

                changed.Add(mGetElGen);
                count++;
            }
        }

        log.Add(Tag + " repaired Joystick/HardwareJoystickMap/Controller generic gaps (" + count + " methods)");
        return count;
    }

    // Rewired's obfuscator renamed CustomCalculation_*::Process() overrides via MethodImpl
    // (.override Rewired.Utils.Classes.SerializedMethod::Process), which IL2CPP stripped.
    // Re-attach the explicit Override so virtual dispatch on SerializedMethod::Process() resolves cleanly.
    static int FixSerializedMethodOverrides(ModuleDefinition module, ISet<MethodDefinition> changed,
                                            List<string> log, List<string> errors)
    {
        TypeDefinition sm = module.GetType("Rewired.Utils.Classes.SerializedMethod");
        MethodDefinition proc = sm == null ? null : sm.Methods.FirstOrDefault(
            m => m.Name == "Process" && m.Parameters.Count == 0 && m.IsVirtual);
        if (proc == null)
        {
            errors.Add(Tag + ": no SerializedMethod::Process()");
            return 0;
        }
        int count = 0;
        foreach (TypeDefinition t in module.Types)
        {
            if (!t.FullName.StartsWith("Rewired.Data.Mapping.CustomCalculation_", StringComparison.Ordinal))
                continue;
            MethodDefinition ov = t.Methods.FirstOrDefault(
                m => m.Name == "FGmlJUhppNOoAsicdMOGvcmcvyK" && m.Parameters.Count == 0 && m.IsVirtual);
            if (ov == null) continue;
            if (!ov.Overrides.Any(r => r.FullName == proc.FullName))
                ov.Overrides.Add(proc);
            changed.Add(ov);
            count++;
        }
        log.Add(Tag + " restored SerializedMethod::Process() override on " + count + " CustomCalculation subclass(es)");
        return count;
    }

    // Repair Rewired's Unity fallback joystick axis poller
    // ZpmijvYLlfoeyrwRFxAigEqvAXD/SLKbGxbefIoyxmTrdMqskCIkfAEg::zxqRxkJsyHvgUlYXlmVgsyIPGmZ()
    // which had an unrecovered __Rewind::Opaque<Int32> and mis-typed Platform_DirectInput_Base cast
    // that threw NotSupportedException on the first non-zero joystick axis movement.
    static int FixUnityJoystickAxisPoller(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        TypeDefinition outer = module.GetType("ZpmijvYLlfoeyrwRFxAigEqvAXD");
        TypeDefinition jsTd = outer == null ? null : outer.NestedTypes.FirstOrDefault(t => t.Name == "SLKbGxbefIoyxmTrdMqskCIkfAEg");
        TypeDefinition hjm = module.GetType("Rewired.Data.Mapping.HardwareJoystickMap");
        TypeDefinition fbBase = hjm == null ? null : hjm.NestedTypes.FirstOrDefault(t => t.Name == "Platform_Fallback_Base");
        TypeDefinition fbElem = fbBase == null ? null : fbBase.NestedTypes.FirstOrDefault(t => t.Name == "Element");
        TypeDefinition fbAxis = fbBase == null ? null : fbBase.NestedTypes.FirstOrDefault(t => t.Name == "Axis");
        TypeDefinition imMapTd = module.GetType("Rewired.HardwareJoystickMap_InputManager");
        if (jsTd == null || fbBase == null || fbElem == null || fbAxis == null || imMapTd == null)
        {
            errors.Add(Tag + ": missing types for UnityJoystick axis poller repair");
            return 0;
        }

        MethodDefinition m = jsTd.Methods.FirstOrDefault(
            x => x.Name == "zxqRxkJsyHvgUlYXlmVgsyIPGmZ" && x.Parameters.Count == 0 && x.HasBody);
        MethodDefinition getAxes = fbBase.Methods.FirstOrDefault(x => x.Name == "get_Axes_orig" && x.Parameters.Count == 0);
        MethodDefinition readAxisObj = jsTd.Methods.FirstOrDefault(
            x => x.Name == "xoaCMtlomZHQljcaODELNvyPMyxM" && x.Parameters.Count == 1 &&
                 x.Parameters[0].ParameterType.FullName == fbAxis.FullName);
        MethodDefinition readAxisRaw = jsTd.Methods.FirstOrDefault(
            x => x.Name == "xoaCMtlomZHQljcaODELNvyPMyxM" && x.Parameters.Count == 1 &&
                 x.Parameters[0].ParameterType.Name == "UnityAxis");

        FieldDefinition fImMap = jsTd.Fields.FirstOrDefault(f => f.Name == "iNsxDqPHPTqhYqUYyDyQzTlxlTE");
        FieldDefinition fMap = imMapTd.Fields.FirstOrDefault(f => f.Name == "map");
        FieldDefinition fAxisCnt = jsTd.Fields.FirstOrDefault(f => f.Name == "yHQIcUwPwDJrWehFwcGOARwxPjqk");
        FieldDefinition fAxisVals = jsTd.Fields.FirstOrDefault(f => f.Name == "cPjEJkrEhDhuJdcyzrFQgPXblWVD");
        FieldDefinition fAxisMoved = jsTd.Fields.FirstOrDefault(f => f.Name == "oNiAMoADeipaqQvzmEZypNDwuKab");
        FieldDefinition fAnyMoved = jsTd.Fields.FirstOrDefault(f => f.Name == "qgsitxtkbBVwoGBdsBDloWoQJaF");
        FieldDefinition fSrcType = fbElem.Fields.FirstOrDefault(f => f.Name == "sourceType");
        FieldDefinition fSrcAxis = fbElem.Fields.FirstOrDefault(f => f.Name == "sourceAxis");

        if (m == null || getAxes == null || readAxisObj == null || readAxisRaw == null ||
            fImMap == null || fMap == null || fAxisCnt == null || fAxisVals == null ||
            fAxisMoved == null || fAnyMoved == null || fSrcType == null || fSrcAxis == null)
        {
            errors.Add(Tag + ": missing members for UnityJoystick axis poller repair");
            return 0;
        }

        m.Body = new MethodBody(m) { InitLocals = true };
        var vMap = new VariableDefinition(fbBase);
        var vAxes = new VariableDefinition(new ArrayType(fbAxis));
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vAx = new VariableDefinition(fbAxis);
        var vVal = new VariableDefinition(module.TypeSystem.Single);
        m.Body.Variables.Add(vMap);
        m.Body.Variables.Add(vAxes);
        m.Body.Variables.Add(vI);
        m.Body.Variables.Add(vAx);
        m.Body.Variables.Add(vVal);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction retIns = il.Create(OpCodes.Ret);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
        Instruction loopBody = il.Create(OpCodes.Ldloc, vAxes);
        Instruction loopNext = il.Create(OpCodes.Ldloc, vI);
        Instruction checkAnyMoved = il.Create(OpCodes.Ldarg_0);
        Instruction markMovedRaw = il.Create(OpCodes.Ldarg_0);

        // if (this.iNsxDqPHPTqhYqUYyDyQzTlxlTE == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fImMap);
        il.Emit(OpCodes.Brfalse, retIns);

        // var map = this.iNsxDqPHPTqhYqUYyDyQzTlxlTE.map as Platform_Fallback_Base;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fImMap);
        il.Emit(OpCodes.Ldfld, fMap);
        il.Emit(OpCodes.Isinst, fbBase);
        il.Emit(OpCodes.Stloc, vMap);
        il.Emit(OpCodes.Ldloc, vMap);
        il.Emit(OpCodes.Brfalse, retIns);

        // var axes = map.get_Axes_orig(); if (axes == null) return;
        il.Emit(OpCodes.Ldloc, vMap);
        il.Emit(OpCodes.Callvirt, getAxes);
        il.Emit(OpCodes.Stloc, vAxes);
        il.Emit(OpCodes.Ldloc, vAxes);
        il.Emit(OpCodes.Brfalse, retIns);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loopCond);

        il.Append(loopBody);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, vAx);
        il.Emit(OpCodes.Ldloc, vAx);
        il.Emit(OpCodes.Brfalse, loopNext);

        // if (i >= this.axisCount) break;
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAxisCnt);
        il.Emit(OpCodes.Bge, retIns);

        // float val = this.xoaCMtlomZHQljcaODELNvyPMyxM(ax);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vAx);
        il.Emit(OpCodes.Call, readAxisObj);
        il.Emit(OpCodes.Stloc, vVal);

        // if (this.axisVals[i] == val) continue;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAxisVals);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_R4);
        il.Emit(OpCodes.Ldloc, vVal);
        il.Emit(OpCodes.Beq, loopNext);

        // this.axisVals[i] = val;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAxisVals);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vVal);
        il.Emit(OpCodes.Stelem_R4);

        // if (!this.axisMoved[i]) { ... }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAxisMoved);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_U1);
        il.Emit(OpCodes.Brtrue, checkAnyMoved);

        // if ((int)ax.sourceType == 1) axisMoved[i] = (ReadRaw(ax.sourceAxis) != 0f); else axisMoved[i] = true;
        il.Emit(OpCodes.Ldloc, vAx);
        il.Emit(OpCodes.Ldfld, fSrcType);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Beq, markMovedRaw);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAxisMoved);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stelem_I1);
        il.Emit(OpCodes.Br, checkAnyMoved);

        il.Append(markMovedRaw);
        il.Emit(OpCodes.Ldfld, fAxisMoved);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vAx);
        il.Emit(OpCodes.Ldfld, fSrcAxis);
        il.Emit(OpCodes.Call, readAxisRaw);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Stelem_I1);

        // if (!this.anyMoved && this.axisVals[i] != 0f) this.anyMoved = true;
        il.Append(checkAnyMoved);
        il.Emit(OpCodes.Ldfld, fAnyMoved);
        il.Emit(OpCodes.Brtrue, loopNext);
        il.Emit(OpCodes.Ldloc, vVal);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Beq, loopNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, fAnyMoved);

        il.Append(loopNext);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldloc, vAxes);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, loopBody);

        il.Append(retIns);

        changed.Add(m);
        log.Add(Tag + " repaired UnityJoystick axis poller SLKbGxbefIoyxmTrdMqskCIkfAEg::zxqRxkJsyHvgUlYXlmVgsyIPGmZ()");
        return 1;
    }

    // Repair Rewired.Joystick::get_deviceInstanceGuid():
    //   if (ReInput._id != this.SBmxkshsppDFZPZvftqYxbMuemu) { ReInput.CheckInitialized(...); return Guid.Empty; }
    //   return this.SCcpHGmKkKHrhjNArxMwLrKriajd != null ? this.SCcpHGmKkKHrhjNArxMwLrKriajd.persistentGuid : Guid.Empty;
    static int FixJoystickDeviceInstanceGuid(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        TypeDefinition joyTd = module.GetType("Rewired.Joystick");
        TypeDefinition ctrlTd = module.GetType("Rewired.Controller");
        if (joyTd == null || ctrlTd == null) return 0;
        MethodDefinition m = joyTd.Methods.FirstOrDefault(
            x => x.Name == "get_deviceInstanceGuid" && x.Parameters.Count == 0 && x.HasBody);
        FieldDefinition fId = ctrlTd.Fields.FirstOrDefault(f => f.Name == "SBmxkshsppDFZPZvftqYxbMuemu");
        FieldDefinition fSrc = joyTd.Fields.FirstOrDefault(f => f.Name == "SCcpHGmKkKHrhjNArxMwLrKriajd");
        if (m == null || fId == null || fSrc == null) return 0;

        FieldReference fReId = null, fGuidEmpty = null;
        MethodReference mChkInit = null, mGetGuid = null;
        foreach (Instruction ins in m.Body.Instructions)
        {
            var fr = ins.Operand as FieldReference;
            var mr = ins.Operand as MethodReference;
            if (fr != null && fr.Name == "_id") fReId = fr;
            else if (fr != null && fr.Name == "Empty" && fr.DeclaringType.FullName == "System.Guid") fGuidEmpty = fr;
            if (mr != null && mr.Name == "CheckInitialized") mChkInit = mr;
            else if (mr != null && mr.Name == "get_persistentGuid") mGetGuid = mr;
        }
        if (fReId == null || fGuidEmpty == null || mChkInit == null || mGetGuid == null)
        {
            errors.Add(Tag + ": Joystick::get_deviceInstanceGuid missing expected refs");
            return 0;
        }

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        Instruction ok = il.Create(OpCodes.Ldarg_0);
        Instruction retEmpty = il.Create(OpCodes.Ldsfld, fGuidEmpty);

        il.Emit(OpCodes.Ldsfld, fReId);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fId);
        il.Emit(OpCodes.Beq, ok);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fId);
        il.Emit(OpCodes.Call, mChkInit);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Br, retEmpty);

        il.Append(ok);
        il.Emit(OpCodes.Ldfld, fSrc);
        il.Emit(OpCodes.Dup);
        Instruction notNull = il.Create(OpCodes.Callvirt, mGetGuid);
        il.Emit(OpCodes.Brtrue, notNull);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Br, retEmpty);

        il.Append(notNull);
        il.Emit(OpCodes.Ret);

        il.Append(retEmpty);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired Rewired.Joystick::get_deviceInstanceGuid()");
        return 1;
    }

    // Repair Rewired.Controller/CompoundElement::{ffDeAbKJpVsIgLYjXxEUfwosxXOK<T>(int), xAZkgOELHNlJeHgdEyErZxcneWF<T>(int, out int)}
    // (generic `slot.element as T` cast hit every Update() on Axis2D / Hat compound elements).
    static int FixCompoundElementGenericGetters(ModuleDefinition module, ISet<MethodDefinition> changed,
                                                List<string> log, List<string> errors)
    {
        TypeDefinition ctrlTd = module.GetType("Rewired.Controller");
        TypeDefinition ceTd = ctrlTd == null ? null : ctrlTd.NestedTypes.FirstOrDefault(t => t.Name == "CompoundElement");
        TypeDefinition slotTd = ceTd == null ? null : ceTd.NestedTypes.FirstOrDefault(t => t.Name == "InnEdrVNqOIjniSXDVLxLPphZck");
        if (ceTd == null || slotTd == null) return 0;

        FieldDefinition fSlots = ceTd.Fields.FirstOrDefault(f => f.Name == "yJYXnEfdkJNRmdgBKhiaglsvHpUg");
        FieldDefinition fRange = slotTd.Fields.FirstOrDefault(f => f.Name == "juGKsGmYeZHIktxrIxnDupwKTXQ");
        FieldDefinition fElem = slotTd.Fields.FirstOrDefault(f => f.Name == "GGGVwMYDkxCdXGBbfYmviLbbnxc");
        if (fSlots == null || fRange == null || fElem == null) return 0;

        int count = 0;
        foreach (MethodDefinition m in ceTd.Methods.Where(
            x => x.HasBody && x.HasGenericParameters &&
                 (x.Name == "ffDeAbKJpVsIgLYjXxEUfwosxXOK" || x.Name == "xAZkgOELHNlJeHgdEyErZxcneWF")))
        {
            bool hasOutRange = (m.Parameters.Count == 2);
            GenericParameter tp = m.GenericParameters[0];
            m.Body = new MethodBody(m) { InitLocals = true };
            var vSlots = new VariableDefinition(fSlots.FieldType);
            var vSlot = new VariableDefinition(slotTd);
            var vDef = new VariableDefinition(tp);
            m.Body.Variables.Add(vSlots);
            m.Body.Variables.Add(vSlot);
            m.Body.Variables.Add(vDef);

            ILProcessor il = m.Body.GetILProcessor();
            Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
            Instruction popRetDef = il.Create(OpCodes.Pop);

            if (hasOutRange)
            {
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_M1);
                il.Emit(OpCodes.Stind_I4);
            }
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, retDef);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fSlots);
            il.Emit(OpCodes.Stloc, vSlots);
            il.Emit(OpCodes.Ldloc, vSlots);
            il.Emit(OpCodes.Brfalse, retDef);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, vSlots);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Bge, retDef);
            il.Emit(OpCodes.Ldloc, vSlots);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, vSlot);
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Brfalse, retDef);

            if (hasOutRange)
            {
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, vSlot);
                il.Emit(OpCodes.Ldfld, fRange);
                il.Emit(OpCodes.Stind_I4);
            }
            il.Emit(OpCodes.Ldloc, vSlot);
            il.Emit(OpCodes.Ldfld, fElem);
            il.Emit(OpCodes.Isinst, tp);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse, popRetDef);
            il.Emit(OpCodes.Unbox_Any, tp);
            il.Emit(OpCodes.Ret);

            il.Append(popRetDef);
            il.Append(retDef);
            il.Emit(OpCodes.Initobj, tp);
            il.Emit(OpCodes.Ldloc, vDef);
            il.Emit(OpCodes.Ret);

            changed.Add(m);
            count++;
        }

        log.Add(Tag + " repaired Controller/CompoundElement generic getters (" + count + " methods)");
        return count;
    }

    // Repair Rewired.ControllerTemplate::.ctor(iHjuSiZpHAsmKbJhaDVJbfWZWjt) and
    // Rewired.Data.Mapping.HardwareJoystickTemplateMap/SpecialElementEntry::KlhgnhXplPACQcyFQECCfzOgSGLu<T>().
    // Without this, constructing DualAnalogGamepadTemplate throws NotSupportedException on unrecovered
    // __Rewind::Opaque<Int64> calls (silently caught by Joystick::.ctor), leaving joystick.Templates == null
    // so Xbox 360 / Vita gamepads fall back to the 15-button UnknownController map (0 analog stick axes!).
    static int FixControllerTemplateCtor(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        TypeDefinition ctTd = module.GetType("Rewired.ControllerTemplate");
        TypeDefinition hjtmTd = module.GetType("Rewired.Data.Mapping.HardwareJoystickTemplateMap");
        TypeDefinition seeTd = hjtmTd == null ? null : hjtmTd.NestedTypes.FirstOrDefault(t => t.Name == "SpecialElementEntry");
        TypeDefinition iSpecTd = module.GetType("Rewired.Data.Mapping.IControllerTemplateMapSpecialElement_Internal");
        TypeDefinition iMapTd = module.GetType("Rewired.Data.Mapping.IHardwareControllerTemplateMap_Internal");
        TypeDefinition iElemTd = module.GetType("Rewired.IControllerTemplateElement");
        TypeDefinition iElemIdTd = module.GetType("Rewired.Interfaces.IControllerTemplateElementIdentifier");
        TypeDefinition iElemIdEdTd = module.GetType("Rewired.Interfaces.IControllerTemplateElementIdentifier_Editor");
        TypeDefinition iElemCommonTd = module.GetType("Rewired.Interfaces.IControllerElementIdentifierCommon_Internal");
        TypeDefinition iAxisSrcTd = module.GetType("Rewired.IControllerTemplateAxisSource");
        TypeDefinition iBtnSrcTd = module.GetType("Rewired.IControllerTemplateButtonSource");
        TypeDefinition elemTypeEnum = module.GetType("Rewired.ControllerTemplateElementType");

        if (ctTd == null || seeTd == null || iSpecTd == null || iMapTd == null || iElemTd == null ||
            iElemIdTd == null || iElemIdEdTd == null || iElemCommonTd == null || iAxisSrcTd == null ||
            iBtnSrcTd == null || elemTypeEnum == null)
        {
            errors.Add(Tag + ": missing core types for ControllerTemplate repair");
            return 0;
        }

        MethodDefinition ctCtor = ctTd.Methods.FirstOrDefault(
            m => m.IsConstructor && !m.IsStatic && m.HasBody && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.Name == "iHjuSiZpHAsmKbJhaDVJbfWZWjt");
        MethodDefinition seeGetMap = seeTd.Methods.FirstOrDefault(
            m => m.Name == "KlhgnhXplPACQcyFQECCfzOgSGLu" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
        MethodDefinition iGetMap = iSpecTd.Methods.FirstOrDefault(
            m => m.Name == "GetMapping" && m.HasGenericParameters && m.Parameters.Count == 0);
        FieldDefinition fSeeData = seeTd.Fields.FirstOrDefault(f => f.Name == "data");

        TypeDefinition mapThumb = module.GetType("Rewired.Data.Mapping.ControllerTemplateThumbStickMapping");
        TypeDefinition mapDPad = module.GetType("Rewired.Data.Mapping.ControllerTemplateDPadMapping");
        TypeDefinition mapStick = module.GetType("Rewired.Data.Mapping.ControllerTemplateStickMapping");
        TypeDefinition mapThrottle = module.GetType("Rewired.Data.Mapping.ControllerTemplateThrottleMapping");
        TypeDefinition mapHat = module.GetType("Rewired.Data.Mapping.ControllerTemplateHatMapping");
        TypeDefinition mapYoke = module.GetType("Rewired.Data.Mapping.ControllerTemplateYokeMapping");
        TypeDefinition mapStick6D = module.GetType("Rewired.Data.Mapping.ControllerTemplateStick6DMapping");

        if (ctCtor == null || seeGetMap == null || iGetMap == null || fSeeData == null ||
            mapThumb == null || mapDPad == null || mapStick == null || mapThrottle == null ||
            mapHat == null || mapYoke == null || mapStick6D == null)
        {
            errors.Add(Tag + ": missing SpecialElement mapping types or ctors for ControllerTemplate repair");
            return 0;
        }

        int count = 0;

        // --- Part 1: Inject strict flat JSON integer parser helper into SpecialElementEntry & rebuild GetMapping<T>() ---
        // Avoids broken reflection-based TinyJson.JsonParser::TryFromJson<T> (has __Rewind gaps + FieldInfo.SetValue).
        var strType = module.TypeSystem.String;
        var intType = module.TypeSystem.Int32;
        var longType = module.TypeSystem.Int64;
        var charType = module.TypeSystem.Char;
        var boolType = module.TypeSystem.Boolean;
        var strIsNullOrEmpty = new MethodReference("IsNullOrEmpty", boolType, strType) { HasThis = false };
        strIsNullOrEmpty.Parameters.Add(new ParameterDefinition(strType));
        var strGetLength = new MethodReference("get_Length", intType, strType) { HasThis = true };
        var strGetChars = new MethodReference("get_Chars", charType, strType) { HasThis = true };
        strGetChars.Parameters.Add(new ParameterDefinition(intType));

        const string helperName = "__RadicalParseJsonInt";
        MethodDefinition parseJsonInt = seeTd.Methods.FirstOrDefault(m => m.Name == helperName);
        if (parseJsonInt != null)
            seeTd.Methods.Remove(parseJsonInt);
        parseJsonInt = new MethodDefinition(
            helperName,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            boolType);
        parseJsonInt.Parameters.Add(new ParameterDefinition("json", ParameterAttributes.None, strType));
        parseJsonInt.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        parseJsonInt.Parameters.Add(new ParameterDefinition("defaultValue", ParameterAttributes.None, intType));
        parseJsonInt.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.Out, new ByReferenceType(intType)));
        seeTd.Methods.Add(parseJsonInt);
        {
            parseJsonInt.Body = new MethodBody(parseJsonInt) { InitLocals = true };
            var vLen = new VariableDefinition(intType);
            var vKeyLen = new VariableDefinition(intType);
            var vP = new VariableDefinition(intType);
            var vCh = new VariableDefinition(intType);
            var vKeyIdx = new VariableDefinition(intType);
            var vKeyMatch = new VariableDefinition(boolType);
            var vC1 = new VariableDefinition(intType);
            var vC2 = new VariableDefinition(intType);
            var vNeg = new VariableDefinition(boolType);
            var vAcc = new VariableDefinition(longType);
            var vFound = new VariableDefinition(boolType);
            var vFoundVal = new VariableDefinition(intType);
            parseJsonInt.Body.Variables.Add(vLen);
            parseJsonInt.Body.Variables.Add(vKeyLen);
            parseJsonInt.Body.Variables.Add(vP);
            parseJsonInt.Body.Variables.Add(vCh);
            parseJsonInt.Body.Variables.Add(vKeyIdx);
            parseJsonInt.Body.Variables.Add(vKeyMatch);
            parseJsonInt.Body.Variables.Add(vC1);
            parseJsonInt.Body.Variables.Add(vC2);
            parseJsonInt.Body.Variables.Add(vNeg);
            parseJsonInt.Body.Variables.Add(vAcc);
            parseJsonInt.Body.Variables.Add(vFound);
            parseJsonInt.Body.Variables.Add(vFoundVal);

            ILProcessor il = parseJsonInt.Body.GetILProcessor();
            Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);
            Instruction checkTrail = il.Create(OpCodes.Nop);
            Instruction entryLoop = il.Create(OpCodes.Ldloc, vP);

            Action emitSkipWs = () =>
            {
                Instruction wsCond = il.Create(OpCodes.Ldloc, vP);
                Instruction wsStep = il.Create(OpCodes.Ldloc, vP);
                Instruction wsDone = il.Create(OpCodes.Nop);
                il.Append(wsCond);
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Bge, wsDone);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vP);
                il.Emit(OpCodes.Callvirt, strGetChars);
                il.Emit(OpCodes.Stloc, vCh);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)' '); il.Emit(OpCodes.Beq, wsStep);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'\t'); il.Emit(OpCodes.Beq, wsStep);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'\r'); il.Emit(OpCodes.Beq, wsStep);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'\n'); il.Emit(OpCodes.Beq, wsStep);
                il.Emit(OpCodes.Br, wsDone);
                il.Append(wsStep);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vP);
                il.Emit(OpCodes.Br, wsCond);
                il.Append(wsDone);
            };

            // value = defaultValue; if (string.IsNullOrEmpty(json)) return false;
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, strIsNullOrEmpty);
            il.Emit(OpCodes.Brtrue, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, strGetLength);
            il.Emit(OpCodes.Stloc, vLen);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, strGetLength);
            il.Emit(OpCodes.Stloc, vKeyLen);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vFound);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stloc, vFoundVal);

            // Expect '{' after optional leading whitespace
            emitSkipWs();
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'{');
            il.Emit(OpCodes.Bne_Un, retFalse);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            emitSkipWs();

            // Empty object "{}" is valid
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'}');
            il.Emit(OpCodes.Bne_Un, entryLoop);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Br, checkTrail);

            // Top-level entry: "key" : value
            il.Append(entryLoop);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'"');
            il.Emit(OpCodes.Bne_Un, retFalse);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vKeyIdx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, vKeyMatch);

            // Scan key string with escape handling and ASCII case-insensitive match
            Instruction keyLoop = il.Create(OpCodes.Ldloc, vP);
            Instruction keyNotQuote = il.Create(OpCodes.Ldloc, vCh);
            Instruction keyNotEsc = il.Create(OpCodes.Ldloc, vCh);
            Instruction keyStep = il.Create(OpCodes.Ldloc, vKeyIdx);
            Instruction keyDone = il.Create(OpCodes.Ldloc, vKeyIdx);

            il.Append(keyLoop);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'"');
            il.Emit(OpCodes.Bne_Un, keyNotQuote);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Br, keyDone);

            Action<Instruction> emitValidateEscape = (nextIter) =>
            {
                Instruction escSimple = il.Create(OpCodes.Ldloc, vP);
                Instruction escUnicode = il.Create(OpCodes.Ldloc, vP);
                Instruction hexLoop = il.Create(OpCodes.Ldarg_0);
                Instruction hexChkLower = il.Create(OpCodes.Ldloc, vCh);
                Instruction hexChkUpper = il.Create(OpCodes.Ldloc, vCh);
                Instruction hexOk = il.Create(OpCodes.Ldloc, vP);

                // Skip '\\' and read escape specifier
                il.Emit(OpCodes.Ldloc, vP);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vP);
                il.Emit(OpCodes.Ldloc, vP);
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Bge, retFalse);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vP);
                il.Emit(OpCodes.Callvirt, strGetChars);
                il.Emit(OpCodes.Stloc, vCh);

                // RFC 8259 simple escapes: " \ / b f n r t
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'"'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'\\'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'/'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'b'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'f'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'n'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'r'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'t'); il.Emit(OpCodes.Beq, escSimple);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'u'); il.Emit(OpCodes.Beq, escUnicode);
                il.Emit(OpCodes.Br, retFalse);

                il.Append(escSimple);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vP);
                il.Emit(OpCodes.Br, nextIter);

                // \uXXXX: require 4 ASCII hex digits
                il.Append(escUnicode);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vP);
                il.Emit(OpCodes.Ldloc, vP);
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Bgt, retFalse);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vC1);

                il.Append(hexLoop);
                il.Emit(OpCodes.Ldloc, vP);
                il.Emit(OpCodes.Callvirt, strGetChars);
                il.Emit(OpCodes.Stloc, vCh);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'0'); il.Emit(OpCodes.Blt, retFalse);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'9'); il.Emit(OpCodes.Ble, hexOk);
                il.Append(hexChkLower);
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)'a'); il.Emit(OpCodes.Blt, hexChkUpper);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'f'); il.Emit(OpCodes.Ble, hexOk);
                il.Append(hexChkUpper);
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)'A'); il.Emit(OpCodes.Blt, retFalse);
                il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'F'); il.Emit(OpCodes.Bgt, retFalse);

                il.Append(hexOk);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vP);
                il.Emit(OpCodes.Ldloc, vC1);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vC1);
                il.Emit(OpCodes.Ldloc, vC1);
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Blt, hexLoop);
                il.Emit(OpCodes.Br, nextIter);
            };

            il.Append(keyNotQuote);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'\\');
            il.Emit(OpCodes.Bne_Un, keyNotEsc);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vKeyMatch);
            emitValidateEscape(keyLoop);

            il.Append(keyNotEsc);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)32);
            il.Emit(OpCodes.Blt, retFalse);
            il.Emit(OpCodes.Ldloc, vKeyMatch);
            il.Emit(OpCodes.Brfalse, keyStep);
            il.Emit(OpCodes.Ldloc, vKeyIdx);
            il.Emit(OpCodes.Ldloc, vKeyLen);
            Instruction keyMismatch = il.Create(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge, keyMismatch);

            // vC1 = tolower_ascii(vCh)
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Stloc, vC1);
            Instruction c1Ready = il.Create(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, vC1); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'A'); il.Emit(OpCodes.Blt, c1Ready);
            il.Emit(OpCodes.Ldloc, vC1); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'Z'); il.Emit(OpCodes.Bgt, c1Ready);
            il.Emit(OpCodes.Ldloc, vC1); il.Emit(OpCodes.Ldc_I4_S, (sbyte)32); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, vC1);

            // vC2 = tolower_ascii(key[vKeyIdx])
            il.Append(c1Ready);
            il.Emit(OpCodes.Ldloc, vKeyIdx);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vC2);
            Instruction c2Ready = il.Create(OpCodes.Ldloc, vC1);
            il.Emit(OpCodes.Ldloc, vC2); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'A'); il.Emit(OpCodes.Blt, c2Ready);
            il.Emit(OpCodes.Ldloc, vC2); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'Z'); il.Emit(OpCodes.Bgt, c2Ready);
            il.Emit(OpCodes.Ldloc, vC2); il.Emit(OpCodes.Ldc_I4_S, (sbyte)32); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, vC2);

            il.Append(c2Ready);
            il.Emit(OpCodes.Ldloc, vC2);
            il.Emit(OpCodes.Beq, keyStep);

            il.Append(keyMismatch);
            il.Emit(OpCodes.Stloc, vKeyMatch);

            il.Append(keyStep);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vKeyIdx);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Br, keyLoop);

            // Verify exact key length and ':' separator
            il.Append(keyDone);
            il.Emit(OpCodes.Ldloc, vKeyLen);
            Instruction keyLenOk = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Beq, keyLenOk);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vKeyMatch);
            il.Append(keyLenOk);

            emitSkipWs();
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)':');
            il.Emit(OpCodes.Bne_Un, retFalse);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            emitSkipWs();

            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);

            Instruction afterVal = il.Create(OpCodes.Nop);
            Instruction parseIntVal = il.Create(OpCodes.Ldc_I4_0);

            // Allow escaped JSON string value on unrelated keys; reject string value for matched target key
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'"');
            il.Emit(OpCodes.Bne_Un, parseIntVal);
            il.Emit(OpCodes.Ldloc, vKeyMatch);
            il.Emit(OpCodes.Brtrue, retFalse);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);

            Instruction strValLoop = il.Create(OpCodes.Ldloc, vP);
            Instruction strValNotQ = il.Create(OpCodes.Ldloc, vCh);
            Instruction strValNotEsc = il.Create(OpCodes.Ldloc, vCh);
            il.Append(strValLoop);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'"');
            il.Emit(OpCodes.Bne_Un, strValNotQ);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Br, afterVal);

            il.Append(strValNotQ);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'\\');
            il.Emit(OpCodes.Bne_Un, strValNotEsc);
            emitValidateEscape(strValLoop);

            il.Append(strValNotEsc);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)32);
            il.Emit(OpCodes.Blt, retFalse);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Br, strValLoop);

            // Signed 32-bit integer value with exact Int32 overflow checks (rejects '{', '[', trailing junk, overflow)
            il.Append(parseIntVal);
            il.Emit(OpCodes.Stloc, vNeg);
            Instruction afterSign = il.Create(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'-');
            il.Emit(OpCodes.Bne_Un, afterSign);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, vNeg);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);

            // Must begin with an ASCII digit; reject JSON leading zeros (e.g. "01", "-01")
            il.Append(afterSign);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'0');
            il.Emit(OpCodes.Blt, retFalse);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'9');
            il.Emit(OpCodes.Bgt, retFalse);

            il.Emit(OpCodes.Ldc_I8, 0L);
            il.Emit(OpCodes.Stloc, vAcc);
            Instruction digitLoop = il.Create(OpCodes.Ldloc, vP);
            Instruction digitDone = il.Create(OpCodes.Ldloc, vKeyMatch);
            Instruction chkNegLim = il.Create(OpCodes.Ldloc, vAcc);
            Instruction accOk = il.Create(OpCodes.Ldloc, vP);

            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'0');
            il.Emit(OpCodes.Bne_Un, digitLoop);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, digitDone);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);
            il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'0'); il.Emit(OpCodes.Blt, digitDone);
            il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'9'); il.Emit(OpCodes.Ble, retFalse);
            il.Emit(OpCodes.Br, digitDone);

            il.Append(digitLoop);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, digitDone);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);
            il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'0'); il.Emit(OpCodes.Blt, digitDone);
            il.Emit(OpCodes.Ldloc, vCh); il.Emit(OpCodes.Ldc_I4_S, (sbyte)'9'); il.Emit(OpCodes.Bgt, digitDone);

            // vAcc = vAcc * 10L + (long)(vCh - '0')
            il.Emit(OpCodes.Ldloc, vAcc);
            il.Emit(OpCodes.Ldc_I8, 10L);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'0');
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vAcc);

            // Check Int32 range on every digit so Int64 can never wrap
            il.Emit(OpCodes.Ldloc, vNeg);
            il.Emit(OpCodes.Brtrue, chkNegLim);
            il.Emit(OpCodes.Ldloc, vAcc);
            il.Emit(OpCodes.Ldc_I8, 2147483647L);
            il.Emit(OpCodes.Bgt, retFalse);
            il.Emit(OpCodes.Br, accOk);

            il.Append(chkNegLim);
            il.Emit(OpCodes.Ldc_I8, 2147483648L);
            il.Emit(OpCodes.Bgt, retFalse);

            il.Append(accOk);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            il.Emit(OpCodes.Br, digitLoop);

            il.Append(digitDone);
            il.Emit(OpCodes.Brfalse, afterVal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, vFound);
            Instruction storePos = il.Create(OpCodes.Ldloc, vAcc);
            il.Emit(OpCodes.Ldloc, vNeg);
            il.Emit(OpCodes.Brfalse, storePos);
            il.Emit(OpCodes.Ldloc, vAcc);
            il.Emit(OpCodes.Neg);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, vFoundVal);
            il.Emit(OpCodes.Br, afterVal);
            il.Append(storePos);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, vFoundVal);

            // After value: require ',' (next entry) or '}' (end object); rejects trailing junk like "12junk"
            il.Append(afterVal);
            emitSkipWs();
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bge, retFalse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Callvirt, strGetChars);
            il.Emit(OpCodes.Stloc, vCh);
            Instruction chkClose = il.Create(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)',');
            il.Emit(OpCodes.Bne_Un, chkClose);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);
            emitSkipWs();
            il.Emit(OpCodes.Br, entryLoop);

            il.Append(chkClose);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)'}');
            il.Emit(OpCodes.Bne_Un, retFalse);
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vP);

            // Trailing characters after '}' are malformed
            il.Append(checkTrail);
            emitSkipWs();
            il.Emit(OpCodes.Ldloc, vP);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Bne_Un, retFalse);
            Instruction retTrue = il.Create(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldloc, vFound);
            il.Emit(OpCodes.Brfalse, retTrue);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloc, vFoundVal);
            il.Emit(OpCodes.Stind_I4);
            il.Append(retTrue);
            il.Emit(OpCodes.Ret);

            il.Append(retFalse);
            il.Emit(OpCodes.Ret);
            changed.Add(parseJsonInt);
        }

        // Rebuild SpecialElementEntry::KlhgnhXplPACQcyFQECCfzOgSGLu<T>()
        {
            var typeType = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
            var rthType = new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary) { IsValueType = true };
            var getTypeFromHandle = new MethodReference("GetTypeFromHandle", typeType, typeType) { HasThis = false };
            getTypeFromHandle.Parameters.Add(new ParameterDefinition(rthType));

            GenericParameter tp = seeGetMap.GenericParameters[0];
            seeGetMap.Body = new MethodBody(seeGetMap) { InitLocals = true };
            var vData = new VariableDefinition(strType);
            var vType = new VariableDefinition(typeType);
            var vObj = new VariableDefinition(module.TypeSystem.Object);
            var vDef = new VariableDefinition(tp);
            var vParsed = new VariableDefinition(intType);
            seeGetMap.Body.Variables.Add(vData);
            seeGetMap.Body.Variables.Add(vType);
            seeGetMap.Body.Variables.Add(vObj);
            seeGetMap.Body.Variables.Add(vDef);
            seeGetMap.Body.Variables.Add(vParsed);

            ILProcessor il = seeGetMap.Body.GetILProcessor();
            Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
            Instruction retObj = il.Create(OpCodes.Ldloc, vObj);

            // string data = this.data; if (string.IsNullOrEmpty(data)) return default(T);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fSeeData);
            il.Emit(OpCodes.Stloc, vData);
            il.Emit(OpCodes.Ldloc, vData);
            il.Emit(OpCodes.Call, strIsNullOrEmpty);
            il.Emit(OpCodes.Brtrue, retDef);

            il.Emit(OpCodes.Ldtoken, tp);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Stloc, vType);

            Action<TypeDefinition, string[]> emitMappingBranch = (mTd, fieldNames) =>
            {
                MethodDefinition mCtor = mTd.Methods.First(x => x.IsConstructor && !x.IsStatic && x.Parameters.Count == 0);
                Instruction nextCheck = il.Create(OpCodes.Nop);
                il.Emit(OpCodes.Ldloc, vType);
                il.Emit(OpCodes.Ldtoken, mTd);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, nextCheck);

                var vInst = new VariableDefinition(mTd);
                seeGetMap.Body.Variables.Add(vInst);
                il.Emit(OpCodes.Newobj, mCtor);
                il.Emit(OpCodes.Stloc, vInst);
                for (int fi = 0; fi < fieldNames.Length; fi++)
                {
                    FieldDefinition fld = mTd.Fields.First(f => f.Name == fieldNames[fi]);
                    il.Emit(OpCodes.Ldloc, vData);
                    il.Emit(OpCodes.Ldstr, fieldNames[fi]);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Ldloca, vParsed);
                    il.Emit(OpCodes.Call, parseJsonInt);
                    il.Emit(OpCodes.Brfalse, retDef);
                    il.Emit(OpCodes.Ldloc, vInst);
                    il.Emit(OpCodes.Ldloc, vParsed);
                    il.Emit(OpCodes.Stfld, fld);
                }
                il.Emit(OpCodes.Ldloc, vInst);
                il.Emit(OpCodes.Stloc, vObj);
                il.Emit(OpCodes.Br, retObj);
                il.Append(nextCheck);
            };

            emitMappingBranch(mapThumb, new[] { "eid_axisX", "eid_axisY", "eid_button" });
            emitMappingBranch(mapDPad, new[] { "eid_up", "eid_right", "eid_down", "eid_left", "eid_press" });
            emitMappingBranch(mapStick, new[] { "eid_axisX", "eid_axisY", "eid_axisZ" });
            emitMappingBranch(mapThrottle, new[] { "eid_axis", "eid_minDetent" });
            emitMappingBranch(mapHat, new[] { "eid_up", "eid_upRight", "eid_right", "eid_downRight", "eid_down", "eid_downLeft", "eid_left", "eid_upLeft" });
            emitMappingBranch(mapYoke, new[] { "eid_axisX", "eid_axisZ" });
            emitMappingBranch(mapStick6D, new[] { "eid_positionX", "eid_positionY", "eid_positionZ", "eid_rotationX", "eid_rotationY", "eid_rotationZ" });

            il.Append(retDef);
            il.Emit(OpCodes.Initobj, tp);
            il.Emit(OpCodes.Ldloc, vDef);
            il.Emit(OpCodes.Ret);

            il.Append(retObj);
            il.Emit(OpCodes.Isinst, tp);
            il.Emit(OpCodes.Dup);
            Instruction popDef = il.Create(OpCodes.Pop);
            il.Emit(OpCodes.Brfalse, popDef);
            il.Emit(OpCodes.Unbox_Any, tp);
            il.Emit(OpCodes.Ret);

            il.Append(popDef);
            il.Emit(OpCodes.Br, retDef);

            changed.Add(seeGetMap);
            count++;
        }

        // --- Part 2: Rebuild ControllerTemplate::.ctor(iHjuSiZpHAsmKbJhaDVJbfWZWjt) cleanly ---
        {
            // Extract exact generic/instantiated method & field refs from existing body so all tokens match.
            MethodReference objCtor = null, getReId = null, isMappable = null, strConcat2 = null, strConcatObj3 = null,
                strConcatArr = null, logError = null, argNullCtor = null, notImplCtor = null, nullRefCtor = null,
                blankSrc = null, getBtnTargets = null, getAxisTargets = null, lookupAxis = null, lookupBtn = null,
                blankAxis = null, blankBtn = null, dictIdCtor = null, dictIdAdd = null, dictStrCtor = null,
                dictStrAdd = null, listElemCtor = null, listElemAdd = null, listElemCount = null, listElemItem = null,
                listElemToArray = null, listAxisCtor = null, listAxisAdd = null, listAxisCount = null,
                listBtnCtor = null, listBtnAdd = null, listBtnCount = null, rocCtor = null,
                axisElemCtor = null, btnElemCtor = null, thumbCtor = null, dpadCtor = null, stickCtor = null,
                throttleCtor = null, hatCtor = null, yokeCtor = null, stick6DCtor = null;

            foreach (Instruction ins in ctCtor.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr == null) continue;
                string dt = mr.DeclaringType.FullName;
                if (dt == "System.Object" && mr.Name == ".ctor") objCtor = mr;
                else if (dt == "Rewired.ReInput" && mr.Name == "get_id") getReId = mr;
                else if (dt == "Rewired.Utils.InputTools" && mr.Name == "IsMappableType") isMappable = mr;
                else if (dt == "System.String" && mr.Name == "Concat" && mr.Parameters.Count == 2 && mr.Parameters[0].ParameterType.FullName == "System.String") strConcat2 = mr;
                else if (dt == "System.String" && mr.Name == "Concat" && mr.Parameters.Count == 3 && mr.Parameters[0].ParameterType.FullName == "System.Object") strConcatObj3 = mr;
                else if (dt == "System.String" && mr.Name == "Concat" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.IsArray) strConcatArr = mr;
                else if (dt == "Rewired.Logger" && mr.Name == "LogError") logError = mr;
                else if (dt == "System.ArgumentNullException" && mr.Name == ".ctor" && mr.Parameters.Count == 1) argNullCtor = mr;
                else if (dt == "System.NotImplementedException" && mr.Name == ".ctor" && mr.Parameters.Count == 0) notImplCtor = mr;
                else if (dt == "System.NullReferenceException" && mr.Name == ".ctor" && mr.Parameters.Count == 0) nullRefCtor = mr;
                else if (dt == "FTRbVIakQDtduAElaDZqEnVrNpq" && mr.Name == "vlHkkxaKIMBHKYWpINVenaDBhUm") blankSrc = mr;
                else if (dt == "Rewired.ControllerTemplate" && mr.Name == "KIwfMGfwpQEhwKuPqIJJIiSjvkj" && mr.Parameters.Count == 2 && mr.Parameters[1].ParameterType.Name == "IControllerElementTarget") getBtnTargets = mr;
                else if (dt == "Rewired.ControllerTemplate" && mr.Name == "KIwfMGfwpQEhwKuPqIJJIiSjvkj" && mr.Parameters.Count == 2 && mr.Parameters[1].ParameterType.Name == "IControllerTemplateAxisSource") getAxisTargets = mr;
                else if (dt == "Rewired.ControllerTemplate" && mr.Name == "TzOkqqWElptSLBBTPvoGuKdtCpQ") lookupAxis = mr;
                else if (dt == "Rewired.ControllerTemplate" && mr.Name == "yONouhJwoewHiSNrbCTShpaekFzb") lookupBtn = mr;
                else if (dt == "Rewired.ControllerTemplate/OPawqylOUKSSoTKmBZLjUVcWkAU" && mr.Name == "vlHkkxaKIMBHKYWpINVenaDBhUm") blankAxis = mr;
                else if (dt == "Rewired.ControllerTemplate/paGpvlkMlOuzpAceKiNBtpmHPfR" && mr.Name == "vlHkkxaKIMBHKYWpINVenaDBhUm") blankBtn = mr;
                else if (dt == "Rewired.ControllerTemplate/OPawqylOUKSSoTKmBZLjUVcWkAU" && mr.Name == ".ctor") axisElemCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/paGpvlkMlOuzpAceKiNBtpmHPfR" && mr.Name == ".ctor") btnElemCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/GHeAjLuWyJEzSCsVKOKDFkNNsec" && mr.Name == ".ctor" && mr.Parameters.Count == 6) thumbCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/kcNpfODNLCunrUTacfqYCoPuCYy" && mr.Name == ".ctor" && mr.Parameters.Count == 8) dpadCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/BYNbKrBGRqNXeXfwnFpAwYwWEdTD" && mr.Name == ".ctor" && mr.Parameters.Count == 6) stickCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/tFxXgkEotEDZKwRMGmBJNYUychC" && mr.Name == ".ctor" && mr.Parameters.Count == 5) throttleCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/WfDnastyfqOYBLSmHgygvsAtNBc" && mr.Name == ".ctor" && mr.Parameters.Count == 11) hatCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/UpOjLFxDYzPNCdjqoTOeHPZvBsP" && mr.Name == ".ctor" && mr.Parameters.Count == 5) yokeCtor = mr;
                else if (dt == "Rewired.ControllerTemplate/kJRDLEVsZQBiAiTFoMQjFPxHEgS" && mr.Name == ".ctor" && mr.Parameters.Count == 9) stick6DCtor = mr;
                else if (dt.Contains("ADictionary`2<System.Int32,") && mr.Name == ".ctor") dictIdCtor = mr;
                else if (dt.Contains("ADictionary`2<System.Int32,") && mr.Name == "Add") dictIdAdd = mr;
                else if (dt.Contains("ADictionary`2<System.String,") && mr.Name == ".ctor") dictStrCtor = mr;
                else if (dt.Contains("ADictionary`2<System.String,") && mr.Name == "Add") dictStrAdd = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateElement>") && mr.Name == ".ctor") listElemCtor = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateElement>") && mr.Name == "Add") listElemAdd = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateElement>") && mr.Name == "get_Count") listElemCount = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateElement>") && mr.Name == "get_Item") listElemItem = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateElement>") && mr.Name == "ToArray") listElemToArray = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateAxis>") && mr.Name == ".ctor") listAxisCtor = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateAxis>") && mr.Name == "Add") listAxisAdd = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateAxis>") && mr.Name == "get_Count") listAxisCount = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateButton>") && mr.Name == ".ctor") listBtnCtor = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateButton>") && mr.Name == "Add") listBtnAdd = mr;
                else if (dt.Contains("List`1<Rewired.IControllerTemplateButton>") && mr.Name == "get_Count") listBtnCount = mr;
                else if (dt.Contains("ReadOnlyCollection`1<Rewired.IControllerTemplateElement>") && mr.Name == ".ctor") rocCtor = mr;
            }

            TypeDefinition payloadTd = ctTd.NestedTypes.FirstOrDefault(t => t.Name == "iHjuSiZpHAsmKbJhaDVJbfWZWjt");
            FieldDefinition fPayCtrl = payloadTd == null ? null : payloadTd.Fields.FirstOrDefault(f => f.Name == "QKvAbvGQCqsWmgnxkoolhIHttGup");
            FieldDefinition fPayMap = payloadTd == null ? null : payloadTd.Fields.FirstOrDefault(f => f.Name == "ZKBvyRyczTghHfmeomFemJvhBiS");

            FieldDefinition fCtReId = ctTd.Fields.FirstOrDefault(f => f.Name == "SBmxkshsppDFZPZvftqYxbMuemu");
            FieldDefinition fCtCtrl = ctTd.Fields.FirstOrDefault(f => f.Name == "egOPTGwnsPnUJWHsXfaRAFkRlvOu");
            FieldDefinition fCtName = ctTd.Fields.FirstOrDefault(f => f.Name == "dBMfgEzHekDWhMsmrRiTWJogtDs");
            FieldDefinition fCtGuid = ctTd.Fields.FirstOrDefault(f => f.Name == "OLFKjEIqnepYWyxUudnDkNAahWp");
            FieldDefinition fCtElems = ctTd.Fields.FirstOrDefault(f => f.Name == "xQkGABJRsmzTPSmeXgqJmJTMBma");
            FieldDefinition fCtById = ctTd.Fields.FirstOrDefault(f => f.Name == "PVQnoXxoKXnqhOHteCGYWHARGGj");
            FieldDefinition fCtByName = ctTd.Fields.FirstOrDefault(f => f.Name == "hQnIoIGfywMJRYRoZeQbBBHCKOJ");
            FieldDefinition fCtRoc = ctTd.Fields.FirstOrDefault(f => f.Name == "FaxDYKiOiLbKbaDgSKQsyfLUaPD");

            MethodDefinition mMapName = iMapTd.Methods.FirstOrDefault(m => m.Name == "get_name");
            MethodDefinition mMapGuid = iMapTd.Methods.FirstOrDefault(m => m.Name == "get_typeGuid");
            MethodDefinition mMapCount = iMapTd.Methods.FirstOrDefault(m => m.Name == "GetElementIdentifierCount");
            MethodDefinition mMapGetId = iMapTd.Methods.FirstOrDefault(m => m.Name == "GetTemplateElementIdentifier");
            MethodDefinition mMapGetById = iMapTd.Methods.FirstOrDefault(m => m.Name == "GetTemplateElementIdentifierById");
            MethodDefinition mMapGetSpec = iMapTd.Methods.FirstOrDefault(m => m.Name == "GetSpecialTemplateElementByElementIdentifierId");
            MethodDefinition mMapGetAxis = iMapTd.Methods.FirstOrDefault(m => m.Name == "GetAxisTarget");
            MethodDefinition mMapGetBtn = iMapTd.Methods.FirstOrDefault(m => m.Name == "GetButtonTarget");

            MethodDefinition mIdType = iElemIdTd.Methods.FirstOrDefault(m => m.Name == "get_elementType");
            MethodDefinition mIdInt = iElemCommonTd.Methods.FirstOrDefault(m => m.Name == "get_id");
            MethodDefinition mIdName = iElemCommonTd.Methods.FirstOrDefault(m => m.Name == "get_name");
            MethodDefinition mIdPos = iElemCommonTd.Methods.FirstOrDefault(m => m.Name == "get_positiveName");
            MethodDefinition mIdNeg = iElemCommonTd.Methods.FirstOrDefault(m => m.Name == "get_negativeName");
            MethodDefinition mEdSName = iElemIdEdTd.Methods.FirstOrDefault(m => m.Name == "get_scriptingName");
            MethodDefinition mEdAltSName = iElemIdEdTd.Methods.FirstOrDefault(m => m.Name == "get_alternateScriptingName");
            MethodDefinition mElemId = iElemTd.Methods.FirstOrDefault(m => m.Name == "get_id");
            MethodDefinition mBtnSrcTarget = iBtnSrcTd.Methods.FirstOrDefault(m => m.Name == "get_target");

            if (objCtor == null || getReId == null || isMappable == null || strConcat2 == null || strConcatObj3 == null ||
                strConcatArr == null || logError == null || argNullCtor == null || notImplCtor == null || nullRefCtor == null ||
                blankSrc == null || getBtnTargets == null || getAxisTargets == null || lookupAxis == null || lookupBtn == null ||
                blankAxis == null || blankBtn == null || dictIdCtor == null || dictIdAdd == null || dictStrCtor == null ||
                dictStrAdd == null || listElemCtor == null || listElemAdd == null || listElemCount == null || listElemItem == null ||
                listElemToArray == null || listAxisCtor == null || listAxisAdd == null || listAxisCount == null ||
                listBtnCtor == null || listBtnAdd == null || listBtnCount == null || rocCtor == null ||
                axisElemCtor == null || btnElemCtor == null || thumbCtor == null || dpadCtor == null || stickCtor == null ||
                throttleCtor == null || hatCtor == null || yokeCtor == null || stick6DCtor == null ||
                fPayCtrl == null || fPayMap == null || fCtReId == null || fCtCtrl == null || fCtName == null || fCtGuid == null ||
                fCtElems == null || fCtById == null || fCtByName == null || fCtRoc == null ||
                mMapName == null || mMapGuid == null || mMapCount == null || mMapGetId == null || mMapGetById == null ||
                mMapGetSpec == null || mMapGetAxis == null || mMapGetBtn == null || mIdType == null || mIdInt == null ||
                mIdName == null || mIdPos == null || mIdNeg == null || mEdSName == null || mEdAltSName == null ||
                mElemId == null || mBtnSrcTarget == null)
            {
                errors.Add(Tag + ": ControllerTemplate::.ctor missing expected method/field refs");
                return count;
            }

            // Build List<IControllerTemplateAxis>::get_Item(int) and List<IControllerTemplateButton>::get_Item(int)
            var listAxisItem = new MethodReference("get_Item", listElemItem.ReturnType, listAxisCtor.DeclaringType) { HasThis = true };
            listAxisItem.Parameters.Add(new ParameterDefinition(intType));
            var listBtnItem = new MethodReference("get_Item", listElemItem.ReturnType, listBtnCtor.DeclaringType) { HasThis = true };
            listBtnItem.Parameters.Add(new ParameterDefinition(intType));

            TypeReference srcType = blankSrc.ReturnType;
            TypeReference elemBaseType = lookupAxis.ReturnType; // xrqwjVCopyODingacGCyftGDqkL

            ctCtor.Body = new MethodBody(ctCtor) { InitLocals = true };
            var vMap = new VariableDefinition(iMapTd);
            var vCnt = new VariableDefinition(intType);
            var vDictId = new VariableDefinition(dictIdCtor.DeclaringType);
            var vAll = new VariableDefinition(listElemCtor.DeclaringType);
            var vAxes = new VariableDefinition(listAxisCtor.DeclaringType);
            var vBtns = new VariableDefinition(listBtnCtor.DeclaringType);
            var vSpecs = new VariableDefinition(listElemCtor.DeclaringType);
            var vI = new VariableDefinition(intType);
            var vId = new VariableDefinition(iElemIdTd);
            var vEt = new VariableDefinition(intType);
            var vSrc = new VariableDefinition(srcType);
            var vName = new VariableDefinition(strType);
            var vPosName = new VariableDefinition(strType);
            var vNegName = new VariableDefinition(strType);
            var vTargets = new VariableDefinition(getAxisTargets.ReturnType);
            var vSpec = new VariableDefinition(iSpecTd);
            var vSpecElem = new VariableDefinition(iElemTd);
            var vElem = new VariableDefinition(iElemTd);
            var vEd = new VariableDefinition(iElemIdEdTd);
            var vK = new VariableDefinition(intType);
            var vSName = new VariableDefinition(strType);
            var vMsgArr = new VariableDefinition(new ArrayType(strType));
            ctCtor.Body.Variables.Add(vMap);
            ctCtor.Body.Variables.Add(vCnt);
            ctCtor.Body.Variables.Add(vDictId);
            ctCtor.Body.Variables.Add(vAll);
            ctCtor.Body.Variables.Add(vAxes);
            ctCtor.Body.Variables.Add(vBtns);
            ctCtor.Body.Variables.Add(vSpecs);
            ctCtor.Body.Variables.Add(vI);
            ctCtor.Body.Variables.Add(vId);
            ctCtor.Body.Variables.Add(vEt);
            ctCtor.Body.Variables.Add(vSrc);
            ctCtor.Body.Variables.Add(vName);
            ctCtor.Body.Variables.Add(vPosName);
            ctCtor.Body.Variables.Add(vNegName);
            ctCtor.Body.Variables.Add(vTargets);
            ctCtor.Body.Variables.Add(vSpec);
            ctCtor.Body.Variables.Add(vSpecElem);
            ctCtor.Body.Variables.Add(vElem);
            ctCtor.Body.Variables.Add(vEd);
            ctCtor.Body.Variables.Add(vK);
            ctCtor.Body.Variables.Add(vSName);
            ctCtor.Body.Variables.Add(vMsgArr);

            ILProcessor il = ctCtor.Body.GetILProcessor();

            // base..ctor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, objCtor);

            // Null checks on initializer, initializer.controller, initializer.templateMap
            Instruction okInit = il.Create(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, okInit);
            il.Emit(OpCodes.Ldstr, "initializer");
            il.Emit(OpCodes.Newobj, argNullCtor);
            il.Emit(OpCodes.Throw);

            il.Append(okInit);
            il.Emit(OpCodes.Ldfld, fPayCtrl);
            Instruction okCtrl = il.Create(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, okCtrl);
            il.Emit(OpCodes.Ldstr, "initializer.controller");
            il.Emit(OpCodes.Newobj, argNullCtor);
            il.Emit(OpCodes.Throw);

            il.Append(okCtrl);
            il.Emit(OpCodes.Ldfld, fPayMap);
            il.Emit(OpCodes.Stloc, vMap);
            il.Emit(OpCodes.Ldloc, vMap);
            Instruction okMap = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brtrue, okMap);
            il.Emit(OpCodes.Ldstr, "initializer.templateMap");
            il.Emit(OpCodes.Newobj, argNullCtor);
            il.Emit(OpCodes.Throw);

            // Header fields
            il.Append(okMap);
            il.Emit(OpCodes.Call, getReId);
            il.Emit(OpCodes.Stfld, fCtReId);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, fPayCtrl);
            il.Emit(OpCodes.Stfld, fCtCtrl);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Callvirt, mMapName);
            il.Emit(OpCodes.Stfld, fCtName);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Callvirt, mMapGuid);
            il.Emit(OpCodes.Stfld, fCtGuid);

            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Callvirt, mMapCount);
            il.Emit(OpCodes.Stloc, vCnt);

            il.Emit(OpCodes.Newobj, dictIdCtor); il.Emit(OpCodes.Stloc, vDictId);
            il.Emit(OpCodes.Newobj, listElemCtor); il.Emit(OpCodes.Stloc, vAll);
            il.Emit(OpCodes.Newobj, listAxisCtor); il.Emit(OpCodes.Stloc, vAxes);
            il.Emit(OpCodes.Newobj, listBtnCtor); il.Emit(OpCodes.Stloc, vBtns);
            il.Emit(OpCodes.Newobj, listElemCtor); il.Emit(OpCodes.Stloc, vSpecs);

            // --- Loop 1: Mappable axes & buttons ---
            Instruction l1Cond = il.Create(OpCodes.Ldloc, vI);
            Instruction l1Body = il.Create(OpCodes.Ldloc, vMap);
            Instruction l1Next = il.Create(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Br, l1Cond);

            il.Append(l1Body);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, mMapGetId);
            il.Emit(OpCodes.Stloc, vId);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Brfalse, l1Next);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdType);
            il.Emit(OpCodes.Stloc, vEt);
            il.Emit(OpCodes.Ldloc, vEt);
            il.Emit(OpCodes.Call, isMappable);
            il.Emit(OpCodes.Brfalse, l1Next);

            Instruction l1Btn = il.Create(OpCodes.Ldloc, vEt);
            il.Emit(OpCodes.Ldloc, vEt);
            il.Emit(OpCodes.Brtrue, l1Btn);

            // Axis (elementType == 0)
            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCtCtrl);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdInt);
            il.Emit(OpCodes.Callvirt, mMapGetAxis);
            il.Emit(OpCodes.Stloc, vSrc);
            Instruction axisHasSrc = il.Create(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Brtrue, axisHasSrc);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, blankSrc);
            il.Emit(OpCodes.Stloc, vSrc);

            il.Append(axisHasSrc);
            il.Emit(OpCodes.Callvirt, mIdName);
            il.Emit(OpCodes.Stloc, vName);

            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdPos);
            il.Emit(OpCodes.Stloc, vPosName);
            Instruction axisPosOk = il.Create(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Ldloc, vPosName);
            il.Emit(OpCodes.Call, strIsNullOrEmpty);
            il.Emit(OpCodes.Brfalse, axisPosOk);
            il.Emit(OpCodes.Ldloc, vName);
            il.Emit(OpCodes.Ldstr, " +");
            il.Emit(OpCodes.Call, strConcat2);
            il.Emit(OpCodes.Stloc, vPosName);

            il.Append(axisPosOk);
            il.Emit(OpCodes.Callvirt, mIdNeg);
            il.Emit(OpCodes.Stloc, vNegName);
            Instruction axisNegOk = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vNegName);
            il.Emit(OpCodes.Call, strIsNullOrEmpty);
            il.Emit(OpCodes.Brfalse, axisNegOk);
            il.Emit(OpCodes.Ldloc, vName);
            il.Emit(OpCodes.Ldstr, " -");
            il.Emit(OpCodes.Call, strConcat2);
            il.Emit(OpCodes.Stloc, vNegName);

            il.Append(axisNegOk);
            il.Emit(OpCodes.Ldfld, fCtCtrl);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Call, getAxisTargets);
            il.Emit(OpCodes.Stloc, vTargets);

            il.Emit(OpCodes.Ldloc, vAxes);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdInt);
            il.Emit(OpCodes.Ldloc, vName);
            il.Emit(OpCodes.Ldloc, vPosName);
            il.Emit(OpCodes.Ldloc, vNegName);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Ldloc, vTargets);
            il.Emit(OpCodes.Newobj, axisElemCtor);
            il.Emit(OpCodes.Callvirt, listAxisAdd);
            il.Emit(OpCodes.Br, l1Next);

            // Button (elementType == 1)
            il.Append(l1Btn);
            il.Emit(OpCodes.Ldc_I4_1);
            Instruction l1Bad = il.Create(OpCodes.Newobj, notImplCtor);
            il.Emit(OpCodes.Bne_Un, l1Bad);

            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCtCtrl);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdInt);
            il.Emit(OpCodes.Callvirt, mMapGetBtn);
            il.Emit(OpCodes.Stloc, vSrc);
            Instruction btnHasSrc = il.Create(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Brtrue, btnHasSrc);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, blankSrc);
            il.Emit(OpCodes.Stloc, vSrc);

            il.Append(btnHasSrc);
            il.Emit(OpCodes.Callvirt, mIdName);
            il.Emit(OpCodes.Stloc, vName);
            il.Emit(OpCodes.Ldloc, vName);
            il.Emit(OpCodes.Ldstr, " -");
            il.Emit(OpCodes.Call, strConcat2);
            il.Emit(OpCodes.Stloc, vNegName);

            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stloc, vTargets);
            Instruction btnMake = il.Create(OpCodes.Ldloc, vBtns);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Brfalse, btnMake);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCtCtrl);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Callvirt, mBtnSrcTarget);
            il.Emit(OpCodes.Call, getBtnTargets);
            il.Emit(OpCodes.Stloc, vTargets);

            il.Append(btnMake);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdInt);
            il.Emit(OpCodes.Ldloc, vName);
            il.Emit(OpCodes.Ldloc, vName);
            il.Emit(OpCodes.Ldloc, vNegName);
            il.Emit(OpCodes.Ldloc, vSrc);
            il.Emit(OpCodes.Ldloc, vTargets);
            il.Emit(OpCodes.Newobj, btnElemCtor);
            il.Emit(OpCodes.Callvirt, listBtnAdd);
            il.Emit(OpCodes.Br, l1Next);

            il.Append(l1Bad);
            il.Emit(OpCodes.Throw);

            il.Append(l1Next);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);
            il.Append(l1Cond);
            il.Emit(OpCodes.Ldloc, vCnt);
            il.Emit(OpCodes.Blt, l1Body);

            // Copy axes -> all, buttons -> all, all -> dictById
            Instruction cpAxCond = il.Create(OpCodes.Ldloc, vI);
            Instruction cpAxBody = il.Create(OpCodes.Ldloc, vAll);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, vI); il.Emit(OpCodes.Br, cpAxCond);
            il.Append(cpAxBody);
            il.Emit(OpCodes.Ldloc, vAxes); il.Emit(OpCodes.Ldloc, vI); il.Emit(OpCodes.Callvirt, listAxisItem);
            il.Emit(OpCodes.Callvirt, listElemAdd);
            il.Emit(OpCodes.Ldloc, vI); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, vI);
            il.Append(cpAxCond);
            il.Emit(OpCodes.Ldloc, vAxes); il.Emit(OpCodes.Callvirt, listAxisCount); il.Emit(OpCodes.Blt, cpAxBody);

            Instruction cpBtnCond = il.Create(OpCodes.Ldloc, vI);
            Instruction cpBtnBody = il.Create(OpCodes.Ldloc, vAll);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, vI); il.Emit(OpCodes.Br, cpBtnCond);
            il.Append(cpBtnBody);
            il.Emit(OpCodes.Ldloc, vBtns); il.Emit(OpCodes.Ldloc, vI); il.Emit(OpCodes.Callvirt, listBtnItem);
            il.Emit(OpCodes.Callvirt, listElemAdd);
            il.Emit(OpCodes.Ldloc, vI); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, vI);
            il.Append(cpBtnCond);
            il.Emit(OpCodes.Ldloc, vBtns); il.Emit(OpCodes.Callvirt, listBtnCount); il.Emit(OpCodes.Blt, cpBtnBody);

            Instruction addDictCond = il.Create(OpCodes.Ldloc, vI);
            Instruction addDictBody = il.Create(OpCodes.Ldloc, vAll);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, vI); il.Emit(OpCodes.Br, addDictCond);
            il.Append(addDictBody);
            il.Emit(OpCodes.Ldloc, vI); il.Emit(OpCodes.Callvirt, listElemItem); il.Emit(OpCodes.Stloc, vElem);
            il.Emit(OpCodes.Ldloc, vDictId); il.Emit(OpCodes.Ldloc, vElem); il.Emit(OpCodes.Callvirt, mElemId);
            il.Emit(OpCodes.Ldloc, vElem); il.Emit(OpCodes.Callvirt, dictIdAdd);
            il.Emit(OpCodes.Ldloc, vI); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, vI);
            il.Append(addDictCond);
            il.Emit(OpCodes.Ldloc, vAll); il.Emit(OpCodes.Callvirt, listElemCount); il.Emit(OpCodes.Blt, addDictBody);

            // --- Loop 2: Special / compound elements (ThumbStick, DPad, Stick, Throttle, Hat, Yoke, Stick6D) ---
            Instruction l2Cond = il.Create(OpCodes.Ldloc, vI);
            Instruction l2Body = il.Create(OpCodes.Ldloc, vMap);
            Instruction l2Next = il.Create(OpCodes.Ldloc, vI);
            Instruction l2AddSpec = il.Create(OpCodes.Ldloc, vSpecElem);
            Instruction l2Missing = il.Create(OpCodes.Ldloc, vEt);
            Instruction l2BadType = il.Create(OpCodes.Newobj, notImplCtor);

            // Helper emitting a special-element case:
            //   if (et != targetEt) goto nextCase;
            //   if (sp == null) goto l2Missing;
            //   var m = (sp is SpecialElementEntry) ? ((SpecialElementEntry)sp).GetMapping<TMap>() : sp.GetMapping<TMap>();
            //   resolve each child (axis/button) from m.eid_* (or blank if m == null), new Wrapper(...), store in vSpecElem, goto l2AddSpec
            Action<int, TypeDefinition, MethodReference, string[], bool[]> emitSpecialCase =
                (targetEt, mapTd, wrapCtor, fldNames, isBtnFlags) =>
            {
                Instruction nextCase = il.Create(OpCodes.Nop);
                il.Emit(OpCodes.Ldloc, vEt);
                il.Emit(OpCodes.Ldc_I4, targetEt);
                il.Emit(OpCodes.Bne_Un, nextCase);

                il.Emit(OpCodes.Ldloc, vSpec);
                il.Emit(OpCodes.Brfalse, l2Missing);

                var vM = new VariableDefinition(mapTd);
                ctCtor.Body.Variables.Add(vM);
                var iInst = new GenericInstanceMethod(iGetMap);
                iInst.GenericArguments.Add(mapTd);

                // Dispatch through IControllerTemplateMapSpecialElement_Internal::GetMapping<TMap>()
                // so private explicit interface implementations (SpecialElementEntry::KlhgnhXpl...) stay CLR-verifiable.
                il.Emit(OpCodes.Ldloc, vSpec);
                il.Emit(OpCodes.Callvirt, iInst);
                il.Emit(OpCodes.Stloc, vM);

                var childVars = new VariableDefinition[fldNames.Length];
                for (int ci = 0; ci < fldNames.Length; ci++)
                {
                    childVars[ci] = new VariableDefinition(elemBaseType);
                    ctCtor.Body.Variables.Add(childVars[ci]);
                }

                Instruction mapIsNull = il.Create(OpCodes.Nop);
                Instruction doWrap = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vM);
                il.Emit(OpCodes.Brfalse, mapIsNull);

                for (int ci = 0; ci < fldNames.Length; ci++)
                {
                    FieldDefinition fld = mapTd.Fields.First(f => f.Name == fldNames[ci]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, vDictId);
                    il.Emit(OpCodes.Ldloc, vM);
                    il.Emit(OpCodes.Ldfld, fld);
                    il.Emit(OpCodes.Call, isBtnFlags[ci] ? lookupBtn : lookupAxis);
                    il.Emit(OpCodes.Stloc, childVars[ci]);
                }
                il.Emit(OpCodes.Br, doWrap);

                il.Append(mapIsNull);
                for (int ci = 0; ci < fldNames.Length; ci++)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, isBtnFlags[ci] ? blankBtn : blankAxis);
                    il.Emit(OpCodes.Stloc, childVars[ci]);
                }

                il.Append(doWrap);
                il.Emit(OpCodes.Ldloc, vId);
                il.Emit(OpCodes.Callvirt, mIdInt);
                il.Emit(OpCodes.Ldloc, vId);
                il.Emit(OpCodes.Callvirt, mIdName);
                for (int ci = 0; ci < fldNames.Length; ci++)
                    il.Emit(OpCodes.Ldloc, childVars[ci]);
                il.Emit(OpCodes.Newobj, wrapCtor);
                il.Emit(OpCodes.Stloc, vSpecElem);
                il.Emit(OpCodes.Br, l2AddSpec);

                il.Append(nextCase);
            };

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Br, l2Cond);

            il.Append(l2Body);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, mMapGetId);
            il.Emit(OpCodes.Stloc, vId);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Brfalse, l2Next);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdType);
            il.Emit(OpCodes.Stloc, vEt);
            il.Emit(OpCodes.Ldloc, vEt);
            il.Emit(OpCodes.Call, isMappable);
            il.Emit(OpCodes.Brtrue, l2Next);

            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdInt);
            il.Emit(OpCodes.Callvirt, mMapGetSpec);
            il.Emit(OpCodes.Stloc, vSpec);

            emitSpecialCase(2, mapThumb, thumbCtor,
                new[] { "eid_axisX", "eid_axisY", "eid_button" },
                new[] { false, false, true });
            emitSpecialCase(4, mapDPad, dpadCtor,
                new[] { "eid_up", "eid_right", "eid_down", "eid_left", "eid_press" },
                new[] { true, true, true, true, true });
            emitSpecialCase(5, mapStick, stickCtor,
                new[] { "eid_axisX", "eid_axisY", "eid_axisZ" },
                new[] { false, false, false });
            emitSpecialCase(6, mapThrottle, throttleCtor,
                new[] { "eid_axis", "eid_minDetent" },
                new[] { false, true });
            emitSpecialCase(7, mapHat, hatCtor,
                new[] { "eid_up", "eid_upRight", "eid_right", "eid_downRight", "eid_down", "eid_downLeft", "eid_left", "eid_upLeft" },
                new[] { true, true, true, true, true, true, true, true });
            emitSpecialCase(8, mapYoke, yokeCtor,
                new[] { "eid_axisX", "eid_axisZ" },
                new[] { false, false });
            emitSpecialCase(9, mapStick6D, stick6DCtor,
                new[] { "eid_positionX", "eid_positionY", "eid_positionZ", "eid_rotationX", "eid_rotationY", "eid_rotationZ" },
                new[] { false, false, false, false, false, false });

            il.Emit(OpCodes.Br, l2BadType);

            il.Append(l2AddSpec);
            il.Emit(OpCodes.Brfalse, l2Next);
            il.Emit(OpCodes.Ldloc, vSpecs);
            il.Emit(OpCodes.Ldloc, vSpecElem);
            il.Emit(OpCodes.Callvirt, listElemAdd);

            il.Append(l2Next);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);
            il.Append(l2Cond);
            il.Emit(OpCodes.Ldloc, vCnt);
            il.Emit(OpCodes.Blt, l2Body);

            Instruction afterL2 = il.Create(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Br, afterL2);

            il.Append(l2Missing);
            il.Emit(OpCodes.Box, elemTypeEnum);
            il.Emit(OpCodes.Ldstr, " element missing for Element Identifier Id ");
            il.Emit(OpCodes.Ldloc, vId);
            il.Emit(OpCodes.Callvirt, mIdInt);
            il.Emit(OpCodes.Box, intType);
            il.Emit(OpCodes.Call, strConcatObj3);
            il.Emit(OpCodes.Call, logError);
            il.Emit(OpCodes.Newobj, nullRefCtor);
            il.Emit(OpCodes.Throw);

            il.Append(l2BadType);
            il.Emit(OpCodes.Throw);

            // Merge specials into allElems and dictById
            Instruction cpSpCond = il.Create(OpCodes.Ldloc, vI);
            Instruction cpSpBody = il.Create(OpCodes.Ldloc, vSpecs);
            il.Append(afterL2);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Br, cpSpCond);
            il.Append(cpSpBody);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, listElemItem);
            il.Emit(OpCodes.Stloc, vElem);
            il.Emit(OpCodes.Ldloc, vAll);
            il.Emit(OpCodes.Ldloc, vElem);
            il.Emit(OpCodes.Callvirt, listElemAdd);
            il.Emit(OpCodes.Ldloc, vDictId);
            il.Emit(OpCodes.Ldloc, vElem);
            il.Emit(OpCodes.Callvirt, mElemId);
            il.Emit(OpCodes.Ldloc, vElem);
            il.Emit(OpCodes.Callvirt, dictIdAdd);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);
            il.Append(cpSpCond);
            il.Emit(OpCodes.Ldloc, vSpecs);
            il.Emit(OpCodes.Callvirt, listElemCount);
            il.Emit(OpCodes.Blt, cpSpBody);

            // Store elements[], dictById, and new dictByScriptingName
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vAll);
            il.Emit(OpCodes.Callvirt, listElemToArray);
            il.Emit(OpCodes.Stfld, fCtElems);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vDictId);
            il.Emit(OpCodes.Stfld, fCtById);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, dictStrCtor);
            il.Emit(OpCodes.Stfld, fCtByName);

            // --- Loop 3: Populate elementsByScriptingName from IControllerTemplateElementIdentifier_Editor ---
            Instruction l3Cond = il.Create(OpCodes.Ldloc, vI);
            Instruction l3Body = il.Create(OpCodes.Ldarg_0);
            Instruction l3Next = il.Create(OpCodes.Ldloc, vI);
            Instruction kCond = il.Create(OpCodes.Ldloc, vK);
            Instruction kBody = il.Create(OpCodes.Ldloc, vK);
            Instruction kNext = il.Create(OpCodes.Ldloc, vK);
            Instruction kAlt = il.Create(OpCodes.Ldloc, vEd);
            Instruction kGotName = il.Create(OpCodes.Stloc, vSName);
            Instruction tryStart = il.Create(OpCodes.Ldarg_0);
            Instruction catchStart = il.Create(OpCodes.Pop);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Br, l3Cond);

            il.Append(l3Body);
            il.Emit(OpCodes.Ldfld, fCtElems);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, vElem);
            il.Emit(OpCodes.Ldloc, vMap);
            il.Emit(OpCodes.Ldloc, vElem);
            il.Emit(OpCodes.Callvirt, mElemId);
            il.Emit(OpCodes.Callvirt, mMapGetById);
            il.Emit(OpCodes.Isinst, iElemIdEdTd);
            il.Emit(OpCodes.Stloc, vEd);
            il.Emit(OpCodes.Ldloc, vEd);
            il.Emit(OpCodes.Brfalse, l3Next);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vK);
            il.Emit(OpCodes.Br, kCond);

            il.Append(kBody);
            il.Emit(OpCodes.Brtrue, kAlt);
            il.Emit(OpCodes.Ldloc, vEd);
            il.Emit(OpCodes.Callvirt, mEdSName);
            il.Emit(OpCodes.Br, kGotName);
            il.Append(kAlt);
            il.Emit(OpCodes.Callvirt, mEdAltSName);
            il.Append(kGotName);

            il.Emit(OpCodes.Ldloc, vSName);
            il.Emit(OpCodes.Call, strIsNullOrEmpty);
            il.Emit(OpCodes.Brtrue, kNext);

            il.Append(tryStart);
            il.Emit(OpCodes.Ldfld, fCtByName);
            il.Emit(OpCodes.Ldloc, vSName);
            il.Emit(OpCodes.Ldloc, vElem);
            il.Emit(OpCodes.Callvirt, dictStrAdd);
            il.Emit(OpCodes.Leave, kNext);

            il.Append(catchStart);
            il.Emit(OpCodes.Ldc_I4_5);
            il.Emit(OpCodes.Newarr, strType);
            il.Emit(OpCodes.Stloc, vMsgArr);
            il.Emit(OpCodes.Ldloc, vMsgArr); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldstr, "A duplicate Controller Template element scripting name ("); il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Ldloc, vMsgArr); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ldloc, vSName); il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Ldloc, vMsgArr); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Ldstr, ") was found in template "); il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Ldloc, vMsgArr); il.Emit(OpCodes.Ldc_I4_3); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fCtName); il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Ldloc, vMsgArr); il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.Ldstr, ". This element should be renamed to a unique name."); il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Ldloc, vMsgArr);
            il.Emit(OpCodes.Call, strConcatArr);
            il.Emit(OpCodes.Call, logError);
            il.Emit(OpCodes.Leave, kNext);

            il.Append(kNext);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vK);
            il.Append(kCond);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Blt, kBody);

            il.Append(l3Next);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);
            il.Append(l3Cond);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCtElems);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Blt, l3Body);

            // this.elementsReadOnly = new ReadOnlyCollection<IControllerTemplateElement>(this.elements);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCtElems);
            il.Emit(OpCodes.Newobj, rocCtor);
            il.Emit(OpCodes.Stfld, fCtRoc);
            il.Emit(OpCodes.Ret);

            ctCtor.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                CatchType = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary),
                TryStart = tryStart,
                TryEnd = catchStart,
                HandlerStart = catchStart,
                HandlerEnd = kNext,
            });

            changed.Add(ctCtor);
            count++;
        }

        log.Add(Tag + " repaired ControllerTemplate::.ctor and SpecialElementEntry::GetMapping (" + count + " methods)");
        return count;
    }

    // Repair Rewind float-to-int32 bitcast corruption in:
    //   1. Rewired.AxisCalibration::CreateDefaultHardwareCalibration(AxisCalibrationData)
    //   2. Rewired.CalibrationMap::.ctor(AxisCalibrationData[])
    // Rewind decompiled the float fields (deadZone, max) via ldloca + ldind.i4 + conv.r4,
    // turning 0.25f into 1048576000.0f (0x3E800000) and 1.0f into 1065353216.0f (0x3F800000),
    // which caused AxisCalibration.GetCalibratedValue to swallow all analog stick and trigger input.
    static int FixAxisCalibrationFloatBitcast(ModuleDefinition module, ISet<MethodDefinition> changed,
                                              List<string> log, List<string> errors)
    {
        TypeDefinition acTd = module.GetType("Rewired.AxisCalibration");
        TypeDefinition acDataTd = module.GetType("Rewired.AxisCalibrationData");
        TypeDefinition acInfoTd = module.GetType("Rewired.Data.Mapping.AxisCalibrationInfo");
        TypeDefinition cmTd = module.GetType("Rewired.CalibrationMap");
        if (acTd == null || acDataTd == null || acInfoTd == null || cmTd == null) return 0;

        int count = 0;

        // 1. Rewired.AxisCalibration::CreateDefaultHardwareCalibration(AxisCalibrationData)
        MethodDefinition createDef = acTd.Methods.FirstOrDefault(
            x => x.Name == "CreateDefaultHardwareCalibration" && x.HasBody &&
                 x.Parameters.Count == 1 && x.Parameters[0].ParameterType.FullName == "Rewired.AxisCalibrationData");
        FieldDefinition fHwCalibs = acTd.Fields.FirstOrDefault(f => f.Name == "_hardwareCalibrations");
        if (createDef != null && fHwCalibs != null)
        {
            MethodReference dictContainsKey = null;
            MethodReference dictStore = null;
            foreach (Instruction ins in createDef.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr == null) continue;
                if (mr.Name == "ContainsKey" && mr.Parameters.Count == 1)
                    dictContainsKey = mr;
                else if ((mr.Name == "set_Item" || mr.Name == "Add") && mr.Parameters.Count == 2)
                    dictStore = mr;
            }
            MethodDefinition infoCtor = acInfoTd.Methods.FirstOrDefault(x => x.IsConstructor && !x.IsStatic && x.Parameters.Count == 0);
            MethodDefinition setDeadZone = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_deadZone" && x.Parameters.Count == 1);
            MethodDefinition setZero = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_zero" && x.Parameters.Count == 1);
            MethodDefinition setMin = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_min" && x.Parameters.Count == 1);
            MethodDefinition setMax = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_max" && x.Parameters.Count == 1);
            MethodDefinition setInvert = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_invert" && x.Parameters.Count == 1);
            MethodDefinition setApplyRange = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_applyRangeCalibration" && x.Parameters.Count == 1);
            MethodDefinition setSens = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_sensitivity" && x.Parameters.Count == 1);
            MethodDefinition setSensType = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_sensitivityType" && x.Parameters.Count == 1);
            MethodDefinition setSensCurve = acInfoTd.Methods.FirstOrDefault(x => x.Name == "set_sensitivityCurve" && x.Parameters.Count == 1);

            FieldDefinition fDeadZone = acDataTd.Fields.FirstOrDefault(f => f.Name == "deadZone");
            FieldDefinition fZero = acDataTd.Fields.FirstOrDefault(f => f.Name == "zero");
            FieldDefinition fMin = acDataTd.Fields.FirstOrDefault(f => f.Name == "min");
            FieldDefinition fMax = acDataTd.Fields.FirstOrDefault(f => f.Name == "max");
            FieldDefinition fInvert = acDataTd.Fields.FirstOrDefault(f => f.Name == "invert");
            FieldDefinition fApplyRange = acDataTd.Fields.FirstOrDefault(f => f.Name == "applyRangeCalibration");
            FieldDefinition fSens = acDataTd.Fields.FirstOrDefault(f => f.Name == "sensitivity");
            FieldDefinition fSensType = acDataTd.Fields.FirstOrDefault(f => f.Name == "sensitivityType");
            FieldDefinition fSensCurve = acDataTd.Fields.FirstOrDefault(f => f.Name == "sensitivityCurve");

            if (dictContainsKey == null || dictStore == null || infoCtor == null ||
                setDeadZone == null || setZero == null || setMin == null || setMax == null ||
                setInvert == null || setApplyRange == null || setSens == null || setSensType == null || setSensCurve == null ||
                fDeadZone == null || fZero == null || fMin == null || fMax == null ||
                fInvert == null || fApplyRange == null || fSens == null || fSensType == null || fSensCurve == null)
            {
                errors.Add(Tag + ": AxisCalibration::CreateDefaultHardwareCalibration missing expected refs");
                return 0;
            }

            createDef.Body = new MethodBody(createDef) { InitLocals = true };
            var vInfo = new VariableDefinition(acInfoTd);
            createDef.Body.Variables.Add(vInfo);

            ILProcessor il = createDef.Body.GetILProcessor();
            Instruction retIns = il.Create(OpCodes.Ret);

            // if (this._hardwareCalibrations.ContainsKey(0)) return;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fHwCalibs);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, dictContainsKey);
            il.Emit(OpCodes.Brtrue, retIns);

            // var info = new AxisCalibrationInfo();
            il.Emit(OpCodes.Newobj, infoCtor);
            il.Emit(OpCodes.Stloc, vInfo);

            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fDeadZone); il.Emit(OpCodes.Callvirt, setDeadZone);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fZero); il.Emit(OpCodes.Callvirt, setZero);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fMin); il.Emit(OpCodes.Callvirt, setMin);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fMax); il.Emit(OpCodes.Callvirt, setMax);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fInvert); il.Emit(OpCodes.Callvirt, setInvert);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fApplyRange); il.Emit(OpCodes.Callvirt, setApplyRange);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fSens); il.Emit(OpCodes.Callvirt, setSens);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fSensType); il.Emit(OpCodes.Callvirt, setSensType);
            il.Emit(OpCodes.Ldloc, vInfo); il.Emit(OpCodes.Ldarga_S, createDef.Parameters[0]); il.Emit(OpCodes.Ldfld, fSensCurve); il.Emit(OpCodes.Callvirt, setSensCurve);

            // this._hardwareCalibrations[0] = info;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fHwCalibs);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, vInfo);
            il.Emit(OpCodes.Callvirt, dictStore);

            il.Append(retIns);
            changed.Add(createDef);
            count++;
        }

        // 2. Rewired.CalibrationMap::.ctor(AxisCalibrationData[])
        MethodDefinition cmDataCtor = cmTd.Methods.FirstOrDefault(
            x => x.IsConstructor && !x.IsStatic && x.HasBody && x.Parameters.Count == 1 &&
                 x.Parameters[0].ParameterType.IsArray &&
                 ((ArrayType)x.Parameters[0].ParameterType).ElementType.FullName == "Rewired.AxisCalibrationData");
        MethodDefinition cmBaseCtor = cmTd.Methods.FirstOrDefault(
            x => x.IsConstructor && !x.IsStatic && x.Parameters.Count == 0);
        MethodDefinition acDataCtor = acTd.Methods.FirstOrDefault(
            x => x.IsConstructor && !x.IsStatic && x.Parameters.Count == 1 &&
                 x.Parameters[0].ParameterType.FullName == "Rewired.AxisCalibrationData");
        FieldDefinition fAxes = cmTd.Fields.FirstOrDefault(f => f.Name == "yPmaEVkiAXCCzJsPBnVnFFukdZK");
        FieldDefinition fAxesRoc = cmTd.Fields.FirstOrDefault(f => f.Name == "SpKhRxcbUmWgLtjDyGbxjuPAtfGR");
        if (cmDataCtor != null && cmBaseCtor != null && acDataCtor != null && fAxes != null && fAxesRoc != null)
        {
            MethodReference rocCtor = null;
            foreach (Instruction ins in cmDataCtor.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.Name == ".ctor" && mr.DeclaringType.FullName.Contains("ReadOnlyCollection"))
                {
                    rocCtor = mr;
                    break;
                }
            }
            if (rocCtor == null)
            {
                errors.Add(Tag + ": CalibrationMap::.ctor(AxisCalibrationData[]) missing ReadOnlyCollection ctor ref");
                return count;
            }

            cmDataCtor.Body = new MethodBody(cmDataCtor) { InitLocals = true };
            var vLen = new VariableDefinition(module.TypeSystem.Int32);
            var vArr = new VariableDefinition(new ArrayType(acTd));
            var vI = new VariableDefinition(module.TypeSystem.Int32);
            cmDataCtor.Body.Variables.Add(vLen);
            cmDataCtor.Body.Variables.Add(vArr);
            cmDataCtor.Body.Variables.Add(vI);

            ILProcessor il = cmDataCtor.Body.GetILProcessor();
            Instruction nonNull = il.Create(OpCodes.Ldarg_1);
            Instruction loopBody = il.Create(OpCodes.Ldloc, vArr);
            Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
            Instruction wrapRoc = il.Create(OpCodes.Ldarg_0);

            // this();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, cmBaseCtor);

            // if (calibrationData == null) { this.axes = new AxisCalibration[0]; }
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, nonNull);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, acTd);
            il.Emit(OpCodes.Stfld, fAxes);
            il.Emit(OpCodes.Br, wrapRoc);

            // int len = calibrationData.Length; var arr = new AxisCalibration[len]; this.axes = arr;
            il.Append(nonNull);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, vLen);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Newarr, acTd);
            il.Emit(OpCodes.Stloc, vArr);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, vArr);
            il.Emit(OpCodes.Stfld, fAxes);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Br, loopCond);

            // arr[i] = new AxisCalibration(calibrationData[i]);
            il.Append(loopBody);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldelema, acDataTd);
            il.Emit(OpCodes.Ldobj, acDataTd);
            il.Emit(OpCodes.Newobj, acDataCtor);
            il.Emit(OpCodes.Stelem_Ref);

            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);

            il.Append(loopCond);
            il.Emit(OpCodes.Ldloc, vLen);
            il.Emit(OpCodes.Blt, loopBody);

            // this.axesReadOnly = new ReadOnlyCollection<AxisCalibration>(this.axes);
            il.Append(wrapRoc);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fAxes);
            il.Emit(OpCodes.Newobj, rocCtor);
            il.Emit(OpCodes.Stfld, fAxesRoc);
            il.Emit(OpCodes.Ret);

            changed.Add(cmDataCtor);
            count++;
        }

        if (count > 0)
            log.Add(Tag + " repaired AxisCalibration float bitcast corruption (" + count + " methods)");
        return count;
    }

    // Repair all remaining __Rewind gaps along the RebindMenu -> InputMapper -> ElementAssignment ->
    // ConflictChecking -> Event dispatch -> XML save/load -> LoadDefaultMaps call graph.
    static int FixInputMapperAndElementAssignmentGaps(
        ModuleDefinition module, ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int count = 0;

        // Helper: strip leading __Rewind::Note and dead `__native_0x180250F0C` catch Effect calls.
        Action<MethodDefinition> cleanDeadCatchEffect = m =>
        {
            if (m == null || !m.HasBody) return;
            bool touched = false;
            var insns = m.Body.Instructions;
            if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
            {
                var mr0 = insns[1].Operand as MethodReference;
                if (mr0 != null && mr0.DeclaringType.FullName == "__Rewind" && mr0.Name == "Note")
                {
                    insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                    insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                    touched = true;
                }
            }
            for (int i = 0; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Effect" &&
                    i > 0 && insns[i - 1].OpCode == OpCodes.Ldstr)
                {
                    string s = insns[i - 1].Operand as string;
                    if (s != null && s.Contains("__native_0x180250F0C"))
                    {
                        insns[i - 1].OpCode = OpCodes.Nop; insns[i - 1].Operand = null;
                        insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                        touched = true;
                    }
                }
            }
            if (touched) { changed.Add(m); count++; }
        };

        // 1. ControllerMap::CreateElementMap(ElementAssignment, out ActionElementMap) and
        //    ControllerMap::ReplaceElementMap(ElementAssignment, out ActionElementMap):
        //    Forward Mouse/Joystick/Custom to the recovered virtual explicit-parameter overloads
        //    (overridden by ControllerMapWithAxes for JoystickMap & MouseMap).
        TypeDefinition cmTd = module.GetType("Rewired.ControllerMap");
        TypeDefinition eaTd = module.GetType("Rewired.ElementAssignment");
        if (cmTd != null && eaTd != null)
        {
            FieldDefinition fEaType = eaTd.Fields.FirstOrDefault(f => f.Name == "type");
            FieldDefinition fEaMapId = eaTd.Fields.FirstOrDefault(f => f.Name == "elementMapId");
            FieldDefinition fEaElemId = eaTd.Fields.FirstOrDefault(f => f.Name == "elementIdentifierId");
            FieldDefinition fEaRange = eaTd.Fields.FirstOrDefault(f => f.Name == "axisRange");
            FieldDefinition fEaActionId = eaTd.Fields.FirstOrDefault(f => f.Name == "actionId");
            FieldDefinition fEaPole = eaTd.Fields.FirstOrDefault(f => f.Name == "axisContribution");
            FieldDefinition fEaInvert = eaTd.Fields.FirstOrDefault(f => f.Name == "invert");

            MethodDefinition mCreateEa = cmTd.Methods.FirstOrDefault(m =>
                m.Name == "CreateElementMap" && m.HasBody && m.Parameters.Count == 2 &&
                m.Parameters[0].ParameterType.FullName == "Rewired.ElementAssignment");
            MethodDefinition mCreateFull = cmTd.Methods.FirstOrDefault(m =>
                m.Name == "CreateElementMap" && m.Parameters.Count == 7 &&
                m.Parameters[3].ParameterType.FullName == "Rewired.ControllerElementType");

            if (mCreateEa != null && mCreateFull != null &&
                fEaType != null && fEaElemId != null && fEaRange != null &&
                fEaActionId != null && fEaPole != null && fEaInvert != null)
            {
                Repairs.Cleanup.LongBranches(mCreateEa.Body);
                var insns = mCreateEa.Body.Instructions;
                Instruction opCall = insns.FirstOrDefault(i =>
                    i.Operand is MethodReference &&
                    ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind" &&
                    ((MethodReference)i.Operand).Name == "Opaque");
                if (opCall != null && opCall.Previous != null && opCall.Previous.OpCode == OpCodes.Ldstr &&
                    opCall.Next != null && opCall.Next.Next != null && opCall.Next.Next.Next != null)
                {
                    // Replace: ldstr; call __Rewind::Opaque; stloc V4; ldloc V4; conv.u1
                    // with virtual call to CreateElementMap(actionId, pole, elemId, elemType, axisRange, invert, out result).
                    Instruction ldstr = opCall.Previous;
                    Instruction stV4 = opCall.Next;
                    Instruction ldV4 = stV4.Next;
                    Instruction convU1 = ldV4.Next;
                    ILProcessor il = mCreateEa.Body.GetILProcessor();

                    ldstr.OpCode = OpCodes.Ldarg_0; ldstr.Operand = null;
                    opCall.OpCode = OpCodes.Nop; opCall.Operand = null;
                    stV4.OpCode = OpCodes.Nop; stV4.Operand = null;
                    ldV4.OpCode = OpCodes.Nop; ldV4.Operand = null;
                    convU1.OpCode = OpCodes.Nop; convU1.Operand = null;

                    Instruction[] seq = {
                        il.Create(OpCodes.Ldarga_S, mCreateEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaActionId),
                        il.Create(OpCodes.Ldarga_S, mCreateEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaPole),
                        il.Create(OpCodes.Ldarga_S, mCreateEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaElemId),
                        il.Create(OpCodes.Ldarga_S, mCreateEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaType),
                        il.Create(OpCodes.Ldc_I4_2), // ElementAssignmentType.Button == 2 -> ControllerElementType.Button (1), else Axis (0)
                        il.Create(OpCodes.Ceq),
                        il.Create(OpCodes.Ldarga_S, mCreateEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaRange),
                        il.Create(OpCodes.Ldarga_S, mCreateEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaInvert),
                        il.Create(OpCodes.Ldarg_2),
                        il.Create(OpCodes.Callvirt, mCreateFull),
                    };
                    Instruction cur = ldstr;
                    foreach (Instruction s in seq) { il.InsertAfter(cur, s); cur = s; }

                    if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr &&
                        insns[1].Operand is MethodReference &&
                        ((MethodReference)insns[1].Operand).DeclaringType.FullName == "__Rewind")
                    {
                        insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                        insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                    }
                    changed.Add(mCreateEa);
                    count++;
                }
                else errors.Add(Tag + ": unexpected ControllerMap::CreateElementMap(ElementAssignment, out) layout");
            }
            else errors.Add(Tag + ": ControllerMap::CreateElementMap members missing");

            MethodDefinition mReplaceEa = cmTd.Methods.FirstOrDefault(m =>
                m.Name == "ReplaceElementMap" && m.HasBody && m.Parameters.Count == 2 &&
                m.Parameters[0].ParameterType.FullName == "Rewired.ElementAssignment");
            MethodDefinition mReplaceFull = cmTd.Methods.FirstOrDefault(m =>
                m.Name == "ReplaceElementMap" && m.Parameters.Count == 8 &&
                m.Parameters[4].ParameterType.FullName == "Rewired.ControllerElementType");

            if (mReplaceEa != null && mReplaceFull != null && fEaMapId != null)
            {
                Repairs.Cleanup.LongBranches(mReplaceEa.Body);
                var insns = mReplaceEa.Body.Instructions;
                Instruction opCall = insns.FirstOrDefault(i =>
                    i.Operand is MethodReference &&
                    ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind" &&
                    ((MethodReference)i.Operand).Name == "Opaque");
                if (opCall != null && opCall.Previous != null && opCall.Previous.OpCode == OpCodes.Ldstr &&
                    opCall.Next != null && opCall.Next.Next != null && opCall.Next.Next.Next != null)
                {
                    Instruction ldstr = opCall.Previous;
                    Instruction stV4 = opCall.Next;
                    Instruction ldV4 = stV4.Next;
                    Instruction convU1 = ldV4.Next;
                    ILProcessor il = mReplaceEa.Body.GetILProcessor();

                    ldstr.OpCode = OpCodes.Ldarg_0; ldstr.Operand = null;
                    opCall.OpCode = OpCodes.Nop; opCall.Operand = null;
                    stV4.OpCode = OpCodes.Nop; stV4.Operand = null;
                    ldV4.OpCode = OpCodes.Nop; ldV4.Operand = null;
                    convU1.OpCode = OpCodes.Nop; convU1.Operand = null;

                    Instruction[] seq = {
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaMapId),
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaActionId),
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaPole),
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaElemId),
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaType),
                        il.Create(OpCodes.Ldc_I4_2),
                        il.Create(OpCodes.Ceq),
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaRange),
                        il.Create(OpCodes.Ldarga_S, mReplaceEa.Parameters[0]),
                        il.Create(OpCodes.Ldfld, fEaInvert),
                        il.Create(OpCodes.Ldarg_2),
                        il.Create(OpCodes.Callvirt, mReplaceFull),
                    };
                    Instruction cur = ldstr;
                    foreach (Instruction s in seq) { il.InsertAfter(cur, s); cur = s; }

                    if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr &&
                        insns[1].Operand is MethodReference &&
                        ((MethodReference)insns[1].Operand).DeclaringType.FullName == "__Rewind")
                    {
                        insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                        insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                    }
                    changed.Add(mReplaceEa);
                    count++;
                }
                else errors.Add(Tag + ": unexpected ControllerMap::ReplaceElementMap(ElementAssignment, out) layout");
            }
            else errors.Add(Tag + ": ControllerMap::ReplaceElementMap members missing");

            // Clean dead catch effects in ControllerMap::ToXmlString(), CreateFromXml(), & FromXml helper.
            cleanDeadCatchEffect(cmTd.Methods.FirstOrDefault(m => m.Name == "ToXmlString" && m.Parameters.Count == 0 && m.HasBody));
            cleanDeadCatchEffect(cmTd.Methods.FirstOrDefault(m => m.Name == "CreateFromXml" && m.Parameters.Count == 2 && m.HasBody));
            cleanDeadCatchEffect(cmTd.Methods.FirstOrDefault(m => m.Name == "LJSVieGXGzMQkSLEWjnQAmDBDUsH" && m.Parameters.Count == 1 && m.HasBody));
        }

        // 1b. Clean dead catch effects in UnityTools::fFsVjOCtwCULbBWoNfXZscOksZf(),
        //     StringTools::ToGuid(string), and HardwareJoystickTemplateMap/Entry::get_JoystickGuid().
        TypeDefinition utTd = module.GetType("Rewired.Utils.UnityTools");
        if (utTd != null)
            cleanDeadCatchEffect(utTd.Methods.FirstOrDefault(m => m.Name == "fFsVjOCtwCULbBWoNfXZscOksZf" && m.HasBody));
        TypeDefinition stTd = module.GetType("Rewired.Utils.StringTools");
        if (stTd != null)
            cleanDeadCatchEffect(stTd.Methods.FirstOrDefault(m => m.Name == "ToGuid" && m.Parameters.Count == 1 && m.HasBody));
        TypeDefinition hjtmTd = module.GetType("Rewired.Data.Mapping.HardwareJoystickTemplateMap");
        TypeDefinition hjtmEntry = hjtmTd == null ? null : hjtmTd.NestedTypes.FirstOrDefault(t => t.Name == "Entry");
        if (hjtmEntry != null)
            cleanDeadCatchEffect(hjtmEntry.Methods.FirstOrDefault(m => m.Name == "get_JoystickGuid" && m.HasBody));

        // 1c. Repair ControllerMapSaveData::dSubCKSikOaufAaxCnPWeKqiPeHk<T>(Controller, ControllerMap):
        //     Forward to the non-generic overload and cast safely to T (eliminates __Rewind::Opaque/Reference).
        TypeDefinition cmsdTd = module.GetType("Rewired.ControllerMapSaveData");
        if (cmsdTd != null)
        {
            MethodDefinition mGen = cmsdTd.Methods.FirstOrDefault(m =>
                m.Name == "dSubCKSikOaufAaxCnPWeKqiPeHk" && m.HasBody && m.HasGenericParameters && m.Parameters.Count == 2);
            MethodDefinition mNonGen = cmsdTd.Methods.FirstOrDefault(m =>
                m.Name == "dSubCKSikOaufAaxCnPWeKqiPeHk" && !m.HasGenericParameters && m.Parameters.Count == 2);
            if (mGen != null && mNonGen != null)
            {
                GenericParameter tp = mGen.GenericParameters[0];
                mGen.Body = new MethodBody(mGen) { InitLocals = true };
                var vDef = new VariableDefinition(tp);
                mGen.Body.Variables.Add(vDef);
                ILProcessor il = mGen.Body.GetILProcessor();
                Instruction popDef = il.Create(OpCodes.Pop);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, mNonGen);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse, popDef);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Ret);
                il.Append(popDef);
                il.Emit(OpCodes.Ldloca, vDef);
                il.Emit(OpCodes.Initobj, tp);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Emit(OpCodes.Ret);
                changed.Add(mGen);
                count++;
            }
            else errors.Add(Tag + ": ControllerMapSaveData::dSubCKSikOaufAaxCnPWeKqiPeHk missing");
        }

        // 2. InputMapper event dispatch, Options delegate lookup, conflict checking, and Start catch.
        TypeDefinition imTd = module.GetType("Rewired.InputMapper");
        TypeDefinition imInner = imTd == null ? null : imTd.NestedTypes.FirstOrDefault(t => t.Name == "SztVohOGHJfxAZjDLxgsTkhJblNG");
        TypeDefinition imOpts = imTd == null ? null : imTd.NestedTypes.FirstOrDefault(t => t.Name == "Options");
        TypeDefinition safeAct1 = module.GetType("Rewired.Utils.SafeAction`1");
        TypeDefinition safeDelBase = module.GetType("Rewired.Utils.SafeDelegate");
        if (imTd != null && imInner != null && imOpts != null && safeAct1 != null && safeDelBase != null)
        {
            cleanDeadCatchEffect(imTd.Methods.FirstOrDefault(m =>
                m.Name == "qeDEyDaZsAupdNZCUOgsfUHyXvg" && m.Parameters.Count == 2 && m.HasBody));
            cleanDeadCatchEffect(imInner.Methods.FirstOrDefault(m =>
                m.Name == "EWNjBrFmSMAERAwZjigpJxZFcsL" && m.Parameters.Count == 1 && m.HasBody));

            // 2a. InputMapper inner::TOsmIyUnDbrAkvGgiejZqZWsQla<T>(eventType, data):
            //     if (dict.TryGetValue(eventType, out sd)) { var sa = sd as SafeAction<T>; if (sa != null) sa.Invoke(data); }
            MethodDefinition mDispatch = imInner.Methods.FirstOrDefault(m =>
                m.Name == "TOsmIyUnDbrAkvGgiejZqZWsQla" && m.HasBody && m.HasGenericParameters && m.Parameters.Count == 2);
            FieldDefinition fEvDict = imInner.Fields.FirstOrDefault(f => f.Name == "EolqjSEMIQCAaMZnTpWhdUKpDqz");
            if (mDispatch != null && fEvDict != null)
            {
                var dictGit = (GenericInstanceType)fEvDict.FieldType;
                if (dictGit.ElementType.GenericParameters.Count < 2)
                {
                    dictGit.ElementType.GenericParameters.Clear();
                    dictGit.ElementType.GenericParameters.Add(new GenericParameter("TKey", dictGit.ElementType));
                    dictGit.ElementType.GenericParameters.Add(new GenericParameter("TValue", dictGit.ElementType));
                }
                var tryGetRef = new MethodReference("TryGetValue", module.TypeSystem.Boolean, dictGit) { HasThis = true };
                tryGetRef.Parameters.Add(new ParameterDefinition(dictGit.ElementType.GenericParameters[0]));
                tryGetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(dictGit.ElementType.GenericParameters[1])));

                GenericParameter mTp = mDispatch.GenericParameters[0];
                var saGit = new GenericInstanceType(safeAct1);
                saGit.GenericArguments.Add(mTp);
                var saInvRef = new MethodReference("Invoke", module.TypeSystem.Void, saGit) { HasThis = true };
                saInvRef.Parameters.Add(new ParameterDefinition(safeAct1.GenericParameters[0]));

                mDispatch.Body = new MethodBody(mDispatch) { InitLocals = true };
                var vSd = new VariableDefinition(safeDelBase);
                var vSa = new VariableDefinition(saGit);
                mDispatch.Body.Variables.Add(vSd);
                mDispatch.Body.Variables.Add(vSa);
                ILProcessor il = mDispatch.Body.GetILProcessor();
                Instruction done = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fEvDict);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloca, vSd);
                il.Emit(OpCodes.Callvirt, tryGetRef);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldloc, vSd);
                il.Emit(OpCodes.Isinst, saGit);
                il.Emit(OpCodes.Stloc, vSa);
                il.Emit(OpCodes.Ldloc, vSa);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldloc, vSa);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, saInvRef);
                il.Append(done);
                changed.Add(mDispatch);
                count++;
            }
            else errors.Add(Tag + ": InputMapper event dispatch method/dict missing");

            // 2b. InputMapper/Options::GiKHMSCiUGoKjASphAZMVOQMgNX<T>(string key):
            //     return dict.TryGetValue(key, out sd) && sd is T ? (T)(object)sd : default(T);
            MethodDefinition mOptGet = imOpts.Methods.FirstOrDefault(m =>
                m.Name == "GiKHMSCiUGoKjASphAZMVOQMgNX" && m.HasBody && m.HasGenericParameters && m.Parameters.Count == 1);
            FieldDefinition fOptDict = imOpts.Fields.FirstOrDefault(f => f.Name == "ECMOFvQBpoMhjGrdgIWKnWiXLNu");
            if (mOptGet != null && fOptDict != null)
            {
                var dictGit = (GenericInstanceType)fOptDict.FieldType;
                if (dictGit.ElementType.GenericParameters.Count < 2)
                {
                    dictGit.ElementType.GenericParameters.Clear();
                    dictGit.ElementType.GenericParameters.Add(new GenericParameter("TKey", dictGit.ElementType));
                    dictGit.ElementType.GenericParameters.Add(new GenericParameter("TValue", dictGit.ElementType));
                }
                var tryGetRef = new MethodReference("TryGetValue", module.TypeSystem.Boolean, dictGit) { HasThis = true };
                tryGetRef.Parameters.Add(new ParameterDefinition(dictGit.ElementType.GenericParameters[0]));
                tryGetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(dictGit.ElementType.GenericParameters[1])));

                GenericParameter mTp = mOptGet.GenericParameters[0];
                mOptGet.Body = new MethodBody(mOptGet) { InitLocals = true };
                var vSd = new VariableDefinition(safeDelBase);
                var vDef = new VariableDefinition(mTp);
                mOptGet.Body.Variables.Add(vSd);
                mOptGet.Body.Variables.Add(vDef);
                ILProcessor il = mOptGet.Body.GetILProcessor();
                Instruction popDef = il.Create(OpCodes.Pop);
                Instruction retDef = il.Create(OpCodes.Ldloca, vDef);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fOptDict);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloca, vSd);
                il.Emit(OpCodes.Callvirt, tryGetRef);
                il.Emit(OpCodes.Brfalse, retDef);
                il.Emit(OpCodes.Ldloc, vSd);
                il.Emit(OpCodes.Isinst, mTp);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse, popDef);
                il.Emit(OpCodes.Unbox_Any, mTp);
                il.Emit(OpCodes.Ret);
                il.Append(popDef);
                il.Append(retDef);
                il.Emit(OpCodes.Initobj, mTp);
                il.Emit(OpCodes.Ldloc, vDef);
                il.Emit(OpCodes.Ret);
                changed.Add(mOptGet);
                count++;
            }
            else errors.Add(Tag + ": InputMapper/Options generic getter missing");

            // 2c. InputMapper inner::XpkDENiZdHeccPVzUpKDpojLqzB(ctx, ea, List<Player>):
            //     Clean protected-conflict check loop with standard try/finally Dispose.
            MethodDefinition mProt = imInner.Methods.FirstOrDefault(m =>
                m.Name == "XpkDENiZdHeccPVzUpKDpojLqzB" && m.HasBody && m.Parameters.Count == 3);
            MethodDefinition mBuildCheck = imInner.Methods.FirstOrDefault(m =>
                m.Name == "RzxBkvaLhbMFrGyZhLWijPMpjHUE" && m.Parameters.Count == 3);
            TypeDefinition cdTd = imInner.NestedTypes.FirstOrDefault(t => t.Name == "cdNJbuTSPXdvGUVYwnGxjYDbdAk");
            MethodDefinition cdGetPlayer = cdTd == null ? null : cdTd.Methods.FirstOrDefault(m => m.Name == "get_player");
            TypeDefinition playerTd = module.GetType("Rewired.Player");
            FieldDefinition fPControllers = playerTd == null ? null : playerTd.Fields.FirstOrDefault(f => f.Name == "controllers");
            TypeDefinition chTd = playerTd == null ? null : playerTd.NestedTypes.FirstOrDefault(t => t.Name == "ControllerHelper");
            FieldDefinition fChConflict = chTd == null ? null : chTd.Fields.FirstOrDefault(f => f.Name == "conflictChecking");
            TypeDefinition ccTd = chTd == null ? null : chTd.NestedTypes.FirstOrDefault(t => t.Name == "ConflictCheckingHelper");
            MethodDefinition mGetConflicts = ccTd == null ? null : ccTd.Methods.FirstOrDefault(m =>
                m.Name == "ElementAssignmentConflicts" && m.Parameters.Count == 1);
            TypeDefinition checkTd = module.GetType("Rewired.ElementAssignmentConflictCheck");
            TypeDefinition infoTd = module.GetType("Rewired.ElementAssignmentConflictInfo");
            MethodDefinition mIsUserAss = infoTd == null ? null : infoTd.Methods.FirstOrDefault(m => m.Name == "get_isUserAssignable");

            if (mProt != null && mBuildCheck != null && cdGetPlayer != null && fPControllers != null &&
                fChConflict != null && mGetConflicts != null && checkTd != null && infoTd != null && mIsUserAss != null)
            {
                var listPlayersGit = (GenericInstanceType)mProt.Parameters[2].ParameterType;
                if (listPlayersGit.ElementType.GenericParameters.Count < 1)
                    listPlayersGit.ElementType.GenericParameters.Add(new GenericParameter("T", listPlayersGit.ElementType));
                var listGetCount = new MethodReference("get_Count", module.TypeSystem.Int32, listPlayersGit) { HasThis = true };
                var listGetItem = new MethodReference("get_Item", listPlayersGit.ElementType.GenericParameters[0], listPlayersGit) { HasThis = true };
                listGetItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                var enumInfoGit = (GenericInstanceType)mGetConflicts.ReturnType;
                if (enumInfoGit.ElementType.GenericParameters.Count < 1)
                    enumInfoGit.ElementType.GenericParameters.Add(new GenericParameter("T", enumInfoGit.ElementType));
                var ienumTRef = new TypeReference("System.Collections.Generic", "IEnumerator`1", module, module.TypeSystem.CoreLibrary);
                ienumTRef.GenericParameters.Add(new GenericParameter("T", ienumTRef));
                var ienumInfoGit = new GenericInstanceType(ienumTRef);
                ienumInfoGit.GenericArguments.Add(infoTd);
                var ienumOpenGit = new GenericInstanceType(ienumTRef);
                ienumOpenGit.GenericArguments.Add(enumInfoGit.ElementType.GenericParameters[0]);
                var getEnumRef = new MethodReference("GetEnumerator", ienumOpenGit, enumInfoGit) { HasThis = true };
                var getCurRef = new MethodReference("get_Current", ienumTRef.GenericParameters[0], ienumInfoGit) { HasThis = true };

                var ienumBase = new TypeReference("System.Collections", "IEnumerator", module, module.TypeSystem.CoreLibrary);
                var moveNextRef = new MethodReference("MoveNext", module.TypeSystem.Boolean, ienumBase) { HasThis = true };
                var idispRef = new TypeReference("System", "IDisposable", module, module.TypeSystem.CoreLibrary);
                var disposeRef = new MethodReference("Dispose", module.TypeSystem.Void, idispRef) { HasThis = true };

                mProt.Body = new MethodBody(mProt) { InitLocals = true };
                var vCheck = new VariableDefinition(checkTd);
                var vIdx = new VariableDefinition(module.TypeSystem.Int32);
                var vEnum = new VariableDefinition(ienumInfoGit);
                var vInfo = new VariableDefinition(infoTd);
                var vFound = new VariableDefinition(module.TypeSystem.Boolean);
                mProt.Body.Variables.Add(vCheck);
                mProt.Body.Variables.Add(vIdx);
                mProt.Body.Variables.Add(vEnum);
                mProt.Body.Variables.Add(vInfo);
                mProt.Body.Variables.Add(vFound);

                ILProcessor il = mProt.Body.GetILProcessor();
                Instruction retFalse = il.Create(OpCodes.Ldc_I4_0);
                Instruction retTrue = il.Create(OpCodes.Ldc_I4_1);
                Instruction loopCond = il.Create(OpCodes.Ldloc, vIdx);
                Instruction loopBody = il.Create(OpCodes.Ldarg_2);
                Instruction tryStart = il.Create(OpCodes.Ldloc, vEnum);
                Instruction finStart = il.Create(OpCodes.Ldloc, vEnum);
                Instruction finEnd = il.Create(OpCodes.Endfinally);
                Instruction afterTry = il.Create(OpCodes.Ldloc, vFound);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse, retFalse);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, cdGetPlayer);
                il.Emit(OpCodes.Brfalse, retFalse);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Brfalse, retFalse);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, listGetCount);
                il.Emit(OpCodes.Brfalse, retFalse);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloca, vCheck);
                il.Emit(OpCodes.Call, mBuildCheck);
                il.Emit(OpCodes.Brfalse, retFalse);

                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vIdx);
                il.Emit(OpCodes.Br, loopCond);

                il.Append(loopBody);
                il.Emit(OpCodes.Ldloc, vIdx);
                il.Emit(OpCodes.Callvirt, listGetItem);
                il.Emit(OpCodes.Ldfld, fPControllers);
                il.Emit(OpCodes.Ldfld, fChConflict);
                il.Emit(OpCodes.Ldloc, vCheck);
                il.Emit(OpCodes.Callvirt, mGetConflicts);
                il.Emit(OpCodes.Callvirt, getEnumRef);
                il.Emit(OpCodes.Stloc, vEnum);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vFound);

                Instruction leaveNotFound = il.Create(OpCodes.Leave, afterTry);
                il.Append(tryStart);
                il.Emit(OpCodes.Callvirt, moveNextRef);
                il.Emit(OpCodes.Brfalse, leaveNotFound);
                il.Emit(OpCodes.Ldloc, vEnum);
                il.Emit(OpCodes.Callvirt, getCurRef);
                il.Emit(OpCodes.Stloc, vInfo);
                il.Emit(OpCodes.Ldloca, vInfo);
                il.Emit(OpCodes.Call, mIsUserAss);
                il.Emit(OpCodes.Brtrue, tryStart);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stloc, vFound);
                il.Emit(OpCodes.Leave, afterTry);
                il.Append(leaveNotFound);

                il.Append(finStart);
                il.Emit(OpCodes.Brfalse, finEnd);
                il.Emit(OpCodes.Ldloc, vEnum);
                il.Emit(OpCodes.Callvirt, disposeRef);
                il.Append(finEnd);

                il.Append(afterTry);
                il.Emit(OpCodes.Brtrue, retTrue);
                il.Emit(OpCodes.Ldloc, vIdx);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vIdx);

                il.Append(loopCond);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, listGetCount);
                il.Emit(OpCodes.Blt, loopBody);

                il.Append(retFalse);
                il.Emit(OpCodes.Ret);
                il.Append(retTrue);
                il.Emit(OpCodes.Ret);

                mProt.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
                {
                    TryStart = tryStart,
                    TryEnd = finStart,
                    HandlerStart = finStart,
                    HandlerEnd = afterTry,
                });
                changed.Add(mProt);
                count++;
            }
            else errors.Add(Tag + ": InputMapper protected-conflict check members missing");

            // 2d. InputMapper inner::pcsdTuLQXKzsYLGvQvqSbFfmZmG(ConflictResponse, ElementAssignment, bool):
            //     Strip IL2CPP static-cctor guard (__load1(6476906934L) / __store1(6476906934L, ...)).
            MethodDefinition mResolve = imInner.Methods.FirstOrDefault(m =>
                m.Name == "pcsdTuLQXKzsYLGvQvqSbFfmZmG" && m.HasBody && m.Parameters.Count == 3);
            if (mResolve != null)
            {
                var insns = mResolve.Body.Instructions;
                bool touched = false;
                if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr &&
                    insns[1].Operand is MethodReference &&
                    ((MethodReference)insns[1].Operand).DeclaringType.FullName == "__Rewind")
                {
                    insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                    insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                    touched = true;
                }
                for (int i = 0; i < insns.Count; i++)
                {
                    var mr = insns[i].Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "__Rewind" && i > 0 && insns[i - 1].OpCode == OpCodes.Ldstr)
                    {
                        if (mr.Name == "Opaque")
                        {
                            // Replace __load1(cctorGuard) with ldc.i4.1 (already initialized in managed IL).
                            insns[i - 1].OpCode = OpCodes.Nop; insns[i - 1].Operand = null;
                            insns[i].OpCode = OpCodes.Ldc_I4_1; insns[i].Operand = null;
                            touched = true;
                        }
                        else if (mr.Name == "Effect")
                        {
                            insns[i - 1].OpCode = OpCodes.Nop; insns[i - 1].Operand = null;
                            insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                            touched = true;
                        }
                    }
                }
                if (touched) { changed.Add(mResolve); count++; }
            }
        }
        else errors.Add(Tag + ": InputMapper repair types missing");

        // 3. MapHelper::IyYJJiFPAnZTNWPRiDefewTVuHy(bool) [LoadDefaultMaps(Joystick)] and
        //    MapHelper::GHiqPMJzcnaBFvJmxqUMIGdPZNN(bool) [LoadDefaultMaps(Custom)]:
        //    Replace raw offset-16/offset-24 __Rewind::Opaque loads on V1 (WQWbJCElJYMFHmDPJJzrCSpAhMk)
        //    with typed interface calls get_controller() / get_mapSet() + castclass.
        TypeDefinition pTd = module.GetType("Rewired.Player");
        TypeDefinition pCh = pTd == null ? null : pTd.NestedTypes.FirstOrDefault(t => t.Name == "ControllerHelper");
        TypeDefinition pMh = pCh == null ? null : pCh.NestedTypes.FirstOrDefault(t => t.Name == "MapHelper");
        TypeDefinition entryIface = pCh == null ? null : pCh.NestedTypes.FirstOrDefault(t => t.Name == "WQWbJCElJYMFHmDPJJzrCSpAhMk");
        MethodDefinition getEntryCtrl = entryIface == null ? null : entryIface.Methods.FirstOrDefault(m => m.Name == "get_controller");
        MethodDefinition getEntryMapSet = entryIface == null ? null : entryIface.Methods.FirstOrDefault(m => m.Name == "get_mapSet");
        if (pMh != null && getEntryCtrl != null && getEntryMapSet != null)
        {
            foreach (string mName in new[] { "IyYJJiFPAnZTNWPRiDefewTVuHy", "GHiqPMJzcnaBFvJmxqUMIGdPZNN" })
            {
                MethodDefinition mDef = pMh.Methods.FirstOrDefault(m => m.Name == mName && m.HasBody && m.Parameters.Count == 1);
                if (mDef == null) continue;
                Repairs.Cleanup.LongBranches(mDef.Body);
                var insns = mDef.Body.Instructions;
                ILProcessor il = mDef.Body.GetILProcessor();
                bool touched = false;
                if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr &&
                    insns[1].Operand is MethodReference &&
                    ((MethodReference)insns[1].Operand).DeclaringType.FullName == "__Rewind")
                {
                    insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                    insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                    touched = true;
                }
                for (int i = 0; i < insns.Count; i++)
                {
                    var gim = insns[i].Operand as GenericInstanceMethod;
                    if (gim != null && gim.DeclaringType.FullName == "__Rewind" && gim.Name == "Opaque" &&
                        i > 0 && insns[i - 1].OpCode == OpCodes.Ldstr)
                    {
                        string s = insns[i - 1].Operand as string;
                        TypeReference targetType = gim.GenericArguments[0];
                        MethodReference getter = (s != null && s.Contains("+ 16L")) ? (MethodReference)getEntryCtrl : getEntryMapSet;
                        Instruction ldstr = insns[i - 1];
                        Instruction callOp = insns[i];
                        ldstr.OpCode = OpCodes.Ldloc_1; ldstr.Operand = null;
                        callOp.OpCode = OpCodes.Callvirt; callOp.Operand = getter;
                        il.InsertAfter(callOp, il.Create(OpCodes.Castclass, targetType));
                        touched = true;
                    }
                }
                if (touched) { changed.Add(mDef); count++; }
            }
        }

        // 4. ControllerMapLayoutManager::Apply(): clean catch(Exception) block so V78 is passed directly
        //    to ReInput::HandleExternalInterfaceException without __store8/__load8/__native_0x180250F0C.
        TypeDefinition clmTd = module.GetType("Rewired.ControllerMapLayoutManager");
        MethodDefinition clmApply = clmTd == null ? null : clmTd.Methods.FirstOrDefault(m => m.Name == "Apply" && m.HasBody);
        if (clmApply != null)
        {
            Repairs.Cleanup.LongBranches(clmApply.Body);
            var insns = clmApply.Body.Instructions;
            bool touched = false;
            if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr &&
                insns[1].Operand is MethodReference &&
                ((MethodReference)insns[1].Operand).DeclaringType.FullName == "__Rewind")
            {
                insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
                touched = true;
            }
            // Locate catch(Exception) handler containing HandleExternalInterfaceException.
            ExceptionHandler targetEh = clmApply.Body.ExceptionHandlers.FirstOrDefault(h =>
                h.HandlerType == ExceptionHandlerType.Catch && h.HandlerStart != null &&
                insns.Skip(insns.IndexOf(h.HandlerStart))
                     .Take((h.HandlerEnd != null ? insns.IndexOf(h.HandlerEnd) : insns.Count) - insns.IndexOf(h.HandlerStart))
                     .Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "HandleExternalInterfaceException"));
            if (targetEh != null)
            {
                int hs = insns.IndexOf(targetEh.HandlerStart);
                int he = targetEh.HandlerEnd != null ? insns.IndexOf(targetEh.HandlerEnd) : insns.Count;
                VariableDefinition exVar = insns[hs].Operand as VariableDefinition;
                if (exVar != null)
                {
                    for (int i = hs + 1; i < he; i++)
                    {
                        var mr = insns[i].Operand as MethodReference;
                        if (mr != null && mr.DeclaringType.FullName == "__Rewind")
                        {
                            if (mr.Name == "Reference" && i > hs && insns[i - 1].OpCode == OpCodes.Ldloc_S)
                            {
                                // Replace `ldloc V89; call __Rewind::Reference<Exception>` with `ldloc exVar; nop`.
                                insns[i - 1].OpCode = OpCodes.Ldloc; insns[i - 1].Operand = exVar;
                                insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                                touched = true;
                            }
                            else if (mr.Name == "Opaque" && i > hs && insns[i - 1].OpCode == OpCodes.Ldstr)
                            {
                                insns[i - 1].OpCode = OpCodes.Nop; insns[i - 1].Operand = null;
                                insns[i].OpCode = OpCodes.Ldc_I8; insns[i].Operand = 0L;
                                touched = true;
                            }
                            else if (mr.Name == "Effect" && i > hs && insns[i - 1].OpCode == OpCodes.Ldstr)
                            {
                                insns[i - 1].OpCode = OpCodes.Nop; insns[i - 1].Operand = null;
                                insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                                touched = true;
                            }
                        }
                    }
                }
            }
            if (touched) { changed.Add(clmApply); count++; }
        }

        // 5. Replace private List<Joystick>._items field reads in CoreInputManager::fGMmHSHYgPAkSreDicGEeDjjWIkk(int, enum)
        //    with public List<Joystick>::get_Item(int) so ControllerType.Joystick lookup is verifiable on CLR and dn2cpp.
        TypeDefinition coreTd = module.GetType("rPqDGiaNrBrSNDKPFWLaHekLakh");
        MethodDefinition findJoy = coreTd == null ? null : coreTd.Methods.FirstOrDefault(m =>
            m.Name == "fGMmHSHYgPAkSreDicGEeDjjWIkk" && m.HasBody && m.Parameters.Count == 2 &&
            m.Parameters[0].ParameterType.FullName == "System.Int32");
        if (findJoy != null)
        {
            var insns = findJoy.Body.Instructions;
            bool touched = false;
            for (int i = 0; i + 2 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldfld && insns[i].Operand is FieldReference)
                {
                    var fr = (FieldReference)insns[i].Operand;
                    var listGit = fr.DeclaringType as GenericInstanceType;
                    if (fr.Name == "_items" && listGit != null &&
                        listGit.ElementType.FullName == "System.Collections.Generic.List`1" &&
                        (insns[i + 2].OpCode == OpCodes.Ldelem_Any || insns[i + 2].OpCode == OpCodes.Ldelem_Ref))
                    {
                        if (listGit.ElementType.GenericParameters.Count < 1)
                            listGit.ElementType.GenericParameters.Add(new GenericParameter("T", listGit.ElementType));
                        var getItem = new MethodReference("get_Item", listGit.ElementType.GenericParameters[0], listGit) { HasThis = true };
                        getItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                        insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                        insns[i + 2].OpCode = OpCodes.Callvirt; insns[i + 2].Operand = getItem;
                        touched = true;
                    }
                }
            }
            if (touched) { changed.Add(findJoy); count++; }
        }

        log.Add(Tag + " repaired InputMapper / ElementAssignment / LoadDefaultMaps / LayoutManager (" + count + " methods)");
        return count;
    }

}
