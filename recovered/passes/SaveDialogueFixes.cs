// Repair live Assembly-CSharp Rewind gaps identified by the scene-reachability sweep:
// - SProgress::DeleteSlot / SaveSlotToFile / LoadSavedDataFile (inlined interface dispatch & cctor-init guards)
// - BlackSleekGuiSubs::multiplyRichText (Regex Match.Groups virtual dispatch & Capture.Index)
// - DialogueriTween::RetrieveArgs & ConflictCheck (dead catch guard & finally continuation)
// - FogVolume::CreateMaterial & Rewired UserDataStore_PlayerPrefs (dead catch guard)
// - postVHSPro::buildCurves (2D float[,] curvesData indexing & texCurves population)
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using IL = Mono.Cecil.Cil.Instruction;

static class SaveDialogueFixes
{
    const string Tag = "SAVEDLG";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        if (module.Assembly.Name.Name != "Assembly-CSharp") return 0;
        int changed = 0;

        Action<string, string, Func<MethodDefinition, bool>> repair = (owner, name, apply) =>
        {
            var type = module.GetType(owner);
            var method = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == name && m.HasBody);
            string key = owner + "::" + name;
            if (method == null || !apply(method))
            {
                errors.Add(Tag + ": unexpected recovery in " + key);
                return;
            }
            Repairs.Cleanup.RemoveNotes(method);
            if (method.Body.Instructions.Any(i => IsRewind(i)))
            {
                errors.Add(Tag + ": remaining Rewind marker in " + method.FullName);
                return;
            }
            string stackErr = Repairs.StackCheck.Check(method);
            if (stackErr != null)
            {
                errors.Add(Tag + ": " + method.FullName + ": " + stackErr);
                return;
            }
            log.Add(Tag + " restored " + method.FullName);
            ++changed;
        };

        repair("SProgress", "DeleteSlot", RepairInterfaceDispatchLoop);
        repair("SProgress", "LoadSavedDataFile", RepairInterfaceDispatchLoop);
        repair("SProgress", "SaveSlotToFile", RepairSaveSlotCctorGuards);
        repair("BlackSleekGuiSubs", "multiplyRichText", RepairMultiplyRichText);
        repair("DialogueriTween", "RetrieveArgs", m => RemoveDeadCatchGuards(m, 4));
        repair("DialogueriTween", "ConflictCheck", RepairConflictCheck);
        repair("FogVolume", "CreateMaterial", m => RemoveDeadCatchGuards(m, 1));
        repair("Rewired.Data.UserDataStore_PlayerPrefs", "LoadControllerAssignmentsNow", m => RemoveDeadCatchGuards(m, 1));
        repair("Rewired.Data.UserDataStore_PlayerPrefs", "LoadKeyboardAndMouseAssignmentsNow", m => RemoveDeadCatchGuards(m, 1));
        repair("Rewired.Data.UserDataStore_PlayerPrefs", "LoadControllerAssignmentData", m => RemoveDeadCatchGuards(m, 1));
        repair("Rewired.Data.UserDataStore_PlayerPrefs", "SaveControllerAssignments", m => RemoveDeadCatchGuards(m, 1));
        repair("postVHSPro", "buildCurves", RepairPostVhsBuildCurves);

        return changed;
    }

    static bool IsRewind(IL i, string name = null)
    {
        var mr = i == null ? null : i.Operand as MethodReference;
        return mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind" &&
               (name == null || mr.Name == name);
    }

    static bool Uses(IL i, string type, string name)
    {
        var mr = i == null ? null : i.Operand as MemberReference;
        return mr != null && mr.Name == name && mr.DeclaringType != null &&
               mr.DeclaringType.FullName == type;
    }

    static void Replace(MethodBody body, IL first, IL last, params IL[] replacement)
    {
        Repairs.Edit.ReplaceRange(body, body.Instructions.IndexOf(first), body.Instructions.IndexOf(last),
                                  replacement, body.Method.FullName);
    }

    // SProgress::DeleteSlot and LoadSavedDataFile contain an inlined IL2CPP interface-offset
    // lookup loop right before the direct managed callvirt ISaveSystemWorker::FileDelete / FileReadText.
    // Jump directly to the existing managed callvirt and prune the dead loop and indirect call.
    static bool RepairInterfaceDispatchLoop(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var undef = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr &&
            (string)i.Operand == "__undefined()" && IsRewind(i.Next, "Opaque") &&
            Convert.ToString(i.Next.Operand) == "T __Rewind::Opaque<System.Int16>(System.String)");
        var callvirt = code.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt &&
            (Uses(i, "PlatformManagement.ISaveSystemWorker", "FileDelete") ||
             Uses(i, "PlatformManagement.ISaveSystemWorker", "FileReadText")));
        if (undef == null || callvirt == null) return false;
        // The fallback block starts two loads before callvirt (worker, path) and has a leading nop.
        IL target = callvirt.Previous == null ? null : callvirt.Previous.Previous;
        if (target == null || (target.OpCode != OpCodes.Ldloc_1 && target.OpCode != OpCodes.Ldloc_S))
            return false;
        if (target.Previous != null && target.Previous.OpCode == OpCodes.Nop)
            target = target.Previous;

        Repairs.Cleanup.LongBranches(body);
        undef.OpCode = OpCodes.Br;
        undef.Operand = target;
        // Nop the Opaque call right after the unconditional branch so RemoveUnreachable cleans the rest.
        undef.Next.OpCode = OpCodes.Nop;
        undef.Next.Operand = null;
        Repairs.Cleanup.RemoveUnreachable(method);
        return true;
    }

    // SProgress::SaveSlotToFile has two dead IL2CPP runtime_class_init checks (`(__undefined() & 4) == 0`)
    // where both branches assign the same message local before calling Debugs::Log.
    static bool RepairSaveSlotCctorGuards(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var sites = code.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "__undefined()" &&
            IsRewind(i.Next, "Opaque") &&
            Convert.ToString(i.Next.Operand) == "T __Rewind::Opaque<System.Byte>(System.String)").ToArray();
        if (sites.Length != 2) return false;

        Repairs.Cleanup.LongBranches(body);
        foreach (var site in sites)
        {
            int idx = code.IndexOf(site);
            if (idx + 7 >= code.Count ||
                code[idx + 2].OpCode != OpCodes.Ldc_I4_4 ||
                code[idx + 3].OpCode != OpCodes.And ||
                code[idx + 4].OpCode != OpCodes.Conv_U1 ||
                code[idx + 5].OpCode != OpCodes.Ldc_I4_0 ||
                code[idx + 6].OpCode != OpCodes.Ceq ||
                code[idx + 7].OpCode != OpCodes.Brtrue)
                return false;
            // Always take the direct-assign branch (brtrue target -> stloc V13; br Debugs::Log).
            var target = (IL)code[idx + 7].Operand;
            Replace(body, code[idx], code[idx + 7], IL.Create(OpCodes.Br, target));
        }
        Repairs.Cleanup.RemoveUnreachable(method);
        return true;
    }

    // BlackSleekGuiSubs::multiplyRichText iterates Regex.Matches(...) and lost Match.get_Groups()
    // (virtual slot 5 on Match) and Capture.get_Index() (+24 bytes).
    static bool RepairMultiplyRichText(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        var getItem = code.Where(i => Uses(i, "System.Text.RegularExpressions.GroupCollection", "get_Item")).ToArray();
        var loads = code.Where(i => i.OpCode == OpCodes.Ldstr &&
            ((string)i.Operand).StartsWith("__load4(__address(__reference_arithmetic((t24 + 24L))))", StringComparison.Ordinal)).ToArray();
        var curCall = code.FirstOrDefault(i => Uses(i, "System.Collections.IEnumerator", "get_Current"));
        if (getItem.Length != 3 || loads.Length != 2 || curCall == null) return false;

        var groupCollType = getItem[0].Operand is MethodReference
            ? ((MethodReference)getItem[0].Operand).DeclaringType : null;
        if (groupCollType == null) return false;
        var regexScope = groupCollType.Scope;
        var matchType = new TypeReference("System.Text.RegularExpressions", "Match", method.Module, regexScope);
        var captureType = new TypeReference("System.Text.RegularExpressions", "Capture", method.Module, regexScope);
        var getGroups = new MethodReference("get_Groups", groupCollType, matchType) { HasThis = true };
        var getIndex = new MethodReference("get_Index", method.Module.TypeSystem.Int32, captureType) { HasThis = true };

        var matchVar = new VariableDefinition(matchType);
        body.Variables.Add(matchVar);

        Repairs.Cleanup.LongBranches(body);

        // Store (Match)enumerator.Current right after get_Current().
        // Original: callvirt get_Current; stloc V11; ldc.i4.0; ldc.i4.0; ceq; brfalse ...; stloc V12
        var firstIndirect = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr &&
            ((string)i.Operand).StartsWith("__call_indirect(__vtable()", StringComparison.Ordinal));
        if (firstIndirect == null) return false;
        Replace(body, curCall.Next, firstIndirect.Previous,
                IL.Create(OpCodes.Castclass, matchType),
                IL.Create(OpCodes.Stloc, matchVar));

        // Replace each pair (__call_indirect -> stloc; ldstr "__receiver(...)" -> Opaque<GroupCollection>)
        // with: ldloc matchVar; callvirt Match::get_Groups().
        foreach (var gi in getItem)
        {
            int gIdx = code.IndexOf(gi);
            // Expect: [gIdx-6]: ldstr __call_indirect; [gIdx-5]: Opaque<Int64>; [gIdx-4]: stloc;
            //         [gIdx-3]: ldstr __receiver; [gIdx-2]: Opaque<GroupCollection>; [gIdx-1]: ldc.i4.{0,1,2}; [gIdx]: get_Item
            if (gIdx < 6 ||
                code[gIdx - 6].OpCode != OpCodes.Ldstr ||
                !((string)code[gIdx - 6].Operand).StartsWith("__call_indirect(", StringComparison.Ordinal) ||
                code[gIdx - 3].OpCode != OpCodes.Ldstr ||
                !((string)code[gIdx - 3].Operand).StartsWith("__receiver(", StringComparison.Ordinal) ||
                !IsRewind(code[gIdx - 2], "Opaque"))
                return false;
            Replace(body, code[gIdx - 6], code[gIdx - 2],
                    IL.Create(OpCodes.Ldloc, matchVar),
                    IL.Create(OpCodes.Callvirt, getGroups));
        }

        // Replace both Capture.Index loads: ldstr "__load4(...+24L...)"; Opaque<Int32> -> ldloc matchVar; callvirt Capture::get_Index()
        foreach (var ld in loads)
        {
            if (!IsRewind(ld.Next, "Opaque")) return false;
            Replace(body, ld, ld.Next,
                    IL.Create(OpCodes.Ldloc, matchVar),
                    IL.Create(OpCodes.Callvirt, getIndex));
        }
        return true;
    }

    // In IL2CPP empty catch(Exception) blocks, Rewind emits:
    //   stloc ex; nop; ldloc ex; isinst System.Object; ldnull; ceq; ldc.i4.0; ceq; ldc.i4.0; ceq; brtrue dead; ...
    //   dead: nop; ldstr "__native_0x180250F0C(__frame(), 6474740448L)"; call __Rewind::Effect
    // Inside a System.Exception catch handler, `ex is object` is always true, so the 0x180250F0C branch is unreachable.
    static bool RemoveDeadCatchGuards(MethodDefinition method, int expectedCount)
    {
        var body = method.Body;
        var code = body.Instructions;
        var effects = code.Where(i => i.OpCode == OpCodes.Ldstr &&
            (string)i.Operand == "__native_0x180250F0C(__frame(), 6474740448L)" &&
            IsRewind(i.Next, "Effect")).ToArray();
        if (effects.Length != expectedCount) return false;

        Repairs.Cleanup.LongBranches(body);
        foreach (var eff in effects)
        {
            // Verify eff lies inside an Exception catch handler
            int effIdx = code.IndexOf(eff);
            bool inCatch = body.ExceptionHandlers.Any(h =>
                h.HandlerType == ExceptionHandlerType.Catch &&
                code.IndexOf(h.HandlerStart) <= effIdx &&
                (h.HandlerEnd == null || effIdx < code.IndexOf(h.HandlerEnd)));
            if (!inCatch) return false;

            // Replace the unreachable native call with rethrow (or nop if it falls through to leave).
            // Verify whether there is an `isinst System.Object` guard jumping to eff (or eff.Previous nop).
            IL target = eff.Previous != null && eff.Previous.OpCode == OpCodes.Nop ? eff.Previous : eff;
            var guard = code.FirstOrDefault(i => i.OpCode == OpCodes.Brtrue &&
                (i.Operand == target || i.Operand == eff));
            if (guard == null) return false;
            int gIdx = code.IndexOf(guard);
            if (gIdx < 8 || code[gIdx - 7].OpCode != OpCodes.Isinst ||
                Convert.ToString(code[gIdx - 7].Operand) != "System.Object")
                return false;

            // Fold the always-false `brtrue dead` to nop-chain so the dead block becomes unreachable.
            Replace(body, code[gIdx - 8], guard);
        }
        Repairs.Cleanup.RemoveUnreachable(method);
        return true;
    }

    // DialogueriTween::ConflictCheck iterates tweenArguments (IDictionaryEnumerator) inside a try/finally
    // with two early `return;` exits (continuation 315) and one loop-completion exit (continuation 296 -> this.Dispose()).
    static bool RepairConflictCheck(MethodDefinition method)
    {
        var body = method.Body;
        var code = body.Instructions;
        if (body.ExceptionHandlers.Count != 1) return false;
        var handler = body.ExceptionHandlers[0];
        if (handler.HandlerType != ExceptionHandlerType.Catch) return false;

        var stores = code.Where(i => i.OpCode == OpCodes.Ldstr &&
            ((string)i.Operand).StartsWith("__store4(__address((__address((__frame()", StringComparison.Ordinal) &&
            IsRewind(i.Next, "Effect")).ToArray();
        var load = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr &&
            ((string)i.Operand).StartsWith("__load4(__address((__address((__frame()", StringComparison.Ordinal) &&
            IsRewind(i.Next, "Opaque"));
        var disp = code.FirstOrDefault(i => Uses(i, "System.IDisposable", "Dispose"));
        var getEnum = code.FirstOrDefault(i => Uses(i, "System.Collections.Hashtable", "GetEnumerator"));
        var selfDispose = code.LastOrDefault(i => Uses(i, "DialogueriTween", "Dispose") &&
            i.Previous != null && i.Previous.OpCode == OpCodes.Ldarg_0);
        if (stores.Length != 3 || load == null || disp == null || getEnum == null || selfDispose == null)
            return false;

        var enumVar = getEnum.Next.Operand as VariableDefinition;
        if (enumVar == null || enumVar.VariableType.FullName != "System.Collections.IDictionaryEnumerator")
            return false;
        var dispVar = new VariableDefinition(method.Module.ImportReference(typeof(IDisposable)));
        body.Variables.Add(dispVar);

        // Find the `ret` target for continuation 315 (IL_02ec) and the post-loop `this.Dispose()` (IL_02be).
        var retJump = code.Skip(code.IndexOf(load)).FirstOrDefault(i =>
            (i.OpCode == OpCodes.Brtrue || i.OpCode == OpCodes.Brtrue_S) &&
            i.Previous.OpCode == OpCodes.Ceq &&
            i.Previous.Previous.OpCode == OpCodes.Ldc_I4 && Equals(i.Previous.Previous.Operand, 315));
        if (retJump == null) return false;
        var retTarget = (IL)retJump.Operand;
        var selfDisposeStart = selfDispose.Previous; // ldarg.0; callvirt DialogueriTween::Dispose()

        // Find the three leaves:
        // 1) MoveNext() == false -> leave to IL_022f (which stored 296)
        // 2) First early exit (stored 315) -> leave to IL_0221
        // 3) Second early exit (stored 315) -> leave to IL_024f
        var moveNext = code.FirstOrDefault(i => Uses(i, "System.Collections.IEnumerator", "MoveNext"));
        if (moveNext == null) return false;
        var loopEndLeave = code.Skip(code.IndexOf(moveNext)).Take(6)
            .FirstOrDefault(i => i.OpCode == OpCodes.Leave || i.OpCode == OpCodes.Leave_S);
        if (loopEndLeave == null) return false;

        Repairs.Cleanup.LongBranches(body);

        // Redirect normal loop exit directly to selfDisposeStart (leaving the try -> runs finally -> this.Dispose()).
        loopEndLeave.OpCode = OpCodes.Leave;
        loopEndLeave.Operand = selfDisposeStart;

        // Redirect the two early returns (stores[0] and stores[1], which both store 315) to leave directly to retTarget.
        for (int k = 0; k < 2; ++k)
        {
            if (!((string)stores[k].Operand).EndsWith(", 315)", StringComparison.Ordinal)) return false;
            var leave = code.Skip(code.IndexOf(stores[k])).Take(15)
                .FirstOrDefault(i => i.OpCode == OpCodes.Leave || i.OpCode == OpCodes.Leave_S);
            if (leave == null) return false;
            Replace(body, stores[k], leave, IL.Create(OpCodes.Leave, retTarget));
        }

        // Convert Catch handler to Finally:
        //   var d = enumVar as IDisposable; if (d != null) d.Dispose(); endfinally;
        handler.HandlerType = ExceptionHandlerType.Finally;
        handler.CatchType = null;
        int hStart = code.IndexOf(handler.HandlerStart);
        int hEnd = code.IndexOf(handler.HandlerEnd);
        var skipDispose = IL.Create(OpCodes.Endfinally);
        var idispType = ((MethodReference)disp.Operand).DeclaringType;
        var finallyCode = new[] {
            IL.Create(OpCodes.Ldloc, enumVar),
            IL.Create(OpCodes.Isinst, idispType),
            IL.Create(OpCodes.Stloc, dispVar),
            IL.Create(OpCodes.Ldloc, dispVar),
            IL.Create(OpCodes.Brfalse, skipDispose),
            IL.Create(OpCodes.Ldloc, dispVar),
            IL.Create(OpCodes.Callvirt, (MethodReference)disp.Operand),
            skipDispose,
        };
        Repairs.Edit.ReplaceRange(body, hStart, hEnd - 1, finallyCode, method.FullName);
        handler.HandlerStart = code[hStart];
        handler.HandlerEnd = code[hStart + finallyCode.Length];

        // Replace post-finally continuation dispatch (between HandlerEnd and selfDisposeStart) with unreachable nop
        // so RemoveUnreachable cleans up the dead 296/315 dispatch block.
        // Also ensure selfDisposeStart's V6/V8 post-finally locals aren't uninitialized (V6 = null, V8 = 0).
        // Look at IL_02c4: ldloc V6; stloc V9; ldloc V8; stloc V10 -> those are just outer-loop dead state copies.
        int afterFinally = code.IndexOf(handler.HandlerEnd);
        int beforeSelf = code.IndexOf(selfDisposeStart);
        if (afterFinally >= beforeSelf) return false;
        // Branch over dead continuation dispatch? No, nobody falls through to afterFinally because every exit leaves to
        // retTarget or selfDisposeStart! RemoveUnreachable will drop [afterFinally..beforeSelf-1] cleanly.
        Repairs.Cleanup.RemoveUnreachable(method);
        return true;
    }

    // postVHSPro::buildCurves populates curvesData[i, 0..2] (float[50,3]) from bleedCurveY/I/Q,
    // computes min offsets into curvesOffest[0..2], shifts curvesData by |curvesOffest|,
    // and writes pixels into texCurves.
    static bool RepairPostVhsBuildCurves(MethodDefinition method)
    {
        var type = method.DeclaringType;
        var m = method.Module;
        var code = method.Body.Instructions;
        if (!code.Any(i => i.OpCode == OpCodes.Ldstr &&
            ((string)i.Operand).Contains("__native_0x1800DD6C0(this.curvesData")))
            return false;

        FieldDefinition fTexCurves = type.Fields.FirstOrDefault(f => f.Name == "texCurves");
        FieldDefinition fMaxLen = type.Fields.FirstOrDefault(f => f.Name == "max_curve_length");
        FieldDefinition fOffsets = type.Fields.FirstOrDefault(f => f.Name == "curvesOffest");
        FieldDefinition fBleedLen = type.Fields.FirstOrDefault(f => f.Name == "bleedLength");
        FieldDefinition fCurvesData = type.Fields.FirstOrDefault(f => f.Name == "curvesData");
        FieldDefinition fCurveY = type.Fields.FirstOrDefault(f => f.Name == "bleedCurveY");
        FieldDefinition fCurveI = type.Fields.FirstOrDefault(f => f.Name == "bleedCurveI");
        FieldDefinition fCurveQ = type.Fields.FirstOrDefault(f => f.Name == "bleedCurveQ");
        FieldDefinition fSync = type.Fields.FirstOrDefault(f => f.Name == "bleedCurveIQSyncOn");
        if (fTexCurves == null || fMaxLen == null || fOffsets == null || fBleedLen == null ||
            fCurvesData == null || fCurveY == null || fCurveI == null || fCurveQ == null || fSync == null)
            return false;

        var methods = code.Select(i => i.Operand as MethodReference).Where(r => r != null).ToArray();
        Func<string, MethodReference> findCall = sig => methods.FirstOrDefault(r => r.FullName == sig);
        var objEq = findCall("System.Boolean UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)");
        var texCtor = findCall("System.Void UnityEngine.Texture2D::.ctor(System.Int32,System.Int32,UnityEngine.TextureFormat,System.Boolean)");
        var v4Set = findCall("System.Void UnityEngine.Vector4::set_Item(System.Int32,System.Single)");
        var v4Get = findCall("System.Single UnityEngine.Vector4::get_Item(System.Int32)");
        var eval = findCall("System.Single UnityEngine.AnimationCurve::Evaluate(System.Single)");
        var abs = findCall("System.Single System.Math::Abs(System.Single)");
        var colorCtor = findCall("System.Void UnityEngine.Color::.ctor(System.Single,System.Single,System.Single)");
        var setPixel = findCall("System.Void UnityEngine.Texture2D::SetPixel(System.Int32,System.Int32,UnityEngine.Color)");
        var apply = findCall("System.Void UnityEngine.Texture2D::Apply()");
        if (objEq == null || texCtor == null || v4Set == null || v4Get == null ||
            eval == null || abs == null || colorCtor == null || setPixel == null || apply == null)
            return false;

        var arr2d = fCurvesData.FieldType;
        var arrGet = new MethodReference("Get", m.TypeSystem.Single, arr2d) { HasThis = true };
        arrGet.Parameters.Add(new ParameterDefinition(m.TypeSystem.Int32));
        arrGet.Parameters.Add(new ParameterDefinition(m.TypeSystem.Int32));
        var arrSet = new MethodReference("Set", m.TypeSystem.Void, arr2d) { HasThis = true };
        arrSet.Parameters.Add(new ParameterDefinition(m.TypeSystem.Int32));
        arrSet.Parameters.Add(new ParameterDefinition(m.TypeSystem.Int32));
        arrSet.Parameters.Add(new ParameterDefinition(m.TypeSystem.Single));

        var b = new MethodBody(method) { InitLocals = true };
        var vI = new VariableDefinition(m.TypeSystem.Int32);
        var vT = new VariableDefinition(m.TypeSystem.Single);
        var vVal = new VariableDefinition(m.TypeSystem.Single);
        b.Variables.Add(vI);
        b.Variables.Add(vT);
        b.Variables.Add(vVal);

        var il = b.GetILProcessor();

        // if (texCurves == null) texCurves = new Texture2D(max_curve_length, 1, TextureFormat.RGBA32 (4), false);
        var haveTex = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTexCurves);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, objEq);
        il.Emit(OpCodes.Brfalse, haveTex);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMaxLen);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newobj, texCtor);
        il.Emit(OpCodes.Stfld, fTexCurves);
        il.Append(haveTex);

        // curvesOffest[0] = curvesOffest[1] = curvesOffest[2] = 0f;
        for (int ch = 0; ch < 3; ++ch)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fOffsets);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Call, v4Set);
        }

        // Loop 1: for (int i = 0; i < bleedLength; i++)
        var loop1Cond = il.Create(OpCodes.Nop);
        var loop1Body = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loop1Cond);

        il.Append(loop1Body);
        // float t = (float)i / (float)bleedLength;
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBleedLen);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vT);

        // curvesData[i, 0/1/2] = bleedCurveY/I/Q.Evaluate(t);
        FieldDefinition[] curves = new[] { fCurveY, fCurveI, fCurveQ };
        for (int ch = 0; ch < 3; ++ch)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCurvesData);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, curves[ch]);
            il.Emit(OpCodes.Ldloc, vT);
            il.Emit(OpCodes.Callvirt, eval);
            il.Emit(OpCodes.Call, arrSet);
        }

        // if (bleedCurveIQSyncOn) curvesData[i, 2] = curvesData[i, 1];
        var afterSync = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSync);
        il.Emit(OpCodes.Brfalse, afterSync);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fCurvesData);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fCurvesData);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, arrGet);
        il.Emit(OpCodes.Call, arrSet);
        il.Append(afterSync);

        // for ch in 0..2: if (curvesOffest[ch] > curvesData[i, ch]) curvesOffest[ch] = curvesData[i, ch];
        for (int ch = 0; ch < 3; ++ch)
        {
            var nextCh = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCurvesData);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Call, arrGet);
            il.Emit(OpCodes.Stloc, vVal);
            il.Emit(OpCodes.Ldloc, vVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fOffsets);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Call, v4Get);
            il.Emit(OpCodes.Bge_Un, nextCh);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fOffsets);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Ldloc, vVal);
            il.Emit(OpCodes.Call, v4Set);
            il.Append(nextCh);
        }

        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(loop1Cond);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBleedLen);
        il.Emit(OpCodes.Blt, loop1Body);

        // curvesOffest[ch] = Mathf.Abs(curvesOffest[ch]);
        for (int ch = 0; ch < 3; ++ch)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fOffsets);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fOffsets);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Call, v4Get);
            il.Emit(OpCodes.Call, abs);
            il.Emit(OpCodes.Call, v4Set);
        }

        // Loop 2: for (int i = 0; i < bleedLength; i++)
        //   curvesData[i, ch] += curvesOffest[ch];
        //   texCurves.SetPixel(bleedLength - i - 2, 0, new Color(curvesData[i,0], curvesData[i,1], curvesData[i,2]));
        var loop2Cond = il.Create(OpCodes.Nop);
        var loop2Body = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loop2Cond);

        il.Append(loop2Body);
        for (int ch = 0; ch < 3; ++ch)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCurvesData);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, fOffsets);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Call, v4Get);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCurvesData);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Call, arrGet);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Call, arrSet);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTexCurves);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBleedLen);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_I4_S, (sbyte)-2);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I4_0);
        for (int ch = 0; ch < 3; ++ch)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fCurvesData);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldc_I4, ch);
            il.Emit(OpCodes.Call, arrGet);
        }
        il.Emit(OpCodes.Newobj, colorCtor);
        il.Emit(OpCodes.Callvirt, setPixel);

        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(loop2Cond);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fBleedLen);
        il.Emit(OpCodes.Blt, loop2Body);

        // texCurves.Apply();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTexCurves);
        il.Emit(OpCodes.Callvirt, apply);
        il.Emit(OpCodes.Ret);

        method.Body = b;
        return true;
    }
}
